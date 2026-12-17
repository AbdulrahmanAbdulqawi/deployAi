using System.Net;
using DeployAI.Core.Providers;
using DeployAI.Providers.Coolify;
using RichardSzalay.MockHttp;

namespace DeployAI.Tests.Providers;

/// <summary>
/// "Reuse an existing one instead of creating a copy" on DeployAt's own Coolify (plan item 6.1), where
/// every tenant's resources share one instance. The lookups matched a database by name across the whole
/// Coolify, and an application with "environment unknown" as a match: tenant B asking for
/// <c>shop-postgres</c> was handed tenant A's database, credentials and data included.
/// </summary>
/// <remarks>
/// On a shared instance a resource is reused only when it is in the same environment as the app, and an
/// environment either side did not report rules it out. A Coolify the user connected keeps the lenient
/// match: everything on it is theirs.
/// </remarks>
public class CoolifySharedInstanceReuseTests
{
    private const string InstanceUrl = "https://coolify.deployat.test";
    private static readonly ProviderCredentials Shared =
        // Carries a destination: since plan item 6.2 a create on a shared Coolify with none is refused.
        new(CoolifyCredentialStorage.Serialize(InstanceUrl, "operator-token", shared: true, "dest-u1"));
    private static readonly ProviderCredentials Own =
        new(CoolifyCredentialStorage.Serialize(InstanceUrl, "own-token"));

    private static MockHttpMessageHandler DatabaseFixture(string databases, out MockedRequest createPostgres, out MockedRequest createRedis)
    {
        var handler = new MockHttpMessageHandler();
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
        createPostgres = handler.When(HttpMethod.Post, $"{InstanceUrl}/api/v1/databases/postgresql")
            .Respond(HttpStatusCode.Created, "application/json", """{ "uuid": "db-new" }""");
        createRedis = handler.When(HttpMethod.Post, $"{InstanceUrl}/api/v1/databases/redis")
            .Respond(HttpStatusCode.Created, "application/json", """{ "uuid": "redis-new" }""");
        return handler;
    }

    [Theory]
    [InlineData("""[{ "uuid": "db-tenant-a", "name": "shop-postgres", "database_type": "standalone-postgresql", "environment_id": 99 }]""")]
    [InlineData("""[{ "uuid": "db-tenant-a", "name": "shop-postgres", "database_type": "standalone-postgresql" }]""")]
    public async Task OnASharedCoolify_AnotherTenantsPostgresOfTheSameName_IsNotAdopted(string databases)
    {
        var handler = DatabaseFixture(databases, out var create, out _);

        var result = await new CoolifyProvider(handler.ToHttpClient()).EnsurePostgresAsync(Shared, "app-api", null, CancellationToken.None);

        Assert.Equal("db-new", result!.ServiceId);
        Assert.Equal(1, handler.GetMatchCount(create));
    }

    [Fact]
    public async Task OnASharedCoolify_ThisAppsOwnPostgres_IsStillReused()
    {
        var handler = DatabaseFixture(
            """[{ "uuid": "db-mine", "name": "shop-postgres", "database_type": "standalone-postgresql", "environment_id": 6 }]""",
            out var create, out _);

        var result = await new CoolifyProvider(handler.ToHttpClient()).EnsurePostgresAsync(Shared, "app-api", null, CancellationToken.None);

        Assert.Equal("db-mine", result!.ServiceId);
        Assert.Equal(0, handler.GetMatchCount(create));
    }

    [Fact]
    public async Task OnASharedCoolify_AnotherTenantsRedisOfTheSameName_IsNotAdopted()
    {
        var handler = DatabaseFixture(
            """[{ "uuid": "redis-tenant-a", "name": "shop-redis", "database_type": "standalone-redis", "environment_id": 99 }]""",
            out _, out var create);

        var result = await new CoolifyProvider(handler.ToHttpClient()).EnsureRedisAsync(Shared, "app-api", CancellationToken.None);

        Assert.Equal("redis-new", result!.ServiceId);
        Assert.Equal(1, handler.GetMatchCount(create));
    }

    [Fact]
    public async Task OnAnOwnCoolify_APostgresWhoseEnvironmentIsUnreported_IsStillReused()
    {
        var handler = DatabaseFixture(
            """[{ "uuid": "db-mine", "name": "shop-postgres", "database_type": "standalone-postgresql" }]""",
            out var create, out _);

        var result = await new CoolifyProvider(handler.ToHttpClient()).EnsurePostgresAsync(Own, "app-api", null, CancellationToken.None);

        Assert.Equal("db-mine", result!.ServiceId);
        Assert.Equal(0, handler.GetMatchCount(create));
    }

    private static MockHttpMessageHandler ApplicationFixture(string applications, out MockedRequest create)
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/projects")
            .Respond(HttpStatusCode.OK, "application/json", """[{ "uuid": "proj-mine", "name": "shop-u0123456789ab" }]""");
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/applications")
            .Respond(HttpStatusCode.OK, "application/json", applications);
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/servers")
            .Respond(HttpStatusCode.OK, "application/json", """[{ "uuid": "server-1", "name": "shared" }]""");
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/projects/proj-mine/environments")
            .Respond(HttpStatusCode.OK, "application/json", """[{ "id": 3, "uuid": "env-mine", "name": "production" }]""");
        create = handler.When(HttpMethod.Post, $"{InstanceUrl}/api/v1/applications/public")
            .Respond(HttpStatusCode.Created, "application/json", """{ "uuid": "app-new" }""");
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/applications/app-new")
            .Respond(HttpStatusCode.OK, "application/json", """{ "uuid": "app-new", "name": "shop", "git_branch": "main" }""");
        return handler;
    }

    private static CreateProviderProjectRequest Shop() =>
        new("shop", "acme/shop", null, GitBranch: "main", CoolifyProjectUuid: "proj-mine", CoolifyServerUuid: "server-1");

    [Theory]
    [InlineData("""[{ "uuid": "app-tenant-a", "name": "shop", "git_repository": "https://github.com/acme/shop", "environment_id": 7 }]""")]
    [InlineData("""[{ "uuid": "app-tenant-a", "name": "shop", "git_repository": "https://github.com/acme/shop" }]""")]
    public async Task OnASharedCoolify_AnotherTenantsAppOfTheSameNameAndRepository_IsNotReused(string applications)
    {
        var handler = ApplicationFixture(applications, out var create);

        var project = await new CoolifyProvider(handler.ToHttpClient()).CreateProjectAsync(Shared, Shop(), CancellationToken.None);

        Assert.Equal("app-new", project.Id);
        Assert.Equal(1, handler.GetMatchCount(create));
    }

    [Fact]
    public async Task OnASharedCoolify_TheSameAppInTheSameEnvironment_IsStillReused()
    {
        var handler = ApplicationFixture(
            """[{ "uuid": "app-mine", "name": "shop", "git_repository": "https://github.com/acme/shop", "environment_id": 3 }]""",
            out var create);

        var project = await new CoolifyProvider(handler.ToHttpClient()).CreateProjectAsync(Shared, Shop(), CancellationToken.None);

        Assert.Equal("app-mine", project.Id);
        Assert.Equal(0, handler.GetMatchCount(create));
    }
}
