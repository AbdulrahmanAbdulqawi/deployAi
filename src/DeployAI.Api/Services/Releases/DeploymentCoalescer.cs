using DeployAI.Core.Deployments;
using DeployAI.Data;
using DeployAI.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace DeployAI.Api.Services.Releases;

/// <summary>Replaces a project's deployments that have not started with a newer push (doc 14, DD-14).</summary>
public interface IDeploymentCoalescer
{
    /// <summary>
    /// Cancels, as superseded, every pending deployment of the project none of whose targets has started,
    /// and says so on its deploy log. A deployment in progress, or a pending one a run has already begun,
    /// is left alone: the run gate serialises the newer deployment behind it.
    /// </summary>
    /// <param name="newCommitSha">The commit of the push replacing them, named in the log line when known.</param>
    /// <param name="exceptDeploymentId">The deployment triggered for that push, which is pending too and must stay.</param>
    /// <returns>How many deployments were superseded.</returns>
    Task<int> SupersedePendingAsync(Guid projectId, string? newCommitSha, Guid? exceptDeploymentId, CancellationToken cancellationToken);
}

/// <summary>
/// At most one running and one pending deployment per project (DD-14). The webhook used to drop a push
/// outright while any deployment of the project was pending or running, so the newest commit never
/// deployed until somebody pushed again; now the push is triggered and the older pending one it makes
/// pointless is cancelled here.
/// </summary>
/// <remarks>
/// Every write is conditional on the row still being pending, and a deployment is superseded only if
/// every one of its non-skipped targets is: the run gate can claim a target between the read and the
/// write, and half-cancelling that deployment would strand a running build inside a cancelled release.
/// A cancelled target's Hangfire job returns at the top of <c>RunAsync</c>, so the chained jobs fall
/// through without deploying.
/// </remarks>
public sealed class DeploymentCoalescer(
    DeployAIDbContext db,
    TimeProvider time,
    ILogger<DeploymentCoalescer> logger) : IDeploymentCoalescer
{
    public async Task<int> SupersedePendingAsync(
        Guid projectId, string? newCommitSha, Guid? exceptDeploymentId, CancellationToken cancellationToken)
    {
        var pendingIds = await db.Deployments
            .AsNoTracking()
            .Where(d => d.ProjectId == projectId && d.Status == DeploymentStatuses.Pending && d.Id != exceptDeploymentId)
            .Select(d => d.Id)
            .ToListAsync(cancellationToken);

        var superseded = 0;
        foreach (var deploymentId in pendingIds)
        {
            if (await TrySupersedeAsync(deploymentId, newCommitSha, cancellationToken))
            {
                superseded++;
            }
        }

        return superseded;
    }

    private async Task<bool> TrySupersedeAsync(Guid deploymentId, string? newCommitSha, CancellationToken cancellationToken)
    {
        var targets = await db.DeploymentTargets
            .AsNoTracking()
            .Where(t => t.DeploymentId == deploymentId && t.Status != DeploymentStatuses.Skipped)
            .Select(t => new { t.Id, t.Status })
            .ToListAsync(cancellationToken);
        if (targets.Count == 0)
        {
            // Nothing in it would ever run; it is not this push's to replace.
            return false;
        }

        if (targets.Any(t => t.Status != DeploymentStatuses.Pending))
        {
            logger.LogInformation(
                "Deployment {DeploymentId} is pending but a target of it has already started; leaving it to the run gate.",
                deploymentId);
            return false;
        }

        var now = time.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

        var flipped = await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE deployment_targets
            SET "Status" = {DeploymentStatuses.Cancelled}, "Stage" = {ServiceReleaseStageValues.Superseded}, "CompletedAt" = {now}
            WHERE "DeploymentId" = {deploymentId} AND "Status" = {DeploymentStatuses.Pending}
            """,
            cancellationToken);
        if (flipped != targets.Count)
        {
            // A target started between the read above and this write: the deployment is running.
            await transaction.RollbackAsync(cancellationToken);
            logger.LogInformation(
                "Deployment {DeploymentId} started while being superseded; leaving it to the run gate.",
                deploymentId);
            return false;
        }

        var cancelled = await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE deployments
            SET "Status" = {DeploymentStatuses.Cancelled}, "CompletedAt" = {now}
            WHERE "Id" = {deploymentId} AND "Status" = {DeploymentStatuses.Pending}
            """,
            cancellationToken);
        if (cancelled == 0)
        {
            await transaction.RollbackAsync(cancellationToken);
            return false;
        }

        var firstTargetId = targets.Select(t => t.Id).Order().First();
        var lastSequence = await db.DeploymentLogs
            .Where(l => l.DeploymentTargetId == firstTargetId)
            .Select(l => (int?)l.Sequence)
            .MaxAsync(cancellationToken);
        var by = string.IsNullOrWhiteSpace(newCommitSha) ? "" : $" ({newCommitSha[..Math.Min(7, newCommitSha.Length)]})";
        db.DeploymentLogs.Add(new DeploymentLog
        {
            DeploymentTargetId = firstTargetId,
            Sequence = (lastSequence ?? -1) + 1,
            Line = $"Replaced by a newer push{by} before it started.",
            LoggedAt = now
        });
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        logger.LogInformation("Deployment {DeploymentId} superseded by a newer push {CommitSha}.", deploymentId, newCommitSha);
        return true;
    }
}
