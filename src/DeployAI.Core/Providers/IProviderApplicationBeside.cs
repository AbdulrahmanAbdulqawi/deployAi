namespace DeployAI.Core.Providers;

/// <summary>
/// Creates an application beside one that already exists: in the same provider project, environment
/// and server, pulling the same repository through the same source, with its own build settings and an
/// address of its own (plan item 4.17).
/// </summary>
/// <remarks>
/// Turning a compose app into a site and an API on two applications needs a second application for the
/// API, and it has to live where the first one does: the two reach each other over the provider's own
/// network, and a user who set the first one up chose that project and server once already. The existing
/// application is read for its placement and source rather than asking the user again.
/// </remarks>
public interface IProviderApplicationBeside
{
    /// <summary>
    /// Creates the application, or reuses one of the same name already there (creating twice must not
    /// leave two). Throws a <c>DeployAIException</c> with a plain reason when the existing application
    /// cannot be read or the new one cannot be created; nothing is created then.
    /// </summary>
    /// <param name="credentials">The connection to authenticate with.</param>
    /// <param name="existingApplicationId">The application whose placement and source are copied.</param>
    /// <param name="request">What the new application builds.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    Task<BesideApplication> CreateBesideAsync(
        ProviderCredentials credentials,
        string existingApplicationId,
        BesideApplicationRequest request,
        CancellationToken cancellationToken);
}

/// <summary>What the application created beside another one builds.</summary>
/// <param name="ServiceName">A short name for what it runs (<c>api</c>); the application is named after the existing one plus this.</param>
/// <param name="Framework">The framework detection found, when known.</param>
/// <param name="RootDirectory">Where its build runs, relative to the repository root.</param>
/// <param name="DockerfilePath">A Dockerfile to build from, when there is one already.</param>
public sealed record BesideApplicationRequest(
    string ServiceName,
    string? Framework,
    string? RootDirectory,
    string? DockerfilePath = null);

/// <summary>The application created (or reused) beside another, and where it lives.</summary>
/// <param name="ApplicationId">The provider's id for it.</param>
/// <param name="Reused">True when an application of that name was already there and was kept.</param>
/// <param name="ProjectUuid">The provider project it lives in.</param>
/// <param name="EnvironmentUuid">The environment it lives in.</param>
/// <param name="ServerUuid">The server it runs on.</param>
/// <param name="DestinationUuid">The server's destination (network) it runs in.</param>
public sealed record BesideApplication(
    string ApplicationId,
    bool Reused,
    string? ProjectUuid,
    string? EnvironmentUuid,
    string? ServerUuid,
    string? DestinationUuid);
