using System.Text;

namespace DeployAI.Api.Services.AppModel;

/// <summary>
/// Names a new service. A service's name is what references resolve against (doc 14 §2.2), so it is
/// chosen once, when the service is made, and never changed by a later sync: renaming it would break
/// every reference written against the old name.
/// </summary>
public static class ServiceNaming
{
    /// <summary>The longest name the <c>services</c> table stores.</summary>
    public const int MaxLength = 63;

    /// <summary>The name a website target's service starts from.</summary>
    public const string Website = "web";

    /// <summary>The name a server target's service starts from.</summary>
    public const string Server = "api";

    /// <summary>The name a compose target's service starts from.</summary>
    public const string Compose = "app";

    /// <summary>
    /// <paramref name="baseName"/> when it is free; otherwise the slugged last segment of
    /// <paramref name="unitPath"/> (<c>apps/Admin Panel</c> → <c>admin-panel</c>); otherwise
    /// <c>base-2</c>, <c>base-3</c>, … Comparison with <paramref name="taken"/> is case-insensitive.
    /// </summary>
    public static string Suggest(string baseName, string? unitPath, IReadOnlySet<string> taken)
    {
        var slugBase = Slug(baseName);
        if (slugBase.Length == 0)
            slugBase = Compose;

        if (!IsTaken(slugBase, taken))
            return slugBase;

        var segment = LastSegment(unitPath);
        if (segment.Length > 0 && !IsTaken(segment, taken))
            return segment;

        for (var n = 2; ; n++)
        {
            var suffix = "-" + n;
            var candidate = slugBase[..Math.Min(slugBase.Length, MaxLength - suffix.Length)].TrimEnd('-') + suffix;
            if (!IsTaken(candidate, taken))
                return candidate;
        }
    }

    /// <summary>Lower-case letters, digits and single hyphens, at most <see cref="MaxLength"/> long.</summary>
    public static string Slug(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;

        var builder = new StringBuilder(value.Length);
        foreach (var c in value.Trim().ToLowerInvariant())
        {
            if (c is >= 'a' and <= 'z' or >= '0' and <= '9')
                builder.Append(c);
            else if (builder.Length > 0 && builder[^1] != '-')
                builder.Append('-');
        }

        var slug = builder.ToString().Trim('-');
        return slug.Length <= MaxLength ? slug : slug[..MaxLength].TrimEnd('-');
    }

    private static string LastSegment(string? unitPath)
    {
        if (string.IsNullOrWhiteSpace(unitPath))
            return string.Empty;

        var segments = unitPath.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segments.Length == 0 ? string.Empty : Slug(segments[^1]);
    }

    private static bool IsTaken(string candidate, IReadOnlySet<string> taken) =>
        taken.Contains(candidate) || taken.Any(t => string.Equals(t, candidate, StringComparison.OrdinalIgnoreCase));
}
