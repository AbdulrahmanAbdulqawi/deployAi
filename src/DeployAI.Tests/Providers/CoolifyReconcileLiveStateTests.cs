using System.Net;
using DeployAI.Core.AppSpec;
using DeployAI.Core.Providers;
using DeployAI.Providers.Coolify;
using RichardSzalay.MockHttp;

namespace DeployAI.Tests.Providers;

/// <summary>
/// The read side of the Coolify reconciler (plan item 3.8): what Coolify has now for every
/// application and database an app is made of, so references resolve on every deploy.
/// </summary>
/// <remarks>
/// The payloads follow the shapes Coolify v4 returns for <c>GET applications/{uuid}</c> and
/// <c>GET databases/{uuid}</c>; the <c>destination</c> object's nesting is not yet confirmed live,
/// which is why its absence must leave the uuids null rather than guessed. Every failure test holds
/// apart "Coolify says it is gone" from "Coolify did not answer": collapsing the two would tell a
/// later Apply to recreate a database that is merely unreachable.
/// </remarks>
public class CoolifyReconcileLiveStateTests
{
    private const string InstanceUrl = "https://coolify.example.com";
    private const string Api = InstanceUrl + "/api/v1";

    private static readonly ProviderCredentials Credentials =
        new(CoolifyCredentialStorage.Serialize(InstanceUrl, "coolify-token"));

    private static readonly KnownPlacement Placement = new("proj-1", "env-uuid-1");

    private static Task<ProviderLiveState> ReadAsync(MockHttpMessageHandler handler, LiveStateRequest request) =>
        new CoolifyProvider(handler.ToHttpClient()).ReadLiveStateAsync(Credentials, request, CancellationToken.None);

    private static string ApplicationJson(
        string uuid,
        string fqdn = "https://api.example.com",
        string portsExposes = "8080",
        bool withDestination = true)
    {
        var destination = withDestination ? DestinationJson : string.Empty;
        return $$"""
        {
          "id": 12,
          "uuid": "{{uuid}}",
          "name": "{{uuid}}-name",
          "fqdn": "{{fqdn}}",
          "ports_exposes": "{{portsExposes}}",
          "status": "running:healthy",
          "build_pack": "dockerfile",
          "environment_id": 7,
          "destination_type": "App\\Models\\StandaloneDocker",
          "destination_id": 1{{destination}}
        }
        """;
    }

    private const string DestinationJson = """
        ,
          "destination": {
            "id": 1,
            "uuid": "dest-uuid-1",
            "name": "localhost-coolify",
            "network": "coolify",
            "server": { "id": 0, "uuid": "server-uuid-1", "name": "localhost" }
          }
        """;

    private const string PostgresJson = """
        {
          "uuid": "db-pg",
          "name": "app-postgres",
          "database_type": "standalone-postgresql",
          "postgres_user": "postgres",
          "postgres_password": "secret",
          "postgres_db": "app",
          "internal_db_url": "postgres://postgres:secret@db-pg:5432/app",
          "status": "running:healthy"
        }
        """;

    private const string RedisJson = """
        {
          "uuid": "db-redis",
          "name": "app-redis",
          "database_type": "standalone-redis",
          "redis_password": "rsecret",
          "internal_db_url": "redis://default:rsecret@db-redis:6379/0",
          "status": "running:healthy"
        }
        """;

    [Fact]
    public async Task TwoAppsAndTwoDatabases_WithPlacement_ReadEachResourceExactlyOnce()
    {
        var handler = new MockHttpMessageHandler();
        var appA = handler.When(HttpMethod.Get, $"{Api}/applications/app-a")
            .Respond("application/json", ApplicationJson("app-a"));
        var appB = handler.When(HttpMethod.Get, $"{Api}/applications/app-b")
            .Respond("application/json", ApplicationJson("app-b", fqdn: "https://web.example.com"));
        var pg = handler.When(HttpMethod.Get, $"{Api}/databases/db-pg")
            .Respond("application/json", PostgresJson);
        var redis = handler.When(HttpMethod.Get, $"{Api}/databases/db-redis")
            .Respond("application/json", RedisJson);
        var projects = handler.When(HttpMethod.Get, $"{Api}/projects")
            .Respond("application/json", "[]");

        var state = await ReadAsync(handler, new LiveStateRequest(
            [new LiveApplicationRequest("app-a", Placement), new LiveApplicationRequest("app-b", Placement)],
            ["db-pg", "db-redis"]));

        Assert.Equal(1, handler.GetMatchCount(appA));
        Assert.Equal(1, handler.GetMatchCount(appB));
        Assert.Equal(1, handler.GetMatchCount(pg));
        Assert.Equal(1, handler.GetMatchCount(redis));
        Assert.Equal(0, handler.GetMatchCount(projects));

        Assert.Equal(["app-a", "app-b"], state.Applications.Select(a => a.Id));
        Assert.All(state.Applications, a => Assert.Equal(LiveReadState.Found, a.State));
        var a = state.Applications[0];
        Assert.Equal("app-a", a.PrivateHost);
        Assert.Equal(8080, a.Port);
        Assert.Equal("proj-1", a.ProjectUuid);
        Assert.Equal("env-uuid-1", a.EnvironmentUuid);

        Assert.Equal(["db-pg", "db-redis"], state.Databases.Select(d => d.Id));
        var postgres = state.Databases[0];
        Assert.Equal(LiveReadState.Found, postgres.State);
        Assert.Equal(DatastoreEngine.Postgres, postgres.Engine);
        Assert.Equal("postgres://postgres:secret@db-pg:5432/app", postgres.InternalUrl);
        var cache = state.Databases[1];
        Assert.Equal(LiveReadState.Found, cache.State);
        Assert.Equal(DatastoreEngine.Redis, cache.Engine);
        Assert.Equal("redis://default:rsecret@db-redis:6379/0", cache.InternalUrl);
    }

    [Fact]
    public async Task Fqdn_WithCustomAndSslipDomains_KeepsBoth_PrimaryFirst()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{Api}/applications/app-a")
            .Respond("application/json", ApplicationJson("app-a", fqdn: "https://a.example.com,http://x.sslip.io"));

        var state = await ReadAsync(handler, new LiveStateRequest([new("app-a", Placement)], []));

        Assert.Equal(["https://a.example.com", "http://x.sslip.io"], state.Applications[0].Domains);
    }

    [Fact]
    public async Task Fqdn_WithBareHostAndBlanks_IsNormalisedToUrls()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{Api}/applications/app-a")
            .Respond("application/json", ApplicationJson("app-a", fqdn: " a.example.com/ , ,https://a.example.com"));

        var state = await ReadAsync(handler, new LiveStateRequest([new("app-a", Placement)], []));

        Assert.Equal(["https://a.example.com"], state.Applications[0].Domains);
    }

    [Fact]
    public async Task PortsExposes_WithSeveralPorts_TakesTheFirst()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{Api}/applications/app-a")
            .Respond("application/json", ApplicationJson("app-a", portsExposes: "8080,9000"));

        var state = await ReadAsync(handler, new LiveStateRequest([new("app-a", Placement)], []));

        Assert.Equal(8080, state.Applications[0].Port);
    }

    [Fact]
    public async Task Destination_WhenPresent_FillsDestinationAndServer()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{Api}/applications/app-a")
            .Respond("application/json", ApplicationJson("app-a"));

        var app = (await ReadAsync(handler, new LiveStateRequest([new("app-a", Placement)], []))).Applications[0];

        Assert.Equal("dest-uuid-1", app.DestinationUuid);
        Assert.Equal("server-uuid-1", app.ServerUuid);
    }

    [Fact]
    public async Task Destination_WhenAbsent_StaysNull_NeverGuessed()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{Api}/applications/app-a")
            .Respond("application/json", ApplicationJson("app-a", withDestination: false));
        var servers = handler.When(HttpMethod.Get, $"{Api}/servers")
            .Respond("application/json", """[{"uuid":"only-server","name":"localhost"}]""");

        var app = (await ReadAsync(handler, new LiveStateRequest([new("app-a", Placement)], []))).Applications[0];

        Assert.Equal(LiveReadState.Found, app.State);
        Assert.Null(app.DestinationUuid);
        Assert.Null(app.ServerUuid);
        Assert.Equal(0, handler.GetMatchCount(servers));
    }

    [Fact]
    public async Task PlacementMissing_WalksProjectsOnce_AndFillsProjectAndEnvironment()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{Api}/applications/app-a")
            .Respond("application/json", ApplicationJson("app-a"));
        handler.When(HttpMethod.Get, $"{Api}/applications/app-b")
            .Respond("application/json", ApplicationJson("app-b"));
        var projects = handler.When(HttpMethod.Get, $"{Api}/projects")
            .Respond("application/json", """[{"id":1,"uuid":"proj-other","name":"other"},{"id":2,"uuid":"proj-walked","name":"shop"}]""");
        var otherEnvs = handler.When(HttpMethod.Get, $"{Api}/projects/proj-other/environments")
            .Respond("application/json", """[{"id":3,"uuid":"env-other","name":"production"}]""");
        var walkedEnvs = handler.When(HttpMethod.Get, $"{Api}/projects/proj-walked/environments")
            .Respond("application/json", """[{"id":7,"uuid":"env-walked","name":"production"}]""");

        var state = await ReadAsync(handler, new LiveStateRequest(
            [new LiveApplicationRequest("app-a"), new LiveApplicationRequest("app-b")], []));

        Assert.Equal(1, handler.GetMatchCount(projects));
        Assert.Equal(1, handler.GetMatchCount(otherEnvs));
        Assert.Equal(1, handler.GetMatchCount(walkedEnvs));
        Assert.All(state.Applications, app =>
        {
            Assert.Equal(LiveReadState.Found, app.State);
            Assert.Equal("proj-walked", app.ProjectUuid);
            Assert.Equal("env-walked", app.EnvironmentUuid);
        });
    }

    [Fact]
    public async Task PlacementWalkFails_AppIsStillFound_AndSaysPlacementIsUnknown()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{Api}/applications/app-a")
            .Respond("application/json", ApplicationJson("app-a"));
        handler.When(HttpMethod.Get, $"{Api}/projects")
            .Respond(HttpStatusCode.InternalServerError, "application/json", "{}");

        var app = (await ReadAsync(handler, new LiveStateRequest([new("app-a")], []))).Applications[0];

        Assert.Equal(LiveReadState.Found, app.State);
        Assert.Null(app.ProjectUuid);
        Assert.Null(app.EnvironmentUuid);
        Assert.Contains("project", app.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PlacementWalk_WhenAProjectsEnvironmentsCannotBeRead_SaysItCouldNotLook_NotThatNoneMatched()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{Api}/applications/app-a")
            .Respond("application/json", ApplicationJson("app-a"));
        handler.When(HttpMethod.Get, $"{Api}/projects")
            .Respond("application/json", """[{"id":1,"uuid":"proj-other","name":"other"},{"id":2,"uuid":"proj-broken","name":"shop"}]""");
        handler.When(HttpMethod.Get, $"{Api}/projects/proj-other/environments")
            .Respond("application/json", """[{"id":3,"uuid":"env-other","name":"production"}]""");
        handler.When(HttpMethod.Get, $"{Api}/projects/proj-broken/environments")
            .Respond(HttpStatusCode.InternalServerError, "application/json", "{}");

        var app = (await ReadAsync(handler, new LiveStateRequest([new("app-a")], []))).Applications[0];

        Assert.Equal(LiveReadState.Found, app.State);
        Assert.Null(app.ProjectUuid);
        Assert.Contains("could not", app.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("No Coolify project lists", app.Reason);
    }

    [Fact]
    public async Task UnparseableConnection_EveryResourceIsCouldNotRead_AndNothingIsCalled()
    {
        var handler = new MockHttpMessageHandler();
        var any = handler.When("*").Respond(HttpStatusCode.OK);

        var state = await new CoolifyProvider(handler.ToHttpClient()).ReadLiveStateAsync(
            new ProviderCredentials("not-a-coolify-connection"),
            new LiveStateRequest([new("app-a", Placement), new("app-b")], ["db-1"]),
            CancellationToken.None);

        Assert.Equal(0, handler.GetMatchCount(any));
        Assert.Equal(["app-a", "app-b"], state.Applications.Select(a => a.Id));
        Assert.All(state.Applications, app =>
        {
            Assert.Equal(LiveReadState.CouldNotRead, app.State);
            Assert.Contains("connection", app.Reason, StringComparison.OrdinalIgnoreCase);
        });
        var database = Assert.Single(state.Databases);
        Assert.Equal("db-1", database.Id);
        Assert.Equal(LiveReadState.CouldNotRead, database.State);
    }

    [Fact]
    public async Task ApplicationNotFound_IsNotFound()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{Api}/applications/app-gone")
            .Respond(HttpStatusCode.NotFound, "application/json", """{"message":"Not found."}""");

        var app = (await ReadAsync(handler, new LiveStateRequest([new("app-gone", Placement)], []))).Applications[0];

        Assert.Equal(LiveReadState.NotFound, app.State);
        Assert.Empty(app.Domains);
    }

    [Fact]
    public async Task ApplicationServerError_IsCouldNotRead_WithStatus_AndDoesNotFailTheOthers()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{Api}/applications/app-broken")
            .Respond(HttpStatusCode.InternalServerError, "application/json", "{}");
        handler.When(HttpMethod.Get, $"{Api}/applications/app-ok")
            .Respond("application/json", ApplicationJson("app-ok"));
        handler.When(HttpMethod.Get, $"{Api}/databases/db-pg")
            .Respond("application/json", PostgresJson);

        var state = await ReadAsync(handler, new LiveStateRequest(
            [new("app-broken", Placement), new("app-ok", Placement)], ["db-pg"]));

        var broken = state.Applications[0];
        Assert.Equal(LiveReadState.CouldNotRead, broken.State);
        Assert.Contains("500", broken.Reason);
        Assert.Equal(LiveReadState.Found, state.Applications[1].State);
        Assert.Equal(LiveReadState.Found, state.Databases[0].State);
    }

    [Fact]
    public async Task ApplicationMalformedBody_IsCouldNotRead_WithReason()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{Api}/applications/app-a")
            .Respond("application/json", "<html>gateway</html>");

        var app = (await ReadAsync(handler, new LiveStateRequest([new("app-a", Placement)], []))).Applications[0];

        Assert.Equal(LiveReadState.CouldNotRead, app.State);
        Assert.False(string.IsNullOrWhiteSpace(app.Reason));
    }

    [Fact]
    public async Task ApplicationTimeout_IsCouldNotRead_NotNotFound()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{Api}/applications/app-a")
            .Throw(new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout"));

        var app = (await ReadAsync(handler, new LiveStateRequest([new("app-a", Placement)], []))).Applications[0];

        Assert.Equal(LiveReadState.CouldNotRead, app.State);
        Assert.False(string.IsNullOrWhiteSpace(app.Reason));
    }

    [Fact]
    public async Task DatabaseNotFound_IsNotFound_AndServerError_IsCouldNotRead()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{Api}/databases/db-gone")
            .Respond(HttpStatusCode.NotFound, "application/json", """{"message":"Not found."}""");
        handler.When(HttpMethod.Get, $"{Api}/databases/db-broken")
            .Respond(HttpStatusCode.BadGateway, "application/json", "{}");

        var state = await ReadAsync(handler, new LiveStateRequest([], ["db-gone", "db-broken"]));

        Assert.Equal(LiveReadState.NotFound, state.Databases[0].State);
        Assert.Equal(LiveReadState.CouldNotRead, state.Databases[1].State);
        Assert.Contains("502", state.Databases[1].Reason);
    }

    [Fact]
    public async Task DatabaseMalformedBody_IsCouldNotRead()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{Api}/databases/db-pg")
            .Respond("application/json", "not json");

        var db = (await ReadAsync(handler, new LiveStateRequest([], ["db-pg"]))).Databases[0];

        Assert.Equal(LiveReadState.CouldNotRead, db.State);
        Assert.False(string.IsNullOrWhiteSpace(db.Reason));
    }

    [Fact]
    public async Task MySqlDatabase_ReadsAsMySql_WithItsInternalUrl_MaskedInToString()
    {
        // Plan item 3.27 creates MySQL on Coolify; a reference to it resolves only if the reader
        // maps the engine and reads the URL Coolify reports for it.
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{Api}/databases/db-mysql")
            .Respond("application/json", """
                {
                  "uuid": "db-mysql",
                  "name": "app-mysql",
                  "database_type": "standalone-mysql",
                  "mysql_user": "app",
                  "mysql_password": "msecret",
                  "mysql_database": "app",
                  "internal_db_url": "mysql://app:msecret@db-mysql:3306/app",
                  "status": "running:healthy"
                }
                """);

        var db = (await ReadAsync(handler, new LiveStateRequest([], ["db-mysql"]))).Databases[0];

        Assert.Equal(LiveReadState.Found, db.State);
        Assert.Equal(DatastoreEngine.MySql, db.Engine);
        Assert.Equal("mysql://app:msecret@db-mysql:3306/app", db.InternalUrl);
        Assert.DoesNotContain("msecret", db.ToString());
    }

    [Fact]
    public async Task DatabaseWithoutInternalUrl_IsCouldNotRead_WithReason()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{Api}/databases/db-pg")
            .Respond("application/json", """
                {
                  "uuid": "db-pg",
                  "database_type": "standalone-postgresql",
                  "postgres_user": "postgres",
                  "postgres_password": "secret",
                  "postgres_db": "app"
                }
                """);

        var db = (await ReadAsync(handler, new LiveStateRequest([], ["db-pg"]))).Databases[0];

        Assert.Equal(LiveReadState.CouldNotRead, db.State);
        Assert.Equal(DatastoreEngine.Postgres, db.Engine);
        Assert.Null(db.InternalUrl);
        Assert.Equal("Coolify returned no internal address for this database", db.Reason);
    }
}
