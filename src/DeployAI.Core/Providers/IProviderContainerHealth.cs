namespace DeployAI.Core.Providers;

/// <summary>
/// The state half of a provider's container status: what the containers are doing, apart from
/// whether a health check passes.
/// </summary>
public enum ContainerRunState
{
    /// <summary>Every container is up.</summary>
    Running,

    /// <summary>Containers are coming up and have not settled yet.</summary>
    Starting,

    /// <summary>Docker is restarting a container that stopped: the shape of a crash loop.</summary>
    Restarting,

    /// <summary>Some containers run while others exited or died.</summary>
    Degraded,

    /// <summary>Nothing is running.</summary>
    Exited,

    /// <summary>The containers are paused.</summary>
    Paused,

    /// <summary>The provider sent no state, or one DeployAt does not know.</summary>
    Unknown
}

/// <summary>
/// What a provider says about an application's containers. Every restart field is null when the
/// provider does not report it (an older version), which is "could not check", never "no restarts".
/// </summary>
/// <param name="Readable">False when the provider could not be asked at all; <paramref name="UnreadableReason"/> says why.</param>
/// <param name="UnreadableReason">Why the reading failed, in words a user can read; null when it succeeded.</param>
/// <param name="State">The containers' state.</param>
/// <param name="RawStatus">The provider's own status text, kept for the log line.</param>
/// <param name="RestartCount">How many times Docker restarted the container; null when not reported.</param>
/// <param name="LastRestartWasCrash">Whether the provider classified the last restart as a crash; null when not reported.</param>
/// <param name="LastRestartAt">When the last restart happened; null when there was none or it is not reported.</param>
/// <param name="MaxRestartCount">The provider's restart limit, 0 meaning none; null when not reported.</param>
/// <param name="RestartLimitReached">Whether the provider stopped the app for reaching its restart limit; null when not reported.</param>
/// <remarks>
/// No exit code and no out-of-memory flag: Coolify reports neither on any version
/// (docs/research/coolify-api.md, "Container failure signals"). A field for them here would only
/// ever be null, and would invite someone to fill it with a guess.
/// </remarks>
public sealed record ContainerHealthReading(
    bool Readable,
    string? UnreadableReason,
    ContainerRunState State,
    string? RawStatus,
    int? RestartCount,
    bool? LastRestartWasCrash,
    DateTimeOffset? LastRestartAt,
    int? MaxRestartCount,
    bool? RestartLimitReached)
{
    /// <summary>A reading that could not be taken, with the reason.</summary>
    public static ContainerHealthReading Unreadable(string reason) =>
        new(false, reason, ContainerRunState.Unknown, null, null, null, null, null, null);

    /// <summary>Whether the provider reports restarts at all (Coolify v4.0.0-beta.443 and later).</summary>
    public bool ReportsRestarts => RestartCount is not null;
}

/// <summary>
/// Reads the state of an application's running containers, so a deploy the provider called finished
/// can be told apart from an app that is actually up (plan item 4.35).
/// </summary>
/// <remarks>
/// A separate capability, not part of <see cref="IProviderServiceOperations"/>: only Coolify reports
/// restart counts. Railway and Vercel expose no container state.
/// </remarks>
public interface IProviderContainerHealth
{
    /// <summary>Reads the application's container state. Never throws for a provider answer; an unreadable one comes back as <see cref="ContainerHealthReading.Unreadable"/>.</summary>
    /// <param name="credentials">The connection to authenticate with.</param>
    /// <param name="providerProjectId">The provider-side application id.</param>
    Task<ContainerHealthReading> ReadContainerHealthAsync(
        ProviderCredentials credentials,
        string providerProjectId,
        CancellationToken cancellationToken);
}
