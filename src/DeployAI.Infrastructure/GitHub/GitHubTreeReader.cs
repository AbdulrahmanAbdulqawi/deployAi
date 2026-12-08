using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using DeployAI.Core.Exceptions;

namespace DeployAI.Infrastructure.GitHub;

/// <summary>What a git tree entry points at.</summary>
public enum GitHubTreeEntryType
{
    Blob,
    Tree,
    /// <summary>A submodule: a pointer into another repository, unreadable from this one — not an empty directory.</summary>
    Commit,
    Other
}

/// <summary>One path in a git tree. <see cref="Size"/> is set for blobs only.</summary>
public sealed record GitHubTreeListingEntry(string Path, string Mode, GitHubTreeEntryType Type, string Sha, long? Size);

/// <summary>
/// A git tree listing. <see cref="Truncated"/> means GitHub stopped short (100,000 entries or 7 MB):
/// the listing is then incomplete, and absence from it is not proof of absence.
/// </summary>
public sealed record GitHubTreeListing(string Sha, IReadOnlyList<GitHubTreeListingEntry> Entries, bool Truncated);

public enum GitHubBlobReadOutcome
{
    /// <summary>The text was read.</summary>
    Read,
    /// <summary>No object exists at that path at that commit.</summary>
    Missing,
    /// <summary>The object exists and is not text.</summary>
    Binary,
    /// <summary>The object exists and GitHub would not return all of it.</summary>
    TooLarge,
    /// <summary>The read itself failed: nothing is known about the path. Never treat as absent.</summary>
    Failed
}

public sealed record GitHubBlobRead(string Path, string? Text, long? ByteSize, GitHubBlobReadOutcome Outcome, string? Error);

/// <summary>The files a batch read returned, in the order asked, and the HTTP requests it cost.</summary>
public sealed record GitHubBlobBatch(IReadOnlyList<GitHubBlobRead> Files, int Requests);

/// <summary>
/// The reads a repository snapshot is built from: pin a ref to a commit, list the whole tree in one
/// call, and read many small files in one GraphQL round trip — strategy C of
/// docs/research/detection-and-root-resolution.md §5.2, roughly 3-4 requests where a contents-API
/// walk costs 150-400.
/// </summary>
public interface IGitHubTreeReader
{
    /// <summary>
    /// The commit SHA <paramref name="gitRef"/> names. A full 40-character SHA is returned as-is
    /// (lowercased) without a request, so it is not checked to exist.
    /// </summary>
    /// <returns>
    /// Null when GitHub answered 404 or 422. GitHub sends 404 both for a ref that does not exist and
    /// for a private repository the token cannot see, so null alone is not proof the branch was
    /// deleted: establish that the repository is readable before saying so.
    /// </returns>
    Task<string?> ResolveCommitShaAsync(string accessToken, string owner, string repo, string gitRef, CancellationToken cancellationToken);

    /// <summary>
    /// Lists the tree <paramref name="treeish"/> names, the whole subtree when
    /// <paramref name="recursive"/>. Throws <c>github_tree_not_found</c> on 404 or 422, which covers
    /// both a commit that no longer exists and a repository the token cannot see.
    /// </summary>
    Task<GitHubTreeListing> GetTreeAsync(string accessToken, string owner, string repo, string treeish, bool recursive, CancellationToken cancellationToken);

    /// <summary>
    /// Reads every path at <paramref name="commitSha"/>, reporting per path whether it was read,
    /// missing, binary, too large, or could not be read. Failures that are about the token or the
    /// repository rather than any one file throw: an expired token, a rate limit, and a repository
    /// GitHub will not resolve (<c>github_repository_not_found</c>, or <c>github_access_denied</c>).
    /// </summary>
    /// <remarks>
    /// Pass only a SHA a tree call has already confirmed. GitHub answers an expression on a commit
    /// that does not exist exactly as it answers a path that does not exist, so an unknown SHA reads
    /// as every path <see cref="GitHubBlobReadOutcome.Missing"/>. The same holds when GraphQL is down
    /// and the REST fallback runs against a repository the token cannot see: every contents read is
    /// a 404. Confirming the SHA first (which also proves the repository readable) is what makes
    /// Missing mean absent.
    /// </remarks>
    Task<GitHubBlobBatch> ReadTextFilesAsync(string accessToken, string owner, string repo, string commitSha, IReadOnlyList<string> paths, CancellationToken cancellationToken);
}

public sealed partial class GitHubTreeReader : IGitHubTreeReader
{
    /// <summary>
    /// Expressions per GraphQL query. Each aliased object lookup is cheap in points, but a query's
    /// response holds every blob's text at once; 40 small manifests keeps it comfortably small while
    /// a typical monorepo's ~25 manifest-class files still fit in one round trip.
    /// </summary>
    internal const int MaxPathsPerQuery = 40;

    private const string GraphQlUrl = "https://api.github.com/graphql";

    private readonly HttpClient _httpClient;

    public GitHubTreeReader(HttpClient httpClient)
    {
        _httpClient = httpClient;
    }

    public async Task<string?> ResolveCommitShaAsync(
        string accessToken,
        string owner,
        string repo,
        string gitRef,
        CancellationToken cancellationToken)
    {
        if (FullSha().IsMatch(gitRef))
        {
            return gitRef.ToLowerInvariant();
        }

        var url = $"{RepoUrl(owner, repo)}/commits/{Uri.EscapeDataString(gitRef)}";
        using var request = GitHubService.CreateAuthorizedRequest(HttpMethod.Get, url, accessToken);
        // The sha media type answers with the bare SHA as the body: no commit JSON, files or stats.
        request.Headers.Accept.Clear();
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github.sha"));

        using var response = await _httpClient.SendAsync(request, cancellationToken);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.UnprocessableEntity)
        {
            return null;
        }

        GitHubErrors.EnsureSuccess(response);
        var sha = (await response.Content.ReadAsStringAsync(cancellationToken)).Trim();
        return sha.Length == 0 ? null : sha.ToLowerInvariant();
    }

    public async Task<GitHubTreeListing> GetTreeAsync(
        string accessToken,
        string owner,
        string repo,
        string treeish,
        bool recursive,
        CancellationToken cancellationToken)
    {
        var url = $"{RepoUrl(owner, repo)}/git/trees/{Uri.EscapeDataString(treeish)}{(recursive ? "?recursive=1" : string.Empty)}";
        using var request = GitHubService.CreateAuthorizedRequest(HttpMethod.Get, url, accessToken);
        using var response = await _httpClient.SendAsync(request, cancellationToken);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.UnprocessableEntity)
        {
            // Said as what it is: a pinned commit that no longer exists is not GitHub being
            // unreachable. GitHub's 404 cannot tell a force-pushed-away commit from a private
            // repository the token lost access to, so the message names both.
            throw new DeployAIException(
                GitHubErrorCodes.TreeNotFound,
                "That commit could not be found in the repository. It may have been removed by a force-push, "
                + "or your GitHub account may no longer have access to the repository.");
        }

        GitHubErrors.EnsureSuccess(response);
        var payload = await response.Content.ReadFromJsonAsync<TreePayload>(cancellationToken)
            ?? throw GitHubErrors.Unavailable();

        var entries = (payload.Tree ?? [])
            .Select(entry => new GitHubTreeListingEntry(
                entry.Path,
                entry.Mode ?? string.Empty,
                ParseEntryType(entry.Type),
                entry.Sha ?? string.Empty,
                entry.Size))
            .ToList();

        return new GitHubTreeListing(payload.Sha ?? treeish, entries, payload.Truncated);
    }

    public async Task<GitHubBlobBatch> ReadTextFilesAsync(
        string accessToken,
        string owner,
        string repo,
        string commitSha,
        IReadOnlyList<string> paths,
        CancellationToken cancellationToken)
    {
        var results = new List<GitHubBlobRead>(paths.Count);
        var requests = 0;

        foreach (var chunk in paths.Chunk(MaxPathsPerQuery))
        {
            requests++;
            var chunkResults = await ReadChunkViaGraphQlAsync(accessToken, owner, repo, commitSha, chunk, cancellationToken);
            if (chunkResults is null)
            {
                // GraphQL itself was unavailable (5xx, 404, a plain 403, a query-level failure).
                // Strategy C's fallback: the same reads over REST, one request per path, each counted.
                chunkResults = [];
                foreach (var path in chunk)
                {
                    requests++;
                    chunkResults.Add(await ReadViaRestAsync(accessToken, owner, repo, commitSha, path, cancellationToken));
                }
            }

            results.AddRange(chunkResults);
        }

        return new GitHubBlobBatch(results, requests);
    }

    /// <summary>Null when the query as a whole failed in a way the REST fallback can work around.</summary>
    private async Task<List<GitHubBlobRead>?> ReadChunkViaGraphQlAsync(
        string accessToken,
        string owner,
        string repo,
        string commitSha,
        IReadOnlyList<string> chunk,
        CancellationToken cancellationToken)
    {
        // Every expression travels as a variable, never interpolated into the query text: a path is
        // user data, and one containing a quote or a backslash would otherwise break the document.
        var query = new StringBuilder("query($owner:String!,$name:String!");
        var variables = new Dictionary<string, string> { ["owner"] = owner, ["name"] = repo };
        for (var i = 0; i < chunk.Count; i++)
        {
            query.Append(",$e").Append(i).Append(":String!");
            variables["e" + i] = $"{commitSha}:{chunk[i]}";
        }

        query.Append("){repository(owner:$owner,name:$name){");
        for (var i = 0; i < chunk.Count; i++)
        {
            query.Append('f').Append(i).Append(":object(expression:$e").Append(i)
                .Append("){... on Blob{text byteSize isBinary isTruncated}} ");
        }

        query.Append("}}");

        using var request = GitHubService.CreateAuthorizedRequest(HttpMethod.Post, GraphQlUrl, accessToken);
        request.Content = JsonContent.Create(new { query = query.ToString(), variables });

        using var response = await _httpClient.SendAsync(request, cancellationToken);
        // Token-level failures (expired, throttled) are not GraphQL being unavailable: the REST
        // fallback would fail the same way, path by path, so they throw here. A plain 403 is not
        // one of them: it can be the GraphQL endpoint alone refusing, and the REST reads find out.
        ThrowIfTokenLevelFailure(response);

        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        using var document = await JsonDocument.ParseAsync(
            await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
        var root = document.RootElement;

        var aliasErrors = new Dictionary<string, string>(StringComparer.Ordinal);
        string? repositoryErrorType = null;
        var repositoryErrored = false;
        if (root.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array)
        {
            foreach (var error in errors.EnumerateArray())
            {
                // GraphQL reports its rate limit as HTTP 200 with a typed error, not a status.
                if (error.TryGetProperty("type", out var type) && type.GetString() == "RATE_LIMITED")
                {
                    throw GitHubErrors.RateLimited();
                }

                if (IsRepositoryLevel(error))
                {
                    repositoryErrored = true;
                    repositoryErrorType = error.TryGetProperty("type", out var repositoryType) ? repositoryType.GetString() : null;
                    continue;
                }

                var alias = AliasOf(error);
                if (alias is not null)
                {
                    aliasErrors[alias] = error.TryGetProperty("message", out var message)
                        ? message.GetString() ?? "GitHub could not read this file."
                        : "GitHub could not read this file.";
                }
            }
        }

        var hasData = root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object;
        if (repositoryErrored
            || (hasData && (!data.TryGetProperty("repository", out var unresolved) || unresolved.ValueKind != JsonValueKind.Object)))
        {
            // The repository itself was not resolved — GitHub's answer for a private repository
            // the token cannot see. Falling back to REST here turned "could not look" into "found
            // nothing": every contents read is a 404 too, and each one came back Missing.
            throw repositoryErrorType == "FORBIDDEN" ? GitHubErrors.AccessDenied() : GitHubErrors.RepositoryNotFound();
        }

        if (!hasData)
        {
            // The query as a whole failed with nothing said about the repository: there is nothing
            // per path to report, so let the REST reads find out.
            return null;
        }

        var repository = data.GetProperty("repository");

        var results = new List<GitHubBlobRead>(chunk.Count);
        for (var i = 0; i < chunk.Count; i++)
        {
            var alias = "f" + i;
            var path = chunk[i];
            if (aliasErrors.TryGetValue(alias, out var aliasError))
            {
                results.Add(new GitHubBlobRead(path, null, null, GitHubBlobReadOutcome.Failed, aliasError));
                continue;
            }

            if (!repository.TryGetProperty(alias, out var blob) || blob.ValueKind == JsonValueKind.Null)
            {
                results.Add(new GitHubBlobRead(path, null, null, GitHubBlobReadOutcome.Missing, null));
                continue;
            }

            long? byteSize = blob.TryGetProperty("byteSize", out var size) && size.ValueKind == JsonValueKind.Number
                ? size.GetInt64()
                : null;

            if (!blob.TryGetProperty("isBinary", out _))
            {
                // The expression named a tree or a submodule commit, which the Blob fragment does
                // not select: there is no file at this path.
                results.Add(new GitHubBlobRead(path, null, null, GitHubBlobReadOutcome.Missing, null));
                continue;
            }

            if (IsTrue(blob, "isBinary"))
            {
                results.Add(new GitHubBlobRead(path, null, byteSize, GitHubBlobReadOutcome.Binary, null));
                continue;
            }

            if (IsTrue(blob, "isTruncated"))
            {
                results.Add(new GitHubBlobRead(path, null, byteSize, GitHubBlobReadOutcome.TooLarge, null));
                continue;
            }

            var text = blob.TryGetProperty("text", out var textElement) ? textElement.GetString() : null;
            results.Add(new GitHubBlobRead(path, StripBom(text ?? string.Empty), byteSize, GitHubBlobReadOutcome.Read, null));
        }

        return results;
    }

    private async Task<GitHubBlobRead> ReadViaRestAsync(
        string accessToken,
        string owner,
        string repo,
        string commitSha,
        string path,
        CancellationToken cancellationToken)
    {
        var encodedPath = string.Join('/', path.Trim('/').Split('/').Select(Uri.EscapeDataString));
        var url = $"{RepoUrl(owner, repo)}/contents/{encodedPath}?ref={Uri.EscapeDataString(commitSha)}";
        using var request = GitHubService.CreateAuthorizedRequest(HttpMethod.Get, url, accessToken);
        using var response = await _httpClient.SendAsync(request, cancellationToken);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return new GitHubBlobRead(path, null, null, GitHubBlobReadOutcome.Missing, null);
        }

        // Token-level failures stop the batch; anything else, a plain 403 included, is this one
        // path's failure (detection-and-root-resolution.md test case 38).
        ThrowIfTokenLevelFailure(response);

        if (!response.IsSuccessStatusCode)
        {
            return new GitHubBlobRead(path, null, null, GitHubBlobReadOutcome.Failed,
                $"GitHub answered {(int)response.StatusCode} reading this file.");
        }

        RestFilePayload? payload;
        try
        {
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            if (document.RootElement.ValueKind == JsonValueKind.Array)
            {
                // A directory answers with an array: there is no file at this path.
                return new GitHubBlobRead(path, null, null, GitHubBlobReadOutcome.Missing, null);
            }

            payload = document.RootElement.Deserialize<RestFilePayload>();
        }
        catch (JsonException)
        {
            // A truncated or malformed body is a read that did not happen, not an absent file.
            return new GitHubBlobRead(path, null, null, GitHubBlobReadOutcome.Failed,
                "GitHub returned a response that could not be read.");
        }

        if (payload is null || !string.Equals(payload.Type, "file", StringComparison.OrdinalIgnoreCase))
        {
            return new GitHubBlobRead(path, null, payload?.Size, GitHubBlobReadOutcome.Missing, null);
        }

        // Above 1 MB the contents API returns the metadata with encoding "none" and no content.
        if (!string.Equals(payload.Encoding, "base64", StringComparison.OrdinalIgnoreCase) || payload.Content is null)
        {
            return new GitHubBlobRead(path, null, payload.Size, GitHubBlobReadOutcome.TooLarge, null);
        }

        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(payload.Content.Replace("\n", string.Empty, StringComparison.Ordinal));
        }
        catch (FormatException)
        {
            return new GitHubBlobRead(path, null, payload.Size, GitHubBlobReadOutcome.Failed, "GitHub returned content that could not be decoded.");
        }

        // The same test git uses: a NUL byte means binary.
        if (Array.IndexOf(bytes, (byte)0) >= 0)
        {
            return new GitHubBlobRead(path, null, bytes.LongLength, GitHubBlobReadOutcome.Binary, null);
        }

        return new GitHubBlobRead(path, StripBom(Encoding.UTF8.GetString(bytes)), bytes.LongLength, GitHubBlobReadOutcome.Read, null);
    }

    /// <summary>
    /// Throws for the failures that are about the token rather than the request: an expired token
    /// and a rate limit (429, or a 403 carrying GitHub's rate-limit headers). Anything else returns.
    /// </summary>
    private static void ThrowIfTokenLevelFailure(HttpResponseMessage response)
    {
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.TooManyRequests
            || GitHubErrors.IsRateLimited(response))
        {
            GitHubErrors.EnsureSuccess(response);
        }
    }

    /// <summary>True for an error whose path is exactly <c>["repository"]</c>: the repository itself, not one file in it.</summary>
    private static bool IsRepositoryLevel(JsonElement error)
        => error.TryGetProperty("path", out var path)
            && path.ValueKind == JsonValueKind.Array
            && path.GetArrayLength() == 1
            && path[0].ValueKind == JsonValueKind.String
            && path[0].GetString() == "repository";

    private static string RepoUrl(string owner, string repo)
        => $"https://api.github.com/repos/{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}";

    /// <summary>
    /// Strip a leading UTF-8 BOM, as <see cref="GitHubService.GetFileContentAsync"/> does: files
    /// written by Visual Studio or PowerShell carry one, and it breaks JSON parsing and prefix checks.
    /// </summary>
    private static string StripBom(string text) => text.Length > 0 && text[0] == '\uFEFF' ? text[1..] : text;

    private static bool IsTrue(JsonElement element, string property)
        => element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.True;

    /// <summary>The alias an error's path names (<c>["repository", "f3", ...]</c>), if any.</summary>
    private static string? AliasOf(JsonElement error)
    {
        if (!error.TryGetProperty("path", out var path) || path.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (var segment in path.EnumerateArray())
        {
            if (segment.ValueKind == JsonValueKind.String
                && segment.GetString() is { Length: > 1 } name
                && name[0] == 'f'
                && name[1..].All(char.IsAsciiDigit))
            {
                return name;
            }
        }

        return null;
    }

    private static GitHubTreeEntryType ParseEntryType(string? type) => type switch
    {
        "blob" => GitHubTreeEntryType.Blob,
        "tree" => GitHubTreeEntryType.Tree,
        "commit" => GitHubTreeEntryType.Commit,
        _ => GitHubTreeEntryType.Other
    };

    [GeneratedRegex("^[0-9a-fA-F]{40}$")]
    private static partial Regex FullSha();

    private sealed record TreePayload(
        [property: JsonPropertyName("sha")] string? Sha,
        [property: JsonPropertyName("tree")] List<TreeEntryPayload>? Tree,
        [property: JsonPropertyName("truncated")] bool Truncated);

    private sealed record TreeEntryPayload(
        [property: JsonPropertyName("path")] string Path,
        [property: JsonPropertyName("mode")] string? Mode,
        [property: JsonPropertyName("type")] string? Type,
        [property: JsonPropertyName("sha")] string? Sha,
        [property: JsonPropertyName("size")] long? Size);

    private sealed record RestFilePayload(
        [property: JsonPropertyName("type")] string? Type,
        [property: JsonPropertyName("encoding")] string? Encoding,
        [property: JsonPropertyName("content")] string? Content,
        [property: JsonPropertyName("size")] long? Size);
}
