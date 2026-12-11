namespace DeployAI.Core.Providers;

/// <summary>Where on the shared server's Docker networks a resource answers: its in-network name and port.</summary>
/// <param name="Host">The name other containers would dial, never a public address.</param>
/// <param name="Port">The port the resource listens on inside its container.</param>
public sealed record IsolationCanary(string Host, int Port);

/// <summary>
/// One resource read as a possible target for the isolation probe. <see cref="Canary"/> is null when the
/// resource exists but cannot serve as one (it is not running, or its port is unknown), with
/// <see cref="Reason"/> saying which.
/// </summary>
public sealed record IsolationCanaryRead(LiveReadState State, string? Reason, IsolationCanary? Canary, string? ServerUuid = null);

/// <summary>What one real connection attempt between two tenants' containers found.</summary>
public enum IsolationProbeOutcome
{
    /// <summary>The attempt ran and did not get through: the name did not resolve, or the connection failed.</summary>
    NotReached,

    /// <summary>The attempt connected. The two containers are not kept apart.</summary>
    Reached,

    /// <summary>
    /// The attempt could not be made, or made in a way that proves nothing — no tool in the container, the
    /// positive control failed, the provider would not run it. Never a pass.
    /// </summary>
    CouldNotRun
}

/// <param name="Outcome">What the attempt found.</param>
/// <param name="Detail">
/// For <see cref="IsolationProbeOutcome.NotReached"/>, how it failed (<c>unresolved</c> or <c>unreached</c>);
/// otherwise a sentence. May name the canary's host, so a caller showing it to a user must remove that.
/// </param>
/// <param name="CleanupFailure">Set when something the probe created on the provider could not be removed.</param>
public sealed record IsolationProbeResult(
    IsolationProbeOutcome Outcome,
    string Detail,
    string? CleanupFailure = null);

/// <summary>
/// Optional capability for a provider that can run a short command inside a running application's
/// container: makes one real connection attempt from one tenant's container to another tenant's resource
/// on the same shared server (plan item 6.8). Resolved by cast.
/// </summary>
/// <remarks>
/// Exists because per-tenant isolation on a shared Coolify is a Docker network per user (6.2) plus
/// Docker's own bridge isolation, for which the research found no Coolify firewall rules
/// (docs/research/coolify-api.md §5, open question 3). Nothing in the API says whether two networks are
/// really apart; only a connection attempt does.
/// </remarks>
public interface IProviderIsolationProbe
{
    /// <summary>Reads a resource (an application or a database) as a probe target.</summary>
    Task<IsolationCanaryRead> ReadCanaryAsync(
        ProviderCredentials credentials,
        string resourceId,
        CancellationToken cancellationToken);

    /// <summary>
    /// Runs one connection attempt from inside <paramref name="sourceApplicationId"/>'s running container to
    /// <paramref name="canary"/>, and removes whatever it created to do so.
    /// </summary>
    Task<IsolationProbeResult> ProbeAsync(
        ProviderCredentials credentials,
        string sourceApplicationId,
        IsolationCanary canary,
        CancellationToken cancellationToken);
}
