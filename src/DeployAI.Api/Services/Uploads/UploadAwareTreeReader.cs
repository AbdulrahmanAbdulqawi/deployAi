using System.Text;
using DeployAI.Core.Exceptions;
using DeployAI.Core.Uploads;
using DeployAI.Infrastructure.GitHub;
using DeployAI.Infrastructure.Uploads;

namespace DeployAI.Api.Services.Uploads;

/// <summary>The snapshot reads detection is built from, for an uploaded project; GitHub's reader for the rest.</summary>
public sealed class UploadAwareTreeReader(GitHubTreeReader gitHub, UploadRepository uploads) : IGitHubTreeReader
{
    /// <summary>Above this a file is data, not a manifest; the same files GitHub would cut short.</summary>
    private const long MaxTextBytes = 1024 * 1024;

    private const int ParallelReads = 8;

    public async Task<string?> ResolveCommitShaAsync(string accessToken, string owner, string repo, string gitRef, CancellationToken cancellationToken) =>
        UploadRepositoryName.TryParse(owner, repo, out var id)
            ? (await uploads.ResolveAsync(id, gitRef, cancellationToken))?.Commit
            : await gitHub.ResolveCommitShaAsync(accessToken, owner, repo, gitRef, cancellationToken);

    public async Task<GitHubTreeListing> GetTreeAsync(
        string accessToken, string owner, string repo, string treeish, bool recursive, CancellationToken cancellationToken)
    {
        if (!UploadRepositoryName.TryParse(owner, repo, out var id))
        {
            return await gitHub.GetTreeAsync(accessToken, owner, repo, treeish, recursive, cancellationToken);
        }

        var version = await RequireAsync(id, treeish, cancellationToken);
        var entries = version.Files
            .Select(f => new GitHubTreeListingEntry(f.Path, f.Executable ? "100755" : "100644", GitHubTreeEntryType.Blob, f.Sha, f.Size))
            .Concat(Folders(version.Files).Select(d => new GitHubTreeListingEntry(d, "040000", GitHubTreeEntryType.Tree, string.Empty, null)))
            .Where(e => recursive || !e.Path.Contains('/'))
            .ToList();
        return new GitHubTreeListing(version.Tree, entries, Truncated: false);
    }

    public async Task<GitHubBlobBatch> ReadTextFilesAsync(
        string accessToken, string owner, string repo, string commitSha, IReadOnlyList<string> paths, CancellationToken cancellationToken)
    {
        if (!UploadRepositoryName.TryParse(owner, repo, out var id))
        {
            return await gitHub.ReadTextFilesAsync(accessToken, owner, repo, commitSha, paths, cancellationToken);
        }

        var version = await RequireAsync(id, commitSha, cancellationToken);
        var reads = new GitHubBlobRead[paths.Count];
        await Parallel.ForAsync(
            0, paths.Count,
            new ParallelOptions { MaxDegreeOfParallelism = ParallelReads, CancellationToken = cancellationToken },
            async (i, ct) => reads[i] = await ReadAsync(id, version, paths[i], ct));
        return new GitHubBlobBatch(reads, paths.Count);
    }

    private async Task<GitHubBlobRead> ReadAsync(Guid id, UploadVersion version, string path, CancellationToken cancellationToken)
    {
        if (version.Find(path) is not { } file)
        {
            return new GitHubBlobRead(path, null, null, GitHubBlobReadOutcome.Missing, null);
        }

        if (file.Size > MaxTextBytes)
        {
            return new GitHubBlobRead(path, null, file.Size, GitHubBlobReadOutcome.TooLarge, null);
        }

        try
        {
            var content = await uploads.ReadBlobAsync(id, version, file.Sha, cancellationToken);
            // Git's own test for a binary file: a NUL near the start.
            return content.AsSpan(0, Math.Min(content.Length, 8000)).Contains((byte)0)
                ? new GitHubBlobRead(path, null, file.Size, GitHubBlobReadOutcome.Binary, null)
                : new GitHubBlobRead(path, Encoding.UTF8.GetString(content), file.Size, GitHubBlobReadOutcome.Read, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Storage failing is "could not look", which must never read as "no such file".
            return new GitHubBlobRead(path, null, file.Size, GitHubBlobReadOutcome.Failed, "DeployAt's storage did not return this file.");
        }
    }

    private async Task<UploadVersion> RequireAsync(Guid id, string gitRef, CancellationToken cancellationToken) =>
        await uploads.ResolveAsync(id, gitRef, cancellationToken)
        ?? throw new DeployAIException(GitHubErrorCodes.TreeNotFound, "We couldn't find that version of the uploaded project.");

    private static HashSet<string> Folders(IReadOnlyList<UploadFile> files)
    {
        var folders = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            for (var slash = file.Path.LastIndexOf('/'); slash > 0 && folders.Add(file.Path[..slash]); slash = file.Path.LastIndexOf('/', slash - 1))
            {
            }
        }

        return folders;
    }
}
