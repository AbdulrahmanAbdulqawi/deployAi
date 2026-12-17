using System.Text.RegularExpressions;

namespace DeployAI.Infrastructure.GitHub;

/// <summary>
/// The real-time endpoints an ASP.NET Core app maps for itself.
/// </summary>
/// <remarks>
/// Read from the app's own <c>MapHub&lt;T&gt;("/path")</c> calls rather than assumed from a
/// convention. <c>/hubs/...</c> is common, not universal, and a proxy route for a path the app does
/// not serve is as wrong as a missing one — it only fails less visibly.
/// </remarks>
public static partial class RealtimeEndpoints
{
    public static IReadOnlyList<string> Read(string? programCs)
    {
        if (string.IsNullOrWhiteSpace(programCs))
        {
            return [];
        }

        return MapHubRegex()
            .Matches(programCs)
            .Select(match => "/" + match.Groups["path"].Value.Trim().Trim('/'))
            .Where(path => path.Length > 1)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    [GeneratedRegex("""MapHub<[^>]+>\(\s*"(?<path>[^"]+)"\s*""")]
    private static partial Regex MapHubRegex();
}
