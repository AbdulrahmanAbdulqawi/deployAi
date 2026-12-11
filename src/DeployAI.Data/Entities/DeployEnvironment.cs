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

    /// <summary>
    /// The Coolify environment this one maps to (DD-11: one Coolify environment per environment), by the
    /// name DeployAt reconciles into, e.g. <c>production</c>. Null for a project with no Coolify target.
    /// </summary>
    public string? CoolifyEnvironmentName { get; set; }

    /// <summary>
    /// The Coolify environment's uuid, once the project's Coolify targets have recorded one and agree on
    /// it. Null means not recorded (or ambiguous), not "none".
    /// </summary>
    public string? CoolifyEnvironmentUuid { get; set; }

    /// <summary>A preview's pull request number; null for production and staging.</summary>
    public int? PullRequestNumber { get; set; }

    /// <summary>A preview's head branch; null for production and staging.</summary>
    public string? HeadBranch { get; set; }

    /// <summary>A preview's head commit; null for production and staging.</summary>
    public string? HeadSha { get; set; }

    /// <summary>When a preview is torn down unless renewed; null for production and staging.</summary>
    public DateTimeOffset? ExpiresAt { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>When the environment was removed; null while it exists.</summary>
    public DateTimeOffset? RemovedAt { get; set; }

    /// <summary>
    /// What the last teardown attempt did, in plain words: what it deleted, what is still there by name,
    /// or what stopped it looking. Null until a teardown has run (plan item 5.7).
    /// </summary>
    public string? TeardownNote { get; set; }

    /// <summary>When <see cref="TeardownNote"/> was written.</summary>
    public DateTimeOffset? TeardownAttemptedAt { get; set; }

    public Project Project { get; set; } = null!;
    public ICollection<DeployTarget> DeployTargets { get; set; } = [];
}
