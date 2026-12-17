namespace DeployAI.Core.Deployments;

/// <summary>The immediate (pre-async-completion) result of triggering a deployment - id, overall status, and each target's initial status.</summary>
/// <remarks>
/// <c>BranchWarning</c> is the branch comparison's sentence (plan item 5.2), which is also the first line of the
/// deploy log; null when there is nothing to say.
/// </remarks>
public sealed record TriggerDeploymentResult(
    Guid DeploymentId,
    string Status,
    IReadOnlyList<TriggerDeploymentTargetResult> Targets,
    string? BranchWarning = null);

/// <summary>A single deploy target's initial status right after being triggered.</summary>
public sealed record TriggerDeploymentTargetResult(string ProviderName, string Status);
