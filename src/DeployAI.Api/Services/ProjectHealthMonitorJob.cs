using DeployAI.Api.Services.Detection;
using DeployAI.Core.Detection;
using DeployAI.Data.Entities;

namespace DeployAI.Api.Services;

// ProjectHealthStatus and ProjectHealthState moved to DeployAI.Core.Deployments so the Data layer can
// use the same vocabulary as the entities that now persist it.

/// <summary>Scheduled job that re-verifies every deployed project and records what it found.</summary>
/// <remarks>
/// The class name and the recurring-job id are deliberately unchanged: Hangfire persists the job's
/// type name in Postgres, so renaming this type orphans the schedule already stored there and the
/// sweep silently stops running. The work moved to <see cref="IFleetVerificationService"/>; only the
/// entry point stayed.
/// </remarks>
public sealed class ProjectHealthMonitorJob
{
    private readonly IFleetVerificationService _fleet;
    private readonly IRepositorySnapshotStore _snapshots;
    private readonly TimeProvider _clock;
    private readonly ILogger<ProjectHealthMonitorJob> _logger;

    public ProjectHealthMonitorJob(
        IFleetVerificationService fleet,
        IRepositorySnapshotStore snapshots,
        TimeProvider clock,
        ILogger<ProjectHealthMonitorJob> logger)
    {
        _fleet = fleet;
        _snapshots = snapshots;
        _clock = clock;
        _logger = logger;
    }

    /// <summary>
    /// Entry point invoked on schedule: sweeps every project, then ages unused repository snapshots
    /// out of the cache.
    /// </summary>
    /// <remarks>
    /// The snapshot cache writes one row per <c>(repo, sha)</c> and, before this, never deleted one
    /// (plan 1.21). Pruning rides on the hourly sweep rather than a job of its own so there is no new
    /// Hangfire schedule to persist. It runs even when the sweep throws, so one broken project does not
    /// also leave the table growing, and its own failure is logged and swallowed, so housekeeping can
    /// never turn a good sweep into a failed job.
    /// </remarks>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _fleet.SweepAsync(userId: null, VerificationRunTriggers.Scheduled, cancellationToken);
        }
        finally
        {
            await PruneSnapshotsAsync(cancellationToken);
        }
    }

    private async Task PruneSnapshotsAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _snapshots.PruneAsync(_clock.GetUtcNow() - RepositorySnapshotRetention.Unused, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // A pruning failure costs only disk until the next hourly attempt.
            _logger.LogWarning(ex, "Pruning unused repository snapshots failed; the next sweep will retry");
        }
    }

    /// <summary>Entry point for an on-demand sweep of one user's projects.</summary>
    public Task RunForUserAsync(Guid userId, CancellationToken cancellationToken) =>
        _fleet.SweepAsync(userId, VerificationRunTriggers.Manual, cancellationToken);
}
