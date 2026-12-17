namespace DeployAI.Core.Deployments.Generation;

/// <summary>
/// Exact lines that DeployAt's own images, wrappers and deploy steps write into a deployment log,
/// and the provider lines DeployAt reads back, so that the failure analyzer recognises a reason by
/// the very constant that printed it rather than by a copy of its wording.
/// </summary>
/// <remarks>
/// Pure constants with no I/O, in Core because the writers live in Infrastructure (the generated
/// Dockerfiles) and the API (deploy steps) while the reader is the API's analyzer. Never reword one
/// without keeping the old text recognised: a marker already baked into an image in someone's
/// repository keeps printing the old wording until that image is rebuilt.
/// </remarks>
public static class ReleaseLogMarkers
{
    /// <summary>
    /// Printed by a DeployAt-generated image or wrapper when its release command (database
    /// migrations) fails, just before the container exits non-zero.
    /// </summary>
    /// <remarks>
    /// Written for the person reading the deploy log as well as for the analyzer. Must stay free
    /// of single quotes and double quotes: it is embedded in a single-quoted shell string inside
    /// a JSON-array <c>ENTRYPOINT</c>.
    /// </remarks>
    public const string MigrationFailed = "DeployAt: the release command failed, so this version did not start.";

    /// <summary>
    /// The start of the deploy-log line DeployAt writes when the port the app listens on is not the
    /// port the proxy routes to (plan item 2.6).
    /// </summary>
    public const string PortMismatchPrefix = "Port mismatch:";

    /// <summary>
    /// The start of the deploy-log line DeployAt writes when the provider reports that the new
    /// version keeps crashing and being restarted (plan item 4.35).
    /// </summary>
    public const string CrashLoopPrefix = "Crash loop:";

    /// <summary>
    /// The start of the deploy-log line DeployAt writes when the new version stopped on its own
    /// right after the provider called the deploy finished (plan item 4.35).
    /// </summary>
    public const string EarlyExitPrefix = "Stopped after starting:";

    /// <summary>
    /// The start of the deploy-log line DeployAt writes when a release that crashed or stopped after
    /// starting said, in its own output, which settings it is missing; the line names them.
    /// </summary>
    public const string NeedsSettingsPrefix = "Needs settings:";

    /// <summary>
    /// The start of the deploy-log line DeployAt writes when it stops a deploy before the provider
    /// builds, because a preflight finding makes it certain to fail (owner decision D-I, plan item 4.33).
    /// </summary>
    public const string PreflightBlockedPrefix = "Stopped before building:";

    /// <summary>
    /// The start of the deploy-log line DeployAt writes when the user chose "Deploy anyway" and a
    /// finding that would have stopped the deploy was built past (plan item 4.33).
    /// </summary>
    public const string DeployAnywayPrefix = "Deploying anyway:";

    /// <summary>
    /// What Coolify writes when a rolling update's new container fails its health check
    /// (docs/research/coolify-api.md section 4). Coolify's text, not ours: it cannot be reworded here.
    /// </summary>
    public const string CoolifyNeverHealthy = "New container is not healthy";
}
