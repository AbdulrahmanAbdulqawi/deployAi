namespace DeployAI.Data.Entities;

public class DeploymentTarget
{
    public Guid Id { get; set; }
    public Guid DeploymentId { get; set; }
    public Guid DeployTargetId { get; set; }
    public string ProviderName { get; set; } = string.Empty;
    public string? ProviderDeploymentId { get; set; }
    public string Status { get; set; } = DeploymentStatuses.Pending;
    public string? DeployUrl { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public string? FailureAnalysisJson { get; set; }

    // The service release this row is (doc 14 §2.4/§3.7, DD-8): a deployment is a release, and each of
    // its targets is one service's part of it. Plain strings rather than Core enums so the data layer
    // does not depend on the stage vocabulary; the values are Core's snake_case constants.

    /// <summary>Where this service release got to (ServiceReleaseStageValues); null means recorded before Phase 4, not "no stage".</summary>
    public string? Stage { get; set; }

    /// <summary>The image this release built or reused; what a rollback redeploys.</summary>
    public string? ImageTag { get; set; }

    /// <summary>Hash of the settings the release was deployed with, so an unchanged service can be skipped.</summary>
    public string? SettingsHash { get; set; }

    /// <summary>Hash of the environment snapshot below; compared without decrypting it.</summary>
    public string? EnvHash { get; set; }

    /// <summary>Where each setting of this release came from (detected, user-set, defaulted), as JSON.</summary>
    public string? ProvenanceJson { get; set; }

    /// <summary>Why the release failed, as a ReleaseFailureReasonValues snake_case string; null when it did not.</summary>
    public string? FailureReason { get; set; }

    /// <summary>Why this service was skipped in the release; null when it was not.</summary>
    public string? SkipReason { get; set; }

    /// <summary>
    /// A link the user must act on before this target can go further, such as the pull request a waiting
    /// worker needs (owner decision D-C, filled by plan 4.13). Null when nothing is asked of the user.
    /// </summary>
    public string? ActionUrl { get; set; }

    /// <summary>
    /// The environment variables this release ran with, as an encrypted JSON blob written through
    /// IEncryptionService — same discipline as Project.EnvironmentVariablesEncrypted. Never stored or
    /// logged in plaintext: a rollback redeploys with exactly these values, secrets included.
    /// </summary>
    public byte[]? EnvSnapshotEncrypted { get; set; }

    public Deployment Deployment { get; set; } = null!;
    public DeployTarget DeployTarget { get; set; } = null!;
    public ICollection<DeploymentLog> Logs { get; set; } = [];
}
