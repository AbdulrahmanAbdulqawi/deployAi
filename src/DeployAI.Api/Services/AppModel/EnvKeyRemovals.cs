using System.Globalization;
using DeployAI.Core.AppSpec;

namespace DeployAI.Api.Services.AppModel;

/// <summary>
/// Which env keys on one app a deploy proposes for removal (plan item 3.24, doc 14 DD-7). Pure: the writer
/// hands it what was bound, what was written and what Coolify holds, and it decides nothing it was not shown.
/// </summary>
/// <remarks>
/// Before this, a key DeployAt stopped binding was named in the deploy log and left on the app for good. The
/// costly case is the expanded origin list: the resolver writes a <c>PUBLIC_ORIGINS</c> reference on an
/// <c>__0</c> key as <c>__0..__{n-1}</c>, and when the list shrank the extra keys stayed and kept allowing an
/// origin the user had dropped.
/// </remarks>
public static class EnvKeyRemovals
{
    /// <summary>The reason for a key DeployAt bound earlier and no longer binds.</summary>
    public const string DroppedReason = "DeployAt set this from references before and no longer does";

    /// <summary>The reason for an expanded origin key beyond the count written this run.</summary>
    public static string LeftOverReason(int written, string prefix) =>
        $"DeployAt now writes {written} allowed origin(s) under {prefix}__*; this one is left over";

    /// <summary>
    /// The removal candidates for one target. A key is a candidate only while it is on the app, was not
    /// written this run, is not bound now and is not one the user set (a user-set key is never proposed),
    /// and it was bound before, or it is an indexed sibling left over from an origin list that shrank, or it
    /// already has a row in this scope (<paramref name="carriedSubjects"/>) — the bindings forget a dropped
    /// key after one deploy, and without the row it would be withdrawn on the next.
    /// </summary>
    public static IReadOnlyList<RemovalCandidate> Candidates(
        Guid targetId,
        Guid? serviceId,
        IReadOnlyCollection<string> previouslyBound,
        IReadOnlyCollection<string> boundNow,
        IReadOnlyCollection<string> writtenNow,
        IReadOnlyCollection<string> liveKeys,
        IReadOnlyCollection<string> userSetKeys,
        IReadOnlyCollection<string> carriedSubjects)
    {
        var previous = previouslyBound.ToHashSet(StringComparer.Ordinal);
        var bound = boundNow.ToHashSet(StringComparer.Ordinal);
        var written = writtenNow.ToHashSet(StringComparer.Ordinal);
        var userSet = userSetKeys.ToHashSet(StringComparer.Ordinal);
        var carried = carriedSubjects.ToHashSet(StringComparer.Ordinal);

        var candidates = new List<RemovalCandidate>();
        foreach (var key in liveKeys.Distinct(StringComparer.Ordinal).OrderBy(k => k, StringComparer.Ordinal))
        {
            if (written.Contains(key) || bound.Contains(key) || userSet.Contains(key))
            {
                continue;
            }

            var reason = LeftOver(key, previous, bound, written) ?? (previous.Contains(key) || carried.Contains(key) ? DroppedReason : null);
            if (reason is not null)
            {
                candidates.Add(new RemovalCandidate(RemovalKind.EnvKey, targetId, serviceId, key, reason));
            }
        }

        return candidates;
    }

    /// <summary>
    /// The reason <paramref name="key"/> is an indexed sibling <c>{prefix}__{k}</c> left over, or null. Its
    /// <c>{prefix}__0</c> must be bound now or have been bound before. When it is bound now but nothing under
    /// the prefix was written (the origins could not be resolved this run), the count is unknown, so no
    /// sibling is called left over: "could not look" is not "fewer origins".
    /// </summary>
    private static string? LeftOver(string key, HashSet<string> previous, HashSet<string> bound, HashSet<string> written)
    {
        if (!TrySplitIndexed(key, out var prefix, out var index))
        {
            return null;
        }

        var head = $"{prefix}__0";
        var boundNow = bound.Contains(head);
        if (!boundNow && !previous.Contains(head))
        {
            return null;
        }

        var writtenIndexes = written
            .Select(w => TrySplitIndexed(w, out var p, out var i) && p == prefix ? i : -1)
            .Where(i => i >= 0)
            .ToList();
        if (boundNow && writtenIndexes.Count == 0)
        {
            return null;
        }

        // Nothing written and nothing bound: the whole expansion was dropped, so every sibling was set from
        // references before and no longer is.
        if (writtenIndexes.Count == 0)
        {
            return DroppedReason;
        }

        return index > writtenIndexes.Max() ? LeftOverReason(writtenIndexes.Count, prefix) : null;
    }

    /// <summary>Splits <c>{prefix}__{k}</c>, k a non-negative integer written in plain digits.</summary>
    private static bool TrySplitIndexed(string key, out string prefix, out int index)
    {
        prefix = string.Empty;
        index = -1;
        var separator = key.LastIndexOf("__", StringComparison.Ordinal);
        if (separator <= 0)
        {
            return false;
        }

        var suffix = key[(separator + 2)..];
        // The resolver writes __0, __1, ...; "01" is not one of its keys.
        if (suffix.Length == 0 || !suffix.All(char.IsAsciiDigit) || (suffix.Length > 1 && suffix[0] == '0')
            || !int.TryParse(suffix, NumberStyles.None, CultureInfo.InvariantCulture, out index))
        {
            index = -1;
            return false;
        }

        prefix = key[..separator];
        return true;
    }
}
