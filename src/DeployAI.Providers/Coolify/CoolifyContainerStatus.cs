using DeployAI.Core.Providers;

namespace DeployAI.Providers.Coolify;

/// <summary>
/// Reads the <c>status</c> Coolify v4 reports for an application: <c>state:health</c>, such as
/// <c>running:healthy</c>, <c>restarting:unknown</c> or <c>degraded:unhealthy</c>, or a bare
/// <c>exited</c> (docs/research/coolify-api.md, "Container failure signals").
/// </summary>
/// <remarks>
/// The state before the colon decides; the health after it never makes a running app anything but
/// running. Matching whole strings is what this replaced: <c>restarting:unknown</c> matched nothing,
/// fell to the default, and a crash-looping app with a domain read as running.
/// </remarks>
internal static class CoolifyContainerStatus
{
    /// <summary>The state part of a Coolify status, lower-cased and trimmed; empty for none.</summary>
    public static string StateOf(string? status)
    {
        if (string.IsNullOrWhiteSpace(status))
        {
            return string.Empty;
        }

        var trimmed = status.Trim().ToLowerInvariant();
        var colon = trimmed.IndexOf(':');
        return colon < 0 ? trimmed : trimmed[..colon];
    }

    /// <summary>The container state a Coolify status names.</summary>
    public static ContainerRunState Parse(string? status) => StateOf(status) switch
    {
        "running" => ContainerRunState.Running,
        "starting" => ContainerRunState.Starting,
        "restarting" => ContainerRunState.Restarting,
        "degraded" => ContainerRunState.Degraded,
        "exited" => ContainerRunState.Exited,
        "paused" => ContainerRunState.Paused,
        _ => ContainerRunState.Unknown
    };
}
