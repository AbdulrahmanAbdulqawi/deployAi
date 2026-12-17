using DeployAI.Core.Detection;
using DeployAI.Core.Exceptions;
using DeployAI.Infrastructure.Detection;
using DeployAI.Infrastructure.GitHub;

namespace DeployAI.Api.Services.Detection;

/// <summary>
/// Puts the <c>(repo, sha)</c> snapshot cache in front of <see cref="RepositorySnapshotService"/>
/// (doc 14 §3.1): pin the ref to a commit, and only on a miss list the tree and batch-read the
/// manifests.
/// </summary>
/// <remarks>
/// <para>
/// Every plan and every deploy re-read the same commit from GitHub — about 25 requests for one
/// deployment plan and 30–40 for one server deploy (<c>docs/research/deployat-current-detection.md</c>
/// §4) — though a commit's tree can never change. A hit costs one request: the ref lookup, or for a
/// full SHA a root listing.
/// </para>
/// <para>
/// A hit is never served on the strength of the key alone. The cache is shared by every DeployAI user
/// and a private repository's snapshot carries its <c>appsettings*.json</c>; before the cache, every
/// scan listed the tree with the caller's own token, so a caller who could not see the repository got
/// GitHub's 404. A SHA is not a credential. A ref lookup already runs with the caller's token and
/// answers 404 to a caller who cannot see the repository; a full SHA needs no lookup, so the commit's
/// root is listed with the caller's token instead — one small request, and the same
/// <c>github_tree_not_found</c> the uncached read gives that caller.
/// </para>
/// <para>
/// A snapshot that could not read a file because the read failed or ran out of budget is not cached.
/// Those are facts about one attempt, not about the commit; stored, "could not look" would become
/// the permanent answer for that commit and every later scan would be blind in the same place
/// without trying again. A truncated listing, a submodule, a binary or an oversized file is the same
/// on every attempt, so those are cached — the snapshot keeps saying it could not see them.
/// </para>
/// <para>
/// The cache is an optimisation: when the store itself fails, the scan reads GitHub as it did before
/// the cache existed rather than failing.
/// </para>
/// </remarks>
public sealed class CachingRepositorySnapshotSource : IRepositorySnapshotSource
{
    private readonly RepositorySnapshotService _inner;
    private readonly IGitHubTreeReader _reader;
    private readonly IRepositorySnapshotStore _store;
    private readonly ILogger<CachingRepositorySnapshotSource> _logger;

    public CachingRepositorySnapshotSource(
        RepositorySnapshotService inner,
        IGitHubTreeReader reader,
        IRepositorySnapshotStore store,
        ILogger<CachingRepositorySnapshotSource> logger)
    {
        _inner = inner;
        _reader = reader;
        _store = store;
        _logger = logger;
    }

    public async Task<RepositorySnapshot> GetAsync(RepositorySnapshotRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var (token, owner, repo, gitRef) = (request.AccessToken, request.Owner, request.Repo, request.GitRef);

        // A full SHA already names the commit and needs no lookup — but then nothing has yet shown this
        // caller's token to GitHub, which a hit must do before it is served (see remarks).
        string sha;
        var refRequests = 0;
        var isFullSha = IsFullSha(gitRef);
        if (isFullSha)
        {
            sha = gitRef.ToLowerInvariant();
        }
        else
        {
            refRequests = 1;
            sha = await _reader.ResolveCommitShaAsync(token, owner, repo, gitRef, ct)
                ?? throw new DeployAIException(GitHubErrorCodes.RefNotFound, $"We couldn't find '{gitRef}' in {owner}/{repo}.");
        }

        var cached = await FindCachedAsync(owner, repo, sha, ct);
        if (cached is not null)
        {
            if (isFullSha)
            {
                // Throws github_tree_not_found for a token that cannot see the repository or commit.
                await _reader.GetTreeAsync(token, owner, repo, sha, recursive: false, ct);
                refRequests = 1;
            }

            // Owner and repo as this caller named them: the stored copy has the casing of whoever
            // scanned the commit first.
            return cached with { Owner = owner, Repo = repo, RequestedRef = gitRef, RequestsSpent = refRequests };
        }

        // Already pinned: the inner service reads at this SHA without resolving it again.
        var snapshot = await _inner.GetAsync(request with { GitRef = sha }, ct);
        snapshot = snapshot with { RequestedRef = gitRef, RequestsSpent = snapshot.RequestsSpent + refRequests };

        var transient = snapshot.Unreadable.FirstOrDefault(u => IsAboutThisAttempt(u.Reason));
        if (transient is not null)
        {
            _logger.LogInformation(
                "Snapshot of {Owner}/{Repo}@{Sha} not cached: {Path} was {Reason}, which another attempt may not repeat",
                owner, repo, sha, transient.Path, transient.Reason);
            return snapshot;
        }

        try
        {
            await _store.SaveAsync(snapshot, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not cache the snapshot of {Owner}/{Repo}@{Sha}; the next scan will read GitHub again", owner, repo, sha);
        }

        return snapshot;
    }

    private async Task<RepositorySnapshot?> FindCachedAsync(string owner, string repo, string sha, CancellationToken ct)
    {
        try
        {
            return await _store.FindAsync(owner, repo, sha, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Snapshot cache unavailable for {Owner}/{Repo}@{Sha}; reading GitHub", owner, repo, sha);
            return null;
        }
    }

    /// <summary>
    /// Reasons a path was unreadable that describe one attempt rather than the commit. Listed as the
    /// exceptions, not the rule, so a reason added later is cached only once someone has decided it
    /// is a property of the commit — the safe direction for an absence to fail in.
    /// </summary>
    private static bool IsAboutThisAttempt(UnreadableReason reason) => reason switch
    {
        UnreadableReason.TreeTruncated or UnreadableReason.Submodule or UnreadableReason.TooLarge or UnreadableReason.Binary => false,
        _ => true,
    };

    private static bool IsFullSha(string gitRef) =>
        gitRef.Length == 40 && gitRef.All(char.IsAsciiHexDigit);
}
