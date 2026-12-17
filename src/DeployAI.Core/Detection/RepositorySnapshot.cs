namespace DeployAI.Core.Detection;

/// <summary>A path the snapshot knows it could not list or read.</summary>
/// <param name="Path">Repo-relative, in <see cref="RepositoryPath"/> form. The root is <c>""</c>.</param>
/// <param name="Reason">Why it could not be read.</param>
/// <param name="Detail">Anything the source said, for the log.</param>
public sealed record UnreadablePath(string Path, UnreadableReason Reason, string? Detail = null);

/// <summary>A file whose text the snapshot read.</summary>
/// <param name="Path">Repo-relative, in <see cref="RepositoryPath"/> form.</param>
/// <param name="Text">The file's text.</param>
/// <param name="Size">Size in bytes.</param>
public sealed record SnapshotFile(string Path, string Text, long Size);

/// <summary>
/// A repository's tree and the manifests detection needs, read once at one commit (DD-1, DD-2).
/// Everything in detection reads the repository through this, never through GitHub directly.
/// </summary>
/// <remarks>
/// Paths follow the <see cref="RepositoryPath"/> contract. The snapshot records what it could not
/// see as carefully as what it saw: <see cref="Lookup"/> is the "found nothing vs could not look"
/// rule made structural, so a detector cannot turn a truncated listing into a confident "no
/// Dockerfile".
/// </remarks>
public sealed record RepositorySnapshot
{
    /// <summary>Repository owner.</summary>
    public required string Owner { get; init; }

    /// <summary>Repository name.</summary>
    public required string Repo { get; init; }

    /// <summary>The ref the caller asked for (branch, tag or SHA), before resolution.</summary>
    public string? RequestedRef { get; init; }

    /// <summary>The full commit SHA every read was made at.</summary>
    public required string CommitSha { get; init; }

    /// <summary>The tree listing.</summary>
    public required PathIndex Tree { get; init; }

    /// <summary>The files that were read, keyed by path.</summary>
    public required IReadOnlyDictionary<string, SnapshotFile> Files { get; init; }

    /// <summary>Whether the tree listing was cut short anywhere.</summary>
    public bool Truncated { get; init; }

    /// <summary>Every path the snapshot could not list or read, and why.</summary>
    public required IReadOnlyList<UnreadablePath> Unreadable { get; init; }

    /// <summary>How many requests to the source taking the snapshot cost.</summary>
    public int RequestsSpent { get; init; }

    /// <summary>When the snapshot was taken.</summary>
    public DateTimeOffset TakenAt { get; init; }

    /// <summary>
    /// What the snapshot knows about <paramref name="path"/>. A path missing from the index is
    /// <see cref="PathState.Absent"/> only when no truncated subtree or submodule covers it; otherwise
    /// it is <see cref="PathState.Unreadable"/>. A listed file the snapshot could not read is
    /// <see cref="PathState.Unreadable"/>, not <see cref="PathState.FileNotRead"/>.
    /// </summary>
    /// <remarks>
    /// A path under a submodule the tree lists is unreadable even without a matching
    /// <see cref="Unreadable"/> entry, and a snapshot marked <see cref="Truncated"/> that does not say
    /// where is treated as truncated everywhere: in both cases the listing cannot vouch for absence.
    /// A path that would leave the repository is <see cref="PathState.Absent"/>.
    /// </remarks>
    public PathState Lookup(string path)
    {
        var normalized = RepositoryPath.Normalize(path);
        if (normalized is null)
            return PathState.Absent;

        if (Unreadable.Any(u => string.Equals(RepositoryPath.Normalize(u.Path), normalized, StringComparison.Ordinal)))
            return PathState.Unreadable;

        switch (Tree.KindOf(normalized))
        {
            case PathEntryKind.Directory:
                return PathState.Directory;
            case PathEntryKind.Submodule:
                return PathState.Unreadable;
            case PathEntryKind.File:
                return Files.ContainsKey(normalized) ? PathState.FileRead : PathState.FileNotRead;
        }

        return IsCoveredByAnIncompleteListing(normalized) ? PathState.Unreadable : PathState.Absent;
    }

    /// <summary>The text of <paramref name="path"/> when the snapshot read it.</summary>
    public bool TryReadText(string path, out string text)
    {
        var normalized = RepositoryPath.Normalize(path);
        if (normalized is not null && Files.TryGetValue(normalized, out var file))
        {
            text = file.Text;
            return true;
        }

        text = string.Empty;
        return false;
    }

    private bool IsCoveredByAnIncompleteListing(string path)
    {
        var truncatedSomewhere = false;
        foreach (var u in Unreadable)
        {
            if (u.Reason == UnreadableReason.TreeTruncated)
                truncatedSomewhere = true;
            else if (u.Reason != UnreadableReason.Submodule)
                continue;
            if (RepositoryPath.IsUnder(path, u.Path))
                return true;
        }

        if (Truncated && !truncatedSomewhere)
            return true;

        for (var parent = RepositoryPath.Parent(path); !string.IsNullOrEmpty(parent); parent = RepositoryPath.Parent(parent))
        {
            if (Tree.KindOf(parent) == PathEntryKind.Submodule)
                return true;
        }

        return false;
    }
}
