namespace DeployAI.Core.Providers;

/// <summary>What kind of thing a provider runs inside one of its environments.</summary>
public enum ProviderEnvironmentResourceKind
{
    Application,
    Database,
    Service
}

/// <summary>One resource the provider reports inside an environment, by its provider id and display name.</summary>
public sealed record ProviderEnvironmentResource(ProviderEnvironmentResourceKind Kind, string Id, string Name);

/// <summary>What a listing of one environment found.</summary>
public enum ProviderEnvironmentListingOutcome
{
    /// <summary>The environment exists; <see cref="ProviderEnvironmentListing.Resources"/> is everything in it.</summary>
    Listed,

    /// <summary>The provider listed the project's environments and this one is not among them.</summary>
    EnvironmentAbsent,

    /// <summary>A read failed. Says nothing about whether the environment or anything in it is there.</summary>
    CouldNotCheck,

    /// <summary>
    /// The provider answered that the project holding the environment does not exist. One such answer could be
    /// a passing fault, so callers count repeats before believing it (owner decision D-P).
    /// </summary>
    ProjectAbsent
}

/// <param name="Detail">Always populated; for <see cref="ProviderEnvironmentListingOutcome.CouldNotCheck"/> it names what got in the way.</param>
public sealed record ProviderEnvironmentListing(
    ProviderEnvironmentListingOutcome Outcome,
    IReadOnlyList<ProviderEnvironmentResource> Resources,
    string Detail);

/// <summary>One delete's result. A resource that was already gone counts as deleted.</summary>
public sealed record ProviderTeardownStep(bool Succeeded, string Detail);

/// <summary>
/// Lists and deletes what one provider environment holds, then the environment itself — the provider half
/// of tearing a preview down (doc 14 DD-11).
/// </summary>
/// <remarks>
/// Listing is a method of its own, not a by-product of deleting, because the teardown is only believed
/// when a fresh listing shows nothing left: a delete the provider accepted is not proof the thing is gone,
/// and something a user (or an earlier half-finished run) created in the environment is in the listing
/// even though DeployAt never recorded it. Every delete removes the resource's volumes: a preview holds no
/// data worth keeping (owner decision D-O). Implementations refuse to touch an environment named
/// <c>production</c>, whatever the caller asks.
/// </remarks>
public interface IProviderEnvironmentTeardown
{
    string ProviderName { get; }

    /// <param name="providerProjectId">The provider project the environment belongs to.</param>
    Task<ProviderEnvironmentListing> ListEnvironmentResourcesAsync(
        ProviderCredentials credentials,
        string providerProjectId,
        string environmentName,
        CancellationToken cancellationToken);

    Task<ProviderTeardownStep> DeleteEnvironmentResourceAsync(
        ProviderCredentials credentials,
        ProviderEnvironmentResource resource,
        CancellationToken cancellationToken);

    /// <summary>Deletes the (by now empty) environment. An environment already gone counts as deleted.</summary>
    Task<ProviderTeardownStep> DeleteEnvironmentAsync(
        ProviderCredentials credentials,
        string providerProjectId,
        string environmentName,
        CancellationToken cancellationToken);
}
