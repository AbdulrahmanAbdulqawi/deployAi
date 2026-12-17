using System.Net;
using System.Text;

namespace DeployAI.Core.Deployments;

/// <summary>
/// How a pull request's preview environment is named, how long it lives and where it is reached (plan
/// items 5.4 and 5.8, owner decision D-O).
/// </summary>
public static class PreviewEnvironments
{
    /// <summary>A preview lives this long after the last push to its pull request, unless the pull request closes first.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromDays(7);

    /// <summary>The preview environment's name, in DeployAt and on the provider: <c>pr-12</c>.</summary>
    public static string EnvironmentName(int pullRequestNumber) => $"pr-{pullRequestNumber}";

    /// <summary>When a preview whose pull request was last pushed at <paramref name="lastPushAt"/> is torn down.</summary>
    public static DateTimeOffset ExpiresAt(DateTimeOffset lastPushAt) => lastPushAt + Lifetime;

    /// <summary>
    /// The address one service of a preview is reached at, or null when there is none to give: the server's
    /// address is not a plain IP, or the service name has nothing a hostname can carry.
    /// </summary>
    /// <remarks>
    /// The one place the preview address form is decided. Until a platform domain exists (Phase 6) it is
    /// the free <c>http://pr-12-web.203.0.113.7.sslip.io</c>, which resolves to the server with no DNS
    /// record anyone has to write; plain http, as Coolify's own generated sslip.io addresses are. Phase 6
    /// switches this one function to <c>https://pr-12-web.&lt;platform-domain&gt;</c>.
    /// </remarks>
    /// <param name="pullRequestNumber">The pull request.</param>
    /// <param name="serviceName">The service, e.g. <c>web</c> or <c>api</c>.</param>
    /// <param name="serverAddress">The public IPv4 address of the server the preview runs on.</param>
    public static string? Address(int pullRequestNumber, string serviceName, string? serverAddress)
    {
        if (string.IsNullOrWhiteSpace(serverAddress)
            || !IPAddress.TryParse(serverAddress.Trim(), out var ip)
            || ip.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
        {
            return null;
        }

        var label = HostLabel(pullRequestNumber, serviceName);
        return label is null ? null : $"http://{label}.{ip}.sslip.io";
    }

    /// <summary>
    /// <c>pr-12-web</c>: lowercase letters, digits and hyphens, at most 63 characters (one DNS label). The
    /// service part is cut, never the pull request number, so two pull requests never share a label.
    /// </summary>
    internal static string? HostLabel(int pullRequestNumber, string serviceName)
    {
        var service = new StringBuilder();
        foreach (var c in (serviceName ?? string.Empty).Trim().ToLowerInvariant())
        {
            if (c is >= 'a' and <= 'z' or >= '0' and <= '9')
            {
                service.Append(c);
            }
            else if (service.Length > 0 && service[^1] != '-')
            {
                service.Append('-');
            }
        }

        var name = service.ToString().Trim('-');
        if (name.Length == 0)
        {
            return null;
        }

        var prefix = $"{EnvironmentName(pullRequestNumber)}-";
        var room = 63 - prefix.Length;
        if (room <= 0)
        {
            return null;
        }

        if (name.Length > room)
        {
            name = name[..room].TrimEnd('-');
        }

        return prefix + name;
    }
}
