using DeployAI.Api.Services.Releases;
using DeployAI.Core.Deployments;
using DeployAI.Core.Exceptions;
using DeployAI.Core.Providers;
using DeployAI.Core.Security;
using DeployAI.Data;
using DeployAI.Data.Entities;
using Hangfire;
using Microsoft.EntityFrameworkCore;

namespace DeployAI.Api.Services;

/// <summary>Rolls a project back to its previous successful deployment, using each provider's own rollback capability where supported.</summary>
public interface IDeploymentRestoreService
{
    /// <summary>Rolls back from a (typically failed) deployment to the project's last successful one.</summary>
    Task<RestoreDeploymentResult> RestorePreviousAsync(Guid deploymentId, Guid userId, CancellationToken cancellationToken);
}

/// <summary>The result of a rollback attempt - overall status and per-target outcome.</summary>
public sealed record RestoreDeploymentResult(
    Guid DeploymentId,
    string Status,
    IReadOnlyList<RestoreTargetResult> Targets);

/// <summary>One target's rollback outcome - succeeded, or a message explaining why not (e.g. provider doesn't support rollback).</summary>
public sealed record RestoreTargetResult(string ProviderName, string Status, string? Message);

/// <summary>Wire values of <see cref="RestoreTargetResult.Status"/>.</summary>
public static class RestoreTargetStatusValues
{
    public const string Restored = "restored";
    public const string Redeployed = "redeployed";
    public const string Skipped = "skipped";
    public const string Failed = "failed";

    /// <summary>The target is going back to its earlier release through the release rollback (plan item 4.39).</summary>
    public const string GoingBack = "going_back";
}

public sealed class DeploymentRestoreService : IDeploymentRestoreService
{
    private readonly DeployAIDbContext _db;
    private readonly IProviderFactory _providerFactory;
    private readonly IProviderServiceOperationsFactory _serviceOperationsFactory;
    private readonly IProviderCredentialTokenService _tokens;
    private readonly IBackgroundJobClient _backgroundJobs;
    private readonly IDeployTargetRunGate _runGate;
    private readonly IReleaseRollbackService _releaseRollback;

    public DeploymentRestoreService(
        DeployAIDbContext db,
        IProviderFactory providerFactory,
        IProviderServiceOperationsFactory serviceOperationsFactory,
        IProviderCredentialTokenService tokens,
        IBackgroundJobClient backgroundJobs,
        IDeployTargetRunGate runGate,
        IReleaseRollbackService releaseRollback)
    {
        _db = db;
        _providerFactory = providerFactory;
        _serviceOperationsFactory = serviceOperationsFactory;
        _tokens = tokens;
        _backgroundJobs = backgroundJobs;
        _runGate = runGate;
        _releaseRollback = releaseRollback;
    }

    /// <summary>Said in the deploy log and the result when a Coolify target falls back to the pinned redeploy.</summary>
    internal const string NoRecordedReleaseLine =
        "The version before this update was deployed before DeployAt recorded releases, so it is rebuilt from its commit and its settings are not put back.";

    public async Task<RestoreDeploymentResult> RestorePreviousAsync(
        Guid deploymentId,
        Guid userId,
        CancellationToken cancellationToken)
    {
        var deployment = await _db.Deployments
            .Include(d => d.Targets)
            .Include(d => d.Project)
            .ThenInclude(p => p.DeployTargets)
            .ThenInclude(t => t.Credential)
            .FirstOrDefaultAsync(d => d.Id == deploymentId && d.Project.UserId == userId, cancellationToken);

        if (deployment is null)
        {
            throw new DeployAIException("not_found", "We couldn't find that update.");
        }

        if (deployment.Status is not DeploymentStatuses.Failed and not DeploymentStatuses.Partial)
        {
            throw new DeployAIException(
                "invalid_state",
                "Restore is only available after a failed or partial publish.");
        }

        // Newest first. Since plan 3.46 a Success deployment can carry a skipped row for a target the
        // push did not touch, with nothing to roll back to, so each failed target is restored from the
        // newest of these that actually built it rather than from the newest deployment as a whole;
        // otherwise a website-only push made the server unrestorable ("No previous version found").
        var previousSuccesses = await _db.Deployments
            .Include(d => d.Targets)
            // History, so a removed app's runs count as history too (owner decision D-G).
            .IgnoreQueryFilters()
            .Where(d =>
                d.ProjectId == deployment.ProjectId &&
                d.Id != deployment.Id &&
                d.CreatedAt < deployment.CreatedAt &&
                d.Status == DeploymentStatuses.Success)
            .OrderByDescending(d => d.CreatedAt)
            .ToListAsync(cancellationToken);

        // A release the ledger recorded can have gone live in a partial deployment, which the list above
        // leaves out; restore must not call that "nothing to restore".
        var failedDeployTargetIds = deployment.Targets
            .Where(t => t.Status == DeploymentStatuses.Failed)
            .Select(t => t.DeployTargetId)
            .ToList();
        if (previousSuccesses.Count == 0 &&
            !await RecordedReleases(failedDeployTargetIds, deployment.CreatedAt).AnyAsync(cancellationToken))
        {
            throw new DeployAIException(
                "no_previous",
                "There isn't a previous successful version to restore.");
        }

        // The project's targets above are the live ones; a run of an app removed since (D-G) has none, and
        // must say so rather than blame a missing connection.
        var removedTargetIds = await _db.DeployTargets
            .IgnoreQueryFilters()
            .Where(t => t.ProjectId == deployment.ProjectId && t.RemovedAt != null)
            .Select(t => t.Id)
            .ToListAsync(cancellationToken);

        var results = new List<RestoreTargetResult>();
        foreach (var target in deployment.Targets.Where(t => t.Status == DeploymentStatuses.Failed))
        {
            var deployTarget = deployment.Project.DeployTargets
                .FirstOrDefault(t => t.Id == target.DeployTargetId);
            if (deployTarget is null && removedTargetIds.Contains(target.DeployTargetId))
            {
                results.Add(new RestoreTargetResult(target.ProviderName, RestoreTargetStatusValues.Skipped, "This app was removed, so it is not restored."));
                continue;
            }

            if (deployTarget?.Credential is null)
            {
                results.Add(new RestoreTargetResult(target.ProviderName, RestoreTargetStatusValues.Skipped, "Missing connection."));
                continue;
            }

            // Plan item 4.39: on a provider that can go back to a release (Coolify), restore puts back the
            // release that was live when this deployment ran, through the same path as "Go back to this
            // version" — so the settings that version ran with come back and pushes are held, which the
            // pinned redeploy below never did. Only a target from before the release ledger falls back.
            var goesBackByRelease = SupportsReleaseRollback(target.ProviderName);
            if (goesBackByRelease)
            {
                var release = await FindReleaseLiveAsOfAsync(target.DeployTargetId, deployment.CreatedAt, cancellationToken);
                if (release is not null)
                {
                    results.Add(await GoBackToReleaseAsync(target.ProviderName, release.Value, userId, cancellationToken));
                    continue;
                }
            }

            var previousSuccessful = previousSuccesses.FirstOrDefault(d => d.Targets.Any(t =>
                t.DeployTargetId == target.DeployTargetId && t.Status != DeploymentStatuses.Skipped));
            var previousTarget = previousSuccessful?.Targets
                .FirstOrDefault(t => t.DeployTargetId == target.DeployTargetId && t.Status != DeploymentStatuses.Skipped);
            if (previousSuccessful is null || previousTarget is null || string.IsNullOrWhiteSpace(previousTarget.ProviderDeploymentId))
            {
                results.Add(new RestoreTargetResult(target.ProviderName, RestoreTargetStatusValues.Skipped, "No previous version found."));
                continue;
            }

            try
            {
                var token = await _tokens.GetTokenAsync(deployTarget.Credential, cancellationToken);
                var credentials = new ProviderCredentials(token);

                if (string.Equals(target.ProviderName, "railway", StringComparison.OrdinalIgnoreCase))
                {
                    var serviceOps = _serviceOperationsFactory.GetServiceOperations("railway");
                    if (serviceOps is null)
                    {
                        results.Add(new RestoreTargetResult(target.ProviderName, RestoreTargetStatusValues.Skipped, "Rollback is not available."));
                        continue;
                    }

                    await serviceOps.RollbackDeploymentAsync(
                        credentials,
                        previousTarget.ProviderDeploymentId,
                        cancellationToken);
                    target.Status = DeploymentStatuses.Success;
                    target.DeployUrl = previousTarget.DeployUrl;
                    target.CompletedAt = DateTimeOffset.UtcNow;
                    results.Add(new RestoreTargetResult(target.ProviderName, RestoreTargetStatusValues.Restored, null));
                    continue;
                }

                var provider = _providerFactory.GetProvider(target.ProviderName);
                if (provider is IProviderCommitPinning pinning)
                {
                    if (goesBackByRelease)
                    {
                        await AddLogLineAsync(target.Id, NoRecordedReleaseLine, cancellationToken);
                    }

                    var redeployed = await RedeployPinnedAsync(
                        provider, pinning, credentials, deployTarget, previousSuccessful, cancellationToken);
                    results.Add(goesBackByRelease && redeployed.Status == RestoreTargetStatusValues.Redeployed
                        ? redeployed with { Message = redeployed.Message is null ? NoRecordedReleaseLine : $"{NoRecordedReleaseLine} {redeployed.Message}" }
                        : redeployed);
                    continue;
                }

                await provider.TriggerDeploymentAsync(
                    credentials,
                    deployTarget.ProviderProjectId,
                    previousSuccessful.Branch,
                    new Dictionary<string, string>(),
                    cancellationToken);
                results.Add(new RestoreTargetResult(target.ProviderName, RestoreTargetStatusValues.Redeployed, null));
            }
            catch (Exception ex)
            {
                var message = ex is DeployAIException deployAiException
                    ? deployAiException.Message
                    : "Could not restore this target.";
                results.Add(new RestoreTargetResult(target.ProviderName, RestoreTargetStatusValues.Failed, message));
            }
        }

        // A target the push skipped was never part of this failure; it must not hold the restore at partial.
        // Nor may a worker waiting on its stage pull request: DeploymentOrchestrator.RollUpStatus left it out
        // in plan 4.30, and this roll-up kept counting it, so restoring such an app stayed partial for good.
        var allTargetsSucceeded = deployment.Targets
            .Where(t => t.Status is not DeploymentStatuses.Skipped and not DeploymentStatuses.WaitingForYou)
            .All(t => t.Status == DeploymentStatuses.Success);
        deployment.Status = allTargetsSucceeded ? DeploymentStatuses.Success : DeploymentStatuses.Partial;
        deployment.CompletedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(cancellationToken);

        return new RestoreDeploymentResult(deployment.Id, deployment.Status, results);
    }

    /// <summary>
    /// Redeploys the previous deployment's commit on a provider whose deploy call cannot name one.
    /// </summary>
    /// <remarks>
    /// This used to redeploy the previous deployment's branch, and Coolify builds the head of it —
    /// so "restore" rebuilt today's code, the code that had just failed, and reported the old
    /// version restored. The pin this sets outlives the call, and restore does not wait for its
    /// deploy to finish, so releasing it is handed to <see cref="CommitPinReleaseJob"/>, which
    /// does. If the deploy is never queued, or the release cannot be handed off, it is released
    /// here: a pin with nothing to release it freezes the app at this commit for good.
    /// <para>
    /// The pin is one field per app, so restore stands aside while a deploy of the app is running:
    /// pinned mid-flight, that deploy built the restored commit, and its own release then unpinned
    /// the restore. This is a check, not a claim: no lock is held across the Coolify calls, so a
    /// deploy that starts between the check and the pin can still race it, and a restore does not
    /// hold back a deploy that starts after it. That window is recorded as open (plan item 2.18).
    /// </para>
    /// </remarks>
    private async Task<RestoreTargetResult> RedeployPinnedAsync(
        IDeploymentProvider provider,
        IProviderCommitPinning pinning,
        ProviderCredentials credentials,
        DeployTarget deployTarget,
        Deployment previousSuccessful,
        CancellationToken cancellationToken)
    {
        var running = await _runGate.FindRunInProgressAsync(deployTarget.Id, cancellationToken);
        if (running is not null)
        {
            return new RestoreTargetResult(
                deployTarget.ProviderName,
                RestoreTargetStatusValues.Skipped,
                $"A deploy of this app started at {running.StartedAt.UtcDateTime:yyyy-MM-dd HH:mm} UTC is still running; restore once it finishes.");
        }

        var commitSha = previousSuccessful.GitCommitSha;
        var releaseHandedOff = false;
        await pinning.PinCommitAsync(
            credentials, deployTarget.ProviderProjectId, previousSuccessful.Branch, commitSha, cancellationToken);

        try
        {
            var response = await provider.TriggerDeploymentAsync(
                credentials,
                deployTarget.ProviderProjectId,
                previousSuccessful.Branch,
                new Dictionary<string, string>(),
                cancellationToken);

            var deployTargetId = deployTarget.Id;
            var providerDeploymentId = response.DeploymentId;
            _backgroundJobs.Enqueue<CommitPinReleaseJob>(
                job => job.RunAsync(deployTargetId, providerDeploymentId, CancellationToken.None));
            releaseHandedOff = true;
        }
        finally
        {
            if (!releaseHandedOff)
            {
                await TryReleaseAsync(pinning, credentials, deployTarget.ProviderProjectId);
            }
        }

        // Older deployments recorded no commit. Restoring one can only rebuild its branch, and that
        // is not the version that ran, so the result says so rather than reporting it restored.
        return new RestoreTargetResult(
            deployTarget.ProviderName,
            RestoreTargetStatusValues.Redeployed,
            string.IsNullOrWhiteSpace(commitSha)
                ? $"That version's commit was not recorded, so {previousSuccessful.Branch} was redeployed as it is now."
                : null);
    }

    private bool SupportsReleaseRollback(string providerName)
    {
        try
        {
            return _providerFactory.GetProvider(providerName) is IProviderReleaseRollback and IProviderCommitPinning;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // An unregistered provider has nothing to go back with; the path below reports it as before.
            return false;
        }
    }

    /// <summary>
    /// Releases the ledger recorded live for these deploy targets before <paramref name="asOf"/>. A row with no
    /// stage predates the ledger (plan 4.4) and is not one: nothing recorded its settings or image.
    /// </summary>
    private IQueryable<DeploymentTarget> RecordedReleases(IReadOnlyCollection<Guid> deployTargetIds, DateTimeOffset asOf) =>
        _db.DeploymentTargets
            .AsNoTracking()
            .Where(t => deployTargetIds.Contains(t.DeployTargetId)
                && t.Status == DeploymentStatuses.Success
                && t.Stage != null
                && t.Stage != ServiceReleaseStageValues.Skipped
                && t.Deployment.CreatedAt < asOf);

    /// <summary>The release that was live for the deploy target when <paramref name="asOf"/>'s deployment ran.</summary>
    private async Task<Guid?> FindReleaseLiveAsOfAsync(Guid deployTargetId, DateTimeOffset asOf, CancellationToken cancellationToken)
    {
        var rows = await RecordedReleases([deployTargetId], asOf)
            .Select(t => new { t.Id, t.Deployment.CreatedAt })
            .ToListAsync(cancellationToken);
        // Ordered in memory: SQLite cannot order by DateTimeOffset.
        return rows.OrderByDescending(r => r.CreatedAt).Select(r => (Guid?)r.Id).FirstOrDefault();
    }

    private async Task<RestoreTargetResult> GoBackToReleaseAsync(
        string providerName,
        Guid releaseId,
        Guid userId,
        CancellationToken cancellationToken)
    {
        try
        {
            var outcome = await _releaseRollback.RestoreReleaseAsync(releaseId, userId, cancellationToken);
            var status = !outcome.Started
                ? RestoreTargetStatusValues.Skipped
                : outcome.CouldNotStart
                    ? RestoreTargetStatusValues.Failed
                    : RestoreTargetStatusValues.GoingBack;
            return new RestoreTargetResult(providerName, status, outcome.Message);
        }
        catch (DeployAIException ex)
        {
            return new RestoreTargetResult(providerName, RestoreTargetStatusValues.Failed, ex.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new RestoreTargetResult(providerName, RestoreTargetStatusValues.Failed, "Could not restore this target.");
        }
    }

    private async Task AddLogLineAsync(Guid deploymentTargetId, string line, CancellationToken cancellationToken)
    {
        var sequence = await _db.DeploymentLogs.CountAsync(l => l.DeploymentTargetId == deploymentTargetId, cancellationToken);
        _db.DeploymentLogs.Add(new DeploymentLog
        {
            DeploymentTargetId = deploymentTargetId,
            Sequence = sequence,
            Line = line,
            LoggedAt = DateTimeOffset.UtcNow
        });
    }

    private static async Task TryReleaseAsync(
        IProviderCommitPinning pinning,
        ProviderCredentials credentials,
        string providerProjectId)
    {
        try
        {
            await pinning.ReleaseCommitPinAsync(credentials, providerProjectId, CancellationToken.None);
        }
        catch
        {
            // The failure being reported is the restore's; a release that also fails leaves the
            // pin to the next deploy from DeployAt, which sets its own.
        }
    }
}
