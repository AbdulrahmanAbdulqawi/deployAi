using System.Net;
using System.Text.Json;
using DeployAI.Core.AppSpec;
using DeployAI.Core.Providers;
using DeployAI.Providers.Coolify;
using RichardSzalay.MockHttp;

namespace DeployAI.Tests.Providers;

/// <summary>
/// Plan item 6.3 (owner decision D-T) at the Coolify boundary: on DeployAt's own servers every
/// container gets 1 CPU and 1 GB of memory. Coolify's default for both is "0", unlimited, so on a
/// box shared by every DeployAt user one tenant's leak or runaway build starves all the others
/// (docs/research/coolify-api.md §5 item 5).
/// </summary>
/// <remarks>
/// The limits ride on the platform connection itself, which only the platform resolver writes: a
/// Coolify the user connected never sees a <c>limits_*</c> field, created or patched. They are sent on
/// create and again on every deploy's config sync, because a limit set only at creation never reaches
/// the apps created before it existed.
/// </remarks>
public class CoolifyPlatformContainerLimitsTests
{
    private const string InstanceUrl = "https://coolify.deployat.test";
    private static readonly ContainerLimits Limits = new("1", "1g");

    private static readonly ProviderCredentials Platform =
        new(CoolifyCredentialStorage.Serialize(InstanceUrl, "operator-token", shared: true, Limits, "dest-u1")); // A shared create needs a destination since plan item 6.2.

    private static readonly ProviderCredentials Own =
        new(CoolifyCredentialStorage.Serialize(InstanceUrl, "own-token"));

    // ---- The connection ----

    [Fact]
    public void ThePlatformConnection_CarriesItsLimits()
    {
        Assert.Equal(Limits, CoolifyCredentialStorage.PlatformLimitsOf(Platform.Token));
    }

    [Fact]
    public void AUsersOwnCoolify_HasNoLimits()
    {
        Assert.Null(CoolifyCredentialStorage.PlatformLimitsOf(Own.Token));
        Assert.DoesNotContain("limits", Own.Token, StringComparison.Ordinal);
    }

    [Fact]
    public void LimitsOnAConnectionThatIsNotShared_AreIgnored()
    {
        // Only the platform resolver writes either field; a payload with limits but not shared is not one
        // it wrote, and a user's own Coolify is theirs to size.
        var notShared = CoolifyCredentialStorage.Serialize(InstanceUrl, "own-token", shared: false, Limits);

        Assert.Null(CoolifyCredentialStorage.PlatformLimitsOf(notShared));
    }

    [Theory]
    [InlineData("plain-token")]
    [InlineData("")]
    [InlineData(null)]
    public void ATokenThatIsNotACoolifyPayload_HasNoLimits(string? token)
    {
        Assert.Null(CoolifyCredentialStorage.PlatformLimitsOf(token));
    }

    [Fact]
    public void TheLimitsAreDescribedInWords()
    {
        Assert.Equal("1 CPU and 1 GB of memory", Limits.Describe());
        Assert.Equal("0.5 CPUs and 512 MB of memory", new ContainerLimits("0.5", "512m").Describe());
    }

    // ---- Applications: create ----

    private static (MockHttpMessageHandler Handler, Func<JsonElement> CreateBody) ApplicationCreateFixture()
    {
        var handler = new MockHttpMessageHandler();
        string? body = null;
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/projects")
            .Respond(HttpStatusCode.OK, "application/json", """[{ "uuid": "proj-mine", "name": "shop" }]""");
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/applications")
            .Respond(HttpStatusCode.OK, "application/json", "[]");
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/servers")
            .Respond(HttpStatusCode.OK, "application/json", """[{ "uuid": "server-1", "name": "shared" }]""");
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/projects/proj-mine/environments")
            .Respond(HttpStatusCode.OK, "application/json", """[{ "id": 3, "uuid": "env-mine", "name": "production" }]""");
        handler.When(HttpMethod.Post, $"{InstanceUrl}/api/v1/applications/public")
            .Respond(request =>
            {
                body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                return Json(HttpStatusCode.Created, """{ "uuid": "app-new" }""");
            });
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/applications/app-new")
            .Respond(HttpStatusCode.OK, "application/json", """{ "uuid": "app-new", "name": "shop", "git_branch": "main" }""");
        return (handler, () =>
        {
            Assert.NotNull(body);
            return JsonDocument.Parse(body!).RootElement.Clone();
        });
    }

    private static CreateProviderProjectRequest Shop() =>
        new("shop", "acme/shop", "node", GitBranch: "main", CoolifyProjectUuid: "proj-mine", CoolifyServerUuid: "server-1");

    [Fact]
    public async Task AnAppCreatedOnThePlatform_IsCreatedWithTheLimits()
    {
        var (handler, createBody) = ApplicationCreateFixture();

        await new CoolifyProvider(handler.ToHttpClient()).CreateProjectAsync(Platform, Shop(), CancellationToken.None);

        var body = createBody();
        Assert.Equal("1", body.GetProperty("limits_cpus").GetString());
        Assert.Equal("1g", body.GetProperty("limits_memory").GetString());
    }

    [Fact]
    public async Task AnAppCreatedOnAUsersOwnCoolify_GetsNoLimitsField()
    {
        var (handler, createBody) = ApplicationCreateFixture();

        await new CoolifyProvider(handler.ToHttpClient()).CreateProjectAsync(Own, Shop(), CancellationToken.None);

        AssertNoLimitsFields(createBody());
    }

    // ---- Applications: every deploy ----

    private static async Task<JsonElement> SyncAsync(ProviderCredentials credentials, UpdateProviderApplicationConfigRequest request)
    {
        var handler = new MockHttpMessageHandler();
        string? body = null;
        handler.When(HttpMethod.Patch, $"{InstanceUrl}/api/v1/applications/app-1")
            .Respond(message =>
            {
                body = message.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                return Json(HttpStatusCode.OK, """{ "uuid": "app-1" }""");
            });

        await new CoolifyProvider(handler.ToHttpClient()).UpdateApplicationConfigAsync(credentials, "app-1", request, CancellationToken.None);

        Assert.NotNull(body);
        return JsonDocument.Parse(body!).RootElement.Clone();
    }

    [Theory]
    [InlineData("node", null)]
    [InlineData("dotnet", "/Dockerfile")]
    public async Task EveryDeploysConfigSyncOnThePlatform_ReassertsTheLimits(string framework, string? dockerfile)
    {
        // An app created before 6.3 has Coolify's unlimited "0"; the next deploy's sync is what reaches it.
        var body = await SyncAsync(Platform, new UpdateProviderApplicationConfigRequest(framework, RootDirectory: "api", DockerfilePath: dockerfile, ExposedPort: "8080"));

        Assert.Equal("1", body.GetProperty("limits_cpus").GetString());
        Assert.Equal("1g", body.GetProperty("limits_memory").GetString());
    }

    [Fact]
    public async Task TheConfigSyncOnAUsersOwnCoolify_NeverTouchesLimits()
    {
        var body = await SyncAsync(Own, new UpdateProviderApplicationConfigRequest("node", RootDirectory: "api", ExposedPort: "8080"));

        AssertNoLimitsFields(body);
    }

    [Fact]
    public async Task AComposeAppsSync_SendsNoLimits_BecauseCoolifyTakesThemFromTheComposeFile()
    {
        // docs/research/coolify-api.md §5 item 5: compose apps take limits from the compose file, so a
        // limits_* field on the application would read as applied while every service ran unlimited.
        var body = await SyncAsync(Platform, new UpdateProviderApplicationConfigRequest(
            "angular", RootDirectory: "client", ComposeFileLocation: "docker-compose.coolify.yml"));

        AssertNoLimitsFields(body);
    }

    // ---- Databases ----

    private static MockHttpMessageHandler DatabaseFixture(
        string databases,
        out Func<string, JsonElement?> createBody,
        out Func<string, JsonElement?> patchBody)
    {
        var handler = new MockHttpMessageHandler();
        var creates = new Dictionary<string, string>();
        var patches = new Dictionary<string, string>();
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/applications/app-api")
            .Respond(HttpStatusCode.OK, "application/json", """
            {
              "uuid": "app-api",
              "name": "shop",
              "project_uuid": "proj-mine",
              "server_uuid": "server-1",
              "environment_id": 6,
              "environment_name": "production",
              "environment_uuid": "env-mine",
              "destination": { "uuid": "dest-u1" }
            }
            """);
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/databases")
            .Respond(HttpStatusCode.OK, "application/json", databases);
        foreach (var engine in new[] { "postgresql", "redis", "mysql", "mariadb", "mongodb" })
        {
            var captured = engine;
            handler.When(HttpMethod.Post, $"{InstanceUrl}/api/v1/databases/{engine}")
                .Respond(message =>
                {
                    creates[captured] = message.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                    return Json(HttpStatusCode.Created, $$"""{ "uuid": "db-new-{{captured}}" }""");
                });
        }

        handler.When(HttpMethod.Patch, $"{InstanceUrl}/api/v1/databases/*")
            .Respond(message =>
            {
                patches[message.RequestUri!.AbsolutePath.Split('/').Last()] = message.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                return Json(HttpStatusCode.OK, "{}");
            });

        createBody = engine => creates.TryGetValue(engine, out var b) ? JsonDocument.Parse(b).RootElement.Clone() : null;
        patchBody = uuid => patches.TryGetValue(uuid, out var b) ? JsonDocument.Parse(b).RootElement.Clone() : null;
        return handler;
    }

    [Theory]
    [InlineData(DatastoreEngine.Postgres, "postgresql")]
    [InlineData(DatastoreEngine.Redis, "redis")]
    [InlineData(DatastoreEngine.MySql, "mysql")]
    [InlineData(DatastoreEngine.MongoDb, "mongodb")]
    public async Task ADatabaseCreatedOnThePlatform_IsCreatedWithTheLimits(DatastoreEngine engine, string path)
    {
        var handler = DatabaseFixture("[]", out var createBody, out _);

        await new CoolifyProvider(handler.ToHttpClient()).EnsureDatastoreAsync(Platform, "app-api", engine, null, null, CancellationToken.None);

        var body = createBody(path);
        Assert.NotNull(body);
        Assert.Equal("1", body!.Value.GetProperty("limits_cpus").GetString());
        Assert.Equal("1g", body.Value.GetProperty("limits_memory").GetString());
    }

    [Theory]
    [InlineData(DatastoreEngine.Postgres, "postgresql")]
    [InlineData(DatastoreEngine.MySql, "mysql")]
    public async Task ADatabaseCreatedOnAUsersOwnCoolify_GetsNoLimitsField(DatastoreEngine engine, string path)
    {
        var handler = DatabaseFixture("[]", out var createBody, out _);

        await new CoolifyProvider(handler.ToHttpClient()).EnsureDatastoreAsync(Own, "app-api", engine, null, null, CancellationToken.None);

        AssertNoLimitsFields(createBody(path)!.Value);
    }

    [Theory]
    [InlineData(DatastoreEngine.Postgres, """[{ "uuid": "db-mine", "name": "shop-postgres", "database_type": "standalone-postgresql", "environment_id": 6 }]""")]
    [InlineData(DatastoreEngine.Redis, """[{ "uuid": "db-mine", "name": "shop-redis", "database_type": "standalone-redis", "environment_id": 6 }]""")]
    [InlineData(DatastoreEngine.MySql, """[{ "uuid": "db-mine", "name": "shop-mysql", "database_type": "standalone-mysql", "environment_id": 6 }]""")]
    public async Task ADatabaseThatAlreadyExistsOnThePlatform_HasTheLimitsReasserted(DatastoreEngine engine, string databases)
    {
        // The ensure runs every deploy; a database created before 6.3 is unlimited until this reaches it.
        var handler = DatabaseFixture(databases, out var createBody, out var patchBody);

        var result = await new CoolifyProvider(handler.ToHttpClient()).EnsureDatastoreAsync(Platform, "app-api", engine, null, null, CancellationToken.None);

        Assert.Equal("db-mine", result!.ServiceId);
        var patch = patchBody("db-mine");
        Assert.NotNull(patch);
        Assert.Equal("1", patch!.Value.GetProperty("limits_cpus").GetString());
        Assert.Equal("1g", patch.Value.GetProperty("limits_memory").GetString());
        Assert.Equal(2, patch.Value.EnumerateObject().Count());
    }

    [Fact]
    public async Task ADatabaseThatAlreadyExistsOnAUsersOwnCoolify_IsNotPatched()
    {
        var handler = DatabaseFixture(
            """[{ "uuid": "db-mine", "name": "shop-postgres", "database_type": "standalone-postgresql", "environment_id": 6 }]""",
            out _, out var patchBody);

        await new CoolifyProvider(handler.ToHttpClient()).EnsurePostgresAsync(Own, "app-api", null, CancellationToken.None);

        Assert.Null(patchBody("db-mine"));
    }

    [Fact]
    public async Task ALimitsPatchCoolifyRefuses_DoesNotFailTheEnsure()
    {
        // PATCH /databases is not yet confirmed on a live instance; a refusal must not take the app's
        // database away from a deploy that would otherwise succeed.
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/applications/app-api")
            .Respond(HttpStatusCode.OK, "application/json", """
            { "uuid": "app-api", "name": "shop", "project_uuid": "proj-mine", "server_uuid": "server-1",
              "environment_id": 6, "environment_name": "production", "environment_uuid": "env-mine" }
            """);
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/databases")
            .Respond(HttpStatusCode.OK, "application/json",
                """[{ "uuid": "db-mine", "name": "shop-postgres", "database_type": "standalone-postgresql", "environment_id": 6 }]""");
        var patch = handler.When(HttpMethod.Patch, $"{InstanceUrl}/api/v1/databases/db-mine")
            .Respond(HttpStatusCode.UnprocessableEntity, "application/json", """{ "message": "Validation failed." }""");

        var result = await new CoolifyProvider(handler.ToHttpClient()).EnsurePostgresAsync(Platform, "app-api", null, CancellationToken.None);

        Assert.Equal("db-mine", result!.ServiceId);
        Assert.Equal(1, handler.GetMatchCount(patch));
    }

    /// <summary>
    /// HttpClient's own timeout surfaces as a TaskCanceledException that is not the caller's token. Only an
    /// HttpRequestException was caught, so a slow PATCH escaped and failed an ensure whose database was
    /// already there (review of 6.3).
    /// </summary>
    [Fact]
    public async Task ALimitsPatchThatTimesOut_DoesNotFailTheEnsure()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/applications/app-api")
            .Respond(HttpStatusCode.OK, "application/json", """
            { "uuid": "app-api", "name": "shop", "project_uuid": "proj-mine", "server_uuid": "server-1",
              "environment_id": 6, "environment_name": "production", "environment_uuid": "env-mine" }
            """);
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/databases")
            .Respond(HttpStatusCode.OK, "application/json",
                """[{ "uuid": "db-mine", "name": "shop-postgres", "database_type": "standalone-postgresql", "environment_id": 6 }]""");
        handler.When(HttpMethod.Patch, $"{InstanceUrl}/api/v1/databases/db-mine")
            .Throw(new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout.",
                new TimeoutException()));

        var result = await new CoolifyProvider(handler.ToHttpClient()).EnsurePostgresAsync(Platform, "app-api", null, CancellationToken.None);

        Assert.Equal("db-mine", result!.ServiceId);
    }

    [Fact]
    public async Task TheCallersCancellation_StillCancelsTheEnsure()
    {
        using var cancel = new CancellationTokenSource();
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/applications/app-api")
            .Respond(HttpStatusCode.OK, "application/json", """
            { "uuid": "app-api", "name": "shop", "project_uuid": "proj-mine", "server_uuid": "server-1",
              "environment_id": 6, "environment_name": "production", "environment_uuid": "env-mine" }
            """);
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/databases")
            .Respond(HttpStatusCode.OK, "application/json",
                """[{ "uuid": "db-mine", "name": "shop-postgres", "database_type": "standalone-postgresql", "environment_id": 6 }]""");
        handler.When(HttpMethod.Patch, $"{InstanceUrl}/api/v1/databases/db-mine")
            .Respond(_ =>
            {
                cancel.Cancel();
                throw new TaskCanceledException("cancelled", null, cancel.Token);
            });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new CoolifyProvider(handler.ToHttpClient()).EnsurePostgresAsync(Platform, "app-api", null, cancel.Token));
    }

    private static void AssertNoLimitsFields(JsonElement body) =>
        Assert.DoesNotContain(body.EnumerateObject(), property => property.Name.StartsWith("limits_", StringComparison.Ordinal));

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };
}
