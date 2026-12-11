namespace DeployAI.Data.Entities;

public class Project
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? LogoKey { get; set; }
    public string GitHubRepoFullName { get; set; } = string.Empty;
    public string DefaultBranch { get; set; } = "main";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public string? EnvironmentSyncJson { get; set; }
    public string? DeploymentSetupJson { get; set; }
    public bool AutoDeployEnabled { get; set; }
    public long? GitHubWebhookId { get; set; }
    public string? HealthJson { get; set; }

    /// <summary>
    /// Set when a rollback moved production back (doc 14 DD-8): auto-deploy stays paused until the user
    /// resumes it, so the next push does not silently undo the rollback. Separate from
    /// <see cref="AutoDeployEnabled"/>, which is the user's own choice.
    /// </summary>
    public bool AutoDeployPausedByRollback { get; set; }

    /// <summary>
    /// Plan item 5.3, the user's opt-in: a push waits for GitHub's checks on its commit to pass before it
    /// deploys. Off by default, so a project that never chose it deploys every push as before.
    /// </summary>
    public bool WaitForChecksBeforeDeploy { get; set; }

    /// <summary>
    /// Plan item 5.4 (owner decision D-O), the user's opt-in: every pull request on the repository gets a
    /// preview of its own. Off by default, so a project that never chose it creates nothing for a pull request.
    /// </summary>
    public bool PreviewsEnabled { get; set; }

    /// <summary>When the rollback paused auto-deploy; null while it is not paused.</summary>
    public DateTimeOffset? AutoDeployPausedAt { get; set; }

    /// <summary>
    /// The project's environment variables as an encrypted JSON blob
    /// ({ name: { value, isSecret, isBuildTime } }), same discipline as
    /// ProviderCredential.TokenEncrypted. Values are also pushed to the deploy target;
    /// this copy exists so a redeploy or re-sync doesn't require retyping secrets.
    /// </summary>
    public byte[]? EnvironmentVariablesEncrypted { get; set; }

    public User User { get; set; } = null!;
    public ICollection<DeployTarget> DeployTargets { get; set; } = [];
    public ICollection<Deployment> Deployments { get; set; } = [];
    public ICollection<Service> Services { get; set; } = [];
    public ICollection<Volume> Volumes { get; set; } = [];
    public ICollection<DeployEnvironment> Environments { get; set; } = [];
}
