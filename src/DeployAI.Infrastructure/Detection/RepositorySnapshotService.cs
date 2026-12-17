using DeployAI.Core.Detection;
using DeployAI.Core.Exceptions;
using DeployAI.Infrastructure.GitHub;

namespace DeployAI.Infrastructure.Detection;

/// <summary>
/// Takes a <see cref="RepositorySnapshot"/> from GitHub: pin the ref to a commit SHA, list the whole
/// tree in one call, then read every manifest in GraphQL batches — strategy C of
/// docs/research/detection-and-root-resolution.md §5.2, three requests for a typical monorepo where a
/// contents-API walk cost hundreds (doc 14 DD-1, DD-2).
/// </summary>
/// <remarks>
/// <para>
/// Every read is at the pinned SHA. Scans used to read a branch name file by file, so a push landing
/// mid-scan could produce an answer built from two commits.
/// </para>
/// <para>
/// What the snapshot could not see is recorded on it, never thrown and never dropped: a truncated
/// listing, a submodule, a file too large or failed to read. A scan that found nothing and a scan that
/// could not look must stay distinguishable (fixtures 32 and 33), which
/// <see cref="RepositorySnapshot.Lookup"/> relies on. Only failures about the token or the repository
/// as a whole — a rate limit, an expired token, an unknown ref — throw.
/// </para>
/// <para>No cache here; plan item 1.7 decorates this with one keyed by (repository, SHA).</para>
/// </remarks>
public sealed class RepositorySnapshotService : IRepositorySnapshotSource
{
    internal const string SubmoduleDetail = "a Git submodule DeployAt cannot read";

    /// <summary>Top-level directories the truncation fallback does not list: never the app, and the likeliest cause of the truncation.</summary>
    private static readonly HashSet<string> UnlistedTopLevelDirectories = new(StringComparer.Ordinal) { "node_modules", ".git" };

    private readonly IGitHubTreeReader _reader;
    private readonly TimeProvider _timeProvider;

    public RepositorySnapshotService(IGitHubTreeReader reader, TimeProvider? timeProvider = null)
    {
        _reader = reader;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<RepositorySnapshot> GetAsync(RepositorySnapshotRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var (token, owner, repo, gitRef) = (request.AccessToken, request.Owner, request.Repo, request.GitRef);

        // The reader answers a full SHA without a request; anything else costs one commits call.
        var requests = IsFullSha(gitRef) ? 0 : 1;
        var sha = await _reader.ResolveCommitShaAsync(token, owner, repo, gitRef, ct)
            ?? throw new DeployAIException(GitHubErrorCodes.RefNotFound, $"We couldn't find '{gitRef}' in {owner}/{repo}.");

        var unreadable = new List<UnreadablePath>();
        var listing = await _reader.GetTreeAsync(token, owner, repo, sha, recursive: true, ct);
        requests++;

        List<PathEntry> entries;
        if (!listing.Truncated)
        {
            entries = MapEntries(listing.Entries, RepositoryPath.Root, unreadable);
        }
        else
        {
            var (fallbackEntries, fallbackRequests) = await ListPerTopLevelDirectoryAsync(token, owner, repo, sha, unreadable, ct);
            entries = fallbackEntries;
            requests += fallbackRequests;
        }

        var tree = new PathIndex(entries);
        var selection = ManifestSelector.Select(tree);
        unreadable.AddRange(selection.NotRead);

        var files = new Dictionary<string, SnapshotFile>(StringComparer.Ordinal);
        if (selection.Paths.Count > 0)
        {
            var selected = selection.Paths.ToHashSet(StringComparer.Ordinal);
            var listedSizes = tree.Files.Where(e => selected.Contains(e.Path)).ToDictionary(e => e.Path, e => e.Size, StringComparer.Ordinal);
            var batch = await _reader.ReadTextFilesAsync(token, owner, repo, sha, selection.Paths, ct);
            requests += batch.Requests;
            foreach (var read in batch.Files)
            {
                var path = RepositoryPath.Normalize(read.Path) ?? read.Path;
                switch (read.Outcome)
                {
                    case GitHubBlobReadOutcome.Read:
                        var text = read.Text ?? string.Empty;
                        var size = read.ByteSize ?? listedSizes.GetValueOrDefault(path)
                            ?? System.Text.Encoding.UTF8.GetByteCount(text);
                        files[path] = new SnapshotFile(path, text, size);
                        break;
                    case GitHubBlobReadOutcome.Binary:
                        unreadable.Add(new UnreadablePath(path, UnreadableReason.Binary));
                        break;
                    case GitHubBlobReadOutcome.TooLarge:
                        unreadable.Add(new UnreadablePath(path, UnreadableReason.TooLarge,
                            read.ByteSize is { } bytes ? $"{bytes} bytes; GitHub would not return all of it." : null));
                        break;
                    case GitHubBlobReadOutcome.Missing:
                        // The listing at this same SHA says the file exists, so "nothing there" is
                        // the read going wrong, not an absence a detector may act on.
                        unreadable.Add(new UnreadablePath(path, UnreadableReason.ReadFailed,
                            read.Error ?? "The tree lists this file, but GitHub returned nothing for it at this commit."));
                        break;
                    default:
                        unreadable.Add(new UnreadablePath(path, UnreadableReason.ReadFailed, read.Error));
                        break;
                }
            }
        }

        return new RepositorySnapshot
        {
            Owner = owner,
            Repo = repo,
            RequestedRef = gitRef,
            CommitSha = sha,
            Tree = tree,
            Files = files,
            // Whenever the first listing was cut short, however well the fallback did: the pipeline
            // turns this into an inconclusive result, never "no app found" (fixture 32).
            Truncated = listing.Truncated,
            Unreadable = unreadable,
            RequestsSpent = requests,
            TakenAt = _timeProvider.GetUtcNow(),
        };
    }

    /// <summary>
    /// GitHub truncates a recursive listing past 100,000 entries or 7 MB — usually a committed
    /// <c>node_modules</c> or a data directory. List the root alone, then each top-level directory
    /// recursively, so one oversized directory costs only itself rather than the whole listing.
    /// </summary>
    private async Task<(List<PathEntry> Entries, int Requests)> ListPerTopLevelDirectoryAsync(
        string token, string owner, string repo, string sha, List<UnreadablePath> unreadable, CancellationToken ct)
    {
        var requests = 0;
        var root = await _reader.GetTreeAsync(token, owner, repo, sha, recursive: false, ct);
        requests++;
        if (root.Truncated)
        {
            unreadable.Add(new UnreadablePath(RepositoryPath.Root, UnreadableReason.TreeTruncated,
                "The repository's top level has more entries than GitHub lists at once."));
        }

        var entries = MapEntries(root.Entries, RepositoryPath.Root, unreadable);
        foreach (var directory in root.Entries.Where(e => e.Type == GitHubTreeEntryType.Tree))
        {
            var directoryPath = RepositoryPath.Normalize(directory.Path);
            if (string.IsNullOrEmpty(directoryPath))
                continue;

            if (UnlistedTopLevelDirectories.Contains(directoryPath))
            {
                // Not listed, so not known to be empty: a lookup under it must answer Unreadable.
                unreadable.Add(new UnreadablePath(directoryPath, UnreadableReason.TreeTruncated,
                    "Not listed: the repository is too large to list at once, and this directory is never the app."));
                continue;
            }

            var subtree = await _reader.GetTreeAsync(token, owner, repo, directory.Sha, recursive: true, ct);
            requests++;
            entries.AddRange(MapEntries(subtree.Entries, directoryPath, unreadable));
            if (subtree.Truncated)
            {
                unreadable.Add(new UnreadablePath(directoryPath, UnreadableReason.TreeTruncated,
                    "This directory has more entries than GitHub lists at once; only part of it was listed."));
            }
        }

        return (entries, requests);
    }

    /// <summary>Maps a listing below <paramref name="prefix"/>, recording each submodule as unreadable.</summary>
    private static List<PathEntry> MapEntries(IEnumerable<GitHubTreeListingEntry> listing, string prefix, List<UnreadablePath> unreadable)
    {
        var entries = new List<PathEntry>();
        foreach (var entry in listing)
        {
            var path = RepositoryPath.Combine(prefix, entry.Path);
            if (string.IsNullOrEmpty(path))
                continue;

            switch (entry.Type)
            {
                case GitHubTreeEntryType.Blob:
                    entries.Add(new PathEntry(path, PathEntryKind.File, entry.Size, string.IsNullOrEmpty(entry.Sha) ? null : entry.Sha));
                    break;
                case GitHubTreeEntryType.Tree:
                    entries.Add(new PathEntry(path, PathEntryKind.Directory));
                    break;
                case GitHubTreeEntryType.Commit:
                    // Fixture 33: a submodule's contents live in another repository. Listed as what it
                    // is, so "no package.json under apps/web" is never mistaken for an empty directory.
                    entries.Add(new PathEntry(path, PathEntryKind.Submodule));
                    unreadable.Add(new UnreadablePath(path, UnreadableReason.Submodule, SubmoduleDetail));
                    break;
            }
        }

        return entries;
    }

    private static bool IsFullSha(string gitRef) =>
        gitRef.Length == 40 && gitRef.All(char.IsAsciiHexDigit);
}
