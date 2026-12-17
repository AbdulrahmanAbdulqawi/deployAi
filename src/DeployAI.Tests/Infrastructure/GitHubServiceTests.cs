using System.Net;
using System.Net.Http.Json;
using DeployAI.Infrastructure.GitHub;
using RichardSzalay.MockHttp;

namespace DeployAI.Tests.Infrastructure;

public class GitHubServiceTests
{
    private static GitHubService CreateService(MockHttpMessageHandler handler)
    {
        var options = Microsoft.Extensions.Options.Options.Create(new DeployAI.Infrastructure.Options.GitHubOptions
        {
            ClientId = "id",
            ClientSecret = "secret",
            CallbackPath = "/callback"
        });
        var appOptions = Microsoft.Extensions.Options.Options.Create(new DeployAI.Infrastructure.Options.AppOptions
        {
            ApiUrl = "http://localhost:5000"
        });
        return new GitHubService(handler.ToHttpClient(), options, appOptions);
    }

    [Fact]
    public async Task ListContentsAsync_ReturnsDirectoriesOnly()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, "https://api.github.com/repos/owner/repo/contents?ref=main")
            .Respond(HttpStatusCode.OK, "application/json", """
            [
              { "name": "client", "path": "client", "type": "dir" },
              { "name": "README.md", "path": "README.md", "type": "file" },
              { "name": "src", "path": "src", "type": "dir" }
            ]
            """);

        var service = CreateService(handler);
        var items = await service.ListContentsAsync("token", "owner", "repo", null, "main", CancellationToken.None);

        Assert.Equal(2, items.Count);
        Assert.Equal("client", items[0].Name);
        Assert.Equal("src", items[1].Name);
    }

    [Fact]
    public async Task ListContentsAsync_NormalizesNestedPath()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, "https://api.github.com/repos/owner/repo/contents/client?ref=main")
            .Respond(HttpStatusCode.OK, "application/json", """
            [
              { "name": "src", "path": "client/src", "type": "dir" }
            ]
            """);

        var service = CreateService(handler);
        var items = await service.ListContentsAsync("token", "owner", "repo", "/client/", "main", CancellationToken.None);

        Assert.Single(items);
        Assert.Equal("client/src", items[0].Path);
    }

    [Fact]
    public async Task GetFileContentAsync_ThrowsFriendlyError_WhenUnauthorized()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, "https://api.github.com/repos/owner/repo/contents/docker-compose.yml")
            .Respond(HttpStatusCode.Unauthorized);

        var service = CreateService(handler);

        var exception = await Assert.ThrowsAsync<DeployAI.Core.Exceptions.DeployAIException>(() =>
            service.GetFileContentAsync("bad-token", "owner", "repo", "docker-compose.yml", null, CancellationToken.None));

        Assert.Equal("github_auth_expired", exception.ErrorCode);
    }

    [Fact]
    public async Task GetFileContentAsync_ThrowsFriendlyError_WhenGitHubReturnsBadGateway()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, "https://api.github.com/repos/owner/repo/contents/package.json")
            .Respond(HttpStatusCode.BadGateway);

        var service = CreateService(handler);

        var exception = await Assert.ThrowsAsync<DeployAI.Core.Exceptions.DeployAIException>(() =>
            service.GetFileContentAsync("token", "owner", "repo", "package.json", null, CancellationToken.None));

        Assert.Equal("github_unavailable", exception.ErrorCode);
    }

    // GitHub's primary rate limit answers 403, not 429, with x-ratelimit-remaining: 0. Mapping every
    // 403 to github_access_denied told a throttled user to "check that your account still has
    // access" — a permissions hunt for a problem that clears itself within the hour
    // (docs/research/deployat-current-detection.md §4).
    [Fact]
    public async Task ListAllContentsAsync_ReportsRateLimit_WhenForbiddenWithNoRemainingQuota()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, "https://api.github.com/repos/owner/repo/contents?ref=main")
            .Respond(_ => Forbidden(("x-ratelimit-remaining", "0"), ("x-ratelimit-reset", "1893456000")));

        var service = CreateService(handler);

        var exception = await Assert.ThrowsAsync<DeployAI.Core.Exceptions.DeployAIException>(() =>
            service.ListAllContentsAsync("token", "owner", "repo", null, "main", CancellationToken.None));

        Assert.Equal("github_rate_limited", exception.ErrorCode);
    }

    // The secondary limit is also a 403, carrying retry-after rather than a zero quota.
    [Fact]
    public async Task ListAllContentsAsync_ReportsRateLimit_WhenForbiddenWithRetryAfter()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, "https://api.github.com/repos/owner/repo/contents?ref=main")
            .Respond(_ => Forbidden(("retry-after", "60")));

        var service = CreateService(handler);

        var exception = await Assert.ThrowsAsync<DeployAI.Core.Exceptions.DeployAIException>(() =>
            service.ListAllContentsAsync("token", "owner", "repo", null, "main", CancellationToken.None));

        Assert.Equal("github_rate_limited", exception.ErrorCode);
    }

    [Fact]
    public async Task ListAllContentsAsync_ReportsAccessDenied_WhenForbiddenWithQuotaLeft()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, "https://api.github.com/repos/owner/repo/contents?ref=main")
            .Respond(_ => Forbidden(("x-ratelimit-remaining", "4999")));

        var service = CreateService(handler);

        var exception = await Assert.ThrowsAsync<DeployAI.Core.Exceptions.DeployAIException>(() =>
            service.ListAllContentsAsync("token", "owner", "repo", null, "main", CancellationToken.None));

        Assert.Equal("github_access_denied", exception.ErrorCode);
    }

    [Fact]
    public async Task ListAllContentsAsync_ReportsAccessDenied_WhenForbiddenWithNoHeaders()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, "https://api.github.com/repos/owner/repo/contents?ref=main")
            .Respond(HttpStatusCode.Forbidden);

        var service = CreateService(handler);

        var exception = await Assert.ThrowsAsync<DeployAI.Core.Exceptions.DeployAIException>(() =>
            service.ListAllContentsAsync("token", "owner", "repo", null, "main", CancellationToken.None));

        Assert.Equal("github_access_denied", exception.ErrorCode);
    }

    // MergePullRequestAsync only runs the authorization check, so the 403 reaches it without the
    // success check in front: the rate-limit rule has to hold there too.
    [Fact]
    public async Task MergePullRequestAsync_ReportsRateLimit_WhenForbiddenWithNoRemainingQuota()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Put, "https://api.github.com/repos/owner/repo/pulls/7/merge")
            .Respond(_ => Forbidden(("x-ratelimit-remaining", "0")));

        var service = CreateService(handler);

        var exception = await Assert.ThrowsAsync<DeployAI.Core.Exceptions.DeployAIException>(() =>
            service.MergePullRequestAsync("token", "owner", "repo", 7, "merge", CancellationToken.None));

        Assert.Equal("github_rate_limited", exception.ErrorCode);
    }

    // Applyat live run, 2026-12-10: Publish opened setup PR #4 and merged it in the same second, and GitHub
    // answered 405 while it was still working out whether the PR could merge. The PR merged by hand moments
    // later with no change, so a 405 straight after opening is a wait, not a refusal.
    [Fact]
    public async Task MergePullRequestAsync_RetriesA405_UntilGitHubCanMerge()
    {
        var handler = new MockHttpMessageHandler();
        var calls = 0;
        handler.When(HttpMethod.Put, "https://api.github.com/repos/owner/repo/pulls/4/merge")
            .Respond(_ => ++calls == 1
                ? new HttpResponseMessage(System.Net.HttpStatusCode.MethodNotAllowed) { Content = new StringContent("{\"message\":\"Pull Request is not mergeable\"}") }
                : new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("{\"merged\":true}") });

        var service = CreateService(handler);
        service.MergeRetryDelay = TimeSpan.Zero;

        var merged = await service.MergePullRequestAsync("token", "owner", "repo", 4, "merge", CancellationToken.None);

        Assert.True(merged);
        Assert.Equal(2, calls);
    }

    // Plan item 2.15: a Dockerfile that moves is written at its new path and deleted at its old one in
    // a single commit, so no commit in the user's history holds two generated Dockerfiles and the
    // deploy can be pinned to the one commit that did both.
    [Fact]
    public async Task CommitChangesAsync_PostsOneTree_WithTheBlobAndANullShaEntryForTheDeletion()
    {
        var handler = CommitFlow(out var treeBody, out var commitBody);
        var service = CreateService(handler);

        var sha = await service.CommitChangesAsync(
            "token", "owner", "repo", "main", "Move Dockerfile",
            [("Dockerfile", "FROM scratch\n")],
            ["api/Dockerfile"],
            CancellationToken.None);

        Assert.Equal("new-commit", sha);
        Assert.NotNull(treeBody.Value);
        using var tree = System.Text.Json.JsonDocument.Parse(treeBody.Value!);
        Assert.Equal("base-tree", tree.RootElement.GetProperty("base_tree").GetString());
        var entries = tree.RootElement.GetProperty("tree").EnumerateArray().ToList();
        Assert.Equal(2, entries.Count);

        var written = Assert.Single(entries, e => e.GetProperty("path").GetString() == "Dockerfile");
        Assert.Equal("FROM scratch\n", written.GetProperty("content").GetString());
        Assert.False(written.TryGetProperty("sha", out _));

        var deleted = Assert.Single(entries, e => e.GetProperty("path").GetString() == "api/Dockerfile");
        Assert.Equal("100644", deleted.GetProperty("mode").GetString());
        Assert.Equal("blob", deleted.GetProperty("type").GetString());
        // GitHub deletes a path from the tree only when its sha is an explicit null; content would
        // write the file instead.
        Assert.True(deleted.TryGetProperty("sha", out var deletedSha));
        Assert.Equal(System.Text.Json.JsonValueKind.Null, deletedSha.ValueKind);
        Assert.False(deleted.TryGetProperty("content", out _));

        Assert.Contains("\"message\":\"Move Dockerfile\"", commitBody.Value);
    }

    [Fact]
    public async Task CommitChangesAsync_DeletesWithNoFilesToWrite()
    {
        var handler = CommitFlow(out var treeBody, out _);
        var service = CreateService(handler);

        var sha = await service.CommitChangesAsync(
            "token", "owner", "repo", "main", "Remove old Dockerfile", [], ["/api/Dockerfile"], CancellationToken.None);

        Assert.Equal("new-commit", sha);
        Assert.NotNull(treeBody.Value);
        using var tree = System.Text.Json.JsonDocument.Parse(treeBody.Value!);
        var entry = Assert.Single(tree.RootElement.GetProperty("tree").EnumerateArray());
        Assert.Equal("api/Dockerfile", entry.GetProperty("path").GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, entry.GetProperty("sha").ValueKind);
    }

    [Fact]
    public async Task CommitFilesAsync_TreeBodyIsUnchanged_NoShaAndNoDeletions()
    {
        var handler = CommitFlow(out var treeBody, out _);
        var service = CreateService(handler);

        await service.CommitFilesAsync(
            "token", "owner", "repo", "main", "Add files", [("a/b.txt", "hello")], CancellationToken.None);

        Assert.Equal(
            """{"base_tree":"base-tree","tree":[{"path":"a/b.txt","mode":"100644","type":"blob","content":"hello"}]}""",
            treeBody.Value);
    }

    /// <summary>The Git Data API round trip a commit makes, capturing the tree and commit bodies.</summary>
    private static MockHttpMessageHandler CommitFlow(
        out System.Runtime.CompilerServices.StrongBox<string?> treeBody,
        out System.Runtime.CompilerServices.StrongBox<string?> commitBody)
    {
        var tree = new System.Runtime.CompilerServices.StrongBox<string?>(null);
        var commit = new System.Runtime.CompilerServices.StrongBox<string?>(null);
        treeBody = tree;
        commitBody = commit;

        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, "https://api.github.com/repos/owner/repo/commits/main")
            .Respond("application/json", """{ "sha": "head" }""");
        handler.When(HttpMethod.Get, "https://api.github.com/repos/owner/repo/git/refs/heads/main")
            .Respond("application/json", """{ "ref": "refs/heads/main", "object": { "sha": "head" } }""");
        handler.When(HttpMethod.Get, "https://api.github.com/repos/owner/repo/git/commits/head")
            .Respond("application/json", """{ "sha": "head", "tree": { "sha": "base-tree" } }""");
        handler.When(HttpMethod.Post, "https://api.github.com/repos/owner/repo/git/trees")
            .Respond(request =>
            {
                tree.Value = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                return new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent("""{ "sha": "new-tree" }""", System.Text.Encoding.UTF8, "application/json")
                };
            });
        handler.When(HttpMethod.Post, "https://api.github.com/repos/owner/repo/git/commits")
            .Respond(request =>
            {
                commit.Value = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                return new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent("""{ "sha": "new-commit" }""", System.Text.Encoding.UTF8, "application/json")
                };
            });
        handler.When(HttpMethod.Patch, "https://api.github.com/repos/owner/repo/git/refs/heads/main")
            .Respond("application/json", """{ "ref": "refs/heads/main", "object": { "sha": "new-commit" } }""");
        return handler;
    }

    private static HttpResponseMessage Forbidden(params (string Name, string Value)[] headers)
    {
        var response = new HttpResponseMessage(HttpStatusCode.Forbidden);
        foreach (var (name, value) in headers)
        {
            response.Headers.Add(name, value);
        }

        return response;
    }
}
