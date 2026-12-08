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
