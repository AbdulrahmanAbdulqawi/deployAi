namespace DeployAI.Core.Providers;

/// <summary>
/// A private network on one provider server that resources are placed on: a Coolify destination
/// (one Docker network). Used to give each user of DeployAt's shared servers a network of their own
/// (plan item 6.2, owner decision D-Q).
/// </summary>
/// <param name="Id">The provider-side id (a Coolify destination uuid), sent on every create that should land on it.</param>
/// <param name="NetworkName">The Docker network it is.</param>
/// <param name="Created">This call created it; false when it was already there.</param>
public sealed record ProviderDestination(string Id, string NetworkName, bool Created);

/// <summary>Which network an application is attached to, as the provider says now.</summary>
/// <param name="State">Whether the application was read. <see cref="LiveReadState.Found"/> with a null
/// <paramref name="DestinationId"/> means it was read but did not say, which is not the same as "none".</param>
/// <param name="DestinationId">The destination it is on, when the provider said.</param>
/// <param name="Reason">Why it was not read, or why the destination is unknown; null when there is nothing to say.</param>
/// <param name="ServerId">The server the application runs on, when the provider said: a destination
/// belongs to one server, and a user can have apps on two (the shared one and a dedicated one, plan 6.5).</param>
public sealed record ApplicationDestinationRead(LiveReadState State, string? DestinationId, string? Reason, string? ServerId = null);

/// <summary>Error codes a destination operation or a placement refusal carries.</summary>
public static class ProviderDestinationErrorCodes
{
    /// <summary>
    /// A create on a Coolify shared between DeployAt users had no destination to go on, so it was
    /// refused rather than placed on the network every user shares.
    /// </summary>
    public const string Missing = "platform_destination_missing";

    /// <summary>The server's destinations could not be read, or the provider refused to make one.</summary>
    public const string Unavailable = "provider_destination_unavailable";

    /// <summary>
    /// A resource was to be created beside an existing one on a shared Coolify, and which network that one
    /// is on could not be told, so nothing was created rather than placed where the two cannot reach each other.
    /// </summary>
    public const string SiblingUnknown = "platform_destination_sibling_unknown";
}

/// <summary>
/// Creates and reads the private networks resources are placed on.
/// </summary>
/// <remarks>
/// On one Coolify server every application and database on the default destination (network
/// <c>coolify</c>) can reach every other by container name, on any port, whatever project or team it
/// is in (docs/research/coolify-api.md §5). On DeployAt's servers that is every user's apps beside
/// every other user's databases, protected by nothing but a password. A capability of its own rather
/// than a wider <c>IDeploymentProvider</c>: only a provider with networks per server has it.
/// </remarks>
public interface IProviderNetworkDestinations
{
    /// <summary>
    /// The destination on <paramref name="serverId"/> whose network is <paramref name="networkName"/>,
    /// created when there is none. Idempotent: run on every deploy, it finds the one made before, and
    /// one deleted by hand is made again. Throws when the server's destinations cannot be read or the
    /// provider refuses the create.
    /// </summary>
    Task<ProviderDestination> EnsureDestinationAsync(
        ProviderCredentials credentials,
        string serverId,
        string networkName,
        CancellationToken cancellationToken);

    /// <summary>The destination an application is on now. Never throws for a provider answer; says which absence it was.</summary>
    Task<ApplicationDestinationRead> ReadApplicationDestinationAsync(
        ProviderCredentials credentials,
        string applicationId,
        CancellationToken cancellationToken);
}
