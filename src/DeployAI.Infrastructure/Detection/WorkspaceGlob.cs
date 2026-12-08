using DeployAI.Core.Detection;

namespace DeployAI.Infrastructure.Detection;

/// <summary>
/// Expands workspace member globs (<c>apps/*</c>, <c>packages/**</c>, <c>!packages/legacy</c>, a
/// literal <c>apps/web</c>) against directories already in the tree index — research §4.1's
/// algorithm: match every pattern against every candidate, then remove what any negation matches.
/// </summary>
/// <remarks>
/// Two platform behaviours this deliberately does not copy: Vercel expands each pattern on its own,
/// so a <c>!</c> negation has nothing to subtract from (fixture 24), and caps depth, so
/// <c>code/platform/apps/web</c> is never reached (fixture 29). Matching is per path segment and
/// case-sensitive, as git paths are: <c>*</c> and <c>?</c> never cross a <c>/</c>, and <c>**</c> spans
/// zero or more whole segments. Braces and character classes are not supported; no workspace
/// fixture uses them.
/// </remarks>
internal static class WorkspaceGlob
{
    /// <summary>
    /// Directory names a member is never found under. <c>node_modules</c> holds installed copies of
    /// packages, every one with a <c>package.json</c>; the rest are build output and vendored trees.
    /// </summary>
    internal static readonly IReadOnlySet<string> ExcludedSegments =
        new HashSet<string>(StringComparer.Ordinal) { "node_modules", ".git", "bin", "obj", "dist", "vendor" };

    /// <summary>Whether <paramref name="path"/> has a segment in <see cref="ExcludedSegments"/>.</summary>
    internal static bool IsExcluded(string path) =>
        path.Split('/', StringSplitOptions.RemoveEmptyEntries).Any(ExcludedSegments.Contains);

    /// <summary>Whether <paramref name="relativePath"/> matches <paramref name="pattern"/> (no <c>!</c>).</summary>
    public static bool IsMatch(string pattern, string relativePath)
    {
        var p = NormalizePattern(pattern);
        var path = RepositoryPath.Normalize(relativePath);
        if (p is null || path is null)
            return false;

        var patternSegments = Segments(p);
        var pathSegments = Segments(path);
        return MatchSegments(patternSegments, 0, pathSegments, 0, new Dictionary<(int, int), bool>());
    }

    /// <summary>
    /// The candidate directories (repo-relative) that are members of the workspace at
    /// <paramref name="workspaceRoot"/> under <paramref name="patterns"/>, which are relative to it.
    /// Never the workspace root itself, never a path under <c>node_modules</c> or another excluded
    /// directory. Ordinal-sorted, distinct.
    /// </summary>
    public static IReadOnlyList<string> Expand(
        string workspaceRoot,
        IEnumerable<string> patterns,
        IEnumerable<string> candidateDirectories)
    {
        var root = RepositoryPath.Normalize(workspaceRoot) ?? RepositoryPath.Root;
        var includes = new List<string>();
        var excludes = new List<string>();
        foreach (var raw in patterns)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;
            var trimmed = raw.Trim();
            var negated = trimmed.StartsWith('!');
            var normalized = NormalizePattern(negated ? trimmed[1..] : trimmed);
            if (normalized is null)
                continue;
            (negated ? excludes : includes).Add(normalized);
        }

        var members = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var candidate in candidateDirectories)
        {
            var dir = RepositoryPath.Normalize(candidate);
            if (dir is null || dir == root || !RepositoryPath.IsUnder(dir, root))
                continue;

            var relative = root.Length == 0 ? dir : dir[(root.Length + 1)..];
            if (IsExcluded(relative))
                continue;
            if (includes.Any(p => IsMatch(p, relative)) && !excludes.Any(p => IsMatch(p, relative)))
                members.Add(dir);
        }

        return members.ToList();
    }

    /// <summary>
    /// Whether <paramref name="patterns"/> list the workspace root itself (<c>.</c>, or a <c>**</c> that
    /// matches zero segments) as a member. <see cref="Expand"/> never returns the root, so this is how
    /// a caller learns the root is one of its own packages rather than only the place they are gathered.
    /// </summary>
    public static bool IncludesRoot(IEnumerable<string> patterns)
    {
        var included = false;
        foreach (var raw in patterns)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;
            var trimmed = raw.Trim();
            var negated = trimmed.StartsWith('!');
            var normalized = NormalizePattern(negated ? trimmed[1..] : trimmed);
            if (normalized is null || !IsMatch(normalized, RepositoryPath.Root))
                continue;
            if (negated)
                return false;
            included = true;
        }

        return included;
    }

    /// <summary>
    /// A pattern in path form: <c>./</c>, a leading <c>/</c> and a trailing <c>/</c> dropped. Null when
    /// it would leave the workspace (<c>..</c>).
    /// </summary>
    private static string? NormalizePattern(string pattern) => RepositoryPath.Normalize(pattern);

    private static string[] Segments(string path) =>
        path.Length == 0 ? [] : path.Split('/');

    private static bool MatchSegments(string[] pattern, int pi, string[] path, int si, Dictionary<(int, int), bool> memo)
    {
        if (memo.TryGetValue((pi, si), out var known))
            return known;

        bool result;
        if (pi == pattern.Length)
            result = si == path.Length;
        else if (pattern[pi] == "**")
            // Zero segments, or consume one and stay on "**".
            result = MatchSegments(pattern, pi + 1, path, si, memo)
                     || (si < path.Length && MatchSegments(pattern, pi, path, si + 1, memo));
        else
            result = si < path.Length
                     && MatchSegment(pattern[pi], path[si])
                     && MatchSegments(pattern, pi + 1, path, si + 1, memo);

        memo[(pi, si)] = result;
        return result;
    }

    /// <summary>One segment: <c>*</c> is any run of characters, <c>?</c> exactly one; the rest literal.</summary>
    private static bool MatchSegment(string pattern, string segment)
    {
        int p = 0, s = 0, starP = -1, starS = 0;
        while (s < segment.Length)
        {
            if (p < pattern.Length && (pattern[p] == '?' || pattern[p] == segment[s]) && pattern[p] != '*')
            {
                p++;
                s++;
            }
            else if (p < pattern.Length && pattern[p] == '*')
            {
                starP = p++;
                starS = s;
            }
            else if (starP >= 0)
            {
                p = starP + 1;
                s = ++starS;
            }
            else
            {
                return false;
            }
        }

        while (p < pattern.Length && pattern[p] == '*')
            p++;
        return p == pattern.Length;
    }
}
