namespace DeployAI.Data.Entities;

/// <summary>
/// One named environment of a project — <c>production</c> today, preview and staging later
/// (doc 14 §3.7). A <see cref="DeployTarget"/> is a service's instance in one environment.
/// </summary>
/// <remarks>
/// Named <c>DeployEnvironment</c> so it does not shadow <see cref="System.Environment"/> in every file
/// that imports the entities namespace. <see cref="Kind"/> and <see cref="State"/> are plain strings so
/// Data does not depend on Core's enums; the app model maps between them.
/// </remarks>
public class DeployEnvironment
{
    public Guid Id { get; set; }
    public Guid ProjectId { get; set; }

    /// <summary>The environment's name, unique within its project, e.g. <c>production</c>.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>An <c>EnvironmentKind</c> value, stored as its string.</summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>Lifecycle state; <c>active</c> for every environment this phase creates.</summary>
    public string State { get; set; } = "active";

    public DateTimeOffset CreatedAt { get; set; }

    public Project Project { get; set; } = null!;
    public ICollection<DeployTarget> DeployTargets { get; set; } = [];
}
