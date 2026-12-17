namespace DeployAI.Data.Entities;

public class DeployTarget
{
    public Guid Id { get; set; }
    public Guid ProjectId { get; set; }
    public string ProviderName { get; set; } = string.Empty;
    public Guid CredentialId { get; set; }
    public string ProviderProjectId { get; set; } = string.Empty;
    public string ConfigJson { get; set; } = "{}";
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>
    /// When the app was removed; null while it is live. A removed target is never deployed again and is
    /// hidden by the context's query filter, but its row stays so its runs and their logs stay in the
    /// project's history (owner decision D-G). Deleting the project still deletes it.
    /// </summary>
    public DateTimeOffset? RemovedAt { get; set; }

    /// <summary>The service this target is an instance of; null until the app model has been built for it.</summary>
    public Guid? ServiceId { get; set; }

    /// <summary>The environment this target runs in; null until the app model has been built for it.</summary>
    public Guid? EnvironmentId { get; set; }

    // Coolify placement, persisted rather than re-derived on every call (doc 14 §4). Null means not
    // yet recorded, not "none": readers still derive it until something writes it.
    public string? CoolifyProjectUuid { get; set; }
    public string? CoolifyEnvironmentUuid { get; set; }
    public string? CoolifyServerUuid { get; set; }
    public string? CoolifyDestinationUuid { get; set; }

    /// <summary>
    /// The service release production points at (doc 14 DD-8): rollback moves this pointer rather than
    /// rewriting history. Null until a release goes live after Phase 4 — targets deployed before it have
    /// no recorded live release, not a missing one. Deleting the release unlinks it; it never deletes
    /// the target.
    /// </summary>
    public Guid? CurrentReleaseId { get; set; }

    /// <summary>The service release <see cref="CurrentReleaseId"/> names.</summary>
    public DeploymentTarget? CurrentRelease { get; set; }

    public Project Project { get; set; } = null!;
    public ProviderCredential Credential { get; set; } = null!;
    public Service? Service { get; set; }
    public DeployEnvironment? Environment { get; set; }
    public ICollection<DeploymentTarget> DeploymentTargets { get; set; } = [];
}
