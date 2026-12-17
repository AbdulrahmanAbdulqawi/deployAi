namespace DeployAI.Data.Entities;

/// <summary>Where a user's dedicated server has got (plan item 6.5).</summary>
public enum DedicatedServerState
{
    /// <summary>The operator switched it on; no server has been created yet.</summary>
    Requested = 0,

    /// <summary>Coolify created the server and has not finished validating it.</summary>
    Provisioning = 1,

    /// <summary>Coolify validated the server. The user's new apps go on it.</summary>
    Ready = 2,

    /// <summary>Stopped, with <see cref="DedicatedServer.FailureReason"/>. The operator switching it on again resumes.</summary>
    Failed = 3,
}

/// <summary>
/// A server of one user's own on DeployAt's Hetzner fleet (plan item 6.5, owner decision D-Q: the
/// isolated tier is built, and the operator switches it on per user by hand; there is no billing).
/// </summary>
/// <remarks>
/// One row per user. <see cref="ServerUuid"/> is written the moment Coolify names the server, before
/// anything else, because the create is billable: a run that lost the answer finds the server again by
/// <see cref="ServerName"/> rather than buying a second one.
/// </remarks>
public class DedicatedServer
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public DedicatedServerState State { get; set; }

    /// <summary>The name the server is created under, fixed per user, so a lost create can be found again.</summary>
    public string ServerName { get; set; } = string.Empty;

    /// <summary>The Coolify server uuid, once Coolify has named one.</summary>
    public string? ServerUuid { get; set; }

    /// <summary>Why it stopped, in words an operator can act on. Set only in <see cref="DedicatedServerState.Failed"/>.</summary>
    public string? FailureReason { get; set; }

    /// <summary>The operator who switched it on.</summary>
    public Guid RequestedBy { get; set; }

    public DateTimeOffset RequestedAt { get; set; }

    /// <summary>When the current wait for Coolify's validation began; the deadline counts from here.</summary>
    public DateTimeOffset? ProvisioningStartedAt { get; set; }

    public DateTimeOffset? ReadyAt { get; set; }

    /// <summary>The last time a run looked at this server, whatever it found.</summary>
    public DateTimeOffset? LastCheckedAt { get; set; }

    /// <summary>What the last run saw, kept while still waiting (an unreachable Coolify, a server not yet validated).</summary>
    public string? LastNote { get; set; }

    public User User { get; set; } = null!;
}
