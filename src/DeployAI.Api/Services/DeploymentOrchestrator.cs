using DeployAI.Api.Hubs;
using DeployAI.Api.Services.AppModel;
using DeployAI.Api.Services.Detection;
using DeployAI.Api.Services.Releases;
using DeployAI.Core.AppSpec;
using DeployAI.Core.Deployments;
using DeployAI.Core.Deployments.Generation;
using DeployAI.Core.Detection;
using DeployAI.Core.Exceptions;
using DeployAI.Core.Providers;
using DeployAI.Core.Security;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.GitHub;
using DeployAI.Providers.Coolify;
using Hangfire;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace DeployAI.Api.Services;

/// <summary>
/// Creates deployment records and queues a background job (<see cref="DeploymentJobRunner"/>,
/// below) per target to actually run each deploy. This file also defines
/// <see cref="DeploymentJobRunner"/>, which does the real per-target work: pushing Coolify config,
/// provisioning databases, wiring cross-provider env vars, and calling the provider to deploy.
/// </summary>
public sealed class DeploymentOrchestrator : IDeploymentOrchestrator
{
    private readonly DeployAIDbContext _db;
    private readonly IBackgroundJobClient _backgroundJobs;
    private readonly IDeploymentReadinessService _readinessService;
    private readonly IGitHubService _gitHubService;
    private readonly IEncryptionService _encryption;
    private readonly IAppModelService _appModel;
    private readonly IAppReconcileService _appReconcile;
    private readonly IProjectShapeService? _shapes;
    private readonly IBranchDivergenceCheck? _divergence;

    public DeploymentOrchestrator(
        DeployAIDbContext db,
        IBackgroundJobClient backgroundJobs,
        IDeploymentReadinessService readinessService,
        IGitHubService gitHubService,
        IEncryptionService encryption,
        IAppModelService appModel,
        IAppReconcileService appReconcile,
        IProjectShapeService? shapes = null,
        IBranchDivergenceCheck? divergence = null)
    {
        _shapes = shapes;
        _divergence = divergence;
        _db = db;
        _backgroundJobs = backgroundJobs;
        _readinessService = readinessService;
        _gitHubService = gitHubService;
        _encryption = encryption;
        _appModel = appModel;
        _appReconcile = appReconcile;
    }

    public Task<TriggerDeploymentResult> TriggerAsync(
        Guid projectId,
        Guid userId,
        string branch,
        CancellationToken cancellationToken,
        DeploymentTriggeredBy triggeredBy = DeploymentTriggeredBy.User) =>
        TriggerAsync(projectId, userId, branch, null, triggeredBy, cancellationToken);

    public Task<TriggerDeploymentResult> TriggerAsync(
        Guid projectId,
        Guid userId,
        string branch,
        DeployScope? scope,
        DeploymentTriggeredBy triggeredBy,
        CancellationToken cancellationToken) =>
        TriggerAsync(projectId, userId, branch, scope, triggeredBy, preflightOverride: false, cancellationToken);

    public async Task<TriggerDeploymentResult> TriggerAsync(
        Guid projectId,
        Guid userId,
        string branch,
        DeployScope? scope,
        DeploymentTriggeredBy triggeredBy,
        bool preflightOverride,
        CancellationToken cancellationToken)
    {
        var project = await _db.Projects
            .Include(p => p.DeployTargets)
            .Include(p => p.User)
            .FirstOrDefaultAsync(p => p.Id == projectId && p.UserId == userId, cancellationToken);

        if (project is null)
        {
            throw new DeployAIException("project_not_found", "We couldn't find that app.");
        }

        if (project.DeployTargets.Count == 0)
        {
            throw new DeployAIException("no_targets", "Connect a hosting destination before publishing.");
        }

        var shapeRepairs = await RepairShapeAsync(project, cancellationToken);
        if (_shapes is not null)
        {
            // An application a shape change in Settings left unused goes only once the user approved
            // removing it (plan item 4.17, DD-7); every deploy checks, so an approval is acted on.
            shapeRepairs = [.. shapeRepairs, .. await _shapes.ApplyApprovedRemovalsAsync(project, cancellationToken)];
        }

        var readiness = await _readinessService.ScanProjectAsync(projectId, branch, cancellationToken);
        if (!readiness.IsReady)
        {
            throw new DeployAIException("deployment_not_ready", BuildNotReadyMessage(readiness));
        }

        var gitHubToken = _encryption.Decrypt(project.User.GitHubTokenEncrypted);
        var repoParts = project.GitHubRepoFullName.Split('/', 2, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var commitSha = readiness.CommitSha;
        string? commitMessage = null;
        if (repoParts.Length == 2 && !string.IsNullOrWhiteSpace(commitSha))
        {
            var commit = await _gitHubService.GetCommitAsync(gitHubToken, repoParts[0], repoParts[1], commitSha, cancellationToken);
            commitMessage = commit?.Commit.Message;
        }

        var branchWarning = await CheckBranchAsync(project.Id, gitHubToken, repoParts, branch, cancellationToken);
        var appModel = await _appModel.EnsureAsync(project, commitSha ?? branch, cancellationToken);

        // Plan item 3.16: before the run's targets are made, so an instance created now (a worker the user
        // confirmed) has its target in project.DeployTargets and is deployed in this same run, in 3.10's
        // order. Advisory; what it planned or could not do follows the app-model notes in the first log.
        var reconcile = await _appReconcile.ReconcileAsync(project, appModel, cancellationToken);

        var deployment = new Deployment
        {
            Id = Guid.NewGuid(),
            ProjectId = project.Id,
            Branch = branch,
            TriggeredBy = DeploymentTriggeredByValues.ToApiValue(triggeredBy),
            Status = DeploymentStatuses.Pending,
            CreatedAt = DateTimeOffset.UtcNow,
            GitCommitSha = commitSha,
            GitCommitMessage = commitMessage,
            PreflightOverride = preflightOverride,
            EnvironmentId = appModel.EnvironmentId
        };

        var targetResults = new List<TriggerDeploymentTargetResult>();
        var enqueuedTargetIds = new List<Guid>();
        var skipped = new List<(Guid DeploymentTargetId, string Reason)>();
        foreach (var target in project.DeployTargets.Where(t => t.RemovedAt is null && DeployTargetConfig.Parse(t.ConfigJson).IsDeployableTarget))
        {
            // Plan item 3.46: a target the push did not affect still gets its row, marked skipped, so the
            // deployment says what happened to every service rather than silently listing fewer of them.
            var skip = scope is not null && scope.Skips(target.Id);
            var deploymentTarget = new DeploymentTarget
            {
                Id = Guid.NewGuid(),
                DeploymentId = deployment.Id,
                DeployTargetId = target.Id,
                ProviderName = target.ProviderName,
                Status = skip ? DeploymentStatuses.Skipped : DeploymentStatuses.Pending,
                CompletedAt = skip ? deployment.CreatedAt : null,
                // Plan item 4.4: a service release from the moment its row exists, written with the row
                // rather than through the ledger because nothing else can hold this row yet.
                Stage = skip ? ServiceReleaseStageValues.Skipped : ServiceReleaseStageValues.Queued,
                SkipReason = skip ? scope!.SkipReasons[target.Id] : null
            };

            deployment.Targets.Add(deploymentTarget);
            targetResults.Add(new TriggerDeploymentTargetResult(target.ProviderName, deploymentTarget.Status));
            if (skip)
            {
                skipped.Add((deploymentTarget.Id, scope!.SkipReasons[target.Id]));
            }
            else
            {
                enqueuedTargetIds.Add(deploymentTarget.Id);
            }
        }

        if (targetResults.Count == 0)
        {
            throw new DeployAIException("no_targets", "Connect a hosting destination before publishing.");
        }

        if (enqueuedTargetIds.Count == 0)
        {
            // A push that affects nothing is recorded with RecordSkippedAsync, which scans nothing; a scope
            // that skips every target reaching here is a caller's mistake, not a deployment.
            throw new DeployAIException("nothing_to_deploy", "This change does not affect any service, so nothing was published.");
        }

        foreach (var (deploymentTargetId, reason) in skipped)
        {
            AddSkipLine(deploymentTargetId, reason, deployment.CreatedAt);
        }

        var services = await _db.Services
            .Where(s => s.ProjectId == project.Id)
            .ToListAsync(cancellationToken);
        var (orderedTargetIds, brokenCycles) = OrderRun(deployment, project, enqueuedTargetIds, services);
        // Plan item 5.3: keyed off the scope, never the project setting, so only a push waits; a deploy
        // from the UI is the user saying "now".
        var waitForChecks = scope?.WaitForChecks == true;
        string[] waiting = waitForChecks ? [CommitChecksGateJob.WaitingLine(commitSha)] : [];
        var nextSequence = AddAppModelNotes(
            orderedTargetIds[0],
            [.. BranchLine(branchWarning), .. shapeRepairs, .. scope?.Notes ?? [], .. appModel.Notes, .. reconcile.LogLines, .. waiting]);
        AddBrokenCycleLines(orderedTargetIds[0], brokenCycles, nextSequence);
        _db.Deployments.Add(deployment);
        await _db.SaveChangesAsync(cancellationToken);

        if (waitForChecks)
        {
            var deploymentId = deployment.Id;
            _backgroundJobs.Schedule<CommitChecksGateJob>(
                gate => gate.RunAsync(deploymentId, 0, CancellationToken.None),
                CommitChecksGateJob.FirstCheckAfter);
        }
        else
        {
            EnqueueRun(_backgroundJobs, orderedTargetIds);
        }

        return new TriggerDeploymentResult(deployment.Id, deployment.Status, targetResults, branchWarning);
    }

    public async Task<Guid> RecordSkippedAsync(
        Guid projectId,
        string branch,
        string? commitSha,
        IReadOnlyDictionary<Guid, string> reasons,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(reasons);
        var targets = await _db.DeployTargets
            .Where(t => t.ProjectId == projectId)
            .ToListAsync(cancellationToken);
        var now = DateTimeOffset.UtcNow;
        var deployment = new Deployment
        {
            Id = Guid.NewGuid(),
            ProjectId = projectId,
            Branch = branch,
            TriggeredBy = DeploymentTriggeredByValues.Webhook,
            Status = DeploymentStatuses.Skipped,
            CreatedAt = now,
            CompletedAt = now,
            GitCommitSha = string.IsNullOrWhiteSpace(commitSha) ? null : commitSha
        };

        foreach (var target in targets.Where(t => DeployTargetConfig.Parse(t.ConfigJson).IsDeployableTarget).OrderBy(t => t.Id))
        {
            var reason = reasons.TryGetValue(target.Id, out var given) ? given : "nothing it builds from changed";
            var row = new DeploymentTarget
            {
                Id = Guid.NewGuid(),
                DeploymentId = deployment.Id,
                DeployTargetId = target.Id,
                ProviderName = target.ProviderName,
                Status = DeploymentStatuses.Skipped,
                CompletedAt = now,
                Stage = ServiceReleaseStageValues.Skipped,
                SkipReason = reason
            };
            deployment.Targets.Add(row);
            AddSkipLine(row.Id, reason, now);
        }

        _db.Deployments.Add(deployment);
        await _db.SaveChangesAsync(cancellationToken);
        return deployment.Id;
    }

    /// <summary>The one line a skipped target's log holds: why this push did not rebuild it.</summary>
    private void AddSkipLine(Guid deploymentTargetId, string reason, DateTimeOffset loggedAt) =>
        _db.DeploymentLogs.Add(new DeploymentLog
        {
            DeploymentTargetId = deploymentTargetId,
            Sequence = 0,
            Line = $"Skipped: {reason}",
            LoggedAt = loggedAt
        });

    public async Task<TriggerDeploymentResult> TriggerTargetAsync(
        Guid projectId,
        Guid userId,
        Guid deployTargetId,
        string branch,
        CancellationToken cancellationToken)
    {
        var project = await _db.Projects
            .Include(p => p.DeployTargets)
            .Include(p => p.User)
            .FirstOrDefaultAsync(p => p.Id == projectId && p.UserId == userId, cancellationToken);

        if (project is null)
        {
            throw new DeployAIException("project_not_found", "We couldn't find that app.");
        }

        var deployTarget = project.DeployTargets.FirstOrDefault(t => t.Id == deployTargetId);
        if (deployTarget is null)
        {
            throw new DeployAIException("not_found", "We couldn't find that service.");
        }

        var shapeRepairs = await RepairShapeAsync(project, cancellationToken);
        if (deployTarget.RemovedAt is not null)
        {
            // The repair folded this target into the one app it shares (plan item 4.19): redeploying it means
            // redeploying that app.
            deployTarget = project.DeployTargets.FirstOrDefault(t =>
                               t.RemovedAt is null && t.ProviderProjectId == deployTarget.ProviderProjectId)
                           ?? throw new DeployAIException("not_found", "We couldn't find that service.");
        }

        var targetConfig = DeployTargetConfig.Parse(deployTarget.ConfigJson);
        if (!targetConfig.IsDeployableTarget)
        {
            throw new DeployAIException("invalid_target", "That service cannot be redeployed from DeployAt.");
        }

        var readiness = await _readinessService.ScanProjectAsync(projectId, branch, cancellationToken);
        if (!readiness.IsReady)
        {
            throw new DeployAIException("deployment_not_ready", BuildNotReadyMessage(readiness));
        }

        var gitHubToken = _encryption.Decrypt(project.User.GitHubTokenEncrypted);
        var repoParts = project.GitHubRepoFullName.Split('/', 2, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var commitSha = readiness.CommitSha;
        string? commitMessage = null;
        if (repoParts.Length == 2 && !string.IsNullOrWhiteSpace(commitSha))
        {
            var commit = await _gitHubService.GetCommitAsync(gitHubToken, repoParts[0], repoParts[1], commitSha, cancellationToken);
            commitMessage = commit?.Commit.Message;
        }

        var branchWarning = await CheckBranchAsync(project.Id, gitHubToken, repoParts, branch, cancellationToken);
        var appModel = await _appModel.EnsureAsync(project, commitSha ?? branch, cancellationToken);

        var deployment = new Deployment
        {
            Id = Guid.NewGuid(),
            ProjectId = project.Id,
            Branch = branch,
            TriggeredBy = "user",
            Status = DeploymentStatuses.Pending,
            CreatedAt = DateTimeOffset.UtcNow,
            GitCommitSha = commitSha,
            GitCommitMessage = commitMessage,
            EnvironmentId = appModel.EnvironmentId
        };

        var deploymentTarget = new DeploymentTarget
        {
            Id = Guid.NewGuid(),
            DeploymentId = deployment.Id,
            DeployTargetId = deployTarget.Id,
            ProviderName = deployTarget.ProviderName,
            Status = DeploymentStatuses.Pending,
            Stage = ServiceReleaseStageValues.Queued
        };

        deployment.Targets.Add(deploymentTarget);
        AddAppModelNotes(deploymentTarget.Id, [.. BranchLine(branchWarning), .. shapeRepairs, .. appModel.Notes]);
        _db.Deployments.Add(deployment);
        await _db.SaveChangesAsync(cancellationToken);

        _backgroundJobs.Enqueue<DeploymentJobRunner>(
            runner => runner.RunAsync(deploymentTarget.Id, CancellationToken.None));

        return new TriggerDeploymentResult(
            deployment.Id,
            deployment.Status,
            [new TriggerDeploymentTargetResult(deployTarget.ProviderName, DeploymentStatuses.Pending)],
            branchWarning);
    }

    /// <summary>
    /// Writes the app-model sync's notes, and on a full trigger the reconcile's lines after them, as the
    /// first lines of the deploy log the user reads first, so what DeployAt recorded (a declared worker
    /// it cannot run yet, a repository it could not read, an instance it created) is said where the
    /// deploy is watched rather than only in the server log.
    /// </summary>
    /// <returns>The next free sequence number in that log.</returns>
    /// <summary>
    /// Puts a project saved in the wrong shape back in the shape its application has (plan item 4.19), and
    /// saves it before readiness reads the targets. Runs on every deploy so it reaches projects saved before
    /// the fix; a project already in shape is untouched and returns no lines.
    /// </summary>
    private async Task<IReadOnlyList<string>> RepairShapeAsync(Project project, CancellationToken cancellationToken)
    {
        var lines = ProjectShapeRepair.Repair(project.DeployTargets, DateTimeOffset.UtcNow);
        if (lines.Count > 0)
        {
            await _db.SaveChangesAsync(cancellationToken);
        }

        return lines;
    }

    /// <summary>
    /// Plan item 5.2, standing rule "detect divergence before deploying": what the branch comparison says, for
    /// the first line of the deploy log, whatever started the deploy. A warning only, and advisory like every
    /// pre-provider step: a check that throws becomes "could not compare", never a failed deploy — and never
    /// silence, which would read as "up to date".
    /// </summary>
    private async Task<string?> CheckBranchAsync(
        Guid projectId, string gitHubToken, string[] repoParts, string branch, CancellationToken cancellationToken)
    {
        if (_divergence is null)
        {
            return null;
        }

        if (repoParts.Length != 2)
        {
            return BranchDivergence.CouldNotCompare(
                branch, BranchDivergence.UnknownDefaultBranch, "this app is not linked to a GitHub repository").Warning;
        }

        try
        {
            var divergence = await _divergence.CheckAsync(projectId, gitHubToken, repoParts[0], repoParts[1], branch, cancellationToken);
            return divergence?.Warning;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return BranchDivergence.CouldNotCompare(
                branch, BranchDivergence.UnknownDefaultBranch, "DeployAt hit an error while comparing them").Warning;
        }
    }

    private static IEnumerable<string> BranchLine(string? branchWarning) =>
        branchWarning is null ? [] : [branchWarning];

    private int AddAppModelNotes(Guid deploymentTargetId, IReadOnlyList<string> notes)
    {
        var loggedAt = DateTimeOffset.UtcNow;
        for (var i = 0; i < notes.Count; i++)
        {
            _db.DeploymentLogs.Add(new DeploymentLog
            {
                DeploymentTargetId = deploymentTargetId,
                Sequence = i,
                Line = notes[i],
                LoggedAt = loggedAt
            });
        }

        return notes.Count;
    }

    /// <summary>
    /// Says, in the log the user reads first, which services read each other's addresses and which went
    /// first: on a first deploy the one that went first starts without the other's address and only gets
    /// it from its next deploy, which otherwise looks like a setting DeployAt got wrong.
    /// </summary>
    private void AddBrokenCycleLines(Guid deploymentTargetId, IReadOnlyList<IReadOnlyList<string>> brokenCycles, int firstSequence)
    {
        var loggedAt = DateTimeOffset.UtcNow;
        for (var i = 0; i < brokenCycles.Count; i++)
        {
            _db.DeploymentLogs.Add(new DeploymentLog
            {
                DeploymentTargetId = deploymentTargetId,
                Sequence = firstSequence + i,
                Line = DeployOrder.CycleLine(brokenCycles[i]),
                LoggedAt = loggedAt
            });
        }
    }

    /// <summary>
    /// Names what is missing and which setup produces it.
    /// </summary>
    /// <remarks>
    /// This said "generate the split-origin setup" for every shape, including compose apps, whose
    /// setup is a different one — so the one instruction offered was the wrong instruction. It also
    /// named no file, leaving "deployment files are missing" to be resolved by guesswork against a
    /// repository the reader may not have open.
    /// </remarks>
    internal static string BuildNotReadyMessage(DeploymentReadinessResult readiness)
    {
        var blocking = readiness.MissingFiles
            .Where(file => file.Severity == DeploymentFileSeverity.Blocking)
            .Select(file => file.Path)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(4)
            .ToArray();

        var setup = readiness.UsesSingleOriginCompose
            ? "Run \"Set up deployment files\" to generate the compose setup before publishing."
            : "Generate the split-origin setup before publishing.";

        return blocking.Length == 0
            ? $"Deployment files are missing or invalid. {setup}"
            : $"This deployment needs {string.Join(", ", blocking)}. {setup}";
    }

    /// <summary>
    /// Queues one <see cref="DeploymentJobRunner"/> job per target, each continuing the one before, so the
    /// run deploys in <paramref name="orderedTargetIds"/> order.
    /// </summary>
    internal static void EnqueueRun(IBackgroundJobClient backgroundJobs, IReadOnlyList<Guid> orderedTargetIds)
    {
        string? parentJobId = null;
        foreach (var deploymentTargetId in orderedTargetIds)
        {
            parentJobId = parentJobId is null
                ? backgroundJobs.Enqueue<DeploymentJobRunner>(
                    runner => runner.RunAsync(deploymentTargetId, CancellationToken.None))
                : backgroundJobs.ContinueJobWith<DeploymentJobRunner>(
                    parentJobId,
                    runner => runner.RunAsync(deploymentTargetId, CancellationToken.None));
        }
    }

    /// <summary>The run's deployment target ids in deploy order (plan item 3.10, <see cref="DeployOrder"/>).</summary>
    internal static IReadOnlyList<Guid> OrderDeploymentTargetIds(
        Deployment deployment,
        Project project,
        IReadOnlyList<Guid> deploymentTargetIds,
        IReadOnlyList<Service>? services = null) =>
        OrderRun(deployment, project, deploymentTargetIds, services ?? []).Ids;

    private static (IReadOnlyList<Guid> Ids, IReadOnlyList<IReadOnlyList<string>> BrokenCycles) OrderRun(
        Deployment deployment,
        Project project,
        IReadOnlyList<Guid> deploymentTargetIds,
        IReadOnlyList<Service> services)
    {
        var runIdByDeployTargetId = deployment.Targets
            .Where(t => deploymentTargetIds.Contains(t.Id))
            .ToDictionary(t => t.DeployTargetId, t => t.Id);

        var order = DeployOrder.Order(project.DeployTargets.ToList(), services, runIdByDeployTargetId.Keys.ToList());
        return (order.DeployTargetIds.Select(id => runIdByDeployTargetId[id]).ToList(), order.BrokenCycles);
    }
}

/// <summary>
/// Runs one deploy target's worth of work as a Hangfire background job: pushes Coolify config
/// (if applicable), provisions databases, wires cross-provider env vars, triggers the provider
/// deploy, streams logs, and updates the target/deployment status when it completes.
/// </summary>
public sealed class DeploymentJobRunner
{
    private readonly DeployAIDbContext _db;
    private readonly IProviderFactory _providerFactory;
    private readonly IEncryptionService _encryption;
    private readonly IProviderCredentialTokenService _tokens;
    private readonly IGitHubService _gitHubService;
    private readonly IRailwayDatabaseProvisioningService _railwayDatabaseProvisioning;
    private readonly IFrontendEnvironmentWiringService _frontendEnvironmentWiring;
    private readonly AppModel.IServiceEnvironmentWriter _serviceEnvironmentWriter;
    private readonly AppModel.ICronTaskSync _cronTasks;
    private readonly AppModel.IVolumeSync _volumes;
    private readonly AppModel.IDatastoreProvisioningService _datastores;
    private readonly AppModel.IWorkerStagePullRequestService _workerStagePullRequests;
    private readonly ISsrWebsiteBuildProvisioner _ssrWebsiteBuildProvisioner;
    private readonly IObjectStorageAutoProvisioner _objectStorageAutoProvisioner;
    private readonly IRequiredConfigurationCheck _requiredConfiguration;
    private readonly IRuntimeExceptionCheck _runtimeExceptions;
    private readonly IProviderManagementFactory _providerManagementFactory;
    private readonly IServerDockerfileProvisioner _serverDockerfileProvisioner;
    private readonly IDetectionService _detection;
    private readonly IProviderApplicationConfigSyncFactory _applicationConfigSyncFactory;
    private readonly IDeploymentFailureAnalyzer _failureAnalyzer;
    private readonly IHubContext<DeploymentHub> _hub;
    private readonly DeployAI.Infrastructure.Options.AnthropicOptions _anthropicOptions;
    private readonly IDeploymentNotificationService _deploymentNotifications;
    private readonly IDeployTargetRunGate _runGate;
    private readonly DeployRunGateOptions _runGateOptions;
    private readonly IReleaseLedger _releaseLedger;
    private readonly IGitHubReleaseStatusReporter _releaseStatus;
    private readonly TimeProvider _time;
    private readonly ILogger<DeploymentJobRunner> _logger;

    public DeploymentJobRunner(
        DeployAIDbContext db,
        IProviderFactory providerFactory,
        IEncryptionService encryption,
        IProviderCredentialTokenService tokens,
        IGitHubService gitHubService,
        IRailwayDatabaseProvisioningService railwayDatabaseProvisioning,
        IFrontendEnvironmentWiringService frontendEnvironmentWiring,
        AppModel.IServiceEnvironmentWriter serviceEnvironmentWriter,
        AppModel.ICronTaskSync cronTasks,
        AppModel.IVolumeSync volumes,
        AppModel.IDatastoreProvisioningService datastores,
        AppModel.IWorkerStagePullRequestService workerStagePullRequests,
        ISsrWebsiteBuildProvisioner ssrWebsiteBuildProvisioner,
        IObjectStorageAutoProvisioner objectStorageAutoProvisioner,
        IRequiredConfigurationCheck requiredConfiguration,
        IRuntimeExceptionCheck runtimeExceptions,
        IProviderManagementFactory providerManagementFactory,
        IServerDockerfileProvisioner serverDockerfileProvisioner,
        IDetectionService detection,
        IProviderApplicationConfigSyncFactory applicationConfigSyncFactory,
        IDeploymentFailureAnalyzer failureAnalyzer,
        IHubContext<DeploymentHub> hub,
        Microsoft.Extensions.Options.IOptions<DeployAI.Infrastructure.Options.AnthropicOptions> anthropicOptions,
        IDeploymentNotificationService deploymentNotifications,
        IDeployTargetRunGate runGate,
        Microsoft.Extensions.Options.IOptions<DeployRunGateOptions> runGateOptions,
        IReleaseLedger releaseLedger,
        IGitHubReleaseStatusReporter releaseStatus,
        TimeProvider time,
        ILogger<DeploymentJobRunner> logger,
        IBackgroundJobClient? backgroundJobs = null,
        Platform.PlatformSecretRedactor? redactor = null,
        Platform.IPlatformDomainService? platformDomains = null,
        Platform.IPlatformDestinationService? platformDestinations = null,
        Platform.IPlatformGithubSourceCheck? platformGithubSource = null)
    {
        _platformDomains = platformDomains;
        _platformDestinations = platformDestinations;
        _platformGithubSource = platformGithubSource;
        _db = db;
        _providerFactory = providerFactory;
        _encryption = encryption;
        _tokens = tokens;
        _gitHubService = gitHubService;
        _railwayDatabaseProvisioning = railwayDatabaseProvisioning;
        _frontendEnvironmentWiring = frontendEnvironmentWiring;
        _serviceEnvironmentWriter = serviceEnvironmentWriter;
        _cronTasks = cronTasks;
        _volumes = volumes;
        _datastores = datastores;
        _workerStagePullRequests = workerStagePullRequests;
        _ssrWebsiteBuildProvisioner = ssrWebsiteBuildProvisioner;
        _objectStorageAutoProvisioner = objectStorageAutoProvisioner;
        _requiredConfiguration = requiredConfiguration;
        _runtimeExceptions = runtimeExceptions;
        _providerManagementFactory = providerManagementFactory;
        _serverDockerfileProvisioner = serverDockerfileProvisioner;
        _detection = detection;
        _applicationConfigSyncFactory = applicationConfigSyncFactory;
        _failureAnalyzer = failureAnalyzer;
        _hub = hub;
        _anthropicOptions = anthropicOptions.Value;
        _deploymentNotifications = deploymentNotifications;
        _runGate = runGate;
        _runGateOptions = runGateOptions.Value;
        _releaseLedger = releaseLedger;
        _releaseStatus = releaseStatus;
        _time = time;
        _logger = logger;
        _backgroundJobs = backgroundJobs;
        _redactor = redactor;
    }

    /// <summary>Hands off follow-up work such as the runtime log capture; null (tests) hands off nothing.</summary>
    private readonly IBackgroundJobClient? _backgroundJobs;

    /// <summary>Takes DeployAt's own Coolify address and token out of every deploy log line (6.1); null in tests.</summary>
    private readonly Platform.PlatformSecretRedactor? _redactor;

    /// <summary>Gives every app on DeployAt's servers its <c>&lt;app&gt;.deployat.com</c> address (6.6); null in tests.</summary>
    private readonly Platform.IPlatformDomainService? _platformDomains;

    /// <summary>Each user's own network on DeployAt's servers, re-checked every deploy (6.2); null in tests that do not ask.</summary>
    private readonly Platform.IPlatformDestinationService? _platformDestinations;
    private readonly Platform.IPlatformGithubSourceCheck? _platformGithubSource;

    /// <summary>
    /// How long to wait before reading the container state a second time, to confirm a bad first
    /// reading (plan item 4.35). Long enough for one of Coolify's own status refreshes, which it runs
    /// on a schedule of its own; unverified against a live instance. Tests set it to zero.
    /// </summary>
    internal TimeSpan ContainerSettleDelay { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// A queued run whose app was removed before it started (owner decision D-G). The query filter hides
    /// its target, so the run would stay pending and hold its deployment in progress for good; when the
    /// removal deleted the target the cascade took the run too. It is skipped, saying why, and the
    /// deployment is finalized without it.
    /// </summary>
    private async Task SkipRunOfRemovedTargetAsync(Guid deploymentTargetId, CancellationToken cancellationToken)
    {
        var run = await _db.DeploymentTargets
            .IgnoreQueryFilters()
            .Include(t => t.DeployTarget)
            .FirstOrDefaultAsync(t => t.Id == deploymentTargetId, cancellationToken);
        if (run?.DeployTarget?.RemovedAt is null || run.Status is not (DeploymentStatuses.Pending or DeploymentStatuses.InProgress))
        {
            return;
        }

        const string reason = "this app was removed before it was deployed";
        var now = _time.GetUtcNow();
        run.Status = DeploymentStatuses.Skipped;
        run.Stage = ServiceReleaseStageValues.Skipped;
        run.SkipReason = reason;
        run.CompletedAt = now;
        _db.DeploymentLogs.Add(new DeploymentLog { DeploymentTargetId = run.Id, Sequence = 0, Line = $"Skipped: {reason}", LoggedAt = now });
        await _db.SaveChangesAsync(cancellationToken);
        await BroadcastStatusAsync(run);
        await FinalizeDeploymentAsync(run.DeploymentId, cancellationToken);
    }

    /// <summary>Entry point invoked by Hangfire for a single deployment target; a no-op if the target was already cancelled.</summary>
    public async Task RunAsync(Guid deploymentTargetId, CancellationToken cancellationToken)
    {
        // Set when the proxy-port check corrected the port; such a release is never skipped as unchanged.
        var proxyPortCorrected = false;
        var target = await _db.DeploymentTargets
            .Include(t => t.Deployment)
            .Include(t => t.DeployTarget)
            .ThenInclude(dt => dt.Credential)
            .FirstOrDefaultAsync(t => t.Id == deploymentTargetId, cancellationToken);

        if (target is null)
        {
            await SkipRunOfRemovedTargetAsync(deploymentTargetId, cancellationToken);
            return;
        }

        if (target.Status is DeploymentStatuses.Cancelled or DeploymentStatuses.Skipped)
        {
            return;
        }

        var deployment = target.Deployment;
        var deployTarget = target.DeployTarget;
        var project = await _db.Projects
            .Include(p => p.DeployTargets)
            .ThenInclude(t => t.Credential)
            .FirstOrDefaultAsync(p => p.Id == deployment.ProjectId, cancellationToken);

        if (project is null)
        {
            return;
        }

        var targetConfig = DeployTargetConfig.Parse(deployTarget.ConfigJson);
        if (targetConfig.IsDatabaseTarget)
        {
            target.Status = DeploymentStatuses.Success;
            target.CompletedAt = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(cancellationToken);
            await RecordInLedgerAsync(target.Id, "promote", ct => _releaseLedger.PromoteAsync(target.Id, ct), cancellationToken);
            await BroadcastStatusAsync(target);
            await FinalizeDeploymentAsync(deployment.Id, cancellationToken);
            return;
        }

        if (!await WaitForRunGateAsync(target, deployment, cancellationToken))
        {
            return;
        }

        await RecordInLedgerAsync(
            target.Id, "stage preparing", ct => _releaseLedger.MarkStageAsync(target.Id, ServiceReleaseStage.Preparing, ct), cancellationToken);

        target.Status = DeploymentStatuses.InProgress;
        target.StartedAt ??= _time.GetUtcNow();
        deployment.Status = DeploymentStatuses.InProgress;
        deployment.StartedAt ??= DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(cancellationToken);
        await BroadcastStatusAsync(target);
        await ReportReleaseStartedAsync(target, deployment, project, cancellationToken);

        // Set once the provider said this release's container started -- whatever the container
        // check below makes of it -- so its first output is kept (plan item 4.37).
        var containerStarted = false;

        try
        {
            if (string.Equals(target.ProviderName, "vercel", StringComparison.OrdinalIgnoreCase))
            {
                var wiringCommitSha = await _frontendEnvironmentWiring.WireWebsiteTargetBeforeDeployAsync(
                    deployment.Id,
                    target,
                    cancellationToken);
                if (!string.IsNullOrWhiteSpace(wiringCommitSha))
                {
                    deployment.GitCommitSha = wiringCommitSha;
                    await _db.Database.ExecuteSqlInterpolatedAsync(
                        $"""
                        UPDATE deployments
                        SET "GitCommitSha" = {deployment.GitCommitSha}
                        WHERE "Id" = {deployment.Id}
                        """,
                        cancellationToken);
                }
            }

            // The image this deploy builds, as the Dockerfile step below left it: which file, whose,
            // and what path it is known to answer on. The config sync reads it to decide whether the
            // release is health-gated. Null when the step did not run, found nothing to do, or failed
            // -- and the last is recorded separately, because "could not look" must not be told to
            // the user as "DeployAt did not build this image".
            ServerDockerfileResult? dockerfileBuild = null;
            var dockerfileStepFailed = false;

            // The worker's own stage of its server's Dockerfile (plan item 3.35); null for anything that
            // is not a worker of a Dockerfile-built server. The unit description is the one the worker
            // step already asked for, reused by the config sync rather than detected twice.
            WorkerStageBuild? workerStage = null;
            (TargetDetection? Detection, CoolifyUnitBuild? Build)? workerUnit = null;

            var coolifyConfig = DeployTargetConfig.Parse(deployTarget.ConfigJson);

            // A website that renders on a server, with no server or compose app beside it, is the app's
            // server: its databases, settings check and bucket are ensured here as a server's are. The
            // Next.js test app's API routes used Postgres, Redis and a bucket, and none would have been made.
            var siteOwnsData = string.Equals(target.ProviderName, ProviderNameValues.Coolify, StringComparison.OrdinalIgnoreCase) &&
                DatastoreOwner.IsServerRenderedSite(coolifyConfig) &&
                DatastoreOwner.Pick(
                    project.DeployTargets.Where(t => t.RemovedAt is null),
                    t => DeployTargetConfig.Parse(t.ConfigJson))?.Id == deployTarget.Id;

            // Plan item 3.9: a Coolify website or server the app model has given a service gets its
            // settings from references, written further down once its databases are ensured. Decided
            // here because the website's legacy API-address write runs before then; if the reference
            // write later fails, the legacy writes run after all.
            var settingsFromReferences = AppModel.ServiceEnvironmentWriter.Applies(deployTarget);

            if (string.Equals(target.ProviderName, ProviderNameValues.Coolify, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(coolifyConfig.Role, "website", StringComparison.OrdinalIgnoreCase))
            {
                await _frontendEnvironmentWiring.WireWebsiteTargetBeforeDeployAsync(
                    deployment.Id,
                    target,
                    cancellationToken,
                    skipCoolifyEnvWrites: settingsFromReferences);

                // Advisory: a framework that inlines env at build time can only see it through a
                // Dockerfile we own, because Nixpacks builds get none of the app's environment. If
                // this can't be arranged, deploy on the existing build pack rather than failing.
                try
                {
                    // Read at the commit this deploy builds (DD-1). Branch HEAD can be ahead of it,
                    // and a Dockerfile generated from a newer package.json than the build checks out
                    // installs and starts something the commit does not have.
                    string? websiteDeclined = null;
                    var websiteBuild = await _ssrWebsiteBuildProvisioner.EnsureAsync(
                        project,
                        deployTarget,
                        deployment.Branch,
                        cancellationToken,
                        deployment.GitCommitSha,
                        line => websiteDeclined = line);
                    DetachDeployTargetChanges();
                    if (websiteDeclined is not null)
                    {
                        await LogAsync(target, deployment.Id, websiteDeclined, cancellationToken);
                    }

                    targetConfig = DeployTargetConfig.Parse(deployTarget.ConfigJson);
                    dockerfileBuild = websiteBuild;
                    await LogDockerfileNoticeAsync(target, deployment.Id, websiteBuild, cancellationToken);
                    await RecordDeploymentCommitAsync(deployment, websiteBuild?.CommitSha, cancellationToken);
                }
                catch (Exception buildEx) when (buildEx is not OperationCanceledException)
                {
                    dockerfileStepFailed = true;
                    _logger.LogWarning(
                        buildEx,
                        "Could not prepare a Dockerfile build for website target {TargetId}; continuing.",
                        target.Id);
                }
            }
            else if (string.Equals(target.ProviderName, ProviderNameValues.Coolify, StringComparison.OrdinalIgnoreCase) &&
                     GeneratedFileOwnership.DeployTimeWriterRuns(
                         GeneratedFileOwner.ServerDockerfile, coolifyConfig.Role, coolifyConfig.IsComposeTarget))
            {
                // The server's Dockerfile used to be generated once, when the application was
                // created, and never again -- so every later improvement to it reached new apps
                // only, and an existing app kept building from whatever was generated on the day it
                // was made. Regenerating here means a fix lands on the next deploy, the way the
                // website path already worked.
                //
                // Safe to call for any server: only a bound .NET unit gets a Dockerfile, a server that is
                // not .NET is left alone, and a target no unit is bound to keeps its current build
                // settings with one line in the deploy log saying why (plan item 1.41).
                try
                {
                    var serverBuild = await EnsureServerDockerfileAsync(
                        project, deployTarget, target, deployment, cancellationToken);
                    DetachDeployTargetChanges();
                    targetConfig = DeployTargetConfig.Parse(deployTarget.ConfigJson);
                    dockerfileBuild = serverBuild;
                    await LogDockerfileNoticeAsync(target, deployment.Id, serverBuild, cancellationToken);

                    // Written to the branch after this deployment's commit was chosen; the deploy
                    // below is pinned to a commit, so it must be the one holding this Dockerfile.
                    await RecordDeploymentCommitAsync(deployment, serverBuild?.CommitSha, cancellationToken);

                    // After the re-pin above: the commit Coolify builds is the one a scan-chosen
                    // Dockerfile's port is read at.
                    var recorded = await RecordServerDockerfileBuildAsync(
                        project,
                        deployTarget,
                        serverBuild,
                        deployment.GitCommitSha ?? deployment.Branch,
                        cancellationToken);
                    if (recorded.Wrote)
                    {
                        DetachDeployTargetChanges();
                        targetConfig = DeployTargetConfig.Parse(deployTarget.ConfigJson);
                    }

                    if (recorded.LogLine is { } portLine)
                    {
                        await PersistAndBroadcastLogAsync(
                            target,
                            deployment.Id,
                            await NextSequenceAsync(target.Id, cancellationToken),
                            portLine,
                            cancellationToken);
                    }
                }
                catch (Exception buildEx) when (buildEx is not OperationCanceledException)
                {
                    dockerfileStepFailed = true;
                    _logger.LogWarning(
                        buildEx,
                        "Could not refresh the generated Dockerfile for server target {TargetId}; continuing.",
                        target.Id);
                }

                await CheckRequiredConfigurationAsync(project, deployTarget, target, deployment, cancellationToken);

                await EnsureObjectStorageAsync(project, deployTarget, target, deployment, cancellationToken);
            }
            else if (string.Equals(target.ProviderName, ProviderNameValues.Coolify, StringComparison.OrdinalIgnoreCase) &&
                     DeploymentPartRoles.Is(coolifyConfig.Role, DeploymentPartRoles.Worker))
            {
                // Plan item 3.16: a worker runs the server's code under its own command. It gets no bucket
                // of its own (the server provisions the app's) and no website wiring. What its code needs
                // from its settings is checked all the same: a worker that crash-loops on a missing key
                // fails as quietly as a server.
                await CheckRequiredConfigurationAsync(project, deployTarget, target, deployment, cancellationToken);

                // Plan item 3.35. A worker copied from a Dockerfile-built server silently ran the web
                // server: Coolify ignores a start command for a Dockerfile app and runs the image's own
                // CMD, so the "worker" was a second copy of the API. When its server builds from a
                // Dockerfile, the worker builds its own stage of that file (written by the server's
                // deploy, 3.33, or offered to a user's file as a pull request, 3.34) or is not deployed
                // at all, and the log says which. A worker on Nixpacks keeps its start command.
                (workerStage, workerUnit) = await ResolveWorkerStageAsync(
                    project, deployTarget, target, deployment, targetConfig, cancellationToken);
            }

            if (siteOwnsData)
            {
                // The same checks a server gets, for the website that is this app's server.
                await CheckRequiredConfigurationAsync(project, deployTarget, target, deployment, cancellationToken);
                await EnsureObjectStorageAsync(project, deployTarget, target, deployment, cancellationToken);
            }

            // Plan item 6.2: on DeployAt's servers every user has their own network. Re-ensured here on every
            // deploy (the token read no longer makes one), on the server this target runs on, rather than
            // only when the user was first set up: a network deleted by hand comes back, and
            // an app made before users had networks is named in the log instead of left quietly on the
            // one every user shares. Advisory, like the steps above.
            if (deployTarget.Credential is { IsPlatform: true } && _platformDestinations is not null)
            {
                try
                {
                    var network = await _platformDestinations.CheckOnDeployAsync(
                        deployTarget.Credential, deployTarget.ProviderProjectId, deployTarget.CoolifyServerUuid, cancellationToken);
                    foreach (var line in network.Lines)
                    {
                        await PersistAndBroadcastLogAsync(
                            target, deployment.Id, await NextSequenceAsync(target.Id, cancellationToken), line, cancellationToken);
                    }
                }
                catch (Exception networkEx) when (networkEx is not OperationCanceledException)
                {
                    _logger.LogWarning(networkEx, "Could not check the platform network for target {TargetId}; continuing.", target.Id);
                }
            }

            // Plan item 6.7 forces DeployAt's GitHub App only at create, and Coolify's PATCH cannot change an
            // app's source, so an app made on the platform before 6.7 still builds from its old source. Said in
            // the deploy log every deploy rather than left quiet (review of 6.7). Advisory.
            if (deployTarget.Credential is { IsPlatform: true } && _platformGithubSource is not null)
            {
                try
                {
                    var sourceLine = await _platformGithubSource.CheckOnDeployAsync(
                        deployTarget.Credential, deployTarget.ProviderProjectId, cancellationToken);
                    if (sourceLine is not null)
                    {
                        await PersistAndBroadcastLogAsync(
                            target, deployment.Id, await NextSequenceAsync(target.Id, cancellationToken), sourceLine, cancellationToken);
                    }
                }
                catch (Exception sourceEx) when (sourceEx is not OperationCanceledException)
                {
                    _logger.LogWarning(sourceEx, "Could not check the GitHub source of target {TargetId}; continuing.", target.Id);
                }
            }

            // Review of 6.2: Coolify puts a compose app on its user's network and then deploys the file as
            // written, so an external network (coolify, another user's deployat-u…) or a network_mode of host
            // put the containers where other users' apps and databases answer by name. Not advisory: refused
            // before anything is deployed, and a file that could not be read is refused too, because
            // deploying it unchecked is the escape this exists to stop.
            if (deployTarget.Credential is { IsPlatform: true } && targetConfig.IsComposeTarget)
            {
                var refusal = await PlatformComposeNetworkRefusalAsync(project, deployment, targetConfig, cancellationToken);
                if (refusal is not null)
                {
                    throw new PlatformComposeRefusedException(refusal);
                }
            }

            var provider = _providerFactory.GetProvider(target.ProviderName);
            var token = await _tokens.GetTokenAsync(deployTarget.Credential, cancellationToken);
            var credentials = new ProviderCredentials(token);

            // Duplicate env-var records: repair on every deploy, for every target. This existed and
            // was tested, but ran from one place -- the database-linking path -- so an app that
            // never linked a database was never repaired, and a website never is. One project's
            // frontend was carrying three duplicated keys for exactly that reason.
            //
            // Placed here rather than in the role-specific branches above because it is the target
            // that can hold duplicates, not the role.
            try
            {
                var management = _providerManagementFactory.GetManagement(target.ProviderName);
                if (management is not null && !string.IsNullOrWhiteSpace(deployTarget.ProviderProjectId))
                {
                    var removed = await management.ReconcileDuplicateEnvVarsAsync(
                        credentials, deployTarget.ProviderProjectId!, cancellationToken);

                    if (removed > 0)
                    {
                        await PersistAndBroadcastLogAsync(
                            target,
                            deployment.Id,
                            await NextSequenceAsync(target.Id, cancellationToken),
                            $"Removed {removed} duplicate environment variable record(s) on this app. "
                            + "Duplicates make the value an app reads differ from the one shown.",
                            cancellationToken);
                    }
                }
            }
            catch (Exception reconcileEx) when (reconcileEx is not OperationCanceledException)
            {
                // Advisory: a repair that fails must not stop a deploy that would otherwise work.
                _logger.LogWarning(
                    reconcileEx,
                    "Could not reconcile duplicate env vars for target {TargetId}; continuing.",
                    target.Id);
            }

            // What the app that is about to be replaced was actually failing at. This runs before
            // the build on purpose: the outgoing container has served real traffic, so its log holds
            // the failures only real usage produces. The container this deploy creates will not have
            // that history -- a route that 500s for every visitor logs nothing until a visitor
            // arrives, which is why an after-only check would have missed the endpoint that
            // motivated this and caught only crashes at startup.
            await ReportRuntimeExceptionsAsync(
                target,
                deployTarget,
                deployment,
                before: true,
                cancellationToken);

            if (string.Equals(target.ProviderName, "railway", StringComparison.OrdinalIgnoreCase))
            {
                var databaseNote = await _railwayDatabaseProvisioning.EnsureFromRepoAsync(
                    project,
                    deployTarget,
                    deployment.GitCommitSha ?? deployment.Branch,
                    cancellationToken);
                await ReportDatabaseScanAsync(target, deployment, databaseNote, cancellationToken);
                DetachDeployTargetChanges();
                targetConfig = DeployTargetConfig.Parse(deployTarget.ConfigJson);

                await _frontendEnvironmentWiring.WireServerTargetBeforeRailwayDeployAsync(
                    deployment.Id,
                    target,
                    cancellationToken);
            }

            // A compose app's .NET server builds from the Dockerfile DeployAt wrote when it was set up, and
            // compose apps were never regenerated, so Internhub (2026-12-11) kept a file from before the
            // migration step and its new database stayed empty. Its update is offered by pull request:
            // a compose build is the branch as it is. Advisory, like every Dockerfile step.
            if (string.Equals(target.ProviderName, ProviderNameValues.Coolify, StringComparison.OrdinalIgnoreCase) &&
                targetConfig.IsDeployableTarget && targetConfig.IsComposeTarget &&
                string.Equals(targetConfig.ComposeServerFramework, "dotnet", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    await ProposeComposeServerDockerfileAsync(project, deployTarget, target, deployment, cancellationToken);
                    DetachDeployTargetChanges();
                    targetConfig = DeployTargetConfig.Parse(deployTarget.ConfigJson);
                }
                catch (Exception proposeEx) when (proposeEx is not OperationCanceledException)
                {
                    _logger.LogWarning(proposeEx, "Could not offer the compose server's Dockerfile for target {TargetId}; continuing.", target.Id);
                    await LogAsync(target, deployment.Id,
                        $"Could not check this app's Dockerfile for updates ({proposeEx.Message}); the build uses it as it is.",
                        cancellationToken);
                }
            }

            var coolifyServer = string.Equals(target.ProviderName, ProviderNameValues.Coolify, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(targetConfig.Role, "server", StringComparison.OrdinalIgnoreCase);
            // A compose app's one target carries the website role but holds the API too, so it is where the
            // database goes. Gating this block on the server role meant Internhub's plan said "we'll set that
            // up too" about its Postgres (2026-12-11) and no deploy ever created it.
            var coolifyCompose = string.Equals(target.ProviderName, ProviderNameValues.Coolify, StringComparison.OrdinalIgnoreCase) &&
                targetConfig.IsDeployableTarget && targetConfig.IsComposeTarget;
            if (coolifyServer || coolifyCompose || siteOwnsData)
            {
                // Provisioning runs either way; the fixed list of six connection keys is written only
                // where references do not set the server's settings. A compose app's references bind only
                // the keys its compose file passes, so the key its code reads is linked here as well.
                var databaseNote = await _railwayDatabaseProvisioning.EnsureFromRepoAsync(
                    project,
                    deployTarget,
                    deployment.GitCommitSha ?? deployment.Branch,
                    cancellationToken,
                    linkVariables: !settingsFromReferences || coolifyCompose);
                await ReportDatabaseScanAsync(target, deployment, databaseNote, cancellationToken);
                DetachDeployTargetChanges();
                targetConfig = DeployTargetConfig.Parse(deployTarget.ConfigJson);

                // The databases the user asked for (plan item 3.36), ensured on every deploy so one
                // deleted by hand comes back and a request made before this existed is honoured; before
                // the reference write, so ${{mysql.*}} resolves against a datastore that exists by then.
                // Advisory: a database that could not be created is a line in the log, not a failed build.
                try
                {
                    foreach (var line in await _datastores.EnsureRequestedAsync(project, cancellationToken))
                    {
                        await PersistAndBroadcastLogAsync(
                            target,
                            deployment.Id,
                            await NextSequenceAsync(target.Id, cancellationToken),
                            line,
                            cancellationToken);
                    }
                }
                catch (Exception datastoreEx) when (datastoreEx is not OperationCanceledException)
                {
                    _logger.LogWarning(
                        datastoreEx,
                        "Could not ensure requested datastores for target {TargetId}; continuing.",
                        target.Id);
                }

                DetachDeployTargetChanges();

                var dotnetServer = string.Equals(coolifyCompose ? targetConfig.ComposeServerFramework : targetConfig.Framework,
                    "dotnet", StringComparison.OrdinalIgnoreCase);
                if (dotnetServer)
                {
                    await EnsureHostFilteringOpenAsync(target, deployTarget, deployment, credentials, cancellationToken);
                }
            }

            // After the duplicate repair and the database ensure, so the write lands on one record per key
            // and the databases it references exist; before the config sync and the trigger, so the build
            // and the container see it.
            var wroteFromReferences = settingsFromReferences
                && await WriteSettingsFromReferencesAsync(project, deployTarget, target, deployment, credentials, cancellationToken);
            if (settingsFromReferences && !wroteFromReferences)
            {
                // The previous wiring, exactly as it ran before references existed: nothing this deploy
                // had before is lost because the reference write failed. A site that owns the data gets its
                // databases' variables the way a server does.
                if (coolifyServer || siteOwnsData)
                {
                    await _railwayDatabaseProvisioning.EnsureFromRepoAsync(
                        project,
                        deployTarget,
                        deployment.GitCommitSha ?? deployment.Branch,
                        cancellationToken,
                        linkVariables: true);
                    DetachDeployTargetChanges();
                    targetConfig = DeployTargetConfig.Parse(deployTarget.ConfigJson);
                }

                if (DeploymentPartRoles.Is(coolifyConfig.Role, DeploymentPartRoles.Website))
                {
                    await _frontendEnvironmentWiring.WireWebsiteTargetBeforeDeployAsync(
                        deployment.Id,
                        target,
                        cancellationToken);
                }
            }

            if (coolifyServer)
            {
                // Advisory: wiring the website's API URL onto the server is a convenience, not a
                // prerequisite for the build. A hiccup here (e.g. drift comparison against an app
                // whose env list has a duplicated key) must not fail the deploy before it starts.
                try
                {
                    await _frontendEnvironmentWiring.WireServerTargetBeforeRailwayDeployAsync(
                        deployment.Id,
                        target,
                        cancellationToken,
                        skipCoolifyEnvWrites: wroteFromReferences);
                }
                catch (Exception wiringEx) when (wiringEx is not OperationCanceledException)
                {
                    _logger.LogWarning(
                        wiringEx,
                        "Pre-deploy environment wiring failed for server target {TargetId}; continuing with the build.",
                        target.Id);
                }
            }

            var environment = new Dictionary<string, string>
            {
                ["githubRepoFullName"] = project.GitHubRepoFullName,
                // Plan item 4.32: this run is the newest deploy of the app (pushes are coalesced,
                // plan 4.5), so anything older still waiting in the provider's queue -- a Coolify
                // auto-deploy webhook, an earlier API deploy -- would only build a superseded commit
                // first. Coolify v4.7+ cancels those; restores and rollbacks never set this.
                [DeploymentTriggerHints.SupersedeQueuedDeployments] = "true"
            };
            foreach (var entry in targetConfig.ToEnvironmentEntries())
            {
                environment[entry.Key] = entry.Value;
            }

            if (string.Equals(target.ProviderName, "railway", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(targetConfig.Framework, "docker", StringComparison.OrdinalIgnoreCase))
            {
                await ApplyResolvedDockerBuildEnvironmentAsync(
                    project,
                    deployTarget,
                    deployment,
                    target,
                    targetConfig,
                    environment,
                    cancellationToken);
            }

            if (string.Equals(target.ProviderName, "railway", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(targetConfig.Role, DeploymentPartRoles.Server, StringComparison.OrdinalIgnoreCase))
            {
                await ApplyRailwayReleaseCommandAsync(
                    project,
                    deployTarget,
                    deployment,
                    target,
                    targetConfig,
                    environment,
                    cancellationToken);
            }

            if (string.Equals(target.ProviderName, "railway", StringComparison.OrdinalIgnoreCase))
            {
                var commitSha = deployment.GitCommitSha ??
                    await ResolveGitHubCommitShaAsync(project, deployment.Branch, cancellationToken);
                if (!string.IsNullOrWhiteSpace(commitSha))
                {
                    environment["commitSha"] = commitSha;
                }
            }

            if (string.Equals(target.ProviderName, "vercel", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(deployment.GitCommitSha))
            {
                environment["commitSha"] = deployment.GitCommitSha;
            }

            // The port Coolify's proxy routes to, once the config sync below has told it; null for
            // anything DeployAt does not route by port (compose, static, other providers) or when no
            // port is known. Read again after the deploy to name a port the app took instead (2.6).
            int? routedPort = null;
            UpdateProviderApplicationConfigRequest? releaseSettings = null;

            if (string.Equals(target.ProviderName, ProviderNameValues.Coolify, StringComparison.OrdinalIgnoreCase) &&
                _applicationConfigSyncFactory.GetConfigSync(target.ProviderName) is { } configSync)
            {
                // Coolify only picks up build pack/port/command changes made in DeployAI's UI
                // (ApplyTargetUpdates) if they're pushed to its application config explicitly - and
                // it caches generated Traefik labels across redeploys unless they're cleared too, so
                // push current config before every deploy rather than relying on whatever was set at
                // creation time.
                //
                // How detection says the unit bound to this target builds, at the commit Coolify is
                // about to build (plan item 1.22). The stored target alone sent a user's
                // apps/api/Dockerfile, whose COPY lines need packages/shared, with base_directory set
                // to the configured apps/api -- a context without packages/ -- so the build failed on
                // a path it could not see (D8/D12). Per deploy and never written to ConfigJson (DD-7).
                var (unitDetection, unitBuild) = targetConfig.IsComposeTarget
                    ? (null, null)
                    : workerUnit ?? await DescribeUnitBuildAsync(project, deployTarget, deployment, targetConfig, cancellationToken);

                // A worker shares its unit with the server it was copied from, so the unit's start is the
                // server's; sent as is, the worker would run a second web server (plan item 3.16).
                var isWorker = DeploymentPartRoles.Is(targetConfig.Role, DeploymentPartRoles.Worker);

                var syncRequest = new UpdateProviderApplicationConfigRequest(
                    targetConfig.Framework,
                    targetConfig.RootDirectory,
                    targetConfig.OutputDirectory,
                    targetConfig.BuildCommand,
                    targetConfig.InstallCommand,
                    targetConfig.StartCommand,
                    targetConfig.DockerfilePath,
                    // The stored coolifyBuildPack is retired here and only here; the create path still
                    // uses it (1.27). It is the wizard's answer from before any provisioner ran, and a
                    // wizard-time "static" sent now would copy the repository into nginx unbuilt after
                    // the user added a build command. With no unit build, the pack is resolved from the
                    // target's current fields, as before.
                    CoolifyBuildPack: null,
                    ExposedPort: targetConfig.ExposedPort,
                    // The target records that it is a compose deployment; this request is what
                    // tells Coolify so before every deploy. Omitting it described the app by its
                    // framework and build command alone, the build pack resolved to Nixpacks,
                    // and the compose selection made at creation was overwritten seconds before
                    // the build — so the deploy ran `npm run build` at the repo root instead of
                    // the compose file, and failed.
                    ComposeFileLocation: targetConfig.ComposeFileLocation,
                    // Where the provisioners above put the Dockerfile build, recorded on the
                    // target. Re-deriving it here from the configured root is what moved a
                    // Next.js app's build from apps/web back to apps in the same deploy.
                    BuildContextDirectory: targetConfig.BuildContextDirectory,
                    HealthCheck: null);

                if (unitBuild is not null)
                {
                    var isDockerfile = string.Equals(unitBuild.BuildPack, CoolifyBuildPackValues.Dockerfile, StringComparison.OrdinalIgnoreCase);
                    syncRequest = syncRequest with
                    {
                        CoolifyBuildPack = unitBuild.BuildPack,
                        RootDirectory = unitBuild.BaseDirectory,
                        // Both halves, so the provider's recorded-Dockerfile rule picks this build
                        // and sends this base directory rather than the configured root.
                        BuildContextDirectory = isDockerfile ? unitBuild.BaseDirectory : null,
                        DockerfilePath = isDockerfile ? unitBuild.DockerfileLocation : targetConfig.DockerfilePath,
                        OutputDirectory = unitBuild.PublishDirectory ?? targetConfig.OutputDirectory,
                        InstallCommand = unitBuild.InstallCommand ?? targetConfig.InstallCommand,
                        BuildCommand = unitBuild.BuildCommand ?? targetConfig.BuildCommand,
                        StartCommand = isWorker ? targetConfig.StartCommand : unitBuild.StartCommand ?? targetConfig.StartCommand,
                        ExposedPort = unitBuild.ExposedPort ?? targetConfig.ExposedPort,
                    };

                    await PersistAndBroadcastLogAsync(
                        target,
                        deployment.Id,
                        await NextSequenceAsync(target.Id, cancellationToken),
                        unitBuild.LogLine,
                        cancellationToken);
                }

                // Plan item 3.35: the worker builds the server's Dockerfile as the server's last deploy
                // recorded it, not as the worker was copied -- a worker copied before the server's
                // context moved follows it. The stage itself is set right after this sync.
                if (isWorker && workerStage is not null)
                {
                    syncRequest = syncRequest with
                    {
                        CoolifyBuildPack = CoolifyBuildPackValues.Dockerfile,
                        DockerfilePath = workerStage.DockerfilePath,
                        BuildContextDirectory = workerStage.BuildContextDirectory,
                        RootDirectory = workerStage.RootDirectory ?? syncRequest.RootDirectory,
                    };
                }

                // Plan item 2.19 (assumed default, owner may overturn). Every detector Defaults its
                // Nixpacks builder, and CoolifyUnitBuild.From builds only from a Detected or UserSet
                // one, so a Rails, Laravel, Prisma, Django or Alembic unit produced no unit build and
                // its release command never reached 2.5's wrapper: the new container started on an
                // unmigrated database. The wrapper keys off the pack this very request resolves to, not
                // off detection's confidence in the builder. Only the start moves; pack, base
                // directory and commands stay as the target sends them, and the wrapped command is
                // never written to ConfigJson (DD-7).
                // Not for a worker: its server runs the migration, and two containers migrating one
                // database at once is a race, not a safeguard.
                if (unitBuild is null &&
                    !isWorker &&
                    !targetConfig.IsComposeTarget &&
                    unitDetection?.Unit is { } releaseUnit &&
                    CoolifyUnitBuild.SettledRelease(releaseUnit) is not null &&
                    string.Equals(CoolifySyncBuildPack.Resolve(syncRequest), CoolifyBuildPackValues.Nixpacks, StringComparison.OrdinalIgnoreCase))
                {
                    var (wrappedStart, releaseSentence) = CoolifyUnitBuild.NixpacksReleaseStart(releaseUnit, targetConfig);
                    if (wrappedStart is not null)
                    {
                        syncRequest = syncRequest with { StartCommand = wrappedStart };
                    }

                    var detectedAt = unitDetection.Result?.CommitSha ?? deployment.GitCommitSha;
                    var atSuffix = string.IsNullOrWhiteSpace(detectedAt)
                        ? string.Empty
                        : $" (detected at {ShortSha(detectedAt)})";

                    // Said even when nothing is wrapped, so "no start command known" reaches the user.
                    await PersistAndBroadcastLogAsync(
                        target,
                        deployment.Id,
                        await NextSequenceAsync(target.Id, cancellationToken),
                        $"Coolify builds this app with Nixpacks, the build pack it is already on{atSuffix}." + releaseSentence,
                        cancellationToken);
                }

                // Plan item 2.22. Coolify keeps whatever start_command it was last sent, and this sync
                // omits the field when it has no start -- so an app wrapped by 2.5 whose start later
                // disappeared (the user cleared it, detection lost it) ran the old wrapped command,
                // old start and old migration included, on every deploy after. Asked every deploy
                // that sends no start, never stored: only a command of the wrapper's exact shape is
                // taken back, and a value the user set is never touched.
                if (!targetConfig.IsComposeTarget &&
                    string.IsNullOrWhiteSpace(syncRequest.StartCommand) &&
                    configSync is IProviderApplicationStartCommand startCommandReader &&
                    string.Equals(CoolifySyncBuildPack.Resolve(syncRequest), CoolifyBuildPackValues.Nixpacks, StringComparison.OrdinalIgnoreCase))
                {
                    syncRequest = await ClearStaleReleaseWrapperAsync(
                        target, deployTarget, deployment, credentials, startCommandReader, syncRequest, cancellationToken);
                }

                // The health check rides on the same request (doc 14, DD-9). Coolify's is off by
                // default, so a container that crashed seconds after starting replaced the one that
                // worked; on, the old version keeps serving until the new one answers. Decided here,
                // every deploy, from what the Dockerfile step just learned and the pack and port this
                // request sends -- a decision stored at creation would never reach an app whose image
                // or endpoint changed since. A compose app is left out: Coolify stops its containers
                // first and ignores the check.
                ReleaseHealthGateDecision? healthGate = null;
                if (!targetConfig.IsComposeTarget)
                {
                    healthGate = ReleaseHealthGate.Decide(
                        targetConfig,
                        dockerfileBuild,
                        dockerfileStepFailed,
                        unitDetection?.Unit,
                        unitBuild?.BuildPack,
                        syncRequest.ExposedPort);

                    // Plan item 2.7: a Nixpacks image carries neither curl nor wget, and Coolify runs
                    // the check inside the container -- gating it as built would fail every release.
                    if (healthGate.HealthCheck is not null &&
                        string.Equals(unitBuild?.BuildPack, CoolifyBuildPackValues.Nixpacks, StringComparison.OrdinalIgnoreCase))
                    {
                        healthGate = await EnsureCurlInNixpacksImageAsync(
                            target, deployTarget, deployment, credentials, healthGate, cancellationToken);
                    }

                    syncRequest = syncRequest with { HealthCheck = healthGate.HealthCheck };
                }

                await configSync.UpdateApplicationConfigAsync(
                    credentials,
                    deployTarget.ProviderProjectId,
                    syncRequest,
                    cancellationToken);

                if (configSync is IProviderBuildNetworkIsolation buildIsolation)
                {
                    await EnsureBuildNetworkIsolationAsync(
                        buildIsolation, credentials, deployTarget, target, deployment, cancellationToken);
                }

                // Internhub (2026-12-15): a compose app's containers ran only on the app's own network, so
                // its API could not resolve the database DeployAt created on the server's network and
                // crash-looped on its migrations. Every compose deploy joins them, so an app made before
                // this is put right by its next one. Advisory: the line says if it did not happen.
                if (targetConfig.IsComposeTarget && configSync is IProviderComposeNetwork composeNetwork)
                {
                    var notJoined = await composeNetwork.ConnectComposeToServerNetworkAsync(
                        credentials, deployTarget.ProviderProjectId ?? string.Empty, cancellationToken);
                    await LogAsync(target, deployment.Id,
                        notJoined is null
                            ? "This app's containers also run on its server's network, so they can reach the databases DeployAt makes for it."
                            : $"DeployAt could not put this app's containers on its server's network ({notJoined}); they may not be able to reach a database DeployAt made for it.",
                        cancellationToken);
                }

                // The notes test app (2026-12-15): Coolify kept the proxy labels it saved when the site was
                // created on port 80 after the site moved to 3000, and the healthy site answered 502 to every
                // visitor. Checked every deploy, after the sync has set the port and before Coolify deploys, so
                // an app already frozen is put right by its next deploy. Only the port is ever changed.
                if (!targetConfig.IsComposeTarget && configSync is IProviderProxyPortRepair proxyPort)
                {
                    var repair = await proxyPort.RepairProxyPortAsync(
                        credentials, deployTarget.ProviderProjectId ?? string.Empty, cancellationToken);
                    proxyPortCorrected = repair.Outcome == ProxyPortRepairOutcome.Repaired;
                    var line = repair.Outcome switch
                    {
                        ProxyPortRepairOutcome.Repaired =>
                            $"Coolify was sending visitors to port {repair.FromPort}, but this app listens on {repair.ToPort}. DeployAt corrected the port, so the site is reachable after this deploy.",
                        ProxyPortRepairOutcome.CouldNotCheck =>
                            $"DeployAt could not check which port Coolify sends visitors to ({repair.Reason}). If the site answers 502 while the app is running, that port may be wrong.",
                        _ => null,
                    };
                    if (line is not null)
                    {
                        await LogAsync(target, deployment.Id, line, cancellationToken);
                    }
                }

                // Plan item 6.3 (D-T): the sync just held a platform app to the shared servers' limits,
                // or, for compose, could not. Said every deploy so the user knows the ceiling their app
                // runs under before an out-of-memory restart makes them guess.
                if (CoolifyCredentialStorage.PlatformLimitsOf(credentials.Token) is { } limits)
                {
                    await LogAsync(target, deployment.Id, PlatformLimitsLine(limits, targetConfig.IsComposeTarget), cancellationToken);
                }

                // Plan item 4.4: what this release pushed, kept with it so "what changed since the last
                // release" and "what would going back restore" compare strings. A compose app's settings
                // are its compose file, which this request does not describe, so it gets no fingerprint.
                if (!targetConfig.IsComposeTarget)
                {
                    releaseSettings = syncRequest;
                }

                if (isWorker && workerStage is not null)
                {
                    await ApplyWorkerStageTargetAsync(
                        provider, credentials, deployTarget, target, deployment, workerStage, cancellationToken);
                }

                if (syncRequest.ClearStartCommand)
                {
                    await PersistAndBroadcastLogAsync(
                        target,
                        deployment.Id,
                        await NextSequenceAsync(target.Id, cancellationToken),
                        "DeployAt removed the migration step it had added before this app's start command: it no longer has a start command to run it before, so Nixpacks starts the app its own way.",
                        cancellationToken);
                }

                // Said either way. An ungated release is the old behaviour, and the user should know
                // their app can be replaced by one that crashes; a gated one that fails reads as "the
                // new version never became healthy", which needs the path it was waiting on.
                if (healthGate is not null)
                {
                    await PersistAndBroadcastLogAsync(
                        target,
                        deployment.Id,
                        await NextSequenceAsync(target.Id, cancellationToken),
                        healthGate.LogLine,
                        cancellationToken);
                }

                if (!targetConfig.IsComposeTarget)
                {
                    // A worker listens on nothing: no port is routed to it, so none is written into PORT.
                    routedPort = isWorker ? null : RoutedPortOf(syncRequest);
                    if (routedPort is int port)
                    {
                        await EnsurePortSettingAsync(project, target, deployTarget, deployment, credentials, targetConfig, port, cancellationToken);
                    }

                    var certain = await ReportPreflightAsync(project, deployTarget, deployment, target, targetConfig, syncRequest, cancellationToken);

                    // Owner decision D-I (plan item 4.33): a .NET server whose chain held two migrations
                    // with one id was built, started and failed at Migrate() minutes later, when the
                    // repository had said so before the build. A finding that certain stops the deploy
                    // here, before the commit is pinned or /deploy is queued, so nothing that is running
                    // changes; "Deploy anyway" is the user's way past it, and the log says they took it.
                    if (certain.Count > 0)
                    {
                        if (!deployment.PreflightOverride)
                        {
                            throw new PreflightBlockedException(DeployDetectionReport.BlockedLine(certain));
                        }

                        await LogAsync(target, deployment.Id, DeployDetectionReport.OverriddenLine(certain), cancellationToken);
                    }
                }
            }

            // Plan item 3.44: volumes before the deploy is queued, so the release that starts already has
            // its files mounted; on every deploy, so a volume confirmed after the app was created reaches it.
            await SyncVolumesAsync(project, target, deployTarget, deployment, targetConfig, credentials, cancellationToken);

            // Coolify's /deploy cannot name a commit; it builds whatever the application is pinned
            // to. Nothing pinned it, and its branch was written only at creation, so every Coolify
            // deploy built HEAD of the creation branch: a deploy of another branch built the wrong
            // one, and the commit recorded on this deployment was not necessarily what ran. So the
            // commit is pinned here, immediately before the deploy is queued, and released in the
            // finally below once the deploy has reached a terminal state -- whether it succeeded,
            // failed, or watching it threw -- because the pin is app state that would otherwise
            // freeze every deploy Coolify starts on its own.
            //
            // One deployment's targets run one after another (TriggerAsync chains them with
            // ContinueJobWith), so two targets of this deployment never race on one app's pin. Two
            // separate deployments of one app started close together used to overlap here: the
            // second's pin replaced the first's before the first was queued, so the first built the
            // second's commit, and the first's release then unpinned the second mid-build. They are
            // now serialised per app by the run gate at the top of RunAsync (WaitForRunGateAsync),
            // so by this point no other deployment of this app is between its pin and its release.
            // Not covered: a restore (DeploymentRestoreService.RedeployPinnedAsync) pins and deploys
            // without passing the gate, so a restore started during a deploy can still race on it.
            var commitPinning = provider as IProviderCommitPinning;
            var pinAttempted = false;
            DeploymentStatus status;
            var sequence = 0;
            // Before anything is queued: restarts dated earlier belong to the container this release replaces.
            var deployStartedAt = _time.GetUtcNow();
            try
            {
                // Inside the try: a run cancelled while the pin PATCH is in flight may still have
                // pinned the app, and only the finally below takes that pin off again.
                var pinsCommit = commitPinning is not null && !string.IsNullOrWhiteSpace(deployTarget.ProviderProjectId);
                var commitSha = pinsCommit
                    ? await ResolveDeploymentCommitAsync(project, deployment, target, cancellationToken)
                    : null;

                // Read last, after every writer above (PORT, references, storage), so the snapshot is the
                // environment this release starts with. Before the pin rather than after it (plan 4.36):
                // the pin changes only which commit Coolify builds, and the comparison below has to stop
                // an unchanged release before Coolify's application is touched at all.
                ReleaseHashes? hashes = null;
                if (releaseSettings is not null)
                {
                    hashes = await RecordReleaseFingerprintAsync(
                        target, deployTarget, deployment, credentials, releaseSettings, commitSha, cancellationToken);
                }

                // A corrected proxy port reaches visitors only through a new container: the running one keeps
                // the labels it started with. The notes test app's redeploy corrected 80 to 3000 and then skipped
                // the rebuild as unchanged, so the site kept answering 502.
                if (pinsCommit && !proxyPortCorrected &&
                    await UnchangedSinceLiveReleaseAsync(
                        deployTarget, deployment, target, commitSha, hashes, provider as IProviderContainerHealth, credentials, cancellationToken) is { } unchanged)
                {
                    throw new ReleaseUnchangedException(unchanged);
                }

                if (pinsCommit)
                {
                    pinAttempted = true;
                    await PinCommitAsync(
                        commitPinning!, credentials, deployTarget.ProviderProjectId, deployment, target, commitSha, cancellationToken);
                }

                var response = await provider.TriggerDeploymentAsync(
                    credentials,
                    deployTarget.ProviderProjectId,
                    deployment.Branch,
                    environment,
                    cancellationToken);

                await RecordInLedgerAsync(
                    target.Id, "stage building", ct => _releaseLedger.MarkStageAsync(target.Id, ServiceReleaseStage.Building, ct), cancellationToken);

                target.ProviderDeploymentId = response.DeploymentId;
                target.DeployUrl = response.DeployUrl;
                DetachDeployTargetChanges();
                await _db.Database.ExecuteSqlInterpolatedAsync(
                    $"""
                    UPDATE deployment_targets
                    SET "ProviderDeploymentId" = {target.ProviderDeploymentId}, "DeployUrl" = {target.DeployUrl}
                    WHERE "Id" = {target.Id}
                    """,
                    cancellationToken);

                // The provider's lines continue after DeployAt's own pre-deploy lines. Numbered from 1,
                // they shared sequence numbers with those lines, so a line written just before the
                // trigger (the release snapshot's could-not-read, plan 4.4) sorted into the middle of
                // the build output and pushed the cron lines out of order.
                sequence = await NextSequenceAsync(target.Id, cancellationToken) - 1;
                await foreach (var line in provider.StreamLogsAsync(credentials, response.DeploymentId, cancellationToken))
                {
                    sequence++;
                    await PersistAndBroadcastLogAsync(target, deployment.Id, sequence, line, cancellationToken);
                }

                status = await provider.GetStatusAsync(credentials, response.DeploymentId, cancellationToken);
            }
            finally
            {
                if (pinAttempted)
                {
                    await ReleaseCommitPinAsync(
                        commitPinning!, credentials, deployTarget.ProviderProjectId, deployment, target);
                }
            }

            target.Status = MapStatus(status.Status);
            target.DeployUrl ??= status.DeployUrl;
            target.CompletedAt = DateTimeOffset.UtcNow;

            // Coolify calls a deploy finished once its rolling update ends, even when the new container never
            // became healthy and was removed. The Next.js test app had no old container to fall back to: DeployAt
            // said success and the site served "Site not available" (2026-12-15). Coolify's own line decides.
            if (target.Status == DeploymentStatuses.Success &&
                await _db.DeploymentLogs.AnyAsync(
                    l => l.DeploymentTargetId == target.Id && l.Line.Contains(ReleaseLogMarkers.CoolifyNeverHealthy),
                    cancellationToken))
            {
                target.Status = DeploymentStatuses.Failed;
                sequence++;
                await PersistAndBroadcastLogAsync(
                    target,
                    deployment.Id,
                    sequence,
                    "Coolify finished the deploy, but the new version never passed its health check and was removed, so it is not live.",
                    cancellationToken);
            }
            containerStarted = target.Status == DeploymentStatuses.Success;

            // Before anything below treats the release as live: a crash-looping or exited container is
            // a failed release, and the failure analysis reads the line this writes (plan 4.35).
            if (target.Status == DeploymentStatuses.Success && provider is IProviderContainerHealth containerHealth)
            {
                sequence = await ReportContainerFailureAsync(
                    containerHealth, provider as IProviderRuntimeLogs, credentials, deployTarget, target, deployment, deployStartedAt, sequence, cancellationToken);
            }

            if (target.Status == DeploymentStatuses.Failed && !string.IsNullOrWhiteSpace(status.ErrorMessage))
            {
                sequence++;
                await PersistAndBroadcastLogAsync(target, deployment.Id, sequence, status.ErrorMessage!, cancellationToken);
            }

            // A cron job's task belongs to the app, not to this release: a failed deploy leaves the old
            // container running the tasks, so they are reconciled whichever way the deploy ended — and
            // on every deploy, so a schedule changed or a confirmation withdrawn since the last one
            // reaches the app that already exists (plan item 3.18).
            if (target.Status is DeploymentStatuses.Success or DeploymentStatuses.Failed or DeploymentStatuses.NeedsSettings)
            {
                sequence = await SyncCronJobsAsync(
                    project, target, deployTarget, deployment, targetConfig, credentials, sequence, cancellationToken);
            }

            // A release that never became healthy: Coolify's log of it carries the container's last
            // lines, which is where the app said which port it took. Written before the deployment is
            // finalized, because the failure analysis reads this log and classifies the prefixed line
            // as port_mismatch.
            if (target.Status == DeploymentStatuses.Failed && routedPort is int failedRoutedPort)
            {
                await ReportListeningPortFromDeployLogAsync(target, deployment, failedRoutedPort, cancellationToken);
            }

            // A release Coolify's health gate rolled back never reaches the container check, which reads the
            // live container: the Next.js test app stopped for a missing SESSION_SECRET and ended a plain
            // "Failed" (2026-12-15). Its own words are in this log, so the same reading is made here.
            if (target.Status == DeploymentStatuses.Failed)
            {
                await ReportMissingSettingsFromDeployLogAsync(target, deployment, cancellationToken);
            }

            if ((string.Equals(target.ProviderName, "vercel", StringComparison.OrdinalIgnoreCase) ||
                 (string.Equals(target.ProviderName, ProviderNameValues.Coolify, StringComparison.OrdinalIgnoreCase) &&
                  string.Equals(DeployTargetConfig.Parse(deployTarget.ConfigJson).Role, "website", StringComparison.OrdinalIgnoreCase))) &&
                target.Status == DeploymentStatuses.Success)
            {
                if (string.Equals(target.ProviderName, "vercel", StringComparison.OrdinalIgnoreCase) &&
                    provider is IWebsiteApiProxySupport websiteProxy)
                {
                    try
                    {
                        var stableUrl = await websiteProxy.ResolvePublicWebsiteUrlAsync(
                            credentials,
                            deployTarget.ProviderProjectId,
                            target.DeployUrl,
                            cancellationToken);
                        if (!string.IsNullOrWhiteSpace(stableUrl))
                        {
                            target.DeployUrl = stableUrl;
                        }
                    }
                    catch
                    {
                        // Resolving the stable domain is best-effort; keep the deployment URL on failure.
                    }
                }

                // Post-deploy wiring and verification are advisory: the deploy itself already
                // succeeded, and an exception here must not flip it to failed — that is
                // exactly how a live compose deploy got reported failed after its rollout
                // completed. Log the problem and keep the success.
                try
                {
                    await _frontendEnvironmentWiring.WireServerTargetAfterWebsiteDeployAsync(
                        deployment.Id,
                        target,
                        cancellationToken);

                    var verificationMessages = await _frontendEnvironmentWiring.VerifyWiredEndpointsAsync(
                        deployment.Id,
                        cancellationToken);
                    foreach (var message in verificationMessages)
                    {
                        sequence++;
                        await PersistAndBroadcastLogAsync(target, deployment.Id, sequence, message, cancellationToken);
                    }
                }
                catch (Exception wiringEx) when (wiringEx is not OperationCanceledException)
                {
                    sequence++;
                    await PersistAndBroadcastLogAsync(
                        target,
                        deployment.Id,
                        sequence,
                        $"Post-deploy check could not complete: {wiringEx.Message}",
                        cancellationToken);
                }

                // A compose app's domain can only be attached once Coolify has parsed the compose
                // file, which only happens after a deploy -- so this cannot run at creation time
                // and has to live here instead. A compose app never gets a domain at creation
                // (Coolify rejects it before the first deploy), so its top-level fqdn stays empty
                // forever unless something assigns one -- which is what made Mirqab look deployed
                // while Traefik had no route for it at all: docker_compose_domains, not fqdn, is
                // what the proxy reads for a compose app's routing. A null domain lets the provider
                // derive its own default rather than reading back a field nothing writes; a domain
                // the user actually asked for wins over that default, and used to be discarded
                // because nothing persisted it that far.
                // Idempotent, so it runs on every deploy rather than once -- a domain lost to a
                // labels reset heals on the next redeploy instead of staying broken until noticed.
                var currentConfig = DeployTargetConfig.Parse(deployTarget.ConfigJson);
                if (ShouldAssignComposeDomain(target.ProviderName, currentConfig) &&
                    provider is IComposeDomainAssignment composeDomainAssignment)
                {
                    try
                    {
                        var assignedDomain = await composeDomainAssignment.AssignComposeDomainAsync(
                            credentials,
                            deployTarget.ProviderProjectId!,
                            ResolveComposeDomain(currentConfig, await ProvenDomainsAsync(deployTarget.Id, cancellationToken)),
                            currentConfig.DomainServiceName,
                            deployTarget.CoolifyServerUuid,
                            cancellationToken);

                        if (!string.IsNullOrWhiteSpace(assignedDomain))
                        {
                            // Several proven domains go as one comma-separated list; the deploy's URL is the
                            // primary, which comes first.
                            target.DeployUrl = assignedDomain.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)[0];
                        }
                    }
                    catch (Exception domainEx) when (domainEx is not OperationCanceledException)
                    {
                        sequence++;
                        await PersistAndBroadcastLogAsync(
                            target,
                            deployment.Id,
                            sequence,
                            $"Could not attach this app's domain to its web service: {domainEx.Message}",
                            cancellationToken);
                    }
                }
            }

            // Plan item 6.6: an app on DeployAt's servers gets <app>.deployat.com, its record written at the
            // server it runs on. On every successful deploy rather than at creation, so a record deleted, an
            // app moved to another server, or an address whose check gave up is put right by the next deploy.
            // Advisory like the wiring above: it never fails a deploy that succeeded, and what it did is logged.
            if (target.Status == DeploymentStatuses.Success && _platformDomains is not null)
            {
                string? platformLine;
                try
                {
                    platformLine = await _platformDomains.EnsureOnDeployAsync(deployTarget.Id, cancellationToken);
                }
                catch (Exception platformEx) when (platformEx is not OperationCanceledException)
                {
                    _logger.LogWarning(platformEx, "Could not ensure the platform address of target {TargetId}", deployTarget.Id);
                    platformLine = "Could not set up this app's address on DeployAt's domain this time; the next deploy tries again.";
                }

                if (!string.IsNullOrWhiteSpace(platformLine))
                {
                    sequence++;
                    await PersistAndBroadcastLogAsync(target, deployment.Id, sequence, platformLine, cancellationToken);
                }
            }

            // And whether the container this deploy just started came up cleanly. Catches the
            // failures that need no traffic -- a missing setting throwing before the host is built,
            // which is the shape of every crash-loop this platform has produced.
            if (target.Status == DeploymentStatuses.Success)
            {
                var started = await ReportRuntimeExceptionsAsync(
                    target,
                    deployTarget,
                    deployment,
                    before: false,
                    cancellationToken);

                // The same output, read once: what port the new container said it took.
                if (routedPort is int startedRoutedPort && started is not null)
                {
                    await ReportListeningPortAsync(target, deployment, started.Listening, startedRoutedPort, cancellationToken);
                }
            }
        }
        catch (WorkerSkippedException skippedWorker)
        {
            // Plan item 4.11 (owner decision D-D): the user's own stage holds the worker's stage name.
            // Nothing failed and nothing will change until the user renames it, so the worker is
            // skipped with the reason -- RollUpStatus leaves Skipped out, so the deployment is not
            // partial for it -- rather than failed every deploy.
            target.Status = DeploymentStatuses.Skipped;
            target.CompletedAt = DateTimeOffset.UtcNow;
            await RecordInLedgerAsync(
                target.Id, "skipped", ct => _releaseLedger.RecordSkippedAsync(target.Id, skippedWorker.Message, ct), cancellationToken);
            await LogAsync(target, deployment.Id, skippedWorker.Message, cancellationToken);
        }
        catch (ReleaseUnchangedException unchanged)
        {
            // Plan item 4.36: nothing was built, so nothing went live and nothing failed. Skipped rolls up
            // like "Nothing to deploy" (RollUpStatus leaves it out), and the deploy target keeps pointing
            // at the release that is serving -- the same commit, settings and environment as this run.
            target.Status = DeploymentStatuses.Skipped;
            target.CompletedAt = DateTimeOffset.UtcNow;
            await RecordInLedgerAsync(
                target.Id, "skipped", ct => _releaseLedger.RecordSkippedAsync(target.Id, unchanged.Message, ct), cancellationToken);
            await LogAsync(target, deployment.Id, unchanged.Message, cancellationToken);
        }
        catch (WorkerWaitingForYouException waiting)
        {
            // Plan item 4.30 (owner decision D-C): the worker waits on the user's merge. Its own state,
            // with the pull request as the thing to act on; RollUpStatus leaves it out of success and
            // failure, so the server that went live beside it is not reported partial. Recorded in the
            // ledger as not released in this run, with the line as the reason.
            target.Status = DeploymentStatuses.WaitingForYou;
            target.ActionUrl = waiting.PullRequestUrl;
            target.CompletedAt = DateTimeOffset.UtcNow;
            await RecordInLedgerAsync(
                target.Id, "waiting", ct => _releaseLedger.RecordSkippedAsync(target.Id, waiting.Message, ct), cancellationToken);
            await LogAsync(target, deployment.Id, waiting.Message, cancellationToken);
        }
        catch (PreflightBlockedException blocked)
        {
            // Failed rather than a state of its own: the release did not go live, and the failure
            // analysis reads the marker line as preflight_blocked, which is what offers "Deploy anyway".
            target.Status = DeploymentStatuses.Failed;
            target.CompletedAt = DateTimeOffset.UtcNow;
            await LogAsync(target, deployment.Id, blocked.Message, cancellationToken);
        }
        catch (PlatformComposeRefusedException refused)
        {
            target.Status = DeploymentStatuses.Failed;
            target.CompletedAt = DateTimeOffset.UtcNow;
            await LogAsync(target, deployment.Id, refused.Message, cancellationToken);
        }
        catch (WorkerNotDeployedException notDeployed)
        {
            // Plan item 3.35: a worker that cannot build its own stage is not deployed, and that ends
            // the target as Failed, so the deployment reads as partial. A worker waiting on its pull
            // request is not this case any more (4.30, above); what reaches here has nothing to merge.
            target.Status = DeploymentStatuses.Failed;
            target.CompletedAt = DateTimeOffset.UtcNow;
            await LogAsync(target, deployment.Id, notDeployed.Message, cancellationToken);
        }
        catch (Exception ex)
        {
            target.Status = DeploymentStatuses.Failed;
            target.CompletedAt = DateTimeOffset.UtcNow;

            // Previously the exception was swallowed and only "Something went wrong while
            // publishing" was recorded, which made a pre-deploy failure (e.g. database
            // provisioning throwing before the build even starts) impossible to diagnose.
            // Log the full exception server-side and persist a message that names the cause.
            _logger.LogError(
                ex,
                "Deploy target {TargetId} ({Provider}, {Role}) failed before or during publish for deployment {DeploymentId}.",
                target.Id,
                target.ProviderName,
                DeployTargetConfig.Parse(deployTarget.ConfigJson).Role,
                deployment.Id);

            var userMessage = ex switch
            {
                DeployAIException deployAiException => deployAiException.Message,
                _ => $"Publishing failed before the build started: {ex.Message}"
            };
            await PersistAndBroadcastLogAsync(
                target,
                deployment.Id,
                await NextSequenceAsync(target.Id, cancellationToken),
                userMessage,
                cancellationToken);
        }

        DetachDeployTargetChanges();
        await PersistDeploymentTargetStateAsync(target, cancellationToken);

        if (containerStarted)
        {
            EnqueueRuntimeLogCapture(target);
        }

        // Plan item 4.4 (DD-8): the deploy target's pointer moves only to a release that went live; a
        // failed one leaves production pointing at whatever was serving before it.
        if (target.Status == DeploymentStatuses.Success)
        {
            await RecordInLedgerAsync(target.Id, "promote", ct => _releaseLedger.PromoteAsync(target.Id, ct), cancellationToken);
        }
        else if (target.Status is DeploymentStatuses.Failed or DeploymentStatuses.NeedsSettings)
        {
            await RecordInLedgerAsync(
                target.Id, "stage failed", ct => _releaseLedger.MarkStageAsync(target.Id, ServiceReleaseStage.Failed, ct), cancellationToken);
        }

        await BroadcastStatusAsync(target);
        await FinalizeDeploymentAsync(deployment.Id, cancellationToken);
    }

    /// <summary>
    /// Plan item 4.37: hands the capture of this release's first runtime output to
    /// <see cref="RuntimeLogCaptureJob"/>, after the release's status is saved, so a deploy is marked
    /// live without waiting out the capture window. Coolify only -- the one provider whose container
    /// output can be read. Only after the provider said the container started: after a failed build or
    /// health check, <c>/logs</c> reads the old container (whose health-check failure output Coolify
    /// already wrote into this deploy log as "Container logs:").
    /// </summary>
    private void EnqueueRuntimeLogCapture(DeploymentTarget target)
    {
        if (_backgroundJobs is null ||
            !string.Equals(target.ProviderName, ProviderNameValues.Coolify, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        try
        {
            var deploymentTargetId = target.Id;
            _backgroundJobs.Enqueue<RuntimeLogCaptureJob>(job => job.RunAsync(deploymentTargetId, CancellationToken.None));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not queue the runtime log capture for release {DeploymentTargetId}.", target.Id);
        }
    }

    /// <summary>
    /// Plan item 4.4: one release-ledger write, advisory like every other pre- and post-provider step --
    /// a ledger that could not be written logs a warning and never fails a deploy that otherwise worked.
    /// </summary>
    private async Task RecordInLedgerAsync(
        Guid deploymentTargetId,
        string what,
        Func<CancellationToken, Task> write,
        CancellationToken cancellationToken)
    {
        try
        {
            await write(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not record {What} for release {DeploymentTargetId}.", what, deploymentTargetId);
        }
    }

    internal const string EnvSnapshotUnreadLine =
        "Could not read this app's settings to keep with this release, so going back to it will reuse the settings it has then.";

    /// <summary>
    /// Records what this release pushed (plan item 4.4): the settings sent, the production environment
    /// the app holds now (preview twins are already excluded by the read), encrypted, and the image tag
    /// the provider builds for the pinned commit. An environment that could not be read is said in the
    /// deploy log and recorded as null -- "could not look", never an empty environment.
    /// </summary>
    /// <remarks>Detection provenance per setting (<c>ProvenanceJson</c>) is a follow-up and is not written
    /// here; the run's first target keeps only its GitHub deployment id there (plan 4.9).</remarks>
    private async Task<ReleaseHashes> RecordReleaseFingerprintAsync(
        DeploymentTarget target,
        DeployTarget deployTarget,
        Deployment deployment,
        ProviderCredentials credentials,
        UpdateProviderApplicationConfigRequest settings,
        string? pinnedCommitSha,
        CancellationToken cancellationToken)
    {
        string? settingsHash = null;
        try
        {
            settingsHash = ReleaseFingerprint.SettingsHash(settings);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not fingerprint the settings of release {DeploymentTargetId}.", target.Id);
        }

        string? envHash = null;
        byte[]? snapshot = null;
        try
        {
            var management = _providerManagementFactory.GetManagement(target.ProviderName);
            var env = management is null
                ? null
                : await management.ListEnvVarsAsync(credentials, deployTarget.ProviderProjectId, cancellationToken);

            // A value the provider withholds cannot be put back by going back to this release, so a
            // snapshot missing one is not this release's environment: treated as unread, never as blank.
            if (env is not null && !env.Any(v => v.ValueHidden))
            {
                var values = new SortedDictionary<string, string>(StringComparer.Ordinal);
                foreach (var variable in env)
                {
                    values[variable.Key] = variable.Value ?? string.Empty;
                }

                envHash = ReleaseFingerprint.EnvHash(values);
                snapshot = _encryption.Encrypt(System.Text.Json.JsonSerializer.Serialize(values));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not read the environment of release {DeploymentTargetId}.", target.Id);
            envHash = null;
            snapshot = null;
        }

        if (snapshot is null)
        {
            await LogAsync(target, deployment.Id, EnvSnapshotUnreadLine, cancellationToken);
        }

        var imageTag = ReleaseFingerprint.ImageTag(deployTarget.ProviderProjectId, pinnedCommitSha);
        await RecordInLedgerAsync(
            target.Id,
            "fingerprint",
            ct => _releaseLedger.RecordFingerprintAsync(target.Id, settingsHash, envHash, snapshot, imageTag, ct),
            cancellationToken);
        return new ReleaseHashes(settingsHash, envHash);
    }

    /// <summary>
    /// An app that stores files needs a bucket before it meets its first upload. Left to the user to notice
    /// and ask for, it does not happen: the app falls back to the container filesystem, accepts the upload,
    /// reports success, and loses the file on the next deploy. Reads the repository and provisions when the
    /// evidence says so. Advisory: a bucket that cannot be created must not fail a deploy that would
    /// otherwise succeed, but every outcome that matters ends up in the deploy log the user reads.
    /// </summary>
    private async Task EnsureObjectStorageAsync(
        Project project,
        DeployTarget deployTarget,
        DeploymentTarget target,
        Deployment deployment,
        CancellationToken cancellationToken)
    {
        try
        {
            var storage = await _objectStorageAutoProvisioner.EnsureAsync(
                project, deployTarget, deployment.GitCommitSha ?? deployment.Branch, cancellationToken);

            if (!string.IsNullOrWhiteSpace(storage.Message))
            {
                await PersistAndBroadcastLogAsync(
                    target,
                    deployment.Id,
                    await NextSequenceAsync(target.Id, cancellationToken),
                    storage.Message,
                    cancellationToken);
            }
        }
        catch (Exception storageEx) when (storageEx is not OperationCanceledException)
        {
            _logger.LogWarning(
                storageEx,
                "Object storage check failed for target {TargetId}; continuing.",
                target.Id);
        }
    }

    /// <summary>What a release's fingerprint came to; a null is "could not tell", never "none".</summary>
    private sealed record ReleaseHashes(string? SettingsHash, string? EnvHash);

    /// <summary>
    /// The way past a skipped unchanged release: the service Restart in Settings POSTs Coolify's /deploy
    /// directly, outside this runner, so it rebuilds without being compared.
    /// </summary>
    internal const string UnchangedReleaseHint = " To rebuild it anyway, use Restart on this service in Settings.";

    internal static string UnchangedReleaseLine(string commitSha) =>
        $"Nothing changed since the live release {Releases.ReleaseRollbackService.Short(commitSha)}: "
        + "same commit, settings and environment, so DeployAt did not rebuild." + UnchangedReleaseHint;

    /// <summary>
    /// Plan item 4.36 (doc 14 DD-14, second half): the line that skips this run when its commit, settings
    /// and environment are exactly the live release's, or null when it must deploy. Rebuilding an
    /// identical release put the app through a build and a rolling restart for nothing, and recorded a
    /// "new" release indistinguishable from the one it replaced.
    /// </summary>
    /// <remarks>
    /// Only equality proven on all three counts skips. An unknown on either side -- a commit that could
    /// not be resolved, an environment that could not be read, a live release recorded before
    /// fingerprints existed -- is "could not compare", and deploys. A current release that is not a
    /// successful live one is not what is serving, so there is nothing to be unchanged from. A rollback
    /// and a "Deploy anyway" run are the user asking for this build, and are never skipped.
    /// </remarks>
    private async Task<string?> UnchangedSinceLiveReleaseAsync(
        DeployTarget deployTarget,
        Deployment deployment,
        DeploymentTarget target,
        string? commitSha,
        ReleaseHashes? hashes,
        IProviderContainerHealth? containerHealth,
        ProviderCredentials credentials,
        CancellationToken cancellationToken)
    {
        if (deployment.PreflightOverride ||
            string.Equals(deployment.TriggeredBy, DeploymentTriggeredByValues.Rollback, StringComparison.Ordinal))
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(commitSha) ||
            hashes is null ||
            string.IsNullOrWhiteSpace(hashes.SettingsHash) ||
            string.IsNullOrWhiteSpace(hashes.EnvHash))
        {
            return null;
        }

        try
        {
            var currentId = await _db.DeployTargets
                .AsNoTracking()
                .Where(t => t.Id == deployTarget.Id)
                .Select(t => t.CurrentReleaseId)
                .FirstOrDefaultAsync(cancellationToken);
            if (currentId is not { } releaseId || releaseId == target.Id)
            {
                return null;
            }

            var live = await _db.DeploymentTargets
                .AsNoTracking()
                .Where(r => r.Id == releaseId)
                .Select(r => new { r.Status, r.Stage, r.SettingsHash, r.EnvHash, r.Deployment.GitCommitSha })
                .FirstOrDefaultAsync(cancellationToken);

            if (live is null ||
                live.Status != DeploymentStatuses.Success ||
                live.Stage != ServiceReleaseStageValues.Live ||
                string.IsNullOrWhiteSpace(live.GitCommitSha) ||
                string.IsNullOrWhiteSpace(live.SettingsHash) ||
                string.IsNullOrWhiteSpace(live.EnvHash))
            {
                return null;
            }

            var unchanged = string.Equals(live.GitCommitSha, commitSha, StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(live.SettingsHash, hashes.SettingsHash, StringComparison.Ordinal) &&
                            string.Equals(live.EnvHash, hashes.EnvHash, StringComparison.Ordinal);
            if (!unchanged)
            {
                return null;
            }

            // The record says live; the app may not be. The Go test app's crash-looping release was recorded
            // live, and every Publish after it was skipped as unchanged (2026-12-15). An app that is not
            // running is not what is serving, so the run deploys and says why.
            if (await NotRunningAsync(containerHealth, credentials, deployTarget, cancellationToken) is { } rawStatus)
            {
                await LogAsync(target, deployment.Id,
                    $"Nothing changed since the live release {Releases.ReleaseRollbackService.Short(commitSha)}, but it is not running "
                    + $"(Coolify reports it as {rawStatus}), so DeployAt deploys it again rather than skipping it.",
                    cancellationToken);
                return null;
            }

            return UnchangedReleaseLine(commitSha);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Could not compare, so it deploys: a rebuild nobody needed costs less than a skip nobody asked for.
            _logger.LogWarning(ex, "Could not compare release {DeploymentTargetId} with the live release.", target.Id);
            return null;
        }
    }

    /// <summary>
    /// The provider's status for an app that is restarting, exited or degraded; null when it is running or
    /// its state could not be read -- an unread state keeps the comparison's answer.
    /// </summary>
    private async Task<string?> NotRunningAsync(
        IProviderContainerHealth? containerHealth,
        ProviderCredentials credentials,
        DeployTarget deployTarget,
        CancellationToken cancellationToken)
    {
        if (containerHealth is null || string.IsNullOrWhiteSpace(deployTarget.ProviderProjectId))
        {
            return null;
        }

        try
        {
            var reading = await containerHealth.ReadContainerHealthAsync(credentials, deployTarget.ProviderProjectId, cancellationToken);
            return reading.Readable &&
                   (reading.State is ContainerRunState.Restarting or ContainerRunState.Exited or ContainerRunState.Degraded ||
                    reading.RestartLimitReached == true)
                ? reading.RawStatus
                : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not read whether the live release of target {TargetId} is running.", deployTarget.Id);
            return null;
        }
    }

    /// <summary>
    /// Puts the project's confirmed cron jobs on the Coolify app that runs their code, and names on the
    /// run's first target every confirmed cron job that has no such app. Advisory: never throws, never
    /// changes the target's status; returns the log sequence after the lines it wrote.
    /// </summary>
    private async Task<int> SyncCronJobsAsync(
        Project project,
        DeploymentTarget target,
        DeployTarget deployTarget,
        Deployment deployment,
        DeployTargetConfig targetConfig,
        ProviderCredentials credentials,
        int sequence,
        CancellationToken cancellationToken)
    {
        var lines = new List<string>();
        try
        {
            var services = await _db.Services.AsNoTracking()
                .Where(s => s.ProjectId == project.Id)
                .ToListAsync(cancellationToken);
            var serviceById = services.ToDictionary(s => s.Id);
            Service? ServiceOf(DeployTarget t) =>
                t.ServiceId is { } id && serviceById.TryGetValue(id, out var service) ? service : null;
            var crons = services
                .Where(s => string.Equals(s.Kind, ServiceKindValues.Cron, StringComparison.Ordinal))
                .OrderBy(s => s.Name, StringComparer.Ordinal)
                .ToList();
            var targets = project.DeployTargets.ToList();
            static bool OnCoolify(DeployTarget t) =>
                string.Equals(t.ProviderName, ProviderNameValues.Coolify, StringComparison.OrdinalIgnoreCase);

            // Once per run, not once per target: a cron job with nowhere to run is the project's news.
            if (crons.Any(c => c.ConfirmedAt is not null) &&
                await IsFirstTargetOfRunAsync(target, deployment, targets, cancellationToken))
            {
                foreach (var cron in crons.Where(c => c.ConfirmedAt is not null))
                {
                    var owner = CronTaskSync.OwnerOf(targets, ServiceOf, cron.UnitPath);
                    if (owner is null || !OnCoolify(owner))
                    {
                        lines.Add($"Cron job '{cron.Name}' has no app to run in on Coolify.");
                    }
                }
            }

            var runsCode = DeploymentPartRoles.Is(targetConfig.Role, DeploymentPartRoles.Server) ||
                           DeploymentPartRoles.Is(targetConfig.Role, DeploymentPartRoles.Worker);
            if (OnCoolify(deployTarget) && runsCode)
            {
                // Only the unit's owner schedules its crons: syncing every server of the unit would run
                // each job once per app. Another app in the unit, or one whose unit has no cron at all,
                // is synced against an empty set, which only removes tasks DeployAt made there before.
                // An app whose unit is unknown could take a cron it does not own, and removing every
                // task on it would be as wrong: the sync itself declines when the project declares
                // crons and says so in one line ("does not know which part..."), so the deploy log
                // never reads as if nothing was looked at.
                var own = ServiceOf(deployTarget);
                var sync = own is null ||
                    CronTaskSync.OwnerOf(targets, ServiceOf, own.UnitPath)?.Id == deployTarget.Id ||
                    !crons.Any(c => CronTaskSync.SameUnit(c.UnitPath, own.UnitPath));
                if (sync)
                {
                    var result = await _cronTasks.SyncAsync(project, deployTarget, credentials, cancellationToken);
                    lines.AddRange(result.LogLines);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // The exception text stays in the server log: a provider's response can carry a token.
            _logger.LogWarning(ex, "Cron sync failed for deploy target {TargetId}", deployTarget.Id);
            lines.Add($"Could not schedule cron jobs: {CronTaskSync.Describe(ex)}.");
        }

        foreach (var line in lines)
        {
            sequence++;
            await PersistAndBroadcastLogAsync(target, deployment.Id, sequence, line, cancellationToken);
        }

        return sequence;
    }

    /// <summary>
    /// Ensures the confirmed volumes of a Coolify server or worker and applies the volume removals the
    /// user approved (plan item 3.44). Advisory: never throws, never changes the target's status; every
    /// line the sync returns goes to the deploy log. A website is rebuilt from the repository on every
    /// deploy and has no volume; a compose app's volumes are Coolify's, read from its compose file, and
    /// adding them a second time would mount two volumes at one path.
    /// </summary>
    private async Task SyncVolumesAsync(
        Project project,
        DeploymentTarget target,
        DeployTarget deployTarget,
        Deployment deployment,
        DeployTargetConfig targetConfig,
        ProviderCredentials credentials,
        CancellationToken cancellationToken)
    {
        var runsCode = DeploymentPartRoles.Is(targetConfig.Role, DeploymentPartRoles.Server) ||
                       DeploymentPartRoles.Is(targetConfig.Role, DeploymentPartRoles.Worker);
        if (!runsCode ||
            targetConfig.IsComposeTarget ||
            string.IsNullOrWhiteSpace(deployTarget.ProviderProjectId) ||
            !string.Equals(deployTarget.ProviderName, ProviderNameValues.Coolify, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        // The sync saves through this job's context; the steps before it changed the tracked deploy
        // target for this deploy only (DD-7), and that must not be written by the sync's save.
        DetachDeployTargetChanges();

        IReadOnlyList<string> lines;
        try
        {
            lines = await _volumes.SyncAsync(project, deployTarget, credentials, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // The exception text stays in the server log: a provider's response can carry a token.
            _logger.LogWarning(ex, "Volume sync failed for deploy target {TargetId}", deployTarget.Id);
            lines = [$"Could not check volumes: {AppModel.CronTaskSync.Describe(ex)}."];
        }

        foreach (var line in lines)
        {
            await PersistAndBroadcastLogAsync(
                target,
                deployment.Id,
                await NextSequenceAsync(target.Id, cancellationToken),
                line,
                cancellationToken);
        }
    }

    /// <summary>
    /// Whether <paramref name="target"/> is the run's first deployable target, by when its deploy target
    /// was configured. Database and storage targets are left out: they never reach the provider deploy.
    /// </summary>
    private async Task<bool> IsFirstTargetOfRunAsync(
        DeploymentTarget target,
        Deployment deployment,
        IReadOnlyList<DeployTarget> targets,
        CancellationToken cancellationToken)
    {
        var inRun = await _db.DeploymentTargets.AsNoTracking()
            // A target a push skipped (plan 3.46) never runs, so it cannot be the one that writes
            // the once-per-run lines; counting it left them written by no target at all.
            .Where(t => t.DeploymentId == deployment.Id && t.Status != DeploymentStatuses.Skipped)
            .Select(t => new { t.Id, t.DeployTargetId })
            .ToListAsync(cancellationToken);
        var configured = targets.ToDictionary(t => t.Id);
        var first = inRun
            .Where(t => configured.TryGetValue(t.DeployTargetId, out var dt) &&
                        DeployTargetConfig.Parse(dt.ConfigJson).IsDeployableTarget)
            .OrderBy(t => configured[t.DeployTargetId].CreatedAt)
            .ThenBy(t => t.Id)
            .FirstOrDefault();
        return first?.Id == target.Id;
    }

    private const string RunGateWaitingLinePrefix = "Waiting for the deploy of this app that started at ";

    /// <summary>
    /// Waits until no other deployment of this target's app is running, then claims it. Returns
    /// false when the target must not run: cancelled while waiting, or still blocked after
    /// <see cref="DeployRunGateOptions.MaxWait"/> (then it is marked failed and the deployment
    /// finalized).
    /// </summary>
    /// <remarks>
    /// Two deploys of one Coolify app at once race on the app's single pinned commit, and two new
    /// containers could each run the app's migrations (doc 14, DD-14). The wait happens here, inside
    /// the Hangfire job, blocking its worker, rather than by rescheduling the job: TriggerAsync chains
    /// one deployment's targets with ContinueJobWith, and a job that returned early to retry later
    /// would count as finished and let the next target of the chain start out of order.
    /// Waiting is never silent: the first time this target is blocked, the deploy log says on what.
    /// <para>
    /// The cost, accepted for now: each waiting deploy holds a Hangfire worker for up to MaxWait, so a
    /// burst of deploys of one app can occupy workers other apps' deploys and the recurring jobs
    /// need; and a run left in_progress by a worker that died blocks its app's later deploys until
    /// StaleAfter, each failing after MaxWait, where before they would have started.
    /// </para>
    /// </remarks>
    private async Task<bool> WaitForRunGateAsync(
        DeploymentTarget target,
        Deployment deployment,
        CancellationToken cancellationToken)
    {
        var waitStarted = _time.GetUtcNow();
        var toldUser = false;
        while (true)
        {
            var currentStatus = await _db.DeploymentTargets
                .AsNoTracking()
                .Where(t => t.Id == target.Id)
                .Select(t => t.Status)
                .FirstAsync(cancellationToken);
            if (currentStatus == DeploymentStatuses.Cancelled)
            {
                return false;
            }

            var claim = await _runGate.ClaimAsync(target.Id, cancellationToken);
            if (claim.Claimed)
            {
                await _db.Entry(target).ReloadAsync(cancellationToken);
                return true;
            }

            if (claim.BlockingDeploymentId is null)
            {
                // Not claimable and nothing in the way: the target was cancelled between the two
                // reads above, or another copy of this job already started or finished it. Either
                // way it is not this run's to touch.
                return false;
            }

            if (!toldUser)
            {
                toldUser = true;
                // Once per target, not per run of this method: Hangfire can run this job on a second
                // worker while the first is still waiting here, and the user should read one line.
                var alreadyTold = await _db.DeploymentLogs
                    .AsNoTracking()
                    .AnyAsync(l => l.DeploymentTargetId == target.Id && l.Line.StartsWith(RunGateWaitingLinePrefix), cancellationToken);
                if (!alreadyTold)
                {
                    await LogAsync(
                        target,
                        deployment.Id,
                        $"{RunGateWaitingLinePrefix}{claim.BlockingStartedAt:u} " +
                        $"(deployment {claim.BlockingDeploymentId.Value.ToString()[..8]}) to finish: two deploys " +
                        "of one app at once would build over each other.",
                        cancellationToken);
                }
            }

            if (_time.GetUtcNow() - waitStarted >= _runGateOptions.MaxWait)
            {
                target.Status = DeploymentStatuses.Failed;
                target.CompletedAt = _time.GetUtcNow();
                await LogAsync(
                    target,
                    deployment.Id,
                    $"Another deploy of this app was still running after {(int)_runGateOptions.MaxWait.TotalMinutes} minutes, " +
                    "so this one did not start. Deploy again once it finishes.",
                    cancellationToken);
                await PersistDeploymentTargetStateAsync(target, cancellationToken);
                await RecordInLedgerAsync(
                    target.Id, "stage failed", ct => _releaseLedger.MarkStageAsync(target.Id, ServiceReleaseStage.Failed, ct), cancellationToken);
                await BroadcastStatusAsync(target);
                await FinalizeDeploymentAsync(deployment.Id, cancellationToken);
                return false;
            }

            await Task.Delay(_runGateOptions.PollInterval, _time, cancellationToken);
        }
    }

    /// <summary>
    /// Offers the update to DeployAt's Dockerfile for a compose app's .NET server as a pull request, and says
    /// in the deploy log what it found: a pull request to merge, nothing to do, or why it could not look.
    /// </summary>
    private async Task ProposeComposeServerDockerfileAsync(
        Data.Entities.Project project,
        DeployTarget deployTarget,
        DeploymentTarget target,
        Deployment deployment,
        CancellationToken cancellationToken)
    {
        var parts = project.GitHubRepoFullName.Split('/', 2, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2)
        {
            return;
        }

        // The server half, not the target's own binding: a compose target binds to its website (the
        // folder that faces the browser), and Internhub's first try here found that Angular unit and
        // nothing to regenerate. DetectAsync, so the server-half binding is never stored on the target.
        var gitRef = deployment.GitCommitSha ?? deployment.Branch;
        var detection = await _detection.DetectAsync(project, gitRef, cancellationToken);
        if (detection.Result is null || detection.Snapshot is null)
        {
            await LogAsync(target, deployment.Id,
                $"DeployAt could not check this app's Dockerfile for updates: {detection.FailureReason ?? $"the repository could not be read at {gitRef}"}.",
                cancellationToken);
            return;
        }

        var (unit, undecided) = DetectionUnitBinding.Bind(
            BoundUnitLayoutSource.ServerBinding(DeployTargetConfig.Parse(deployTarget.ConfigJson)), detection.Result);
        var snapshot = detection.Snapshot;
        if (unit is null)
        {
            await LogAsync(target, deployment.Id,
                $"DeployAt could not check this app's Dockerfile for updates: it could not tell which app the server is ({undecided}).",
                cancellationToken);
            return;
        }

        if (!DotnetUnitBuild.IsDotnetManifest(unit.ManifestPath))
        {
            return;
        }

        var user = await _db.Users.FirstAsync(u => u.Id == project.UserId, cancellationToken);
        var githubToken = _encryption.Decrypt(user.GitHubTokenEncrypted);

        string? declined = null;
        var result = await _serverDockerfileProvisioner.ProposeDockerfileForUnitAsync(
            githubToken, parts[0], parts[1], deployment.Branch, unit, snapshot, cancellationToken, reason => declined = reason);

        var line = result switch
        {
            { Outcome: DockerfileProvisionOutcome.Proposed, PullRequestUrl: { } url } =>
                $"DeployAt's Dockerfile for this app's server is out of date, and this app builds your branch as it is, so "
                + $"the update waits in pull request #{result.PullRequestNumber}: {url}. Merge it, then deploy again; until then "
                + "this deploy builds the Dockerfile as it was.",
            { Notice: { } notice } => notice,
            null when declined is not null => $"DeployAt did not check this app's Dockerfile for updates: {declined}.",
            _ => null
        };
        if (line is not null)
        {
            await LogAsync(target, deployment.Id, line, cancellationToken);
        }
    }

    /// <summary>
    /// Rewrites the generated Dockerfile for a .NET server so the current generator's output is
    /// what actually gets built — unless the Dockerfile there is the user's, which is kept and
    /// built from. Returns null for a server with no csproj.
    /// </summary>
    /// <remarks>
    /// Built from the unit detection bound to this target at the deployment's pinned commit (plan
    /// item 1.16). The configured folders used to decide it: an API referencing
    /// <c>../../shared/Lib</c> was built from its own folder, which cannot see <c>shared/</c>, and
    /// failed restore on every deploy (D7). Until plan item 1.41 they were still the fallback whenever
    /// detection could not decide, read through the layout resolver -- the same guess, arriving by a
    /// second door. Now no unit means no Dockerfile: the target builds with its current settings, and
    /// the deploy log says why in one line, because "could not look" must not pass for an answer.
    /// Advisory either way; it never fails the deploy.
    /// </remarks>
    private async Task<ServerDockerfileResult?> EnsureServerDockerfileAsync(
        Data.Entities.Project project,
        DeployTarget serverTarget,
        DeploymentTarget target,
        Deployment deployment,
        CancellationToken cancellationToken)
    {
        var parts = project.GitHubRepoFullName.Split('/', 2, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2)
        {
            return null;
        }

        // Read before detection runs: detection may store a new unit binding on the target.
        var config = DeployTargetConfig.Parse(serverTarget.ConfigJson);

        var (detection, undecided) = await DetectServerUnitAsync(project, serverTarget, deployment, cancellationToken);
        if (detection is not { Unit: { } unit, Snapshot: { } snapshot })
        {
            // Null for a server detection found is not .NET: nothing to generate and nothing to say. A
            // server configured as another runtime (node, python...) would never get a generated
            // Dockerfile either, so a detection that could not decide is no news for it.
            if (undecided is not null && MightGetAGeneratedDockerfile(config.Framework))
            {
                await LogAsync(
                    target,
                    deployment.Id,
                    $"No Dockerfile was generated: DeployAt could not tell which app this target is ({undecided}). "
                    + KeepsItsCurrentSettings,
                    cancellationToken);
            }

            return null;
        }

        var user = await _db.Users.FirstAsync(u => u.Id == project.UserId, cancellationToken);
        var githubToken = _encryption.Decrypt(user.GitHubTokenEncrypted);

        await LogAsync(target, deployment.Id, DescribeBoundBuild(unit), cancellationToken);

        // Plan item 3.33: the workers that run this server's code get a stage each in its Dockerfile,
        // read fresh every deploy so a worker added or removed since the last one reaches the file now.
        var services = await _db.Services.AsNoTracking()
            .Where(s => s.ProjectId == project.Id)
            .ToListAsync(cancellationToken);
        var workers = WorkerStages.For(services.FirstOrDefault(s => s.Id == serverTarget.ServiceId), services);

        string? declined = null;
        // Where the target last built from (plan item 2.15): only the stored config knows, and without
        // it DeployAt's Dockerfile at the old context is left behind for good when the context moves.
        var result = await _serverDockerfileProvisioner.EnsureDockerfileForUnitAsync(
            githubToken, parts[0], parts[1], deployment.Branch, unit, snapshot, cancellationToken,
            reason => declined = reason,
            previousDockerfilePath: GeneratedDockerfileMove.PreviousPath(config),
            otherUnitsDockerfilePaths: GeneratedDockerfileMove.OtherUnitsDockerfiles(detection.Result, unit),
            workerStages: workers);

        // A bound path that declines must not leave the user's log at "Building X from Y" with nothing
        // after it. It no longer falls back to the configured folders either (plan item 1.41).
        if (result is null)
        {
            await LogAsync(
                target,
                deployment.Id,
                $"No Dockerfile was generated: DeployAt could not build {unit.ManifestPath} from the detected project "
                + $"({declined ?? "no reason was given"}). " + KeepsItsCurrentSettings,
                cancellationToken);
            return null;
        }

        await LogWorkerStagesAsync(target, deployment.Id, result, workers, cancellationToken);

        // A context that moved used to leave DeployAt's Dockerfile at the old one in the repository,
        // where nothing built it and the user could not tell which of two generated files Coolify used.
        // Since plan item 2.15 the provisioner deletes it in the commit that writes the new one; the
        // line says which happened. A file it kept (the user's, another app's, unreadable) stays named.
        var builds = InDirectory(RepositoryPath.Normalize(result.BaseDirectory) ?? string.Empty, result.DockerfileLocation.TrimStart('/'));
        if (config.BuildContextDirectory is not null &&
            RepositoryPath.Normalize(config.BuildContextDirectory) is { } previous &&
            RepositoryPath.Normalize(result.BaseDirectory) is { } chosen &&
            !string.Equals(previous, chosen, StringComparison.Ordinal))
        {
            await LogAsync(
                target,
                deployment.Id,
                $"The build context moved from {DisplayDirectory(previous)} to {DisplayDirectory(chosen)}. "
                + (result.RemovedDockerfilePath is { } removed
                    ? $"DeployAt removed its old Dockerfile at {removed} in the same commit; "
                    : $"Any Dockerfile DeployAt generated at {InDirectory(previous, "Dockerfile")} is left in place and no longer built; ")
                + $"Coolify now builds {builds}.",
                cancellationToken);
        }
        else if (result.RemovedDockerfilePath is { } removed)
        {
            await LogAsync(
                target,
                deployment.Id,
                $"DeployAt removed its old Dockerfile at {removed}, which the build no longer uses; Coolify builds {builds}.",
                cancellationToken);
        }

        return result;
    }

    /// <summary>
    /// What the server's Dockerfile does for its workers (plan item 3.33), one line each way: the stages
    /// DeployAt's file builds, or the ones a user's file lacks and DeployAt will not add.
    /// </summary>
    private async Task LogWorkerStagesAsync(
        DeploymentTarget target,
        Guid deploymentId,
        ServerDockerfileResult result,
        IReadOnlyList<DockerfileProcessStages.ProcessStage> workers,
        CancellationToken cancellationToken)
    {
        // Both lists are in worker-name order, so a stage pairs with its worker by position; the stage
        // name alone is not enough, because Apply suffixes one whose slug collides with another's.
        if (result.WorkerStages is { Count: > 0 } stages && result.Outcome != DockerfileProvisionOutcome.UserOwned)
        {
            var described = stages.Count == workers.Count
                ? stages.Select((stage, i) => $"{stage} for the worker '{workers[i].ServiceName}'")
                : stages;
            await LogAsync(
                target,
                deploymentId,
                $"DeployAt's Dockerfile for this server also builds {string.Join(", ", described)}.",
                cancellationToken);
        }

        if (result.MissingWorkerStages is { Count: > 0 } missing)
        {
            var named = missing.Select(stage =>
                workers.FirstOrDefault(w => DockerfileProcessStages.StageNameAmong(workers, w.ServiceName) == stage) is { } worker
                    ? $"'{worker.ServiceName}' ({stage})"
                    : stage);
            await LogAsync(
                target,
                deploymentId,
                $"Your Dockerfile has no stage for the worker(s) {string.Join(", ", named)}; DeployAt will not change it. "
                + "The worker waits until a stage is added (DeployAt opens a pull request for it when the worker deploys).",
                cancellationToken);
        }
    }

    /// <summary>How a worker builds its own stage of its server's Dockerfile (plan item 3.35).</summary>
    /// <param name="Stage">The build target, <see cref="DockerfileProcessStages.StageName"/> of the worker's service.</param>
    /// <param name="RepositoryPath">The Dockerfile's path in the repository, for reading it and for the log.</param>
    /// <param name="DockerfilePath">What the server's config sync sends as the Dockerfile location.</param>
    /// <param name="BuildContextDirectory">The server's recorded build context, when it has one.</param>
    /// <param name="RootDirectory">The server's root directory, the base directory when no context is recorded.</param>
    private sealed record WorkerStageBuild(
        string Stage,
        string RepositoryPath,
        string? DockerfilePath,
        string? BuildContextDirectory,
        string? RootDirectory);

    /// <summary>A worker this run must not deploy; the message is the deploy log's line saying why.</summary>
    private sealed class WorkerNotDeployedException(string message) : Exception(message);

    /// <summary>A worker this run skips on purpose (plan item 4.11): its stage name is a stage the user
    /// wrote. The message is the deploy log's line and the target's skip reason.</summary>
    private sealed class WorkerSkippedException(string message) : Exception(message);

    /// <summary>A run whose commit, settings and environment are the live release's (plan item 4.36).
    /// The message is the deploy log's line and the ledger's skip reason.</summary>
    private sealed class ReleaseUnchangedException(string message) : Exception(message);

    /// <summary>A worker waiting on the user to merge the pull request that adds its stage (plan item
    /// 4.30, owner decision D-C). The message is the deploy log's line; <paramref name="pullRequestUrl"/>
    /// becomes the target's <c>ActionUrl</c>.</summary>
    private sealed class WorkerWaitingForYouException(string message, string pullRequestUrl) : Exception(message)
    {
        public string PullRequestUrl { get; } = pullRequestUrl;
    }

    /// <summary>A deploy stopped before the provider builds, because a preflight finding makes it certain
    /// to fail and the user did not choose "Deploy anyway" (owner decision D-I). The message is the deploy
    /// log's line.</summary>
    private sealed class PreflightBlockedException(string message) : Exception(message);

    /// <summary>A compose file on DeployAt's servers that joins a network outside its own (review of 6.2). Never overridable.</summary>
    private sealed class PlatformComposeRefusedException(string message) : Exception(message);

    /// <summary>
    /// Why a platform compose deploy must not go ahead, or null when its compose file keeps to networks of
    /// its own. Reads the file at the commit being deployed, from the same place Coolify reads it.
    /// </summary>
    private async Task<string?> PlatformComposeNetworkRefusalAsync(
        Data.Entities.Project project,
        Deployment deployment,
        DeployTargetConfig config,
        CancellationToken cancellationToken)
    {
        // Relative to the repository root, as Coolify reads it (a compose app's base directory is always
        // "/"). RootDirectory is the website half's folder: joining it made the first live platform deploy
        // (Internhub, 2026-12-11) look for src/frontend/internhub-web/docker-compose.coolify.yml and refuse
        // the app as unreadable -- the third reader to make this mistake, after the env scan and the sync.
        var path = config.ComposeFileLocation!.Trim().Trim('/');
        var buildRef = deployment.GitCommitSha ?? deployment.Branch;
        var parts = project.GitHubRepoFullName.Split('/', 2, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

        string? content = null;
        string? unread = null;
        if (parts.Length != 2)
        {
            unread = "the project's repository is not recorded as owner/name";
        }
        else
        {
            try
            {
                var user = await _db.Users.FirstAsync(u => u.Id == project.UserId, cancellationToken);
                content = await _gitHubService.GetFileContentAsync(
                    _encryption.Decrypt(user.GitHubTokenEncrypted), parts[0], parts[1], path, buildRef, cancellationToken);
                unread = content is null ? "it is not in the repository at this commit" : null;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Could not read {Path} at {Ref} to check its networks.", path, buildRef);
                unread = $"GitHub did not answer ({ex.GetType().Name})";
            }
        }

        var escapes = unread is null ? ComposeFileReader.ReadNetworkEscapes(content) : null;
        if (unread is not null || escapes!.IsInconclusive)
        {
            return $"DeployAt could not read your compose file {path} to check which networks it joins " +
                   $"({unread ?? escapes!.ParseError}), so it did not deploy it to its servers, where other people's apps also run. " +
                   "Nothing that is running was changed; publish again to retry.";
        }

        if (escapes.Escapes.Count == 0)
        {
            return null;
        }

        return $"Your compose file {path} connects to networks outside your app: {string.Join("; ", escapes.Escapes)}. " +
               "On DeployAt's servers other people's apps run on the same machine, and that would let them reach yours " +
               "(or yours reach theirs), so DeployAt did not deploy it. Remove those lines (DeployAt connects your " +
               "services to each other and to your private network itself), then publish again. Nothing that is running was changed.";
    }

    private static string WorkerStageUserOwnedLine(string stage, string name) =>
        $"Your Dockerfile already has its own stage named '{stage}', so DeployAt left it as it is and did not deploy the worker '{name}': "
        + "building that stage might run something other than the worker's command. Rename or remove that stage to let DeployAt add the worker's own, then redeploy.";

    /// <summary>
    /// The worker's stage of its server's Dockerfile, or null when its server does not build from a
    /// Dockerfile (or it has none on the same unit) and the worker deploys on its own start command.
    /// Throws <see cref="WorkerNotDeployedException"/> when the server builds from a Dockerfile that
    /// has no stage for this worker at the commit this deploy builds -- or that could not be read --
    /// because deploying it anyway would run a second copy of the web server.
    /// </summary>
    /// <remarks>
    /// The server is found by the rule <c>AppReconcileService.TemplateFor</c> copied the worker by: a
    /// Coolify server-role target whose service has the worker service's unit. The file is read at
    /// <c>deployment.GitCommitSha</c>: the deploy order runs the server first (3.10), and its Dockerfile
    /// step re-pinned the deployment to the commit holding this deploy's stages.
    /// </remarks>
    private async Task<(WorkerStageBuild? Stage, (TargetDetection? Detection, CoolifyUnitBuild? Build)? Unit)> ResolveWorkerStageAsync(
        Data.Entities.Project project,
        DeployTarget workerTarget,
        DeploymentTarget target,
        Deployment deployment,
        DeployTargetConfig workerConfig,
        CancellationToken cancellationToken)
    {
        if (workerTarget.ServiceId is not { } workerServiceId)
        {
            return (null, null);
        }

        var services = await _db.Services.AsNoTracking()
            .Where(s => s.ProjectId == project.Id)
            .ToListAsync(cancellationToken);
        var servicesById = services.ToDictionary(s => s.Id);
        if (!servicesById.TryGetValue(workerServiceId, out var workerService))
        {
            return (null, null);
        }

        Service? serverService = null;
        var server = project.DeployTargets.FirstOrDefault(t =>
            t.Id != workerTarget.Id
            && string.Equals(t.ProviderName, ProviderNameValues.Coolify, StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(t.ProviderProjectId)
            && DeploymentPartRoles.Is(DeployTargetConfig.Parse(t.ConfigJson).Role, DeploymentPartRoles.Server)
            && t.ServiceId is { } id
            && servicesById.TryGetValue(id, out serverService)
            && serverService.Id != workerService.Id
            && string.Equals(serverService.UnitPath ?? string.Empty, workerService.UnitPath ?? string.Empty, StringComparison.Ordinal));
        if (server is null || serverService is null)
        {
            return (null, null);
        }

        // The name Apply wrote for this worker among its server's workers, not the bare slug: two
        // names that slug alike get -2, -3 in the file, and the bare name would build the other's stage.
        var workerStages = WorkerStages.For(serverService, services);
        var stage = DockerfileProcessStages.StageNameAmong(workerStages, workerService.Name);
        var serverConfig = DeployTargetConfig.Parse(server.ConfigJson);
        WorkerStageBuild? build;
        (TargetDetection? Detection, CoolifyUnitBuild? Build)? unit = null;
        if (!string.IsNullOrWhiteSpace(serverConfig.DockerfilePath) &&
            !string.IsNullOrWhiteSpace(serverConfig.BuildContextDirectory))
        {
            // DeployAt's own build, recorded with its context and a location inside it: the build
            // CoolifyUnitBuild.From defers to for the server, so the worker follows it too.
            var dockerfile = serverConfig.DockerfilePath.Trim();
            build = new WorkerStageBuild(
                stage,
                InDirectory(RepositoryPath.Normalize(serverConfig.BuildContextDirectory) ?? string.Empty, dockerfile.TrimStart('/')),
                dockerfile,
                serverConfig.BuildContextDirectory,
                serverConfig.RootDirectory);
        }
        else
        {
            // No context recorded: what this run's detection says the shared unit builds with, the same
            // answer the server's own sync sends. A scan-chosen Dockerfile records a path from the
            // repository root and no context; sent raw beside the server's root it made Coolify look for
            // /api/api/Dockerfile (found in review of 3.35), so it is the fallback only when detection
            // gives no Dockerfile build -- and then it is exactly what the server's own sync sends.
            unit = await DescribeUnitBuildAsync(project, workerTarget, deployment, workerConfig, cancellationToken);
            if (unit.Value.Build is { DockerfileLocation: { } location } unitBuild &&
                string.Equals(unitBuild.BuildPack, CoolifyBuildPackValues.Dockerfile, StringComparison.OrdinalIgnoreCase))
            {
                build = new WorkerStageBuild(
                    stage,
                    InDirectory(RepositoryPath.Normalize(unitBuild.BaseDirectory) ?? string.Empty, location.Trim().TrimStart('/')),
                    location,
                    unitBuild.BaseDirectory,
                    unitBuild.BaseDirectory);
            }
            else if (!string.IsNullOrWhiteSpace(serverConfig.DockerfilePath))
            {
                var dockerfile = serverConfig.DockerfilePath.Trim();
                build = new WorkerStageBuild(
                    stage, dockerfile.Trim('/'), dockerfile, null, serverConfig.RootDirectory);
            }
            else
            {
                build = null;
            }
        }

        if (build is null)
        {
            return (null, unit);
        }

        var name = workerService.Name;
        var buildRef = deployment.GitCommitSha ?? deployment.Branch;
        var parts = project.GitHubRepoFullName.Split('/', 2, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2)
        {
            throw new WorkerNotDeployedException(
                $"DeployAt could not read {build.RepositoryPath} for the worker '{name}': the project's repository is not recorded as owner/name, so the worker was not deployed.");
        }

        string githubToken;
        string? content;
        try
        {
            var user = await _db.Users.FirstAsync(u => u.Id == project.UserId, cancellationToken);
            githubToken = _encryption.Decrypt(user.GitHubTokenEncrypted);
            content = await _gitHubService.GetFileContentAsync(
                githubToken, parts[0], parts[1], build.RepositoryPath, buildRef, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not read {Path} at {Ref} for worker target {TargetId}.", build.RepositoryPath, buildRef, target.Id);
            throw new WorkerNotDeployedException(
                $"DeployAt could not read {build.RepositoryPath} at this commit to find the build stage of the worker '{name}' ({ex.GetType().Name}), so the worker was not deployed; the next deploy retries.");
        }

        if (content is null)
        {
            throw new WorkerNotDeployedException(
                $"The server builds {build.RepositoryPath}, which is not in the repository at this commit, so the worker '{name}' has no stage to build and was not deployed; the next deploy retries.");
        }

        // Plan item 4.11 (owner decision D-D): a stage of this name the user wrote outside DeployAt's
        // section is not the worker's. HasStage called it present, and the worker was built from a
        // stage that may run something else entirely.
        // Review of 4.11: not gated on the file's ownership. A file that carries DeployAt's marker can
        // still hold a stage of this name outside the section (a hand edit); Apply leaves that name out
        // too, so the stage that exists is the user's either way.
        if (DockerfileProcessStages.OwnerOf(content, stage) == DockerfileProcessStages.StageOwner.User)
        {
            throw new WorkerSkippedException(WorkerStageUserOwnedLine(stage, name));
        }

        if (DockerfileProcessStages.HasStage(content, stage))
        {
            return (build, unit);
        }

        if (GeneratedDockerfile.Classify(content) != DockerfileOwnership.User)
        {
            throw new WorkerNotDeployedException(
                $"DeployAt's Dockerfile has no stage for the worker '{name}' at this commit (the server's Dockerfile step did not write it), so the worker was not deployed; the next deploy retries.");
        }

        // The user's file: never committed to (plan item 0.1), so the stage is offered as a pull request.
        // Every worker of this server goes in it, so one merge serves them all.
        var offered = await _workerStagePullRequests.EnsureAsync(
            githubToken,
            parts[0],
            parts[1],
            deployment.Branch,
            build.RepositoryPath,
            workerStages,
            cancellationToken);
        var line = WorkerWaitsLine(name, stage, deployment.Branch, offered);

        // Plan item 4.30 (owner decision D-C): a pull request to merge is the user's move, not a failure.
        // Ended as Failed, it made every deploy of the app `partial` until the merge. What leaves nothing
        // to merge -- the base branch already has the stage, or no pull request could be opened -- stays
        // a failure below.
        if (offered.Status is WorkerStagePullRequestStatus.Opened
                or WorkerStagePullRequestStatus.AlreadyOpen
                or WorkerStagePullRequestStatus.Updated
            && !string.IsNullOrWhiteSpace(offered.Url))
        {
            throw new WorkerWaitingForYouException(line, offered.Url);
        }

        throw new WorkerNotDeployedException(line);
    }

    /// <summary>What a worker whose stage is missing from the user's Dockerfile is waiting on.</summary>
    private static string WorkerWaitsLine(string name, string stage, string branch, WorkerStagePullRequestResult offered) =>
        offered.Status switch
        {
            // Plan item 4.11: a deploy skips the worker before asking when the commit it builds has the
            // user's stage; this is the base branch having one that commit lacks. Same words either way.
            WorkerStagePullRequestStatus.UserOwnsStage => WorkerStageUserOwnedLine(stage, name),
            WorkerStagePullRequestStatus.Opened =>
                $"The worker '{name}' waits on pull request #{offered.Number} ({offered.Url}), which adds its build stage to your Dockerfile. Merge it and redeploy.",
            WorkerStagePullRequestStatus.AlreadyOpen =>
                $"The worker '{name}' still waits on pull request #{offered.Number} ({offered.Url}), which adds its build stage to your Dockerfile. Merge it and redeploy.",
            WorkerStagePullRequestStatus.Updated =>
                $"The worker '{name}' waits on pull request #{offered.Number} ({offered.Url}), updated now to add its build stage to your Dockerfile. Merge it and redeploy.",
            WorkerStagePullRequestStatus.AlreadyHasStages =>
                $"Your Dockerfile on {branch} already has the build stage for the worker '{name}', but the commit this deploy builds does not, so the worker was not deployed. Redeploy to build it.",
            _ =>
                $"Your Dockerfile has no build stage for the worker '{name}', and DeployAt could not offer one as a pull request ({offered.Reason ?? "no reason was given"}), so the worker was not deployed; the next deploy tries again.",
        };

    /// <summary>
    /// Plan item 6.4: on DeployAt's shared servers, keeps this build from being handed the addresses of
    /// other users' apps, every deploy, so an app created before the setting existed (or before its Coolify
    /// reached v4.7) is put right by its next deploy. Says nothing on a Coolify the user connected.
    /// </summary>
    /// <remarks>
    /// Advisory, like the other pre-provider steps: a build that was not isolated still deploys, and the
    /// log says so in plain words. Whether a platform deploy should instead stop here is an open product
    /// question (docs/plan-progress.md, 6.4). The line does not claim more than the setting does: Coolify
    /// still builds on the host's network, so "not handed the addresses" is all it promises.
    /// </remarks>
    private async Task EnsureBuildNetworkIsolationAsync(
        IProviderBuildNetworkIsolation isolation,
        ProviderCredentials credentials,
        DeployTarget deployTarget,
        DeploymentTarget target,
        Deployment deployment,
        CancellationToken cancellationToken)
    {
        var result = await isolation.EnsureBuildNetworkIsolationAsync(
            credentials, deployTarget.ProviderProjectId ?? string.Empty, cancellationToken);

        var line = result.Status switch
        {
            BuildNetworkIsolationStatus.Applied =>
                "This app builds on DeployAt's shared servers, so its build is not handed the addresses of other apps there.",
            BuildNetworkIsolationStatus.Unsupported =>
                $"This app builds on DeployAt's shared servers, which run Coolify {result.PlatformVersion}; keeping its build from being handed the addresses of other apps there needs v4.7, so this build was not kept from them.",
            BuildNetworkIsolationStatus.CouldNotCheck =>
                $"This app builds on DeployAt's shared servers, and DeployAt could not tell which Coolify version they run ({result.Reason}), so this build was not kept from being handed the addresses of other apps there.",
            BuildNetworkIsolationStatus.Failed =>
                $"This app builds on DeployAt's shared servers, and DeployAt could not stop its build being handed the addresses of other apps there ({result.Reason}); it builds without that protection this time.",
            _ => null,
        };

        if (line is null)
        {
            return;
        }

        if (result.Status != BuildNetworkIsolationStatus.Applied)
        {
            // For the operator: the user cannot upgrade DeployAt's Coolify, so this is the line that gets it done.
            _logger.LogWarning(
                "Build network isolation was not applied to target {TargetId} on DeployAt's shared Coolify ({Status}, version {Version}): {Reason}",
                deployTarget.Id, result.Status, result.PlatformVersion ?? "unknown", result.Reason);
        }

        await LogAsync(target, deployment.Id, line, cancellationToken);
    }

    /// <summary>
    /// Tells Coolify to build the worker's own stage (plan item 3.35). Anything short of applied ends the
    /// target before <c>/deploy</c>: built without its target, the worker would run the web server.
    /// </summary>
    private async Task ApplyWorkerStageTargetAsync(
        IDeploymentProvider provider,
        ProviderCredentials credentials,
        DeployTarget deployTarget,
        DeploymentTarget target,
        Deployment deployment,
        WorkerStageBuild workerStage,
        CancellationToken cancellationToken)
    {
        var result = provider is IProviderDockerfileTarget dockerfileTarget
            ? await dockerfileTarget.SetDockerfileTargetAsync(
                credentials, deployTarget.ProviderProjectId ?? string.Empty, workerStage.Stage, cancellationToken)
            : new DockerfileTargetResult(DockerfileTargetStatus.Unsupported, null,
                "This provider cannot build a single stage of a Dockerfile.");

        if (result.Status == DockerfileTargetStatus.Applied)
        {
            await LogAsync(
                target,
                deployment.Id,
                $"This worker builds the {workerStage.Stage} stage of {workerStage.RepositoryPath}.",
                cancellationToken);
            return;
        }

        // The sync above has already moved the worker's app onto the server's Dockerfile, and nothing
        // reverts it: a build Coolify starts on its own (a push with auto-deploy on) builds the image's
        // final stage, the web server. That is what a copied worker already ran before 3.35, so the
        // line says so rather than leave the user to find a second web server. Setting the target
        // before the sync would avoid it, but whether Coolify accepts a target on an app not yet on
        // the dockerfile pack is unverified.
        throw new WorkerNotDeployedException(
            $"{result.Reason ?? "The worker's build stage could not be set."} The worker was not deployed: built without its own stage it would run a second copy of the web server. "
            + "Its Coolify app now points at the server's Dockerfile, so a build Coolify starts on its own runs the web server there until a deploy can set the worker's stage.");
    }

    /// <summary>
    /// The Coolify build the config sync should send for the unit bound to <paramref name="deployTarget"/>
    /// at the deployment's pinned commit, or <c>null</c> to send what the target records, with the
    /// detection it came from (null when detection threw) so the health gate reads the same unit. Advisory: a
    /// detection that fails leaves the sync exactly as it was before detection was consulted. Memoised
    /// per (project, ref), so the server Dockerfile step's detection is reused rather than repeated.
    /// </summary>
    private async Task<(TargetDetection? Detection, CoolifyUnitBuild? Build)> DescribeUnitBuildAsync(
        Data.Entities.Project project,
        DeployTarget deployTarget,
        Deployment deployment,
        DeployTargetConfig targetConfig,
        CancellationToken cancellationToken)
    {
        TargetDetection detection;
        try
        {
            detection = await _detection.DetectForTargetAsync(
                project, deployTarget, deployment.GitCommitSha ?? deployment.Branch, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Detection failed before the config sync for target {TargetId}; syncing the stored config.", deployTarget.Id);
            return (null, null);
        }
        finally
        {
            // Detection may store a new unit binding on the target; the sync must not carry it along
            // as a pending change for a later SaveChanges.
            DetachDeployTargetChanges();
        }

        if (detection.Unit is not { } unit)
        {
            return (detection, null);
        }

        var build = CoolifyUnitBuild.From(
            unit, targetConfig, out var why, detection.Result?.CommitSha ?? deployment.GitCommitSha);
        if (build is null)
        {
            _logger.LogDebug("No unit build for target {TargetId}: {Why}", deployTarget.Id, why);
        }

        return (detection, build);
    }

    /// <summary>
    /// What the code being deployed needs, against what this app actually has. Three incidents in one day
    /// were this gap: a crash-loop on missing Jwt settings, every route down on missing Storage settings,
    /// and Events 500ing on a missing Tickets key. The build was green and the migration chain valid in
    /// all three -- the fault was never in the code, it was between the code and the target. Advisory.
    /// </summary>
    private async Task CheckRequiredConfigurationAsync(
        Data.Entities.Project project,
        DeployTarget deployTarget,
        DeploymentTarget target,
        Deployment deployment,
        CancellationToken cancellationToken)
    {
        try
        {
            // Read at the commit this deploy builds (DD-1); GitHub's contents API takes a SHA as a ref.
            var configuration = await _requiredConfiguration.CheckAsync(
                project, deployTarget, deployment.GitCommitSha ?? deployment.Branch, cancellationToken);

            if (!string.IsNullOrWhiteSpace(configuration.Message))
            {
                await PersistAndBroadcastLogAsync(
                    target,
                    deployment.Id,
                    await NextSequenceAsync(target.Id, cancellationToken),
                    configuration.Message,
                    cancellationToken);
            }
        }
        catch (Exception configEx) when (configEx is not OperationCanceledException)
        {
            _logger.LogWarning(
                configEx,
                "Configuration check failed for target {TargetId}; continuing.",
                target.Id);
        }
    }

    /// <summary>
    /// Logs the static preflight and the "repository changed since you chose this" notices for the
    /// build the config sync just sent (plan item 1.26). Runs after the sync, so the provisioners and
    /// 1.22's mapping have settled the target, and at the deployment's commit as it stands now: a
    /// provisioner that committed a generated Dockerfile re-pinned it, and that commit is what Coolify
    /// builds. A failure of the report itself logs a warning and the deploy goes on.
    /// </summary>
    /// <returns>
    /// The findings the deploy is certain to fail on (owner decision D-I); empty when there are none or
    /// when the report could not be made — not being able to look is never a reason to stop.
    /// </returns>
    /// <remarks>
    /// D12 failed minutes into Coolify's build on a COPY of a path the build context did not hold —
    /// something the repository at the pinned commit could have said before the build started.
    /// </remarks>
    private async Task<IReadOnlyList<PreflightReportLine>> ReportPreflightAsync(
        Data.Entities.Project project,
        DeployTarget deployTarget,
        Deployment deployment,
        DeploymentTarget target,
        DeployTargetConfig targetConfig,
        UpdateProviderApplicationConfigRequest sent,
        CancellationToken cancellationToken)
    {
        try
        {
            TargetDetection detection;
            try
            {
                detection = await _detection.DetectForTargetAsync(
                    project, deployTarget, deployment.GitCommitSha ?? deployment.Branch, cancellationToken);
            }
            finally
            {
                DetachDeployTargetChanges();
            }

            // What Coolify was just told to build, not the stored target: 1.22 may have moved the base
            // directory and Dockerfile for this deploy only, and checking the stored ones would report
            // a D12 failure on exactly the build that was fixed.
            var built = DeployTargetConfig.Parse(targetConfig.ToJson());
            built.RootDirectory = sent.RootDirectory;
            built.BuildContextDirectory = sent.BuildContextDirectory;
            built.DockerfilePath = sent.DockerfilePath;
            if (string.Equals(sent.CoolifyBuildPack, CoolifyBuildPackValues.Dockerfile, StringComparison.OrdinalIgnoreCase) &&
                string.IsNullOrWhiteSpace(built.DockerfilePath))
            {
                built.Framework = "docker";
            }

            var findings = DeployDetectionReport.Findings(detection, built);
            foreach (var finding in findings)
            {
                await LogAsync(target, deployment.Id, finding.Line, cancellationToken);
            }

            return findings.Where(f => f.Severity == PreflightSeverity.CertainFailure).ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Preflight failed for target {TargetId}; deploying without it.", target.Id);
            return [];
        }
    }

    /// <summary>The deploy-log ending of every "No Dockerfile was generated" line: advisory, never a failure.</summary>
    private const string KeepsItsCurrentSettings = "The app builds with its current settings.";

    /// <summary>
    /// Whether a server configured with <paramref name="framework"/> could have had a .NET Dockerfile
    /// generated: unknown, .NET, or a Docker build (which the scan records for a .NET API whose own
    /// Dockerfile it found).
    /// </summary>
    private static bool MightGetAGeneratedDockerfile(string? framework) =>
        string.IsNullOrWhiteSpace(framework)
        || string.Equals(framework, "dotnet", StringComparison.OrdinalIgnoreCase)
        || string.Equals(framework, "docker", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The unit detection bound to this server at the deployment's pinned commit, when it is .NET and
    /// its build context is settled; otherwise why not, or null when there is nothing to say (a
    /// server that is not .NET is left alone, without a line).
    /// </summary>
    private async Task<(TargetDetection? Detection, string? Undecided)> DetectServerUnitAsync(
        Data.Entities.Project project,
        DeployTarget serverTarget,
        Deployment deployment,
        CancellationToken cancellationToken)
    {
        TargetDetection detection;
        try
        {
            detection = await _detection.DetectForTargetAsync(
                project, serverTarget, deployment.GitCommitSha ?? deployment.Branch, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Advisory like the rest of this step: a detection that fails costs the bound path, not
            // the deploy.
            _logger.LogWarning(ex, "Detection failed for server target {TargetId}; no Dockerfile is generated.", serverTarget.Id);
            return (null, $"detection failed: {ex.Message}");
        }

        if (detection.Unit is not { } unit)
        {
            return (null, detection.Reason ?? "no deployable unit was bound to this server");
        }

        if (detection.Snapshot is null)
        {
            return (null, detection.Reason ?? $"the repository could not be read at the commit {unit.AppRoot} was bound at");
        }

        if (!DotnetUnitBuild.IsDotnetManifest(unit.ManifestPath))
        {
            return (null, null);
        }

        var context = unit.Build.BuildContext;
        if (!DotnetUnitBuild.HasBuildContext(unit))
        {
            return (null, context.Reason ?? $"the build context of {unit.AppRoot} is {context.Status}");
        }

        return (detection, null);
    }

    /// <summary>The deploy-log line naming the project, its build context and the facts that chose it.</summary>
    private static string DescribeBoundBuild(DeployableUnit unit)
    {
        var context = unit.Build.BuildContext;
        var facts = (context.Evidence ?? [])
            .Select(e => e.Fact)
            .Where(f => !string.IsNullOrWhiteSpace(f))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var because = context.Status == DetectionStatus.UserSet
            ? "you chose it"
            : facts.Count > 0 ? string.Join("; ", facts) : "it holds the project";
        var line = $"Building {unit.ManifestPath} from {DisplayDirectory(RepositoryPath.Normalize(context.Value) ?? string.Empty)} because {because}.";

        // The resolver still answers when it could not read everything that decides the context (a
        // reference it could not follow, a directory the listing could not see), at lower confidence.
        // The context is then the widest one it can vouch for, which may still be too narrow; a restore
        // failure that follows should not be a mystery.
        return context.Status == DetectionStatus.Detected && context.Confidence < DotnetUnitBuild.FullyReadBuildContextConfidence
            ? line + " Detection could not read everything that decides this, so the build may not see every project it needs."
            : line;
    }

    private static string DisplayDirectory(string directory) =>
        directory.Length == 0 ? "the repository root" : directory;

    private static string InDirectory(string directory, string file) =>
        directory.Length == 0 ? file : $"{directory}/{file}";

    private async Task LogAsync(DeploymentTarget target, Guid deploymentId, string line, CancellationToken cancellationToken) =>
        await PersistAndBroadcastLogAsync(
            target, deploymentId, await NextSequenceAsync(target.Id, cancellationToken), line, cancellationToken);

    /// <summary>
    /// Records the server's Dockerfile build on its target, so the config sync before this deploy
    /// sends the Dockerfile build pack instead of re-deriving Nixpacks. Returns whether it wrote.
    /// </summary>
    /// <remarks>
    /// A .NET server with no Dockerfile of its own is created on a generated one, with the Dockerfile
    /// build pack — but the target is stored with no Dockerfile path, because the plan the wizard
    /// saved was the scan's, and the scan found none. The config sync reads the target, sees a
    /// "dotnet" framework and no Dockerfile, and resolves Nixpacks: the build the app was created
    /// with, which Nixpacks cannot do for a modular monolith or a newer SDK, was reversed before
    /// every deploy while the regenerated Dockerfile sat in the repository unused.
    /// <para>
    /// Recorded only where the Dockerfile record is DeployAt's: none yet, or one this method wrote
    /// (it carries a build context). A Dockerfile path the scan found is the user's choice and is not
    /// replaced by the location of a file the provisioner wrote elsewhere.
    /// </para>
    /// <para>
    /// Except for the port: see <see cref="RecordScanChosenDockerfilePortAsync"/>.
    /// </para>
    /// </remarks>
    /// <param name="buildRef">The commit this deploy builds (the branch when it is not pinned).</param>
    /// <returns>Whether the target was written, and a line for the deploy log about its port.</returns>
    private async Task<(bool Wrote, string? LogLine)> RecordServerDockerfileBuildAsync(
        Data.Entities.Project project,
        DeployTarget serverTarget,
        ServerDockerfileResult? result,
        string buildRef,
        CancellationToken cancellationToken)
    {
        var config = DeployTargetConfig.Parse(serverTarget.ConfigJson);
        if (TheScanChoseTheDockerfile(config))
        {
            // Asked whatever the provisioner answered, null included: the provisioner only looks
            // for .NET, and a Node server's own Dockerfile listens somewhere just the same.
            return await RecordScanChosenDockerfilePortAsync(project, serverTarget, config, buildRef, cancellationToken);
        }

        if (result is null)
        {
            return (false, null);
        }

        var before = config.ToJson();
        config.RecordDockerfileBuild(result.BaseDirectory, result.DockerfileLocation, result.ExposedPort);
        if (string.Equals(before, config.ToJson(), StringComparison.Ordinal))
        {
            return (false, null);
        }

        await DeployTargetConfigStore.SaveAsync(_db, project, serverTarget, config, cancellationToken);
        return (true, null);
    }

    /// <summary>
    /// A Dockerfile path the scan found in the repository, rather than one DeployAt recorded (which
    /// always carries a build context). It is the user's choice, and only its port is ever updated.
    /// </summary>
    private static bool TheScanChoseTheDockerfile(DeployTargetConfig config) =>
        !string.IsNullOrWhiteSpace(config.DockerfilePath) && config.BuildContextDirectory is null;

    /// <summary>
    /// Routes a server whose own Dockerfile the scan found to the port that file EXPOSEs, read from
    /// that file at the commit this deploy builds. Writes only the port.
    /// </summary>
    /// <remarks>
    /// Before this, the scan-chosen record returned before any EXPOSE was read into anything, so a
    /// user's Dockerfile listening on 5000 was routed to the target's old port -- 8080 for .NET: a
    /// healthy container behind a 502, and nothing in the build log to say why.
    /// <para>
    /// The first fix took the port from the provisioner's answer, and that was the wrong file. The
    /// provisioner judges <c>&lt;rootDirectory&gt;/Dockerfile</c>; the scan records a Dockerfile path
    /// only when the build context is the repository root and the file sits in the service's folder
    /// (<c>api/Dockerfile</c>). So a frontend's own Dockerfile at the root re-routed a working API
    /// to the frontend's port, under a log line naming api/Dockerfile; and with no root file the
    /// provisioner wrote its own there, answered Created, and the real file's port was never read.
    /// The file read here is the one Coolify builds, at the commit Coolify builds.
    /// </para>
    /// <para>
    /// Three different absences, three different lines: a file with no EXPOSE (add one), a file that
    /// is not at that commit, and a file DeployAt could not read. None of them writes a port -- a
    /// guess over the port the target already has would trade a known answer for an invented one.
    /// A file carrying DeployAt's marker is not the user's and is left to the generator's port.
    /// </para>
    /// </remarks>
    private async Task<(bool Wrote, string? LogLine)> RecordScanChosenDockerfilePortAsync(
        Data.Entities.Project project,
        DeployTarget serverTarget,
        DeployTargetConfig config,
        string buildRef,
        CancellationToken cancellationToken)
    {
        var path = config.DockerfilePath!.Trim().Trim('/');
        var routed = string.IsNullOrWhiteSpace(config.ExposedPort)
            ? "the port this app is already routed to"
            : $"port {config.ExposedPort.Trim()}";

        var parts = project.GitHubRepoFullName.Split('/', 2, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2)
        {
            return (false, null);
        }

        string? content;
        try
        {
            var user = await _db.Users.FirstAsync(u => u.Id == project.UserId, cancellationToken);
            var token = _encryption.Decrypt(user.GitHubTokenEncrypted);
            content = await _gitHubService.GetFileContentAsync(
                token, parts[0], parts[1], path, buildRef, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(
                ex,
                "Could not read {Path} in {Repo}@{Ref} to find the port it EXPOSEs; target {TargetId} keeps its port.",
                path, project.GitHubRepoFullName, buildRef, serverTarget.Id);
            return (false,
                $"DeployAt could not read your Dockerfile at {path} to find the port it EXPOSEs, so traffic stays on {routed}.");
        }

        switch (GeneratedDockerfile.Classify(content))
        {
            case DockerfileOwnership.Absent:
                return (false,
                    $"There is no Dockerfile at {path} in the commit being deployed, "
                    + $"so DeployAt could not read its port and traffic stays on {routed}.");
            case DockerfileOwnership.DeployAt:
            case DockerfileOwnership.DeployAtLegacy:
                return (false, null);
        }

        if (GeneratedDockerfile.ResolveExposedPort(content) is not int declared)
        {
            return (false,
                $"Your Dockerfile at {path} has no EXPOSE line DeployAt could read, so traffic stays on {routed}; "
                + "if your image listens elsewhere, add an EXPOSE line with that port.");
        }

        var port = declared.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (string.Equals(config.ExposedPort?.Trim(), port, StringComparison.Ordinal))
        {
            return (false, null);
        }

        config.ExposedPort = port;
        await DeployTargetConfigStore.SaveAsync(_db, project, serverTarget, config, cancellationToken);
        return (true, $"Routing traffic to port {port}, the port your Dockerfile at {path} EXPOSEs.");
    }

    /// <summary>
    /// Puts what the Dockerfile step has to tell the user — today, that their own Dockerfile was
    /// kept and is what builds — into the deploy log they read.
    /// </summary>
    /// <remarks>
    /// The server logger is not enough. A user whose Dockerfile was silently overwritten found out
    /// from a commit in their history; one whose Dockerfile is now respected deserves to find out
    /// from the deploy itself, especially as it changes which port the proxy routes to.
    /// </remarks>
    private async Task LogDockerfileNoticeAsync(
        DeploymentTarget target,
        Guid deploymentId,
        ServerDockerfileResult? result,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(result?.Notice))
        {
            return;
        }

        await PersistAndBroadcastLogAsync(
            target,
            deploymentId,
            await NextSequenceAsync(target.Id, cancellationToken),
            result.Notice,
            cancellationToken);
    }

    /// <summary>
    /// Stops the job's own saves from writing deploy targets that a service already wrote through
    /// raw SQL, while keeping what that service wrote on the instances this deploy goes on to read.
    /// </summary>
    /// <remarks>
    /// Setting a modified entry to Unchanged on its own does more than that: EF Core puts the
    /// original values back. Every caller re-parses the target's config straight after this, to read
    /// what the step before it decided, and was reading the config as loaded at the start of the job
    /// instead. That is how the SSR provisioner's switch to a Dockerfile build never survived to the
    /// config sync, even after the provisioner was made to set it on the instance as well as the row:
    /// the sync sent Nixpacks and the configured root on every deploy. Accepting the current values
    /// as the originals first keeps them, and still leaves nothing for SaveChanges to write.
    /// </remarks>
    private void DetachDeployTargetChanges()
    {
        foreach (var entry in _db.ChangeTracker.Entries<DeployTarget>())
        {
            if (entry.State == EntityState.Modified)
            {
                entry.OriginalValues.SetValues(entry.CurrentValues);
            }

            entry.State = EntityState.Unchanged;
        }
    }

    private async Task PersistDeploymentTargetStateAsync(
        DeploymentTarget target,
        CancellationToken cancellationToken)
    {
        await _db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE deployment_targets
            SET "Status" = {target.Status},
                "StartedAt" = {target.StartedAt},
                "CompletedAt" = {target.CompletedAt},
                "ProviderDeploymentId" = {target.ProviderDeploymentId},
                "DeployUrl" = {target.DeployUrl},
                "ActionUrl" = {target.ActionUrl}
            WHERE "Id" = {target.Id}
            """,
            cancellationToken);
    }

    /// <summary>The deployment's status from its targets' statuses; null while any target is still running.</summary>
    /// <remarks>
    /// Skipped targets (plan item 3.46) are left out: a push that changed only the website, deployed it, and
    /// left the API alone succeeded — counting the API's skipped row would call every such push partial.
    /// A target waiting for the user (plan item 4.30, owner decision D-C: a worker whose stage pull request
    /// is unmerged) is left out the same way; it counted as not-success and made every deploy of such an
    /// app partial. Only when nothing else ran does the deployment itself wait for the user.
    /// </remarks>
    internal static string? RollUpStatus(IReadOnlyCollection<string> allTargetStatuses)
    {
        var ran = allTargetStatuses.Where(s => s != DeploymentStatuses.Skipped).ToList();
        var targetStatuses = ran.Where(s => s != DeploymentStatuses.WaitingForYou).ToList();
        if (targetStatuses.Count == 0)
        {
            if (ran.Count > 0)
            {
                return DeploymentStatuses.WaitingForYou;
            }

            return allTargetStatuses.Count == 0 ? DeploymentStatuses.Cancelled : DeploymentStatuses.Skipped;
        }

        if (targetStatuses.Any(s => s is DeploymentStatuses.Pending or DeploymentStatuses.InProgress))
        {
            return null;
        }

        if (targetStatuses.All(s => s == DeploymentStatuses.Cancelled))
        {
            return DeploymentStatuses.Cancelled;
        }

        // A release that only needs settings did not fail; with nothing failed beside it the deployment as a
        // whole waits on those settings. Beside a real failure it is one more part that did not go live.
        if (targetStatuses.Contains(DeploymentStatuses.NeedsSettings) && !targetStatuses.Contains(DeploymentStatuses.Failed))
        {
            return DeploymentStatuses.NeedsSettings;
        }

        var successCount = targetStatuses.Count(s => s == DeploymentStatuses.Success);
        return successCount switch
        {
            0 => DeploymentStatuses.Failed,
            var count when count == targetStatuses.Count => DeploymentStatuses.Success,
            _ => DeploymentStatuses.Partial
        };
    }

    private async Task FinalizeDeploymentAsync(Guid deploymentId, CancellationToken cancellationToken)
    {
        var deployment = await _db.Deployments
            .Include(d => d.Targets)
            .FirstAsync(d => d.Id == deploymentId, cancellationToken);

        var rolledUp = RollUpStatus(deployment.Targets.Select(t => t.Status).ToList());
        if (rolledUp is null)
        {
            return;
        }

        deployment.Status = rolledUp;
        deployment.CompletedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(cancellationToken);
        if (rolledUp is DeploymentStatuses.Cancelled or DeploymentStatuses.Skipped)
        {
            return;
        }

        foreach (var failedTarget in deployment.Targets.Where(t => t.Status == DeploymentStatuses.Failed))
        {
            var logLines = await _db.DeploymentLogs
                .Where(l => l.DeploymentTargetId == failedTarget.Id)
                .OrderBy(l => l.Sequence)
                .Select(l => l.Line)
                .ToListAsync(cancellationToken);

            var analysis = _failureAnalyzer.Analyze(failedTarget.ProviderName, logLines);
            failedTarget.FailureAnalysisJson = DeploymentFailureAnalysisJson.ToJson(analysis);
            await _db.Database.ExecuteSqlInterpolatedAsync(
                $"""
                UPDATE deployment_targets
                SET "FailureAnalysisJson" = {failedTarget.FailureAnalysisJson}
                WHERE "Id" = {failedTarget.Id}
                """,
                cancellationToken);

            if (analysis.Reason is { } reason)
            {
                await RecordInLedgerAsync(
                    failedTarget.Id,
                    "failure reason",
                    ct => _releaseLedger.RecordFailureReasonAsync(failedTarget.Id, reason, ct),
                    cancellationToken);
            }

            if (_anthropicOptions.MemoryEnabled)
            {
                var memory = new AgentMemoryToolHandler(_db, deployment.ProjectId);
                await memory.AppendHistoryAsync(
                    $"Failure: {failedTarget.ProviderName} — {analysis.Category} — {analysis.Summary}",
                    cancellationToken);
            }

            await _hub.Clients.Group(deploymentId.ToString())
                .SendAsync(
                    "FailureAnalysisReady",
                    deploymentId,
                    failedTarget.Id,
                    failedTarget.ProviderName,
                    new
                    {
                        category = analysis.Category switch
                        {
                            DeploymentFailureCategory.CodeBuild => "code_build",
                            DeploymentFailureCategory.Infrastructure => "infrastructure",
                            _ => "unknown"
                        },
                        // The same snake_case value GET /api/deployments/{id} returns. Without it the
                        // dashboard learned why a release did not go live only after a reload.
                        reason = ReleaseFailureReasonValues.ToValue(analysis.Reason),
                        summary = analysis.Summary,
                        errorExcerpt = analysis.ErrorExcerpt,
                        referencedFiles = analysis.ReferencedFiles,
                        canRequestClaudeFix = analysis.CanRequestClaudeFix
                    },
                    cancellationToken);
        }

        // After the roll-up and the failure analysis, so GitHub hears the outcome and its reason.
        await ReportReleaseFinishedAsync(deployment, cancellationToken);

        var hasLiveRailway = deployment.Targets.Any(t =>
            string.Equals(t.ProviderName, "railway", StringComparison.OrdinalIgnoreCase) &&
            t.Status == DeploymentStatuses.Success &&
            !string.IsNullOrWhiteSpace(t.DeployUrl));
        var hasLiveVercel = deployment.Targets.Any(t =>
            string.Equals(t.ProviderName, "vercel", StringComparison.OrdinalIgnoreCase) &&
            t.Status == DeploymentStatuses.Success &&
            !string.IsNullOrWhiteSpace(t.DeployUrl));

        if (hasLiveRailway && hasLiveVercel)
        {
            var syncResult = await _frontendEnvironmentWiring.SyncCrossProviderEnvironmentAsync(
                deployment.ProjectId,
                new EnvironmentSyncOptions(
                    RedeployRailwayAfterUpdate: true,
                    EnsureWebsiteWiring: true,
                    ApplyVercelEnv: true,
                    ApplyRailwayEnv: true,
                    RunVerification: true,
                    Source: "deploy"),
                cancellationToken);

            var logTarget = deployment.Targets.FirstOrDefault(t =>
                string.Equals(t.ProviderName, "vercel", StringComparison.OrdinalIgnoreCase))
                ?? deployment.Targets.First();

            var sequence = await NextSequenceAsync(logTarget.Id, cancellationToken);
            await PersistAndBroadcastLogAsync(
                logTarget,
                deployment.Id,
                sequence,
                "Cross-provider environment sync completed.",
                cancellationToken);

            foreach (var message in syncResult.VerificationMessages)
            {
                sequence++;
                await PersistAndBroadcastLogAsync(logTarget, deployment.Id, sequence, message, cancellationToken);
            }
        }

        await _hub.Clients.Group(deploymentId.ToString())
            .SendAsync("DeploymentCompleted", deploymentId, deployment.Status, cancellationToken);

        await _deploymentNotifications.NotifyDeploymentCompletedAsync(deploymentId, cancellationToken);
    }

    /// <summary>
    /// Reports what the application's own output says, on either side of a deploy.
    /// </summary>
    /// <remarks>
    /// The generic answer to a deploy that passes every check DeployAI makes while the app is broken
    /// for everyone using it. See <see cref="RuntimeExceptionCheck"/> for the incident.
    /// <para>
    /// Silent when the outgoing container was clean, and when there was no outgoing container at
    /// all — a first deploy has nothing to look at, and saying so every time would be noise. Never
    /// silent after the deploy: "started clean" and "could not be read" are different answers and
    /// both get a line.
    /// </para>
    /// </remarks>
    /// <returns>The scan, so a later step can reuse the output it read; null when reading threw.</returns>
    private async Task<RuntimeExceptionScan?> ReportRuntimeExceptionsAsync(
        DeploymentTarget target,
        DeployTarget deployTarget,
        Deployment deployment,
        bool before,
        CancellationToken cancellationToken)
    {
        RuntimeExceptionScan scan;
        try
        {
            scan = await _runtimeExceptions.ScanAsync(deployTarget, 400, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Advisory, like every other post-deploy check: reading a log must never fail a deploy.
            _logger.LogWarning(ex, "Runtime log check failed for target {TargetId}; continuing.", target.Id);
            return null;
        }

        string? line;
        if (scan.Findings.Count > 0)
        {
            var total = scan.Findings.Sum(f => f.Count);
            var noun = total == 1 ? "error" : "errors";
            var detail = string.Join(" ", scan.Findings.Take(3).Select(f =>
                f.Count == 1 ? $"[{f.Summary}]" : $"[{f.Summary} ×{f.Count}]"));

            line = before
                ? $"Before this deploy, the running app had logged {total} {noun} of its own: {detail} "
                  + "Nothing else reports these — the build was green and health checks passed while they happened. "
                  + "If the cause is still in the code being deployed, they will come back."
                : $"This app logged {total} {noun} while starting: {detail}";
        }
        else if (scan.Inconclusive)
        {
            // Before a deploy this is usually "no container yet", which is not worth a line.
            line = before
                ? null
                : $"Could not read this app's own output ({scan.Reason}), so whether it started cleanly is unknown.";
        }
        else
        {
            line = before ? null : "This app logged no errors of its own while starting.";
        }

        if (line is not null)
        {
            await PersistAndBroadcastLogAsync(
                target,
                deployment.Id,
                await NextSequenceAsync(target.Id, cancellationToken),
                line,
                cancellationToken);
        }

        return scan;
    }

    /// <summary>The environment variable nearly every non-.NET server framework reads its port from.</summary>
    private const string PortVariable = "PORT";

    /// <summary>What ASP.NET Core 8+ binds to; the generated Dockerfile sets it too, to the port it EXPOSEs.</summary>
    private const string AspNetCoreHttpPortsVariable = "ASPNETCORE_HTTP_PORTS";

    /// <summary>
    /// The port Coolify routes this app to, as the config sync just sent it; null when the app is
    /// served by Coolify's static build pack (nginx on its own port, nothing of the app's to listen)
    /// or no port is known.
    /// </summary>
    /// <remarks>
    /// The static decision mirrors the provider's field-based build-pack rule (CoolifyApiSupport,
    /// internal to the provider): an explicit pack decides; otherwise a Dockerfile wins, and an
    /// output directory with no build command and no SSR framework is static.
    /// </remarks>
    internal static int? RoutedPortOf(UpdateProviderApplicationConfigRequest sent)
    {
        if (!int.TryParse(sent.ExposedPort?.Trim(), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var port) ||
            port is <= 0 or > 65535)
        {
            return null;
        }

        bool isStatic;
        if (!string.IsNullOrWhiteSpace(sent.CoolifyBuildPack))
        {
            isStatic = string.Equals(sent.CoolifyBuildPack, CoolifyBuildPackValues.Static, StringComparison.OrdinalIgnoreCase);
        }
        else
        {
            var dockerfile = !string.IsNullOrWhiteSpace(sent.DockerfilePath) ||
                string.Equals(sent.Framework, "docker", StringComparison.OrdinalIgnoreCase);
            isStatic = !dockerfile &&
                string.IsNullOrWhiteSpace(sent.ComposeFileLocation) &&
                !string.IsNullOrWhiteSpace(sent.OutputDirectory) &&
                string.IsNullOrWhiteSpace(sent.BuildCommand) &&
                !SsrFrontendFrameworks.Inlines(sent.Framework);
        }

        return isStatic ? null : port;
    }

    /// <summary>The build-time variable Nixpacks reads extra apt packages from.</summary>
    internal const string NixpacksAptPackagesVariable = "NIXPACKS_APT_PKGS";

    internal const string CurlAddedLine =
        "Added curl to this app's Nixpacks packages so Coolify can run the health check inside the container.";

    /// <summary>
    /// Plan item 2.22: asks the provider what start command the application holds, and when it is a
    /// migration wrapper DeployAt wrote (<see cref="ReleaseCommandWrapper.IsWrapper"/>) while this deploy
    /// has no start to send, asks the sync to clear it; the deploy log says so once the sync went
    /// through. Could-not-look changes nothing and says so; anything else the application holds is the
    /// user's and is left alone.
    /// </summary>
    private async Task<UpdateProviderApplicationConfigRequest> ClearStaleReleaseWrapperAsync(
        DeploymentTarget target,
        DeployTarget deployTarget,
        Deployment deployment,
        ProviderCredentials credentials,
        IProviderApplicationStartCommand reader,
        UpdateProviderApplicationConfigRequest syncRequest,
        CancellationToken cancellationToken)
    {
        ProviderStartCommandRead held;
        try
        {
            held = await reader.GetStartCommandAsync(credentials, deployTarget.ProviderProjectId, cancellationToken);
        }
        catch (Exception readEx) when (readEx is not OperationCanceledException)
        {
            // Advisory: a read that threw must not cost the deploy, and must not read as "holds none".
            _logger.LogWarning(readEx, "Could not read the start command of Coolify application {AppId}", deployTarget.ProviderProjectId);
            held = new ProviderStartCommandRead(false, null, $"the read failed ({readEx.GetType().Name}).");
        }

        if (!held.Read)
        {
            await PersistAndBroadcastLogAsync(
                target,
                deployment.Id,
                await NextSequenceAsync(target.Id, cancellationToken),
                "DeployAt could not check whether this app still carries the migration step it added earlier: " + held.Reason,
                cancellationToken);
            return syncRequest;
        }

        if (!ReleaseCommandWrapper.IsWrapper(held.StartCommand))
        {
            return syncRequest;
        }

        // Said once the sync has gone through, not here: "removed" before Coolify accepted it would be
        // a claim the deploy log cannot take back.
        return syncRequest with { ClearStartCommand = true };
    }

    /// <summary>The line the deploy log carries when DeployAt opens a .NET app's host filtering.</summary>
    internal const string AllowedHostsOpenedLine =
        "Set AllowedHosts to * so the app answers at the addresses DeployAt gives it; Coolify's proxy already "
        + "sends it only requests for its own domains. Set AllowedHosts yourself to narrow it.";

    /// <summary>
    /// Opens ASP.NET Core's host filtering on a .NET app that has no <c>AllowedHosts</c> setting of its own.
    /// </summary>
    /// <remarks>
    /// Internhub (2026-12-11) commits <c>"AllowedHosts": "localhost"</c>: its API answered every request to
    /// its sslip.io address with "400 Invalid Hostname", behind a site that loaded and a deploy that said
    /// success. The address is assigned after the build, so the value cannot be the app's own domains on a
    /// first deploy; behind Coolify's proxy, which routes only the app's domains to it, "*" admits nothing a
    /// list of them would refuse. A value already set (the user's, or this one) is left as it is. Advisory:
    /// a failed write is logged and the deploy goes on.
    /// </remarks>
    private async Task EnsureHostFilteringOpenAsync(
        DeploymentTarget target,
        DeployTarget deployTarget,
        Deployment deployment,
        ProviderCredentials credentials,
        CancellationToken cancellationToken)
    {
        var management = _providerManagementFactory.GetManagement(target.ProviderName);
        if (management is null || string.IsNullOrWhiteSpace(deployTarget.ProviderProjectId))
        {
            return;
        }

        try
        {
            var appId = deployTarget.ProviderProjectId!;
            var existing = await management.ListEnvVarsAsync(credentials, appId, cancellationToken);
            if (existing.Any(v => string.Equals(v.Key, "AllowedHosts", StringComparison.OrdinalIgnoreCase)))
            {
                return;
            }

            await management.UpsertEnvVarAsync(
                credentials,
                appId,
                new UpsertProviderEnvVarRequest("AllowedHosts", "*", ProviderEnvVarTypes.Plain, []),
                cancellationToken);
            await LogAsync(target, deployment.Id, AllowedHostsOpenedLine, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not set AllowedHosts for target {TargetId}; continuing.", target.Id);
            await LogAsync(target, deployment.Id,
                $"Could not set AllowedHosts ({ex.Message}); if the app limits its hosts it may refuse its own address. The next deploy tries again.",
                cancellationToken);
        }
    }

    /// <summary>
    /// Makes sure the Nixpacks image this deploy builds carries curl, so the health gate
    /// <paramref name="gate"/> turned on can run (plan item 2.7); otherwise turns the gate off and says why.
    /// </summary>
    /// <remarks>
    /// Coolify runs its health check inside the new container with curl or wget, and treats an image
    /// with neither as unhealthy -- which a Nixpacks Node or Python image is by default. A gate on such
    /// an image removes every release, the working ones included. Coolify passes its own NIXPACKS_*
    /// variables to the build, so curl goes into <c>NIXPACKS_APT_PKGS</c> as a build-time variable,
    /// appended to whatever packages the user already lists and never in place of them. Checked on
    /// every deploy, so an app created before this, or one whose variable a user edited, is put right
    /// on its next deploy; already holding curl, nothing is written.
    /// </remarks>
    private async Task<ReleaseHealthGateDecision> EnsureCurlInNixpacksImageAsync(
        DeploymentTarget target,
        DeployTarget deployTarget,
        Deployment deployment,
        ProviderCredentials credentials,
        ReleaseHealthGateDecision gate,
        CancellationToken cancellationToken)
    {
        const string CouldNotAdd =
            "DeployAt could not make sure this app's Nixpacks image has curl to run the check with ";

        var management = _providerManagementFactory.GetManagement(target.ProviderName);
        if (management is null || string.IsNullOrWhiteSpace(deployTarget.ProviderProjectId))
        {
            return ReleaseHealthGate.WithoutCurl(
                CouldNotAdd + "(this provider's settings cannot be written). The next deploy tries again.");
        }

        try
        {
            var appId = deployTarget.ProviderProjectId!;
            var existing = (await management.ListEnvVarsAsync(credentials, appId, cancellationToken))
                .FirstOrDefault(v => string.Equals(v.Key, NixpacksAptPackagesVariable, StringComparison.Ordinal));

            if (existing is { ValueHidden: true })
            {
                // A secret's value cannot be read back, so appending would replace the user's packages.
                return ReleaseHealthGate.WithoutCurl(
                    CouldNotAdd + $"({NixpacksAptPackagesVariable} is a secret, so DeployAt cannot read it to add "
                    + "curl beside your packages). Add curl to it yourself to gate releases.");
            }

            var packages = existing?.Value?.Trim() ?? string.Empty;
            var hasCurl = packages
                .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
                .Contains("curl", StringComparer.Ordinal);
            var runtimeOnly = existing is { IsBuildTime: false };
            if (hasCurl && !runtimeOnly)
            {
                return gate;
            }

            // A runtime-only record never reaches the build, and Coolify's update path cannot promote
            // it (it guards is_buildtime with has()): remove it and write a build-time one, as the
            // frontend wiring does for the same reason.
            if (runtimeOnly)
            {
                await management.DeleteEnvVarAsync(credentials, appId, existing!.Id, cancellationToken);
            }

            var value = hasCurl ? packages : packages.Length == 0 ? "curl" : packages + " curl";
            await management.UpsertEnvVarAsync(
                credentials,
                appId,
                new UpsertProviderEnvVarRequest(NixpacksAptPackagesVariable, value, ProviderEnvVarTypes.BuildTime, []),
                cancellationToken);

            await LogAsync(target, deployment.Id, CurlAddedLine, cancellationToken);
            return gate;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not add curl to NIXPACKS_APT_PKGS for target {TargetId}; release not gated.", target.Id);
            return ReleaseHealthGate.WithoutCurl(
                CouldNotAdd + $"(writing {NixpacksAptPackagesVariable} failed: {ex.Message}). The next deploy tries again.");
        }
    }

    private static bool IsDotnetFramework(string? framework) =>
        framework?.Trim().ToLowerInvariant() is "dotnet" or "aspnet" or "aspnetcore";

    /// <summary>
    /// The start of the deploy-log line naming a <c>PORT</c> setting that differs from the routed port.
    /// </summary>
    /// <remarks>
    /// Deliberately not <see cref="ReleaseLogMarkers.PortMismatchPrefix"/>: the analyzer ranks that
    /// prefix above every other reason, and this line is written before the build, from a setting the
    /// app may not even read. Carrying the prefix, it turned every failed deploy of such an app --
    /// plain compile errors included -- into port_mismatch, and the code_build fix flow was never
    /// offered. The prefix is kept for what the started app itself said it bound.
    /// </remarks>
    internal const string PortSettingDiffersPrefix = "Port setting:";

    /// <summary>
    /// Makes the app's <c>PORT</c> the port the proxy routes to, unless the user set one (plan item 2.6).
    /// </summary>
    /// <remarks>
    /// A Node, Python or Go app that reads <c>PORT</c> and found none fell back to its own default --
    /// 3000, 5000, 8000 -- and ran a healthy container behind a 502 whenever that default was not the
    /// routed port, with nothing in the deploy log saying why. Written on every deploy, so an app
    /// created before this existed is put right on its next deploy.
    /// <para>
    /// What DeployAt writes it records (<see cref="DeployTargetConfig.ManagedPort"/>), and a value
    /// equal to that record is DeployAt's to move: the routed port changes between deploys without
    /// the user touching anything (a Dockerfile <c>EXPOSE</c> read per deploy, a port changed in
    /// Settings), and a <c>PORT</c> frozen at the first deploy's value routed the app to a 502 that
    /// the log then blamed on "this app's PORT setting". Any other value is the user's: never
    /// overwritten, and a differing one is named instead.
    /// </para>
    /// <para>Advisory: a provider error here is logged and the deploy goes on as it would have before.</para>
    /// </remarks>
    private async Task EnsurePortSettingAsync(
        Project project,
        DeploymentTarget target,
        DeployTarget deployTarget,
        Deployment deployment,
        ProviderCredentials credentials,
        DeployTargetConfig targetConfig,
        int routedPort,
        CancellationToken cancellationToken)
    {
        try
        {
            var management = _providerManagementFactory.GetManagement(target.ProviderName);
            if (management is null || string.IsNullOrWhiteSpace(deployTarget.ProviderProjectId))
            {
                return;
            }

            var appId = deployTarget.ProviderProjectId!;
            var routed = routedPort.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var managed = targetConfig.ManagedPort?.Trim();
            var existing = await management.ListEnvVarsAsync(credentials, appId, cancellationToken);

            var wanted = new List<string> { PortVariable };
            if (IsDotnetFramework(targetConfig.Framework))
            {
                wanted.Add(AspNetCoreHttpPortsVariable);
            }

            var wrote = false;
            foreach (var key in wanted)
            {
                var current = existing.FirstOrDefault(v => string.Equals(v.Key, key, StringComparison.Ordinal));

                // A hidden value cannot be compared; it is the user's, and left alone unremarked.
                if (current is not null && current.ValueHidden)
                {
                    continue;
                }

                var value = current?.Value?.Trim();
                if (string.Equals(value, routed, StringComparison.Ordinal))
                {
                    continue;
                }

                var ours = current is null ||
                    (!string.IsNullOrEmpty(managed) && string.Equals(value, managed, StringComparison.Ordinal));
                if (ours)
                {
                    await management.UpsertEnvVarAsync(
                        credentials,
                        appId,
                        new UpsertProviderEnvVarRequest(key, routed, ProviderEnvVarTypes.Plain, []),
                        cancellationToken);
                    wrote = true;

                    if (current is not null)
                    {
                        await LogAsync(
                            target,
                            deployment.Id,
                            $"{key} was {value}, set by DeployAt for the port it routed to before; it is now {routed}, "
                            + "the port DeployAt routes traffic to.",
                            cancellationToken);
                    }

                    continue;
                }

                await LogAsync(
                    target,
                    deployment.Id,
                    $"{PortSettingDiffersPrefix} this app's {key} setting is {value} "
                    + $"but DeployAt routes traffic to {routed}; the app will not be reachable unless they agree.",
                    cancellationToken);
            }

            if (wrote && !string.Equals(managed, routed, StringComparison.Ordinal))
            {
                // Re-read from the row as it stands, so nothing an earlier step of this deploy
                // recorded is put back to how the job loaded it.
                var config = DeployTargetConfig.Parse(deployTarget.ConfigJson);
                config.ManagedPort = routed;
                await DeployTargetConfigStore.SaveAsync(_db, project, deployTarget, config, cancellationToken);
                targetConfig.ManagedPort = routed;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not set PORT for target {TargetId}; deploying without it.", target.Id);
        }
    }

    /// <summary>
    /// Reads the container state after a deploy the provider called finished, writes what it shows
    /// to the deploy log, and fails the release when the new version is crash-looping or exited
    /// (plan item 4.35, <see cref="ContainerFailureCheck"/>).
    /// </summary>
    /// <remarks>
    /// Only after a success. After a failure the state is not this release's: Coolify's health gate
    /// has removed the new container and the status describes the old one, or the build failed and
    /// no new container ever ran.
    /// <para>
    /// A bad first reading is read again after <see cref="ContainerSettleDelay"/>, and the release
    /// fails only if the second agrees. Coolify refreshes status and restart counts on its own
    /// schedule, so the first read can still describe the moment before the new container started;
    /// failing a good release on that is worse than reporting a bad one a reading late. Advisory
    /// like every post-deploy read: a read that throws logs and keeps the success.
    /// </para>
    /// </remarks>
    /// <returns>The log sequence after any line written.</returns>
    private async Task<int> ReportContainerFailureAsync(
        IProviderContainerHealth containerHealth,
        IProviderRuntimeLogs? runtimeLogs,
        ProviderCredentials credentials,
        DeployTarget deployTarget,
        DeploymentTarget target,
        Deployment deployment,
        DateTimeOffset deployStartedAt,
        int sequence,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(deployTarget.ProviderProjectId))
        {
            return sequence;
        }

        ContainerFailureVerdict verdict;
        try
        {
            verdict = ContainerFailureCheck.Judge(
                await containerHealth.ReadContainerHealthAsync(credentials, deployTarget.ProviderProjectId, cancellationToken),
                deployStartedAt);
            // A bad reading is confirmed before it fails a release; one that shows the app still restarting is
            // read again before it is called live. The Go test app's reused image was "finished" seconds after
            // its container started, two crashes in, and the release was called live while it went on
            // restarting (2026-12-15).
            if (verdict.Reason is not null || verdict.StillSettling)
            {
                if (ContainerSettleDelay > TimeSpan.Zero)
                {
                    await Task.Delay(ContainerSettleDelay, _time, cancellationToken);
                }

                verdict = ContainerFailureCheck.Judge(
                    await containerHealth.ReadContainerHealthAsync(credentials, deployTarget.ProviderProjectId, cancellationToken),
                    deployStartedAt);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not read the container state for target {TargetId}; keeping the deploy's result.", target.Id);
            verdict = ContainerFailureCheck.Judge(
                ContainerHealthReading.Unreadable("the request failed"), deployStartedAt);
        }

        if (verdict.Line is not null)
        {
            sequence++;
            await PersistAndBroadcastLogAsync(target, deployment.Id, sequence, verdict.Line, cancellationToken);
        }

        if (verdict.Reason is not null)
        {
            var missing = await ReadMissingSettingsAsync(runtimeLogs, credentials, deployTarget, target, cancellationToken);
            if (missing.Count > 0)
            {
                sequence++;
                await PersistAndBroadcastLogAsync(target, deployment.Id, sequence, MissingSettingsAfterStart.Line(missing), cancellationToken);
                target.Status = DeploymentStatuses.NeedsSettings;
            }
            else
            {
                target.Status = DeploymentStatuses.Failed;
            }
        }

        return sequence;
    }

    /// <summary>
    /// The settings a release that crashed or stopped after starting says, in its own output, it is missing.
    /// Empty when it said none, or its output could not be read -- the release then fails as before.
    /// </summary>
    private async Task<IReadOnlyList<string>> ReadMissingSettingsAsync(
        IProviderRuntimeLogs? runtimeLogs,
        ProviderCredentials credentials,
        DeployTarget deployTarget,
        DeploymentTarget target,
        CancellationToken cancellationToken)
    {
        if (runtimeLogs is null || string.IsNullOrWhiteSpace(deployTarget.ProviderProjectId))
        {
            return [];
        }

        try
        {
            var output = await runtimeLogs.GetRuntimeLogsAsync(credentials, deployTarget.ProviderProjectId, 200, cancellationToken);
            return MissingSettingsAfterStart.Names(output);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not read the app's output for target {TargetId}; reporting the crash as a failure.", target.Id);
            return [];
        }
    }

    /// <summary>Reads the port the app announced from this target's persisted deploy log.</summary>
    /// <summary>
    /// Marks a release that started and never became healthy as needing settings when its own output in
    /// the deploy log names settings it lacks. A build failure is never read: its log is the build's.
    /// </summary>
    private async Task ReportMissingSettingsFromDeployLogAsync(
        DeploymentTarget target,
        Deployment deployment,
        CancellationToken cancellationToken)
    {
        try
        {
            var lines = await _db.DeploymentLogs
                .Where(l => l.DeploymentTargetId == target.Id)
                .OrderBy(l => l.Sequence)
                .Select(l => l.Line)
                .ToListAsync(cancellationToken);
            if (!lines.Any(l => l.Contains(ReleaseLogMarkers.CoolifyNeverHealthy, StringComparison.Ordinal)) ||
                lines.Any(l => l.StartsWith(ReleaseLogMarkers.NeedsSettingsPrefix, StringComparison.Ordinal)))
            {
                return;
            }

            var missing = MissingSettingsAfterStart.Names(string.Join('\n', lines));
            if (missing.Count == 0)
            {
                return;
            }

            await LogAsync(target, deployment.Id, MissingSettingsAfterStart.Line(missing), cancellationToken);
            target.Status = DeploymentStatuses.NeedsSettings;
            await PersistDeploymentTargetStateAsync(target, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not read the deploy log for missing settings on target {TargetId}.", target.Id);
        }
    }

        private async Task ReportListeningPortFromDeployLogAsync(
        DeploymentTarget target,
        Deployment deployment,
        int routedPort,
        CancellationToken cancellationToken)
    {
        try
        {
            var lines = await _db.DeploymentLogs
                .Where(l => l.DeploymentTargetId == target.Id)
                .OrderBy(l => l.Sequence)
                .Select(l => l.Line)
                .ToListAsync(cancellationToken);

            // Only a release whose new container started and then never became healthy says anything
            // about the port it took. Every other failure is a build failure, and its log holds the
            // build's own output -- a RUN step that starts a test server on a random port reads as the
            // app announcing it -- which the analyzer would then rank above the compile error.
            if (!lines.Any(l => l.Contains(ReleaseLogMarkers.CoolifyNeverHealthy, StringComparison.Ordinal)))
            {
                return;
            }

            await ReportListeningPortAsync(target, deployment, ListeningPortCheck.Parse(lines), routedPort, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not read the deploy log for a port check on target {TargetId}.", target.Id);
        }
    }

    /// <summary>
    /// Names, in the deploy log, a port the app took that the proxy cannot reach. Silent when it
    /// matches or nothing could be told: a guess about a port is worse than no line.
    /// </summary>
    private async Task ReportListeningPortAsync(
        DeploymentTarget target,
        Deployment deployment,
        IReadOnlyList<ListeningAnnouncement> listening,
        int routedPort,
        CancellationToken cancellationToken)
    {
        var verdict = ListeningPortCheck.Judge(listening, routedPort);
        var line = verdict.Kind switch
        {
            PortVerdictKind.Mismatch =>
                $"{ReleaseLogMarkers.PortMismatchPrefix} the app listens on port {verdict.Port} but DeployAt routes to {routedPort}. "
                + $"Make it listen on $PORT ({routedPort}), or change the port in Settings.",
            PortVerdictKind.LoopbackOnly =>
                $"{ReleaseLogMarkers.PortMismatchPrefix} the app listens only on 127.0.0.1:{verdict.Port}, which the proxy cannot reach. "
                + "Make it listen on 0.0.0.0.",
            _ => null
        };

        if (line is not null)
        {
            await LogAsync(target, deployment.Id, line, cancellationToken);
        }
    }

    /// <summary>
    /// Says so in the deploy log when the database scan could not read the repository.
    /// </summary>
    /// <remarks>
    /// Provisioning nothing because the app needs nothing, and provisioning nothing because nobody
    /// could look, used to produce identical output: none. Only one of them is safe.
    /// </remarks>
    /// <summary>
    /// Writes the target's settings from references (plan item 3.9) and puts what the writer says in the
    /// deploy log. Advisory: a failure is a warning and one log line, and the caller runs the previous wiring.
    /// </summary>
    private async Task<bool> WriteSettingsFromReferencesAsync(
        Project project,
        DeployTarget deployTarget,
        DeploymentTarget target,
        Deployment deployment,
        ProviderCredentials credentials,
        CancellationToken cancellationToken)
    {
        AppModel.ServiceEnvWriteResult result;
        try
        {
            result = await _serviceEnvironmentWriter.WriteAsync(project, deployTarget, deployment, credentials, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Could not set settings from references for target {TargetId}; using the previous wiring.", target.Id);
            result = new AppModel.ServiceEnvWriteResult(false,
                [AppModel.ServiceEnvironmentWriter.CouldNotWriteLine($"an unexpected {ex.GetType().Name}")]);
        }

        foreach (var line in result.LogLines)
        {
            await PersistAndBroadcastLogAsync(
                target,
                deployment.Id,
                await NextSequenceAsync(target.Id, cancellationToken),
                line,
                cancellationToken);
        }

        return result.Wrote;
    }

    private async Task ReportDatabaseScanAsync(
        DeploymentTarget target,
        Deployment deployment,
        string? note,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(note))
        {
            return;
        }

        await PersistAndBroadcastLogAsync(
            target,
            deployment.Id,
            await NextSequenceAsync(target.Id, cancellationToken),
            note,
            cancellationToken);
    }

    /// <summary>
    /// Key in a release's <c>ProvenanceJson</c> under which the run's first target keeps the GitHub
    /// deployment it opened (plan 4.9), so the target that finalizes the run can close the same one.
    /// </summary>
    internal const string GitHubDeploymentIdProvenanceKey = "githubDeploymentId";

    /// <summary>
    /// Tells GitHub the release started, once per deployment: only the run's first deployable target
    /// reports, and only when it holds no GitHub deployment yet. A Hangfire retry of that target would
    /// otherwise open a second GitHub deployment for the same commit, left pending forever. Advisory.
    /// </summary>
    private async Task ReportReleaseStartedAsync(
        DeploymentTarget target,
        Deployment deployment,
        Project project,
        CancellationToken cancellationToken)
    {
        try
        {
            if (ReadGitHubDeploymentId(target.ProvenanceJson) is not null ||
                !await IsFirstTargetOfRunAsync(target, deployment, project.DeployTargets.ToList(), cancellationToken))
            {
                return;
            }

            var gitHubDeploymentId = await _releaseStatus.ReportStartedAsync(deployment.Id, cancellationToken);
            if (gitHubDeploymentId is not { } id)
            {
                return;
            }

            target.ProvenanceJson = WithGitHubDeploymentId(target.ProvenanceJson, id);
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            await ReportReleaseStatusFailedAsync(target, deployment.Id, ex, cancellationToken);
        }
    }

    /// <summary>
    /// Tells GitHub how the release ended, with the GitHub deployment the run's first target opened
    /// (none when it could not open one: the reporter still sets the commit status). Called only once
    /// the run has a final status that is neither cancelled nor skipped. Advisory.
    /// </summary>
    private async Task ReportReleaseFinishedAsync(Deployment deployment, CancellationToken cancellationToken)
    {
        var gitHubDeploymentId = deployment.Targets
            .Select(t => ReadGitHubDeploymentId(t.ProvenanceJson))
            .FirstOrDefault(id => id is not null);
        try
        {
            await _releaseStatus.ReportFinishedAsync(deployment.Id, gitHubDeploymentId, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            var logTarget = deployment.Targets
                .Where(t => t.Status != DeploymentStatuses.Skipped)
                .OrderByDescending(t => ReadGitHubDeploymentId(t.ProvenanceJson) is not null)
                .FirstOrDefault() ?? deployment.Targets.First();
            await ReportReleaseStatusFailedAsync(logTarget, deployment.Id, ex, cancellationToken);
        }
    }

    private async Task ReportReleaseStatusFailedAsync(
        DeploymentTarget target,
        Guid deploymentId,
        Exception ex,
        CancellationToken cancellationToken)
    {
        // The exception text stays in the server log: a GitHub response can echo the request.
        _logger.LogWarning(ex, "Could not tell GitHub about deployment {DeploymentId}", deploymentId);
        try
        {
            await PersistAndBroadcastLogAsync(
                target,
                deploymentId,
                await NextSequenceAsync(target.Id, cancellationToken),
                $"Could not tell GitHub about this release ({DescribeGitHubFailure(ex)}).",
                cancellationToken);
        }
        catch (Exception logEx) when (logEx is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(logEx, "Could not write the GitHub status line for deployment {DeploymentId}", deploymentId);
        }
    }

    private static string DescribeGitHubFailure(Exception ex) => ex switch
    {
        DeployAIException d => d.Message.TrimEnd('.'),
        HttpRequestException => "GitHub could not be reached",
        TaskCanceledException or TimeoutException => "a request to GitHub timed out",
        _ => $"an unexpected {ex.GetType().Name}"
    };

    internal static long? ReadGitHubDeploymentId(string? provenanceJson)
    {
        if (string.IsNullOrWhiteSpace(provenanceJson))
        {
            return null;
        }

        try
        {
            return System.Text.Json.Nodes.JsonNode.Parse(provenanceJson) is System.Text.Json.Nodes.JsonObject provenance &&
                   provenance[GitHubDeploymentIdProvenanceKey] is System.Text.Json.Nodes.JsonValue value &&
                   value.TryGetValue<long>(out var id)
                ? id
                : null;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    /// <summary>Adds the key to the release's provenance, keeping whatever else it already records.</summary>
    internal static string WithGitHubDeploymentId(string? provenanceJson, long gitHubDeploymentId)
    {
        System.Text.Json.Nodes.JsonObject provenance;
        try
        {
            provenance = string.IsNullOrWhiteSpace(provenanceJson)
                ? new System.Text.Json.Nodes.JsonObject()
                : System.Text.Json.Nodes.JsonNode.Parse(provenanceJson) as System.Text.Json.Nodes.JsonObject
                  ?? new System.Text.Json.Nodes.JsonObject();
        }
        catch (System.Text.Json.JsonException)
        {
            provenance = new System.Text.Json.Nodes.JsonObject();
        }

        provenance[GitHubDeploymentIdProvenanceKey] = gitHubDeploymentId;
        return provenance.ToJsonString();
    }

    private async Task PersistAndBroadcastLogAsync(
        DeploymentTarget target,
        Guid deploymentId,
        int sequence,
        string line,
        CancellationToken cancellationToken)
    {
        // Exception messages reach this line as they are, and one from the operator's Coolify names its host.
        line = _redactor?.Redact(line) ?? line;
        await _db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            INSERT INTO deployment_logs ("DeploymentTargetId", "Line", "LoggedAt", "Sequence")
            VALUES ({target.Id}, {line}, {DateTimeOffset.UtcNow}, {sequence})
            """,
            cancellationToken);

        await _hub.Clients.Group(deploymentId.ToString())
            .SendAsync("LogLine", deploymentId, target.ProviderName, sequence, line, target.Id, cancellationToken);
    }

    /// <remarks>
    /// Carries the target's id. A website and a server on one Coolify both say "coolify", and with the provider
    /// name alone the page marked both online the moment the first one was.
    /// </remarks>
    private async Task BroadcastStatusAsync(DeploymentTarget target, CancellationToken cancellationToken = default)
    {
        await _hub.Clients.Group(target.DeploymentId.ToString())
            .SendAsync("StatusChanged", target.DeploymentId, target.ProviderName, target.Status, target.Id, cancellationToken);
    }

    private async Task<int> NextSequenceAsync(Guid deploymentTargetId, CancellationToken cancellationToken)
    {
        var max = await _db.DeploymentLogs
            .Where(l => l.DeploymentTargetId == deploymentTargetId)
            .Select(l => (int?)l.Sequence)
            .MaxAsync(cancellationToken);
        return (max ?? 0) + 1;
    }

    private static string MapStatus(DeploymentStatusKind status) => status switch
    {
        DeploymentStatusKind.Success => DeploymentStatuses.Success,
        DeploymentStatusKind.Failed => DeploymentStatuses.Failed,
        DeploymentStatusKind.InProgress => DeploymentStatuses.InProgress,
        DeploymentStatusKind.Pending => DeploymentStatuses.Pending,
        _ => DeploymentStatuses.InProgress
    };

    /// <summary>
    /// Whether this successful deploy should attach a compose app's domain to its web service.
    /// Coolify only, and only a compose target — unlike a single-app deploy, a compose app's
    /// domain is never set anywhere by anything else, so this doesn't wait for one to already
    /// exist; the provider derives its own default when none is given.
    /// </summary>
    internal static bool ShouldAssignComposeDomain(string providerName, DeployTargetConfig config) =>
        string.Equals(providerName, ProviderNameValues.Coolify, StringComparison.OrdinalIgnoreCase) &&
        config.IsComposeTarget;

    /// <summary>
    /// As <see cref="ResolveComposeDomain(DeployTargetConfig)"/>, but every domain already proven to reach
    /// the server keeps its https:// FQDN, all of them comma-separated (Coolify's
    /// <c>docker_compose_domains</c> takes a comma-separated list per service), primary first.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This step runs after every deploy, including the routing deploy the domain reconciler triggers right
    /// after it attached https://&lt;app&gt;.deployat.com (plan item 6.6). Writing the sslip.io default there
    /// replaced the proven domain on the one deploy meant to route it, so the certificate could never issue.
    /// <paramref name="provenHostnames"/> come only from domains past the DNS gate (Assigned or later), so
    /// the https:// here is the gate's answer, not a guess.
    /// </para>
    /// <para>
    /// The assignment replaces the service's whole list, so sending only the first proven hostname dropped
    /// the route of every other: an app with a custom domain and a .deployat.com address lost one of them on
    /// every deploy. A typed domain not yet proven keeps the http:// route it had before 6.6. With nothing
    /// proven, the answer is exactly the pre-6.6 one.
    /// </para>
    /// </remarks>
    internal static string? ResolveComposeDomain(DeployTargetConfig config, IReadOnlyList<string> provenHostnames)
    {
        var proven = provenHostnames
            .Select(NormalizeHost)
            .Where(host => host.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (proven.Count == 0)
        {
            return ResolveComposeDomain(config);
        }

        var domains = proven.Select(host => $"https://{host}").ToList();
        var typed = NormalizeHost(config.CustomDomain);
        if (typed.Length > 0 && !proven.Contains(typed, StringComparer.OrdinalIgnoreCase))
        {
            domains.Add($"http://{typed}");
        }

        return string.Join(',', domains);
    }

    /// <summary>A hostname with any scheme, surrounding slashes and whitespace removed, lower case; empty for none.</summary>
    private static string NormalizeHost(string? value)
    {
        var host = (value ?? string.Empty).Trim();
        var scheme = host.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0)
        {
            host = host[(scheme + 3)..];
        }

        return host.Trim('/').Trim().ToLowerInvariant();
    }

    /// <summary>Every domain of the target that has passed the DNS gate and been attached, primary first; empty when none has.</summary>
    private async Task<IReadOnlyList<string>> ProvenDomainsAsync(Guid deployTargetId, CancellationToken cancellationToken) =>
        await _db.ProjectDomains.AsNoTracking()
            .Where(d => d.DeployTargetId == deployTargetId &&
                        (d.Status == DomainStatus.Assigned || d.Status == DomainStatus.CertificatePending || d.Status == DomainStatus.Active))
            .OrderByDescending(d => d.IsPrimary)
            .ThenBy(d => d.Hostname)
            .Select(d => d.Hostname)
            .ToListAsync(cancellationToken);

    /// <summary>
    /// The domain to attach on this deploy when none is proven: the one the user asked for, or null to let
    /// the provider derive its sslip.io default. Null means "no preference", never "leave the domain
    /// alone" — the assignment runs on every deploy either way.
    /// </summary>
    /// <remarks>
    /// The scheme is always http:// while nothing verifies DNS. Coolify's domain assignment runs
    /// every scheme-less value through NormalizeUrl, which upgrades it to https://, and an https://
    /// FQDN makes Traefik start an ACME challenge the moment it lands. Against a domain whose A
    /// record does not point at the server yet that challenge fails, spends one of Let's Encrypt's
    /// five failed validations per hour, and leaves Traefik serving its own self-signed certificate
    /// — while the deploy still reports success, so nobody looks. Sending the scheme explicitly
    /// keeps that upgrade from happening by accident. The switch to https:// belongs with the DNS
    /// check that earns it, not with the persistence fix that made a custom domain reachable here
    /// at all.
    /// </remarks>
    internal static string? ResolveComposeDomain(DeployTargetConfig config)
    {
        if (string.IsNullOrWhiteSpace(config.CustomDomain))
        {
            return null;
        }

        var host = config.CustomDomain.Trim();
        var scheme = host.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0)
        {
            host = host[(scheme + 3)..];
        }

        host = host.Trim('/');
        return host.Length == 0 ? null : $"http://{host}";
    }

    /// <summary>
    /// The commit this deployment builds: the one recorded when it was triggered (or adopted since,
    /// when DeployAI committed a generated file), else the branch head now — which is then
    /// recorded, so the deployment says what ran and a restore can find it again.
    /// </summary>
    /// <returns>Null only when the branch head could not be read; the deploy then builds the head
    /// of the branch, as it did before commits were pinned, and the log says so.</returns>
    private async Task<string?> ResolveDeploymentCommitAsync(
        Project project,
        Deployment deployment,
        DeploymentTarget target,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(deployment.GitCommitSha))
        {
            return deployment.GitCommitSha;
        }

        string? commitSha;
        try
        {
            commitSha = await ResolveGitHubCommitShaAsync(project, deployment.Branch, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not resolve the head of {Branch} for target {TargetId}.", deployment.Branch, target.Id);
            commitSha = null;
        }

        if (string.IsNullOrWhiteSpace(commitSha))
        {
            await PersistAndBroadcastLogAsync(
                target,
                deployment.Id,
                await NextSequenceAsync(target.Id, cancellationToken),
                $"Could not read which commit {deployment.Branch} points at, so this deploy builds whatever "
                + "the head of the branch is when the build starts, and which commit that was is not recorded.",
                cancellationToken);
            return null;
        }

        await RecordDeploymentCommitAsync(deployment, commitSha, cancellationToken);
        return commitSha;
    }

    /// <summary>
    /// Makes <paramref name="commitSha"/> the commit this deployment builds and reports.
    /// </summary>
    /// <remarks>
    /// Used when DeployAI itself committed to the branch during the deploy (a regenerated
    /// Dockerfile): the commit recorded at trigger time predates that write, and a deploy pinned to
    /// it would build the old Dockerfile — the fix landing one deploy late, the shape the
    /// regeneration on every deploy exists to end.
    /// </remarks>
    private async Task RecordDeploymentCommitAsync(
        Deployment deployment,
        string? commitSha,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(commitSha) ||
            string.Equals(commitSha, deployment.GitCommitSha, StringComparison.Ordinal))
        {
            return;
        }

        deployment.GitCommitSha = commitSha;
        await _db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE deployments
            SET "GitCommitSha" = {deployment.GitCommitSha}
            WHERE "Id" = {deployment.Id}
            """,
            cancellationToken);
    }

    /// <summary>
    /// Pins the application to this deployment's branch and commit before it is deployed.
    /// </summary>
    /// <remarks>
    /// A pin that fails does not fail the deploy: the deploy goes ahead on whatever the app was
    /// already set to build, which is what every deploy did before pinning existed — but the log
    /// says so, because building something other than what was asked for must never be silent.
    /// </remarks>
    private async Task PinCommitAsync(
        IProviderCommitPinning commitPinning,
        ProviderCredentials credentials,
        string providerProjectId,
        Deployment deployment,
        DeploymentTarget target,
        string? commitSha,
        CancellationToken cancellationToken)
    {
        try
        {
            await commitPinning.PinCommitAsync(
                credentials, providerProjectId, deployment.Branch, commitSha, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not pin target {TargetId} to {Branch}@{Commit}.", target.Id, deployment.Branch, commitSha);
            var what = string.IsNullOrWhiteSpace(commitSha) ? deployment.Branch : $"commit {ShortSha(commitSha)} on {deployment.Branch}";
            await PersistAndBroadcastLogAsync(
                target,
                deployment.Id,
                await NextSequenceAsync(target.Id, cancellationToken),
                $"Could not point this app at {what} ({ex.Message}). It builds whatever it was already set "
                + "to build, which may be a different branch or commit.",
                cancellationToken);
        }
    }

    /// <summary>
    /// Takes the pin off once the deploy is over. Never throws, and ignores cancellation: it runs
    /// from a finally, and a pin left behind by a cancelled or crashed run is exactly the frozen
    /// app this exists to prevent.
    /// </summary>
    private async Task ReleaseCommitPinAsync(
        IProviderCommitPinning commitPinning,
        ProviderCredentials credentials,
        string providerProjectId,
        Deployment deployment,
        DeploymentTarget target)
    {
        try
        {
            await commitPinning.ReleaseCommitPinAsync(credentials, providerProjectId, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not release the commit pin on target {TargetId}.", target.Id);
            try
            {
                await PersistAndBroadcastLogAsync(
                    target,
                    deployment.Id,
                    await NextSequenceAsync(target.Id, CancellationToken.None),
                    $"This app is still pinned to the commit just deployed ({ex.Message}). Redeploys started "
                    + "from the hosting dashboard will rebuild that commit until the next deploy from DeployAt.",
                    CancellationToken.None);
            }
            catch (Exception logEx)
            {
                _logger.LogWarning(logEx, "Could not record the unreleased pin for target {TargetId}.", target.Id);
            }
        }
    }

    private static string ShortSha(string commitSha) =>
        commitSha.Length > 7 ? commitSha[..7] : commitSha;

    /// <summary>
    /// The deploy-log line for a platform app's container limits (plan item 6.3). A compose app's line
    /// says it is not limited: Coolify reads a compose app's limits from its compose file, never from
    /// the application, so claiming the ceiling there would be a confident wrong answer.
    /// </summary>
    internal static string PlatformLimitsLine(ContainerLimits limits, bool isCompose) =>
        isCompose
            ? $"On DeployAt's servers each app may use at most {limits.Describe()}, but Coolify takes a compose app's limits from its compose file, so this app's containers are not limited yet."
            : $"On DeployAt's servers this app may use at most {limits.Describe()}; DeployAt sets that again on every deploy.";

    private async Task<string?> ResolveGitHubCommitShaAsync(
        Project project,
        string branch,
        CancellationToken cancellationToken)
    {
        var parts = project.GitHubRepoFullName.Split('/', 2, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2)
        {
            return null;
        }

        var user = await _db.Users.FirstAsync(u => u.Id == project.UserId, cancellationToken);
        var token = _encryption.Decrypt(user.GitHubTokenEncrypted);
        return await _gitHubService.GetBranchHeadShaAsync(token, parts[0], parts[1], branch, cancellationToken);
    }

    /// <summary>
    /// Where Railway builds a Docker target from: the unit detection bound to it at the deployment's
    /// pinned commit when that unit settles its Dockerfile and build context (plan item 1.29), else
    /// exactly what the target stores.
    /// </summary>
    /// <remarks>
    /// D12: <c>apps/api/Dockerfile</c> with <c>COPY apps/api/package.json ./</c> was given the build
    /// context <c>apps/api</c> by a heuristic over the Dockerfile's COPY lines -- a context in which
    /// <c>apps/api/package.json</c> does not exist -- and the Railway build failed on it, while
    /// detection had already worked out that the context is the repository root. Plan item 1.29 put
    /// detection first; the heuristic stayed as the fallback until plan item 1.41, so D12's wrong answer
    /// came back whenever detection could not settle the build. Now the configured paths are kept as
    /// they are, and the deploy log says which and why. Per deploy and never written to ConfigJson
    /// (DD-7). Advisory: a detection that fails leaves the stored build, not a failed deploy.
    /// </remarks>
    private async Task ApplyResolvedDockerBuildEnvironmentAsync(
        Project project,
        DeployTarget deployTarget,
        Deployment deployment,
        DeploymentTarget target,
        DeployTargetConfig config,
        IDictionary<string, string> environment,
        CancellationToken cancellationToken)
    {
        var buildRef = deployment.GitCommitSha ?? deployment.Branch;

        string why;
        try
        {
            var detection = await _detection.DetectForTargetAsync(project, deployTarget, buildRef, cancellationToken);
            if (detection.Unit is { } unit && DockerBuildEnvironmentResolver.FromUnit(unit) is { } unitEntries)
            {
                foreach (var entry in unitEntries)
                {
                    environment[entry.Key] = entry.Value;
                }

                // A unit at the repository root has no service folder; the stored one would otherwise
                // ride along and steer the provider's own path resolution.
                if (!unitEntries.ContainsKey("serviceDirectory"))
                {
                    environment.Remove("serviceDirectory");
                }

                var context = unitEntries["rootDirectory"];
                var dockerfile = unitEntries["dockerUsesRepositoryRoot"] == "true"
                    ? unitEntries["dockerfilePath"]
                    : InDirectory(context, unitEntries["dockerfilePath"]);
                await LogAsync(
                    target,
                    deployment.Id,
                    $"Building from {dockerfile} with context {DisplayDirectory(context == "." ? string.Empty : context)} (detected).",
                    cancellationToken);
                return;
            }

            why = detection.Unit is null
                ? detection.Reason ?? "no deployable unit is bound to this target"
                : "the bound unit does not settle a Dockerfile build and its context";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            why = $"detection failed: {ex.Message}";
        }
        finally
        {
            // Detection may store a new unit binding on the target; it must not ride along as a
            // pending change for a later SaveChanges.
            DetachDeployTargetChanges();
        }

        _logger.LogInformation(
            "Railway Docker target {TargetId} builds from its configured paths, not detection: {Why}",
            deployTarget.Id,
            why);

        // Nothing is read and nothing is re-guessed: the environment already carries the stored
        // rootDirectory, serviceDirectory and dockerfilePath (ToEnvironmentEntries), and the provider
        // resolves them the way it always has.
        var configuredContext = config.RootDirectory?.Trim().Trim('/') is { Length: > 0 } root && root != "."
            ? root
            : string.Empty;
        var configuredDockerfile = config.DockerfilePath?.Trim().Trim('/') is { Length: > 0 } configured
            ? configured
            : InDirectory(config.ServiceDirectory?.Trim().Trim('/') ?? configuredContext, "Dockerfile");
        await LogAsync(
            target,
            deployment.Id,
            $"Building from the configured Dockerfile {configuredDockerfile} with context {DisplayDirectory(configuredContext)}; "
            + $"detection could not settle the build ({why}).",
            cancellationToken);
    }

    /// <summary>The environment key the Railway provider reads as the service's <c>preDeployCommand</c>.</summary>
    private const string RailwayPreDeployCommandKey = "preDeployCommand";

    /// <summary>
    /// Decides, per deploy, what Railway's <c>preDeployCommand</c> should be for a server target and
    /// puts the decision in <paramref name="environment"/> for the provider (plan item 2.12): the
    /// bound unit's settled release command; <c>""</c> to clear one DeployAt set before and the
    /// repository no longer declares; or no key at all, which leaves Railway's value as it is.
    /// </summary>
    /// <remarks>
    /// Plans 2.4, 2.5 and 2.8 taught detection the migrate step of a Prisma, Django, Alembic or Laravel
    /// app, and only a Coolify Nixpacks build ever ran it: the same app on Railway met an empty
    /// database. Railway has the hook Coolify lacks -- a pre-deploy command run in a container of the
    /// NEW image before traffic moves, which stops the deploy when it fails -- so nothing is wrapped
    /// into the start command here. Sent on every deploy, so a service created before this existed
    /// gets it on its next one. Only a command DeployAt recorded writing
    /// (<see cref="DeployTargetConfig.ManagedPreDeployCommand"/>) is ever cleared; one the user set in
    /// Railway's dashboard is theirs. When detection cannot answer, nothing is sent and the record is
    /// kept: "could not look" must not read as "there is none". Advisory: a failure here is logged
    /// and the deploy goes on as it would have before.
    /// </remarks>
    private async Task ApplyRailwayReleaseCommandAsync(
        Project project,
        DeployTarget deployTarget,
        Deployment deployment,
        DeploymentTarget target,
        DeployTargetConfig targetConfig,
        IDictionary<string, string> environment,
        CancellationToken cancellationToken)
    {
        string notChecked;
        try
        {
            TargetDetection detection;
            try
            {
                detection = await _detection.DetectForTargetAsync(
                    project, deployTarget, deployment.GitCommitSha ?? deployment.Branch, cancellationToken);
            }
            finally
            {
                // Detection may store a new unit binding on the target; it must not ride along as a
                // pending change for a later SaveChanges.
                DetachDeployTargetChanges();
            }

            var managed = string.IsNullOrWhiteSpace(targetConfig.ManagedPreDeployCommand)
                ? null
                : targetConfig.ManagedPreDeployCommand.Trim();

            if (detection.Unit is not { } unit)
            {
                notChecked = detection.Reason ?? "no deployable unit is bound to this server";
            }
            else if (CoolifyUnitBuild.SettledRelease(unit) is { } release)
            {
                var command = release.Value!.Trim();
                environment[RailwayPreDeployCommandKey] = command;
                if (!string.Equals(managed, command, StringComparison.Ordinal))
                {
                    await SaveManagedPreDeployCommandAsync(project, deployTarget, targetConfig, command, cancellationToken);
                }

                await LogAsync(
                    target,
                    deployment.Id,
                    $"Before the new version takes traffic Railway runs {command} ({CoolifyUnitBuild.ReleaseBecause(release)}) "
                    + "in a container of the new image; if it fails, the deploy stops and the current version keeps serving.",
                    cancellationToken);
                return;
            }
            else if (unit.Run.ReleaseCommand is not { } looked ||
                     looked.Status == DetectionStatus.Inconclusive)
            {
                notChecked = unit.Run.ReleaseCommand?.Reason
                    ?? "detection did not look for a release command in this repository";
            }
            else
            {
                // Detection looked and found none (a .NET server among them: its entrypoint migrates).
                // Only DeployAt's own earlier command is taken back.
                if (managed is not null)
                {
                    environment[RailwayPreDeployCommandKey] = string.Empty;
                    await SaveManagedPreDeployCommandAsync(project, deployTarget, targetConfig, null, cancellationToken);
                    await LogAsync(
                        target,
                        deployment.Id,
                        $"DeployAt removed the release command it had set ({managed}): "
                        + $"{looked.Reason ?? "the repository no longer declares one"}. "
                        + "Railway no longer runs it before the new version takes traffic.",
                        cancellationToken);
                }

                return;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Release command check failed for Railway target {TargetId}; deploying without it.", target.Id);
            notChecked = $"detection failed: {ex.Message}";
        }

        // Whatever was decided before the failure is withdrawn: sending half a decision could clear
        // a command without the record that says DeployAt did.
        environment.Remove(RailwayPreDeployCommandKey);
        try
        {
            await LogAsync(target, deployment.Id, $"Release command not checked on this deploy: {notChecked}.", cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not log the release command note for target {TargetId}.", target.Id);
        }
    }

    /// <summary>Records (or, with <c>null</c>, forgets) the release command DeployAt set on Railway.</summary>
    private async Task SaveManagedPreDeployCommandAsync(
        Project project,
        DeployTarget deployTarget,
        DeployTargetConfig targetConfig,
        string? command,
        CancellationToken cancellationToken)
    {
        // Re-read from the row as it stands, so nothing an earlier step of this deploy recorded is put
        // back to how the job loaded it.
        var config = DeployTargetConfig.Parse(deployTarget.ConfigJson);
        config.ManagedPreDeployCommand = command;
        await DeployTargetConfigStore.SaveAsync(_db, project, deployTarget, config, cancellationToken);
        targetConfig.ManagedPreDeployCommand = command;
    }
}
