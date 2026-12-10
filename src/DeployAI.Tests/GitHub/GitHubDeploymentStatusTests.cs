using System.Net;
using System.Text.Json.Nodes;
using DeployAI.Infrastructure.GitHub;
using RichardSzalay.MockHttp;

namespace DeployAI.Tests.GitHub;

/// <summary>
/// The GitHub Deployments and commit-status boundary (plan 4.6): the exact request each call sends,
/// and that a GitHub refusal comes back as null/false rather than an exception — a release that
/// went live must never fail because GitHub would not record it.
/// </summary>
public class GitHubDeploymentStatusTests
{
    private const string Sha = "0123456789abcdef0123456789abcdef01234567";

    private static GitHubService CreateService(MockHttpMessageHandler handler) =>
        new(
            handler.ToHttpClient(),
            Microsoft.Extensions.Options.Options.Create(new DeployAI.Infrastructure.Options.GitHubOptions
            {
                ClientId = "id",
                ClientSecret = "secret",
                CallbackPath = "/callback"
            }),
            Microsoft.Extensions.Options.Options.Create(new DeployAI.Infrastructure.Options.AppOptions()));

    private static void AssertJson(string expected, string? actual) =>
        Assert.True(
            actual is not null && JsonNode.DeepEquals(JsonNode.Parse(expected), JsonNode.Parse(actual)),
            $"Expected {expected} but GitHub was sent {actual ?? "nothing"}");

    [Fact]
    public async Task CreateDeployment_PostsTheReleaseToTheDeploymentsEndpoint_AndReturnsItsId()
    {
        string? body = null;
        HttpRequestMessage? sent = null;
        var handler = new MockHttpMessageHandler();
        handler.Expect(HttpMethod.Post, "https://api.github.com/repos/acme/shop/deployments")
            .With(request =>
            {
                sent = request;
                body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                return true;
            })
            .Respond(HttpStatusCode.Created, "application/json", """{ "id": 4242, "sha": "x" }""");

        var id = await CreateService(handler).CreateDeploymentAsync(
            "token", "acme", "shop", Sha, "production", "DeployAt is releasing 0123456", CancellationToken.None);

        Assert.Equal(4242, id);
        handler.VerifyNoOutstandingExpectation();
        AssertJson($$"""
            {
              "ref": "{{Sha}}",
              "environment": "production",
              "description": "DeployAt is releasing 0123456",
              "auto_merge": false,
              "required_contexts": [],
              "transient_environment": false,
              "production_environment": true
            }
            """, body);
        Assert.Equal("Bearer", sent!.Headers.Authorization!.Scheme);
        Assert.Equal("token", sent.Headers.Authorization.Parameter);
        Assert.Contains("DeployAI", sent.Headers.UserAgent.ToString());
    }

    [Theory]
    [InlineData(HttpStatusCode.UnprocessableEntity)]
    [InlineData(HttpStatusCode.Conflict)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Unauthorized)]
    public async Task CreateDeployment_ReturnsNull_WhenGitHubRefuses(HttpStatusCode status)
    {
        var handler = new MockHttpMessageHandler();
        handler.Expect(HttpMethod.Post, "https://api.github.com/repos/acme/shop/deployments")
            .Respond(status, "application/json", """{ "message": "Conflict merging main into 0123456." }""");

        var id = await CreateService(handler).CreateDeploymentAsync(
            "token", "acme", "shop", Sha, "production", "d", CancellationToken.None);

        Assert.Null(id);
        handler.VerifyNoOutstandingExpectation();
    }

    [Fact]
    public async Task CreateDeploymentStatus_PostsStateAndUrls_ToTheDeploymentsStatuses()
    {
        string? body = null;
        var handler = new MockHttpMessageHandler();
        handler.Expect(HttpMethod.Post, "https://api.github.com/repos/acme/shop/deployments/4242/statuses")
            .With(request =>
            {
                body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                return true;
            })
            .Respond(HttpStatusCode.Created, "application/json", """{ "id": 1 }""");

        var ok = await CreateService(handler).CreateDeploymentStatusAsync(
            "token", "acme", "shop", 4242, "success",
            "https://shop.example.com", "https://app.deployat.dev/projects/p/deploy/d",
            "Live at https://shop.example.com", CancellationToken.None);

        Assert.True(ok);
        handler.VerifyNoOutstandingExpectation();
        AssertJson("""
            {
              "state": "success",
              "environment_url": "https://shop.example.com",
              "log_url": "https://app.deployat.dev/projects/p/deploy/d",
              "description": "Live at https://shop.example.com",
              "auto_inactive": true
            }
            """, body);
    }

    [Fact]
    public async Task CreateDeploymentStatus_ReturnsFalse_WhenTheTokenLacksAccess()
    {
        var handler = new MockHttpMessageHandler();
        handler.Expect(HttpMethod.Post, "https://api.github.com/repos/acme/shop/deployments/4242/statuses")
            .Respond(HttpStatusCode.Forbidden, "application/json", """{ "message": "Resource not accessible by integration" }""");

        var ok = await CreateService(handler).CreateDeploymentStatusAsync(
            "token", "acme", "shop", 4242, "failure", null, null, "d", CancellationToken.None);

        Assert.False(ok);
        handler.VerifyNoOutstandingExpectation();
    }

    [Fact]
    public async Task CreateCommitStatus_PostsToTheCommitsStatuses_WithTheDescriptionCutTo140()
    {
        string? body = null;
        var handler = new MockHttpMessageHandler();
        handler.Expect(HttpMethod.Post, $"https://api.github.com/repos/acme/shop/statuses/{Sha}")
            .With(request =>
            {
                body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                return true;
            })
            .Respond(HttpStatusCode.Created, "application/json", """{ "id": 1 }""");

        var ok = await CreateService(handler).CreateCommitStatusAsync(
            "token", "acme", "shop", Sha, "success", "https://shop.example.com", new string('x', 200),
            "deployat/production", CancellationToken.None);

        Assert.True(ok);
        handler.VerifyNoOutstandingExpectation();
        AssertJson($$"""
            {
              "state": "success",
              "target_url": "https://shop.example.com",
              "description": "{{new string('x', 140)}}",
              "context": "deployat/production"
            }
            """, body);
    }

    [Fact]
    public async Task CreateCommitStatus_ReturnsFalse_WhenGitHubIsUnavailable()
    {
        var handler = new MockHttpMessageHandler();
        handler.Expect(HttpMethod.Post, $"https://api.github.com/repos/acme/shop/statuses/{Sha}")
            .Respond(HttpStatusCode.BadGateway);

        var ok = await CreateService(handler).CreateCommitStatusAsync(
            "token", "acme", "shop", Sha, "failure", null, "d", "deployat/production", CancellationToken.None);

        Assert.False(ok);
        handler.VerifyNoOutstandingExpectation();
    }

    [Fact]
    public async Task CreateDeployment_CutsTheDescriptionTo140_WithoutSplittingASurrogatePair()
    {
        string? body = null;
        var handler = new MockHttpMessageHandler();
        handler.Expect(HttpMethod.Post, "https://api.github.com/repos/acme/shop/deployments")
            .With(request =>
            {
                body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                return true;
            })
            .Respond(HttpStatusCode.Created, "application/json", """{ "id": 1 }""");
        // 139 letters, then an emoji (two UTF-16 units) straddling the 140 limit.
        var description = new string('a', 139) + "\U0001F680 and more";

        await CreateService(handler).CreateDeploymentAsync(
            "token", "acme", "shop", Sha, "production", description, CancellationToken.None);

        var sent = JsonNode.Parse(body!)!["description"]!.GetValue<string>();
        Assert.Equal(new string('a', 139), sent);
    }

    [Fact]
    public async Task CreateDeployment_ReturnsNull_WhenTheAcceptedResponseCannotBeDecoded()
    {
        // ReadFromJsonAsync throws NotSupportedException for a charset it cannot decode.
        var content = new StringContent("<html>proxy</html>");
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/html") { CharSet = "no-such-charset" };
        var handler = new MockHttpMessageHandler();
        handler.Expect(HttpMethod.Post, "https://api.github.com/repos/acme/shop/deployments")
            .Respond(_ => new HttpResponseMessage(HttpStatusCode.Created) { Content = content });

        var id = await CreateService(handler).CreateDeploymentAsync(
            "token", "acme", "shop", Sha, "production", "DeployAt is releasing 0123456", CancellationToken.None);

        Assert.Null(id);
    }

    [Fact]
    public async Task CreateDeployment_StillThrows_WhenCancelled()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Post, "https://api.github.com/repos/acme/shop/deployments")
            .Respond(HttpStatusCode.Created, "application/json", """{ "id": 1 }""");
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CreateService(handler).CreateDeploymentAsync("token", "acme", "shop", Sha, "production", "d", cancelled.Token));
    }
}
