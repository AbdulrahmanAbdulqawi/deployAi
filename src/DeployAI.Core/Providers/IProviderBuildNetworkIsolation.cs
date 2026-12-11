namespace DeployAI.Core.Providers;

/// <summary>What became of a request to keep an application's build away from other tenants' containers.</summary>
public enum BuildNetworkIsolationStatus
{
    /// <summary>
    /// The connection is not one several DeployAt users share (a Coolify the user connected): nothing was
    /// read or sent, because the setting is the user's own business there.
    /// </summary>
    NotApplicable,

    /// <summary>The provider accepted the setting.</summary>
    Applied,

    /// <summary>The provider is known to be too old to have the setting; nothing was sent.</summary>
    Unsupported,

    /// <summary>DeployAt could not tell whether the provider has the setting; nothing was sent.</summary>
    CouldNotCheck,

    /// <summary>The provider was asked and refused, or could not be reached.</summary>
    Failed
}

/// <summary>The answer to <see cref="IProviderBuildNetworkIsolation.EnsureBuildNetworkIsolationAsync"/>.</summary>
/// <param name="Status">What happened.</param>
/// <param name="PlatformVersion">The provider version DeployAt read, when it read one.</param>
/// <param name="Reason">Why the setting was not applied; null when it was, or when it did not apply.</param>
public sealed record BuildNetworkIsolationResult(BuildNetworkIsolationStatus Status, string? PlatformVersion, string? Reason);

/// <summary>
/// Keeps an application's build on a server shared by several DeployAt users from being handed the
/// addresses of the other containers on that server (plan item 6.4, doc 14 DD-12).
/// </summary>
/// <remarks>
/// A capability of its own, resolved by cast like <see cref="IProviderDockerfileTarget"/>. Asked on every
/// deploy rather than once at creation, so an app created before the setting existed, or one whose setting
/// was changed since, is put back before it builds. "Too old" (<see cref="BuildNetworkIsolationStatus.Unsupported"/>)
/// and "could not tell" (<see cref="BuildNetworkIsolationStatus.CouldNotCheck"/>) stay separate answers.
/// </remarks>
public interface IProviderBuildNetworkIsolation
{
    /// <summary>
    /// Asserts the isolation setting on the application when the connection is shared; does nothing, and
    /// sends nothing, when it is not.
    /// </summary>
    /// <param name="credentials">The connection to authenticate with.</param>
    /// <param name="providerProjectId">The provider-side application id.</param>
    /// <param name="ct">Cancels the request.</param>
    Task<BuildNetworkIsolationResult> EnsureBuildNetworkIsolationAsync(
        ProviderCredentials credentials,
        string providerProjectId,
        CancellationToken ct);
}
