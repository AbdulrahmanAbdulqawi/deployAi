using System.Net;
using System.Text.Json.Nodes;
using DeployAI.Infrastructure.GitHub;
using RichardSzalay.MockHttp;

namespace DeployAI.Tests.GitHub;

/// <summary>
/// Plan items 5.4 and 5.8 at the GitHub boundary: the repository webhook DeployAt creates delivers pull
/// requests as well as pushes, one it made earlier for pushes alone can be widened in place, and a
/// preview is recorded on GitHub as a transient, non-production environment.
/// </summary>
public class GitHubPreviewWebhookTests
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

    [Fact]
    public async Task ANewWebhook_DeliversPushesAndPullRequests()
    {
        string? body = null;
        var handler = new MockHttpMessageHandler();
        handler.Expect(HttpMethod.Post, "https://api.github.com/repos/acme/shop/hooks")
            .With(request =>
            {
                body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                return true;
            })
            .Respond(HttpStatusCode.Created, "application/json", """{ "id": 77 }""");

        var id = await CreateService(handler).CreateRepoWebhookAsync(
            "token", "acme", "shop", "https://api.example.com/api/webhooks/github", "s3cret", CancellationToken.None);

        Assert.Equal(77, id);
        var events = JsonNode.Parse(body!)!["events"]!.AsArray().Select(e => e!.GetValue<string>()).ToList();
        Assert.Equal(["push", "pull_request"], events);
    }

    [Fact]
    public async Task AnExistingWebhook_IsWidenedInPlace_AndKeptActive()
    {
        string? body = null;
        var handler = new MockHttpMessageHandler();
        handler.Expect(HttpMethod.Patch, "https://api.github.com/repos/acme/shop/hooks/77")
            .With(request =>
            {
                body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                return true;
            })
            .Respond(HttpStatusCode.OK, "application/json", """{ "id": 77 }""");

        await CreateService(handler).UpdateRepoWebhookEventsAsync(
            "token", "acme", "shop", 77, ["push", "pull_request"], CancellationToken.None);

        handler.VerifyNoOutstandingExpectation();
        Assert.True(JsonNode.DeepEquals(
            JsonNode.Parse("""{ "events": ["push", "pull_request"], "active": true }"""),
            JsonNode.Parse(body!)));
    }

    [Fact]
    public async Task APreviewDeployment_IsTransient_AndNotProduction()
    {
        string? body = null;
        var handler = new MockHttpMessageHandler();
        handler.Expect(HttpMethod.Post, "https://api.github.com/repos/acme/shop/deployments")
            .With(request =>
            {
                body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                return true;
            })
            .Respond(HttpStatusCode.Created, "application/json", """{ "id": 4243 }""");

        var id = await CreateService(handler).CreatePreviewDeploymentAsync(
            "token", "acme", "shop", Sha, "pr-12", "DeployAt is building a preview of 0123456", CancellationToken.None);

        Assert.Equal(4243, id);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse($$"""
            {
              "ref": "{{Sha}}",
              "environment": "pr-12",
              "description": "DeployAt is building a preview of 0123456",
              "auto_merge": false,
              "required_contexts": [],
              "transient_environment": true,
              "production_environment": false
            }
            """), JsonNode.Parse(body!)), body);
    }
}
