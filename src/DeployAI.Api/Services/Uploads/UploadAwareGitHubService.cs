using System.IO.Compression;
using System.Text;
using DeployAI.Core.Exceptions;
using DeployAI.Core.Uploads;
using DeployAI.Infrastructure.GitHub;
using DeployAI.Infrastructure.Uploads;

namespace DeployAI.Api.Services.Uploads;

/// <summary>
/// Answers for an uploaded project (<c>_uploads/&lt;id&gt;</c>) from DeployAt's storage and passes every
/// other repository to GitHub. This is the one place that knows the difference: detection, generated
/// files, fixes, divergence and commit pinning all read "a repository" and need no second code path.
/// </summary>
public sealed class UploadAwareGitHubService(GitHubService gitHub, UploadRepository uploads) : IGitHubService
{
    public string BuildAuthorizationUrl(string state) => gitHub.BuildAuthorizationUrl(state);

    public Task<string> ExchangeCodeForTokenAsync(string code, CancellationToken cancellationToken) =>
        gitHub.ExchangeCodeForTokenAsync(code, cancellationToken);

    public Task<GitHubUserProfile> GetUserProfileAsync(string accessToken, CancellationToken cancellationToken) =>
        gitHub.GetUserProfileAsync(accessToken, cancellationToken);

    public Task<IReadOnlyList<GitHubRepo>> ListReposAsync(string accessToken, int page, int perPage, string? search, CancellationToken cancellationToken) =>
        gitHub.ListReposAsync(accessToken, page, perPage, search, cancellationToken);

    public async Task<IReadOnlyList<GitHubBranch>> ListBranchesAsync(string accessToken, string owner, string repo, CancellationToken cancellationToken)
    {
        if (!UploadRepositoryName.TryParse(owner, repo, out var id))
        {
            return await gitHub.ListBranchesAsync(accessToken, owner, repo, cancellationToken);
        }

        // Only the user's own branch: the others are DeployAt's proposals, which nobody should publish from.
        return await uploads.FindAsync(id, cancellationToken) is { } upload ? [new GitHubBranch(upload.DefaultBranch)] : [];
    }

    public async Task<IReadOnlyList<GitHubContentItem>> ListContentsAsync(
        string accessToken, string owner, string repo, string? path, string? gitRef, CancellationToken cancellationToken) =>
        UploadRepositoryName.TryParse(owner, repo, out var id)
            ? (await ListAsync(id, path, gitRef, cancellationToken)).Where(i => i.Type == "dir").ToList()
            : await gitHub.ListContentsAsync(accessToken, owner, repo, path, gitRef, cancellationToken);

    public async Task<IReadOnlyList<GitHubContentItem>> ListAllContentsAsync(
        string accessToken, string owner, string repo, string? path, string? gitRef, CancellationToken cancellationToken) =>
        UploadRepositoryName.TryParse(owner, repo, out var id)
            ? await ListAsync(id, path, gitRef, cancellationToken)
            : await gitHub.ListAllContentsAsync(accessToken, owner, repo, path, gitRef, cancellationToken);

    public async Task<string?> GetFileContentAsync(
        string accessToken, string owner, string repo, string path, string? gitRef, CancellationToken cancellationToken)
    {
        if (!UploadRepositoryName.TryParse(owner, repo, out _))
        {
            return await gitHub.GetFileContentAsync(accessToken, owner, repo, path, gitRef, cancellationToken);
        }

        // Without a leading BOM, as GitHubService reads it: it breaks every text consumer downstream.
        return (await GetFileMetadataAsync(accessToken, owner, repo, path, gitRef, cancellationToken))?.Content.TrimStart('\uFEFF');
    }

    public async Task<GitHubFileMetadata?> GetFileMetadataAsync(
        string accessToken, string owner, string repo, string path, string? gitRef, CancellationToken cancellationToken)
    {
        if (!UploadRepositoryName.TryParse(owner, repo, out var id))
        {
            return await gitHub.GetFileMetadataAsync(accessToken, owner, repo, path, gitRef, cancellationToken);
        }

        var version = await uploads.ResolveAsync(id, gitRef, cancellationToken);
        return version?.Find(Normalize(path)) is { } file
            ? new GitHubFileMetadata(Encoding.UTF8.GetString(await uploads.ReadBlobAsync(id, version, file.Sha, cancellationToken)), file.Sha)
            : null;
    }

    public async Task<string?> UpsertFileAsync(
        string accessToken, string owner, string repo, string path, string content, string commitMessage, string branch, string? existingSha, CancellationToken cancellationToken) =>
        UploadRepositoryName.TryParse(owner, repo, out var id)
            ? await uploads.CommitAsync(id, branch, commitMessage, [(path, content)], [], cancellationToken)
            : await gitHub.UpsertFileAsync(accessToken, owner, repo, path, content, commitMessage, branch, existingSha, cancellationToken);

    public async Task<GitHubRepo?> GetRepositoryAsync(string accessToken, string owner, string repo, CancellationToken cancellationToken)
    {
        if (!UploadRepositoryName.TryParse(owner, repo, out var id))
        {
            return await gitHub.GetRepositoryAsync(accessToken, owner, repo, cancellationToken);
        }

        // Not private in Coolify's sense: there is no GitHub App to pick, its address carries the secret.
        return await uploads.FindAsync(id, cancellationToken) is { } upload
            ? new GitHubRepo(UploadRepositoryName.For(id), upload.DefaultBranch, Private: false)
            : null;
    }

    public async Task<string?> GetBranchHeadShaAsync(string accessToken, string owner, string repo, string branch, CancellationToken cancellationToken) =>
        UploadRepositoryName.TryParse(owner, repo, out var id)
            ? string.IsNullOrWhiteSpace(branch) ? null : (await uploads.ResolveAsync(id, branch, cancellationToken))?.Commit
            : await gitHub.GetBranchHeadShaAsync(accessToken, owner, repo, branch, cancellationToken);

    public async Task<string?> CreateBranchAsync(
        string accessToken, string owner, string repo, string branchName, string baseSha, CancellationToken cancellationToken) =>
        UploadRepositoryName.TryParse(owner, repo, out var id)
            ? await uploads.CreateBranchAsync(id, branchName, baseSha, cancellationToken) ? baseSha : null
            : await gitHub.CreateBranchAsync(accessToken, owner, repo, branchName, baseSha, cancellationToken);

    public Task<string?> CommitFilesAsync(
        string accessToken, string owner, string repo, string branch, string commitMessage, IReadOnlyList<(string Path, string Content)> files, CancellationToken cancellationToken) =>
        CommitChangesAsync(accessToken, owner, repo, branch, commitMessage, files, [], cancellationToken);

    public async Task<string?> CommitChangesAsync(
        string accessToken, string owner, string repo, string branch, string commitMessage, IReadOnlyList<(string Path, string Content)> files, IReadOnlyList<string> deletions, CancellationToken cancellationToken) =>
        UploadRepositoryName.TryParse(owner, repo, out var id)
            ? await uploads.CommitAsync(id, branch, commitMessage, files, deletions, cancellationToken)
            : await gitHub.CommitChangesAsync(accessToken, owner, repo, branch, commitMessage, files, deletions, cancellationToken);

    public async Task<GitHubPullRequestResponse?> CreatePullRequestAsync(
        string accessToken, string owner, string repo, string title, string headBranch, string baseBranch, string body, CancellationToken cancellationToken)
    {
        if (!UploadRepositoryName.TryParse(owner, repo, out var id))
        {
            return await gitHub.CreatePullRequestAsync(accessToken, owner, repo, title, headBranch, baseBranch, body, cancellationToken);
        }

        return await uploads.ProposeAsync(id, title, headBranch, baseBranch, cancellationToken) is { } change
            ? new GitHubPullRequestResponse(change.Number, await uploads.GetChangesUrlAsync(id, cancellationToken))
            : null;
    }

    public async Task<GitHubOpenPullRequest?> FindOpenPullRequestAsync(
        string accessToken, string owner, string repo, string baseBranch, string headBranchPrefix, CancellationToken cancellationToken)
    {
        if (!UploadRepositoryName.TryParse(owner, repo, out var id))
        {
            return await gitHub.FindOpenPullRequestAsync(accessToken, owner, repo, baseBranch, headBranchPrefix, cancellationToken);
        }

        return await uploads.FindAsync(id, cancellationToken) is { } upload
            && UploadRepository.Changes(upload).LastOrDefault(c =>
                c.Open && c.Base == baseBranch && c.Head.StartsWith(headBranchPrefix, StringComparison.OrdinalIgnoreCase)) is { } change
            ? new GitHubOpenPullRequest(change.Number, await uploads.GetChangesUrlAsync(id, cancellationToken), new GitHubPullRequestRef(change.Head))
            : null;
    }

    public async Task<bool> MergePullRequestAsync(
        string accessToken, string owner, string repo, int pullRequestNumber, string commitMessage, CancellationToken cancellationToken) =>
        UploadRepositoryName.TryParse(owner, repo, out var id)
            ? await uploads.MergeAsync(id, pullRequestNumber, commitMessage, cancellationToken)
            : await gitHub.MergePullRequestAsync(accessToken, owner, repo, pullRequestNumber, commitMessage, cancellationToken);

    public async Task<GitHubCommitInfo?> GetCommitAsync(string accessToken, string owner, string repo, string sha, CancellationToken cancellationToken)
    {
        if (!UploadRepositoryName.TryParse(owner, repo, out var id))
        {
            return await gitHub.GetCommitAsync(accessToken, owner, repo, sha, cancellationToken);
        }

        return await uploads.ResolveAsync(id, sha, cancellationToken) is { } version
            ? new GitHubCommitInfo(version.Commit, new GitHubCommitDetails(version.Message))
            : null;
    }

    public async Task<GitHubCompareResult> CompareCommitsAsync(
        string accessToken, string owner, string repo, string baseRef, string headRef, CancellationToken cancellationToken)
    {
        if (!UploadRepositoryName.TryParse(owner, repo, out var id))
        {
            return await gitHub.CompareCommitsAsync(accessToken, owner, repo, baseRef, headRef, cancellationToken);
        }

        if (await uploads.ResolveAsync(id, baseRef, cancellationToken) is not { } @base
            || await uploads.ResolveAsync(id, headRef, cancellationToken) is not { } head)
        {
            return GitHubCompareResult.Failed("one of the two uploaded versions no longer exists");
        }

        var onBase = await CommitsAsync(id, @base.Commit, cancellationToken);
        var onHead = await CommitsAsync(id, head.Commit, cancellationToken);
        var (ahead, behind) = (onHead.Except(onBase).Count(), onBase.Except(onHead).Count());
        var status = (ahead, behind) switch { (0, 0) => "identical", (_, 0) => "ahead", (0, _) => "behind", _ => "diverged" };
        return new GitHubCompareResult(true, ahead, behind, status, null);
    }

    public async Task<Stream> DownloadRepositoryZipballAsync(string accessToken, string owner, string repo, string gitRef, CancellationToken cancellationToken)
    {
        if (!UploadRepositoryName.TryParse(owner, repo, out var id))
        {
            return await gitHub.DownloadRepositoryZipballAsync(accessToken, owner, repo, gitRef, cancellationToken);
        }

        var version = await uploads.ResolveAsync(id, gitRef, cancellationToken)
            ?? throw new DeployAIException(GitHubErrorCodes.RefNotFound, "We couldn't find that version of the uploaded project.");
        var output = new FileStream(
            Path.Combine(Path.GetTempPath(), $"deployat-zipball-{Guid.NewGuid():N}"),
            FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.DeleteOnClose | FileOptions.Asynchronous);
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var file in version.Files)
            {
                // One folder around everything, as GitHub's zipball has; the reader strips it.
                var entry = zip.CreateEntry($"{id:N}-{version.Commit[..7]}/{file.Path}", CompressionLevel.Fastest);
                await using var stream = entry.Open();
                await stream.WriteAsync(await uploads.ReadBlobAsync(id, version, file.Sha, cancellationToken), cancellationToken);
            }
        }

        output.Position = 0;
        return output;
    }

    public Task<long> CreateRepoWebhookAsync(
        string accessToken, string owner, string repo, string webhookUrl, string secret, CancellationToken cancellationToken) =>
        UploadRepositoryName.IsUploadOwner(owner)
            ? throw new DeployAIException(
                UploadErrorCodes.NotSupported,
                "This app's code was uploaded, so there is no GitHub repository to watch. Upload a new version to publish changes.")
            : gitHub.CreateRepoWebhookAsync(accessToken, owner, repo, webhookUrl, secret, cancellationToken);

    public Task DeleteRepoWebhookAsync(string accessToken, string owner, string repo, long hookId, CancellationToken cancellationToken) =>
        UploadRepositoryName.IsUploadOwner(owner)
            ? Task.CompletedTask
            : gitHub.DeleteRepoWebhookAsync(accessToken, owner, repo, hookId, cancellationToken);

    public Task UpdateRepoWebhookEventsAsync(
        string accessToken, string owner, string repo, long hookId, IReadOnlyList<string> events, CancellationToken cancellationToken) =>
        UploadRepositoryName.IsUploadOwner(owner)
            ? Task.CompletedTask
            : gitHub.UpdateRepoWebhookEventsAsync(accessToken, owner, repo, hookId, events, cancellationToken);

    // Nobody looks at an upload's commits on GitHub, so there is nowhere to report a release to.

    public Task<long?> CreatePreviewDeploymentAsync(
        string accessToken, string owner, string repo, string sha, string environment, string description, CancellationToken cancellationToken) =>
        UploadRepositoryName.IsUploadOwner(owner)
            ? Task.FromResult<long?>(null)
            : gitHub.CreatePreviewDeploymentAsync(accessToken, owner, repo, sha, environment, description, cancellationToken);

    public Task<long?> CreateDeploymentAsync(
        string accessToken, string owner, string repo, string sha, string environment, string description, CancellationToken cancellationToken) =>
        UploadRepositoryName.IsUploadOwner(owner)
            ? Task.FromResult<long?>(null)
            : gitHub.CreateDeploymentAsync(accessToken, owner, repo, sha, environment, description, cancellationToken);

    public Task<bool> CreateDeploymentStatusAsync(
        string accessToken, string owner, string repo, long deploymentId, string state, string? environmentUrl, string? logUrl, string description, CancellationToken cancellationToken) =>
        UploadRepositoryName.IsUploadOwner(owner)
            ? Task.FromResult(false)
            : gitHub.CreateDeploymentStatusAsync(accessToken, owner, repo, deploymentId, state, environmentUrl, logUrl, description, cancellationToken);

    public Task<bool> CreateCommitStatusAsync(
        string accessToken, string owner, string repo, string sha, string state, string? targetUrl, string description, string context, CancellationToken cancellationToken) =>
        UploadRepositoryName.IsUploadOwner(owner)
            ? Task.FromResult(false)
            : gitHub.CreateCommitStatusAsync(accessToken, owner, repo, sha, state, targetUrl, description, context, cancellationToken);

    /// <remarks>None, as opposed to null: an upload has no checks to wait for, and that is known.</remarks>
    public Task<GitHubCommitChecks?> GetCommitChecksAsync(string accessToken, string owner, string repo, string sha, CancellationToken cancellationToken) =>
        UploadRepositoryName.IsUploadOwner(owner)
            ? Task.FromResult<GitHubCommitChecks?>(new GitHubCommitChecks([], []))
            : gitHub.GetCommitChecksAsync(accessToken, owner, repo, sha, cancellationToken);

    private async Task<HashSet<string>> CommitsAsync(Guid id, string commit, CancellationToken cancellationToken)
    {
        var commits = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var version in uploads.HistoryAsync(id, commit, cancellationToken))
        {
            commits.Add(version.Commit);
        }

        return commits;
    }

    private async Task<IReadOnlyList<GitHubContentItem>> ListAsync(Guid id, string? path, string? gitRef, CancellationToken cancellationToken)
    {
        var version = await uploads.ResolveAsync(id, gitRef, cancellationToken);
        var folder = Normalize(path);
        var prefix = folder.Length == 0 ? string.Empty : folder + "/";
        return (version?.Files ?? [])
            .Where(f => f.Path.StartsWith(prefix, StringComparison.Ordinal))
            .Select(f => f.Path[prefix.Length..])
            .Select(rest => rest.IndexOf('/') is var slash and >= 0 ? (Name: rest[..slash], Type: "dir") : (Name: rest, Type: "file"))
            .Distinct()
            .OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
            .Select(i => new GitHubContentItem(i.Name, prefix + i.Name, i.Type))
            .ToList();
    }

    private static string Normalize(string? path) => (path ?? string.Empty).Replace('\\', '/').Trim().Trim('/');
}
