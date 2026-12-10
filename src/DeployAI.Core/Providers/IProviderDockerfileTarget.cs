namespace DeployAI.Core.Providers;

/// <summary>What became of a request to build one stage of an application's Dockerfile.</summary>
public enum DockerfileTargetStatus
{
    /// <summary>The provider accepted the target (or the clearing of it).</summary>
    Applied,

    /// <summary>The provider is known to be too old to build a single stage; nothing was sent.</summary>
    Unsupported,

    /// <summary>DeployAt could not tell whether the provider supports it; nothing was sent.</summary>
    CouldNotCheck,

    /// <summary>The provider was asked and refused, or could not be reached.</summary>
    Failed
}

/// <summary>The answer to <see cref="IProviderDockerfileTarget.SetDockerfileTargetAsync"/>.</summary>
/// <param name="Status">What happened.</param>
/// <param name="PlatformVersion">The provider version DeployAt read, when it read one.</param>
/// <param name="Reason">Why the target was not applied; null when it was.</param>
public sealed record DockerfileTargetResult(DockerfileTargetStatus Status, string? PlatformVersion, string? Reason);

/// <summary>
/// Tells a provider which stage of an application's Dockerfile to build (its <c>--target</c>).
/// </summary>
/// <remarks>
/// A capability of its own (plan item 3.32), resolved by cast like
/// <see cref="IProviderDatastoreProvisioning"/>. A worker copied from a Dockerfile-built web app would
/// run the image's own CMD -- a second copy of the web server -- because the provider ignores a start
/// command for a Dockerfile app; building the worker's own stage is what gives it a different process.
/// Only some provider versions can do this, so "too old" (<see cref="DockerfileTargetStatus.Unsupported"/>)
/// and "could not tell" (<see cref="DockerfileTargetStatus.CouldNotCheck"/>) stay separate answers.
/// </remarks>
public interface IProviderDockerfileTarget
{
    /// <summary>Sets, or with a null <paramref name="stage"/> clears, the Dockerfile stage the application builds.</summary>
    /// <param name="credentials">The connection to authenticate with.</param>
    /// <param name="providerProjectId">The provider-side application id.</param>
    /// <param name="stage">The stage to build; null clears the target so the final stage is built.</param>
    /// <param name="ct">Cancels the request.</param>
    Task<DockerfileTargetResult> SetDockerfileTargetAsync(
        ProviderCredentials credentials,
        string providerProjectId,
        string? stage,
        CancellationToken ct);
}
