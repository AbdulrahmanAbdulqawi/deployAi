using DeployAI.Core.Detection;
using DeployAI.Core.Exceptions;
using DeployAI.Infrastructure.GitHub;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace DeployAI.Tests.Integration;

/// <summary>
/// The snapshot cache as the application wires it: <see cref="IRepositorySnapshotSource"/> resolved
/// from the real container, over the real store and database, with only GitHub faked.
/// </summary>
/// <remarks>
/// Every plan and every deploy used to re-read the same commit from GitHub file by file — 25 requests
/// for a plan, 30–40 for a server deploy — though a commit's tree can never change. Doc 14 §3.1: pin
/// the ref to a SHA, and only on a miss for (repo, SHA) list the tree and batch-read the manifests.
/// The counts here are GitHub calls, the cost the cache exists to stop paying.
/// </remarks>
public class RepositorySnapshotCacheTests : IClassFixture<DeployAIWebApplicationFactory>
{
    private const string Sha = "89abcdef0123456789abcdef0123456789abcdef";

    private readonly DeployAIWebApplicationFactory _factory;

    public RepositorySnapshotCacheTests(DeployAIWebApplicationFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task ASecondScanOfTheSameCommit_CostsOnlyTheRefLookup_AndReturnsTheSameSnapshot()
    {
        var github = new CountingTreeReader();
        var (app, repo) = Arrange(github);

        var first = await GetAsync(app, repo, "main");
        Assert.Equal(1, github.RefLookups);
        Assert.Equal(1, github.TreeListings);
        Assert.Equal(1, github.BatchReads);
        Assert.Equal(3, first.RequestsSpent);
        Assert.Equal("main", first.RequestedRef);
        Assert.Equal(Sha, first.CommitSha);
        Assert.Equal("""{"name":"web"}""", first.Files["package.json"].Text);

        github.Reset();
        var second = await GetAsync(app, repo, "main");
        Assert.Equal(1, github.RefLookups);
        Assert.Equal(0, github.TreeListings);
        Assert.Equal(0, github.BatchReads);
        Assert.Equal(1, second.RequestsSpent);
        Assert.Equal("main", second.RequestedRef);
        Assert.Equal(Comparable(first), Comparable(second));
        Assert.Equal(first.Tree.Entries, second.Tree.Entries);
        Assert.Equal(first.Unreadable, second.Unreadable);
    }

    [Fact]
    public async Task AScanByFullSha_OfACachedCommit_CostsOneAccessCheck_AndNoTreeOrBatchRead()
    {
        var github = new CountingTreeReader();
        var (app, repo) = Arrange(github);
        var first = await GetAsync(app, repo, "main");

        github.Reset();
        var bySha = await GetAsync(app, repo, Sha.ToUpperInvariant());

        // A full SHA needs no ref lookup, but the cache is shared by every user: the caller's own
        // token still has to be shown to GitHub once before a stored snapshot is handed over.
        Assert.Equal(0, github.RefLookups);
        Assert.Equal(1, github.RootListings);
        Assert.Equal(0, github.TreeListings);
        Assert.Equal(0, github.BatchReads);
        Assert.Equal(1, bySha.RequestsSpent);
        Assert.Equal(Sha.ToUpperInvariant(), bySha.RequestedRef);
        Assert.Equal(Comparable(first), Comparable(bySha));
    }

    [Fact]
    public async Task ACallerWhoCannotSeeTheRepository_IsNotServedItsCachedSnapshot_BySha()
    {
        // The cache is keyed on (repo, sha) and shared by every DeployAI user. Before it existed, every
        // scan listed the tree with the caller's own token, so a user without access got GitHub's 404.
        // A cached private snapshot holds appsettings*.json contents; a SHA is not a credential.
        var github = new CountingTreeReader();
        var (app, repo) = Arrange(github);
        await GetAsync(app, repo, "main");

        var exception = await Assert.ThrowsAsync<DeployAIException>(
            () => GetAsync(app, repo, Sha, token: CountingTreeReader.StrangerToken));

        Assert.Equal(GitHubErrorCodes.TreeNotFound, exception.ErrorCode);
    }

    [Fact]
    public async Task ACallerWhoCannotSeeTheRepository_IsNotServedItsCachedSnapshot_ByBranch()
    {
        var github = new CountingTreeReader();
        var (app, repo) = Arrange(github);
        await GetAsync(app, repo, "main");

        var exception = await Assert.ThrowsAsync<DeployAIException>(
            () => GetAsync(app, repo, "main", token: CountingTreeReader.StrangerToken));

        Assert.Equal(GitHubErrorCodes.RefNotFound, exception.ErrorCode);
    }

    [Fact]
    public async Task ARepoNameInAnotherCase_HitsTheSameCacheEntry()
    {
        var github = new CountingTreeReader();
        var (app, repo) = Arrange(github);
        await GetAsync(app, repo, "main");

        github.Reset();
        var upper = await GetAsync(app, repo.ToUpperInvariant(), "main", owner: "ACME");

        Assert.Equal(0, github.TreeListings);
        Assert.Equal(0, github.BatchReads);
        // The hit describes the repository as this caller named it, not as whoever scanned it first.
        Assert.Equal("ACME", upper.Owner);
        Assert.Equal(repo.ToUpperInvariant(), upper.Repo);
    }

    [Fact]
    public async Task ASnapshotWithAFailedRead_IsNotCached_SoTheNextScanReadsAgain()
    {
        // A read that failed is "could not look", not a property of the commit. Cached, it would
        // become the permanent answer for that commit, and every later scan would be blind in the
        // same place without ever trying again.
        var github = new CountingTreeReader { FailReads = true };
        var (app, repo) = Arrange(github);

        var first = await GetAsync(app, repo, "main");
        Assert.Contains(first.Unreadable, u => u.Path == "package.json" && u.Reason == UnreadableReason.ReadFailed);

        github.Reset();
        github.FailReads = false;
        var second = await GetAsync(app, repo, "main");

        Assert.Equal(1, github.TreeListings);
        Assert.Equal(1, github.BatchReads);
        Assert.DoesNotContain(second.Unreadable, u => u.Reason == UnreadableReason.ReadFailed);
        Assert.Equal("""{"name":"web"}""", second.Files["package.json"].Text);

        // Now that it read cleanly, it is cached.
        github.Reset();
        await GetAsync(app, repo, "main");
        Assert.Equal(0, github.TreeListings);
    }

    [Fact]
    public async Task ASnapshotWithACommitProperty_LikeABinaryFile_IsCached()
    {
        var github = new CountingTreeReader { BinaryPackageJson = true };
        var (app, repo) = Arrange(github);

        var first = await GetAsync(app, repo, "main");
        Assert.Contains(first.Unreadable, u => u.Path == "package.json" && u.Reason == UnreadableReason.Binary);

        github.Reset();
        var second = await GetAsync(app, repo, "main");
        Assert.Equal(0, github.TreeListings);
        Assert.Equal(first.Unreadable, second.Unreadable);
    }

    [Fact]
    public async Task AnUnknownRef_IsGithubRefNotFound_AndNothingIsCached()
    {
        var github = new CountingTreeReader();
        var (app, repo) = Arrange(github);

        var exception = await Assert.ThrowsAsync<DeployAIException>(() => GetAsync(app, repo, "feature/gone"));

        Assert.Equal(GitHubErrorCodes.RefNotFound, exception.ErrorCode);
        Assert.Equal(0, github.TreeListings);
    }

    [Fact]
    public async Task AStoreThatFails_DegradesToReadingGitHub_RatherThanFailingTheScan()
    {
        var github = new CountingTreeReader();
        var app = _factory.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.RemoveAll<IGitHubTreeReader>();
            services.AddSingleton<IGitHubTreeReader>(github);
            services.RemoveAll<IRepositorySnapshotStore>();
            services.AddScoped<IRepositorySnapshotStore, ThrowingStore>();
        }));
        var repo = UniqueRepo();

        var first = await GetAsync(app, repo, "main");
        var second = await GetAsync(app, repo, "main");

        Assert.Equal(Sha, first.CommitSha);
        Assert.Equal(Sha, second.CommitSha);
        Assert.Equal(2, github.TreeListings);
    }

    // ---- plumbing -----------------------------------------------------------------------------

    private (Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> App, string Repo) Arrange(CountingTreeReader github)
    {
        var app = _factory.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.RemoveAll<IGitHubTreeReader>();
            services.AddSingleton<IGitHubTreeReader>(github);
        }));
        // The in-memory database is shared by every test using the factory: a repository per test
        // keeps one test's cache entry from being another's hit.
        return (app, UniqueRepo());
    }

    private static string UniqueRepo() => "repo-" + Guid.NewGuid().ToString("N")[..12];

    /// <summary>One scan, in its own scope, as one HTTP request would make it.</summary>
    private static async Task<RepositorySnapshot> GetAsync(
        Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> app, string repo, string gitRef,
        string token = "token", string owner = "Acme")
    {
        using var scope = app.Services.CreateScope();
        var source = scope.ServiceProvider.GetRequiredService<IRepositorySnapshotSource>();
        return await source.GetAsync(new RepositorySnapshotRequest(token, owner, repo, gitRef), CancellationToken.None);
    }

    /// <summary>The snapshot's content, without the two fields that describe this call rather than the commit.</summary>
    private static string Comparable(RepositorySnapshot s) =>
        DetectionJson.SerializeSnapshot(s with { RequestedRef = null, RequestsSpent = 0 });

    /// <summary>
    /// A private repository with a root <c>package.json</c> and a <c>Dockerfile</c> at <see cref="Sha"/>,
    /// counting every call that would reach GitHub. <see cref="StrangerToken"/> cannot see it and gets
    /// GitHub's answers for that: a 404 on the ref, <c>github_tree_not_found</c> on the tree.
    /// </summary>
    private sealed class CountingTreeReader : IGitHubTreeReader
    {
        public const string StrangerToken = "someone-elses-token";

        private int _refLookups, _shaLookups, _treeListings, _rootListings, _batchReads;

        public bool FailReads { get; set; }
        public bool BinaryPackageJson { get; init; }

        public int RefLookups => _refLookups;
        /// <summary>Recursive listings: the whole tree, what a miss costs.</summary>
        public int TreeListings => _treeListings;
        /// <summary>Non-recursive listings: the root alone, the cheapest proof the token can see the commit.</summary>
        public int RootListings => _rootListings;
        public int BatchReads => _batchReads;

        public void Reset()
        {
            _refLookups = 0;
            _shaLookups = 0;
            _treeListings = 0;
            _rootListings = 0;
            _batchReads = 0;
        }

        public Task<string?> ResolveCommitShaAsync(string accessToken, string owner, string repo, string gitRef, CancellationToken cancellationToken)
        {
            // Like the real reader, a full SHA is answered without a request: not a ref lookup.
            if (gitRef.Length == 40 && gitRef.All(char.IsAsciiHexDigit))
            {
                Interlocked.Increment(ref _shaLookups);
                return Task.FromResult<string?>(gitRef.ToLowerInvariant());
            }

            Interlocked.Increment(ref _refLookups);
            return Task.FromResult(gitRef == "main" && accessToken != StrangerToken ? Sha : null);
        }

        public Task<GitHubTreeListing> GetTreeAsync(string accessToken, string owner, string repo, string treeish, bool recursive, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref recursive ? ref _treeListings : ref _rootListings);
            Assert.Equal(Sha, treeish);
            if (accessToken == StrangerToken)
                throw new DeployAIException(GitHubErrorCodes.TreeNotFound, "That commit could not be found in the repository.");

            return Task.FromResult(new GitHubTreeListing(Sha,
            [
                new GitHubTreeListingEntry("package.json", "100644", GitHubTreeEntryType.Blob, "blob-pkg", 14),
                new GitHubTreeListingEntry("Dockerfile", "100644", GitHubTreeEntryType.Blob, "blob-docker", 20),
                new GitHubTreeListingEntry("src", "040000", GitHubTreeEntryType.Tree, "tree-src", null),
                new GitHubTreeListingEntry("src/index.ts", "100644", GitHubTreeEntryType.Blob, "blob-index", 50),
            ], Truncated: false));
        }

        public Task<GitHubBlobBatch> ReadTextFilesAsync(string accessToken, string owner, string repo, string commitSha, IReadOnlyList<string> paths, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _batchReads);
            Assert.Equal(Sha, commitSha);
            var reads = paths.Select(p => p switch
            {
                _ when FailReads && p == "package.json" =>
                    new GitHubBlobRead(p, null, null, GitHubBlobReadOutcome.Failed, "GraphQL timed out"),
                _ when BinaryPackageJson && p == "package.json" =>
                    new GitHubBlobRead(p, null, 14, GitHubBlobReadOutcome.Binary, null),
                "package.json" => new GitHubBlobRead(p, """{"name":"web"}""", 14, GitHubBlobReadOutcome.Read, null),
                _ => new GitHubBlobRead(p, "FROM node:20", 12, GitHubBlobReadOutcome.Read, null),
            }).ToList();
            return Task.FromResult(new GitHubBlobBatch(reads, 1));
        }
    }

    private sealed class ThrowingStore : IRepositorySnapshotStore
    {
        public Task<RepositorySnapshot?> FindAsync(string owner, string repo, string commitSha, CancellationToken ct) =>
            throw new InvalidOperationException("database unavailable");

        public Task SaveAsync(RepositorySnapshot snapshot, CancellationToken ct) =>
            throw new InvalidOperationException("database unavailable");

        public Task<DetectionResult?> FindDetectionAsync(string owner, string repo, string commitSha, int pipelineVersion, CancellationToken ct) =>
            throw new InvalidOperationException("database unavailable");

        public Task SaveDetectionAsync(string owner, string repo, string commitSha, DetectionResult result, CancellationToken ct) =>
            throw new InvalidOperationException("database unavailable");

        public Task<int> PruneAsync(DateTimeOffset unusedSince, CancellationToken ct) =>
            throw new InvalidOperationException("database unavailable");
    }
}
