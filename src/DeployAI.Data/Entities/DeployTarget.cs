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

    public Project Project { get; set; } = null!;
    public ProviderCredential Credential { get; set; } = null!;
    public Service? Service { get; set; }
    public DeployEnvironment? Environment { get; set; }
    public ICollection<DeploymentTarget> DeploymentTargets { get; set; } = [];
}
