namespace DeployAI.Data.Entities;

/// <summary>
/// A Coolify application DeployAt created on its own servers for one user (plan item 6.1): the
/// record of who owns what on a Coolify every user shares.
/// </summary>
/// <remarks>
/// On a user's own Coolify, holding the connection is the authorisation: everything its token reaches
/// is theirs. On the shared one the token reaches every tenant, so any endpoint that takes an
/// application id from the request — env vars, a compose domain, deleting an orphan, binding a deploy
/// target — would otherwise hand one user another's app. Ownership is recorded when DeployAt creates
/// the application, before anything else can name it.
/// </remarks>
public class PlatformApplication
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }

    /// <summary>The Coolify application uuid.</summary>
    public string ApplicationUuid { get; set; } = string.Empty;

    public DateTimeOffset CreatedAt { get; set; }

    public User User { get; set; } = null!;
}
