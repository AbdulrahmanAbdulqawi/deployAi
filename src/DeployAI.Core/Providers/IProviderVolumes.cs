namespace DeployAI.Core.Providers;

/// <summary>A persistent volume as the spec wants it on an application.</summary>
/// <param name="Name">
/// The Docker volume name DeployAt sends — normally <see cref="VolumeNames.For"/>, so two apps on
/// one server that both declare <c>data</c> never share a volume.
/// </param>
/// <param name="MountPath">Absolute path inside the container the volume is mounted at.</param>
public sealed record VolumeSpec(string Name, string MountPath);

/// <summary>One storage attached to an application, as the provider reports it.</summary>
/// <param name="StorageId">The provider's id for the storage; what <see cref="IProviderVolumes.DeleteAsync"/> takes.</param>
/// <param name="Name">The volume name; for a file storage, whatever name or path the provider gave it.</param>
/// <param name="MountPath">Where it is mounted inside the container.</param>
/// <param name="IsPersistent">
/// True for a named persistent volume. A file storage (a bind-mounted file or directory) is returned
/// with <c>false</c> so callers can see its mount path is taken, and must never touch it.
/// </param>
public sealed record LiveVolume(string StorageId, string Name, string MountPath, bool IsPersistent);

/// <summary>
/// The storages of one application, with whether they could be read. "No volumes"
/// (<see cref="LiveReadState.Found"/> with an empty list) and "could not ask"
/// (<see cref="LiveReadState.CouldNotRead"/> with a reason) are different answers;
/// <see cref="LiveReadState.NotFound"/> means the application itself does not exist.
/// </summary>
public sealed record VolumesRead(LiveReadState State, string? Reason, IReadOnlyList<LiveVolume> Volumes);

/// <summary>What <see cref="IProviderVolumes.EnsureAsync"/> did.</summary>
public enum VolumeEnsureOutcome
{
    /// <summary>The volume did not exist and was created.</summary>
    Created,

    /// <summary>A persistent volume with the same name was already mounted at the same path; nothing was written.</summary>
    AlreadyPresent,

    /// <summary>
    /// Something else — a volume with another name, or a file storage — is already mounted at the
    /// path. Nothing was written: an existing mount is never overwritten.
    /// </summary>
    MountPathTaken,

    /// <summary>The storages could not be read, or the create did not complete.</summary>
    Failed
}

/// <summary>The outcome of one ensure, with the storage's id when known and a reason when not created.</summary>
public sealed record VolumeEnsureResult(VolumeEnsureOutcome Outcome, string? StorageId, string? Reason);

/// <summary>
/// Optional capability for providers that attach persistent volumes to an application. Resolved by
/// cast, like <see cref="IProviderScheduledTasks"/>. Only named persistent volumes are ever written:
/// a bind mount of a host path is never created through this contract.
/// </summary>
public interface IProviderVolumes
{
    /// <summary>Reads every storage attached to the application, persistent and file alike.</summary>
    Task<VolumesRead> ReadAsync(
        ProviderCredentials credentials,
        string applicationId,
        CancellationToken cancellationToken);

    /// <summary>
    /// Makes sure <paramref name="volume"/> is mounted on the application. Reads first and writes
    /// nothing when the read fails, when the volume is already there, or when its mount path is
    /// taken by something else. Safe to run every deploy.
    /// </summary>
    Task<VolumeEnsureResult> EnsureAsync(
        ProviderCredentials credentials,
        string applicationId,
        VolumeSpec volume,
        CancellationToken cancellationToken);

    /// <summary>
    /// Removes one storage from the application. True when it was removed or was already gone;
    /// throws <c>DeployAIException</c> otherwise.
    /// </summary>
    Task<bool> DeleteAsync(
        ProviderCredentials credentials,
        string applicationId,
        string storageId,
        CancellationToken cancellationToken);
}

/// <summary>The Docker volume names DeployAt gives the volumes it creates.</summary>
public static class VolumeNames
{
    /// <summary>The longest name <see cref="For"/> returns.</summary>
    public const int MaxLength = 63;

    /// <summary>
    /// <c>{applicationId}-{slug}</c>: lowercase, <c>[a-z0-9-]</c> only, at most <see cref="MaxLength"/>
    /// characters. Docker volume names are per server, not per app, so two apps on one server that
    /// both declare <c>data</c> would otherwise mount — and overwrite — the same files.
    /// When the name would run past the limit it is cut and ends in a short hash of the whole name,
    /// so two long declared names that share a prefix still get different volumes.
    /// </summary>
    public static string For(string applicationId, string declaredName)
    {
        var full = Slug($"{applicationId}-{declaredName}");
        if (full.Length <= MaxLength)
        {
            return full;
        }

        var hash = Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(full)))[..8]
            .ToLowerInvariant();
        return $"{full[..(MaxLength - hash.Length - 1)].TrimEnd('-')}-{hash}";
    }

    /// <summary>Lowercase, every run of other characters one hyphen, no hyphen at either end.</summary>
    private static string Slug(string value)
    {
        var builder = new System.Text.StringBuilder(value.Length);
        foreach (var c in value.ToLowerInvariant())
        {
            if (c is >= 'a' and <= 'z' or >= '0' and <= '9')
            {
                builder.Append(c);
            }
            else if (builder.Length > 0 && builder[^1] != '-')
            {
                builder.Append('-');
            }
        }

        return builder.ToString().TrimEnd('-');
    }
}
