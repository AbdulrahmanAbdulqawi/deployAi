namespace DeployAI.Infrastructure.GitHub;

/// <summary>
/// Where an app lives inside a repository, as detection decided it: the bound unit's app root and
/// build context (<c>BoundUnitLayoutSource.LayoutFor</c>), or <see cref="Unread"/> when detection bound
/// no unit. Nothing derives one by listing directories any more (plan item 1.45).
/// </summary>
/// <param name="BuildRoot">The directory the caller was told to look in — the Docker build context.</param>
/// <param name="ProjectDirectory">Where the app's own files are. Equals <paramref name="BuildRoot"/>
/// for a single-project repo; deeper for a modular solution.</param>
/// <param name="EntryProjectPath">The manifest that identified the app — a web csproj, a package.json
/// with a start script, and so on. Null when nothing identified it.</param>
/// <param name="SearchPath">Directories to look in, nearest first. Reading through this is what makes
/// a monorepo visible without a repository crawl.</param>
/// <param name="DirectoriesRead">Every directory actually read. The difference between "this app
/// declares no configuration" and "I could not see the app" lives here.</param>
public sealed record RepositoryLayout(
    string BuildRoot,
    string ProjectDirectory,
    string? EntryProjectPath,
    IReadOnlyList<string> SearchPath,
    IReadOnlyList<string> DirectoriesRead)
{
    /// <summary>
    /// True when nothing could be listed at all. A caller must never treat this the same as an
    /// empty-but-trustworthy result: it means the scan was blind, not that the repo is bare.
    /// </summary>
    public bool IsInconclusive => DirectoriesRead.Count == 0;

    /// <summary>
    /// A layout nobody read: <paramref name="configuredDirectory"/> is where the target says the app
    /// is, and nothing was listed there, so <see cref="IsInconclusive"/> is true and every reader
    /// reports "could not look" rather than "found nothing".
    /// </summary>
    /// <remarks>
    /// What a deploy-time reader gets when detection bound no unit to its target (plan item 1.41).
    /// A one-level directory descent used to answer instead, and a descent that missed the app came
    /// back as a confident "no requirement".
    /// </remarks>
    /// <param name="configuredDirectory">The target's configured directory; null or blank is the
    /// repository root.</param>
    /// <param name="reason">Why nothing was read, kept as <see cref="UnreadReason"/>; required, so an
    /// unread layout is never made without one.</param>
    public static RepositoryLayout Unread(string? configuredDirectory, string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        var directory = configuredDirectory?.Trim().Trim('/') ?? string.Empty;
        return new RepositoryLayout(directory, directory, null, [directory], []) { UnreadReason = reason };
    }

    /// <summary>For a layout made by <see cref="Unread"/>, why nothing was read; null otherwise.</summary>
    public string? UnreadReason { get; init; }
}

/// <summary>A file found through a layout, with the path it was actually found at.</summary>
public sealed record RepositoryFile(string Path, string Content);

/// <summary>
/// Reads named files along a layout's search path. It answers "what does this file say", never
/// "where is the app": the layout it reads through is detection's answer.
/// </summary>
public interface IRepositoryReader
{
    /// <summary>The nearest file with this name along the layout's search path, or null.</summary>
    Task<RepositoryFile?> FindAsync(
        string token, string owner, string repo, string? branch,
        RepositoryLayout layout, string fileName, CancellationToken cancellationToken);

    /// <summary>Every file along the search path whose name ends with this suffix.</summary>
    Task<IReadOnlyList<RepositoryFile>> FindAllBySuffixAsync(
        string token, string owner, string repo, string? branch,
        RepositoryLayout layout, string suffix, CancellationToken cancellationToken);
}

/// <summary>
/// <see cref="IRepositoryReader"/> over the GitHub contents API.
/// </summary>
/// <remarks>
/// This was the reading half of the layout resolver, which also answered where an app lives by
/// listing the configured directory and one level below it. Seven scanners had each assumed a layout,
/// and a wrong assumption returned nothing rather than an error — indistinguishable from "this repo
/// has no such file"; the resolver replaced those guesses with one, and detection (plan items 1.39,
/// 1.41, 1.43) replaced the resolver's, whose one-level descent could not see an API two levels down.
/// The resolving half is gone (plan item 1.45). What remains reads files at paths a layout already
/// names: nearest first, so a file present beside the app and at the root resolves to the app's copy.
/// </remarks>
public sealed class RepositoryFileReader : IRepositoryReader
{
    private readonly IGitHubService _gitHub;

    public RepositoryFileReader(IGitHubService gitHub)
    {
        _gitHub = gitHub;
    }

    public async Task<RepositoryFile?> FindAsync(
        string token, string owner, string repo, string? branch,
        RepositoryLayout layout, string fileName, CancellationToken cancellationToken)
    {
        foreach (var directory in layout.SearchPath)
        {
            var path = Join(directory, fileName);
            var content = await _gitHub.GetFileContentAsync(token, owner, repo, path, branch, cancellationToken);
            if (!string.IsNullOrWhiteSpace(content))
            {
                return new RepositoryFile(path, content);
            }
        }

        return null;
    }

    /// <remarks>
    /// The one directory listing left outside the snapshot, allowlisted in
    /// <c>LayoutAnswerArchitectureTests</c>: a <c>.csproj</c> name is not knowable up front, so the
    /// storage scan's dependency manifests are found by listing the directories the layout already
    /// names. It decides nothing about where the app is.
    /// </remarks>
    public async Task<IReadOnlyList<RepositoryFile>> FindAllBySuffixAsync(
        string token, string owner, string repo, string? branch,
        RepositoryLayout layout, string suffix, CancellationToken cancellationToken)
    {
        var found = new List<RepositoryFile>();

        foreach (var directory in layout.SearchPath)
        {
            IReadOnlyList<GitHubContentItem> contents;
            try
            {
                // Null, not just empty: a listing for a path that does not exist comes back without
                // a collection, and dereferencing it turns a missing directory into a crash.
                contents = await _gitHub.ListAllContentsAsync(token, owner, repo, directory, branch, cancellationToken)
                    ?? [];
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                continue;
            }

            foreach (var item in contents.Where(i =>
                         !IsDirectory(i) && i.Name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)))
            {
                var content = await _gitHub.GetFileContentAsync(token, owner, repo, item.Path, branch, cancellationToken);
                if (!string.IsNullOrWhiteSpace(content))
                {
                    found.Add(new RepositoryFile(item.Path, content));
                }
            }
        }

        return found;
    }

    private static bool IsDirectory(GitHubContentItem item) =>
        string.Equals(item.Type, "dir", StringComparison.OrdinalIgnoreCase);

    private static string Join(string directory, string file) =>
        string.IsNullOrEmpty(directory) ? file : $"{directory}/{file}";
}
