namespace DeployAI.Core.Providers;

/// <summary>Build pack/directories/commands to push to a provider application's live config.</summary>
/// <param name="ExposedPort">The port the running container actually listens on. Supply it whenever
/// it is known: without it a sync re-guesses from the framework name, and a guess that disagrees
/// with the image points the proxy at a closed port — the container runs, the deploy reports
/// success, and every request gets a 502 from the proxy rather than anything the app said.</param>
public sealed record UpdateProviderApplicationConfigRequest(
    string? Framework,
    string? RootDirectory = null,
    string? OutputDirectory = null,
    string? BuildCommand = null,
    string? InstallCommand = null,
    string? StartCommand = null,
    string? DockerfilePath = null,
    string? CoolifyBuildPack = null,
    string? ExposedPort = null,
    /// <summary>
    /// Set when the application is one Docker Compose resource. Without it this request describes a
    /// compose deployment as a plain website — a framework and a build command — and the build pack
    /// is resolved from those, which answers Nixpacks. That overwrites the compose selection made
    /// when the application was created, so the deploy builds the client directory on its own and
    /// the API and database in the compose file are never built at all.
    /// </summary>
    string? ComposeFileLocation = null,
    /// <summary>
    /// Where a Dockerfile build DeployAt arranged runs, when a provisioner chose it; it wins over
    /// <see cref="RootDirectory"/> for that build. A provisioner that found the app one level below
    /// the configured root moved the build there, and this request, re-deriving the directory from
    /// the root alone, moved it straight back in the same deploy.
    /// </summary>
    string? BuildContextDirectory = null,
    /// <summary>
    /// The HTTP check the new container has to pass before it takes traffic, when DeployAt knows a
    /// path the app answers on and that the image can run the check. Null means it knows no such
    /// path, and a provider that gates releases on a check turns its check off explicitly rather
    /// than leaving whatever the application last had.
    /// </summary>
    ApplicationHealthCheck? HealthCheck = null,
    /// <summary>
    /// Set when the application holds a start command DeployAt wrapped in a migration earlier (plan
    /// item 2.5) and DeployAt now has no start to send. Coolify keeps whatever it was last sent and the
    /// sync omits an empty start, so without this the old wrapped command, old migration included, ran
    /// on every deploy after the start disappeared. Acts only when <see cref="StartCommand"/> is empty.
    /// </summary>
    bool ClearStartCommand = false);

/// <summary>
/// An HTTP readiness check DeployAt knows the application passes when it is working: a path that
/// exists, on the port the container listens on.
/// </summary>
/// <param name="Path">The path to request, rooted with a leading slash.</param>
/// <param name="Port">The container port to request it on.</param>
public sealed record ApplicationHealthCheck(string Path, string Port);

/// <summary>
/// Optional capability for providers (currently only Coolify) whose application settings must be
/// pushed to the live provider explicitly - unlike Railway/Vercel, which pick up config changes
/// from environment variables or repo files alone, Coolify's build pack/port/commands only take
/// effect through its own application PATCH endpoint.
/// </summary>
public interface IProviderApplicationConfigSync
{
    string ProviderName { get; }

    /// <summary>Pushes current build/directory/command config to the live provider application.</summary>
    /// <param name="credentials">The connection to authenticate with.</param>
    /// <param name="providerProjectId">The provider-side application id.</param>
    /// <param name="request">The config to push.</param>
    Task UpdateApplicationConfigAsync(
        ProviderCredentials credentials,
        string providerProjectId,
        UpdateProviderApplicationConfigRequest request,
        CancellationToken cancellationToken);
}

/// <summary>Resolves the optional <see cref="IProviderApplicationConfigSync"/> capability for a provider, if it supports one.</summary>
public interface IProviderApplicationConfigSyncFactory
{
    IProviderApplicationConfigSync? GetConfigSync(string providerName);
}
