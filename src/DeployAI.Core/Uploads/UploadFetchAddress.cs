using System.Text.RegularExpressions;

namespace DeployAI.Core.Uploads;

/// <summary>The git address a server clones an uploaded project from: <c>/api/git/&lt;secret&gt;/&lt;id&gt;.git</c>.</summary>
public static partial class UploadFetchAddress
{
    public const string RouteTemplate = "api/git/{secret}/{id}.git";

    public static string For(string apiUrl, string secret, Guid uploadId) =>
        $"{apiUrl.TrimEnd('/')}/api/git/{secret}/{uploadId:N}.git";

    /// <summary>
    /// Takes the secret out of text someone may read. Coolify prints the address it clones from in its
    /// build output, which DeployAt stores, shows, and hands to Claude when a build fails.
    /// </summary>
    public static string Mask(string text) => Secret().Replace(text, "/api/git/***/");

    [GeneratedRegex("/api/git/[0-9a-f]{64}/", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Secret();
}
