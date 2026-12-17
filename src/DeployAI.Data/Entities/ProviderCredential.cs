namespace DeployAI.Data.Entities;

/// <summary>
/// What a credential is for. Deployment credentials feed deploy-target pickers;
/// object-storage credentials must be excluded from those, so they are kept apart here
/// rather than being distinguished by provider-name string matching.
/// </summary>
public enum CredentialKind
{
    Deployment = 0,
    ObjectStorage = 1,

    /// <summary>
    /// A DNS account DeployAI writes records into. Kept apart for the same reason as object
    /// storage: it must never appear in a deploy-target picker, and the kind says so without
    /// anyone having to match on the provider's name.
    /// </summary>
    Dns = 2
}

public class ProviderCredential
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }
    public string ProviderName { get; set; } = string.Empty;
    public CredentialKind Kind { get; set; } = CredentialKind.Deployment;
    public byte[] TokenEncrypted { get; set; } = Array.Empty<byte>();
    public string Label { get; set; } = "Default";
    public bool IsValid { get; set; }

    /// <summary>
    /// A connection to DeployAt's own Coolify (plan item 6.1) rather than one the user brought. Carries
    /// no secret: <see cref="TokenEncrypted"/> stays empty, and the operator's URL and token are read
    /// from configuration by <c>IProviderCredentialTokenService</c> at the moment of use.
    /// </summary>
    /// <remarks>
    /// A row rather than a special id so a deploy target still points at a credential like every other
    /// target, and the deploy path needs no second branch. The operator token is never stored here: a
    /// copy per user would be a copy per user to rotate, and one database read would expose every
    /// tenant at once.
    /// </remarks>
    public bool IsPlatform { get; set; }

    /// <summary>
    /// On a platform connection, the Coolify destination (Docker network) on DeployAt's shared server
    /// that is this user's alone (plan item 6.2, D-Q): every app and database DeployAt creates for them
    /// there goes on it. Null on a user's own connection, and until the network was first made.
    /// </summary>
    /// <remarks>
    /// Kept on the connection because it is the one per-user row on the shared Coolify. A cache of what
    /// Coolify says, re-checked on every deploy: a destination deleted by hand is made again and the new
    /// id replaces this one.
    /// </remarks>
    public string? PlatformDestinationUuid { get; set; }
    public DateTimeOffset? LastValidatedAt { get; set; }

    /// <summary>
    /// When the credential stops working, where the provider tells us. Null means no expiry is
    /// known — which is not the same as "never expires", and must not be shown as if it were.
    /// </summary>
    /// <remarks>
    /// Recorded so a token can be replaced before it lapses rather than after. Without it the
    /// first sign of an expired DNS token is DNS automation silently reverting to asking the user
    /// to add records by hand, with nothing anywhere connecting the two.
    /// </remarks>
    public DateTimeOffset? ExpiresAt { get; set; }

    /// <summary>
    /// The server the user last chose on this connection, offered as the default for the next app.
    /// Coolify only; null until a choice was made.
    /// </summary>
    /// <remarks>
    /// Plan item 4.24. On an instance with two servers the wizard asked for every app, and on
    /// 2026-12-10 it asked badly: a blank select, then <c>coolify_server_ambiguous</c> after Create.
    /// </remarks>
    public string? RememberedServerUuid { get; set; }

    /// <summary>
    /// The Coolify GitHub App the user last chose on this connection for a private repository; the
    /// default for the next one while it can still read that repository.
    /// </summary>
    public string? RememberedGithubAppUuid { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public User User { get; set; } = null!;
    public ICollection<DeployTarget> DeployTargets { get; set; } = [];
}
