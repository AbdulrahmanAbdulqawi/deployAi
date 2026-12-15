using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DeployAI.Core.Exceptions;
using DeployAI.Core.Providers;
using DeployAI.Providers.Coolify;
using RichardSzalay.MockHttp;

namespace DeployAI.Tests.Providers;

public class CoolifyProviderManagementTests
{
    private const string InstanceUrl = "https://coolify.example.com";
    private const string ApiToken = "coolify-token";
    private static readonly ProviderCredentials Credentials =
        new(CoolifyCredentialStorage.Serialize(InstanceUrl, ApiToken));

    private static CoolifyProvider CreateProvider(MockHttpMessageHandler handler)
    {
        var client = handler.ToHttpClient();
        return new CoolifyProvider(client);
    }

    [Fact]
    public async Task CreateProjectAsync_CreatesPublicApplication()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/projects")
            .Respond(HttpStatusCode.OK, "application/json", """
            [{ "uuid": "proj-1", "name": "Main" }]
            """);
        // No pre-existing application: creating is not idempotent on Coolify, so the provider
        // checks for one with this name and repository before adding another.
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/applications")
            .Respond(HttpStatusCode.OK, "application/json", "[]");        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/servers")
            .Respond(HttpStatusCode.OK, "application/json", """
            [{ "uuid": "server-1", "name": "localhost" }]
            """);
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/projects/proj-1/environments")
            .Respond(HttpStatusCode.OK, "application/json", """
            [{ "uuid": "env-1", "name": "production" }]
            """);
        handler.When(HttpMethod.Post, $"{InstanceUrl}/api/v1/applications/public")
            .Respond(HttpStatusCode.Created, "application/json", """
            { "uuid": "app-new" }
            """);
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/applications/app-new")
            .Respond(HttpStatusCode.OK, "application/json", """
            { "uuid": "app-new", "name": "my-app", "fqdn": "https://my-app.example.com", "git_branch": "main" }
            """);

        var provider = CreateProvider(handler);
        var project = await provider.CreateProjectAsync(
            Credentials,
            new CreateProviderProjectRequest(
                "my-app",
                "acme/widget",
                null,
                GitBranch: "main"),
            CancellationToken.None);

        Assert.Equal("app-new", project.Id);
        Assert.Equal("my-app", project.Name);
        Assert.Equal("https://my-app.example.com", project.Url);
        Assert.Equal("main", project.GitBranch);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CreateProjectAsync_SendsTheRequestedAutoDeploySetting(bool autoDeploy)
    {
        // Regression: this was hardcoded to true. It overrode users who had turned auto-deploy off,
        // and it made a publish build the same commit more than once -- DeployAI writes generated
        // files (Dockerfile, compose) into the repository mid-publish, so Coolify's webhook started
        // a build for that commit while DeployAI was already deploying it. One observed publish ran
        // three concurrent builds of a single Next.js site: 6m19s, 11m10s and 11m17s, for an app
        // whose actual `next build` takes 16 seconds.
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/projects")
            .Respond(HttpStatusCode.OK, "application/json", """[{ "uuid": "proj-1", "name": "Main" }]""");
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/applications")
            .Respond(HttpStatusCode.OK, "application/json", "[]");
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/servers")
            .Respond(HttpStatusCode.OK, "application/json", """[{ "uuid": "server-1", "name": "localhost" }]""");
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/projects/proj-1/environments")
            .Respond(HttpStatusCode.OK, "application/json", """[{ "uuid": "env-1", "name": "production" }]""");

        string? sent = null;
        handler.When(HttpMethod.Post, $"{InstanceUrl}/api/v1/applications/public")
            .Respond(async req =>
            {
                sent = await req.Content!.ReadAsStringAsync();
                return new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent(
                        """{ "uuid": "app-new" }""",
                        System.Text.Encoding.UTF8,
                        "application/json")
                };
            });
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/applications/app-new")
            .Respond(HttpStatusCode.OK, "application/json", """{ "uuid": "app-new", "name": "my-app" }""");

        var provider = CreateProvider(handler);
        await provider.CreateProjectAsync(
            Credentials,
            new CreateProviderProjectRequest(
                "my-app", "acme/widget", null, GitBranch: "main", AutoDeployEnabled: autoDeploy),
            CancellationToken.None);

        Assert.NotNull(sent);
        Assert.Equal(
            autoDeploy,
            JsonDocument.Parse(sent!).RootElement.GetProperty("is_auto_deploy_enabled").GetBoolean());
    }

    private static (MockHttpMessageHandler Handler, List<string> Posted, List<string> Patched) CreateDomainHarness()
    {
        var handler = new MockHttpMessageHandler();
        var posted = new List<string>();
        var patched = new List<string>();
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/projects")
            .Respond(HttpStatusCode.OK, "application/json", """[{ "uuid": "proj-1", "name": "Main" }]""");
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/applications")
            .Respond(HttpStatusCode.OK, "application/json", "[]");
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/servers")
            .Respond(HttpStatusCode.OK, "application/json", """[{ "uuid": "server-1", "name": "localhost" }]""");
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/projects/proj-1/environments")
            .Respond(HttpStatusCode.OK, "application/json", """[{ "uuid": "env-1", "name": "production" }]""");
        handler.When(HttpMethod.Post, $"{InstanceUrl}/api/v1/applications/public")
            .Respond(async req =>
            {
                posted.Add(await req.Content!.ReadAsStringAsync());
                return new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent("""{ "uuid": "app-new" }""", System.Text.Encoding.UTF8, "application/json")
                };
            });
        handler.When(HttpMethod.Patch, $"{InstanceUrl}/api/v1/applications/app-new")
            .Respond(async req =>
            {
                patched.Add(await req.Content!.ReadAsStringAsync());
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{ "uuid": "app-new" }""", System.Text.Encoding.UTF8, "application/json")
                };
            });
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/applications/app-new")
            .Respond(HttpStatusCode.OK, "application/json", """{ "uuid": "app-new", "name": "my-app", "fqdn": "https://app.example.com" }""");
        return (handler, posted, patched);
    }

    [Fact]
    public async Task CreateProjectAsync_ByDefault_StillAsksCoolifyForADomain()
    {
        // Regression guard for plan item 3.13: adding WithoutDomain must leave every existing
        // create exactly as it was -- an autogenerated hostname, or the custom domain attached.
        var (handler, posted, patched) = CreateDomainHarness();

        await CreateProvider(handler).CreateProjectAsync(
            Credentials,
            new CreateProviderProjectRequest("my-app", "acme/widget", null, GitBranch: "main"),
            CancellationToken.None);

        var body = JsonDocument.Parse(Assert.Single(posted)).RootElement;
        Assert.True(body.GetProperty("autogenerate_domain").GetBoolean());
        Assert.False(body.TryGetProperty("domains", out _));
        Assert.False(body.TryGetProperty("destination_uuid", out _));
        Assert.Empty(patched);
    }

    [Fact]
    public async Task CreateProjectAsync_WithACustomDomain_StillAttachesIt()
    {
        var (handler, posted, patched) = CreateDomainHarness();

        await CreateProvider(handler).CreateProjectAsync(
            Credentials,
            new CreateProviderProjectRequest(
                "my-app", "acme/widget", null, GitBranch: "main", CustomDomain: "https://app.example.com"),
            CancellationToken.None);

        var body = JsonDocument.Parse(Assert.Single(posted)).RootElement;
        Assert.False(body.TryGetProperty("autogenerate_domain", out _));
        Assert.Contains("app.example.com", Assert.Single(patched));
    }

    [Fact]
    public async Task CreateProjectAsync_WithoutDomain_AsksForNoDomainAndAttachesNone()
    {
        var (handler, posted, patched) = CreateDomainHarness();

        await CreateProvider(handler).CreateProjectAsync(
            Credentials,
            new CreateProviderProjectRequest(
                "my-app", "acme/widget", null, GitBranch: "main",
                CustomDomain: "https://app.example.com", WithoutDomain: true),
            CancellationToken.None);

        var body = JsonDocument.Parse(Assert.Single(posted)).RootElement;
        Assert.False(body.TryGetProperty("autogenerate_domain", out _));
        Assert.False(body.TryGetProperty("domains", out _));
        Assert.Empty(patched);
    }

    [Fact]
    public async Task CreateProjectAsync_CreatesAnEnvironment_WhenTheProjectHasNone()
    {
        // Regression: a Coolify project with no environments dead-ended the deploy, and the only
        // way forward was for someone to open Coolify and add one by hand. That state is easy to
        // reach -- deleting a project's last environment leaves the project behind, and Coolify's
        // dashboard then stops listing it, so it is invisible until a deploy fails on it.
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/projects")
            .Respond(HttpStatusCode.OK, "application/json", """[{ "uuid": "proj-1", "name": "Main" }]""");
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/applications")
            .Respond(HttpStatusCode.OK, "application/json", "[]");
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/servers")
            .Respond(HttpStatusCode.OK, "application/json", """[{ "uuid": "server-1", "name": "localhost" }]""");
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/projects/proj-1/environments")
            .Respond(HttpStatusCode.OK, "application/json", "[]");

        string? createdBody = null;
        handler.When(HttpMethod.Post, $"{InstanceUrl}/api/v1/projects/proj-1/environments")
            .Respond(async req =>
            {
                createdBody = await req.Content!.ReadAsStringAsync();
                return new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent(
                        """{ "uuid": "env-created" }""",
                        System.Text.Encoding.UTF8,
                        "application/json")
                };
            });

        string? appBody = null;
        handler.When(HttpMethod.Post, $"{InstanceUrl}/api/v1/applications/public")
            .Respond(async req =>
            {
                appBody = await req.Content!.ReadAsStringAsync();
                return new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent(
                        """{ "uuid": "app-new" }""",
                        System.Text.Encoding.UTF8,
                        "application/json")
                };
            });
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/applications/app-new")
            .Respond(HttpStatusCode.OK, "application/json", """{ "uuid": "app-new", "name": "my-app" }""");

        var provider = CreateProvider(handler);
        var project = await provider.CreateProjectAsync(
            Credentials,
            new CreateProviderProjectRequest("my-app", "acme/widget", null, GitBranch: "main"),
            CancellationToken.None);

        Assert.Equal("app-new", project.Id);

        // Coolify rejects any field other than name on this endpoint with a 422.
        Assert.NotNull(createdBody);
        var createPayload = JsonDocument.Parse(createdBody!).RootElement;
        Assert.Equal("production", createPayload.GetProperty("name").GetString());
        Assert.Single(createPayload.EnumerateObject());

        // The environment it just created must be the one the application is placed in, otherwise
        // the app lands somewhere unrelated to the project the user chose.
        Assert.NotNull(appBody);
        Assert.Contains("\"environment_uuid\":\"env-created\"", appBody);
    }

    [Fact]
    public async Task CreateProjectAsync_ReusesTheExistingEnvironment_WhenCreateRacesTo409()
    {
        // Coolify answers 409 when the name already exists. Something else creating it between the
        // list and the create is the outcome we wanted, so it must not fail the deploy.
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/projects")
            .Respond(HttpStatusCode.OK, "application/json", """[{ "uuid": "proj-1", "name": "Main" }]""");
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/applications")
            .Respond(HttpStatusCode.OK, "application/json", "[]");
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/servers")
            .Respond(HttpStatusCode.OK, "application/json", """[{ "uuid": "server-1", "name": "localhost" }]""");

        var listCount = 0;
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/projects/proj-1/environments")
            .Respond(_ =>
            {
                listCount++;
                var body = listCount == 1
                    ? "[]"
                    : """[{ "uuid": "env-raced", "name": "production" }]""";
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json")
                };
            });
        handler.When(HttpMethod.Post, $"{InstanceUrl}/api/v1/projects/proj-1/environments")
            .Respond(HttpStatusCode.Conflict, "application/json", """{ "message": "Environment with this name already exists." }""");

        string? appBody = null;
        handler.When(HttpMethod.Post, $"{InstanceUrl}/api/v1/applications/public")
            .Respond(async req =>
            {
                appBody = await req.Content!.ReadAsStringAsync();
                return new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent(
                        """{ "uuid": "app-new" }""",
                        System.Text.Encoding.UTF8,
                        "application/json")
                };
            });
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/applications/app-new")
            .Respond(HttpStatusCode.OK, "application/json", """{ "uuid": "app-new", "name": "my-app" }""");

        var provider = CreateProvider(handler);
        var project = await provider.CreateProjectAsync(
            Credentials,
            new CreateProviderProjectRequest("my-app", "acme/widget", null, GitBranch: "main"),
            CancellationToken.None);

        Assert.Equal("app-new", project.Id);
        Assert.NotNull(appBody);
        Assert.Contains("\"environment_uuid\":\"env-raced\"", appBody);
    }

    [Fact]
    public async Task CreateProjectAsync_UsesPrivateGithubAppEndpoint()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/projects")
            .Respond(HttpStatusCode.OK, "application/json", "[]");
        handler.When(HttpMethod.Post, $"{InstanceUrl}/api/v1/projects")
            .Respond(HttpStatusCode.Created, "application/json", """{ "uuid": "proj-new" }""");
        // No pre-existing application: creating is not idempotent on Coolify, so the provider
        // checks for one with this name and repository before adding another.
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/applications")
            .Respond(HttpStatusCode.OK, "application/json", "[]");        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/servers")
            .Respond(HttpStatusCode.OK, "application/json", """[{ "uuid": "server-1", "name": "localhost" }]""");
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/projects/proj-new/environments")
            .Respond(HttpStatusCode.OK, "application/json", """[{ "uuid": "env-1", "name": "production" }]""");
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/github-apps")
            .Respond(HttpStatusCode.OK, "application/json", """[{ "uuid": "gh-app-1", "name": "Deploy" }]""");
        handler.When(HttpMethod.Post, $"{InstanceUrl}/api/v1/applications/private-github-app")
            .Respond(HttpStatusCode.Created, "application/json", """{ "uuid": "app-private" }""");
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/applications/app-private")
            .Respond(HttpStatusCode.OK, "application/json", """{ "uuid": "app-private", "name": "private-app" }""");

        var provider = CreateProvider(handler);
        var project = await provider.CreateProjectAsync(
            Credentials,
            new CreateProviderProjectRequest(
                "private-app",
                "acme/private-repo",
                null,
                GitBranch: "develop",
                IsPrivateRepository: true),
            CancellationToken.None);

        Assert.Equal("app-private", project.Id);
        Assert.Equal("private-app", project.Name);
    }

    /// <summary>
    /// The FastAPI test app (2026-12-15): its detected start reads the routed port as <c>$PORT</c>, and Coolify's
    /// API refuses a <c>$</c> outside single quotes, so creating the app failed with "The start command field
    /// format is invalid" and nothing was made. The same command inside <c>sh -c '…'</c> is accepted and the
    /// shell still reads the port.
    /// </summary>
    [Fact]
    public async Task CreateProjectAsync_SendsAStartThatReadsThePortInAFormCoolifyAccepts()
    {
        string? sent = null;
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/projects").Respond(HttpStatusCode.OK, "application/json", "[]");
        handler.When(HttpMethod.Post, $"{InstanceUrl}/api/v1/projects").Respond(HttpStatusCode.Created, "application/json", """{ "uuid": "proj-new" }""");
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/applications").Respond(HttpStatusCode.OK, "application/json", "[]");
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/servers").Respond(HttpStatusCode.OK, "application/json", """[{ "uuid": "server-1", "name": "localhost" }]""");
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/projects/proj-new/environments").Respond(HttpStatusCode.OK, "application/json", """[{ "uuid": "env-1", "name": "production" }]""");
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/github-apps").Respond(HttpStatusCode.OK, "application/json", """[{ "uuid": "gh-app-1", "name": "Deploy" }]""");
        handler.When(HttpMethod.Post, $"{InstanceUrl}/api/v1/applications/private-github-app")
            .Respond(request =>
            {
                sent = request.Content!.ReadAsStringAsync().Result;
                return new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent("""{ "uuid": "app-py" }""") };
            });
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/applications/app-py").Respond(HttpStatusCode.OK, "application/json", """{ "uuid": "app-py", "name": "py" }""");

        await CreateProvider(handler).CreateProjectAsync(
            Credentials,
            new CreateProviderProjectRequest("py", "acme/py", null, GitBranch: "main", IsPrivateRepository: true,
                StartCommand: "uvicorn main:app --host 0.0.0.0 --port $PORT"),
            CancellationToken.None);

        using var document = JsonDocument.Parse(sent!);
        var start = document.RootElement.GetProperty("start_command").GetString()!;
        Assert.Equal("sh -c 'uvicorn main:app --host 0.0.0.0 --port $PORT'", start);
        Assert.True(CoolifyCommandRules.IsAccepted(start));
    }

    [Fact]
    public async Task UpdateApplicationConfigAsync_SendsAStartThatReadsThePortInAFormCoolifyAccepts()
    {
        var (provider, body) = CaptureConfigSync("app-py");

        await provider.UpdateApplicationConfigAsync(
            Credentials,
            "app-py",
            new UpdateProviderApplicationConfigRequest(
                Framework: "fastapi", RootDirectory: "/", StartCommand: "gunicorn app:app --bind 0.0.0.0:$PORT", CoolifyBuildPack: "nixpacks"),
            CancellationToken.None);

        using var document = JsonDocument.Parse(body());
        Assert.Equal("sh -c 'gunicorn app:app --bind 0.0.0.0:$PORT'", document.RootElement.GetProperty("start_command").GetString());
    }

    /// <summary>
    /// The FastAPI test app's stored install, a bare <c>pip install -r requirements.txt</c>, failed every
    /// Nixpacks build with "pip: command not found" (2026-12-15). Apps created before the detector changed
    /// still hold it, so the writer sends it inside the virtual environment Nixpacks starts from.
    /// </summary>
    [Fact]
    public async Task UpdateApplicationConfigAsync_SendsABarePipInstallInsideNixpacksVirtualEnvironment()
    {
        var (provider, body) = CaptureConfigSync("app-py");

        await provider.UpdateApplicationConfigAsync(
            Credentials,
            "app-py",
            new UpdateProviderApplicationConfigRequest(
                Framework: "fastapi", RootDirectory: "/", InstallCommand: "pip install -r requirements.txt", CoolifyBuildPack: "nixpacks"),
            CancellationToken.None);

        using var document = JsonDocument.Parse(body());
        var install = document.RootElement.GetProperty("install_command").GetString()!;
        Assert.Equal("python -m venv --copies /opt/venv && . /opt/venv/bin/activate && pip install -r requirements.txt", install);
        Assert.True(CoolifyCommandRules.IsAccepted(install));
    }

    [Fact]
    public async Task UpsertEnvVarAsync_CreatesWhenMissing()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Patch, $"{InstanceUrl}/api/v1/applications/app-1/envs/bulk")
            .Respond(HttpStatusCode.Created, "application/json", """
            [{ "uuid": "env-1", "key": "API_URL", "value": "https://api.example.com" }]
            """);

        var provider = CreateProvider(handler);
        var envVar = await provider.UpsertEnvVarAsync(
            Credentials,
            "app-1",
            new UpsertProviderEnvVarRequest("API_URL", "https://api.example.com", "plain", []),
            CancellationToken.None);

        Assert.Equal("API_URL", envVar.Key);
        Assert.Equal("env-1", envVar.Id);
    }

    // Type and Targets used to be accepted and silently dropped, so a secret landed in Coolify
    // as a readable plain value and a build-time variable was never available to the build.
    [Fact]
    public async Task UpsertEnvVarAsync_SendsSecretAndPreviewFlags()
    {
        // These flags must ride on the bulk payload, not just exist somewhere in the provider.
        // Coolify's bulk handler assigns is_literal/is_multiline/is_shown_once from `?? false`, so
        // a payload that omits them does not leave them alone -- it clears them on every variable
        // it touches, un-marking secrets and letting Coolify interpolate $ and {} in values.
        var handler = new MockHttpMessageHandler();
        var sent = CaptureEnvVarBulk(handler, "env-1", "JWT_KEY");

        var provider = CreateProvider(handler);
        await provider.UpsertEnvVarAsync(
            Credentials,
            "app-1",
            new UpsertProviderEnvVarRequest("JWT_KEY", "s3cret-value", ProviderEnvVarTypes.Secret, ["preview"]),
            CancellationToken.None);

        var body = FirstBulkEntry(sent);
        Assert.True(body.GetProperty("is_shown_once").GetBoolean());
        Assert.True(body.GetProperty("is_preview").GetBoolean());
        // Coolify interpolates unescaped values; literal keeps $ and {} intact in generated keys.
        Assert.True(body.GetProperty("is_literal").GetBoolean());
        Assert.False(body.GetProperty("is_multiline").GetBoolean());
    }

    [Fact]
    public async Task UpsertEnvVarAsync_MarksBuildTimeVariables()
    {
        var handler = new MockHttpMessageHandler();
        var sent = CaptureEnvVarBulk(handler, "env-2", "API_BASE_URL");

        var provider = CreateProvider(handler);
        await provider.UpsertEnvVarAsync(
            Credentials,
            "app-1",
            new UpsertProviderEnvVarRequest(
                "API_BASE_URL", "https://api.example.com", ProviderEnvVarTypes.BuildTime, []),
            CancellationToken.None);

        var body = FirstBulkEntry(sent);
        // is_buildtime, not is_build_time. The latter is not a field Coolify has: the bulk endpoint
        // drops it in `only()` and the single-env endpoint rejects it as an unknown field, so the
        // old spelling meant build-time was never actually marked. This asserts Coolify's spelling
        // rather than our own, which is the only version worth testing.
        Assert.True(body.GetProperty("is_buildtime").GetBoolean());
        Assert.False(body.GetProperty("is_shown_once").GetBoolean());
    }

    [Fact]
    public async Task UpsertEnvVarAsync_NixpacksAptPackagesReachTheBuild_ButNotThePreviewCopy()
    {
        // Plan item 2.7: curl is added to NIXPACKS_APT_PKGS so a health-gated Nixpacks image can run
        // Coolify's check. Coolify passes NIXPACKS_* to the build only from a build-time variable, and
        // the production row is the one written -- a preview twin would leave production without curl.
        var handler = new MockHttpMessageHandler();
        var sent = CaptureEnvVarBulk(handler, "env-3", "NIXPACKS_APT_PKGS");

        var provider = CreateProvider(handler);
        await provider.UpsertEnvVarAsync(
            Credentials,
            "app-1",
            new UpsertProviderEnvVarRequest("NIXPACKS_APT_PKGS", "ffmpeg curl", ProviderEnvVarTypes.BuildTime, []),
            CancellationToken.None);

        var body = FirstBulkEntry(sent);
        Assert.Equal("NIXPACKS_APT_PKGS", body.GetProperty("key").GetString());
        Assert.Equal("ffmpeg curl", body.GetProperty("value").GetString());
        Assert.True(body.GetProperty("is_buildtime").GetBoolean());
        // Stated, not omitted: the batch sends is_preview on every entry (plan 3.4).
        Assert.False(body.GetProperty("is_preview").GetBoolean());
    }

    private sealed class SentBody
    {
        public string? Body { get; set; }
    }

    private static SentBody CaptureEnvVarBulk(MockHttpMessageHandler handler, string uuid, string key)
    {
        var sent = new SentBody();
        handler.When(HttpMethod.Patch, $"{InstanceUrl}/api/v1/applications/app-1/envs/bulk")
            .Respond(async request =>
            {
                sent.Body = await request.Content!.ReadAsStringAsync();
                return new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent(
                        $$"""[{ "uuid": "{{uuid}}", "key": "{{key}}" }]""",
                        System.Text.Encoding.UTF8,
                        "application/json")
                };
            });
        return sent;
    }

    /// <summary>The first (and for a single upsert, only) entry of the bulk request's data array.</summary>
    private static JsonElement FirstBulkEntry(SentBody sent) =>
        JsonDocument.Parse(sent.Body!).RootElement.GetProperty("data")[0];

    [Fact]
    public async Task UpsertEnvVarAsync_GoesThroughBulkEndpointWithoutReadingFirst()
    {
        // Regression: the previous implementation listed the app's env vars and then chose POST
        // (create) or PATCH (update) from what it saw. Two syncs could both read "absent" and
        // both create, and Coolify's create endpoint does not dedupe by key -- one application
        // ended up with 32 records for 16 keys, including two DATABASE_URLs pointing at
        // different Postgres instances.
        //
        // The list call is what makes the write non-atomic, so assert it does not happen at all:
        // the whole upsert must be the single server-side /envs/bulk request. MockHttp throws on
        // any request without a matching expectation, so a reintroduced GET fails here.
        var handler = new MockHttpMessageHandler();
        var bulk = handler.Expect(HttpMethod.Patch, $"{InstanceUrl}/api/v1/applications/app-1/envs/bulk")
            .WithPartialContent("\"key\":\"DATABASE_URL\"")
            .WithPartialContent("postgres://user:pw@db:5432/app")
            .Respond(HttpStatusCode.Created, "application/json", """
            [{ "uuid": "env-9", "key": "DATABASE_URL", "value": "postgres://user:pw@db:5432/app" }]
            """);

        var provider = CreateProvider(handler);
        var envVar = await provider.UpsertEnvVarAsync(
            Credentials,
            "app-1",
            new UpsertProviderEnvVarRequest(
                "DATABASE_URL", "postgres://user:pw@db:5432/app", "plain", []),
            CancellationToken.None);

        Assert.Equal("env-9", envVar.Id);
        Assert.Equal(1, handler.GetMatchCount(bulk));
        handler.VerifyNoOutstandingExpectation();
    }

    [Fact]
    public async Task ReconcileDuplicateEnvVarsAsync_KeepsFirstRecordPerKeyAndDeletesTheRest()
    {
        // Coolify's bulk handler resolves a key with ->where('key', $key)->first(), so the first
        // record is where every later write lands. The records after it are stale by construction:
        // they keep whatever they were created with and never receive an update again.
        //
        // No DELETE handler is registered for the survivors (env-1, env-3). MockHttp has no
        // matching handler for those requests, so deleting a survivor fails this test rather than
        // passing quietly -- asserting only the delete count would not catch it.
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/applications/app-1/envs")
            .Respond("application/json", """
            [
              { "uuid": "env-1", "key": "DATABASE_URL", "value": "postgres://user:pw@live:5432/app" },
              { "uuid": "env-2", "key": "DATABASE_URL", "value": "postgres://user:pw@decommissioned:5432/app" },
              { "uuid": "env-3", "key": "REDIS_URL", "value": "redis://cache:6379" },
              { "uuid": "env-4", "key": "DATABASE_URL", "value": "postgres://user:pw@older:5432/app" }
            ]
            """);
        var deleteSecondCopy = handler
            .When(HttpMethod.Delete, $"{InstanceUrl}/api/v1/applications/app-1/envs/env-2")
            .Respond(HttpStatusCode.OK, "application/json", "{}");
        var deleteThirdCopy = handler
            .When(HttpMethod.Delete, $"{InstanceUrl}/api/v1/applications/app-1/envs/env-4")
            .Respond(HttpStatusCode.OK, "application/json", "{}");

        var provider = CreateProvider(handler);
        var removed = await provider.ReconcileDuplicateEnvVarsAsync(
            Credentials,
            "app-1",
            CancellationToken.None);

        Assert.Equal(2, removed);
        Assert.Equal(1, handler.GetMatchCount(deleteSecondCopy));
        Assert.Equal(1, handler.GetMatchCount(deleteThirdCopy));
    }

    [Fact]
    public async Task ReconcileDuplicateEnvVarsAsync_LeavesAnApplicationWithoutDuplicatesUntouched()
    {
        // No DELETE handler is registered at all, so any delete attempt fails the test.
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/applications/app-1/envs")
            .Respond("application/json", """
            [
              { "uuid": "env-1", "key": "DATABASE_URL", "value": "postgres://user:pw@live:5432/app" },
              { "uuid": "env-2", "key": "REDIS_URL", "value": "redis://cache:6379" }
            ]
            """);

        var provider = CreateProvider(handler);
        var removed = await provider.ReconcileDuplicateEnvVarsAsync(
            Credentials,
            "app-1",
            CancellationToken.None);

        Assert.Equal(0, removed);
    }

    [Fact]
    public async Task ReconcileDuplicateEnvVarsAsync_TreatsKeysDifferingOnlyByCaseAsDistinct()
    {
        // Coolify stores variables in Postgres, where the key lookup is case-sensitive. These are
        // two independently resolvable records, not a duplicate pair, and deleting either would
        // drop a value the container still receives.
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/applications/app-1/envs")
            .Respond("application/json", """
            [
              { "uuid": "env-1", "key": "DATABASE_URL", "value": "postgres://user:pw@live:5432/app" },
              { "uuid": "env-2", "key": "database_url", "value": "postgres://user:pw@other:5432/app" }
            ]
            """);

        var provider = CreateProvider(handler);
        var removed = await provider.ReconcileDuplicateEnvVarsAsync(
            Credentials,
            "app-1",
            CancellationToken.None);

        Assert.Equal(0, removed);
    }

    [Fact]
    public async Task UpsertEnvVarAsync_SurfacesCoolifyErrorMessage()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Patch, $"{InstanceUrl}/api/v1/applications/app-1/envs/bulk")
            .Respond(HttpStatusCode.NotFound, "application/json", """
            { "message": "Application not found." }
            """);

        var provider = CreateProvider(handler);
        var ex = await Assert.ThrowsAsync<DeployAIException>(() => provider.UpsertEnvVarAsync(
            Credentials,
            "app-1",
            new UpsertProviderEnvVarRequest("API_URL", "https://api.example.com", "plain", []),
            CancellationToken.None));

        Assert.Contains("Application not found.", ex.Message);
    }

    [Fact]
    public async Task UpsertEnvVarAsync_TreatsUnexpectedResponseShapeAsApplied()
    {
        // The write has already succeeded by the time the body is parsed, so an unfamiliar shape
        // must not fail the call -- it only costs us the uuid.
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Patch, $"{InstanceUrl}/api/v1/applications/app-1/envs/bulk")
            .Respond(HttpStatusCode.Created, "application/json", """
            { "message": "Environment variables updated." }
            """);

        var provider = CreateProvider(handler);
        var envVar = await provider.UpsertEnvVarAsync(
            Credentials,
            "app-1",
            new UpsertProviderEnvVarRequest("API_URL", "https://api.example.com", "plain", []),
            CancellationToken.None);

        Assert.Equal("API_URL", envVar.Key);
        Assert.Equal("API_URL", envVar.Id);
    }

    [Fact]
    public async Task ListInfrastructureAsync_ReturnsProjectsServersAndGithubApps()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/projects")
            .Respond(HttpStatusCode.OK, "application/json", """[{ "uuid": "proj-1", "name": "Main" }]""");
        // No pre-existing application: creating is not idempotent on Coolify, so the provider
        // checks for one with this name and repository before adding another.
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/applications")
            .Respond(HttpStatusCode.OK, "application/json", "[]");        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/servers")
            .Respond(HttpStatusCode.OK, "application/json", """[{ "uuid": "server-1", "name": "localhost" }]""");
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/github-apps")
            .Respond(HttpStatusCode.OK, "application/json", """[{ "uuid": "gh-1", "name": "GitHub" }]""");

        var provider = CreateProvider(handler);
        var infrastructure = await provider.ListInfrastructureAsync(Credentials, CancellationToken.None);

        Assert.Single(infrastructure.Projects);
        Assert.Equal("proj-1", infrastructure.Projects[0].Id);
        Assert.Single(infrastructure.Servers);
        Assert.Single(infrastructure.GithubApps);
    }

    [Fact]
    public async Task UpdateApplicationConfigAsync_PatchesBuildPackPortAndClearsCustomLabels()
    {
        var handler = new MockHttpMessageHandler();
        string? capturedBody = null;
        handler.When(HttpMethod.Patch, $"{InstanceUrl}/api/v1/applications/app-1")
            .Respond(request =>
            {
                capturedBody = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{ "uuid": "app-1" }""", System.Text.Encoding.UTF8, "application/json")
                };
            });

        var provider = CreateProvider(handler);
        await provider.UpdateApplicationConfigAsync(
            Credentials,
            "app-1",
            new UpdateProviderApplicationConfigRequest(
                Framework: "angular",
                RootDirectory: "client",
                OutputDirectory: "dist/app/browser",
                BuildCommand: "npm run build"),
            CancellationToken.None);

        Assert.NotNull(capturedBody);
        using var document = System.Text.Json.JsonDocument.Parse(capturedBody!);
        var root = document.RootElement;
        Assert.Equal("nixpacks", root.GetProperty("build_pack").GetString());
        Assert.Equal("3000", root.GetProperty("ports_exposes").GetString());
        // Never sent. The proxy runs with exposedbydefault=false, so writing an empty label
        // set leaves the container with no traefik.enable and no router — reachable by
        // nothing, and not recoverable by redeploying, because the empty set is reapplied.
        Assert.False(root.TryGetProperty("custom_labels", out _));
        Assert.Equal("/client", root.GetProperty("base_directory").GetString());
        Assert.Equal("/dist/app/browser", root.GetProperty("publish_directory").GetString());
        Assert.Equal("npm run build", root.GetProperty("build_command").GetString());
    }

    [Fact]
    public async Task UpdateApplicationConfigAsync_ResolvesDockerfileBuildPackAndPort()
    {
        var handler = new MockHttpMessageHandler();
        string? capturedBody = null;
        handler.When(HttpMethod.Patch, $"{InstanceUrl}/api/v1/applications/app-2")
            .Respond(request =>
            {
                capturedBody = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{ "uuid": "app-2" }""", System.Text.Encoding.UTF8, "application/json")
                };
            });

        var provider = CreateProvider(handler);
        await provider.UpdateApplicationConfigAsync(
            Credentials,
            "app-2",
            new UpdateProviderApplicationConfigRequest(
                Framework: "dotnet",
                DockerfilePath: "src/Api/Dockerfile"),
            CancellationToken.None);

        Assert.NotNull(capturedBody);
        using var document = System.Text.Json.JsonDocument.Parse(capturedBody!);
        var root = document.RootElement;
        Assert.Equal("dockerfile", root.GetProperty("build_pack").GetString());
        Assert.Equal("8080", root.GetProperty("ports_exposes").GetString());
        // Never sent. The proxy runs with exposedbydefault=false, so writing an empty label
        // set leaves the container with no traefik.enable and no router — reachable by
        // nothing, and not recoverable by redeploying, because the empty set is reapplied.
        Assert.False(root.TryGetProperty("custom_labels", out _));
        Assert.Equal("src/Api/Dockerfile", root.GetProperty("dockerfile_location").GetString());
    }

    [Fact]
    public async Task UpdateApplicationConfigAsync_SendsTheBuildContextDeployAtChose_NotTheConfiguredRoot()
    {
        // D11 at the boundary. The website target is configured at "apps"; the Next.js app, and the
        // Dockerfile DeployAt generated for it, are in "apps/web". Sending the configured root made
        // Coolify look for /apps/Dockerfile, which does not exist.
        var (provider, body) = CaptureConfigSync("app-3");

        await provider.UpdateApplicationConfigAsync(
            Credentials,
            "app-3",
            new UpdateProviderApplicationConfigRequest(
                Framework: "next",
                RootDirectory: "apps",
                DockerfilePath: "/Dockerfile",
                ExposedPort: "3000",
                BuildContextDirectory: "/apps/web"),
            CancellationToken.None);

        using var document = JsonDocument.Parse(body());
        var root = document.RootElement;
        Assert.Equal("dockerfile", root.GetProperty("build_pack").GetString());
        Assert.Equal("/apps/web", root.GetProperty("base_directory").GetString());
        Assert.Equal("/Dockerfile", root.GetProperty("dockerfile_location").GetString());
    }

    [Fact]
    public async Task UpdateApplicationConfigAsync_SendsTheRepositoryRootAsTheBuildContext_WhenThatIsWhereTheAppIs()
    {
        // "/" is a real answer -- an app at the repository root -- not an absent one, so it must
        // still outrank a configured root that names some other directory.
        var (provider, body) = CaptureConfigSync("app-4");

        await provider.UpdateApplicationConfigAsync(
            Credentials,
            "app-4",
            new UpdateProviderApplicationConfigRequest(
                Framework: "next",
                RootDirectory: "frontend",
                DockerfilePath: "/Dockerfile",
                BuildContextDirectory: "/"),
            CancellationToken.None);

        using var document = JsonDocument.Parse(body());
        Assert.Equal("/", document.RootElement.GetProperty("base_directory").GetString());
    }

    [Fact]
    public async Task UpdateApplicationConfigAsync_IgnoresABuildContextForABuildThatIsNotADockerfile()
    {
        // The build context belongs to DeployAt's Dockerfile build. A target on Nixpacks with no
        // recorded Dockerfile builds from its configured root, whatever stale context it carries.
        var (provider, body) = CaptureConfigSync("app-5");

        await provider.UpdateApplicationConfigAsync(
            Credentials,
            "app-5",
            new UpdateProviderApplicationConfigRequest(
                Framework: "next",
                RootDirectory: "apps",
                CoolifyBuildPack: "nixpacks",
                BuildContextDirectory: "/apps/web"),
            CancellationToken.None);

        using var document = JsonDocument.Parse(body());
        Assert.Equal("nixpacks", document.RootElement.GetProperty("build_pack").GetString());
        Assert.Equal("/apps", document.RootElement.GetProperty("base_directory").GetString());
    }

    [Fact]
    public async Task UpdateApplicationConfigAsync_AnExplicitNixpacksPack_DoesNotUndoARecordedDockerfileBuild()
    {
        // Plan item 1.18. The wizard stores coolifyBuildPack at creation, before any provisioner has
        // run. A provisioner that later moved the app onto DeployAt's Dockerfile recorded where it
        // put the build; letting the creation-time "nixpacks" win would send the app straight back
        // to the build that could not see its environment (D9/D11).
        var (provider, body) = CaptureConfigSync("app-6");

        await provider.UpdateApplicationConfigAsync(
            Credentials,
            "app-6",
            new UpdateProviderApplicationConfigRequest(
                Framework: "next",
                RootDirectory: "apps",
                DockerfilePath: "/Dockerfile",
                CoolifyBuildPack: "nixpacks",
                BuildContextDirectory: "/apps/web"),
            CancellationToken.None);

        using var document = JsonDocument.Parse(body());
        Assert.Equal("dockerfile", document.RootElement.GetProperty("build_pack").GetString());
        Assert.Equal("/apps/web", document.RootElement.GetProperty("base_directory").GetString());
        Assert.Equal("/Dockerfile", document.RootElement.GetProperty("dockerfile_location").GetString());
    }

    [Theory]
    // A .NET server switched to DeployAt's Dockerfile still carries the Nixpacks publish commands
    // it was created with.
    [InlineData("dotnet", null, "dotnet publish -c Release -o out", "dotnet restore", "dotnet out/Api.dll")]
    // An SSR site carries its npm scripts and output directory.
    [InlineData("next", ".next", "npm run build", "npm ci", "npm run start")]
    public async Task UpdateApplicationConfigAsync_ADockerfileBuild_CarriesNoBuildInstallStartOrPublishSettings(
        string framework, string? outputDirectory, string buildCommand, string installCommand, string startCommand)
    {
        // Plan item 1.18. The Dockerfile is the whole build; these four describe a Nixpacks build
        // Coolify is not running -- the same mistake the compose branch already stopped making.
        var (provider, body) = CaptureConfigSync("app-df");

        await provider.UpdateApplicationConfigAsync(
            Credentials,
            "app-df",
            new UpdateProviderApplicationConfigRequest(
                Framework: framework,
                RootDirectory: "api",
                OutputDirectory: outputDirectory,
                BuildCommand: buildCommand,
                InstallCommand: installCommand,
                StartCommand: startCommand,
                DockerfilePath: "/Dockerfile",
                ExposedPort: "8080",
                BuildContextDirectory: "/api",
                HealthCheck: new ApplicationHealthCheck("/api/v1/health", "8080")),
            CancellationToken.None);

        using var document = JsonDocument.Parse(body());
        var root = document.RootElement;
        Assert.Equal("dockerfile", root.GetProperty("build_pack").GetString());
        Assert.False(root.TryGetProperty("build_command", out _));
        Assert.False(root.TryGetProperty("install_command", out _));
        Assert.False(root.TryGetProperty("start_command", out _));
        Assert.False(root.TryGetProperty("publish_directory", out _));

        // What the Dockerfile build does need is still sent.
        Assert.Equal("/Dockerfile", root.GetProperty("dockerfile_location").GetString());
        Assert.Equal("/api", root.GetProperty("base_directory").GetString());
        Assert.Equal("8080", root.GetProperty("ports_exposes").GetString());
        Assert.True(root.GetProperty("health_check_enabled").GetBoolean());
        Assert.Equal("/api/v1/health", root.GetProperty("health_check_path").GetString());
    }

    [Fact]
    public async Task UpdateApplicationConfigAsync_ANixpacksBuild_StillCarriesItsBuildInstallStartAndPublishSettings()
    {
        var (provider, body) = CaptureConfigSync("app-nx");

        await provider.UpdateApplicationConfigAsync(
            Credentials,
            "app-nx",
            new UpdateProviderApplicationConfigRequest(
                Framework: "angular",
                RootDirectory: "client",
                OutputDirectory: "dist/client/browser",
                BuildCommand: "npm run build",
                InstallCommand: "npm ci",
                StartCommand: "npx serve dist/client/browser"),
            CancellationToken.None);

        using var document = JsonDocument.Parse(body());
        var root = document.RootElement;
        Assert.Equal("nixpacks", root.GetProperty("build_pack").GetString());
        Assert.Equal("npm run build", root.GetProperty("build_command").GetString());
        Assert.Equal("npm ci", root.GetProperty("install_command").GetString());
        Assert.Equal("npx serve dist/client/browser", root.GetProperty("start_command").GetString());
        Assert.Equal("/dist/client/browser", root.GetProperty("publish_directory").GetString());
    }

    [Fact]
    public async Task UpdateApplicationConfigAsync_ANixpacksBuild_SendsTheMigrateThenStartCommandExactlyOnce()
    {
        // Plan item 2.5: the release step rides in start_command because Coolify's
        // pre_deployment_command runs in the old container. The PATCH must carry the wrapped
        // command byte for byte — JSON-escaped once, never wrapped or quoted a second time.
        var wrapped = DeployAI.Core.Deployments.Generation.ReleaseCommandWrapper.Wrap(
            "npx prisma migrate deploy", "cd api && node dist/index.js");
        Assert.StartsWith("sh -c '", wrapped);
        var (provider, body) = CaptureConfigSync("app-rel");

        await provider.UpdateApplicationConfigAsync(
            Credentials,
            "app-rel",
            new UpdateProviderApplicationConfigRequest(
                Framework: "express",
                RootDirectory: "/",
                StartCommand: wrapped,
                CoolifyBuildPack: "nixpacks"),
            CancellationToken.None);

        using var document = JsonDocument.Parse(body());
        var root = document.RootElement;
        Assert.Equal("nixpacks", root.GetProperty("build_pack").GetString());
        Assert.Equal(wrapped, root.GetProperty("start_command").GetString());
        Assert.Equal(1, CountOccurrences(body(), "sh -c"));
        // What reaches Coolify is a command its API validation accepts (MockHttp accepts anything).
        Assert.True(CoolifyCommandRules.IsAccepted(root.GetProperty("start_command").GetString()!));
    }

    private static int CountOccurrences(string text, string value)
    {
        var count = 0;
        for (var at = text.IndexOf(value, StringComparison.Ordinal); at >= 0; at = text.IndexOf(value, at + value.Length, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }

    [Fact]
    public async Task UpdateApplicationConfigAsync_ACompose_IsUnchangedByTheDockerfileRule()
    {
        // Compose wins over an explicit pack and over a recorded Dockerfile build, and carries none of
        // the single-build fields.
        var (provider, body) = CaptureConfigSync("app-cmp");

        await provider.UpdateApplicationConfigAsync(
            Credentials,
            "app-cmp",
            new UpdateProviderApplicationConfigRequest(
                Framework: "angular",
                RootDirectory: "client",
                OutputDirectory: "dist/client/browser",
                BuildCommand: "npm run build",
                InstallCommand: "npm ci",
                StartCommand: "npm start",
                DockerfilePath: "/Dockerfile",
                CoolifyBuildPack: "dockerfile",
                ComposeFileLocation: "docker-compose.coolify.yml",
                BuildContextDirectory: "/client"),
            CancellationToken.None);

        using var document = JsonDocument.Parse(body());
        var root = document.RootElement;
        Assert.Equal("dockercompose", root.GetProperty("build_pack").GetString());
        Assert.Equal("/", root.GetProperty("base_directory").GetString());
        Assert.Equal("/docker-compose.coolify.yml", root.GetProperty("docker_compose_location").GetString());
        foreach (var key in new[] { "build_command", "install_command", "start_command", "publish_directory", "dockerfile_location" })
        {
            Assert.False(root.TryGetProperty(key, out _), $"{key} was sent for a compose app.");
        }
    }

    private static (CoolifyProvider Provider, Func<string> Body) CaptureConfigSync(string appUuid)
    {
        var handler = new MockHttpMessageHandler();
        string? capturedBody = null;
        handler.When(HttpMethod.Patch, $"{InstanceUrl}/api/v1/applications/{appUuid}")
            .Respond(request =>
            {
                capturedBody = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($$"""{ "uuid": "{{appUuid}}" }""", System.Text.Encoding.UTF8, "application/json")
                };
            });

        return (CreateProvider(handler), () => capturedBody ?? throw new Xunit.Sdk.XunitException("No config sync was sent."));
    }

    // Doc 14 DD-9 at the boundary. Coolify's health check is off by default, and with it off a new
    // container counts as healthy the moment it starts: one that crashes two seconds later has
    // already replaced the one that worked. The config sync is the request that turns it on.

    [Fact]
    public async Task UpdateApplicationConfigAsync_GatesTheReleaseOnTheGeneratedDotnetHealthEndpoint()
    {
        var (provider, body) = CaptureConfigSync("app-hc-1");

        await provider.UpdateApplicationConfigAsync(
            Credentials,
            "app-hc-1",
            new UpdateProviderApplicationConfigRequest(
                Framework: "dotnet",
                RootDirectory: "api",
                DockerfilePath: "/Dockerfile",
                ExposedPort: "8080",
                BuildContextDirectory: "/api",
                HealthCheck: new ApplicationHealthCheck("/api/v1/health", "8080")),
            CancellationToken.None);

        using var document = JsonDocument.Parse(body());
        var root = document.RootElement;
        Assert.True(root.GetProperty("health_check_enabled").GetBoolean());
        Assert.Equal("/api/v1/health", root.GetProperty("health_check_path").GetString());
        Assert.Equal("8080", root.GetProperty("health_check_port").GetString());
        Assert.Equal("GET", root.GetProperty("health_check_method").GetString());
        Assert.Equal("http", root.GetProperty("health_check_scheme").GetString());
        // IPv4 loopback, not "localhost": busybox wget in an alpine image can resolve localhost to
        // ::1, and nginx's `listen 3000;` is IPv4 only, so the check would fail a working site.
        Assert.Equal("127.0.0.1", root.GetProperty("health_check_host").GetString());

        // Long enough for .NET to start and run its EF migrations at container start before a
        // failure counts, and a total window of minutes, not Coolify's 5 s x 10 default.
        var startPeriod = root.GetProperty("health_check_start_period").GetInt32();
        var interval = root.GetProperty("health_check_interval").GetInt32();
        var retries = root.GetProperty("health_check_retries").GetInt32();
        var timeout = root.GetProperty("health_check_timeout").GetInt32();
        Assert.InRange(startPeriod, 30, 120);
        Assert.InRange(startPeriod + interval * retries, 120, 600);
        Assert.InRange(timeout, 1, interval);
    }

    [Fact]
    public async Task UpdateApplicationConfigAsync_GatesAStaticWebsiteDeployAtBuildsOnItsRoot()
    {
        var (provider, body) = CaptureConfigSync("app-hc-2");

        await provider.UpdateApplicationConfigAsync(
            Credentials,
            "app-hc-2",
            new UpdateProviderApplicationConfigRequest(
                Framework: "angular",
                RootDirectory: "client",
                OutputDirectory: "dist/client/browser",
                DockerfilePath: "/Dockerfile",
                ExposedPort: "3000",
                BuildContextDirectory: "/client",
                HealthCheck: new ApplicationHealthCheck("/", "3000")),
            CancellationToken.None);

        using var document = JsonDocument.Parse(body());
        var root = document.RootElement;
        Assert.True(root.GetProperty("health_check_enabled").GetBoolean());
        Assert.Equal("/", root.GetProperty("health_check_path").GetString());
        Assert.Equal("3000", root.GetProperty("health_check_port").GetString());
    }

    [Fact]
    public async Task UpdateApplicationConfigAsync_TurnsTheHealthCheckOffExplicitly_WhenNoPathIsKnown()
    {
        // A user's own Dockerfile: DeployAt cannot know which path it answers on, or whether the image
        // has curl or wget at all -- and with neither, Coolify marks the container unhealthy and fails
        // every deploy. Sent as false rather than omitted, so the application does not keep a check
        // some earlier sync or a person set and nothing now vouches for.
        var (provider, body) = CaptureConfigSync("app-hc-3");

        await provider.UpdateApplicationConfigAsync(
            Credentials,
            "app-hc-3",
            new UpdateProviderApplicationConfigRequest(
                Framework: "next",
                RootDirectory: "web",
                DockerfilePath: "/Dockerfile",
                ExposedPort: "4000",
                BuildContextDirectory: "/web",
                HealthCheck: null),
            CancellationToken.None);

        using var document = JsonDocument.Parse(body());
        var root = document.RootElement;
        Assert.False(root.GetProperty("health_check_enabled").GetBoolean());
        Assert.False(root.TryGetProperty("health_check_path", out _));
        Assert.False(root.TryGetProperty("health_check_port", out _));
    }

    [Fact]
    public async Task UpdateApplicationConfigAsync_SendsNoHealthCheckFieldsForACompose()
    {
        // Coolify ignores its health check for the compose build pack (compose redeploys stop the old
        // containers first), so nothing about one is written there, even when a caller supplies one.
        var (provider, body) = CaptureConfigSync("app-hc-4");

        await provider.UpdateApplicationConfigAsync(
            Credentials,
            "app-hc-4",
            new UpdateProviderApplicationConfigRequest(
                Framework: "angular",
                RootDirectory: "client",
                ComposeFileLocation: "docker-compose.coolify.yml",
                HealthCheck: new ApplicationHealthCheck("/", "80")),
            CancellationToken.None);

        using var document = JsonDocument.Parse(body());
        var root = document.RootElement;
        Assert.Equal("dockercompose", root.GetProperty("build_pack").GetString());
        Assert.DoesNotContain(
            root.EnumerateObject(),
            property => property.Name.StartsWith("health_check", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ListProjectEnvironmentsAsync_ReturnsEnvironments()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/projects/proj-1/environments")
            .Respond(HttpStatusCode.OK, "application/json", """
            [
              { "uuid": "env-1", "name": "production" },
              { "uuid": "env-2", "name": "staging" }
            ]
            """);

        var provider = CreateProvider(handler);
        var environments = await provider.ListProjectEnvironmentsAsync(
            Credentials,
            "proj-1",
            CancellationToken.None);

        Assert.Equal(2, environments.Count);
        Assert.Equal("production", environments[0].Name);
        Assert.Equal("staging", environments[1].Name);
    }

    // ---- Creating a Coolify project by name -----------------------------------------------
    //
    // ResolveProjectUuidAsync could only create a project when the instance had none: with
    // several, it refused to guess and the first deploy into a new project was a manual step in
    // Coolify's UI (docs/gaps/database-provisioning.md). A name is an explicit choice, so with one
    // the provider creates the project -- or reuses the one that already carries that name, since
    // Coolify's POST /projects is not idempotent and a retried wizard step must not make two.

    [Fact]
    public async Task CreateProjectAsync_CreatesNamedCoolifyProject_WhenSeveralAlreadyExist()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/projects")
            .Respond(HttpStatusCode.OK, "application/json", """
            [{ "uuid": "proj-a", "name": "alpha" }, { "uuid": "proj-b", "name": "beta" }]
            """);
        string? projectBody = null;
        handler.When(HttpMethod.Post, $"{InstanceUrl}/api/v1/projects")
            .With(request => { projectBody = request.Content!.ReadAsStringAsync().Result; return true; })
            .Respond(HttpStatusCode.Created, "application/json", """{ "uuid": "proj-shapes" }""");
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/applications")
            .Respond(HttpStatusCode.OK, "application/json", "[]");
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/servers")
            .Respond(HttpStatusCode.OK, "application/json", """[{ "uuid": "server-1", "name": "localhost" }]""");
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/projects/proj-shapes/environments")
            .Respond(HttpStatusCode.OK, "application/json", """[{ "uuid": "env-1", "name": "production" }]""");
        string? appBody = null;
        handler.When(HttpMethod.Post, $"{InstanceUrl}/api/v1/applications/public")
            .With(request => { appBody = request.Content!.ReadAsStringAsync().Result; return true; })
            .Respond(HttpStatusCode.Created, "application/json", """{ "uuid": "app-1" }""");
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/applications/app-1")
            .Respond(HttpStatusCode.OK, "application/json", """{ "uuid": "app-1", "name": "web" }""");

        var provider = CreateProvider(handler);
        var project = await provider.CreateProjectAsync(
            Credentials,
            new CreateProviderProjectRequest("web", "acme/web", "angular", CoolifyProjectName: "deployai-shapes"),
            CancellationToken.None);

        Assert.Equal("app-1", project.Id);
        Assert.Contains("\"name\":\"deployai-shapes\"", projectBody);
        Assert.Contains("\"project_uuid\":\"proj-shapes\"", appBody);
    }

    [Fact]
    public async Task CreateProjectAsync_ReusesTheCoolifyProjectThatAlreadyHasThatName()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/projects")
            .Respond(HttpStatusCode.OK, "application/json", """
            [{ "uuid": "proj-a", "name": "alpha" }, { "uuid": "proj-shapes", "name": "DeployAI-Shapes" }]
            """);
        var created = 0;
        handler.When(HttpMethod.Post, $"{InstanceUrl}/api/v1/projects")
            .With(_ => { created++; return true; })
            .Respond(HttpStatusCode.Created, "application/json", """{ "uuid": "proj-dup" }""");
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/applications")
            .Respond(HttpStatusCode.OK, "application/json", "[]");
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/servers")
            .Respond(HttpStatusCode.OK, "application/json", """[{ "uuid": "server-1", "name": "localhost" }]""");
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/projects/proj-shapes/environments")
            .Respond(HttpStatusCode.OK, "application/json", """[{ "uuid": "env-1", "name": "production" }]""");
        string? appBody = null;
        handler.When(HttpMethod.Post, $"{InstanceUrl}/api/v1/applications/public")
            .With(request => { appBody = request.Content!.ReadAsStringAsync().Result; return true; })
            .Respond(HttpStatusCode.Created, "application/json", """{ "uuid": "app-1" }""");
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/applications/app-1")
            .Respond(HttpStatusCode.OK, "application/json", """{ "uuid": "app-1", "name": "web" }""");

        var provider = CreateProvider(handler);
        await provider.CreateProjectAsync(
            Credentials,
            new CreateProviderProjectRequest("web", "acme/web", "angular", CoolifyProjectName: "deployai-shapes"),
            CancellationToken.None);

        Assert.Equal(0, created);
        Assert.Contains("\"project_uuid\":\"proj-shapes\"", appBody);
    }

    [Fact]
    public async Task CreateProjectAsync_StillRefusesToGuess_WhenSeveralExistAndNothingWasChosen()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/projects")
            .Respond(HttpStatusCode.OK, "application/json", """
            [{ "uuid": "proj-a", "name": "alpha" }, { "uuid": "proj-b", "name": "beta" }]
            """);
        // The server is read before the project, so a refused create leaves nothing made.
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/servers")
            .Respond(HttpStatusCode.OK, "application/json", """[{ "uuid": "server-1", "name": "localhost" }]""");

        var provider = CreateProvider(handler);
        var error = await Assert.ThrowsAsync<DeployAIException>(() => provider.CreateProjectAsync(
            Credentials,
            new CreateProviderProjectRequest("web", "acme/web", "angular"),
            CancellationToken.None));

        Assert.Equal("coolify_project_ambiguous", error.ErrorCode);
    }

    // coolify-api.md §7.16: while is_static is on, Coolify wraps whatever image it built in nginx on
    // port 80, whatever the build pack, and nothing clears it. An app created static (DeployAt sets
    // it at creation for the static pack) and later moved onto a Dockerfile would serve nginx instead
    // of the app. A Dockerfile build therefore says so on every sync.

    private static async Task<JsonElement> SyncBodyAsync(UpdateProviderApplicationConfigRequest request)
    {
        var handler = new MockHttpMessageHandler();
        string? capturedBody = null;
        handler.When(HttpMethod.Patch, $"{InstanceUrl}/api/v1/applications/app-static")
            .Respond(message =>
            {
                capturedBody = message.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{ "uuid": "app-static" }""", System.Text.Encoding.UTF8, "application/json")
                };
            });

        await CreateProvider(handler).UpdateApplicationConfigAsync(Credentials, "app-static", request, CancellationToken.None);

        Assert.NotNull(capturedBody);
        return JsonDocument.Parse(capturedBody!).RootElement.Clone();
    }

    [Fact]
    public async Task UpdateApplicationConfigAsync_ADockerfileBuildTurnsIsStaticOff()
    {
        var body = await SyncBodyAsync(new UpdateProviderApplicationConfigRequest(
            Framework: "node",
            RootDirectory: "/",
            DockerfilePath: "/apps/api/Dockerfile",
            CoolifyBuildPack: "dockerfile",
            BuildContextDirectory: "/"));

        Assert.Equal("dockerfile", body.GetProperty("build_pack").GetString());
        Assert.False(body.GetProperty("is_static").GetBoolean());
    }

    [Fact]
    public async Task UpdateApplicationConfigAsync_ANixpacksBuildDoesNotSendIsStatic()
    {
        var body = await SyncBodyAsync(new UpdateProviderApplicationConfigRequest(
            Framework: "angular", RootDirectory: "client", OutputDirectory: "dist", BuildCommand: "npm run build"));

        Assert.Equal("nixpacks", body.GetProperty("build_pack").GetString());
        Assert.False(body.TryGetProperty("is_static", out _));
    }

    [Fact]
    public async Task UpdateApplicationConfigAsync_AnExplicitStaticPackWithoutABuildCommandStaysStatic_AndDoesNotSendIsStatic()
    {
        var body = await SyncBodyAsync(new UpdateProviderApplicationConfigRequest(
            Framework: "html", RootDirectory: "site", OutputDirectory: "/", CoolifyBuildPack: "static"));

        Assert.Equal("static", body.GetProperty("build_pack").GetString());
        Assert.False(body.TryGetProperty("is_static", out _));
    }

    [Fact]
    public async Task UpdateApplicationConfigAsync_AComposeBuildDoesNotSendIsStatic()
    {
        var body = await SyncBodyAsync(new UpdateProviderApplicationConfigRequest(
            Framework: "angular", RootDirectory: "client", ComposeFileLocation: "docker-compose.coolify.yml"));

        Assert.Equal("dockercompose", body.GetProperty("build_pack").GetString());
        Assert.False(body.TryGetProperty("is_static", out _));
    }

    // Plan item 2.22: Coolify keeps whatever start_command it was last sent, and the sync omits the
    // field when there is no start. Clearing a stale wrapper therefore has to be an explicit JSON null.

    [Fact]
    public async Task UpdateApplicationConfigAsync_ClearStartCommandSendsAnExplicitNullStart()
    {
        var body = await SyncBodyAsync(new UpdateProviderApplicationConfigRequest(
            Framework: "node", RootDirectory: "api", ClearStartCommand: true));

        Assert.Equal("nixpacks", body.GetProperty("build_pack").GetString());
        Assert.True(body.TryGetProperty("start_command", out var start), "start_command was omitted");
        Assert.Equal(JsonValueKind.Null, start.ValueKind);
    }

    [Fact]
    public async Task UpdateApplicationConfigAsync_WithoutClearStartCommand_AnEmptyStartIsOmitted()
    {
        var body = await SyncBodyAsync(new UpdateProviderApplicationConfigRequest(
            Framework: "node", RootDirectory: "api"));

        Assert.False(body.TryGetProperty("start_command", out _));
    }

    [Fact]
    public async Task UpdateApplicationConfigAsync_ClearStartCommandNeverOverridesAStartItSends()
    {
        var body = await SyncBodyAsync(new UpdateProviderApplicationConfigRequest(
            Framework: "node", RootDirectory: "api", StartCommand: "node server.js", ClearStartCommand: true));

        Assert.Equal("node server.js", body.GetProperty("start_command").GetString());
    }

    [Fact]
    public async Task UpdateApplicationConfigAsync_ADockerfileBuildNeverSendsAStartCommand_EvenWhenAskedToClear()
    {
        var body = await SyncBodyAsync(new UpdateProviderApplicationConfigRequest(
            Framework: "node",
            RootDirectory: "/",
            DockerfilePath: "/apps/api/Dockerfile",
            CoolifyBuildPack: "dockerfile",
            BuildContextDirectory: "/",
            ClearStartCommand: true));

        Assert.False(body.TryGetProperty("start_command", out _));
    }

    [Fact]
    public async Task UpdateApplicationConfigAsync_AComposeBuildNeverSendsAStartCommand_EvenWhenAskedToClear()
    {
        var body = await SyncBodyAsync(new UpdateProviderApplicationConfigRequest(
            Framework: "angular", RootDirectory: "client", ComposeFileLocation: "docker-compose.coolify.yml", ClearStartCommand: true));

        Assert.False(body.TryGetProperty("start_command", out _));
    }
}
