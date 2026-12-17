using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace DeployAI.Infrastructure.GitHub;
public sealed record GitHubUserProfile(
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("login")] string Login,
    [property: JsonPropertyName("email")] string? Email);

public sealed record GitHubRepo(
    [property: JsonPropertyName("full_name")] string FullName,
    [property: JsonPropertyName("default_branch")] string DefaultBranch,
    [property: JsonPropertyName("private")] bool Private);

public sealed record GitHubBranch(
    [property: JsonPropertyName("name")] string Name);

public sealed record GitHubContentItem(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("type")] string Type);

public sealed record GitHubFileContent(
    [property: JsonPropertyName("content")] string Content,
    [property: JsonPropertyName("encoding")] string Encoding,
    [property: JsonPropertyName("sha")] string? Sha);

public sealed record GitHubFileMetadata(string Content, string? Sha);

public sealed record GitHubTokenResponse(
    [property: JsonPropertyName("access_token")] string? AccessToken,
    [property: JsonPropertyName("error")] string? Error = null,
    [property: JsonPropertyName("error_description")] string? ErrorDescription = null);

public sealed record GitHubCommitHead(
    [property: JsonPropertyName("sha")] string Sha);

public sealed record GitHubContentCommit(
    [property: JsonPropertyName("sha")] string? Sha);

public sealed record GitHubContentUpsertResponse(
    [property: JsonPropertyName("commit")] GitHubContentCommit? Commit);

public sealed record GitHubRefResponse(
    [property: JsonPropertyName("ref")] string Ref,
    [property: JsonPropertyName("object")] GitHubRefObject Object);

public sealed record GitHubRefObject(
    [property: JsonPropertyName("sha")] string Sha);

public sealed record GitHubCreateRefRequest(
    [property: JsonPropertyName("ref")] string Ref,
    [property: JsonPropertyName("sha")] string Sha);

public sealed record GitHubTreeBlob(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("mode")] string Mode,
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("content")] string Content);

/// <summary>
/// A tree entry that removes <paramref name="Path"/> from the base tree. GitHub deletes a path only
/// when its <c>sha</c> is an explicit <c>null</c> and no <c>content</c> is sent; an entry with
/// content writes the file instead.
/// </summary>
public sealed record GitHubTreeDeletion(
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("mode")] string Mode,
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("sha"), JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Sha);

/// <param name="Tree">Each entry a <see cref="GitHubTreeBlob"/> or a <see cref="GitHubTreeDeletion"/>;
/// typed <c>object</c> so each serializes as its own shape.</param>
public sealed record GitHubTreeRequest(
    [property: JsonPropertyName("base_tree")] string BaseTree,
    [property: JsonPropertyName("tree")] IReadOnlyList<object> Tree);

public sealed record GitHubTreeResponse(
    [property: JsonPropertyName("sha")] string Sha);

public sealed record GitHubCommitRequest(
    [property: JsonPropertyName("message")] string Message,
    [property: JsonPropertyName("tree")] string Tree,
    [property: JsonPropertyName("parents")] IReadOnlyList<string> Parents);

public sealed record GitHubCommitResponse(
    [property: JsonPropertyName("sha")] string Sha);

public sealed record GitHubUpdateRefRequest(
    [property: JsonPropertyName("sha")] string Sha,
    [property: JsonPropertyName("force")] bool Force);

public sealed record GitHubPullRequestResponse(
    [property: JsonPropertyName("number")] int Number,
    [property: JsonPropertyName("html_url")] string HtmlUrl);

/// <summary>An open pull request, with the branch it would merge — enough to offer the merge again.</summary>
public sealed record GitHubOpenPullRequest(
    [property: JsonPropertyName("number")] int Number,
    [property: JsonPropertyName("html_url")] string HtmlUrl,
    [property: JsonPropertyName("head")] GitHubPullRequestRef Head);

public sealed record GitHubPullRequestRef(
    [property: JsonPropertyName("ref")] string Ref);

public sealed record GitHubPullRequestRequest(
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("head")] string Head,
    [property: JsonPropertyName("base")] string Base,
    [property: JsonPropertyName("body")] string Body);

public sealed record GitHubMergeRequest(
    [property: JsonPropertyName("commit_message")] string CommitMessage);

public sealed record GitHubCommitInfo(
    [property: JsonPropertyName("sha")] string Sha,
    [property: JsonPropertyName("commit")] GitHubCommitDetails Commit);

public sealed record GitHubHookResponse(
    [property: JsonPropertyName("id")] long Id);

internal sealed record GitHubIdResponse(
    [property: JsonPropertyName("id")] long Id);

internal sealed record GitHubCreateDeploymentRequest(
    [property: JsonPropertyName("ref")] string Ref,
    [property: JsonPropertyName("environment")] string Environment,
    [property: JsonPropertyName("description")] string Description,
    [property: JsonPropertyName("auto_merge")] bool AutoMerge,
    [property: JsonPropertyName("required_contexts")] string[] RequiredContexts,
    [property: JsonPropertyName("transient_environment")] bool TransientEnvironment,
    [property: JsonPropertyName("production_environment")] bool ProductionEnvironment);

// An absent URL is left out rather than sent as null: GitHub types these as strings.
internal sealed record GitHubDeploymentStatusRequest(
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("environment_url"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? EnvironmentUrl,
    [property: JsonPropertyName("log_url"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? LogUrl,
    [property: JsonPropertyName("description")] string Description,
    [property: JsonPropertyName("auto_inactive")] bool AutoInactive);

internal sealed record GitHubCommitStatusRequest(
    [property: JsonPropertyName("state")] string State,
    [property: JsonPropertyName("target_url"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? TargetUrl,
    [property: JsonPropertyName("description")] string Description,
    [property: JsonPropertyName("context")] string Context);

/// <summary>
/// One compare answer: how far <c>head</c> is ahead of and behind <c>base</c>, or, when GitHub could not answer,
/// why — so a caller can never mistake "could not compare" for "up to date".
/// </summary>
public sealed record GitHubCompareResult(bool Compared, int AheadBy, int BehindBy, string? Status, string? FailureReason)
{
    public static GitHubCompareResult Failed(string reason) => new(false, 0, 0, null, reason);
}

internal sealed record GitHubComparePayload(
    [property: JsonPropertyName("status")] string? Status,
    [property: JsonPropertyName("ahead_by")] int? AheadBy,
    [property: JsonPropertyName("behind_by")] int? BehindBy);

public sealed record GitHubCommitDetails(
    [property: JsonPropertyName("message")] string Message);

public interface IGitHubService
{
    string BuildAuthorizationUrl(string state);
    Task<string> ExchangeCodeForTokenAsync(string code, CancellationToken cancellationToken);
    Task<GitHubUserProfile> GetUserProfileAsync(string accessToken, CancellationToken cancellationToken);
    Task<IReadOnlyList<GitHubRepo>> ListReposAsync(string accessToken, int page, int perPage, string? search, CancellationToken cancellationToken);
    Task<IReadOnlyList<GitHubBranch>> ListBranchesAsync(string accessToken, string owner, string repo, CancellationToken cancellationToken);
    Task<IReadOnlyList<GitHubContentItem>> ListContentsAsync(string accessToken, string owner, string repo, string? path, string? gitRef, CancellationToken cancellationToken);
    Task<IReadOnlyList<GitHubContentItem>> ListAllContentsAsync(string accessToken, string owner, string repo, string? path, string? gitRef, CancellationToken cancellationToken);
    Task<string?> GetFileContentAsync(string accessToken, string owner, string repo, string path, string? gitRef, CancellationToken cancellationToken);
    Task<GitHubFileMetadata?> GetFileMetadataAsync(string accessToken, string owner, string repo, string path, string? gitRef, CancellationToken cancellationToken);
    Task<string?> UpsertFileAsync(
        string accessToken,
        string owner,
        string repo,
        string path,
        string content,
        string commitMessage,
        string branch,
        string? existingSha,
        CancellationToken cancellationToken);
    Task<GitHubRepo?> GetRepositoryAsync(string accessToken, string owner, string repo, CancellationToken cancellationToken);
    Task<string?> GetBranchHeadShaAsync(string accessToken, string owner, string repo, string branch, CancellationToken cancellationToken);
    Task<string?> CreateBranchAsync(string accessToken, string owner, string repo, string branchName, string baseSha, CancellationToken cancellationToken);
    Task<string?> CommitFilesAsync(
        string accessToken,
        string owner,
        string repo,
        string branch,
        string commitMessage,
        IReadOnlyList<(string Path, string Content)> files,
        CancellationToken cancellationToken);

    /// <summary>
    /// One commit on <paramref name="branch"/> that writes <paramref name="files"/> and deletes
    /// <paramref name="deletions"/>; returns the new commit's sha. With nothing to write or delete,
    /// returns the branch head and commits nothing.
    /// </summary>
    /// <remarks>
    /// A separate method rather than an optional parameter on <see cref="CommitFilesAsync"/>: Moq
    /// setups are expression trees, which cannot omit an optional argument, so widening that
    /// signature would break every existing setup of it.
    /// </remarks>
    Task<string?> CommitChangesAsync(
        string accessToken,
        string owner,
        string repo,
        string branch,
        string commitMessage,
        IReadOnlyList<(string Path, string Content)> files,
        IReadOnlyList<string> deletions,
        CancellationToken cancellationToken);
    Task<GitHubPullRequestResponse?> CreatePullRequestAsync(
        string accessToken,
        string owner,
        string repo,
        string title,
        string headBranch,
        string baseBranch,
        string body,
        CancellationToken cancellationToken);
    /// <summary>
    /// The newest open pull request into <paramref name="baseBranch"/> whose head branch starts
    /// with <paramref name="headBranchPrefix"/>; null when there is none.
    /// </summary>
    Task<GitHubOpenPullRequest?> FindOpenPullRequestAsync(
        string accessToken,
        string owner,
        string repo,
        string baseBranch,
        string headBranchPrefix,
        CancellationToken cancellationToken);

    Task<bool> MergePullRequestAsync(
        string accessToken,
        string owner,
        string repo,
        int pullRequestNumber,
        string commitMessage,
        CancellationToken cancellationToken);
    Task<GitHubCommitInfo?> GetCommitAsync(
        string accessToken,
        string owner,
        string repo,
        string sha,
        CancellationToken cancellationToken);
    Task<Stream> DownloadRepositoryZipballAsync(
        string accessToken,
        string owner,
        string repo,
        string gitRef,
        CancellationToken cancellationToken);
    Task<long> CreateRepoWebhookAsync(
        string accessToken,
        string owner,
        string repo,
        string webhookUrl,
        string secret,
        CancellationToken cancellationToken);
    Task DeleteRepoWebhookAsync(
        string accessToken,
        string owner,
        string repo,
        long hookId,
        CancellationToken cancellationToken);

    /// <summary>
    /// Sets which events an existing repository webhook delivers (PATCH /repos/{owner}/{repo}/hooks/{id}),
    /// keeping it active. Plan item 5.4: a webhook made for pushes alone must also deliver pull requests once
    /// the project asks for previews.
    /// </summary>
    Task UpdateRepoWebhookEventsAsync(
        string accessToken,
        string owner,
        string repo,
        long hookId,
        IReadOnlyList<string> events,
        CancellationToken cancellationToken);

    /// <summary>
    /// Like <see cref="CreateDeploymentAsync"/>, for a pull-request preview (plan item 5.8): a transient,
    /// non-production GitHub environment, so GitHub shows it on the pull request and not as the live site.
    /// </summary>
    Task<long?> CreatePreviewDeploymentAsync(
        string accessToken,
        string owner,
        string repo,
        string sha,
        string environment,
        string description,
        CancellationToken cancellationToken);

    /// <summary>
    /// Tells GitHub that <paramref name="sha"/> is being released to <paramref name="environment"/>
    /// (POST /repos/{owner}/{repo}/deployments). Returns the GitHub deployment id, or null when GitHub
    /// refused it or could not be reached; never throws for a refusal, only for cancellation.
    /// </summary>
    Task<long?> CreateDeploymentAsync(
        string accessToken,
        string owner,
        string repo,
        string sha,
        string environment,
        string description,
        CancellationToken cancellationToken);

    /// <summary>
    /// Records where a GitHub deployment got to (state: in_progress, success, failure, error, inactive).
    /// False when GitHub refused or could not be reached; never throws for a refusal.
    /// </summary>
    Task<bool> CreateDeploymentStatusAsync(
        string accessToken,
        string owner,
        string repo,
        long deploymentId,
        string state,
        string? environmentUrl,
        string? logUrl,
        string description,
        CancellationToken cancellationToken);

    /// <summary>
    /// Compares <paramref name="headRef"/> with <paramref name="baseRef"/>
    /// (GET /repos/{owner}/{repo}/compare/{base}...{head}): how many commits head has that base does not
    /// (<c>ahead_by</c>) and the reverse (<c>behind_by</c>). A refusal, a missing ref or an unreachable GitHub
    /// comes back as <see cref="GitHubCompareResult.Compared"/> false with the reason in plain words; never
    /// throws except for cancellation.
    /// </summary>
    Task<GitHubCompareResult> CompareCommitsAsync(
        string accessToken,
        string owner,
        string repo,
        string baseRef,
        string headRef,
        CancellationToken cancellationToken);

    /// <summary>
    /// Sets a commit status (state: pending, success, failure, error) under <paramref name="context"/>.
    /// False when GitHub refused or could not be reached; never throws for a refusal.
    /// </summary>
    Task<bool> CreateCommitStatusAsync(
        string accessToken,
        string owner,
        string repo,
        string sha,
        string state,
        string? targetUrl,
        string description,
        string context,
        CancellationToken cancellationToken);

    /// <summary>
    /// Reads every check GitHub holds for <paramref name="sha"/>: the combined commit status
    /// (GET /repos/{owner}/{repo}/commits/{sha}/status) and the check runs
    /// (GET /repos/{owner}/{repo}/commits/{sha}/check-runs). Null when either could not be read, so
    /// "no checks" and "could not look" stay different answers; never throws for a refusal.
    /// </summary>
    Task<GitHubCommitChecks?> GetCommitChecksAsync(
        string accessToken,
        string owner,
        string repo,
        string sha,
        CancellationToken cancellationToken);
}

/// <summary>What GitHub reports about one commit's checks: legacy commit statuses and check runs.</summary>
public sealed record GitHubCommitChecks(
    IReadOnlyList<GitHubCommitStatusEntry> Statuses,
    IReadOnlyList<GitHubCheckRunEntry> CheckRuns);

/// <summary>One commit status: its context (the name a CI gives it) and state (pending, success, failure, error).</summary>
public sealed record GitHubCommitStatusEntry(
    [property: JsonPropertyName("context")] string Context,
    [property: JsonPropertyName("state")] string State);

/// <summary>One check run: its name, status (queued, in_progress, completed, ...) and, once completed, its conclusion.</summary>
public sealed record GitHubCheckRunEntry(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("conclusion")] string? Conclusion);

internal sealed record GitHubCombinedStatusResponse(
    [property: JsonPropertyName("statuses")] List<GitHubCommitStatusEntry>? Statuses);

internal sealed record GitHubCheckRunsResponse(
    [property: JsonPropertyName("total_count")] int TotalCount,
    [property: JsonPropertyName("check_runs")] List<GitHubCheckRunEntry>? CheckRuns);

public sealed class GitHubService : IGitHubService
{
    private readonly HttpClient _httpClient;
    private readonly DeployAI.Infrastructure.Options.GitHubOptions _options;
    private readonly DeployAI.Infrastructure.Options.AppOptions _appOptions;
    private readonly ILogger<GitHubService> _logger;

    public GitHubService(
        HttpClient httpClient,
        Microsoft.Extensions.Options.IOptions<DeployAI.Infrastructure.Options.GitHubOptions> options,
        Microsoft.Extensions.Options.IOptions<DeployAI.Infrastructure.Options.AppOptions> appOptions,
        ILogger<GitHubService>? logger = null)
    {
        _httpClient = httpClient;
        _options = options.Value;
        _appOptions = appOptions.Value;
        _logger = logger ?? NullLogger<GitHubService>.Instance;
    }

    public string BuildAuthorizationUrl(string state)
    {
        var redirectUri = Uri.EscapeDataString($"{_appOptions.ApiUrl.TrimEnd('/')}{_options.CallbackPath}");
        return $"https://github.com/login/oauth/authorize?client_id={_options.ClientId}&redirect_uri={redirectUri}&scope=repo&state={Uri.EscapeDataString(state)}";
    }

    public async Task<string> ExchangeCodeForTokenAsync(string code, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://github.com/login/oauth/access_token");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Content = JsonContent.Create(new
        {
            client_id = _options.ClientId,
            client_secret = _options.ClientSecret,
            code,
            redirect_uri = $"{_appOptions.ApiUrl.TrimEnd('/')}{_options.CallbackPath}"
        });

        var response = await _httpClient.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
        var token = await response.Content.ReadFromJsonAsync<GitHubTokenResponse>(cancellationToken);
        // GitHub refuses with HTTP 200 and an error field. Discarding it turned the first production
        // sign-in (app.deployat.com, 2026-12-17) into a bare 500 with no way to tell a wrong client
        // secret from a spent code — see GitHubOAuthException.
        if (!string.IsNullOrWhiteSpace(token?.Error))
        {
            _logger.LogWarning(
                "GitHub refused the sign-in code exchange: {Error} ({Description})",
                token.Error, token.ErrorDescription);
            throw new GitHubOAuthException(token.Error, token.ErrorDescription);
        }

        if (token is null || string.IsNullOrWhiteSpace(token.AccessToken))
        {
            _logger.LogWarning("GitHub answered the sign-in code exchange with neither a token nor an error.");
            throw new GitHubOAuthException("no_access_token", "GitHub answered with neither a token nor an error.");
        }

        return token.AccessToken;
    }

    public async Task<GitHubUserProfile> GetUserProfileAsync(string accessToken, CancellationToken cancellationToken)
    {
        using var request = CreateAuthorizedRequest(HttpMethod.Get, "https://api.github.com/user", accessToken);
        var response = await _httpClient.SendAsync(request, cancellationToken);
        EnsureGitHubSuccess(response);
        var profile = await response.Content.ReadFromJsonAsync<GitHubUserProfile>(cancellationToken);        return profile ?? throw new InvalidOperationException("GitHub profile response was empty.");
    }

    public async Task<IReadOnlyList<GitHubRepo>> ListReposAsync(string accessToken, int page, int perPage, string? search, CancellationToken cancellationToken)
    {
        var url = $"https://api.github.com/user/repos?sort=updated&per_page={perPage}&page={page}";
        using var request = CreateAuthorizedRequest(HttpMethod.Get, url, accessToken);
        var response = await _httpClient.SendAsync(request, cancellationToken);
        EnsureGitHubSuccess(response);
        var repos = await response.Content.ReadFromJsonAsync<List<GitHubRepo>>(cancellationToken) ?? [];        if (!string.IsNullOrWhiteSpace(search))
        {
            repos = repos
                .Where(r => r.FullName.Contains(search, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        return repos;
    }

    public async Task<GitHubRepo?> GetRepositoryAsync(
        string accessToken,
        string owner,
        string repo,
        CancellationToken cancellationToken)
    {
        var url = $"https://api.github.com/repos/{owner}/{repo}";
        using var request = CreateAuthorizedRequest(HttpMethod.Get, url, accessToken);
        var response = await _httpClient.SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        EnsureGitHubSuccess(response);
        return await response.Content.ReadFromJsonAsync<GitHubRepo>(cancellationToken);
    }

    public async Task<IReadOnlyList<GitHubBranch>> ListBranchesAsync(string accessToken, string owner, string repo, CancellationToken cancellationToken)
    {
        var url = $"https://api.github.com/repos/{owner}/{repo}/branches?per_page=100";
        using var request = CreateAuthorizedRequest(HttpMethod.Get, url, accessToken);
        var response = await _httpClient.SendAsync(request, cancellationToken);
        EnsureGitHubSuccess(response);
        return await response.Content.ReadFromJsonAsync<List<GitHubBranch>>(cancellationToken) ?? [];    }

    public async Task<IReadOnlyList<GitHubContentItem>> ListContentsAsync(
        string accessToken,
        string owner,
        string repo,
        string? path,
        string? gitRef,
        CancellationToken cancellationToken)
    {
        var normalizedPath = NormalizeContentPath(path);
        var pathSegment = string.IsNullOrEmpty(normalizedPath)
            ? string.Empty
            : $"/{Uri.EscapeDataString(normalizedPath)}";
        var refQuery = string.IsNullOrWhiteSpace(gitRef)
            ? string.Empty
            : $"?ref={Uri.EscapeDataString(gitRef)}";
        var url = $"https://api.github.com/repos/{owner}/{repo}/contents{pathSegment}{refQuery}";

        using var request = CreateAuthorizedRequest(HttpMethod.Get, url, accessToken);
        var response = await _httpClient.SendAsync(request, cancellationToken);

        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return [];
        }

        EnsureGitHubSuccess(response);
        var payload = await response.Content.ReadFromJsonAsync<List<GitHubContentItem>>(cancellationToken) ?? [];
        return payload
            .Where(item => string.Equals(item.Type, "dir", StringComparison.OrdinalIgnoreCase))            .OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<IReadOnlyList<GitHubContentItem>> ListAllContentsAsync(
        string accessToken,
        string owner,
        string repo,
        string? path,
        string? gitRef,
        CancellationToken cancellationToken)
    {
        var normalizedPath = NormalizeContentPath(path);
        var pathSegment = string.IsNullOrEmpty(normalizedPath)
            ? string.Empty
            : $"/{Uri.EscapeDataString(normalizedPath)}";
        var refQuery = string.IsNullOrWhiteSpace(gitRef)
            ? string.Empty
            : $"?ref={Uri.EscapeDataString(gitRef)}";
        var url = $"https://api.github.com/repos/{owner}/{repo}/contents{pathSegment}{refQuery}";

        using var request = CreateAuthorizedRequest(HttpMethod.Get, url, accessToken);
        var response = await _httpClient.SendAsync(request, cancellationToken);

        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return [];
        }

        EnsureGitHubSuccess(response);
        var payload = await response.Content.ReadFromJsonAsync<List<GitHubContentItem>>(cancellationToken) ?? [];
        return payload
            .OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase)            .ToList();
    }

    public async Task<string?> GetFileContentAsync(
        string accessToken,
        string owner,
        string repo,
        string path,
        string? gitRef,
        CancellationToken cancellationToken)
    {
        var metadata = await GetFileMetadataAsync(accessToken, owner, repo, path, gitRef, cancellationToken);
        var content = metadata?.Content;
        // Strip a leading UTF-8 BOM: files written by Visual Studio / PowerShell carry one, and it
        // breaks every text consumer downstream (JSON parsing throws, string.StartsWith misses).
        return content is { Length: > 0 } && content[0] == '﻿' ? content[1..] : content;
    }

    public async Task<GitHubFileMetadata?> GetFileMetadataAsync(
        string accessToken,
        string owner,
        string repo,
        string path,
        string? gitRef,
        CancellationToken cancellationToken)
    {
        var normalizedPath = NormalizeContentPath(path);
        if (string.IsNullOrEmpty(normalizedPath))
        {
            return null;
        }

        var refQuery = string.IsNullOrWhiteSpace(gitRef)
            ? string.Empty
            : $"?ref={Uri.EscapeDataString(gitRef)}";
        var url = $"https://api.github.com/repos/{owner}/{repo}/contents/{Uri.EscapeDataString(normalizedPath)}{refQuery}";

        using var request = CreateAuthorizedRequest(HttpMethod.Get, url, accessToken);
        var response = await _httpClient.SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        EnsureGitHubSuccess(response);
        var payload = await response.Content.ReadFromJsonAsync<GitHubFileContent>(cancellationToken);
        if (payload is null || !string.Equals(payload.Encoding, "base64", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var bytes = Convert.FromBase64String(payload.Content.Replace("\n", string.Empty, StringComparison.Ordinal));
        return new GitHubFileMetadata(System.Text.Encoding.UTF8.GetString(bytes), payload.Sha);
    }

    public async Task<string?> UpsertFileAsync(
        string accessToken,
        string owner,
        string repo,
        string path,
        string content,
        string commitMessage,
        string branch,
        string? existingSha,
        CancellationToken cancellationToken)
    {
        var normalizedPath = NormalizeContentPath(path);
        if (string.IsNullOrEmpty(normalizedPath))
        {
            throw new ArgumentException("A repository file path is required.", nameof(path));
        }

        var url = $"https://api.github.com/repos/{owner}/{repo}/contents/{Uri.EscapeDataString(normalizedPath)}";
        var body = new Dictionary<string, object?>
        {
            ["message"] = commitMessage,
            ["content"] = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(content)),
            ["branch"] = branch
        };

        if (!string.IsNullOrWhiteSpace(existingSha))
        {
            body["sha"] = existingSha;
        }

        using var request = CreateAuthorizedRequest(HttpMethod.Put, url, accessToken);
        request.Content = JsonContent.Create(body);
        var response = await _httpClient.SendAsync(request, cancellationToken);
        EnsureGitHubSuccess(response);
        var payload = await response.Content.ReadFromJsonAsync<GitHubContentUpsertResponse>(cancellationToken);
        return string.IsNullOrWhiteSpace(payload?.Commit?.Sha) ? null : payload.Commit.Sha;
    }

    public async Task<string?> GetBranchHeadShaAsync(
        string accessToken,
        string owner,
        string repo,
        string branch,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(branch))
        {
            return null;
        }

        var url = $"https://api.github.com/repos/{owner}/{repo}/commits/{Uri.EscapeDataString(branch.Trim())}";
        using var request = CreateAuthorizedRequest(HttpMethod.Get, url, accessToken);
        var response = await _httpClient.SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        EnsureGitHubSuccess(response);
        var commit = await response.Content.ReadFromJsonAsync<GitHubCommitHead>(cancellationToken);
        return string.IsNullOrWhiteSpace(commit?.Sha) ? null : commit.Sha;
    }

    public async Task<string?> CreateBranchAsync(
        string accessToken,
        string owner,
        string repo,
        string branchName,
        string baseSha,
        CancellationToken cancellationToken)
    {
        var url = $"https://api.github.com/repos/{owner}/{repo}/git/refs";
        using var request = CreateAuthorizedRequest(HttpMethod.Post, url, accessToken);
        request.Content = JsonContent.Create(new GitHubCreateRefRequest($"refs/heads/{branchName}", baseSha));
        var response = await _httpClient.SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            return null;
        }

        EnsureGitHubSuccess(response);
        var payload = await response.Content.ReadFromJsonAsync<GitHubRefResponse>(cancellationToken);
        return payload?.Object.Sha;
    }

    public Task<string?> CommitFilesAsync(
        string accessToken,
        string owner,
        string repo,
        string branch,
        string commitMessage,
        IReadOnlyList<(string Path, string Content)> files,
        CancellationToken cancellationToken) =>
        CommitChangesAsync(accessToken, owner, repo, branch, commitMessage, files, [], cancellationToken);

    public async Task<string?> CommitChangesAsync(
        string accessToken,
        string owner,
        string repo,
        string branch,
        string commitMessage,
        IReadOnlyList<(string Path, string Content)> files,
        IReadOnlyList<string> deletions,
        CancellationToken cancellationToken)
    {
        if (files.Count == 0 && deletions.Count == 0)
        {
            return await GetBranchHeadShaAsync(accessToken, owner, repo, branch, cancellationToken);
        }

        var baseSha = await GetBranchHeadShaAsync(accessToken, owner, repo, branch, cancellationToken);
        if (string.IsNullOrWhiteSpace(baseSha))
        {
            return null;
        }

        var refUrl = $"https://api.github.com/repos/{owner}/{repo}/git/refs/heads/{Uri.EscapeDataString(branch)}";
        using var refRequest = CreateAuthorizedRequest(HttpMethod.Get, refUrl, accessToken);
        var refResponse = await _httpClient.SendAsync(refRequest, cancellationToken);
        EnsureGitHubSuccess(refResponse);
        var refPayload = await refResponse.Content.ReadFromJsonAsync<GitHubRefResponse>(cancellationToken);
        var parentSha = refPayload?.Object.Sha ?? baseSha;

        var commitInfoUrl = $"https://api.github.com/repos/{owner}/{repo}/git/commits/{parentSha}";
        using var commitInfoRequest = CreateAuthorizedRequest(HttpMethod.Get, commitInfoUrl, accessToken);
        var commitInfoResponse = await _httpClient.SendAsync(commitInfoRequest, cancellationToken);
        EnsureGitHubSuccess(commitInfoResponse);
        var commitInfoJson = await commitInfoResponse.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
        var baseTreeSha = commitInfoJson.GetProperty("tree").GetProperty("sha").GetString();
        if (string.IsNullOrWhiteSpace(baseTreeSha))
        {
            return null;
        }

        var treeBlobs = files
            .Select(file => (object)new GitHubTreeBlob(file.Path.Replace('\\', '/').TrimStart('/'), "100644", "blob", file.Content))
            .Concat(deletions.Select(path => (object)new GitHubTreeDeletion(path.Replace('\\', '/').TrimStart('/'), "100644", "blob", null)))
            .ToArray();

        var treeUrl = $"https://api.github.com/repos/{owner}/{repo}/git/trees";
        using var treeRequest = CreateAuthorizedRequest(HttpMethod.Post, treeUrl, accessToken);
        treeRequest.Content = JsonContent.Create(new GitHubTreeRequest(baseTreeSha, treeBlobs));
        var treeResponse = await _httpClient.SendAsync(treeRequest, cancellationToken);
        EnsureGitHubSuccess(treeResponse);
        var treePayload = await treeResponse.Content.ReadFromJsonAsync<GitHubTreeResponse>(cancellationToken);
        if (string.IsNullOrWhiteSpace(treePayload?.Sha))
        {
            return null;
        }

        var createCommitUrl = $"https://api.github.com/repos/{owner}/{repo}/git/commits";
        using var createCommitRequest = CreateAuthorizedRequest(HttpMethod.Post, createCommitUrl, accessToken);
        createCommitRequest.Content = JsonContent.Create(new GitHubCommitRequest(commitMessage, treePayload.Sha, [parentSha]));
        var createCommitResponse = await _httpClient.SendAsync(createCommitRequest, cancellationToken);
        EnsureGitHubSuccess(createCommitResponse);
        var newCommit = await createCommitResponse.Content.ReadFromJsonAsync<GitHubCommitResponse>(cancellationToken);
        if (string.IsNullOrWhiteSpace(newCommit?.Sha))
        {
            return null;
        }

        using var updateRefRequest = CreateAuthorizedRequest(HttpMethod.Patch, refUrl, accessToken);
        updateRefRequest.Content = JsonContent.Create(new GitHubUpdateRefRequest(newCommit.Sha, false));
        var updateRefResponse = await _httpClient.SendAsync(updateRefRequest, cancellationToken);
        EnsureGitHubSuccess(updateRefResponse);
        return newCommit.Sha;
    }

    public async Task<GitHubPullRequestResponse?> CreatePullRequestAsync(
        string accessToken,
        string owner,
        string repo,
        string title,
        string headBranch,
        string baseBranch,
        string body,
        CancellationToken cancellationToken)
    {
        var url = $"https://api.github.com/repos/{owner}/{repo}/pulls";
        using var request = CreateAuthorizedRequest(HttpMethod.Post, url, accessToken);
        request.Content = JsonContent.Create(new GitHubPullRequestRequest(title, headBranch, baseBranch, body));
        var response = await _httpClient.SendAsync(request, cancellationToken);
        EnsureGitHubSuccess(response);
        return await response.Content.ReadFromJsonAsync<GitHubPullRequestResponse>(cancellationToken);
    }

    public async Task<GitHubOpenPullRequest?> FindOpenPullRequestAsync(
        string accessToken,
        string owner,
        string repo,
        string baseBranch,
        string headBranchPrefix,
        CancellationToken cancellationToken)
    {
        var url = $"https://api.github.com/repos/{owner}/{repo}/pulls" +
                  $"?state=open&base={Uri.EscapeDataString(baseBranch)}&sort=created&direction=desc&per_page=30";

        using var request = CreateAuthorizedRequest(HttpMethod.Get, url, accessToken);
        var response = await _httpClient.SendAsync(request, cancellationToken);

        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }

        EnsureGitHubSuccess(response);
        var payload = await response.Content.ReadFromJsonAsync<List<GitHubOpenPullRequest>>(cancellationToken) ?? [];

        return payload.FirstOrDefault(pull =>
            pull.Head?.Ref is { } head &&
            head.StartsWith(headBranchPrefix, StringComparison.OrdinalIgnoreCase));
    }

    public async Task<bool> MergePullRequestAsync(
        string accessToken,
        string owner,
        string repo,
        int pullRequestNumber,
        string commitMessage,
        CancellationToken cancellationToken)
    {
        var url = $"https://api.github.com/repos/{owner}/{repo}/pulls/{pullRequestNumber}/merge";
        // Applyat live run, 2026-12-10: Publish opens its setup PR and merges it in the same second, and
        // GitHub answered 405 while it was still computing whether the PR could merge; the same PR merged by
        // hand moments later with nothing changed. A 405 is retried a few times before it counts as a refusal.
        const int attempts = 5;
        for (var attempt = 1; ; attempt++)
        {
            using var request = CreateAuthorizedRequest(HttpMethod.Put, url, accessToken);
            request.Content = JsonContent.Create(new GitHubMergeRequest(commitMessage));
            using var response = await _httpClient.SendAsync(request, cancellationToken);
            EnsureGitHubAuthorized(response);
            if (response.StatusCode != HttpStatusCode.MethodNotAllowed || attempt == attempts)
            {
                if (!response.IsSuccessStatusCode)
                {
                    _logger.LogWarning(
                        "GitHub refused to merge {Owner}/{Repo}#{Number}: {Status} {Body}",
                        owner, repo, pullRequestNumber, (int)response.StatusCode,
                        await response.Content.ReadAsStringAsync(cancellationToken));
                }

                return response.IsSuccessStatusCode;
            }

            await Task.Delay(MergeRetryDelay * attempt, cancellationToken);
        }
    }

    /// <summary>How long to wait before retrying a merge GitHub is not ready for; tests set it to zero.</summary>
    internal TimeSpan MergeRetryDelay { get; set; } = TimeSpan.FromSeconds(2);

    public async Task<GitHubCommitInfo?> GetCommitAsync(
        string accessToken,
        string owner,
        string repo,
        string sha,
        CancellationToken cancellationToken)
    {
        var url = $"https://api.github.com/repos/{owner}/{repo}/commits/{Uri.EscapeDataString(sha)}";
        using var request = CreateAuthorizedRequest(HttpMethod.Get, url, accessToken);
        var response = await _httpClient.SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        EnsureGitHubSuccess(response);
        return await response.Content.ReadFromJsonAsync<GitHubCommitInfo>(cancellationToken);
    }

    public async Task<GitHubCompareResult> CompareCommitsAsync(
        string accessToken,
        string owner,
        string repo,
        string baseRef,
        string headRef,
        CancellationToken cancellationToken)
    {
        // per_page=1: only the two counts are read, and they cover the whole range whatever the page size;
        // without it GitHub sends up to 250 commits with their file patches.
        var url =
            $"https://api.github.com/repos/{owner}/{repo}/compare/{Uri.EscapeDataString(baseRef.Trim())}...{Uri.EscapeDataString(headRef.Trim())}?per_page=1";
        try
        {
            using var request = CreateAuthorizedRequest(HttpMethod.Get, url, accessToken);
            using var response = await _httpClient.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogInformation(
                    "GitHub compare {Base}...{Head} on {Owner}/{Repo} answered {Status}", baseRef, headRef, owner, repo, (int)response.StatusCode);
                return GitHubCompareResult.Failed(response.StatusCode switch
                {
                    HttpStatusCode.NotFound => "GitHub could not find one of them (the branch may have been deleted)",
                    HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => "GitHub refused DeployAt access to this repository",
                    _ => $"GitHub answered {(int)response.StatusCode}"
                });
            }

            var payload = await response.Content.ReadFromJsonAsync<GitHubComparePayload>(cancellationToken);
            return payload?.AheadBy is { } ahead && payload.BehindBy is { } behind
                ? new GitHubCompareResult(true, ahead, behind, payload.Status, null)
                : GitHubCompareResult.Failed("GitHub's answer did not say how far apart they are");
        }
        catch (HttpRequestException ex)
        {
            _logger.LogInformation(ex, "GitHub compare {Base}...{Head} on {Owner}/{Repo} could not be sent", baseRef, headRef, owner, repo);
            return GitHubCompareResult.Failed("GitHub could not be reached");
        }
        catch (JsonException)
        {
            return GitHubCompareResult.Failed("GitHub's answer did not say how far apart they are");
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return GitHubCompareResult.Failed("GitHub did not answer in time");
        }
    }

    public async Task<Stream> DownloadRepositoryZipballAsync(
        string accessToken,
        string owner,
        string repo,
        string gitRef,
        CancellationToken cancellationToken)
    {
        var url =
            $"https://api.github.com/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}/zipball/{Uri.EscapeDataString(gitRef)}";
        using var request = CreateAuthorizedRequest(HttpMethod.Get, url, accessToken);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));

        var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        EnsureGitHubSuccess(response);
        return await response.Content.ReadAsStreamAsync(cancellationToken);
    }

    public async Task<long> CreateRepoWebhookAsync(
        string accessToken,
        string owner,
        string repo,
        string webhookUrl,
        string secret,
        CancellationToken cancellationToken)
    {
        var url = $"https://api.github.com/repos/{owner}/{repo}/hooks";
        using var request = CreateAuthorizedRequest(HttpMethod.Post, url, accessToken);
        request.Content = JsonContent.Create(new
        {
            name = "web",
            active = true,
            // pull_request feeds previews (plan 5.4). Asked for on every hook DeployAt creates, so
            // turning previews on later never depends on a hook made before they existed.
            events = new[] { "push", "pull_request" },
            config = new
            {
                url = webhookUrl,
                content_type = "json",
                secret
            }
        });

        var response = await _httpClient.SendAsync(request, cancellationToken);
        EnsureGitHubAuthorized(response);
        response.EnsureSuccessStatusCode();
        var hook = await response.Content.ReadFromJsonAsync<GitHubHookResponse>(cancellationToken);
        if (hook is null || hook.Id <= 0)
        {
            throw new InvalidOperationException("GitHub did not return a webhook id.");
        }

        return hook.Id;
    }

    public async Task DeleteRepoWebhookAsync(
        string accessToken,
        string owner,
        string repo,
        long hookId,
        CancellationToken cancellationToken)
    {
        var url = $"https://api.github.com/repos/{owner}/{repo}/hooks/{hookId}";
        using var request = CreateAuthorizedRequest(HttpMethod.Delete, url, accessToken);
        var response = await _httpClient.SendAsync(request, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return;
        }

        EnsureGitHubAuthorized(response);
        response.EnsureSuccessStatusCode();
    }

    public async Task UpdateRepoWebhookEventsAsync(
        string accessToken,
        string owner,
        string repo,
        long hookId,
        IReadOnlyList<string> events,
        CancellationToken cancellationToken)
    {
        var url = $"https://api.github.com/repos/{owner}/{repo}/hooks/{hookId}";
        using var request = CreateAuthorizedRequest(HttpMethod.Patch, url, accessToken);
        request.Content = JsonContent.Create(new { events, active = true });
        var response = await _httpClient.SendAsync(request, cancellationToken);
        EnsureGitHubAuthorized(response);
        response.EnsureSuccessStatusCode();
    }

    public Task<long?> CreatePreviewDeploymentAsync(
        string accessToken,
        string owner,
        string repo,
        string sha,
        string environment,
        string description,
        CancellationToken cancellationToken) =>
        // Transient: GitHub marks the environment inactive once DeployAt reports it gone, instead of
        // listing every closed pull request's preview among the repository's environments forever.
        CreateDeploymentAsync(accessToken, owner, repo, sha, environment, description, transient: true, cancellationToken);

    public Task<long?> CreateDeploymentAsync(
        string accessToken,
        string owner,
        string repo,
        string sha,
        string environment,
        string description,
        CancellationToken cancellationToken) =>
        CreateDeploymentAsync(accessToken, owner, repo, sha, environment, description, transient: false, cancellationToken);

    private async Task<long?> CreateDeploymentAsync(
        string accessToken,
        string owner,
        string repo,
        string sha,
        string environment,
        string description,
        bool transient,
        CancellationToken cancellationToken)
    {
        var url = $"https://api.github.com/repos/{owner}/{repo}/deployments";
        // auto_merge off and no required contexts: GitHub would otherwise try to merge the default
        // branch into the ref (a 409 on any conflict) and wait on every other check — DeployAt is
        // recording a release of exactly this commit, not asking GitHub's permission to make one.
        var payload = new GitHubCreateDeploymentRequest(
            sha, environment, TruncateStatusDescription(description), AutoMerge: false, RequiredContexts: [],
            TransientEnvironment: transient, ProductionEnvironment: !transient);

        using var response = await SendReleaseReportAsync(url, accessToken, payload, "deployment", owner, repo, cancellationToken);
        if (response is null)
        {
            return null;
        }

        try
        {
            var created = await response.Content.ReadFromJsonAsync<GitHubIdResponse>(cancellationToken);
            return created is { Id: > 0 } ? created.Id : null;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException)
        {
            // A 2xx whose body cannot be read as JSON: not JSON at all (a proxy's page), or declaring
            // a charset .NET cannot decode (InvalidOperationException). Never a reason to throw.
            _logger.LogWarning(ex, "GitHub accepted the deployment for {Owner}/{Repo} but returned no readable id.", owner, repo);
            return null;
        }
    }

    public async Task<bool> CreateDeploymentStatusAsync(
        string accessToken,
        string owner,
        string repo,
        long deploymentId,
        string state,
        string? environmentUrl,
        string? logUrl,
        string description,
        CancellationToken cancellationToken)
    {
        var url = $"https://api.github.com/repos/{owner}/{repo}/deployments/{deploymentId}/statuses";
        var payload = new GitHubDeploymentStatusRequest(state, environmentUrl, logUrl, TruncateStatusDescription(description), AutoInactive: true);
        using var response = await SendReleaseReportAsync(url, accessToken, payload, "deployment status", owner, repo, cancellationToken);
        return response is not null;
    }

    public async Task<bool> CreateCommitStatusAsync(
        string accessToken,
        string owner,
        string repo,
        string sha,
        string state,
        string? targetUrl,
        string description,
        string context,
        CancellationToken cancellationToken)
    {
        var url = $"https://api.github.com/repos/{owner}/{repo}/statuses/{Uri.EscapeDataString(sha)}";
        var payload = new GitHubCommitStatusRequest(state, targetUrl, TruncateStatusDescription(description), context);
        using var response = await SendReleaseReportAsync(url, accessToken, payload, "commit status", owner, repo, cancellationToken);
        return response is not null;
    }

    public async Task<GitHubCommitChecks?> GetCommitChecksAsync(
        string accessToken,
        string owner,
        string repo,
        string sha,
        CancellationToken cancellationToken)
    {
        var commit = $"https://api.github.com/repos/{owner}/{repo}/commits/{Uri.EscapeDataString(sha)}";
        var combined = await ReadChecksPartAsync<GitHubCombinedStatusResponse>(
            $"{commit}/status", accessToken, owner, repo, cancellationToken);
        if (combined is null)
        {
            return null;
        }

        // One page of 100: a commit with more check runs than that is not a case DeployAt has met; the
        // first page still holds any failure GitHub sorts first, and a missed one means a deploy, not a hang.
        var runs = await ReadChecksPartAsync<GitHubCheckRunsResponse>(
            $"{commit}/check-runs?per_page=100", accessToken, owner, repo, cancellationToken);
        if (runs is null)
        {
            return null;
        }

        return new GitHubCommitChecks(combined.Statuses ?? [], runs.CheckRuns ?? []);
    }

    /// <summary>
    /// One GET of a commit's checks; null when GitHub refused, could not be reached, or answered with
    /// something unreadable. Only the caller's own cancellation is rethrown.
    /// </summary>
    private async Task<T?> ReadChecksPartAsync<T>(
        string url, string accessToken, string owner, string repo, CancellationToken cancellationToken)
        where T : class
    {
        try
        {
            using var request = CreateAuthorizedRequest(HttpMethod.Get, url, accessToken);
            using var response = await _httpClient.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning(
                    "GitHub refused to list the checks of a commit on {Owner}/{Repo} with {Status}.", owner, repo, (int)response.StatusCode);
                return null;
            }

            return await response.Content.ReadFromJsonAsync<T>(cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or NotSupportedException or InvalidOperationException
                                   || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            _logger.LogWarning(ex, "Could not read the checks of a commit on {Owner}/{Repo}.", owner, repo);
            return null;
        }
    }

    /// <summary>
    /// POSTs one release report and hands back the response only when GitHub accepted it. Reporting a
    /// release to GitHub is a courtesy on top of the release, never part of it: a refusal (409/422 for
    /// a ref GitHub will not deploy, 403/404 for a token without access, 401, a rate limit, an outage,
    /// a timeout) is logged and answered with null so a release that went live cannot fail here.
    /// Only the caller's own cancellation is rethrown.
    /// </summary>
    private async Task<HttpResponseMessage?> SendReleaseReportAsync<TPayload>(
        string url,
        string accessToken,
        TPayload payload,
        string what,
        string owner,
        string repo,
        CancellationToken cancellationToken)
    {
        HttpResponseMessage response;
        try
        {
            using var request = CreateAuthorizedRequest(HttpMethod.Post, url, accessToken);
            request.Content = JsonContent.Create(payload);
            response = await _httpClient.SendAsync(request, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException
                                   || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
        {
            _logger.LogWarning(ex, "Could not reach GitHub to record a {What} on {Owner}/{Repo}.", what, owner, repo);
            return null;
        }

        if (response.IsSuccessStatusCode)
        {
            return response;
        }

        _logger.LogWarning(
            "GitHub refused the {What} on {Owner}/{Repo} with {Status}.", what, owner, repo, (int)response.StatusCode);
        response.Dispose();
        return null;
    }

    /// <summary>GitHub rejects a deployment or status description over 140 characters with a 422, losing the whole report.</summary>
    private static string TruncateStatusDescription(string description)
    {
        if (description.Length <= MaxStatusDescriptionLength)
        {
            return description;
        }

        // Never cut between the two halves of a surrogate pair: a lone surrogate is invalid in the JSON body.
        var length = char.IsHighSurrogate(description[MaxStatusDescriptionLength - 1])
            ? MaxStatusDescriptionLength - 1
            : MaxStatusDescriptionLength;
        return description[..length];
    }

    private const int MaxStatusDescriptionLength = 140;

    private static string NormalizeContentPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path is "." or "/")
        {
            return string.Empty;
        }

        return path.Trim().Trim('/');
    }

    private static void EnsureGitHubSuccess(HttpResponseMessage response) => GitHubErrors.EnsureSuccess(response);

    private static void EnsureGitHubAuthorized(HttpResponseMessage response) => GitHubErrors.EnsureAuthorized(response);

    internal static HttpRequestMessage CreateAuthorizedRequest(HttpMethod method, string url, string accessToken)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Headers.UserAgent.ParseAdd("DeployAI");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return request;
    }
}
