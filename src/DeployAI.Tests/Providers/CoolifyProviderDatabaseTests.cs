using System.Net;
using System.Net.Http.Json;
using DeployAI.Core.Providers;
using DeployAI.Providers.Coolify;
using RichardSzalay.MockHttp;

namespace DeployAI.Tests.Providers;

public class CoolifyProviderDatabaseTests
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
    public async Task EnsurePostgresAsync_CreatesDatabase_WhenNoneExists()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/applications/app-api")
            .Respond(HttpStatusCode.OK, "application/json", """
            {
              "uuid": "app-api",
              "name": "my-api",
              "project_uuid": "proj-1",
              "server_uuid": "server-1",
              "environment_name": "production",
              "environment_uuid": "env-1"
            }
            """);
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/databases")
            .Respond(HttpStatusCode.OK, "application/json", "[]");
        handler.When(HttpMethod.Post, $"{InstanceUrl}/api/v1/databases/postgresql")
            .Respond(HttpStatusCode.Created, "application/json", """{ "uuid": "db-new" }""");

        var provider = CreateProvider(handler);
        var result = await provider.EnsurePostgresAsync(
            Credentials,
            "app-api",
            "mydb",
            CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal("db-new", result!.ServiceId);
        Assert.Equal("mydb", result.ServiceName);
    }

    [Fact]
    // Real Coolify (v4) does not return project_uuid/server_uuid/environment_name on the
    // application payload — only a numeric environment_id and a destination. The provider must
    // resolve the project/environment by matching that id against each project's environments,
    // and fall back to the single server. Without this, DB provisioning silently no-ops.
    public async Task EnsurePostgresAsync_ResolvesProjectAndServer_FromEnvironmentId_WhenFlatFieldsMissing()
    {
        string? createBody = null;
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/applications/app-api")
            .Respond(HttpStatusCode.OK, "application/json", """
            {
              "uuid": "app-api",
              "name": "yemenconnect-api",
              "environment_id": 6,
              "build_pack": "dockerfile"
            }
            """);
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/servers")
            .Respond(HttpStatusCode.OK, "application/json", """[{ "uuid": "server-1", "name": "homelab" }]""");
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/projects")
            .Respond(HttpStatusCode.OK, "application/json", """[{ "uuid": "proj-1", "name": "smoke" }]""");
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/projects/proj-1/environments")
            .Respond(HttpStatusCode.OK, "application/json", """
            [{ "id": 6, "uuid": "env-uuid-6", "name": "production" }]
            """);
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/databases")
            .Respond(HttpStatusCode.OK, "application/json", "[]");
        handler.When(HttpMethod.Post, $"{InstanceUrl}/api/v1/databases/postgresql")
            .Respond(async req =>
            {
                createBody = await req.Content!.ReadAsStringAsync();
                return new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent("""{ "uuid": "db-new" }""")
                };
            });

        var provider = CreateProvider(handler);
        var result = await provider.EnsurePostgresAsync(
            Credentials,
            "app-api",
            "yemenhub",
            CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal("db-new", result!.ServiceId);
        Assert.NotNull(createBody);
        // The create must target the resolved project / environment / server, not blanks.
        Assert.Contains("\"project_uuid\":\"proj-1\"", createBody);
        Assert.Contains("\"server_uuid\":\"server-1\"", createBody);
        Assert.Contains("\"environment_name\":\"production\"", createBody);
        Assert.Contains("\"environment_uuid\":\"env-uuid-6\"", createBody);
    }

    [Fact]
    // Coolify reports the engine as `database_type: "standalone-postgresql"`, not `type:
    // "postgresql"`. Reading the wrong field left the engine null, so this "does one already
    // exist?" check never matched and every provisioning run created another database with the
    // same name — a live instance ended up with six identical Redis databases.
    public async Task EnsurePostgresAsync_ReusesExistingDatabase_WhenCoolifyReportsStandaloneDatabaseType()
    {
        var created = false;
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/applications/app-api")
            .Respond(HttpStatusCode.OK, "application/json", """
            {
              "uuid": "app-api",
              "name": "my-api",
              "project_uuid": "proj-1",
              "server_uuid": "server-1",
              "environment_name": "production",
              "environment_uuid": "env-1"
            }
            """);
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/databases")
            .Respond(HttpStatusCode.OK, "application/json", """
            [{ "uuid": "db-existing", "name": "mydb", "database_type": "standalone-postgresql" }]
            """);
        handler.When(HttpMethod.Post, $"{InstanceUrl}/api/v1/databases/postgresql")
            .Respond(_ =>
            {
                created = true;
                return new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent("""{ "uuid": "db-duplicate" }""")
                };
            });

        var provider = CreateProvider(handler);
        var result = await provider.EnsurePostgresAsync(Credentials, "app-api", "mydb", CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal("db-existing", result!.ServiceId);
        Assert.False(created, "an existing database must be reused instead of creating a duplicate");
    }

    [Fact]
    public async Task EnsureRedisAsync_ReusesExistingDatabase_WhenCoolifyReportsStandaloneDatabaseType()
    {
        var created = false;
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/applications/app-api")
            .Respond(HttpStatusCode.OK, "application/json", """
            {
              "uuid": "app-api",
              "name": "my-api",
              "project_uuid": "proj-1",
              "server_uuid": "server-1",
              "environment_name": "production",
              "environment_uuid": "env-1"
            }
            """);
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/databases")
            .Respond(HttpStatusCode.OK, "application/json", """
            [{ "uuid": "redis-existing", "name": "my-api-redis", "database_type": "standalone-redis" }]
            """);
        handler.When(HttpMethod.Post, $"{InstanceUrl}/api/v1/databases/redis")
            .Respond(_ =>
            {
                created = true;
                return new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent("""{ "uuid": "redis-duplicate" }""")
                };
            });

        var provider = CreateProvider(handler);
        var result = await provider.EnsureRedisAsync(Credentials, "app-api", CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal("redis-existing", result!.ServiceId);
        Assert.False(created, "an existing Redis must be reused instead of creating a duplicate");
    }

    [Fact]
    // A retried teardown has to be able to finish: the resource deleted on the first attempt is
    // already gone, and treating that as an error would make the delete permanently fail.
    public async Task DeleteDatabaseAsync_TreatsAlreadyDeletedAsSuccess()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Delete, $"{InstanceUrl}/api/v1/databases/db-gone")
            .Respond(HttpStatusCode.NotFound, "application/json", """{ "message": "Not found." }""");

        var provider = CreateProvider(handler);
        var exception = await Record.ExceptionAsync(() =>
            provider.DeleteDatabaseAsync(Credentials, "db-gone|env-1", CancellationToken.None));

        Assert.Null(exception);
    }

    [Fact]
    public async Task ResolveApplicationUrlAsync_ReturnsNormalizedFqdn()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/applications/app-api")
            .Respond(HttpStatusCode.OK, "application/json", """
            { "uuid": "app-api", "fqdn": "api.example.com" }
            """);

        var provider = CreateProvider(handler);
        var url = await provider.ResolveApplicationUrlAsync(
            Credentials,
            "app-api",
            CancellationToken.None);

        Assert.Equal("https://api.example.com", url);
    }

    [Fact]
    public async Task LinkDatabaseVariablesAsync_UpsertsConnectionString()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/databases/db-1")
            .Respond(HttpStatusCode.OK, "application/json", """
            {
              "postgres_connection_string": "postgres://user:pass@db:5432/app"
            }
            """);
        handler.When(HttpMethod.Patch, $"{InstanceUrl}/api/v1/applications/app-api/envs/bulk")
            .Respond(HttpStatusCode.Created, "application/json", """[{ "uuid": "env-1", "key": "DATABASE_URL" }]""");
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/applications/app-api/envs")
            .Respond("application/json", """
            [
              { "uuid": "env-1", "key": "DATABASE_URL", "value": "postgres://user:pass@db:5432/app" }
            ]
            """);

        var provider = CreateProvider(handler);
        var exception = await Record.ExceptionAsync(() => provider.LinkDatabaseVariablesAsync(
            Credentials,
            "app-api",
            [new DatabaseVariableLink("DATABASE_URL", "db-1")],
            CancellationToken.None));

        Assert.Null(exception);
    }

    [Fact]
    public async Task LinkDatabaseVariablesAsync_WritesEveryLinkInOneBulkPatch()
    {
        // Every database is read first, then every variable — each link plus DATABASE_URL's
        // POSTGRES_URL twin — goes out in a single /envs/bulk. This used to be one PATCH per key.
        var bodies = new List<string>();
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/databases/db-pg")
            .Respond(HttpStatusCode.OK, "application/json", """
            {
              "postgres_connection_string": "postgres://user:pass@db:5432/app"
            }
            """);
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/databases/db-redis")
            .Respond(HttpStatusCode.OK, "application/json", """
            {
              "internal_db_url": "redis://:secret@redis:6379"
            }
            """);
        var bulk = handler.When(HttpMethod.Patch, $"{InstanceUrl}/api/v1/applications/app-api/envs/bulk")
            .Respond(async request =>
            {
                bodies.Add(await request.Content!.ReadAsStringAsync());
                return new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent("[]") };
            });
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/applications/app-api/envs")
            .Respond("application/json", "[]");

        var provider = CreateProvider(handler);
        await provider.LinkDatabaseVariablesAsync(
            Credentials,
            "app-api",
            [
                new DatabaseVariableLink("DATABASE_URL", "db-pg"),
                new DatabaseVariableLink("ConnectionStrings__Redis", "db-redis")
            ],
            CancellationToken.None);

        Assert.Equal(1, handler.GetMatchCount(bulk));
        var keys = System.Text.Json.JsonDocument.Parse(Assert.Single(bodies)).RootElement
            .GetProperty("data").EnumerateArray()
            .Select(entry => entry.GetProperty("key").GetString())
            .ToList();
        Assert.Equal(["DATABASE_URL", "POSTGRES_URL", "ConnectionStrings__Redis"], keys);
    }

    [Fact]
    public async Task LinkDatabaseVariablesAsync_ReadThatThrowsOnALaterLink_WritesNothing()
    {
        // Reads happen before the one write, so a read that throws on the second link means the
        // first link is not written either -- the per-key loop had already written it. The
        // previous values stay in place and the next deploy retries the whole set. A read that
        // merely answers non-2xx is still skipped per link, not fatal.
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/databases/db-pg")
            .Respond(HttpStatusCode.OK, "application/json", """
            {
              "postgres_connection_string": "postgres://user:pass@db:5432/app"
            }
            """);
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/databases/db-redis")
            .Throw(new HttpRequestException("connection reset"));
        var bulk = handler.When(HttpMethod.Patch, $"{InstanceUrl}/api/v1/applications/app-api/envs/bulk")
            .Respond(HttpStatusCode.Created, "application/json", "[]");

        var provider = CreateProvider(handler);
        await Assert.ThrowsAnyAsync<Exception>(() => provider.LinkDatabaseVariablesAsync(
            Credentials,
            "app-api",
            [
                new DatabaseVariableLink("DATABASE_URL", "db-pg"),
                new DatabaseVariableLink("ConnectionStrings__Redis", "db-redis")
            ],
            CancellationToken.None));

        Assert.Equal(0, handler.GetMatchCount(bulk));
    }

    [Fact]
    public async Task LinkDatabaseVariablesAsync_RemovesDuplicateRecordsLeftByEarlierRuns()
    {
        // This is the path the duplicates arrived on, back when the upsert read before it wrote,
        // and the one where they do the most damage: a stale second DATABASE_URL points the
        // container at a database that may no longer exist. An affected app should be repaired by
        // being deployed, not by someone deleting rows by hand in Coolify's UI.
        //
        // env-1 (the survivor) has no DELETE handler, so deleting it fails this test.
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/databases/db-1")
            .Respond(HttpStatusCode.OK, "application/json", """
            {
              "postgres_connection_string": "postgres://user:pass@db:5432/app"
            }
            """);
        handler.When(HttpMethod.Patch, $"{InstanceUrl}/api/v1/applications/app-api/envs/bulk")
            .Respond(HttpStatusCode.Created, "application/json", """[{ "uuid": "env-1", "key": "DATABASE_URL" }]""");
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/applications/app-api/envs")
            .Respond("application/json", """
            [
              { "uuid": "env-1", "key": "DATABASE_URL", "value": "postgres://user:pass@db:5432/app" },
              { "uuid": "env-stale", "key": "DATABASE_URL", "value": "postgres://user:pass@gone:5432/app" },
              { "uuid": "env-2", "key": "POSTGRES_URL", "value": "postgres://user:pass@db:5432/app" }
            ]
            """);
        var deleteStaleCopy = handler
            .When(HttpMethod.Delete, $"{InstanceUrl}/api/v1/applications/app-api/envs/env-stale")
            .Respond(HttpStatusCode.OK, "application/json", "{}");

        var provider = CreateProvider(handler);
        await provider.LinkDatabaseVariablesAsync(
            Credentials,
            "app-api",
            [new DatabaseVariableLink("DATABASE_URL", "db-1")],
            CancellationToken.None);

        Assert.Equal(1, handler.GetMatchCount(deleteStaleCopy));
    }

    [Fact]
    public async Task EnsureRedisAsync_CreatesDatabase_WhenNoneExists()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/applications/app-api")
            .Respond(HttpStatusCode.OK, "application/json", """
            {
              "uuid": "app-api",
              "name": "my-api",
              "project_uuid": "proj-1",
              "server_uuid": "server-1",
              "environment_name": "production",
              "environment_uuid": "env-1"
            }
            """);
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/databases")
            .Respond(HttpStatusCode.OK, "application/json", "[]");
        handler.When(HttpMethod.Post, $"{InstanceUrl}/api/v1/databases/redis")
            .Respond(HttpStatusCode.Created, "application/json", """{ "uuid": "redis-new" }""");

        var provider = CreateProvider(handler);
        var result = await provider.EnsureRedisAsync(
            Credentials,
            "app-api",
            CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal("redis-new", result!.ServiceId);
        Assert.Equal("my-api-redis", result.ServiceName);
    }

    [Fact]
    public async Task DeleteDatabaseAsync_DeletesByUuid()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Delete, $"{InstanceUrl}/api/v1/databases/db-1")
            .Respond(HttpStatusCode.OK, "application/json", """{ "message": "Database deleted." }""");

        var provider = CreateProvider(handler);
        await provider.DeleteDatabaseAsync(
            Credentials,
            "db-1|env-1",
            CancellationToken.None);

        handler.VerifyNoOutstandingExpectation();
    }

    [Theory]
    // Npgsql cannot parse a postgres:// URI out of ASP.NET configuration — it needs keywords.
    [InlineData("postgres://user:pass@db:5432/app", "Host=db;Port=5432;Database=app;Username=user;Password=pass")]
    [InlineData("postgresql://u%40x:p%3Aw@host:5433/my-db", "Host=host;Port=5433;Database=my-db;Username=u@x;Password=p:w")]
    // StackExchange.Redis wants host:port with options, not a redis:// URI.
    [InlineData("redis://:secret@redis:6379", "redis:6379,password=secret")]
    [InlineData("redis://redis:6380", "redis:6380")]
    [InlineData("rediss://:secret@redis:6379", "redis:6379,password=secret,ssl=true")]
    // Already-keyword values and unknown schemes pass through untouched.
    [InlineData("Host=db;Database=app;Username=u;Password=p", "Host=db;Database=app;Username=u;Password=p")]
    // MySqlConnector, like Npgsql, wants keywords; a mysql:// URI under ConnectionStrings__ fails at startup.
    [InlineData("mysql://user:pass@db:3306/app", "Server=db;Port=3306;Database=app;User ID=user;Password=pass")]
    [InlineData("mariadb://u%40x:p%3Aw@maria:3307/my-db", "Server=maria;Port=3307;Database=my-db;User ID=u@x;Password=p:w")]
    [InlineData("mysql://user:pass@db/app", "Server=db;Port=3306;Database=app;User ID=user;Password=pass")]
    // The Mongo driver takes a URI even under ConnectionStrings__: it is never rewritten.
    [InlineData("mongodb://user:pass@mongo:27017/app?authSource=admin", "mongodb://user:pass@mongo:27017/app?authSource=admin")]
    public void ConvertUriToDotnetConnectionString_ConvertsPerScheme(string input, string expected)
    {
        Assert.Equal(expected, CoolifyProvider.ConvertUriToDotnetConnectionString(input));
    }

    [Fact]
    public async Task LinkDatabaseVariablesAsync_ConvertsUriForConnectionStringsKeys()
    {
        string? upsertBody = null;
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/databases/db-1")
            .Respond(HttpStatusCode.OK, "application/json", """
            {
              "postgres_connection_string": "postgres://user:pass@db:5432/app"
            }
            """);
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/applications/app-api/envs")
            .Respond(HttpStatusCode.OK, "application/json", "[]");
        handler.When(HttpMethod.Patch, $"{InstanceUrl}/api/v1/applications/app-api/envs/bulk")
            .Respond(async req =>
            {
                upsertBody = await req.Content!.ReadAsStringAsync();
                return new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent("""[{ "uuid": "env-1", "key": "ConnectionStrings__Default" }]""")
                };
            });

        var provider = CreateProvider(handler);
        await provider.LinkDatabaseVariablesAsync(
            Credentials,
            "app-api",
            [new DatabaseVariableLink("ConnectionStrings__Default", "db-1")],
            CancellationToken.None);

        Assert.NotNull(upsertBody);
        Assert.Contains("Host=db;Port=5432;Database=app;Username=user;Password=pass", upsertBody);
        Assert.DoesNotContain("postgres://", upsertBody);
    }

    [Fact]
    public async Task LinkDatabaseVariablesAsync_UpsertsRedisConnectionString()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/databases/db-redis")
            .Respond(HttpStatusCode.OK, "application/json", """
            {
              "internal_db_url": "redis://:secret@redis:6379"
            }
            """);
        handler.When(HttpMethod.Patch, $"{InstanceUrl}/api/v1/applications/app-api/envs/bulk")
            .Respond(HttpStatusCode.Created, "application/json", """[{ "uuid": "env-1", "key": "ConnectionStrings__Redis" }]""");
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/applications/app-api/envs")
            .Respond("application/json", """
            [
              { "uuid": "env-1", "key": "ConnectionStrings__Redis", "value": "redis://:secret@redis:6379" }
            ]
            """);

        var provider = CreateProvider(handler);
        var exception = await Record.ExceptionAsync(() => provider.LinkDatabaseVariablesAsync(
            Credentials,
            "app-api",
            [new DatabaseVariableLink("ConnectionStrings__Redis", "db-redis")],
            CancellationToken.None));

        Assert.Null(exception);
    }
}
