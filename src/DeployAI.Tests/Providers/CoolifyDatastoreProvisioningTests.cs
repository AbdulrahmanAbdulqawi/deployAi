using System.Net;
using System.Text.Json;
using DeployAI.Core.AppSpec;
using DeployAI.Core.Exceptions;
using DeployAI.Core.Providers;
using DeployAI.Providers.Coolify;
using RichardSzalay.MockHttp;

namespace DeployAI.Tests.Providers;

/// <summary>
/// Plan item 3.27: Coolify creates MySQL, MariaDB and MongoDB beside an app through
/// <c>POST databases/{engine}</c>, and never twice. The field names follow Coolify's OpenAPI
/// (<c>docs/research/coolify-api.md</c> §2.6) and are not yet confirmed against a live instance.
/// </summary>
public class CoolifyDatastoreProvisioningTests
{
    private const string Api = "https://coolify.example.com/api/v1";

    private static readonly ProviderCredentials Credentials =
        new(CoolifyCredentialStorage.Serialize("https://coolify.example.com", "coolify-token"));

    private const string ApplicationJson = """
        {
          "uuid": "app-api",
          "name": "My API",
          "project_uuid": "proj-1",
          "server_uuid": "server-1",
          "environment_id": 7,
          "environment_name": "production",
          "environment_uuid": "env-1"
        }
        """;

    private static MockHttpMessageHandler HandlerWithApp(string databasesJson = "[]")
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{Api}/applications/app-api")
            .Respond("application/json", ApplicationJson);
        handler.When(HttpMethod.Get, $"{Api}/databases")
            .Respond("application/json", databasesJson);
        return handler;
    }

    private static Task<ProvisionedDatabaseService?> EnsureAsync(
        MockHttpMessageHandler handler,
        DatastoreEngine engine,
        string? preferredName = null,
        string? version = null) =>
        ((IProviderDatastoreProvisioning)new CoolifyProvider(handler.ToHttpClient()))
            .EnsureDatastoreAsync(Credentials, "app-api", engine, preferredName, version, CancellationToken.None);

    /// <summary>Captures the JSON body of the POST to <paramref name="path"/>.</summary>
    private static Func<JsonElement?> CapturePost(MockHttpMessageHandler handler, string path, string uuid = "db-new")
    {
        JsonElement? captured = null;
        handler.When(HttpMethod.Post, $"{Api}/{path}")
            .Respond(request =>
            {
                var text = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                captured = JsonDocument.Parse(text).RootElement.Clone();
                return new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent($$"""{ "uuid": "{{uuid}}" }""")
                };
            });
        return () => captured;
    }

    private static void AssertPlacement(JsonElement body, string name)
    {
        Assert.Equal("server-1", body.GetProperty("server_uuid").GetString());
        Assert.Equal("proj-1", body.GetProperty("project_uuid").GetString());
        Assert.Equal("production", body.GetProperty("environment_name").GetString());
        Assert.Equal("env-1", body.GetProperty("environment_uuid").GetString());
        Assert.Equal(name, body.GetProperty("name").GetString());
        Assert.True(body.GetProperty("instant_deploy").GetBoolean());
    }

    [Fact]
    public async Task MySql_PostsToDatabasesMysql_WithDatabaseAndUser()
    {
        var handler = HandlerWithApp();
        var body = CapturePost(handler, "databases/mysql");

        var result = await EnsureAsync(handler, DatastoreEngine.MySql);

        var json = Assert.NotNull(body());
        AssertPlacement(json, "my-api-mysql");
        Assert.Equal("my_api_mysql", json.GetProperty("mysql_database").GetString());
        Assert.Equal("my_api_mysql", json.GetProperty("mysql_user").GetString());
        Assert.False(json.TryGetProperty("image", out _));
        // Coolify generates the passwords; DeployAt never chooses or sends one.
        Assert.False(json.TryGetProperty("mysql_password", out _));
        Assert.False(json.TryGetProperty("mysql_root_password", out _));

        Assert.NotNull(result);
        Assert.Equal("db-new", result!.ServiceId);
        Assert.Equal("my-api-mysql", result.ServiceName);
        Assert.Equal("proj-1", result.ProjectId);
        Assert.Equal("env-1", result.EnvironmentId);
    }

    [Fact]
    public async Task MariaDb_PostsToDatabasesMariadb_WithDatabaseAndUser()
    {
        var handler = HandlerWithApp();
        var body = CapturePost(handler, "databases/mariadb");

        var result = await EnsureAsync(handler, DatastoreEngine.MariaDb, preferredName: "Shop DB");

        var json = Assert.NotNull(body());
        AssertPlacement(json, "shop-db");
        Assert.Equal("shop_db", json.GetProperty("mariadb_database").GetString());
        Assert.Equal("shop_db", json.GetProperty("mariadb_user").GetString());
        Assert.False(json.TryGetProperty("mysql_database", out _));
        Assert.Equal("shop-db", result!.ServiceName);
    }

    [Fact]
    public async Task LongName_TruncatesTheMySqlUserTo32Characters()
    {
        var handler = HandlerWithApp();
        var body = CapturePost(handler, "databases/mysql");

        await EnsureAsync(handler, DatastoreEngine.MySql, preferredName: "a-very-long-application-name-for-the-shop-mysql");

        var json = Assert.NotNull(body());
        Assert.Equal("a-very-long-application-name-for-the-shop-mysql", json.GetProperty("name").GetString());
        Assert.Equal("a_very_long_application_name_for_the_shop_mysql", json.GetProperty("mysql_database").GetString());
        Assert.Equal("a_very_long_application_name_for", json.GetProperty("mysql_user").GetString());
    }

    [Fact]
    public async Task MongoDb_PostsToDatabasesMongodb_WithInitdbDatabase()
    {
        var handler = HandlerWithApp();
        var body = CapturePost(handler, "databases/mongodb");

        var result = await EnsureAsync(handler, DatastoreEngine.MongoDb);

        var json = Assert.NotNull(body());
        AssertPlacement(json, "my-api-mongodb");
        Assert.Equal("my_api_mongodb", json.GetProperty("mongo_initdb_database").GetString());
        Assert.False(json.TryGetProperty("mongo_initdb_root_password", out _));
        Assert.Equal("db-new", result!.ServiceId);
    }

    [Fact]
    public async Task ExistingSameNameAndEngineInTheSameEnvironment_IsReturned_AndNothingIsPosted()
    {
        var handler = HandlerWithApp("""
            [
              { "uuid": "db-pg", "name": "my-api-mysql", "database_type": "standalone-postgresql", "environment_id": 7 },
              { "uuid": "db-existing", "name": "my-api-mysql", "database_type": "standalone-mysql", "environment_id": 7 }
            ]
            """);
        var post = handler.When(HttpMethod.Post, $"{Api}/databases/mysql")
            .Respond(HttpStatusCode.Created, "application/json", """{ "uuid": "db-duplicate" }""");

        var result = await EnsureAsync(handler, DatastoreEngine.MySql);

        Assert.Equal(0, handler.GetMatchCount(post));
        Assert.NotNull(result);
        Assert.Equal("db-existing", result!.ServiceId);
        Assert.Equal("my-api-mysql", result.ServiceName);
        Assert.Equal("env-1", result.EnvironmentId);
    }

    [Fact]
    public async Task SameNameInAnotherEnvironment_IsNotReused()
    {
        var handler = HandlerWithApp("""
            [{ "uuid": "db-staging", "name": "my-api-mongodb", "database_type": "standalone-mongodb", "environment_id": 99 }]
            """);
        var body = CapturePost(handler, "databases/mongodb");

        var result = await EnsureAsync(handler, DatastoreEngine.MongoDb);

        Assert.NotNull(body());
        Assert.Equal("db-new", result!.ServiceId);
    }

    [Fact]
    public async Task MariaDbIsNotMistakenForMySql()
    {
        var handler = HandlerWithApp("""
            [{ "uuid": "db-maria", "name": "my-api-mysql", "database_type": "standalone-mariadb", "environment_id": 7 }]
            """);
        var body = CapturePost(handler, "databases/mysql");

        var result = await EnsureAsync(handler, DatastoreEngine.MySql);

        Assert.NotNull(body());
        Assert.Equal("db-new", result!.ServiceId);
    }

    [Fact]
    public async Task DatabaseListThatCannotBeRead_Throws_AndNothingIsPosted()
    {
        // "Could not look" must not become "found nothing": creating here is how a retry ends up
        // with two databases and an app pointed at the empty one.
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{Api}/applications/app-api")
            .Respond("application/json", ApplicationJson);
        handler.When(HttpMethod.Get, $"{Api}/databases")
            .Respond(HttpStatusCode.BadGateway);
        var post = handler.When(HttpMethod.Post, $"{Api}/databases/mysql")
            .Respond(HttpStatusCode.Created, "application/json", """{ "uuid": "db-new" }""");

        var error = await Assert.ThrowsAsync<DeployAIException>(() => EnsureAsync(handler, DatastoreEngine.MySql));

        Assert.Equal("coolify_api_error", error.ErrorCode);
        Assert.Equal(0, handler.GetMatchCount(post));
    }

    [Fact]
    public async Task PlainVersionTag_SetsImage()
    {
        var handler = HandlerWithApp();
        var body = CapturePost(handler, "databases/mysql");

        await EnsureAsync(handler, DatastoreEngine.MySql, version: "8.4");

        Assert.Equal("mysql:8.4", Assert.NotNull(body()).GetProperty("image").GetString());
    }

    [Theory]
    [InlineData("${V}")]
    [InlineData("8.4 --privileged")]
    [InlineData("")]
    public async Task VersionThatIsNotAPlainTag_LeavesImageUnset(string version)
    {
        var handler = HandlerWithApp();
        var body = CapturePost(handler, "databases/mongodb");

        await EnsureAsync(handler, DatastoreEngine.MongoDb, version: version);

        Assert.False(Assert.NotNull(body()).TryGetProperty("image", out _));
    }

    [Fact]
    public async Task ErrorBody_ThrowsWithCoolifysMessage()
    {
        var handler = HandlerWithApp();
        handler.When(HttpMethod.Post, $"{Api}/databases/mariadb")
            .Respond(HttpStatusCode.UnprocessableEntity, "application/json",
                """{ "message": "Server is not reachable." }""");

        var error = await Assert.ThrowsAsync<DeployAIException>(() => EnsureAsync(handler, DatastoreEngine.MariaDb));

        Assert.Equal("coolify_api_error", error.ErrorCode);
        Assert.Equal("Server is not reachable.", error.Message);
    }

    [Fact]
    public async Task ErrorWithoutBody_ThrowsNamingTheEngineAndStatus()
    {
        var handler = HandlerWithApp();
        handler.When(HttpMethod.Post, $"{Api}/databases/mongodb")
            .Respond(HttpStatusCode.InternalServerError);

        var error = await Assert.ThrowsAsync<DeployAIException>(() => EnsureAsync(handler, DatastoreEngine.MongoDb));

        Assert.Equal("Could not create MongoDB on Coolify (500).", error.Message);
    }

    [Fact]
    public async Task CreateResponseThatIsNotJson_ThrowsCoolifyApiError_NotARawJsonException()
    {
        var handler = HandlerWithApp();
        handler.When(HttpMethod.Post, $"{Api}/databases/mysql")
            .Respond(HttpStatusCode.OK, "text/html", "<html>proxy error</html>");

        var error = await Assert.ThrowsAsync<DeployAIException>(() => EnsureAsync(handler, DatastoreEngine.MySql));

        Assert.Equal("coolify_api_error", error.ErrorCode);
    }

    [Fact]
    public async Task UnresolvableApplication_ReturnsNull_AndNothingIsPosted()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{Api}/applications/app-api").Respond(HttpStatusCode.NotFound);
        var post = handler.When(HttpMethod.Post, $"{Api}/databases/mysql")
            .Respond(HttpStatusCode.Created, "application/json", """{ "uuid": "db-new" }""");

        var result = await EnsureAsync(handler, DatastoreEngine.MySql);

        Assert.Null(result);
        Assert.Equal(0, handler.GetMatchCount(post));
    }

    [Fact]
    public async Task Postgres_DelegatesToTheExistingPostgresPath()
    {
        var handler = HandlerWithApp();
        var body = CapturePost(handler, "databases/postgresql", uuid: "db-pg");

        var result = await EnsureAsync(handler, DatastoreEngine.Postgres, preferredName: "mydb");

        Assert.Equal("mydb", Assert.NotNull(body()).GetProperty("postgres_db").GetString());
        Assert.Equal("db-pg", result!.ServiceId);
        Assert.Equal("mydb", result.ServiceName);
    }

    [Fact]
    public async Task Redis_DelegatesToTheExistingRedisPath()
    {
        var handler = HandlerWithApp();
        var body = CapturePost(handler, "databases/redis", uuid: "db-redis");

        var result = await EnsureAsync(handler, DatastoreEngine.Redis);

        Assert.Equal("my-api-redis", Assert.NotNull(body()).GetProperty("name").GetString());
        Assert.Equal("db-redis", result!.ServiceId);
    }

    [Fact]
    public async Task UnknownEngine_IsOutOfRange()
    {
        var handler = HandlerWithApp();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => EnsureAsync(handler, (DatastoreEngine)99));
    }
}
