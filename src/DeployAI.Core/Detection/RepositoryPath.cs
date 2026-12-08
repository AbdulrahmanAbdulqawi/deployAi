namespace DeployAI.Core.Detection;

/// <summary>
/// The one path form detection speaks.
/// </summary>
/// <remarks>
/// <para>
/// <b>Contract:</b> every path anywhere in a <see cref="DetectionResult"/> or a
/// <see cref="RepositorySnapshot"/> is repo-relative in the form <see cref="Normalize"/> returns:
/// <c>/</c> separators, no leading <c>./</c> or <c>/</c>, no trailing <c>/</c>, and the empty string
/// for the repository root. An output directory is a path from the root like every other one — a Vite
/// app at <c>web/</c> builds to <c>web/dist</c>, never <c>dist/web</c>. That inversion is D17 in
/// <c>docs/research/deployat-current-detection.md</c>: the classifier, the adapter and the provider
/// each spelled the same directory differently, and Coolify was sent <c>/dist/web</c>.
/// </para>
/// <para>
/// Consumers that need a provider's form (Coolify's leading-slash <c>/web</c>) convert at their own
/// boundary; nothing in detection carries that form.
/// </para>
/// </remarks>
public static class RepositoryPath
{
    /// <summary>The repository root.</summary>
    public const string Root = "";

    /// <summary>
    /// <paramref name="path"/> in the contract form, treating <c>\</c> as <c>/</c> and dropping empty
    /// and <c>.</c> segments. <c>null</c> or blank is the root. Returns <c>null</c> for a path with a
    /// <c>..</c> segment: it may leave the repository, and no detector has a reason to write one.
    /// </summary>
    public static string? Normalize(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return Root;

        var segments = path.Trim().Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        var kept = new List<string>(segments.Length);
        foreach (var segment in segments)
        {
            if (segment == "..")
                return null;
            if (segment != ".")
                kept.Add(segment);
        }

        return string.Join('/', kept);
    }

    /// <summary>
    /// The directory containing <paramref name="path"/>: the root for a top-level path, <c>null</c>
    /// for the root itself or a path that does not normalise.
    /// </summary>
    public static string? Parent(string? path)
    {
        var normalized = Normalize(path);
        if (string.IsNullOrEmpty(normalized))
            return null;

        var slash = normalized.LastIndexOf('/');
        return slash < 0 ? Root : normalized[..slash];
    }

    /// <summary>
    /// <paramref name="relative"/> resolved below <paramref name="directory"/>. A leading <c>/</c> on
    /// <paramref name="relative"/> does not make it absolute; it is still read below the directory.
    /// Returns <c>null</c> when either side has a <c>..</c> segment.
    /// </summary>
    public static string? Combine(string? directory, string? relative)
    {
        var dir = Normalize(directory);
        var rel = Normalize(relative);
        if (dir is null || rel is null)
            return null;
        if (dir.Length == 0)
            return rel;
        return rel.Length == 0 ? dir : dir + "/" + rel;
    }

    /// <summary>
    /// Whether <paramref name="path"/> is <paramref name="directory"/> or lies inside it. Every path is
    /// under the root. Segment-aware: <c>webapp</c> is not under <c>web</c>.
    /// </summary>
    public static bool IsUnder(string? path, string? directory)
    {
        var p = Normalize(path);
        var dir = Normalize(directory);
        if (p is null || dir is null)
            return false;
        if (dir.Length == 0)
            return true;
        return p.Length == dir.Length
            ? string.Equals(p, dir, StringComparison.Ordinal)
            : p.Length > dir.Length && p[dir.Length] == '/' && p.StartsWith(dir, StringComparison.Ordinal);
    }

    /// <summary>
    /// <paramref name="path"/> as seen from <paramref name="directory"/>: the empty string when they are
    /// the same, <c>null</c> when <paramref name="path"/> is not under <paramref name="directory"/> or
    /// either side does not normalise. Never produces a <c>..</c> segment.
    /// </summary>
    public static string? RelativeTo(string? path, string? directory)
    {
        var p = Normalize(path);
        var dir = Normalize(directory);
        if (p is null || dir is null || !IsUnder(p, dir))
            return null;
        return dir.Length == 0 ? p : p.Length == dir.Length ? Root : p[(dir.Length + 1)..];
    }

    /// <summary>The last segment of <paramref name="path"/>; the empty string for the root.</summary>
    public static string FileName(string path)
    {
        var normalized = Normalize(path) ?? string.Empty;
        var slash = normalized.LastIndexOf('/');
        return slash < 0 ? normalized : normalized[(slash + 1)..];
    }
}
