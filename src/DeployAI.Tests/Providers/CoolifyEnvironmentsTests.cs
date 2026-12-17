using System.Net;
using System.Text.Json;
using DeployAI.Core.Exceptions;
using DeployAI.Core.Providers;
using DeployAI.Providers.Coolify;
using RichardSzalay.MockHttp;

namespace DeployAI.Tests.Providers;

/// <summary>
/// Plan item 5.4: a pull request's preview is a copy of each production application, in a Coolify
/// environment of its own (<c>pr-12</c>) in the same Coolify project. Asserted at the request boundary:
/// the environment is listed before it is created and created once, and the copy carries production's
/// placement, source and build but builds the pull request's branch, has no generated address and never
/// deploys on a push by itself. Nothing is ever written to the production application.
/// </summary>
public class CoolifyEnvironmentsTests
{
    private const string InstanceUrl = "https://coolify.example.com";
    private const string Api = InstanceUrl + "/api/v1";

    private static readonly ProviderCredentials Credentials =
        new(CoolifyCredentialStorage.Serialize(InstanceUrl, "coolify-token"));

    private const string ProductionAppJson = """
        {
          "id": 12,
          "uuid": "prod-api",
          "name": "breeze-api",
          "git_repository": "acme/breeze",
          "git_branch": "main",
          "build_pack": "dockerfile",
          "base_directory": "/server",
          "dockerfile_location": "/Dockerfile",
          "ports_exposes": "8080",
          "is_auto_deploy_enabled": true,
          "environment_id": 7,
          "source_type": null,
          "source_id": null,
          "destination": { "id": 1, "uuid": "dest-1", "server": { "id": 0, "uuid": "server-1", "name": "hel1" } }
        }
        """;

    private sealed class Harness
    {
        private bool _environmentCreated;

        public MockHttpMessageHandler Handler { get; } = new();
        public List<string> Unmatched { get; } = [];
        public List<string> Sent { get; } = [];
        public Dictionary<string, List<string>> Bodies { get; } = [];

        public Harness(bool previewEnvironmentExists = false, string existingApplications = "[]")
        {
            _environmentCreated = previewEnvironmentExists;
            Handler.Fallback.Respond(request =>
            {
                Unmatched.Add($"{request.Method} {request.RequestUri}");
                throw new InvalidOperationException($"Unexpected request {request.Method} {request.RequestUri}");
            });
            Get("applications/prod-api", ProductionAppJson);
            Get("projects", """[{ "uuid": "proj-1", "name": "Breeze" }]""");
            Handler.When(HttpMethod.Get, $"{Api}/projects/proj-1/environments").Respond(_ =>
            {
                Sent.Add("GET environments");
                var list = _environmentCreated
                    ? """[{ "id": 7, "uuid": "env-prod", "name": "production" }, { "id": 9, "uuid": "env-pr-12", "name": "pr-12" }]"""
                    : """[{ "id": 7, "uuid": "env-prod", "name": "production" }]""";
                return Json(HttpStatusCode.OK, list);
            });
            Handler.When(HttpMethod.Post, $"{Api}/projects/proj-1/environments").Respond(async request =>
            {
                Sent.Add("POST environments");
                Record("POST projects/proj-1/environments", await request.Content!.ReadAsStringAsync());
                _environmentCreated = true;
                return Json(HttpStatusCode.Created, """{ "uuid": "env-pr-12" }""");
            });
            Get("applications", existingApplications);
            Get("applications/copy-1", """{ "uuid": "copy-1", "name": "breeze-api-pr-12", "git_branch": "feature/login" }""");
            Handler.When(HttpMethod.Post, $"{Api}/applications/public").Respond(async request =>
            {
                Record("POST applications/public", await request.Content!.ReadAsStringAsync());
                return Json(HttpStatusCode.Created, """{ "uuid": "copy-1" }""");
            });
        }

        private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
            new(status) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };

        private void Record(string key, string body)
        {
            if (!Bodies.TryGetValue(key, out var list))
            {
                Bodies[key] = list = [];
            }

            list.Add(body);
        }

        public void Get(string path, string json) =>
            Handler.When(HttpMethod.Get, $"{Api}/{path}").Respond(HttpStatusCode.OK, "application/json", json);

        public JsonElement Body(string key) => JsonDocument.Parse(Bodies[key][0]).RootElement;

        public CoolifyProvider Provider() => new(Handler.ToHttpClient());
    }

    [Fact]
    public async Task EnsureEnvironment_CreatesItOnce_WhenTheProjectHasNone()
    {
        var harness = new Harness();

        var environment = await harness.Provider().EnsureEnvironmentAsync(Credentials, "proj-1", "pr-12", CancellationToken.None);

        Assert.Equal(new ProviderEnvironment("env-pr-12", "pr-12"), environment);
        Assert.Equal("pr-12", harness.Body("POST projects/proj-1/environments").GetProperty("name").GetString());
        Assert.Empty(harness.Unmatched);
    }

    [Fact]
    public async Task EnsureEnvironment_ReusesOneOfThatName_AndCreatesNothing()
    {
        var harness = new Harness(previewEnvironmentExists: true);

        var environment = await harness.Provider().EnsureEnvironmentAsync(Credentials, "proj-1", "PR-12", CancellationToken.None);

        Assert.Equal("env-pr-12", environment.Id);
        Assert.DoesNotContain("POST environments", harness.Sent);
        Assert.Empty(harness.Unmatched);
    }

    [Fact]
    public async Task ListEnvironments_ReturnsWhatCoolifyHolds()
    {
        var harness = new Harness(previewEnvironmentExists: true);

        var environments = await harness.Provider().ListEnvironmentsAsync(Credentials, "proj-1", CancellationToken.None);

        Assert.Equal(["production", "pr-12"], environments.Select(e => e.Name));
    }

    [Fact]
    public async Task TheCopy_LivesInThePreviewEnvironment_WithProductionsBuild_AndBuildsThePullRequestBranch()
    {
        var harness = new Harness();

        var copy = await harness.Provider().EnsureApplicationCopyAsync(
            Credentials, "prod-api", new EnvironmentApplicationCopyRequest("pr-12", "feature/login"), CancellationToken.None);

        Assert.Equal("copy-1", copy.ApplicationId);
        Assert.False(copy.Reused);
        Assert.False(copy.IsCompose);
        Assert.Equal("proj-1", copy.ProviderProjectId);
        Assert.Equal("env-pr-12", copy.EnvironmentId);
        Assert.Equal("server-1", copy.ServerId);
        Assert.Equal("dest-1", copy.DestinationId);

        var body = harness.Body("POST applications/public");
        Assert.Equal("breeze-api-pr-12", body.GetProperty("name").GetString());
        Assert.Equal("proj-1", body.GetProperty("project_uuid").GetString());
        Assert.Equal("env-pr-12", body.GetProperty("environment_uuid").GetString());
        Assert.Equal("server-1", body.GetProperty("server_uuid").GetString());
        Assert.Equal("dest-1", body.GetProperty("destination_uuid").GetString());
        Assert.Equal("https://github.com/acme/breeze", body.GetProperty("git_repository").GetString());
        Assert.Equal("feature/login", body.GetProperty("git_branch").GetString());
        Assert.Equal("dockerfile", body.GetProperty("build_pack").GetString());
        Assert.Equal("/server", body.GetProperty("base_directory").GetString());
        Assert.Equal("/Dockerfile", body.GetProperty("dockerfile_location").GetString());
        Assert.Equal("8080", body.GetProperty("ports_exposes").GetString());
        // DeployAt deploys a preview itself, pinned to the pull request's head commit.
        Assert.False(body.GetProperty("is_auto_deploy_enabled").GetBoolean());
        Assert.False(body.GetProperty("instant_deploy").GetBoolean());
        // Its address is the preview's own, assigned by DeployAt; never one Coolify generates.
        Assert.False(body.TryGetProperty("autogenerate_domain", out _));
        Assert.Empty(harness.Unmatched);
    }

    [Fact]
    public async Task ASecondPushReusesTheCopy_AndCreatesNoSecondApplication()
    {
        var harness = new Harness(
            previewEnvironmentExists: true,
            existingApplications: """[{ "uuid": "copy-1", "name": "breeze-api-pr-12", "git_repository": "https://github.com/acme/breeze", "environment_id": 9 }]""");

        var copy = await harness.Provider().EnsureApplicationCopyAsync(
            Credentials, "prod-api", new EnvironmentApplicationCopyRequest("pr-12", "feature/login", "proj-1"), CancellationToken.None);

        Assert.Equal("copy-1", copy.ApplicationId);
        Assert.True(copy.Reused);
        Assert.False(harness.Bodies.ContainsKey("POST applications/public"));
        Assert.DoesNotContain("POST environments", harness.Sent);
        Assert.Empty(harness.Unmatched);
    }

    [Fact]
    public async Task AMissingProductionApplication_IsRefusedInPlainWords_AndNothingIsCreated()
    {
        var harness = new Harness();
        harness.Handler.When(HttpMethod.Get, $"{Api}/applications/gone").Respond(HttpStatusCode.NotFound);

        var refused = await Assert.ThrowsAsync<DeployAIException>(() => harness.Provider().EnsureApplicationCopyAsync(
            Credentials, "gone", new EnvironmentApplicationCopyRequest("pr-12", "feature/login"), CancellationToken.None));

        Assert.Contains("no longer exists", refused.Message);
        Assert.Empty(harness.Bodies);
    }
}
