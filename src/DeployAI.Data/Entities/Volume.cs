namespace DeployAI.Data.Entities;

/// <summary>
/// One persistent volume a service has, declared by the repository or added by the user (doc 14 §5,
/// plan item 3.42). A volume is ensured on every deploy, so the row is stored rather than re-derived:
/// <see cref="ProviderStorageId"/> must survive from one deploy to the next.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="ProviderStorageId"/> is the only way DeployAt knows a live volume on the provider is its
/// own. A volume found on the provider with no row holding its id is somebody else's, and DeployAt never
/// proposes to remove it.
/// </para>
/// <para>
/// No host path is stored at all: a volume DeployAt makes is always a provider-managed persistent
/// volume, never a bind mount of a directory on the user's server.
/// </para>
/// <para>
/// <see cref="Origin"/> is a plain string holding a <see cref="VolumeOriginValues"/> value, as for
/// <see cref="Datastore.Origin"/>.
/// </para>
/// </remarks>
public class Volume
{
    public Guid Id { get; set; }
    public Guid ProjectId { get; set; }

    /// <summary>The service the volume is mounted into; null once that service is deleted.</summary>
    public Guid? ServiceId { get; set; }

    /// <summary>The declared or user-chosen name (the <c>data</c> of a compose <c>data:/var/lib/app</c>).</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>The absolute path inside the container the volume is mounted at.</summary>
    public string MountPath { get; set; } = string.Empty;

    /// <summary>One of <see cref="VolumeOriginValues"/>.</summary>
    public string Origin { get; set; } = VolumeOriginValues.User;

    /// <summary>The repository file that declares it, for a <see cref="VolumeOriginValues.Declared"/> row.</summary>
    public string? DeclaredIn { get; set; }

    /// <summary>
    /// When the user agreed this volume exists. Null for a declared volume nobody has confirmed: a compose
    /// line is not consent to put state on someone's server, the same rule as for a declared worker
    /// (plan 3.12). Only a confirmed, not-removed volume is ever created.
    /// </summary>
    public DateTimeOffset? ConfirmedAt { get; set; }

    /// <summary>
    /// When the user or the repository stopped wanting the volume. The row is kept while the provider still
    /// holds the data, so deleting that data waits on consent through a removal proposal.
    /// </summary>
    public DateTimeOffset? RemovedAt { get; set; }

    /// <summary>The deploy target (instance) the volume was created on; null until created, or once that target is deleted.</summary>
    public Guid? DeployTargetId { get; set; }

    /// <summary>The provider's id for the volume, set only after the provider created it.</summary>
    public string? ProviderStorageId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    public Project Project { get; set; } = null!;
    public Service? Service { get; set; }
    public DeployTarget? DeployTarget { get; set; }
}

/// <summary>Where a <see cref="Volume"/> row came from. Persisted: never rename one.</summary>
public static class VolumeOriginValues
{
    /// <summary>Read from a repository declaration (a compose <c>volumes:</c> entry, a <c>render.yaml</c> disk).</summary>
    public const string Declared = "declared";

    /// <summary>Added by the user, with no file declaring it.</summary>
    public const string User = "user";
}
