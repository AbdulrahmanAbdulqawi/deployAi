namespace DeployAI.Core.Providers;

/// <summary>
/// The provider's own environments inside one provider project, and copies of an application into one of
/// them (plan item 5.4, doc 14 DD-11: each DeployAt environment maps to one provider environment).
/// </summary>
/// <remarks>
/// A pull-request preview is a copy of every deployable service of the app, living in an environment of
/// its own (<c>pr-12</c>) beside production in the same provider project, so it runs on the same server and
/// pulls the same repository through the same source, and is removed by removing that environment. Nothing
/// here touches the production application: it is read for its placement, source and build, never written.
/// </remarks>
public interface IProviderEnvironments
{
    /// <summary>Lists the environments of a provider project. Throws a <c>DeployAIException</c> when the list cannot be read.</summary>
    /// <param name="credentials">The connection to authenticate with.</param>
    /// <param name="providerProjectId">The provider project whose environments are listed.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    Task<IReadOnlyList<ProviderEnvironment>> ListEnvironmentsAsync(
        ProviderCredentials credentials,
        string providerProjectId,
        CancellationToken cancellationToken);

    /// <summary>
    /// Returns the environment of that name in the provider project, creating it when it is not there.
    /// Creating twice never leaves two: an existing one is reused, by name, case-insensitively.
    /// </summary>
    /// <param name="credentials">The connection to authenticate with.</param>
    /// <param name="providerProjectId">The provider project the environment lives in.</param>
    /// <param name="name">The environment's name, e.g. <c>pr-12</c>.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    Task<ProviderEnvironment> EnsureEnvironmentAsync(
        ProviderCredentials credentials,
        string providerProjectId,
        string name,
        CancellationToken cancellationToken);

    /// <summary>
    /// Ensures a copy of <paramref name="sourceApplicationId"/> exists in the named environment of the
    /// source's own provider project: same server, destination, repository, source and build settings, built
    /// from <see cref="EnvironmentApplicationCopyRequest.GitBranch"/>, with no address of its own until one is
    /// assigned, and never deploying on its own. A copy already there (same name, same environment) is reused.
    /// Throws a <c>DeployAIException</c> with a plain reason when the source cannot be read or the copy
    /// cannot be made; nothing is created then.
    /// </summary>
    /// <param name="credentials">The connection to authenticate with.</param>
    /// <param name="sourceApplicationId">The production application that is copied.</param>
    /// <param name="request">Where the copy goes and what it builds.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    Task<EnvironmentApplicationCopy> EnsureApplicationCopyAsync(
        ProviderCredentials credentials,
        string sourceApplicationId,
        EnvironmentApplicationCopyRequest request,
        CancellationToken cancellationToken);
}

/// <summary>One environment of a provider project.</summary>
/// <param name="Id">The provider's id for it (Coolify: its uuid).</param>
/// <param name="Name">Its name, e.g. <c>production</c> or <c>pr-12</c>.</param>
public sealed record ProviderEnvironment(string Id, string Name);

/// <summary>Where an application copy goes and what it builds.</summary>
/// <param name="EnvironmentName">The environment the copy lives in; created in the source's provider project when missing.</param>
/// <param name="GitBranch">The branch the copy builds (a pull request's head branch).</param>
/// <param name="ProviderProjectId">
/// The source's provider project when it is already recorded, so it need not be looked up; null to find it
/// from the source application.
/// </param>
public sealed record EnvironmentApplicationCopyRequest(
    string EnvironmentName,
    string GitBranch,
    string? ProviderProjectId = null);

/// <summary>The copy, and where it lives.</summary>
/// <param name="ApplicationId">The provider's id for the copy.</param>
/// <param name="Reused">True when a copy of that name was already in the environment and was kept.</param>
/// <param name="IsCompose">True when the source, and so the copy, is one compose resource.</param>
/// <param name="ProviderProjectId">The provider project the copy lives in.</param>
/// <param name="EnvironmentId">The environment the copy lives in.</param>
/// <param name="ServerId">The server it runs on.</param>
/// <param name="DestinationId">The server's destination (network) it runs in.</param>
public sealed record EnvironmentApplicationCopy(
    string ApplicationId,
    bool Reused,
    bool IsCompose,
    string ProviderProjectId,
    string EnvironmentId,
    string? ServerId,
    string? DestinationId);
