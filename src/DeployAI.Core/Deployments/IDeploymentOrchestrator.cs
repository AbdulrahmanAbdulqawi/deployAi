namespace DeployAI.Core.Deployments;

/// <summary>Starts deployments - creates the deployment record and queues background jobs to run each target.</summary>
public interface IDeploymentOrchestrator
{
    /// <summary>Triggers a deployment of every deploy target on a project.</summary>
    Task<TriggerDeploymentResult> TriggerAsync(
        Guid projectId,
        Guid userId,
        string branch,
        CancellationToken cancellationToken,
        DeploymentTriggeredBy triggeredBy = DeploymentTriggeredBy.User);

    /// <summary>
    /// Triggers a deployment of the targets <paramref name="scope"/> leaves in; each target it skips gets a
    /// <c>skipped</c> row in the deployment with its reason as the one log line. A null scope deploys every
    /// target, as the overload without one does.
    /// </summary>
    Task<TriggerDeploymentResult> TriggerAsync(
        Guid projectId,
        Guid userId,
        string branch,
        DeployScope? scope,
        DeploymentTriggeredBy triggeredBy,
        CancellationToken cancellationToken);

    /// <summary>
    /// As the overload with a scope, and with <paramref name="preflightOverride"/> kept on the deployment:
    /// the user chose "Deploy anyway", so a preflight finding the deploy is certain to fail on is logged
    /// and built past instead of stopping it (owner decision D-I).
    /// </summary>
    Task<TriggerDeploymentResult> TriggerAsync(
        Guid projectId,
        Guid userId,
        string branch,
        DeployScope? scope,
        DeploymentTriggeredBy triggeredBy,
        bool preflightOverride,
        CancellationToken cancellationToken);

    /// <summary>
    /// Records a push that changed nothing any target builds from: a <c>skipped</c> deployment, already
    /// complete, with one <c>skipped</c> row per deployable target carrying its reason. No readiness scan
    /// and no jobs, so the user sees the push was noticed and why nothing was rebuilt.
    /// </summary>
    Task<Guid> RecordSkippedAsync(
        Guid projectId,
        string branch,
        string? commitSha,
        IReadOnlyDictionary<Guid, string> reasons,
        CancellationToken cancellationToken);

    /// <summary>Triggers a deployment of a single deploy target only.</summary>
    Task<TriggerDeploymentResult> TriggerTargetAsync(
        Guid projectId,
        Guid userId,
        Guid deployTargetId,
        string branch,
        CancellationToken cancellationToken);
}
