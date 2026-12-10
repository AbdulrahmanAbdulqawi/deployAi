using DeployAI.Core.Deployments;
using DeployAI.Data;
using Microsoft.EntityFrameworkCore;

namespace DeployAI.Api.Services.Releases;

/// <summary>
/// The release ledger (plan item 4.4, doc 14 DD-8): each <c>DeploymentTarget</c> row is one immutable
/// service release, and this is the only writer of where it got to, what it pushed, and which release
/// its deploy target runs now.
/// </summary>
/// <remarks>
/// Every method is a targeted UPDATE on the row, never a tracked save: the job runner holds the same
/// rows tracked with changes it detaches on purpose (<c>DetachDeployTargetChanges</c>), and a
/// SaveChanges here would write them. A row that does not exist is a no-op, not an error.
/// </remarks>
public interface IReleaseLedger
{
    /// <summary>Moves the release to <paramref name="stage"/>.</summary>
    Task MarkStageAsync(Guid deploymentTargetId, ServiceReleaseStage stage, CancellationToken cancellationToken);

    /// <summary>
    /// Records what the release pushed: the settings and environment fingerprints, the environment
    /// itself (already encrypted), and the image tag. A null is "could not tell", never "none".
    /// </summary>
    Task RecordFingerprintAsync(
        Guid deploymentTargetId,
        string? settingsHash,
        string? envHash,
        byte[]? envSnapshotEncrypted,
        string? imageTag,
        CancellationToken cancellationToken);

    /// <summary>Records why the release did not go live.</summary>
    Task RecordFailureReasonAsync(Guid deploymentTargetId, ReleaseFailureReason reason, CancellationToken cancellationToken);

    /// <summary>Marks the release skipped, with the same reason its log line gives.</summary>
    Task RecordSkippedAsync(Guid deploymentTargetId, string reason, CancellationToken cancellationToken);

    /// <summary>
    /// The release went live: in one transaction it becomes <c>live</c>, its deploy target points at it,
    /// and the release the target pointed at before (if another) becomes <c>replaced</c>. Promoting the
    /// current release again changes nothing.
    /// </summary>
    Task PromoteAsync(Guid deploymentTargetId, CancellationToken cancellationToken);
}

/// <inheritdoc />
public sealed class ReleaseLedger(DeployAIDbContext db) : IReleaseLedger
{
    private readonly DeployAIDbContext _db = db;

    public async Task MarkStageAsync(Guid deploymentTargetId, ServiceReleaseStage stage, CancellationToken cancellationToken)
    {
        var value = ServiceReleaseStageValues.ToValue(stage);
        await _db.DeploymentTargets
            .Where(t => t.Id == deploymentTargetId)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.Stage, value), cancellationToken);
    }

    public async Task RecordFingerprintAsync(
        Guid deploymentTargetId,
        string? settingsHash,
        string? envHash,
        byte[]? envSnapshotEncrypted,
        string? imageTag,
        CancellationToken cancellationToken)
    {
        await _db.DeploymentTargets
            .Where(t => t.Id == deploymentTargetId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(t => t.SettingsHash, settingsHash)
                .SetProperty(t => t.EnvHash, envHash)
                .SetProperty(t => t.EnvSnapshotEncrypted, envSnapshotEncrypted)
                .SetProperty(t => t.ImageTag, imageTag),
                cancellationToken);
    }

    public async Task RecordFailureReasonAsync(Guid deploymentTargetId, ReleaseFailureReason reason, CancellationToken cancellationToken)
    {
        var value = ReleaseFailureReasonValues.ToValue(reason);
        await _db.DeploymentTargets
            .Where(t => t.Id == deploymentTargetId)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.FailureReason, value), cancellationToken);
    }

    public async Task RecordSkippedAsync(Guid deploymentTargetId, string reason, CancellationToken cancellationToken)
    {
        await _db.DeploymentTargets
            .Where(t => t.Id == deploymentTargetId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(t => t.Stage, ServiceReleaseStageValues.Skipped)
                .SetProperty(t => t.SkipReason, reason),
                cancellationToken);
    }

    public async Task PromoteAsync(Guid deploymentTargetId, CancellationToken cancellationToken)
    {
        await using var transaction = _db.Database.CurrentTransaction is null
            ? await _db.Database.BeginTransactionAsync(cancellationToken)
            : null;

        var release = await _db.DeploymentTargets
            .AsNoTracking()
            .Where(t => t.Id == deploymentTargetId)
            .Select(t => new { t.DeployTargetId, Previous = t.DeployTarget.CurrentReleaseId })
            .FirstOrDefaultAsync(cancellationToken);
        if (release is null)
        {
            return;
        }

        await _db.DeploymentTargets
            .Where(t => t.Id == deploymentTargetId)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.Stage, ServiceReleaseStageValues.Live), cancellationToken);

        if (release.Previous is { } previous && previous != deploymentTargetId)
        {
            await _db.DeploymentTargets
                .Where(t => t.Id == previous)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.Stage, ServiceReleaseStageValues.Replaced), cancellationToken);
        }

        await _db.DeployTargets
            .Where(t => t.Id == release.DeployTargetId)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.CurrentReleaseId, (Guid?)deploymentTargetId), cancellationToken);

        if (transaction is not null)
        {
            await transaction.CommitAsync(cancellationToken);
        }
    }
}
