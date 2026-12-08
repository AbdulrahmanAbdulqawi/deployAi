using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using DeployAI.Core.Detection;
using DeployAI.Core.Exceptions;
using DeployAI.Infrastructure;
using DeployAI.Infrastructure.Detection;
using DeployAI.Infrastructure.GitHub;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using RichardSzalay.MockHttp;

namespace DeployAI.Tests.Detection;

/// <summary>
/// The one component in detection that reads the repository (DD-2): pin the ref to a SHA, list the
/// tree once, read the manifests in a batch, and record — rather than paper over — everything it
/// could not see. A truncated listing or a submodule must never let a detector conclude "no app
/// here" (detection-and-root-resolution.md §6.4, fixtures 32 and 33).
/// </summary>
public class RepositorySnapshotServiceTests
{
    private const string Sha = "0123456789abcdef0123456789abcdef01234567";
    private static readonly DateTimeOffset Now = new(2026, 12, 8, 15, 30, 0, TimeSpan.Zero);

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static RepositorySnapshotRequest Request(string gitRef = "main") => new("token", "o", "r", gitRef);

    private static GitHubTreeListingEntry Blob(string path, long size = 100, string? sha = null) =>
        new(path, "100644", GitHubTreeEntryType.Blob, sha ?? "blob-" + path, size);

    private static GitHubTreeListingEntry Tree(string path, string? sha = null) =>
        new(path, "040000", GitHubTreeEntryType.Tree, sha ?? "tree-" + path, null);

    private static GitHubTreeListingEntry Commit(string path) =>
        new(path, "160000", GitHubTreeEntryType.Commit, "commit-" + path, null);

    private static GitHubTreeListing Listing(bool truncated, params GitHubTreeListingEntry[] entries) =>
        new(Sha, entries, truncated);

    /// <summary>A reader on <paramref name="gitRef"/> whose recursive listing at the SHA is <paramref name="tree"/>.</summary>
    private static Mock<IGitHubTreeReader> Reader(GitHubTreeListing tree, string gitRef = "main")
    {
        var reader = new Mock<IGitHubTreeReader>(MockBehavior.Strict);
        reader.Setup(r => r.ResolveCommitShaAsync("token", "o", "r", gitRef, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Sha);
        reader.Setup(r => r.GetTreeAsync("token", "o", "r", Sha, true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(tree);
        return reader;
    }

    /// <summary>Every path read successfully as "content of {path}", in one request.</summary>
    private static void ReadsEverything(Mock<IGitHubTreeReader> reader, int requests = 1) =>
        reader.Setup(r => r.ReadTextFilesAsync("token", "o", "r", Sha, It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, string _, string _, string _, IReadOnlyList<string> paths, CancellationToken _) =>
                new GitHubBlobBatch(
                    paths.Select(p => new GitHubBlobRead(p, "content of " + p, ("content of " + p).Length, GitHubBlobReadOutcome.Read, null)).ToList(),
                    requests));

    private static RepositorySnapshotService Service(Mock<IGitHubTreeReader> reader) => new(reader.Object, new FixedClock(Now));

    // ---- the ref ------------------------------------------------------------------------------

    [Fact]
    public async Task AnUnknownRef_IsGithubRefNotFound_AndNothingElseIsRead()
    {
        var reader = new Mock<IGitHubTreeReader>(MockBehavior.Strict);
        reader.Setup(r => r.ResolveCommitShaAsync("token", "o", "r", "feature/gone", It.IsAny<CancellationToken>()))
            .ReturnsAsync((string?)null);

        var exception = await Assert.ThrowsAsync<DeployAIException>(() =>
            Service(reader).GetAsync(Request("feature/gone"), CancellationToken.None));

        Assert.Equal("github_ref_not_found", exception.ErrorCode);
        Assert.Equal("We couldn't find 'feature/gone' in o/r.", exception.Message);
        reader.Verify(r => r.GetTreeAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ---- the tree -----------------------------------------------------------------------------

    [Fact]
    public async Task TreeEntries_AreMapped_WithSizesAndBlobShas_AtTheResolvedCommit()
    {
        var reader = Reader(Listing(false,
            Blob("package.json", 120, "aaa"),
            Tree("apps"),
            Tree("apps/web"),
            Blob("apps/web/index.ts", 50, "bbb")));
        ReadsEverything(reader);

        var snapshot = await Service(reader).GetAsync(Request(), CancellationToken.None);

        Assert.Equal("o", snapshot.Owner);
        Assert.Equal("r", snapshot.Repo);
        Assert.Equal("main", snapshot.RequestedRef);
        Assert.Equal(Sha, snapshot.CommitSha);
        Assert.Equal(Now, snapshot.TakenAt);
        Assert.False(snapshot.Truncated);
        Assert.Empty(snapshot.Unreadable);

        Assert.Equal(new PathEntry("package.json", PathEntryKind.File, 120, "aaa"), snapshot.Tree.Entries.Single(e => e.Path == "package.json"));
        Assert.Equal(new PathEntry("apps/web/index.ts", PathEntryKind.File, 50, "bbb"), snapshot.Tree.Entries.Single(e => e.Path == "apps/web/index.ts"));
        Assert.Equal(PathEntryKind.Directory, snapshot.Tree.KindOf("apps/web"));

        // Only the manifest was read; the source file is known from the listing alone.
        Assert.Equal("content of package.json", snapshot.Files["package.json"].Text);
        Assert.Equal(PathState.FileRead, snapshot.Lookup("package.json"));
        Assert.Equal(PathState.FileNotRead, snapshot.Lookup("apps/web/index.ts"));
        Assert.Equal(PathState.Absent, snapshot.Lookup("apps/api/package.json"));
        reader.Verify(r => r.ReadTextFilesAsync("token", "o", "r", Sha,
            It.Is<IReadOnlyList<string>>(p => p.SequenceEqual(new[] { "package.json" })), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ASubmodule_IsListedAndUnreadable_AndAnythingUnderItIsUnreadableNotAbsent()
    {
        // Fixture 33: the app directory is a Git submodule. Its contents live in another repository,
        // so "no package.json under it" is could-not-look, never found-nothing.
        var reader = Reader(Listing(false, Blob("README.md"), Commit("apps/web")));

        var snapshot = await Service(reader).GetAsync(Request(), CancellationToken.None);

        Assert.Equal(PathEntryKind.Submodule, snapshot.Tree.KindOf("apps/web"));
        var unreadable = Assert.Single(snapshot.Unreadable);
        Assert.Equal(new UnreadablePath("apps/web", UnreadableReason.Submodule, "a Git submodule DeployAt cannot read"), unreadable);
        Assert.Equal(PathState.Unreadable, snapshot.Lookup("apps/web"));
        Assert.Equal(PathState.Unreadable, snapshot.Lookup("apps/web/package.json"));
        Assert.Equal(PathState.Absent, snapshot.Lookup("apps/api/package.json"));
    }

    [Fact]
    public async Task ATruncatedListing_FallsBackToOneListingPerTopLevelDirectory_AndRecordsWhatIsStillCutShort()
    {
        // Fixture 32: GitHub truncates a recursive listing past 100,000 entries or 7 MB.
        var reader = Reader(Listing(true, Blob("package.json"), Tree("apps"), Blob("apps/web/partial.ts")));
        reader.Setup(r => r.GetTreeAsync("token", "o", "r", Sha, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Listing(false,
                Blob("package.json", 300, "root-pkg"),
                Tree("apps", "t-apps"),
                Tree("node_modules", "t-nm"),
                Tree(".git", "t-git"),
                Tree("data", "t-data"),
                Commit("vendored")));
        reader.Setup(r => r.GetTreeAsync("token", "o", "r", "t-apps", true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitHubTreeListing("t-apps", [Tree("web"), Blob("web/package.json", 40, "web-pkg"), Blob("web/next.config.mjs")], false));
        reader.Setup(r => r.GetTreeAsync("token", "o", "r", "t-data", true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitHubTreeListing("t-data", [Blob("set-1/a.json")], true));
        ReadsEverything(reader);

        var snapshot = await Service(reader).GetAsync(Request(), CancellationToken.None);

        Assert.True(snapshot.Truncated);

        // Subtree entries are prefixed with their directory and keep their sizes.
        Assert.Equal(new PathEntry("apps/web/package.json", PathEntryKind.File, 40, "web-pkg"),
            snapshot.Tree.Entries.Single(e => e.Path == "apps/web/package.json"));
        Assert.Equal(PathEntryKind.Directory, snapshot.Tree.KindOf("apps/web"));
        Assert.Equal(PathState.FileRead, snapshot.Lookup("apps/web/package.json"));
        Assert.Equal(PathState.FileRead, snapshot.Lookup("package.json"));

        // A subtree still cut short keeps the entries it did list and is recorded as truncated.
        Assert.Equal(PathEntryKind.File, snapshot.Tree.KindOf("data/set-1/a.json"));
        Assert.Contains(new UnreadablePath("data", UnreadableReason.TreeTruncated), snapshot.Unreadable.Select(u => u with { Detail = null }));
        Assert.Equal(PathState.Unreadable, snapshot.Lookup("data/set-2/b.json"));

        // Outside it, the fallback listing was complete, so a missing path is absent.
        Assert.Equal(PathState.Absent, snapshot.Lookup("apps/api/package.json"));
        Assert.Equal(PathState.Absent, snapshot.Lookup("Dockerfile"));

        // Vendored directories are not listed — and are therefore unreadable, not empty.
        reader.Verify(r => r.GetTreeAsync("token", "o", "r", "t-nm", It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        reader.Verify(r => r.GetTreeAsync("token", "o", "r", "t-git", It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Equal(PathState.Unreadable, snapshot.Lookup("node_modules/next/package.json"));

        // A submodule at the top level is not listed recursively either: it is not a tree here.
        Assert.Equal(PathEntryKind.Submodule, snapshot.Tree.KindOf("vendored"));
        Assert.Contains(snapshot.Unreadable, u => u.Path == "vendored" && u.Reason == UnreadableReason.Submodule);

        // ref + truncated tree + root + two subtrees + one batch.
        Assert.Equal(1 + 1 + 1 + 2 + 1, snapshot.RequestsSpent);
    }

    [Fact]
    public async Task ATruncatedListing_IsMarkedTruncated_EvenWhenTheFallbackListedEverything()
    {
        // The pipeline turns Truncated into an inconclusive result (fixture 32); the snapshot must
        // say the first listing was cut short however well the fallback did.
        var reader = Reader(Listing(true, Blob("package.json")));
        reader.Setup(r => r.GetTreeAsync("token", "o", "r", Sha, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Listing(false, Blob("package.json"), Tree("src", "t-src")));
        reader.Setup(r => r.GetTreeAsync("token", "o", "r", "t-src", true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitHubTreeListing("t-src", [Blob("index.ts")], false));
        ReadsEverything(reader);

        var snapshot = await Service(reader).GetAsync(Request(), CancellationToken.None);

        Assert.True(snapshot.Truncated);
        Assert.Equal(PathEntryKind.File, snapshot.Tree.KindOf("src/index.ts"));
    }

    [Fact]
    public async Task ARootThatCannotBeListedWhole_IsRecordedAsTruncatedAtTheRoot()
    {
        var reader = Reader(Listing(true));
        reader.Setup(r => r.GetTreeAsync("token", "o", "r", Sha, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Listing(true, Blob("package.json")));
        ReadsEverything(reader);

        var snapshot = await Service(reader).GetAsync(Request(), CancellationToken.None);

        Assert.Contains(snapshot.Unreadable, u => u.Path == RepositoryPath.Root && u.Reason == UnreadableReason.TreeTruncated);
        Assert.Equal(PathState.Unreadable, snapshot.Lookup("Dockerfile"));
    }

    // ---- the reads ----------------------------------------------------------------------------

    [Fact]
    public async Task EachReadOutcome_BecomesAFileOrTheMatchingUnreadableReason()
    {
        var reader = Reader(Listing(false,
            Blob("package.json", 20),
            Blob("Dockerfile", 4000),
            Blob("apps/web/package.json", 200_000),
            Blob("apps/api/package.json"),
            Blob("apps/worker/package.json")));
        reader.Setup(r => r.ReadTextFilesAsync("token", "o", "r", Sha, It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitHubBlobBatch(
            [
                new GitHubBlobRead("package.json", "{\"name\":\"x\"}", 13, GitHubBlobReadOutcome.Read, null),
                new GitHubBlobRead("Dockerfile", null, 4000, GitHubBlobReadOutcome.Binary, null),
                new GitHubBlobRead("apps/web/package.json", null, 200_000, GitHubBlobReadOutcome.TooLarge, null),
                new GitHubBlobRead("apps/api/package.json", null, null, GitHubBlobReadOutcome.Failed, "GitHub answered 502 reading this file."),
                new GitHubBlobRead("apps/worker/package.json", null, null, GitHubBlobReadOutcome.Missing, null),
            ], 1));

        var snapshot = await Service(reader).GetAsync(Request(), CancellationToken.None);

        var file = Assert.Single(snapshot.Files.Values);
        Assert.Equal(new SnapshotFile("package.json", "{\"name\":\"x\"}", 13), file);

        var byPath = snapshot.Unreadable.ToDictionary(u => u.Path);
        Assert.Equal(4, byPath.Count);
        Assert.Equal(UnreadableReason.Binary, byPath["Dockerfile"].Reason);
        Assert.Equal(UnreadableReason.TooLarge, byPath["apps/web/package.json"].Reason);
        Assert.Equal(UnreadableReason.ReadFailed, byPath["apps/api/package.json"].Reason);
        Assert.Equal("GitHub answered 502 reading this file.", byPath["apps/api/package.json"].Detail);
        // The tree says it exists, so a read that found nothing is a failed read, not an absence.
        Assert.Equal(UnreadableReason.ReadFailed, byPath["apps/worker/package.json"].Reason);
        Assert.False(string.IsNullOrWhiteSpace(byPath["apps/worker/package.json"].Detail));

        Assert.Equal(PathState.FileRead, snapshot.Lookup("package.json"));
        Assert.All(byPath.Keys, p => Assert.Equal(PathState.Unreadable, snapshot.Lookup(p)));
    }

    [Fact]
    public async Task ManifestsTheListingSaysAreTooLarge_AreRecorded_AndNeverRequested()
    {
        var reader = Reader(Listing(false,
            Blob("package.json", 20),
            Blob("apps/web/package.json", ManifestSelector.MaxFileSize + 1)));
        ReadsEverything(reader);

        var snapshot = await Service(reader).GetAsync(Request(), CancellationToken.None);

        Assert.Equal(new UnreadablePath("apps/web/package.json", UnreadableReason.TooLarge),
            Assert.Single(snapshot.Unreadable) with { Detail = null });
        reader.Verify(r => r.ReadTextFilesAsync("token", "o", "r", Sha,
            It.Is<IReadOnlyList<string>>(p => p.SequenceEqual(new[] { "package.json" })), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ARateLimit_WhileReading_Propagates()
    {
        var reader = Reader(Listing(false, Blob("package.json")));
        reader.Setup(r => r.ReadTextFilesAsync("token", "o", "r", Sha, It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(GitHubErrors.RateLimited());

        var exception = await Assert.ThrowsAsync<DeployAIException>(() => Service(reader).GetAsync(Request(), CancellationToken.None));

        Assert.Equal(GitHubErrorCodes.RateLimited, exception.ErrorCode);
    }

    [Fact]
    public async Task NoManifests_MeansNoReadRequest()
    {
        var reader = Reader(Listing(false, Blob("README.md"), Blob("src/main.c")));

        var snapshot = await Service(reader).GetAsync(Request(), CancellationToken.None);

        Assert.Empty(snapshot.Files);
        Assert.Equal(2, snapshot.RequestsSpent);
        reader.Verify(r => r.ReadTextFilesAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ---- the cost -----------------------------------------------------------------------------

    [Theory]
    [InlineData("main", 1 + 1 + 2)]
    [InlineData("v1.2.0", 1 + 1 + 2)]
    // A full SHA is already pinned: resolving it costs no request.
    [InlineData(Sha, 0 + 1 + 2)]
    [InlineData("0123456789ABCDEF0123456789ABCDEF01234567", 0 + 1 + 2)]
    public async Task RequestsSpent_IsRefPlusTreePlusBatchRequests(string gitRef, int expected)
    {
        var reader = Reader(Listing(false, Blob("package.json")), gitRef);
        ReadsEverything(reader, requests: 2);

        var snapshot = await Service(reader).GetAsync(Request(gitRef), CancellationToken.None);

        Assert.Equal(expected, snapshot.RequestsSpent);
        Assert.Equal(gitRef, snapshot.RequestedRef);
    }

    [Fact]
    public async Task WithoutAClock_TakenAtIsNow()
    {
        var reader = Reader(Listing(false));
        var before = DateTimeOffset.UtcNow;

        var snapshot = await new RepositorySnapshotService(reader.Object).GetAsync(Request(), CancellationToken.None);

        Assert.InRange(snapshot.TakenAt, before, DateTimeOffset.UtcNow);
    }

    // ---- end to end through the real reader ---------------------------------------------------

    /// <summary>
    /// Phase 1's "a scan costs ≤ 5 GitHub requests uncached" criterion (doc 14 §5), on the shape that
    /// used to cost hundreds: a pnpm + Turbo monorepo with a Next site, an Express API, two shared
    /// packages and a .NET backend. Through the real <see cref="GitHubTreeReader"/>: one commits call
    /// to pin the branch, one recursive tree call, one GraphQL batch for all 25 manifests.
    /// </summary>
    [Fact]
    public async Task APnpmTurboMonorepo_IsSnapshottedInThreeGitHubRequests()
    {
        string[] manifests =
        [
            "package.json",
            "pnpm-workspace.yaml",
            "turbo.json",
            ".nvmrc",
            "docker-compose.yml",
            "apps/web/package.json",
            "apps/web/next.config.mjs",
            "apps/web/Dockerfile",
            "apps/web/vercel.json",
            "apps/api/package.json",
            "apps/api/Dockerfile",
            "apps/api/Procfile",
            "packages/ui/package.json",
            "packages/ui/vite.config.ts",
            "packages/tsconfig/package.json",
            "backend/Backend.sln",
            "backend/global.json",
            "backend/Directory.Build.props",
            "backend/Directory.Packages.props",
            "backend/src/Api/Api.csproj",
            "backend/src/Api/appsettings.json",
            "backend/src/Api/appsettings.Production.json",
            "backend/src/Api/Dockerfile",
            "backend/src/Domain/Domain.csproj",
            "backend/tests/Api.Tests/Api.Tests.csproj",
        ];
        string[] others =
        [
            "pnpm-lock.yaml",
            "README.md",
            "apps/web/app/page.tsx",
            "apps/web/node_modules/next/package.json",
            "apps/api/src/index.ts",
            "apps/api/dist/package.json",
            "packages/ui/src/Button.tsx",
            "packages/tsconfig/base.json",
            "backend/src/Api/Program.cs",
            "backend/src/Api/appsettings.Development.json",
            "backend/src/Api/bin/Release/net8.0/appsettings.json",
        ];
        Assert.Equal(25, manifests.Length);

        var tree = new JsonArray();
        foreach (var path in manifests.Concat(others))
            tree.Add(new JsonObject { ["path"] = path, ["mode"] = "100644", ["type"] = "blob", ["sha"] = "s", ["size"] = 64 });

        var handler = new MockHttpMessageHandler();
        var commits = handler.When(HttpMethod.Get, "https://api.github.com/repos/o/r/commits/main")
            .Respond("application/vnd.github.sha", Sha);
        var treeCall = handler.When(HttpMethod.Get, $"https://api.github.com/repos/o/r/git/trees/{Sha}")
            .WithExactQueryString("recursive=1")
            .Respond("application/json", new JsonObject { ["sha"] = Sha, ["tree"] = tree, ["truncated"] = false }.ToJsonString());
        var bodies = new List<JsonObject>();
        var graphQl = handler.When(HttpMethod.Post, "https://api.github.com/graphql")
            .Respond(request => AnswerGraphQl(request, bodies));
        var anythingElse = handler.When("*").Respond(HttpStatusCode.InternalServerError);

        var service = new RepositorySnapshotService(new GitHubTreeReader(handler.ToHttpClient()), new FixedClock(Now));
        var snapshot = await service.GetAsync(Request(), CancellationToken.None);

        Assert.Equal(1, handler.GetMatchCount(commits));
        Assert.Equal(1, handler.GetMatchCount(treeCall));
        Assert.Equal(1, handler.GetMatchCount(graphQl));
        Assert.Equal(0, handler.GetMatchCount(anythingElse));
        Assert.Equal(3, snapshot.RequestsSpent);
        Assert.True(snapshot.RequestsSpent <= 5);

        Assert.Equal(manifests.OrderBy(p => p, StringComparer.Ordinal), snapshot.Files.Keys.OrderBy(p => p, StringComparer.Ordinal));
        Assert.Equal("content of apps/web/next.config.mjs", snapshot.Files["apps/web/next.config.mjs"].Text);
        Assert.Empty(snapshot.Unreadable);
        Assert.Equal(PathState.FileNotRead, snapshot.Lookup("pnpm-lock.yaml"));
        Assert.Equal(PathState.FileNotRead, snapshot.Lookup("apps/web/node_modules/next/package.json"));
        Assert.Equal(PathState.Absent, snapshot.Lookup("apps/admin/package.json"));

        // Every expression names the pinned SHA, never the branch: a push mid-scan cannot mix commits.
        var expressions = bodies.Single()["variables"]!.AsObject()
            .Where(kv => kv.Key.StartsWith('e'))
            .Select(kv => kv.Value!.GetValue<string>())
            .ToList();
        Assert.Equal(25, expressions.Count);
        Assert.All(expressions, e => Assert.StartsWith(Sha + ":", e));
    }

    // ---- wiring -------------------------------------------------------------------------------

    [Fact]
    public void AddInfrastructure_RegistersTheSnapshotService_AsTheSnapshotSource()
    {
        var services = new ServiceCollection();
        services.AddInfrastructure(new ConfigurationBuilder().Build());

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        var source = scope.ServiceProvider.GetRequiredService<IRepositorySnapshotSource>();
        Assert.IsType<RepositorySnapshotService>(source);
        Assert.Same(scope.ServiceProvider.GetRequiredService<RepositorySnapshotService>(), source);
    }

    private static async Task<HttpResponseMessage> AnswerGraphQl(HttpRequestMessage request, List<JsonObject> bodies)
    {
        var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync())!.AsObject();
        bodies.Add(body);

        var repository = new JsonObject();
        foreach (var (key, value) in body["variables"]!.AsObject())
        {
            if (!key.StartsWith('e'))
                continue;
            var expression = value!.GetValue<string>();
            var path = expression[(expression.IndexOf(':') + 1)..];
            repository["f" + key[1..]] = new JsonObject
            {
                ["text"] = "content of " + path,
                ["byteSize"] = path.Length,
                ["isBinary"] = false,
                ["isTruncated"] = false,
            };
        }

        var payload = new JsonObject { ["data"] = new JsonObject { ["repository"] = repository } };
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"),
        };
    }
}
