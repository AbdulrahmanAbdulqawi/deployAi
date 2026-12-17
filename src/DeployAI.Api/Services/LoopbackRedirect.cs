using System.Net;

namespace DeployAI.Api.Services;

/// <summary>
/// The only addresses a sign-in may hand tokens to other than DeployAI's own web app: a port on the
/// signing-in user's own machine, where a local tool (the DeployAI MCP server) is listening for one
/// redirect.
/// </summary>
/// <remarks>
/// Before this, signing the MCP server in meant copying tokens, or a redirect URL carrying them, out
/// of the browser — the one thing the "never paste a credential" rule forbids. Native apps solve this
/// with a loopback redirect (RFC 8252 §7.3). It is only safe if nothing but a bare loopback address
/// gets through: any other host here would be an open redirect that delivers a signed-in session to
/// whoever wrote the link, so every looser form is refused rather than normalised.
/// </remarks>
public static class LoopbackRedirect
{
    /// <summary>
    /// Accepts <c>http://127.0.0.1:&lt;port&gt;/path</c>, <c>http://[::1]:&lt;port&gt;/path</c> or
    /// <c>http://localhost:&lt;port&gt;/path</c> — http only, an explicit port, no user info, no
    /// query and no fragment.
    /// </summary>
    public static bool TryParse(string? value, out Uri? uri)
    {
        uri = null;
        if (string.IsNullOrWhiteSpace(value) ||
            !Uri.TryCreate(value, UriKind.Absolute, out var parsed))
        {
            return false;
        }

        // The explicit-port check reads the original text: Uri reports the scheme default (80) for a
        // URL that named none, and a tool listening on a random port always names one.
        var authority = value[(value.IndexOf("://", StringComparison.Ordinal) + 3)..].Split('/')[0];
        var namesPort = authority.LastIndexOf(':') > authority.LastIndexOf(']');

        var isLoopbackHost =
            string.Equals(parsed.Host, "localhost", StringComparison.OrdinalIgnoreCase) ||
            (IPAddress.TryParse(parsed.Host.Trim('[', ']'), out var address) && IPAddress.IsLoopback(address));

        if (parsed.Scheme != Uri.UriSchemeHttp ||
            !isLoopbackHost ||
            !namesPort ||
            !string.IsNullOrEmpty(parsed.UserInfo) ||
            !string.IsNullOrEmpty(parsed.Query) ||
            !string.IsNullOrEmpty(parsed.Fragment))
        {
            return false;
        }

        uri = parsed;
        return true;
    }
}
