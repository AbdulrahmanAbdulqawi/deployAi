namespace DeployAI.Api.Services.Platform;

/// <summary>
/// The 12 hex characters that mark a user's things on DeployAt's servers: their Coolify project names,
/// their network and their dedicated server. One definition, so the three cannot drift apart: the
/// network is found again by this name, and the dedicated server by its own.
/// </summary>
public static class PlatformUserTag
{
    public static string For(Guid userId) => userId.ToString("N")[..12];
}
