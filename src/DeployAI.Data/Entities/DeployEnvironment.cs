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
    /// <summary>
    /// The stored <see cref="Kind"/> of a pull-request preview; equal to Core's <c>EnvironmentKindValues.Preview</c>
    /// (asserted by a test), repeated here because Data does not reference Core and the query filters need it.
    /// </summary>
    public const string PreviewKind = "preview";

    /// <summary>The <see cref="State"/> of an environment DeployAt deploys.</summary>
    public const string ActiveState = "active";

    /// <summary>The <see cref="State"/> of a preview DeployAt will not build; <see cref="StateReason"/> says why.</summary>
    public const string RefusedState = "refused";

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

    /// <summary>
    /// Where a preview is reached (plan item 5.8): its browser-facing service's address. Null for production
    /// and staging, and for a preview that has not been given one yet.
    /// </summary>
    public string? PreviewUrl { get; set; }

    /// <summary>
    /// Why the environment is in its <see cref="State"/>, in plain words, when that needs saying: a preview
    /// refused for a pull request from a fork, or one that could not be created. Null when nothing needs saying.
    /// </summary>
    public string? StateReason { get; set; }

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

    /// <summary>
    /// Consecutive teardown runs on which the provider could not find the preview's whole project (owner
    /// decision D-P: the third marks the preview removed). Any other answer resets it to zero.
    /// </summary>
    public int TeardownProjectMissingRuns { get; set; }

    public Project Project { get; set; } = null!;
    public ICollection<DeployTarget> DeployTargets { get; set; } = [];
}
