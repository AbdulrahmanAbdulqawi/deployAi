using System.Text.Json;
using DeployAI.Core.Deployments;
using DeployAI.Core.Exceptions;
using DeployAI.Core.Providers;
using DeployAI.Core.Security;
using DeployAI.Data;
using DeployAI.Data.Entities;
using Hangfire;
using Microsoft.EntityFrameworkCore;

namespace DeployAI.Api.Services.Releases;

/// <summary>How going back to a release would bring it back (plan item 4.7, DD-8).</summary>
public enum ReleaseRestoreKind
{
    /// <summary>The provider still keeps the release's image; it starts again with no build.</summary>
    Instant,

    /// <summary>The provider no longer keeps the image; the release's commit is rebuilt, pinned.</summary>
    Rebuild,

    /// <summary>DeployAt could not read which images the provider keeps; not "none kept".</summary>
    Unknown,

    /// <summary>The release cannot be gone back to: no commit was recorded, or the provider cannot do it.</summary>
    Unavailable
}

/// <summary>Wire values of <see cref="ReleaseRestoreKind"/>.</summary>
public static class ReleaseRestoreKindValues
{
    public const string Instant = "instant";
    public const string Rebuild = "rebuild";
    public const string Unknown = "unknown";
    public const string Unavailable = "unavailable";

    /// <summary>Converts a <see cref="ReleaseRestoreKind"/> to its wire string.</summary>
    public static string ToValue(ReleaseRestoreKind kind) => kind switch
    {
        ReleaseRestoreKind.Instant => Instant,
        ReleaseRestoreKind.Rebuild => Rebuild,
        ReleaseRestoreKind.Unknown => Unknown,
        ReleaseRestoreKind.Unavailable => Unavailable,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown restore kind.")
    };
}

/// <summary>One past live release of a service, as the "go back" list shows it. Never carries the environment itself.</summary>
public sealed record ServiceReleaseSummary(
    Guid DeploymentId,
    Guid DeploymentTargetId,
    string? CommitSha,
    string? CommitMessage,
    DateTimeOffset CreatedAt,
    bool IsCurrent,
    bool HasEnvSnapshot,
    ReleaseRestoreKind RestoreKind,
    string? RestoreReason);

/// <summary>The releases of one deployable service, newest first.</summary>
public sealed record ServiceReleaseList(
    Guid DeployTargetId,
    string? Role,
    string ProviderName,
    IReadOnlyList<ServiceReleaseSummary> Releases);

/// <summary>A project's releases per service, and whether a rollback is holding its automatic deploys.</summary>
public sealed record ProjectReleases(
    Guid ProjectId,
    bool AutoDeployPausedByRollback,
    DateTimeOffset? AutoDeployPausedAt,
    IReadOnlyList<ServiceReleaseList> Services);

/// <summary>
/// What became of a request to go back. <see cref="Started"/> false means it stood aside (a deploy of the
/// app is running) and nothing was changed; <see cref="Message"/> says why. <see cref="CouldNotStart"/> means
/// the rollback was recorded but neither the kept image nor a rebuild could be started: the version that was
/// live stays live, though the settings may already have been put back.
/// </summary>
public sealed record ReleaseRollbackOutcome(
    bool Started,
    Guid? DeploymentId,
    Guid? DeploymentTargetId,
    ReleaseRestoreKind? RestoreKind,
    string Message,
    bool CouldNotStart = false);

/// <summary>
/// Going back to an earlier release of one service (plan item 4.7, doc 14 §3.3, DD-8): from the image the
/// provider kept when it still has one, otherwise by rebuilding that release's commit pinned, with the
/// environment the release ran with. Automatic deploys are held until the user resumes them.
/// </summary>
public interface IReleaseRollbackService
{
    /// <summary>The last <see cref="ReleaseRollbackService.ReleasesPerService"/> live releases of each deployable service.</summary>
    Task<ProjectReleases> ListReleasesAsync(Guid projectId, Guid userId, CancellationToken cancellationToken);

    /// <summary>Starts going back to the release <paramref name="deploymentTargetId"/> names.</summary>
    Task<ReleaseRollbackOutcome> RollbackAsync(Guid deploymentTargetId, Guid userId, CancellationToken cancellationToken);

    /// <summary>
    /// Puts back the release <paramref name="deploymentTargetId"/> names for "restore" after a failed or partial
    /// deployment (plan item 4.39): as <see cref="RollbackAsync"/>, except that the release may still be the one
    /// recorded live.
    /// </summary>
    Task<ReleaseRollbackOutcome> RestoreReleaseAsync(Guid deploymentTargetId, Guid userId, CancellationToken cancellationToken);

    /// <summary>Lets pushes deploy again after a rollback held them.</summary>
    Task ResumeAutoDeployAsync(Guid projectId, Guid userId, CancellationToken cancellationToken);
}

/// <inheritdoc />
public sealed class ReleaseRollbackService(
    DeployAIDbContext db,
    IProviderFactory providerFactory,
    IProviderManagementFactory managementFactory,
    IProviderCredentialTokenService tokens,
    IEncryptionService encryption,
    IBackgroundJobClient backgroundJobs,
    IDeployTargetRunGate runGate,
    IGitHubReleaseStatusReporter releaseStatus,
    ILogger<ReleaseRollbackService> logger) : IReleaseRollbackService
{
    /// <summary>How many past releases of a service the list offers (doc 14 DD-8).</summary>
    public const int ReleasesPerService = 10;

    internal const string MigrationsLine = "Database migrations are not undone by going back.";

    /// <summary>
    /// The settings are written back before the version is started, so a rollback that then fails leaves
    /// the live app on the older settings. The log says so rather than only that the version stays live.
    /// </summary>
    internal static string SettingsNote(DeploymentTarget row) =>
        row.EnvSnapshotEncrypted is { Length: > 0 }
            ? " The settings that version ran with were already put back, so the running version may be using them; check the site."
            : "";

    internal const string NotSupportedMessage = "Going back to an earlier version is available for Coolify apps.";

    public async Task<ProjectReleases> ListReleasesAsync(Guid projectId, Guid userId, CancellationToken cancellationToken)
    {
        var project = await db.Projects
            .AsNoTracking()
            .Include(p => p.DeployTargets)
            .ThenInclude(t => t.Credential)
            .FirstOrDefaultAsync(p => p.Id == projectId && p.UserId == userId, cancellationToken)
            ?? throw new DeployAIException("not_found", "We couldn't find that app.");

        // The project's targets are the live ones: a removed app (D-G) lists no versions to go back to.
        // A live target's releases are read by id below, with no navigation the filter could empty.
        var services = new List<ServiceReleaseList>();
        foreach (var target in project.DeployTargets
                     .Where(t => DeployTargetConfig.Parse(t.ConfigJson).IsDeployableTarget)
                     .OrderBy(t => t.CreatedAt))
        {
            var releases = await LiveReleasesAsync(target.Id, cancellationToken);
            var (provider, rollback) = Capabilities(target.ProviderName);
            RetainedReleaseImages? retained = null;
            if (releases.Count > 0 && rollback is not null && provider is IProviderCommitPinning && target.Credential is not null)
            {
                retained = await ReadRetainedAsync(rollback, target, cancellationToken);
            }

            services.Add(new ServiceReleaseList(
                target.Id,
                DeployTargetConfig.Parse(target.ConfigJson).Role,
                target.ProviderName,
                releases.Select(r => Summarise(r, target, rollback is not null && provider is IProviderCommitPinning, retained)).ToList()));
        }

        return new ProjectReleases(project.Id, project.AutoDeployPausedByRollback, project.AutoDeployPausedAt, services);
    }

    public Task<ReleaseRollbackOutcome> RollbackAsync(Guid deploymentTargetId, Guid userId, CancellationToken cancellationToken) =>
        GoBackAsync(deploymentTargetId, userId, allowCurrent: false, cancellationToken);

    /// <remarks>
    /// A failed deploy never moves the current-release pointer, so after one the release that was live before
    /// it is still recorded current — whether or not the app is still running it. Restore puts that release
    /// back on purpose; refusing it as "the one running now" left restore unable to do its one job.
    /// </remarks>
    public Task<ReleaseRollbackOutcome> RestoreReleaseAsync(Guid deploymentTargetId, Guid userId, CancellationToken cancellationToken) =>
        GoBackAsync(deploymentTargetId, userId, allowCurrent: true, cancellationToken);

    private async Task<ReleaseRollbackOutcome> GoBackAsync(Guid deploymentTargetId, Guid userId, bool allowCurrent, CancellationToken cancellationToken)
    {
        var release = await db.DeploymentTargets
            .Include(t => t.Deployment)
            .ThenInclude(d => d.Project)
            .Include(t => t.DeployTarget)
            .ThenInclude(t => t.Credential)
            .FirstOrDefaultAsync(t => t.Id == deploymentTargetId && t.Deployment.Project.UserId == userId, cancellationToken)
            ?? throw new DeployAIException("not_found", "We couldn't find that version.");

        var deployTarget = release.DeployTarget;
        var (provider, rollback) = Capabilities(deployTarget.ProviderName);
        if (provider is not IProviderCommitPinning pinning || rollback is null)
        {
            // Railway and Vercel keep the deployment-level restore (POST deployments/{id}/restore).
            throw new DeployAIException("invalid_state", NotSupportedMessage);
        }

        if (!allowCurrent && deployTarget.CurrentReleaseId == release.Id)
        {
            throw new DeployAIException("invalid_state", "That version is the one running now.");
        }

        if (release.Status != DeploymentStatuses.Success || release.Stage == ServiceReleaseStageValues.Skipped)
        {
            throw new DeployAIException("invalid_state", "Only a version that went live can be gone back to.");
        }

        var commitSha = release.Deployment.GitCommitSha;
        if (string.IsNullOrWhiteSpace(commitSha))
        {
            throw new DeployAIException(
                "invalid_state",
                "That version's commit was not recorded, so DeployAt cannot tell what to go back to.");
        }

        if (deployTarget.Credential is null || string.IsNullOrWhiteSpace(deployTarget.ProviderProjectId))
        {
            throw new DeployAIException("invalid_state", "This app's hosting connection is missing.");
        }

        // The pin is one field per app, as for restore: pinned mid-flight, a running deploy would build
        // this commit and then unpin it. A check, not a claim (plan item 2.18).
        var running = await runGate.FindRunInProgressAsync(deployTarget.Id, cancellationToken);
        if (running is not null)
        {
            return new ReleaseRollbackOutcome(
                false, null, null, null,
                $"A deploy of this app started at {running.StartedAt.UtcDateTime:yyyy-MM-dd HH:mm} UTC is still running; go back once it finishes.");
        }

        var credentials = new ProviderCredentials(await tokens.GetTokenAsync(deployTarget.Credential, cancellationToken));
        var now = DateTimeOffset.UtcNow;
        var shortSha = Short(commitSha);
        var deployment = new Deployment
        {
            Id = Guid.NewGuid(),
            ProjectId = release.Deployment.ProjectId,
            Branch = release.Deployment.Branch,
            TriggeredBy = DeploymentTriggeredByValues.Rollback,
            Status = DeploymentStatuses.InProgress,
            CreatedAt = now,
            StartedAt = now,
            GitCommitSha = commitSha,
            GitCommitMessage = release.Deployment.GitCommitMessage,
            // Plan item 5.1: a rollback deploys into the environment the app runs in.
            EnvironmentId = deployTarget.EnvironmentId ?? release.Deployment.EnvironmentId
        };
        var row = new DeploymentTarget
        {
            Id = Guid.NewGuid(),
            DeploymentId = deployment.Id,
            DeployTargetId = deployTarget.Id,
            ProviderName = deployTarget.ProviderName,
            Status = DeploymentStatuses.InProgress,
            StartedAt = now,
            Stage = ServiceReleaseStageValues.Preparing,
            ImageTag = release.ImageTag,
            SettingsHash = release.SettingsHash,
            EnvHash = release.EnvHash
        };
        deployment.Targets.Add(row);
        db.Deployments.Add(deployment);

        // Held before anything changes on the provider: a push landing mid-rollback would otherwise
        // deploy today's code over the version the user just asked for.
        var project = release.Deployment.Project;
        project.AutoDeployPausedByRollback = true;
        project.AutoDeployPausedAt = now;

        var log = new RollbackLog(db, row.Id);
        log.Add($"Going back to {shortSha}, the version deployed {release.Deployment.CreatedAt.UtcDateTime:yyyy-MM-dd HH:mm} UTC.");
        log.Add(MigrationsLine);
        await db.SaveChangesAsync(cancellationToken);

        await ReportStartedAsync(releaseStatus, row, logger, cancellationToken);

        await RestoreEnvironmentAsync(release, row, deployTarget, credentials, log, cancellationToken);

        var kind = await TryInstantAsync(rollback, credentials, deployTarget, commitSha, row, log, cancellationToken);
        if (kind is null)
        {
            try
            {
                await RebuildPinnedAsync(provider, pinning, credentials, deployTarget, release.Deployment.Branch, commitSha, row, cancellationToken);
                kind = ReleaseRestoreKind.Rebuild;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Could not start rebuilding {Commit} for release {ReleaseId}.", shortSha, release.Id);
                log.Add($"Could not start rebuilding {shortSha}. The version that was live stays live.{SettingsNote(row)}");
                row.Status = DeploymentStatuses.Failed;
                row.Stage = ServiceReleaseStageValues.Failed;
                row.FailureReason = ReleaseFailureReasonValues.ProviderError;
                row.CompletedAt = DateTimeOffset.UtcNow;
                deployment.Status = DeploymentStatuses.Failed;
                deployment.CompletedAt = row.CompletedAt;
                await db.SaveChangesAsync(cancellationToken);
                // No job runs for a rollback that never started: finished here, or GitHub shows it in
                // progress forever.
                await ReportFinishedAsync(releaseStatus, row, logger, cancellationToken);
                return new ReleaseRollbackOutcome(true, deployment.Id, row.Id, ReleaseRestoreKind.Rebuild,
                    $"Could not start rebuilding {shortSha}.{SettingsNote(row)}", CouldNotStart: true);
            }
        }

        await db.SaveChangesAsync(cancellationToken);
        var rowId = row.Id;
        backgroundJobs.Enqueue<ReleaseRollbackJob>(job => job.RunAsync(rowId, CancellationToken.None));

        return new ReleaseRollbackOutcome(true, deployment.Id, row.Id, kind,
            kind == ReleaseRestoreKind.Instant
                ? $"Going back to {shortSha} using the image Coolify kept."
                : $"Rebuilding {shortSha}.");
    }

    public async Task ResumeAutoDeployAsync(Guid projectId, Guid userId, CancellationToken cancellationToken)
    {
        var project = await db.Projects.FirstOrDefaultAsync(p => p.Id == projectId && p.UserId == userId, cancellationToken)
            ?? throw new DeployAIException("not_found", "We couldn't find that app.");
        project.AutoDeployPausedByRollback = false;
        project.AutoDeployPausedAt = null;
        await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>
    /// The release's live rows, newest first. A row recorded before Phase 4 has no stage; it counts when
    /// the provider ran something for it. Ordered in memory: SQLite cannot order by DateTimeOffset.
    /// </summary>
    private async Task<List<DeploymentTarget>> LiveReleasesAsync(Guid deployTargetId, CancellationToken cancellationToken)
    {
        var rows = await db.DeploymentTargets
            .AsNoTracking()
            .Include(t => t.Deployment)
            .Where(t => t.DeployTargetId == deployTargetId && t.Status == DeploymentStatuses.Success)
            .Where(t => t.Stage == null
                ? t.ProviderDeploymentId != null
                : t.Stage != ServiceReleaseStageValues.Skipped)
            .ToListAsync(cancellationToken);
        return rows
            .OrderByDescending(t => t.Deployment.CreatedAt)
            .Take(ReleasesPerService)
            .ToList();
    }

    private (IDeploymentProvider? Provider, IProviderReleaseRollback? Rollback) Capabilities(string providerName)
    {
        try
        {
            var provider = providerFactory.GetProvider(providerName);
            return (provider, provider as IProviderReleaseRollback);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "No provider registered as {Provider}.", providerName);
            return (null, null);
        }
    }

    /// <summary>Reads the kept images; a failure is "could not check", never an empty list.</summary>
    private async Task<RetainedReleaseImages> ReadRetainedAsync(
        IProviderReleaseRollback rollback,
        DeployTarget target,
        CancellationToken cancellationToken)
    {
        try
        {
            var credentials = new ProviderCredentials(await tokens.GetTokenAsync(target.Credential!, cancellationToken));
            return await rollback.ListRetainedImagesAsync(credentials, target.ProviderProjectId, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not read the kept images of deploy target {DeployTargetId}.", target.Id);
            return new RetainedReleaseImages(RetainedImagesStatus.CouldNotCheck, null, [], "Could not reach the hosting provider.");
        }
    }

    private static ServiceReleaseSummary Summarise(
        DeploymentTarget release,
        DeployTarget target,
        bool supported,
        RetainedReleaseImages? retained)
    {
        var commit = release.Deployment.GitCommitSha;
        var (kind, reason) = string.IsNullOrWhiteSpace(commit)
            ? (ReleaseRestoreKind.Unavailable, "This version's commit was not recorded.")
            : !supported
                ? (ReleaseRestoreKind.Unavailable, NotSupportedMessage)
                : retained is null
                    ? (ReleaseRestoreKind.Unknown, "This app's hosting connection is missing.")
                    : retained.Status switch
                    {
                        RetainedImagesStatus.Read when retained.Images.Any(i => SameCommit(i.CommitSha, commit)) =>
                            (ReleaseRestoreKind.Instant, (string?)null),
                        RetainedImagesStatus.Read => (ReleaseRestoreKind.Rebuild, "Coolify no longer keeps this version's image."),
                        RetainedImagesStatus.Unsupported => (ReleaseRestoreKind.Rebuild, retained.Reason),
                        _ => (ReleaseRestoreKind.Unknown, retained.Reason)
                    };

        return new ServiceReleaseSummary(
            release.DeploymentId,
            release.Id,
            commit,
            release.Deployment.GitCommitMessage,
            release.Deployment.CreatedAt,
            target.CurrentReleaseId == release.Id,
            release.EnvSnapshotEncrypted is { Length: > 0 },
            kind,
            reason);
    }

    /// <summary>
    /// Writes back the environment the release ran with, in one batch. Advisory: a snapshot that cannot be
    /// read or written is said in the deploy log and going back continues on the settings the app has now.
    /// Values never reach the log.
    /// </summary>
    private async Task RestoreEnvironmentAsync(
        DeploymentTarget release,
        DeploymentTarget row,
        DeployTarget deployTarget,
        ProviderCredentials credentials,
        RollbackLog log,
        CancellationToken cancellationToken)
    {
        if (release.EnvSnapshotEncrypted is not { Length: > 0 } snapshot)
        {
            row.EnvHash = null;
            log.Add("This version's settings were not recorded, so it runs with the settings the app has now.");
            return;
        }

        try
        {
            var values = JsonSerializer.Deserialize<Dictionary<string, string>>(encryption.Decrypt(snapshot)) ?? [];
            // Plain, production scope: the same shape the app-model writer sends. The snapshot holds
            // values only, so whether a key was build-time is what the app has now.
            await managementFactory.GetManagement(deployTarget.ProviderName).UpsertEnvVarsAsync(
                credentials,
                deployTarget.ProviderProjectId,
                values.OrderBy(v => v.Key, StringComparer.Ordinal)
                    .Select(v => new UpsertProviderEnvVarRequest(v.Key, v.Value, ProviderEnvVarTypes.Plain, []))
                    .ToList(),
                cancellationToken);
            row.EnvSnapshotEncrypted = snapshot;
            log.Add($"Put back the {values.Count} setting(s) this version ran with.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not write back the environment of release {ReleaseId}.", release.Id);
            row.EnvHash = null;
            log.Add("Could not put back the settings this version ran with, so it runs with the settings the app has now.");
        }

        await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>
    /// Asks the provider to start the kept image. Null when it cannot, with the reason in the log, so the
    /// caller rebuilds — "no longer kept" and "could not tell" are logged as the different answers they are.
    /// </summary>
    private async Task<ReleaseRestoreKind?> TryInstantAsync(
        IProviderReleaseRollback rollback,
        ProviderCredentials credentials,
        DeployTarget deployTarget,
        string commitSha,
        DeploymentTarget row,
        RollbackLog log,
        CancellationToken cancellationToken)
    {
        var shortSha = Short(commitSha);
        RetainedReleaseImages retained;
        try
        {
            retained = await rollback.ListRetainedImagesAsync(credentials, deployTarget.ProviderProjectId, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not read the kept images of deploy target {DeployTargetId}.", deployTarget.Id);
            retained = new RetainedReleaseImages(RetainedImagesStatus.CouldNotCheck, null, [], "Could not reach the hosting provider.");
        }

        if (retained.Status == RetainedImagesStatus.Unsupported)
        {
            log.Add($"Rebuilding {shortSha} because this Coolify version cannot go back without a build.");
            return null;
        }

        if (retained.Status != RetainedImagesStatus.Read)
        {
            log.Add($"Rebuilding {shortSha} because DeployAt could not tell whether Coolify still keeps its image ({retained.Reason ?? "no reason given"}).");
            return null;
        }

        if (!retained.Images.Any(i => SameCommit(i.CommitSha, commitSha)))
        {
            log.Add($"Rebuilding {shortSha} because Coolify no longer keeps its image.");
            return null;
        }

        ReleaseRollbackResult result;
        try
        {
            result = await rollback.RollbackToCommitAsync(credentials, deployTarget.ProviderProjectId, commitSha, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Coolify rollback to {Commit} failed.", shortSha);
            result = new ReleaseRollbackResult(ReleaseRollbackStatus.Failed, null, "Could not reach the hosting provider.");
        }

        switch (result.Status)
        {
            case ReleaseRollbackStatus.Queued:
                row.ProviderDeploymentId = result.ProviderDeploymentId;
                row.Stage = ServiceReleaseStageValues.HealthChecking;
                log.Add($"Going back to {shortSha} using the image Coolify kept; nothing is rebuilt.");
                if (result.ProviderDeploymentId is null && result.Reason is not null)
                {
                    log.Add(result.Reason);
                }

                return ReleaseRestoreKind.Instant;
            case ReleaseRollbackStatus.Rejected:
                log.Add($"Rebuilding {shortSha} because Coolify no longer keeps its image.");
                return null;
            default:
                log.Add($"Rebuilding {shortSha} because Coolify did not start its kept image ({result.Reason ?? "no reason given"}).");
                return null;
        }
    }

    /// <summary>
    /// Rebuilds the commit pinned, exactly as restore does (<see cref="DeploymentRestoreService"/>): the pin
    /// outlives this call, so <see cref="CommitPinReleaseJob"/> takes it off once the deploy is over, and a
    /// deploy that is never queued releases it here — a pin nothing releases freezes the app on this commit.
    /// </summary>
    private async Task RebuildPinnedAsync(
        IDeploymentProvider provider,
        IProviderCommitPinning pinning,
        ProviderCredentials credentials,
        DeployTarget deployTarget,
        string branch,
        string commitSha,
        DeploymentTarget row,
        CancellationToken cancellationToken)
    {
        var handedOff = false;
        await pinning.PinCommitAsync(credentials, deployTarget.ProviderProjectId, branch, commitSha, cancellationToken);
        try
        {
            var response = await provider.TriggerDeploymentAsync(
                credentials, deployTarget.ProviderProjectId, branch, new Dictionary<string, string>(), cancellationToken);
            var deployTargetId = deployTarget.Id;
            var providerDeploymentId = response.DeploymentId;
            backgroundJobs.Enqueue<CommitPinReleaseJob>(
                job => job.RunAsync(deployTargetId, providerDeploymentId, CancellationToken.None));
            handedOff = true;
            row.ProviderDeploymentId = providerDeploymentId;
            row.Stage = ServiceReleaseStageValues.Building;
        }
        finally
        {
            if (!handedOff)
            {
                try
                {
                    await pinning.ReleaseCommitPinAsync(credentials, deployTarget.ProviderProjectId, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Could not release the commit pin on {App}.", deployTarget.ProviderProjectId);
                }
            }
        }
    }

    /// <summary>Two spellings of one commit: full and abbreviated SHAs both occur.</summary>
    internal static bool SameCommit(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b))
        {
            return false;
        }

        a = a.Trim();
        b = b.Trim();
        var shorter = Math.Min(a.Length, b.Length);
        return shorter >= 7 && string.Compare(a, 0, b, 0, shorter, StringComparison.OrdinalIgnoreCase) == 0;
    }

    internal static string Short(string commitSha) => commitSha.Length > 7 ? commitSha[..7] : commitSha;

    /// <summary>
    /// Opens the GitHub deployment of the rollback's commit (plan item 4.38), as a deploy run does since
    /// plan 4.9, and keeps its id in the rollback row's provenance under the same key, so the job that
    /// watches the rollback can finish it. Advisory: GitHub can never fail a rollback.
    /// </summary>
    internal static async Task ReportStartedAsync(
        IGitHubReleaseStatusReporter releaseStatus,
        DeploymentTarget row,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        try
        {
            if (DeploymentJobRunner.ReadGitHubDeploymentId(row.ProvenanceJson) is not null)
            {
                return;
            }

            if (await releaseStatus.ReportStartedAsync(row.DeploymentId, cancellationToken) is { } id)
            {
                row.ProvenanceJson = DeploymentJobRunner.WithGitHubDeploymentId(row.ProvenanceJson, id);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not tell GitHub that rollback {DeploymentId} started.", row.DeploymentId);
        }
    }

    /// <summary>Tells GitHub how the rollback ended, on the deployment <see cref="ReportStartedAsync"/> opened. Advisory.</summary>
    internal static async Task ReportFinishedAsync(
        IGitHubReleaseStatusReporter releaseStatus,
        DeploymentTarget row,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        try
        {
            await releaseStatus.ReportFinishedAsync(
                row.DeploymentId,
                DeploymentJobRunner.ReadGitHubDeploymentId(row.ProvenanceJson),
                cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not tell GitHub how rollback {DeploymentId} ended.", row.DeploymentId);
        }
    }
}

/// <summary>Appends lines to one rollback release's deploy log, in order.</summary>
internal sealed class RollbackLog(DeployAIDbContext db, Guid deploymentTargetId, int start = 0)
{
    private int _sequence = start;

    public void Add(string line) =>
        db.DeploymentLogs.Add(new DeploymentLog
        {
            DeploymentTargetId = deploymentTargetId,
            Sequence = _sequence++,
            Line = line,
            LoggedAt = DateTimeOffset.UtcNow
        });
}

/// <summary>
/// Watches a rollback's provider deployment to its end (plan item 4.7). On success the rolled-back-to
/// release becomes the current one and the release it displaced is marked <c>rolled_back</c>; on failure
/// the pointer stays where it was, so the version that was live is still the one recorded live.
/// </summary>
public sealed class ReleaseRollbackJob(
    DeployAIDbContext db,
    IProviderFactory providerFactory,
    IProviderCredentialTokenService tokens,
    IReleaseLedger ledger,
    IGitHubReleaseStatusReporter releaseStatus,
    ILogger<ReleaseRollbackJob> logger)
{
    /// <summary>How long to wait between status reads.</summary>
    internal TimeSpan PollInterval { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>How long a rollback may run before DeployAt stops waiting and says it could not tell.</summary>
    internal TimeSpan MaxWait { get; init; } = TimeSpan.FromMinutes(45);

    /// <summary>Entry point invoked by Hangfire.</summary>
    public async Task RunAsync(Guid deploymentTargetId, CancellationToken cancellationToken)
    {
        var row = await db.DeploymentTargets
            .Include(t => t.Deployment)
            .Include(t => t.DeployTarget)
            .ThenInclude(t => t.Credential)
            .FirstOrDefaultAsync(t => t.Id == deploymentTargetId, cancellationToken);
        if (row is null || row.Status != DeploymentStatuses.InProgress)
        {
            return;
        }

        var sequence = await db.DeploymentLogs.CountAsync(l => l.DeploymentTargetId == row.Id, cancellationToken);
        var log = new RollbackLog(db, row.Id, sequence);
        if (row.ProviderDeploymentId is null || row.DeployTarget.Credential is null)
        {
            // Coolify queued it without saying which deployment it is: nothing can be watched, so the
            // release is not claimed live and the pointer stays on the version recorded live.
            log.Add($"DeployAt cannot watch this rollback finish, so the version that was live is still recorded as live; check the site.{ReleaseRollbackService.SettingsNote(row)}");
            await FinishAsync(row, succeeded: false, deployUrl: null, cancellationToken, ReleaseFailureReasonValues.Inconclusive);
            return;
        }

        var provider = providerFactory.GetProvider(row.ProviderName);
        var credentials = new ProviderCredentials(await tokens.GetTokenAsync(row.DeployTarget.Credential, cancellationToken));
        var status = await WaitForTerminalStatusAsync(provider, credentials, row.ProviderDeploymentId, cancellationToken);

        try
        {
            await foreach (var line in provider.StreamLogsAsync(credentials, row.ProviderDeploymentId, cancellationToken))
            {
                log.Add(line);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not read the log of rollback deployment {DeploymentId}.", row.ProviderDeploymentId);
        }

        var shortSha = row.Deployment.GitCommitSha is { } sha ? ReleaseRollbackService.Short(sha) : "the earlier version";
        if (status?.Status == DeploymentStatusKind.Success)
        {
            log.Add($"Back on {shortSha}. New pushes are held until you resume automatic deploys.");
            log.Add(ReleaseRollbackService.MigrationsLine);
            await FinishAsync(row, succeeded: true, status.DeployUrl, cancellationToken);
            return;
        }

        log.Add(status is null
            ? $"DeployAt could not tell whether going back to {shortSha} finished; the version that was live is still recorded as live.{ReleaseRollbackService.SettingsNote(row)}"
            : $"Going back to {shortSha} did not finish{(string.IsNullOrWhiteSpace(status.ErrorMessage) ? "" : $" ({status.ErrorMessage})")}. The version that was live stays live.{ReleaseRollbackService.SettingsNote(row)}");
        log.Add(ReleaseRollbackService.MigrationsLine);
        await FinishAsync(row, succeeded: false, deployUrl: null, cancellationToken,
            status is null ? ReleaseFailureReasonValues.Inconclusive : null);
    }

    /// <param name="failureReason">
    /// <see cref="ReleaseFailureReasonValues.Inconclusive"/> when DeployAt could not watch the rollback end,
    /// so GitHub is told "error" rather than that the rollback failed (plan item 4.38).
    /// </param>
    private async Task FinishAsync(
        DeploymentTarget row,
        bool succeeded,
        string? deployUrl,
        CancellationToken cancellationToken,
        string? failureReason = null)
    {
        var now = DateTimeOffset.UtcNow;
        row.Status = succeeded ? DeploymentStatuses.Success : DeploymentStatuses.Failed;
        row.Stage = succeeded ? row.Stage : ServiceReleaseStageValues.Failed;
        row.FailureReason = succeeded ? null : failureReason ?? row.FailureReason;
        row.CompletedAt = now;
        row.DeployUrl = deployUrl ?? row.DeployUrl;
        row.Deployment.Status = row.Status;
        row.Deployment.CompletedAt = now;
        var previous = row.DeployTarget.CurrentReleaseId;
        await db.SaveChangesAsync(cancellationToken);

        if (succeeded)
        {
            await ledger.PromoteAsync(row.Id, cancellationToken);
            // Promotion marks the displaced release replaced; it was rolled back, which is a different story
            // on the release list.
            if (previous is { } displaced && displaced != row.Id)
            {
                await ledger.MarkStageAsync(displaced, ServiceReleaseStage.RolledBack, cancellationToken);
            }
        }

        // Last, so GitHub hears only an ending the release list already records.
        await ReleaseRollbackService.ReportFinishedAsync(releaseStatus, row, logger, cancellationToken);
    }

    /// <summary>The terminal status, or null when it could not be read before <see cref="MaxWait"/>.</summary>
    private async Task<DeploymentStatus?> WaitForTerminalStatusAsync(
        IDeploymentProvider provider,
        ProviderCredentials credentials,
        string providerDeploymentId,
        CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow + MaxWait;
        while (true)
        {
            try
            {
                var status = await provider.GetStatusAsync(credentials, providerDeploymentId, cancellationToken);
                if (status.Status is not (DeploymentStatusKind.Pending or DeploymentStatusKind.InProgress))
                {
                    return status;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Unreadable is "could not tell", not failed: keep asking until the deadline.
                logger.LogWarning(ex, "Could not read rollback deployment {DeploymentId}.", providerDeploymentId);
            }

            if (DateTimeOffset.UtcNow >= deadline)
            {
                return null;
            }

            await Task.Delay(PollInterval, cancellationToken);
        }
    }
}
