using DeployAI.Core.AppSpec;

namespace DeployAI.Core.Providers;

/// <summary>What <see cref="IProviderAppReconciler.ReadLiveStateAsync"/> is asked to read.</summary>
/// <param name="Applications">The provider-side applications, each with any placement already known.</param>
/// <param name="DatabaseIds">The provider-side database ids.</param>
public sealed record LiveStateRequest(
    IReadOnlyList<LiveApplicationRequest> Applications,
    IReadOnlyList<string> DatabaseIds);

/// <summary>One application to read.</summary>
/// <param name="Id">The provider-side application id.</param>
/// <param name="Placement">
/// The project and environment the application is already known to live in. Supplying it skips the
/// provider-wide walk that would otherwise find them; null means "find out".
/// </param>
public sealed record LiveApplicationRequest(string Id, KnownPlacement? Placement = null);

/// <summary>The provider-side project and environment an application is already known to live in.</summary>
public sealed record KnownPlacement(string ProjectUuid, string EnvironmentUuid);

/// <summary>Whether a resource's live state could be read, and if so whether it exists.</summary>
public enum LiveReadState
{
    /// <summary>The provider returned the resource.</summary>
    Found,

    /// <summary>The provider said the resource does not exist.</summary>
    NotFound,

    /// <summary>The provider did not answer the question: an error, a timeout, or a body that did not parse.</summary>
    CouldNotRead
}

/// <summary>The live state of every resource asked for, one entry per id, in request order.</summary>
public sealed record ProviderLiveState(
    IReadOnlyList<LiveApplication> Applications,
    IReadOnlyList<LiveDatabase> Databases);

/// <summary>An application as the provider has it now.</summary>
/// <param name="Id">The provider-side application id.</param>
/// <param name="State">Whether it was read.</param>
/// <param name="Reason">Why it was not read or not found, or which part of it could not be filled; null when there is nothing to say.</param>
/// <param name="Domains">Its public URLs, primary first; empty when it has none or was not read.</param>
/// <param name="Port">The port it listens on, when the provider says.</param>
/// <param name="PrivateHost">The host another resource on the same private network reaches it by.</param>
/// <param name="ProjectUuid">The provider-side project it lives in, when known.</param>
/// <param name="EnvironmentUuid">The provider-side environment it lives in, when known.</param>
/// <param name="ServerUuid">The server it runs on, when the provider says.</param>
/// <param name="DestinationUuid">The provider-side network (destination) it is attached to, when the provider says.</param>
public sealed record LiveApplication(
    string Id,
    LiveReadState State,
    string? Reason,
    IReadOnlyList<string> Domains,
    int? Port,
    string? PrivateHost,
    string? ProjectUuid,
    string? EnvironmentUuid,
    string? ServerUuid,
    string? DestinationUuid);

/// <summary>A database as the provider has it now.</summary>
/// <param name="Id">The provider-side database id.</param>
/// <param name="Engine">The engine the provider reports, when it is one DeployAI knows.</param>
/// <param name="State">Whether it was read.</param>
/// <param name="Reason">Why it was not read or not found; null when it was.</param>
/// <param name="InternalUrl">The connection URL reachable from the provider's private network.</param>
public sealed record LiveDatabase(
    string Id,
    DatastoreEngine? Engine,
    LiveReadState State,
    string? Reason,
    string? InternalUrl)
{
    /// <summary>Keeps the connection URL (and its password) out of logs and exception text.</summary>
    public override string ToString() =>
        $"LiveDatabase {{ Id = {Id}, Engine = {Engine}, State = {State}, Reason = {Reason}, "
        + $"InternalUrl = {(InternalUrl is null ? "null" : "***")} }}";
}
