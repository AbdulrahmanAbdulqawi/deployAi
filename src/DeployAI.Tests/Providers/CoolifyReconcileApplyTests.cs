using System.Net;
using System.Text.Json;
using DeployAI.Core.AppSpec;
using DeployAI.Core.Providers;
using DeployAI.Providers.Coolify;
using RichardSzalay.MockHttp;

namespace DeployAI.Tests.Providers;

/// <summary>
/// The apply side of the Coolify reconciler (plan item 3.13): ensure the environment, create a
/// domainless sibling application from a template, and bring an application's settings in line
/// with its kind — asserted at the request boundary, against Coolify v4 payload shapes.
/// </summary>
/// <remarks>
/// Every test records requests no route matched and asserts there were none, so an action that
/// sends something it should not (a delete, a create for a Dockerfile app) fails the test rather
/// than being absorbed into that action's own Failed outcome.
/// </remarks>
public class CoolifyReconcileApplyTests
{
    private const string InstanceUrl = "https://coolify.example.com";
    private const string Api = InstanceUrl + "/api/v1";

    private static readonly ProviderCredentials Credentials =
        new(CoolifyCredentialStorage.Serialize(InstanceUrl, "coolify-token"));

    private sealed class Harness
    {
        public MockHttpMessageHandler Handler { get; } = new();

        public List<string> Unmatched { get; } = [];

        public Dictionary<string, List<string>> Bodies { get; } = [];

        public Harness()
        {
            Handler.Fallback.Respond(request =>
            {
                Unmatched.Add($"{request.Method} {request.RequestUri}");
                throw new InvalidOperationException($"Unexpected request {request.Method} {request.RequestUri}");
            });
        }

        public void Get(string path, string json) =>
            Handler.When(HttpMethod.Get, $"{Api}/{path}")
                .Respond(HttpStatusCode.OK, "application/json", json);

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

        public JsonElement Body(HttpMethod method, string path, int index = 0) =>
            JsonDocument.Parse(Bodies[$"{method} {path}"][index]).RootElement;

        public int Count(HttpMethod method, string path) =>
            Bodies.TryGetValue($"{method} {path}", out var list) ? list.Count : 0;

        public Task<ReconcileApplyResult> ApplyAsync(params ReconcileAction[] actions) =>
            new CoolifyProvider(Handler.ToHttpClient())
                .ApplyAsync(Credentials, new ReconcilePlan(actions), CancellationToken.None);
    }

    private static string TemplateJson(
        string buildPack = "nixpacks",
        int sourceId = 0,
        string baseDirectory = "/apps/api",
        bool autoDeploy = false,
        string dockerfileLocation = "/Dockerfile") => $$"""
        {
          "id": 12,
          "uuid": "tmpl-1",
          "name": "shop-api",
          "fqdn": "https://api.shop.example.com",
          "git_repository": "acme/shop",
          "git_branch": "release",
          "build_pack": "{{buildPack}}",
          "base_directory": "{{baseDirectory}}",
          "dockerfile_location": "{{dockerfileLocation}}",
          "ports_exposes": "3000",
          "start_command": "node server.js",
          "is_auto_deploy_enabled": {{(autoDeploy ? "true" : "false")}},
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

    private const string EnvironmentsJson = """
        [{ "id": 7, "uuid": "env-1", "name": "production" }]
        """;

    private static Harness CreateHarness(string templateJson, string existingApplications = "[]")
    {
        var harness = new Harness();
        harness.Get("applications/tmpl-1", templateJson);
        harness.Get("projects", """[{ "uuid": "proj-1", "name": "Shop" }]""");
        harness.Get("projects/proj-1/environments", EnvironmentsJson);
        harness.Get("applications", existingApplications);
        harness.Get("applications/app-worker", """{ "uuid": "app-worker", "name": "shop-api-worker", "git_branch": "release" }""");
        return harness;
    }

    private static readonly ReconcileAction.CreateApplication CreateWorker =
        new("worker", ServiceKind.Worker, "tmpl-1", "node worker.js");

    [Fact]
    public async Task EnsureEnvironment_ThatExists_SendsNoCreate()
    {
        var harness = new Harness();
        harness.Get("projects/proj-1/environments", EnvironmentsJson);

        var result = await harness.ApplyAsync(new ReconcileAction.EnsureEnvironment("proj-1", "production"));

        var outcome = Assert.Single(result.Outcomes);
        Assert.Equal(ReconcileActionStatus.Unchanged, outcome.Status);
        Assert.Equal(new KnownPlacement("proj-1", "env-1"), outcome.CreatedPlacement);
        Assert.Empty(harness.Unmatched);
    }

    [Fact]
    public async Task EnsureEnvironment_ThatIsMissing_PostsItsName()
    {
        var harness = new Harness();
        harness.Get("projects/proj-1/environments", EnvironmentsJson);
        harness.Capture(HttpMethod.Post, "projects/proj-1/environments", HttpStatusCode.Created, """{ "uuid": "env-staging" }""");

        var result = await harness.ApplyAsync(new ReconcileAction.EnsureEnvironment("proj-1", "staging"));

        var outcome = Assert.Single(result.Outcomes);
        Assert.Equal(ReconcileActionStatus.Applied, outcome.Status);
        Assert.Equal(new KnownPlacement("proj-1", "env-staging"), outcome.CreatedPlacement);
        var body = harness.Body(HttpMethod.Post, "projects/proj-1/environments");
        Assert.Equal("staging", body.GetProperty("name").GetString());
        Assert.Single(body.EnumerateObject());
        Assert.Empty(harness.Unmatched);
    }

    [Fact]
    public async Task CreateApplication_FromANixpacksTemplate_PostsADomainlessCopyWithItsOwnStartCommand()
    {
        var harness = CreateHarness(TemplateJson(autoDeploy: true));
        harness.Capture(HttpMethod.Post, "applications/public", HttpStatusCode.Created, """{ "uuid": "app-worker" }""");

        var result = await harness.ApplyAsync(CreateWorker);

        var outcome = Assert.Single(result.Outcomes);
        Assert.Equal(ReconcileActionStatus.Applied, outcome.Status);
        Assert.Equal("app-worker", outcome.CreatedApplicationId);
        Assert.Equal(new KnownPlacement("proj-1", "env-1"), outcome.CreatedPlacement);

        var body = harness.Body(HttpMethod.Post, "applications/public");
        Assert.False(body.TryGetProperty("autogenerate_domain", out _));
        Assert.False(body.TryGetProperty("domains", out _));
        Assert.Equal("shop-api-worker", body.GetProperty("name").GetString());
        Assert.Equal("node worker.js", body.GetProperty("start_command").GetString());
        Assert.Equal("/apps/api", body.GetProperty("base_directory").GetString());
        Assert.Equal("env-1", body.GetProperty("environment_uuid").GetString());
        Assert.Equal("proj-1", body.GetProperty("project_uuid").GetString());
        Assert.Equal("server-1", body.GetProperty("server_uuid").GetString());
        Assert.Equal("dest-1", body.GetProperty("destination_uuid").GetString());
        Assert.Equal("https://github.com/acme/shop", body.GetProperty("git_repository").GetString());
        Assert.Equal("release", body.GetProperty("git_branch").GetString());
        Assert.Equal("nixpacks", body.GetProperty("build_pack").GetString());
        Assert.Equal("3000", body.GetProperty("ports_exposes").GetString());
        Assert.False(body.GetProperty("instant_deploy").GetBoolean());
        Assert.True(body.GetProperty("is_auto_deploy_enabled").GetBoolean());
        Assert.Empty(harness.Unmatched);
    }

    [Fact]
    public async Task CreateApplication_FromAGithubAppTemplate_UsesThePrivateEndpointWithThatApp()
    {
        var harness = CreateHarness(TemplateJson(sourceId: 3));
        harness.Get("github-apps", """
            [{ "id": 2, "uuid": "gh-other", "name": "Other" }, { "id": 3, "uuid": "gh-3", "name": "Deploy" }]
            """);
        harness.Capture(HttpMethod.Post, "applications/private-github-app", HttpStatusCode.Created, """{ "uuid": "app-worker" }""");

        var result = await harness.ApplyAsync(CreateWorker);

        Assert.Equal(ReconcileActionStatus.Applied, Assert.Single(result.Outcomes).Status);
        var body = harness.Body(HttpMethod.Post, "applications/private-github-app");
        Assert.Equal("gh-3", body.GetProperty("github_app_uuid").GetString());
        Assert.Empty(harness.Unmatched);
    }

    [Theory]
    [InlineData("static", "ignores a start command")]
    [InlineData("dockercompose", "run it as a service in your compose file")]
    public async Task CreateApplication_FromAStaticOrComposeTemplate_IsRefusedWithoutCreating(string buildPack, string expected)
    {
        var harness = CreateHarness(TemplateJson(buildPack: buildPack));

        var result = await harness.ApplyAsync(CreateWorker);

        var outcome = Assert.Single(result.Outcomes);
        Assert.Equal(ReconcileActionStatus.Refused, outcome.Status);
        Assert.Contains(expected, outcome.Reason);
        Assert.Null(outcome.CreatedApplicationId);
        Assert.Empty(harness.Unmatched);
    }

    [Fact]
    public async Task CreateApplication_FromADockerfileTemplateOnFourSix_CreatesItThenTargetsTheWorkersStage()
    {
        var harness = CreateHarness(TemplateJson(buildPack: "dockerfile", dockerfileLocation: "/docker/Dockerfile.prod"));
        harness.Get("version", "4.6.0");
        harness.Capture(HttpMethod.Post, "applications/public", HttpStatusCode.Created, """{ "uuid": "app-worker" }""");
        harness.Capture(HttpMethod.Patch, "applications/app-worker", HttpStatusCode.OK, """{ "uuid": "app-worker" }""");

        var result = await harness.ApplyAsync(CreateWorker);

        var outcome = Assert.Single(result.Outcomes);
        Assert.Equal(ReconcileActionStatus.Applied, outcome.Status);
        Assert.Equal("app-worker", outcome.CreatedApplicationId);

        var body = harness.Body(HttpMethod.Post, "applications/public");
        Assert.Equal("dockerfile", body.GetProperty("build_pack").GetString());
        Assert.Equal("/docker/Dockerfile.prod", body.GetProperty("dockerfile_location").GetString());
        Assert.Equal("/apps/api", body.GetProperty("base_directory").GetString());
        // Coolify ignores start_command for a Dockerfile app; the stage is what picks the process.
        Assert.False(body.TryGetProperty("start_command", out _));
        // Nothing may build before the target is set, or the first build is the web server.
        Assert.False(body.GetProperty("instant_deploy").GetBoolean());
        Assert.False(body.TryGetProperty("autogenerate_domain", out _));

        var patch = harness.Body(HttpMethod.Patch, "applications/app-worker");
        Assert.Equal("deployat-worker-worker", patch.GetProperty("dockerfile_target_build").GetString());
        Assert.Single(patch.EnumerateObject());
        Assert.Empty(harness.Unmatched);
    }

    [Fact]
    public async Task CreateApplication_FromADockerfileTemplate_WhenTheTargetPatchFails_FailsSayingTheAppWouldBuildTheWebServer()
    {
        var harness = CreateHarness(TemplateJson(buildPack: "dockerfile"));
        harness.Get("version", "4.6.0");
        harness.Capture(HttpMethod.Post, "applications/public", HttpStatusCode.Created, """{ "uuid": "app-worker" }""");
        harness.Capture(HttpMethod.Patch, "applications/app-worker", HttpStatusCode.UnprocessableEntity,
            """{ "message": "Validation failed.", "errors": { "dockerfile_target_build": ["This field is not allowed."] } }""");

        var result = await harness.ApplyAsync(CreateWorker);

        var outcome = Assert.Single(result.Outcomes);
        Assert.Equal(ReconcileActionStatus.Failed, outcome.Status);
        Assert.Contains("web server", outcome.Reason);
        Assert.Contains("dockerfile_target_build", outcome.Reason);
        Assert.Equal("app-worker", outcome.CreatedApplicationId);
        Assert.Empty(harness.Unmatched);
    }

    [Fact]
    public async Task CreateApplication_FromADockerfileTemplateOnFourFive_IsRefusedWithoutCreating()
    {
        var harness = CreateHarness(TemplateJson(buildPack: "dockerfile"));
        harness.Get("version", "4.5.2");

        var result = await harness.ApplyAsync(CreateWorker);

        var outcome = Assert.Single(result.Outcomes);
        Assert.Equal(ReconcileActionStatus.Refused, outcome.Status);
        Assert.Contains("Coolify 4.5.2 cannot build a separate stage", outcome.Reason);
        Assert.Contains("'worker'", outcome.Reason);
        Assert.Contains("needs v4.6", outcome.Reason);
        Assert.Null(outcome.CreatedApplicationId);
        Assert.Equal(0, harness.Count(HttpMethod.Post, "applications/public"));
        Assert.Empty(harness.Unmatched);
    }

    [Fact]
    public async Task CreateApplication_FromADockerfileTemplate_WhenTheVersionCannotBeRead_FailsWithoutCreating()
    {
        var harness = CreateHarness(TemplateJson(buildPack: "dockerfile"));
        harness.Handler.When(HttpMethod.Get, $"{Api}/version").Respond(HttpStatusCode.InternalServerError);

        var result = await harness.ApplyAsync(CreateWorker);

        var outcome = Assert.Single(result.Outcomes);
        Assert.Equal(ReconcileActionStatus.Failed, outcome.Status);
        Assert.Contains("could not tell which Coolify version", outcome.Reason);
        Assert.Null(outcome.CreatedApplicationId);
        Assert.Equal(0, harness.Count(HttpMethod.Post, "applications/public"));
        Assert.Empty(harness.Unmatched);
    }

    [Fact]
    public async Task CreateApplication_WhenTheTemplateIsGone_Fails()
    {
        var harness = new Harness();
        harness.Handler.When(HttpMethod.Get, $"{Api}/applications/tmpl-1").Respond(HttpStatusCode.NotFound);

        var result = await harness.ApplyAsync(CreateWorker);

        var outcome = Assert.Single(result.Outcomes);
        Assert.Equal(ReconcileActionStatus.Failed, outcome.Status);
        Assert.Contains("no longer exists", outcome.Reason);
        Assert.Empty(harness.Unmatched);
    }

    [Fact]
    public async Task CreateApplication_WhenTheApplicationListCannotBeRead_FailsInsteadOfRiskingADuplicate()
    {
        var harness = CreateHarness(TemplateJson());
        harness.Handler.Clear();
        harness.Get("applications/tmpl-1", TemplateJson());
        harness.Get("projects", """[{ "uuid": "proj-1", "name": "Shop" }]""");
        harness.Get("projects/proj-1/environments", EnvironmentsJson);
        harness.Handler.When(HttpMethod.Get, $"{Api}/applications").Respond(HttpStatusCode.InternalServerError);
        harness.Capture(HttpMethod.Post, "applications/public", HttpStatusCode.Created, """{ "uuid": "app-worker" }""");

        var result = await harness.ApplyAsync(CreateWorker);

        var outcome = Assert.Single(result.Outcomes);
        Assert.Equal(ReconcileActionStatus.Failed, outcome.Status);
        Assert.Contains("existing copy", outcome.Reason);
        Assert.Equal(0, harness.Count(HttpMethod.Post, "applications/public"));
    }

    [Fact]
    public async Task CreateApplication_WhenThePostFails_FailsThatActionOnly_AndLaterActionsStillRun()
    {
        var harness = CreateHarness(TemplateJson());
        harness.Capture(HttpMethod.Post, "applications/public", HttpStatusCode.InternalServerError, """{ "message": "Server Error" }""");
        harness.Capture(HttpMethod.Patch, "applications/app-2", HttpStatusCode.OK, """{ "uuid": "app-2" }""");

        var result = await harness.ApplyAsync(
            CreateWorker,
            new ReconcileAction.ApplyKindSettings("b", "app-2", ServiceKind.Worker, true, new KindHealth.Off("worker")));

        Assert.Equal(2, result.Outcomes.Count);
        Assert.Equal(ReconcileActionStatus.Failed, result.Outcomes[0].Status);
        Assert.Contains("Server Error", result.Outcomes[0].Reason);
        Assert.Equal(ReconcileActionStatus.Applied, result.Outcomes[1].Status);
        Assert.Equal(1, harness.Count(HttpMethod.Patch, "applications/app-2"));
    }

    [Fact]
    public async Task CreateApplication_WhenTheProjectListCannotBeRead_FailsThatActionOnly_AndLaterActionsStillRun()
    {
        var harness = new Harness();
        harness.Get("applications/tmpl-1", TemplateJson());
        harness.Handler.When(HttpMethod.Get, $"{Api}/projects").Respond(HttpStatusCode.InternalServerError);
        harness.Capture(HttpMethod.Patch, "applications/app-2", HttpStatusCode.OK, """{ "uuid": "app-2" }""");

        var result = await harness.ApplyAsync(
            CreateWorker,
            new ReconcileAction.ApplyKindSettings("b", "app-2", ServiceKind.Worker, true, new KindHealth.Off("worker")));

        Assert.Equal(ReconcileActionStatus.Failed, result.Outcomes[0].Status);
        Assert.Equal(ReconcileActionStatus.Applied, result.Outcomes[1].Status);
        Assert.Empty(harness.Unmatched);
    }

    [Fact]
    public async Task CreateApplication_WhenTheGithubAppListCannotBeRead_FailsWithoutPosting()
    {
        var harness = CreateHarness(TemplateJson(sourceId: 3));
        harness.Handler.When(HttpMethod.Get, $"{Api}/github-apps").Respond(HttpStatusCode.InternalServerError);
        harness.Capture(HttpMethod.Post, "applications/private-github-app", HttpStatusCode.Created, """{ "uuid": "app-worker" }""");

        var result = await harness.ApplyAsync(CreateWorker);

        var outcome = Assert.Single(result.Outcomes);
        Assert.Equal(ReconcileActionStatus.Failed, outcome.Status);
        Assert.Equal(0, harness.Count(HttpMethod.Post, "applications/private-github-app"));
    }

    [Fact]
    public async Task CreateApplication_WhenTheSameAppAlreadyExists_ReusesItWithoutPosting()
    {
        var harness = CreateHarness(TemplateJson(), """
            [{ "uuid": "app-existing", "name": "shop-api-worker", "git_repository": "https://github.com/acme/shop",
               "git_branch": "release", "environment_id": 7 }]
            """);

        var result = await harness.ApplyAsync(CreateWorker);

        var outcome = Assert.Single(result.Outcomes);
        Assert.Equal(ReconcileActionStatus.Unchanged, outcome.Status);
        Assert.Equal("app-existing", outcome.CreatedApplicationId);
        Assert.Equal(new KnownPlacement("proj-1", "env-1"), outcome.CreatedPlacement);
        Assert.Empty(harness.Unmatched);
    }

    [Fact]
    public async Task CreateApplication_ReusingADockerfileWorker_StillSetsItsStageAndStaysUnchanged()
    {
        // An app left behind by a create whose target PATCH failed must get its stage on the next
        // deploy, or it keeps building the web server.
        var harness = CreateHarness(TemplateJson(buildPack: "dockerfile"), """
            [{ "uuid": "app-existing", "name": "shop-api-worker", "git_repository": "https://github.com/acme/shop",
               "git_branch": "release", "environment_id": 7 }]
            """);
        harness.Get("version", "4.6.0");
        harness.Capture(HttpMethod.Patch, "applications/app-existing", HttpStatusCode.OK, """{ "uuid": "app-existing" }""");

        var result = await harness.ApplyAsync(CreateWorker);

        var outcome = Assert.Single(result.Outcomes);
        Assert.Equal(ReconcileActionStatus.Unchanged, outcome.Status);
        Assert.Equal("app-existing", outcome.CreatedApplicationId);
        Assert.Equal(0, harness.Count(HttpMethod.Post, "applications/public"));
        var patch = harness.Body(HttpMethod.Patch, "applications/app-existing");
        Assert.Equal("deployat-worker-worker", patch.GetProperty("dockerfile_target_build").GetString());
        Assert.Empty(harness.Unmatched);
    }

    [Fact]
    public async Task ApplyKindSettings_Private_ClearsDomainsAndLeavesHealthAlone()
    {
        var harness = new Harness();
        harness.Capture(HttpMethod.Patch, "applications/app-1", HttpStatusCode.OK, """{ "uuid": "app-1" }""");

        var result = await harness.ApplyAsync(new ReconcileAction.ApplyKindSettings(
            "api", "app-1", ServiceKind.Private, RemoveDomains: true, new KindHealth.Unchanged()));

        Assert.Equal(ReconcileActionStatus.Applied, Assert.Single(result.Outcomes).Status);
        var body = harness.Body(HttpMethod.Patch, "applications/app-1");
        Assert.Equal(string.Empty, body.GetProperty("domains").GetString());
        Assert.DoesNotContain(body.EnumerateObject(), property => property.Name.StartsWith("health_check", StringComparison.Ordinal));
        Assert.Empty(harness.Unmatched);
    }

    [Fact]
    public async Task ApplyKindSettings_WorkerWithNothingToCheck_TurnsHealthOff()
    {
        var harness = new Harness();
        harness.Capture(HttpMethod.Patch, "applications/app-1", HttpStatusCode.OK, """{ "uuid": "app-1" }""");

        var result = await harness.ApplyAsync(new ReconcileAction.ApplyKindSettings(
            "worker", "app-1", ServiceKind.Worker, RemoveDomains: true, new KindHealth.Off("a worker serves nothing")));

        Assert.Equal(ReconcileActionStatus.Applied, Assert.Single(result.Outcomes).Status);
        var body = harness.Body(HttpMethod.Patch, "applications/app-1");
        Assert.False(body.GetProperty("health_check_enabled").GetBoolean());
        Assert.False(body.TryGetProperty("health_check_type", out _));
        Assert.Equal(string.Empty, body.GetProperty("domains").GetString());
        Assert.Equal(1, harness.Count(HttpMethod.Patch, "applications/app-1"));
        Assert.Empty(harness.Unmatched);
    }

    [Fact]
    public async Task ApplyKindSettings_WorkerWithACommand_ChecksHealthByRunningIt()
    {
        var harness = new Harness();
        harness.Capture(HttpMethod.Patch, "applications/app-1", HttpStatusCode.OK, """{ "uuid": "app-1" }""");

        var result = await harness.ApplyAsync(new ReconcileAction.ApplyKindSettings(
            "worker", "app-1", ServiceKind.Worker, RemoveDomains: false, new KindHealth.Command("test -f /tmp/alive")));

        Assert.Equal(ReconcileActionStatus.Applied, Assert.Single(result.Outcomes).Status);
        var body = harness.Body(HttpMethod.Patch, "applications/app-1");
        Assert.True(body.GetProperty("health_check_enabled").GetBoolean());
        Assert.Equal("cmd", body.GetProperty("health_check_type").GetString());
        Assert.Equal("test -f /tmp/alive", body.GetProperty("health_check_command").GetString());
        Assert.Equal(CoolifyApiSupport.HealthCheckIntervalSeconds, body.GetProperty("health_check_interval").GetInt32());
        Assert.Equal(CoolifyApiSupport.HealthCheckTimeoutSeconds, body.GetProperty("health_check_timeout").GetInt32());
        Assert.Equal(CoolifyApiSupport.HealthCheckRetries, body.GetProperty("health_check_retries").GetInt32());
        Assert.Equal(CoolifyApiSupport.HealthCheckStartPeriodSeconds, body.GetProperty("health_check_start_period").GetInt32());
        Assert.False(body.TryGetProperty("domains", out _));
        Assert.Empty(harness.Unmatched);
    }

    [Fact]
    public async Task ApplyKindSettings_WithNothingToChange_SendsNothing()
    {
        var harness = new Harness();

        var result = await harness.ApplyAsync(new ReconcileAction.ApplyKindSettings(
            "web", "app-1", ServiceKind.Web, RemoveDomains: false, new KindHealth.Unchanged()));

        Assert.Equal(ReconcileActionStatus.Unchanged, Assert.Single(result.Outcomes).Status);
        Assert.Empty(harness.Unmatched);
    }

    [Fact]
    public async Task DeleteApplication_ThatNeedsConsent_SendsNoRequest_AndWaitsForConsent()
    {
        var harness = new Harness();

        var result = await harness.ApplyAsync(
            new ReconcileAction.DeleteApplication("old-worker", "app-old", "the spec no longer declares it"));

        var outcome = Assert.Single(result.Outcomes);
        Assert.Equal(ReconcileActionStatus.SkippedNeedsConsent, outcome.Status);
        Assert.Equal("the spec no longer declares it", outcome.Reason);
        Assert.Empty(harness.Unmatched);
    }

    private const string ApprovedDeleteQuery =
        "delete_configurations=true&delete_volumes=false&docker_cleanup=true&delete_connected_networks=false";

    private static (MockHttpMessageHandler Handler, List<string> Sent) DeleteHarness(HttpStatusCode status, string json)
    {
        var handler = new MockHttpMessageHandler();
        var sent = new List<string>();
        handler.Fallback.Respond(request =>
        {
            sent.Add($"UNMATCHED {request.Method} {request.RequestUri}");
            throw new InvalidOperationException($"Unexpected request {request.Method} {request.RequestUri}");
        });
        handler.When(HttpMethod.Delete, $"{Api}/applications/app-old")
            .WithExactQueryString(ApprovedDeleteQuery)
            .Respond(request =>
            {
                sent.Add($"{request.Method} {request.RequestUri}");
                return new HttpResponseMessage(status)
                {
                    Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
                };
            });
        return (handler, sent);
    }

    private static Task<ReconcileApplyResult> ApplyApprovedDeleteAsync(MockHttpMessageHandler handler) =>
        new CoolifyProvider(handler.ToHttpClient()).ApplyAsync(
            Credentials,
            new ReconcilePlan([new ReconcileAction.DeleteApplication(
                "old-worker", "app-old", "the spec no longer declares it", RequiresConsent: false)]),
            CancellationToken.None);

    [Fact]
    public async Task DeleteApplication_Approved_SendsOneDeleteThatKeepsVolumes_AndIsApplied()
    {
        var (handler, sent) = DeleteHarness(HttpStatusCode.OK, """{ "message": "Application deletion request queued." }""");

        var result = await ApplyApprovedDeleteAsync(handler);

        Assert.Equal(ReconcileActionStatus.Applied, Assert.Single(result.Outcomes).Status);
        var request = Assert.Single(sent);
        Assert.Equal($"DELETE {Api}/applications/app-old?{ApprovedDeleteQuery}", request);
        Assert.Contains("delete_volumes=false", request);
    }

    [Fact]
    public async Task DeleteApplication_Approved_ThatIsAlreadyGone_IsUnchangedAndSaysSo()
    {
        var (handler, sent) = DeleteHarness(HttpStatusCode.NotFound, """{ "message": "Application not found." }""");

        var result = await ApplyApprovedDeleteAsync(handler);

        var outcome = Assert.Single(result.Outcomes);
        Assert.Equal(ReconcileActionStatus.Unchanged, outcome.Status);
        Assert.Equal("it was already gone from Coolify", outcome.Reason);
        Assert.Single(sent);
    }

    [Fact]
    public async Task DeleteApplication_Approved_ThatCoolifyRejects_FailsWithCoolifysMessage()
    {
        var (handler, sent) = DeleteHarness(HttpStatusCode.InternalServerError, """{ "message": "Server is not reachable." }""");

        var result = await ApplyApprovedDeleteAsync(handler);

        var outcome = Assert.Single(result.Outcomes);
        Assert.Equal(ReconcileActionStatus.Failed, outcome.Status);
        Assert.Contains("Server is not reachable.", outcome.Reason);
        Assert.Single(sent);
    }

    [Fact]
    public async Task DeleteApplication_Approved_ThatCoolifyRejectsWithoutABody_FailsNamingTheStatus()
    {
        var (handler, _) = DeleteHarness(HttpStatusCode.BadGateway, string.Empty);

        var result = await ApplyApprovedDeleteAsync(handler);

        var outcome = Assert.Single(result.Outcomes);
        Assert.Equal(ReconcileActionStatus.Failed, outcome.Status);
        Assert.Equal("Coolify did not remove it (502).", outcome.Reason);
    }

    [Fact]
    public async Task DeleteApplication_Approved_WithUnreadableCredentials_FailsWithoutSending()
    {
        var (handler, sent) = DeleteHarness(HttpStatusCode.OK, "{}");

        var result = await new CoolifyProvider(handler.ToHttpClient()).ApplyAsync(
            new ProviderCredentials("not-coolify-credentials"),
            new ReconcilePlan([new ReconcileAction.DeleteApplication("w", "app-old", "gone", RequiresConsent: false)]),
            CancellationToken.None);

        var outcome = Assert.Single(result.Outcomes);
        Assert.Equal(ReconcileActionStatus.Failed, outcome.Status);
        Assert.False(string.IsNullOrWhiteSpace(outcome.Reason));
        Assert.Empty(sent);
    }

    [Fact]
    public async Task Note_IsUnchanged()
    {
        var harness = new Harness();

        var result = await harness.ApplyAsync(new ReconcileAction.Note("Nothing to do."));

        Assert.Equal(ReconcileActionStatus.Unchanged, Assert.Single(result.Outcomes).Status);
        Assert.Empty(harness.Unmatched);
    }

    [Fact]
    public async Task OneFailedPatch_FailsThatActionOnly_AndLaterActionsStillRun()
    {
        var harness = new Harness();
        harness.Capture(HttpMethod.Patch, "applications/app-1", HttpStatusCode.InternalServerError, """{ "message": "Server Error" }""");
        harness.Capture(HttpMethod.Patch, "applications/app-2", HttpStatusCode.OK, """{ "uuid": "app-2" }""");

        var result = await harness.ApplyAsync(
            new ReconcileAction.ApplyKindSettings("a", "app-1", ServiceKind.Worker, true, new KindHealth.Off("worker")),
            new ReconcileAction.ApplyKindSettings("b", "app-2", ServiceKind.Worker, true, new KindHealth.Off("worker")),
            new ReconcileAction.Note("done"));

        Assert.Equal(3, result.Outcomes.Count);
        Assert.Equal(ReconcileActionStatus.Failed, result.Outcomes[0].Status);
        Assert.Contains("Server Error", result.Outcomes[0].Reason);
        Assert.Equal(ReconcileActionStatus.Applied, result.Outcomes[1].Status);
        Assert.Equal(ReconcileActionStatus.Unchanged, result.Outcomes[2].Status);
        Assert.Equal(1, harness.Count(HttpMethod.Patch, "applications/app-2"));
        Assert.Empty(harness.Unmatched);
    }

    [Fact]
    public async Task Cancellation_StopsTheApply()
    {
        var harness = new Harness();
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new CoolifyProvider(harness.Handler.ToHttpClient()).ApplyAsync(
                Credentials,
                new ReconcilePlan([new ReconcileAction.Note("x")]),
                cancellation.Token));
    }
}
