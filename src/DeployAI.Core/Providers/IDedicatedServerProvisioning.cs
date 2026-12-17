namespace DeployAI.Core.Providers;

/// <summary>
/// What a new dedicated server is made of (plan item 6.5). Every id names an object already stored in
/// the operator's Coolify — the Hetzner token, the SSH key, the firewalls — never a secret itself.
/// </summary>
/// <param name="Name">The server's name in Coolify and at Hetzner; what a lost create is found again by.</param>
/// <param name="CloudProviderTokenUuid">The Coolify cloud-provider token that pays for the server.</param>
/// <param name="Location">A Hetzner location, such as <c>nbg1</c>.</param>
/// <param name="ServerType">A Hetzner server type, such as <c>cx22</c>.</param>
/// <param name="ImageId">The Hetzner image id. Coolify takes an integer here, not a name.</param>
/// <param name="PrivateKeyUuid">The Coolify private key Coolify reaches the server with.</param>
/// <param name="CloudInitScript">Run once on the server's first boot.</param>
/// <param name="FirewallIds">Hetzner firewalls to attach; empty for none.</param>
public sealed record DedicatedServerRequest(
    string Name,
    string CloudProviderTokenUuid,
    string Location,
    string ServerType,
    long ImageId,
    string PrivateKeyUuid,
    string CloudInitScript,
    IReadOnlyList<long> FirewallIds);

/// <summary>What happened to a request to create a dedicated server.</summary>
public enum DedicatedServerCreateOutcome
{
    /// <summary>The provider made the server and named it.</summary>
    Created = 0,

    /// <summary>The provider answered and said no. Asking again unchanged will get the same answer.</summary>
    Refused = 1,

    /// <summary>
    /// No verdict: the provider could not be reached or answered with an error of its own. The server may
    /// or may not exist, so the next attempt has to look for it before creating another.
    /// </summary>
    Unreachable = 2,
}

/// <param name="Detail">A sentence for the operator. Never carries a credential.</param>
public sealed record DedicatedServerCreateResult(DedicatedServerCreateOutcome Outcome, string? ServerUuid, string Detail);

/// <summary>
/// The answer to "is there already a server by this name". <see cref="Looked"/> false is "could not
/// look", which must never be read as "there is none": the next step would be to buy a second server.
/// </summary>
public sealed record DedicatedServerLookup(bool Looked, string? ServerUuid, string Detail);

/// <summary>How far a created server has got.</summary>
public enum DedicatedServerReadiness
{
    /// <summary>Coolify validated the server and can deploy onto it.</summary>
    Usable = 0,

    /// <summary>The server exists and Coolify has not finished validating it yet.</summary>
    NotYet = 1,

    /// <summary>Coolify no longer has the server.</summary>
    Missing = 2,

    /// <summary>Coolify could not be asked. Says nothing about the server.</summary>
    Unreachable = 3,
}

public sealed record DedicatedServerCheck(DedicatedServerReadiness Readiness, string Detail);

/// <summary>
/// Creates a server of its own for one user and says when it can take apps (plan item 6.5, owner
/// decision D-Q). Coolify does the Hetzner work itself (<c>POST /servers/hetzner</c>), so DeployAt
/// holds no Hetzner client.
/// </summary>
public interface IDedicatedServerProvisioning
{
    /// <summary>Looks for a server with exactly this name. Never throws for a provider answer.</summary>
    Task<DedicatedServerLookup> FindServerByNameAsync(ProviderCredentials credentials, string name, CancellationToken cancellationToken);

    /// <summary>Creates the server. Billable: callers look first, and never retry on <see cref="DedicatedServerCreateOutcome.Unreachable"/> without looking again.</summary>
    Task<DedicatedServerCreateResult> CreateHetznerServerAsync(ProviderCredentials credentials, DedicatedServerRequest request, CancellationToken cancellationToken);

    /// <summary>Whether Coolify has validated the server. Never throws for a provider answer.</summary>
    Task<DedicatedServerCheck> CheckServerAsync(ProviderCredentials credentials, string serverUuid, CancellationToken cancellationToken);
}
