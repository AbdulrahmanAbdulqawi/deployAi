namespace DeployAI.Core.Providers;

/// <summary>Whether DeployAt managed to read which release images a provider still holds.</summary>
public enum RetainedImagesStatus
{
    /// <summary>The provider answered; <see cref="RetainedReleaseImages.Images"/> is what it holds (possibly none).</summary>
    Read,

    /// <summary>The provider is known to be too old to roll back to a retained image; nothing was asked.</summary>
    Unsupported,

    /// <summary>DeployAt could not tell: the version or the image list could not be read. Not "none retained".</summary>
    CouldNotCheck
}

/// <summary>One image of an earlier release the provider still keeps and could start again without a build.</summary>
/// <param name="CommitSha">The commit the image was built from.</param>
/// <param name="CreatedAt">When the provider built it, when it says.</param>
/// <param name="IsCurrent">Whether this is the image the application runs now.</param>
/// <param name="Source">Where the provider says the image lives (for Coolify, local or a registry); empty when not given.</param>
public sealed record RetainedReleaseImage(string CommitSha, DateTimeOffset? CreatedAt, bool IsCurrent, string Source);

/// <summary>The answer to <see cref="IProviderReleaseRollback.ListRetainedImagesAsync"/>.</summary>
/// <param name="Status">Whether the list was read, unsupported, or unreadable.</param>
/// <param name="InstanceVersion">The provider version DeployAt read, when it read one.</param>
/// <param name="Images">The retained images; empty unless <paramref name="Status"/> is <see cref="RetainedImagesStatus.Read"/>.</param>
/// <param name="Reason">Why the list was not read; null when it was.</param>
public sealed record RetainedReleaseImages(
    RetainedImagesStatus Status,
    string? InstanceVersion,
    IReadOnlyList<RetainedReleaseImage> Images,
    string? Reason);

/// <summary>What became of a request to roll an application back to a retained release image.</summary>
public enum ReleaseRollbackStatus
{
    /// <summary>The provider accepted the rollback and queued a deployment of the retained image.</summary>
    Queued,

    /// <summary>
    /// The provider refused that commit (typically: no image of it is retained). The caller falls back
    /// to a rebuild pinned to the commit.
    /// </summary>
    Rejected,

    /// <summary>The provider is known to be too old to roll back without a build; nothing was sent.</summary>
    Unsupported,

    /// <summary>DeployAt could not tell whether the provider supports it; nothing was sent.</summary>
    CouldNotCheck,

    /// <summary>The provider failed the request or could not be reached.</summary>
    Failed
}

/// <summary>The answer to <see cref="IProviderReleaseRollback.RollbackToCommitAsync"/>.</summary>
/// <param name="Status">What happened.</param>
/// <param name="ProviderDeploymentId">The provider's id for the queued deployment, when it returned one.</param>
/// <param name="Reason">Why it was not queued, or, when queued without an id, why it cannot be watched.</param>
public sealed record ReleaseRollbackResult(ReleaseRollbackStatus Status, string? ProviderDeploymentId, string? Reason);

/// <summary>
/// Instant rollback: start an earlier release again from the image the provider kept, with no build
/// (docs/14 DD-8, DD-13).
/// </summary>
/// <remarks>
/// A capability of its own, resolved by cast like <see cref="IProviderDockerfileTarget"/>; implemented
/// for Coolify (v4.3 and later) only. A rebuild pinned to the old commit is the fallback, and it is
/// slower and can fail where the original build succeeded, so a caller asks for the image first.
/// "Too old" (<see cref="ReleaseRollbackStatus.Unsupported"/>) and "could not tell"
/// (<see cref="ReleaseRollbackStatus.CouldNotCheck"/>) stay separate answers, and an empty image list is
/// only ever <see cref="RetainedImagesStatus.Read"/>, never a stand-in for an unreadable one.
/// </remarks>
public interface IProviderReleaseRollback
{
    /// <summary>Lists the release images the provider still keeps for an application.</summary>
    /// <param name="credentials">The connection to authenticate with.</param>
    /// <param name="providerApplicationId">The provider-side application id.</param>
    /// <param name="ct">Cancels the request.</param>
    Task<RetainedReleaseImages> ListRetainedImagesAsync(
        ProviderCredentials credentials,
        string providerApplicationId,
        CancellationToken ct);

    /// <summary>Asks the provider to redeploy the retained image built from <paramref name="commitSha"/>.</summary>
    /// <param name="credentials">The connection to authenticate with.</param>
    /// <param name="providerApplicationId">The provider-side application id.</param>
    /// <param name="commitSha">The commit whose retained image should run again.</param>
    /// <param name="ct">Cancels the request.</param>
    Task<ReleaseRollbackResult> RollbackToCommitAsync(
        ProviderCredentials credentials,
        string providerApplicationId,
        string commitSha,
        CancellationToken ct);
}
