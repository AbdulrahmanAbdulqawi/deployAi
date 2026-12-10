namespace DeployAI.Core.Providers;

/// <summary>
/// Keys a caller may put in the <c>environment</c> dictionary of
/// <see cref="IDeploymentProvider.TriggerDeploymentAsync"/> to ask for per-deploy behaviour the
/// provider's deploy call supports. A provider that does not know a key ignores it; none of these is
/// ever sent to the app as an environment variable.
/// </summary>
public static class DeploymentTriggerHints
{
    /// <summary>
    /// Value <c>"true"</c>: this deploy supersedes any earlier deploy of the same application that the
    /// provider still has waiting in its queue, so the provider may cancel those rather than build them
    /// first (plan item 4.32). Only the deploy pipeline sets it, because it already coalesces pushes
    /// (plan 4.5) and the newest one is the one that should build. A restore or a release rollback
    /// never sets it: it is a deliberate rebuild of an older commit and must not cancel anything.
    /// </summary>
    public const string SupersedeQueuedDeployments = "supersedeQueuedDeployments";
}
