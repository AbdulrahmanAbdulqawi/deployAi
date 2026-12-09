using DeployAI.Data;
using DeployAI.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DeployAI.Api.Services;

/// <summary>The answer to "may this deployment target start now?".</summary>
/// <param name="Claimed">True when the target was marked in progress and may run.</param>
/// <param name="BlockingDeploymentId">
/// The deployment whose run of the same app is still in progress, when not claimed. Null with
/// <paramref name="Claimed"/> false means the target itself must not start: it was cancelled, has
/// already finished, or is already running in another worker.
/// </param>
/// <param name="BlockingStartedAt">When that blocking run started.</param>
public sealed record RunGateClaim(bool Claimed, Guid? BlockingDeploymentId, DateTimeOffset? BlockingStartedAt);

/// <summary>A run of an app that is in progress, found without claiming anything.</summary>
/// <param name="DeploymentId">The deployment the running target belongs to.</param>
/// <param name="StartedAt">When that run started.</param>
public sealed record RunInTheWay(Guid DeploymentId, DateTimeOffset StartedAt);

/// <summary>Timing of the one-running-deploy-per-app gate. Bound from <c>Deployments:RunGate</c>.</summary>
public sealed class DeployRunGateOptions
{
    public const string SectionName = "Deployments:RunGate";

    /// <summary>How long a blocked deploy waits before asking again.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>How long a blocked deploy waits in all before it gives up and fails.</summary>
    public TimeSpan MaxWait { get; set; } = TimeSpan.FromMinutes(45);

    /// <summary>
    /// How old an in-progress run may be before it is treated as abandoned (its worker died) and no
    /// longer blocks. Longer than any real deploy, so it never lets two live runs overlap.
    /// </summary>
    public TimeSpan StaleAfter { get; set; } = TimeSpan.FromHours(3);
}

/// <summary>
/// One running deploy per app (doc 14, DD-14 first half): a deployment target may start only while
/// no other deployment's target of the same <see cref="DeployTarget"/> is in progress.
/// </summary>
public interface IDeployTargetRunGate
{
    /// <summary>
    /// Marks the target in progress if it has not started and no other run of its app is, atomically
    /// with that check; otherwise reports which run is in the way (if any) and writes nothing.
    /// </summary>
    Task<RunGateClaim> ClaimAsync(Guid deploymentTargetId, CancellationToken cancellationToken);

    /// <summary>
    /// The oldest run of the app (<paramref name="deployTargetId"/>) that is in progress and younger
    /// than <see cref="DeployRunGateOptions.StaleAfter"/>, or null when none is. Reads only.
    /// </summary>
    Task<RunInTheWay?> FindRunInProgressAsync(Guid deployTargetId, CancellationToken cancellationToken);
}

/// <inheritdoc />
/// <remarks>
/// Coolify builds whatever commit the application is pinned to, and the pin is one persistent field
/// per application (docs/research/coolify-api.md §2.3). Two deploys of one app started seconds apart
/// overlapped: the second's pin replaced the first's before the first was queued, so the first built
/// the second's commit, and the first's release unpinned the second mid-build. Two new containers
/// could also each run the app's migrations at once. Hangfire runs jobs on several workers (and
/// possibly several API instances), so the check-and-claim is a transaction serialised per app by a
/// PostgreSQL advisory lock, not an in-process lock.
/// </remarks>
public sealed class DeployTargetRunGate : IDeployTargetRunGate
{
    private readonly DeployAIDbContext _db;
    private readonly TimeProvider _time;
    private readonly DeployRunGateOptions _options;
    private readonly ILogger<DeployTargetRunGate> _logger;

    public DeployTargetRunGate(
        DeployAIDbContext db,
        TimeProvider time,
        IOptions<DeployRunGateOptions> options,
        ILogger<DeployTargetRunGate> logger)
    {
        _db = db;
        _time = time;
        _options = options.Value;
        _logger = logger;
    }

    public async Task<RunGateClaim> ClaimAsync(Guid deploymentTargetId, CancellationToken cancellationToken)
    {
        var deployTargetId = await _db.DeploymentTargets
            .AsNoTracking()
            .Where(t => t.Id == deploymentTargetId)
            .Select(t => (Guid?)t.DeployTargetId)
            .FirstOrDefaultAsync(cancellationToken);
        if (deployTargetId is null)
        {
            return new RunGateClaim(false, null, null);
        }

        await using var transaction = await _db.Database.BeginTransactionAsync(cancellationToken);

        if (_db.Database.IsNpgsql())
        {
            // Held until the transaction ends: a second worker claiming a target of the same app
            // waits here until the first has committed its in_progress, then sees it.
            var lockKey = AdvisoryLockKey(deployTargetId.Value);
            await _db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT pg_advisory_xact_lock({lockKey})",
                cancellationToken);
        }

        var now = _time.GetUtcNow();

        // Only a target that has not started may be claimed. Hangfire can run one job on two workers
        // at once (it re-dispatches a job that stays invisible too long), and a job can be dispatched
        // again after it finished. The busy check below excludes the target's own row, and this claim
        // used to match any status but cancelled, so a second copy of a running deploy claimed it
        // again and pinned, deployed and released the same app beside the first. The one exception is
        // the target's own run abandoned past StaleAfter: its worker died, and a retry of this same
        // job is the only thing that will ever finish it.
        var own = await _db.DeploymentTargets
            .AsNoTracking()
            .Where(t => t.Id == deploymentTargetId)
            .Select(t => new { t.Status, t.StartedAt })
            .FirstAsync(cancellationToken);
        var ownAbandoned = own.Status == DeploymentStatuses.InProgress &&
                           (own.StartedAt is null || now - own.StartedAt.Value > _options.StaleAfter);
        if (own.Status != DeploymentStatuses.Pending && !ownAbandoned)
        {
            if (own.Status != DeploymentStatuses.Cancelled)
            {
                _logger.LogWarning(
                    "Deployment target {DeploymentTargetId} is already {Status} (started {StartedAt}); this run of its job is a duplicate and will not start it again.",
                    deploymentTargetId,
                    own.Status,
                    own.StartedAt);
            }

            return new RunGateClaim(false, null, null);
        }

        // Filtered for age in memory: SQLite cannot compare DateTimeOffset in SQL, and an app has at
        // most a handful of in-progress rows.
        var running = await _db.DeploymentTargets
            .AsNoTracking()
            .Where(t => t.DeployTargetId == deployTargetId.Value &&
                        t.Id != deploymentTargetId &&
                        t.Status == DeploymentStatuses.InProgress)
            .Select(t => new { t.Id, t.DeploymentId, t.StartedAt })
            .ToListAsync(cancellationToken);

        foreach (var abandoned in running.Where(r => r.StartedAt is null || now - r.StartedAt.Value > _options.StaleAfter))
        {
            _logger.LogWarning(
                "Deployment target {AbandonedTargetId} (deployment {AbandonedDeploymentId}) of app {DeployTargetId} has been in progress since {StartedAt}, longer than {StaleAfter}; treating it as abandoned so deployment target {DeploymentTargetId} can start.",
                abandoned.Id,
                abandoned.DeploymentId,
                deployTargetId.Value,
                abandoned.StartedAt,
                _options.StaleAfter,
                deploymentTargetId);
        }

        var blocker = running
            .Where(r => r.StartedAt is not null && now - r.StartedAt.Value <= _options.StaleAfter)
            .OrderBy(r => r.StartedAt)
            .FirstOrDefault();
        if (blocker is not null)
        {
            return new RunGateClaim(false, blocker.DeploymentId, blocker.StartedAt);
        }

        // Conditional on the status read above: a cancel in between is the user's word and must not
        // be overwritten with in_progress, and a second copy of this job that read pending too finds
        // the row already claimed and writes nothing (on SQLite, which takes no advisory lock).
        var claimed = await _db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE deployment_targets
            SET "Status" = {DeploymentStatuses.InProgress}, "StartedAt" = {now}
            WHERE "Id" = {deploymentTargetId} AND "Status" = {own.Status}
            """,
            cancellationToken);

        await transaction.CommitAsync(cancellationToken);

        return claimed > 0
            ? new RunGateClaim(true, null, null)
            : new RunGateClaim(false, null, null);
    }

    public async Task<RunInTheWay?> FindRunInProgressAsync(Guid deployTargetId, CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow();

        // Filtered for age in memory, as in ClaimAsync: SQLite cannot compare DateTimeOffset in SQL.
        var running = await _db.DeploymentTargets
            .AsNoTracking()
            .Where(t => t.DeployTargetId == deployTargetId && t.Status == DeploymentStatuses.InProgress)
            .Select(t => new { t.DeploymentId, t.StartedAt })
            .ToListAsync(cancellationToken);

        return running
            .Where(r => r.StartedAt is not null && now - r.StartedAt.Value <= _options.StaleAfter)
            .OrderBy(r => r.StartedAt)
            .Select(r => new RunInTheWay(r.DeploymentId, r.StartedAt!.Value))
            .FirstOrDefault();
    }

    /// <summary>The app's advisory lock key: the first eight bytes of its id.</summary>
    internal static long AdvisoryLockKey(Guid deployTargetId) =>
        BitConverter.ToInt64(deployTargetId.ToByteArray(), 0);
}
