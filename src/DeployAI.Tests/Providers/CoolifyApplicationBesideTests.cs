using System.Net;
using System.Text.Json;
using DeployAI.Core.Exceptions;
using DeployAI.Core.Providers;
using DeployAI.Providers.Coolify;
using RichardSzalay.MockHttp;

namespace DeployAI.Tests.Providers;

/// <summary>
/// Plan item 4.17: turning a compose app into a site and an API on two applications creates the API's
/// application beside the compose one — same Coolify project, environment, server, destination and
/// repository source, its own build and its own address — asserted at the request boundary.
/// </summary>
public class CoolifyApplicationBesideTests
{
    private const string InstanceUrl = "https://coolify.example.com";
    private const string Api = InstanceUrl + "/api/v1";

    private static readonly ProviderCredentials Credentials =
        new(CoolifyCredentialStorage.Serialize(InstanceUrl, "coolify-token"));

    private static string ComposeAppJson(int sourceId = 0) => $$"""
        {
          "id": 12,
          "uuid": "compose-1",
          "name": "applyat",
          "git_repository": "acme/applyat",
          "git_branch": "main",
          "build_pack": "dockercompose",
          "base_directory": "/",
          "docker_compose_location": "/docker-compose.coolify.yml",
          "is_auto_deploy_enabled": false,
          "environment_id": 7,
          "source_type": "App\\Models\\GithubApp",
          "source_id": {{sourceId}},
          "destination": {
            "id": 1,
            "uuid": "dest-1",
            "server": { "id": 0, "uuid": "server-1", "name": "localhost" }
          }
        }
        """;

    private sealed class Harness
    {
        public MockHttpMessageHandler Handler { get; } = new();
        public List<string> Unmatched { get; } = [];
        public Dictionary<string, List<string>> Bodies { get; } = [];

        public Harness(string? template, string existing = "[]")
        {
            Handler.Fallback.Respond(request =>
            {
                Unmatched.Add($"{request.Method} {request.RequestUri}");
                throw new InvalidOperationException($"Unexpected request {request.Method} {request.RequestUri}");
            });
            if (template is not null)
            {
                Get("applications/compose-1", template);
            }

            Get("projects", """[{ "uuid": "proj-1", "name": "Applyat" }]""");
            Get("projects/proj-1/environments", """[{ "id": 7, "uuid": "env-1", "name": "production" }]""");
            Get("applications", existing);
            Get("applications/api-1", """{ "uuid": "api-1", "name": "applyat-api", "git_branch": "main" }""");
        }

        public void Get(string path, string json) =>
            Handler.When(HttpMethod.Get, $"{Api}/{path}").Respond(HttpStatusCode.OK, "application/json", json);

        public void Capture(HttpMethod method, string path, HttpStatusCode status, string json)
        {
            var key = $"{method} {path}";
            Bodies[key] = [];
            Handler.When(method, $"{Api}/{path}").Respond(async request =>
            {
                Bodies[key].Add(request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync());
                return new HttpResponseMessage(status)
                {
                    Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
                };
            });
        }

        public JsonElement Body(HttpMethod method, string path) =>
            JsonDocument.Parse(Bodies[$"{method} {path}"][0]).RootElement;

        public Task<BesideApplication> CreateAsync(BesideApplicationRequest request) =>
            new CoolifyProvider(Handler.ToHttpClient()).CreateBesideAsync(Credentials, "compose-1", request, CancellationToken.None);
    }

    private static readonly BesideApplicationRequest ApiRequest = new("api", "dotnet", "src/Applyat.Api");

    [Fact]
    public async Task TheApiIsCreatedWhereTheComposeAppLives_WithItsOwnBuildAndItsOwnAddress()
    {
        var harness = new Harness(ComposeAppJson());
        harness.Capture(HttpMethod.Post, "applications/public", HttpStatusCode.Created, """{ "uuid": "api-1" }""");

        var created = await harness.CreateAsync(ApiRequest);

        Assert.Equal("api-1", created.ApplicationId);
        Assert.False(created.Reused);
        Assert.Equal("proj-1", created.ProjectUuid);
        Assert.Equal("env-1", created.EnvironmentUuid);
        Assert.Equal("server-1", created.ServerUuid);
        Assert.Equal("dest-1", created.DestinationUuid);

        var body = harness.Body(HttpMethod.Post, "applications/public");
        Assert.Equal("applyat-api", body.GetProperty("name").GetString());
        Assert.Equal("proj-1", body.GetProperty("project_uuid").GetString());
        Assert.Equal("env-1", body.GetProperty("environment_uuid").GetString());
        Assert.Equal("server-1", body.GetProperty("server_uuid").GetString());
        Assert.Equal("dest-1", body.GetProperty("destination_uuid").GetString());
        Assert.Equal("https://github.com/acme/applyat", body.GetProperty("git_repository").GetString());
        Assert.Equal("main", body.GetProperty("git_branch").GetString());
        Assert.Equal("/src/Applyat.Api", body.GetProperty("base_directory").GetString());
        // Not the compose app's build pack: the API is one build, not a compose file.
        Assert.NotEqual("dockercompose", body.GetProperty("build_pack").GetString());
        Assert.False(body.TryGetProperty("docker_compose_location", out _));
        // Its own address: a site on another origin has to reach it.
        Assert.True(body.GetProperty("autogenerate_domain").GetBoolean());
        Assert.False(body.GetProperty("instant_deploy").GetBoolean());
        Assert.Empty(harness.Unmatched);
    }

    [Fact]
    public async Task ARepositoryReadThroughAGithubApp_IsCreatedThroughTheSameApp()
    {
        var harness = new Harness(ComposeAppJson(sourceId: 3));
        harness.Get("github-apps", """[{ "id": 3, "uuid": "gh-3", "name": "Deploy" }]""");
        harness.Capture(HttpMethod.Post, "applications/private-github-app", HttpStatusCode.Created, """{ "uuid": "api-1" }""");

        await harness.CreateAsync(ApiRequest);

        Assert.Equal("gh-3", harness.Body(HttpMethod.Post, "applications/private-github-app").GetProperty("github_app_uuid").GetString());
        Assert.Empty(harness.Unmatched);
    }

    [Fact]
    public async Task AnApplicationOfThatNameAlreadyThere_IsReused_NotCreatedTwice()
    {
        var harness = new Harness(ComposeAppJson(), """
            [{ "uuid": "api-1", "name": "applyat-api", "git_repository": "https://github.com/acme/applyat",
               "git_branch": "main", "environment_id": 7 }]
            """);

        var created = await harness.CreateAsync(ApiRequest);

        Assert.Equal("api-1", created.ApplicationId);
        Assert.True(created.Reused);
        Assert.Empty(harness.Unmatched);
    }

    /// <summary>
    /// Coolify stores a repository read through a GitHub App as plain <c>owner/repo</c>. The reuse check compared
    /// that with <c>https://github.com/owner/repo</c>, never matched, and a retried FastAPI wizard run
    /// (2026-12-15) left a second copy of the app in its Coolify project that nothing in DeployAt knew about.
    /// </summary>
    [Fact]
    public async Task AnApplicationOfThatNameStoredAsOwnerSlashRepo_IsReused_NotCreatedTwice()
    {
        var harness = new Harness(ComposeAppJson(), """
            [{ "uuid": "api-1", "name": "applyat-api", "git_repository": "acme/applyat",
               "git_branch": "main", "environment_id": 7 }]
            """);

        var created = await harness.CreateAsync(ApiRequest);

        Assert.Equal("api-1", created.ApplicationId);
        Assert.True(created.Reused);
    }

    [Fact]
    public async Task WhenTheExistingApplicationIsGone_NothingIsCreated_AndTheReasonIsPlain()
    {
        var harness = new Harness(template: null);
        harness.Handler.When(HttpMethod.Get, $"{Api}/applications/compose-1").Respond(HttpStatusCode.NotFound);

        var ex = await Assert.ThrowsAsync<DeployAIException>(() => harness.CreateAsync(ApiRequest));

        Assert.Contains("no longer exists", ex.Message, StringComparison.Ordinal);
        Assert.Empty(harness.Bodies);
    }

    // ---- On DeployAt's shared Coolify (review of 6.2) ----

    private static readonly ProviderCredentials Platform =
        new(CoolifyCredentialStorage.Serialize(InstanceUrl, "operator-token", shared: true, "dest-user"));

    /// <summary>The compose app as Coolify may send it: the flat destination id, no nested object.</summary>
    private static string FlatDestinationAppJson()
    {
        using var document = JsonDocument.Parse(ComposeAppJson());
        var fields = document.RootElement.EnumerateObject()
            .Where(p => p.Name != "destination")
            .ToDictionary(p => p.Name, p => (object?)p.Value.Clone());
        fields["server_uuid"] = "server-1";
        fields["destination_id"] = 1;
        return JsonSerializer.Serialize(fields);
    }

    /// <summary>
    /// An app made before 6.2 runs on <c>coolify</c>. Without the nested destination the API used to go on
    /// the user's own network, where the site can never reach it by name; the flat id is resolved instead.
    /// </summary>
    [Fact]
    public async Task OnTheSharedCoolify_AnAppWithOnlyADestinationId_GetsItsApiOnThatDestination()
    {
        var harness = new Harness(FlatDestinationAppJson());
        harness.Get("servers/server-1/destinations", """[{ "id": 1, "uuid": "dest-coolify", "network": "coolify" }]""");
        harness.Capture(HttpMethod.Post, "applications/public", HttpStatusCode.Created, """{ "uuid": "api-1" }""");

        var created = await new CoolifyProvider(harness.Handler.ToHttpClient())
            .CreateBesideAsync(Platform, "compose-1", ApiRequest, CancellationToken.None);

        Assert.Equal("dest-coolify", created.DestinationUuid);
        Assert.Equal("dest-coolify", harness.Body(HttpMethod.Post, "applications/public").GetProperty("destination_uuid").GetString());
    }

    [Fact]
    public async Task OnTheSharedCoolify_AnAppWhoseNetworkCannotBeTold_GetsNoApi_RatherThanOneOnTheUsersNetwork()
    {
        var harness = new Harness(FlatDestinationAppJson());
        harness.Handler.When(HttpMethod.Get, $"{Api}/servers/server-1/destinations").Respond(HttpStatusCode.BadGateway);
        harness.Capture(HttpMethod.Post, "applications/public", HttpStatusCode.Created, """{ "uuid": "api-1" }""");

        var ex = await Assert.ThrowsAsync<DeployAIException>(() => new CoolifyProvider(harness.Handler.ToHttpClient())
            .CreateBesideAsync(Platform, "compose-1", ApiRequest, CancellationToken.None));

        Assert.Equal(ProviderDestinationErrorCodes.SiblingUnknown, ex.ErrorCode);
        Assert.Empty(harness.Bodies["POST applications/public"]);
    }
}
