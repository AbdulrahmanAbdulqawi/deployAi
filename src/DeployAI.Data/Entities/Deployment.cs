namespace DeployAI.Data.Entities;

public static class DeploymentStatuses
{
    public const string Pending = "pending";
    public const string InProgress = "in_progress";
    public const string Success = "success";
    public const string Failed = "failed";
    public const string Partial = "partial";
    public const string Cancelled = "cancelled";

    /// <summary>
    /// A push changed nothing this target (or, on a deployment, any target) builds from, so it was not
    /// rebuilt (plan item 3.46). Never counts towards success, failure or partial.
    /// </summary>
    public const string Skipped = "skipped";

    /// <summary>
    /// The target cannot go further until the user acts, such as merging the pull request a worker's
    /// Dockerfile stage waits on (owner decision D-C). Not a failure, and it does not make the deployment
    /// <see cref="Partial"/>; <c>DeploymentTarget.ActionUrl</c> carries the link. Produced for a worker whose
    /// stage pull request is open (plan item 4.30); on a deployment, only when every target that ran waits.
    /// </summary>
    public const string WaitingForYou = "waiting_for_you";

    /// <summary>
    /// The release built and started, then stopped because the app itself said a setting it needs is not
    /// set (an admin password, an API key). Not a failure of the deploy: nothing in the code or the build
    /// needs to change, and the user adds the named settings and publishes again. The deploy log's
    /// <c>ReleaseLogMarkers.NeedsSettingsPrefix</c> line names them.
    /// </summary>
    public const string NeedsSettings = "needs_settings";
}

public class Deployment
{
    public Guid Id { get; set; }
    public Guid ProjectId { get; set; }
    public string Branch { get; set; } = string.Empty;
    public string TriggeredBy { get; set; } = "user";
    public string Status { get; set; } = DeploymentStatuses.Pending;
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string? GitCommitSha { get; set; }
    public string? GitCommitMessage { get; set; }

    /// <summary>
    /// The user chose "Deploy anyway" over a preflight finding that would otherwise stop this deploy
    /// (owner decision D-I). Set from <c>deployAnyway</c> on <c>POST /api/projects/{id}/deployments</c> and read
    /// by the job runner, which builds past a certain-failure finding and says so in the log (plan item 4.33).
    /// False for every deployment before it, and for every deploy a push or Publish starts.
    /// </summary>
    public bool PreflightOverride { get; set; }

    /// <summary>
    /// The environment this deployment deployed to (plan item 5.1). Null for a deployment recorded before
    /// environments were, or one whose app-model sync failed: both deployed to production.
    /// </summary>
    public Guid? EnvironmentId { get; set; }

    /// <summary>The environment <see cref="EnvironmentId"/> names; null reads as production.</summary>
    public DeployEnvironment? Environment { get; set; }

    public Project Project { get; set; } = null!;
    public ICollection<DeploymentTarget> Targets { get; set; } = [];
}
