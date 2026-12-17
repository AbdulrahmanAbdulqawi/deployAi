using System.Net;
using System.Text.Json;
using DeployAI.Core.AppSpec;
using DeployAI.Core.Exceptions;
using DeployAI.Core.Providers;
using DeployAI.Providers.Coolify;
using RichardSzalay.MockHttp;

namespace DeployAI.Tests.Providers;

/// <summary>
/// Plan item 6.2 at the Coolify boundary: every user of DeployAt's shared server gets a destination
/// (Docker network) of their own, and everything DeployAt creates for them is placed on it.
/// </summary>
/// <remarks>
/// On one Coolify server every resource on the default destination can reach every other by container
/// name, on any port (docs/research/coolify-api.md §5): before this, one user's app could open another
/// user's database with nothing in the way but its password. The request and response shapes for
/// <c>/servers/{uuid}/destinations</c> follow the research notes and are not yet confirmed on a live
/// Coolify, so the reads are tolerant of both a list and an object of lists.
/// </remarks>
public class CoolifyPlatformDestinationTests
{
    private const string InstanceUrl = "https://coolify.deployat.test";
    private const string Server = "server-1";
    private const string Network = "deployat-u0123456789ab";

    private static ProviderCredentials SharedOn(string? destination) =>
        new(CoolifyCredentialStorage.Serialize(InstanceUrl, "operator-token", shared: true, destination));

    private static readonly ProviderCredentials Own =
        new(CoolifyCredentialStorage.Serialize(InstanceUrl, "own-token"));

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };

    // ---- the credential payload ----

    [Fact]
    public void ThePlatformPayload_CarriesTheUsersDestination_AndAUsersOwnPayloadIsUnchanged()
    {
        var platform = CoolifyCredentialStorage.TryParse(
            CoolifyCredentialStorage.Serialize(InstanceUrl, "operator-token", shared: true, "dest-u1"));
        var own = CoolifyCredentialStorage.Serialize(InstanceUrl, "own-token");

        Assert.Equal("dest-u1", platform!.DestinationUuid);
        Assert.DoesNotContain("destination", own, StringComparison.OrdinalIgnoreCase);
    }

    // ---- ensuring the destination ----

    public static TheoryData<string> ListedWithTheUsersNetwork => new()
    {
        $$"""[{ "uuid": "dest-default", "name": "coolify", "network": "coolify" }, { "uuid": "dest-u1", "name": "{{Network}}", "network": "{{Network}}" }]""",
        $$"""{ "standalone_docker": [{ "uuid": "dest-u1", "name": "{{Network}}", "network": "{{Network}}" }], "swarm_docker": [] }""",
    };

    [Theory]
    [MemberData(nameof(ListedWithTheUsersNetwork))]
    public async Task Ensure_FindsTheDestinationMadeBefore_AndCreatesNothing(string listed)
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/servers/{Server}/destinations").Respond("application/json", listed);
        var create = handler.When(HttpMethod.Post, $"{InstanceUrl}/api/v1/servers/{Server}/destinations")
            .Respond(HttpStatusCode.Created, "application/json", """{ "uuid": "dest-other" }""");

        var destination = await new CoolifyProvider(handler.ToHttpClient())
            .EnsureDestinationAsync(SharedOn(null), Server, Network, CancellationToken.None);

        Assert.Equal(new ProviderDestination("dest-u1", Network, Created: false), destination);
        Assert.Equal(0, handler.GetMatchCount(create));
    }

    [Fact]
    public async Task Ensure_CreatesAStandaloneDestination_NamedForTheUser_WhenTheServerHasNone()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/servers/{Server}/destinations")
            .Respond("application/json", """[{ "uuid": "dest-default", "name": "coolify", "network": "coolify" }]""");
        JsonElement? sent = null;
        handler.When(HttpMethod.Post, $"{InstanceUrl}/api/v1/servers/{Server}/destinations").Respond(async request =>
        {
            sent = JsonDocument.Parse(await request.Content!.ReadAsStringAsync()).RootElement.Clone();
            return Json(HttpStatusCode.Created, """{ "uuid": "dest-u1" }""");
        });

        var destination = await new CoolifyProvider(handler.ToHttpClient())
            .EnsureDestinationAsync(SharedOn(null), Server, Network, CancellationToken.None);

        Assert.Equal(new ProviderDestination("dest-u1", Network, Created: true), destination);
        Assert.Equal(Network, sent!.Value.GetProperty("network").GetString());
        Assert.Equal(Network, sent.Value.GetProperty("name").GetString());
        Assert.Equal("standalone", sent.Value.GetProperty("type").GetString());
    }

    /// <summary>
    /// Coolify refuses a network name that already exists. Two first deploys of one user at once both
    /// see none and both create; the loser must take the winner's destination, not fail the deploy.
    /// </summary>
    [Fact]
    public async Task Ensure_WhoseCreateIsRefusedBecauseTheNetworkNowExists_TakesTheOneThatWasMade()
    {
        var handler = new MockHttpMessageHandler();
        var reads = 0;
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/servers/{Server}/destinations").Respond(_ =>
            Json(HttpStatusCode.OK, ++reads == 1
                ? "[]"
                : $$"""[{ "uuid": "dest-u1", "name": "{{Network}}", "network": "{{Network}}" }]"""));
        handler.When(HttpMethod.Post, $"{InstanceUrl}/api/v1/servers/{Server}/destinations")
            .Respond(HttpStatusCode.UnprocessableEntity, "application/json", """{ "message": "Network already exists." }""");

        var destination = await new CoolifyProvider(handler.ToHttpClient())
            .EnsureDestinationAsync(SharedOn(null), Server, Network, CancellationToken.None);

        Assert.Equal(new ProviderDestination("dest-u1", Network, Created: false), destination);
    }

    /// <summary>
    /// A network found by name after the create is adopted, not proven made by this call: a 2xx with no
    /// uuid can be the answer to a racing create of the same user's, so Created stays false (review of 6.2).
    /// </summary>
    [Fact]
    public async Task Ensure_WhoseCreateNamedNoUuid_AdoptsTheNetworkFoundByName_AsNotCreated()
    {
        var handler = new MockHttpMessageHandler();
        var reads = 0;
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/servers/{Server}/destinations").Respond(_ =>
            Json(HttpStatusCode.OK, ++reads == 1
                ? "[]"
                : $$"""[{ "uuid": "dest-u1", "name": "{{Network}}", "network": "{{Network}}" }]"""));
        handler.When(HttpMethod.Post, $"{InstanceUrl}/api/v1/servers/{Server}/destinations")
            .Respond(HttpStatusCode.Created, "application/json", "{}");

        var destination = await new CoolifyProvider(handler.ToHttpClient())
            .EnsureDestinationAsync(SharedOn(null), Server, Network, CancellationToken.None);

        Assert.Equal(new ProviderDestination("dest-u1", Network, Created: false), destination);
    }

    /// <summary>"Could not look" is not "there is none": creating on an unread list would make a second network per failed read.</summary>
    [Fact]
    public async Task Ensure_WhenTheServersDestinationsCannotBeRead_Throws_AndCreatesNothing()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/servers/{Server}/destinations")
            .Respond(HttpStatusCode.InternalServerError, "application/json", """{ "message": "boom" }""");
        var create = handler.When(HttpMethod.Post, $"{InstanceUrl}/api/v1/servers/{Server}/destinations")
            .Respond(HttpStatusCode.Created, "application/json", """{ "uuid": "dest-u1" }""");

        var ex = await Assert.ThrowsAsync<DeployAIException>(() => new CoolifyProvider(handler.ToHttpClient())
            .EnsureDestinationAsync(SharedOn(null), Server, Network, CancellationToken.None));

        Assert.Equal(ProviderDestinationErrorCodes.Unavailable, ex.ErrorCode);
        Assert.Equal(0, handler.GetMatchCount(create));
    }

    // ---- reading an app's destination ----

    [Fact]
    public async Task ReadApplicationDestination_SaysWhichDestination_AndWhichAbsence()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/applications/app-on")
            .Respond("application/json", """{ "uuid": "app-on", "destination": { "uuid": "dest-default", "server": { "uuid": "server-1" } } }""");
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/applications/app-silent")
            .Respond("application/json", """{ "uuid": "app-silent" }""");
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/applications/app-gone")
            .Respond(HttpStatusCode.NotFound, "application/json", """{ "message": "Not found." }""");
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/applications/app-broken")
            .Respond(HttpStatusCode.BadGateway, "text/html", "<html>bad gateway</html>");
        var provider = new CoolifyProvider(handler.ToHttpClient());

        var on = await provider.ReadApplicationDestinationAsync(SharedOn("dest-u1"), "app-on", CancellationToken.None);
        var silent = await provider.ReadApplicationDestinationAsync(SharedOn("dest-u1"), "app-silent", CancellationToken.None);
        var gone = await provider.ReadApplicationDestinationAsync(SharedOn("dest-u1"), "app-gone", CancellationToken.None);
        var broken = await provider.ReadApplicationDestinationAsync(SharedOn("dest-u1"), "app-broken", CancellationToken.None);

        Assert.Equal((LiveReadState.Found, "dest-default"), (on.State, on.DestinationId));
        Assert.Equal("server-1", on.ServerId);
        Assert.Equal((LiveReadState.Found, (string?)null), (silent.State, silent.DestinationId));
        Assert.NotNull(silent.Reason);
        Assert.Equal(LiveReadState.NotFound, gone.State);
        Assert.Equal(LiveReadState.CouldNotRead, broken.State);
        Assert.NotNull(broken.Reason);
    }

    // ---- applications are created on the user's destination ----

    private static MockHttpMessageHandler ApplicationFixture(out MockedRequest create, Action<JsonElement> sent)
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/projects")
            .Respond("application/json", """[{ "uuid": "proj-mine", "name": "shop-u0123456789ab" }]""");
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/applications").Respond("application/json", "[]");
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/servers")
            .Respond("application/json", """[{ "uuid": "server-1", "name": "shared" }]""");
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/projects/proj-mine/environments")
            .Respond("application/json", """[{ "id": 3, "uuid": "env-mine", "name": "production" }]""");
        create = handler.When(HttpMethod.Post, $"{InstanceUrl}/api/v1/applications/public").Respond(async request =>
        {
            sent(JsonDocument.Parse(await request.Content!.ReadAsStringAsync()).RootElement.Clone());
            return Json(HttpStatusCode.Created, """{ "uuid": "app-new" }""");
        });
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/applications/app-new")
            .Respond("application/json", """{ "uuid": "app-new", "name": "shop", "git_branch": "main" }""");
        return handler;
    }

    private static CreateProviderProjectRequest Shop(string? siblingDestination = null) =>
        new("shop", "acme/shop", null, GitBranch: "main", CoolifyProjectUuid: "proj-mine", CoolifyServerUuid: "server-1",
            CoolifyDestinationUuid: siblingDestination);

    private static string? Destination(JsonElement body) =>
        body.TryGetProperty("destination_uuid", out var value) ? value.GetString() : null;

    [Fact]
    public async Task OnTheSharedCoolify_ANewApp_IsCreatedOnTheUsersDestination()
    {
        JsonElement body = default;
        var handler = ApplicationFixture(out _, b => body = b);

        await new CoolifyProvider(handler.ToHttpClient()).CreateProjectAsync(SharedOn("dest-u1"), Shop(), CancellationToken.None);

        Assert.Equal("dest-u1", Destination(body));
    }

    /// <summary>
    /// A worker, the API beside a website, a preview copy: each is made next to an app that already
    /// exists, and reaches it (and its database) by container name only on the same network. An app made
    /// before 6.2 is still on the shared one, so its sibling goes there too rather than lose its database.
    /// </summary>
    [Fact]
    public async Task OnTheSharedCoolify_AnAppMadeBesideAnother_StaysOnItsSiblingsDestination()
    {
        JsonElement body = default;
        var handler = ApplicationFixture(out _, b => body = b);

        await new CoolifyProvider(handler.ToHttpClient())
            .CreateProjectAsync(SharedOn("dest-u1"), Shop(siblingDestination: "dest-default"), CancellationToken.None);

        Assert.Equal("dest-default", Destination(body));
    }

    /// <summary>
    /// Once users have destinations of their own the server has several, and a create that names none
    /// is either refused by Coolify or lands on the network everyone shares. Refused here, before
    /// Coolify is asked, so the failure is a sentence and never a quietly shared app.
    /// </summary>
    [Fact]
    public async Task OnTheSharedCoolify_ACreateWithNoDestination_IsRefused_BeforeCoolifyIsAsked()
    {
        var handler = ApplicationFixture(out var create, _ => { });

        var ex = await Assert.ThrowsAsync<DeployAIException>(() =>
            new CoolifyProvider(handler.ToHttpClient()).CreateProjectAsync(SharedOn(null), Shop(), CancellationToken.None));

        Assert.Equal(ProviderDestinationErrorCodes.Missing, ex.ErrorCode);
        Assert.Equal(0, handler.GetMatchCount(create));
    }

    [Fact]
    public async Task OnAUsersOwnCoolify_ANewApp_NamesNoDestination_AsBefore()
    {
        JsonElement body = default;
        var handler = ApplicationFixture(out _, b => body = b);

        await new CoolifyProvider(handler.ToHttpClient()).CreateProjectAsync(Own, Shop(), CancellationToken.None);

        Assert.Null(Destination(body));
    }

    // ---- datastores are created beside their app ----

    private static MockHttpMessageHandler DatabaseFixture(string applicationDestination, Action<string, JsonElement> sent)
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/applications/app-api")
            .Respond("application/json", $$"""
            {
              "uuid": "app-api",
              "name": "shop",
              "project_uuid": "proj-mine",
              "server_uuid": "server-1",
              "environment_id": 6,
              "environment_name": "production",
              "environment_uuid": "env-mine"{{applicationDestination}}
            }
            """);
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/databases").Respond("application/json", "[]");
        foreach (var engine in new[] { "postgresql", "redis", "mysql", "mariadb", "mongodb" })
        {
            handler.When(HttpMethod.Post, $"{InstanceUrl}/api/v1/databases/{engine}").Respond(async request =>
            {
                sent(engine, JsonDocument.Parse(await request.Content!.ReadAsStringAsync()).RootElement.Clone());
                return Json(HttpStatusCode.Created, $$"""{ "uuid": "{{engine}}-new" }""");
            });
        }

        return handler;
    }

    public static TheoryData<DatastoreEngine> Engines => new()
    {
        DatastoreEngine.Postgres, DatastoreEngine.Redis, DatastoreEngine.MySql, DatastoreEngine.MariaDb, DatastoreEngine.MongoDb,
    };

    /// <summary>
    /// An app made before 6.2 runs on <c>coolify</c>. When Coolify did not nest its destination, the create
    /// used to fall back to the user's own network, where the app can never reach the database by name
    /// (review of 6.2). Its flat <c>destination_id</c> is looked up on its server instead.
    /// </summary>
    [Theory]
    [MemberData(nameof(Engines))]
    public async Task OnTheSharedCoolify_ADatastore_ForAnAppWithOnlyADestinationId_GoesOnThatDestination(DatastoreEngine engine)
    {
        var bodies = new List<JsonElement>();
        var handler = DatabaseFixture(""", "destination_id": 7""", (_, b) => bodies.Add(b));
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/servers/server-1/destinations").Respond("application/json", """
            [ { "id": 3, "uuid": "dest-u1", "network": "deployat-u0123456789ab" },
              { "id": 7, "uuid": "dest-default", "network": "coolify" } ]
            """);

        await new CoolifyProvider(handler.ToHttpClient())
            .EnsureDatastoreAsync(SharedOn("dest-u1"), "app-api", engine, null, null, CancellationToken.None);

        Assert.Equal("dest-default", Destination(Assert.Single(bodies)));
    }

    [Theory]
    [InlineData("")]
    [InlineData(""", "destination_id": 7""")]
    public async Task OnTheSharedCoolify_ADatastore_ForAnAppWhoseNetworkCannotBeTold_IsRefused_NeverPutOnTheUsersNetwork(string applicationDestination)
    {
        var bodies = new List<JsonElement>();
        var handler = DatabaseFixture(applicationDestination, (_, b) => bodies.Add(b));
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/servers/server-1/destinations").Respond(HttpStatusCode.InternalServerError);

        var ex = await Assert.ThrowsAsync<DeployAIException>(() => new CoolifyProvider(handler.ToHttpClient())
            .EnsureDatastoreAsync(SharedOn("dest-u1"), "app-api", DatastoreEngine.Postgres, null, null, CancellationToken.None));

        Assert.Equal(ProviderDestinationErrorCodes.SiblingUnknown, ex.ErrorCode);
        Assert.Empty(bodies);
    }

    /// <summary>
    /// The app reaches its database by container name, which resolves only on the app's own network.
    /// A database for an app made before 6.2 (still on the shared network) placed on the user's new
    /// network would be one the app can never connect to.
    /// </summary>
    [Theory]
    [MemberData(nameof(Engines))]
    public async Task OnTheSharedCoolify_ADatastore_GoesOnItsAppsDestination_WhenTheAppSaysWhichItIs(DatastoreEngine engine)
    {
        var bodies = new List<JsonElement>();
        var handler = DatabaseFixture(""", "destination": { "uuid": "dest-default" }""", (_, b) => bodies.Add(b));

        await new CoolifyProvider(handler.ToHttpClient())
            .EnsureDatastoreAsync(SharedOn("dest-u1"), "app-api", engine, null, null, CancellationToken.None);

        Assert.Equal("dest-default", Destination(Assert.Single(bodies)));
    }

    /// <summary>The platform payload carries the limits of plan item 6.3 and the network of 6.2; a create applies both.</summary>
    [Theory]
    [MemberData(nameof(Engines))]
    public async Task OnTheSharedCoolify_ADatastore_GetsBothTheLimitsAndTheUsersDestination(DatastoreEngine engine)
    {
        var bodies = new List<JsonElement>();
        var handler = DatabaseFixture(""", "destination": { "uuid": "dest-u1" }""", (_, b) => bodies.Add(b));
        var platform = new ProviderCredentials(CoolifyCredentialStorage.Serialize(
            InstanceUrl, "operator-token", shared: true, new ContainerLimits("1", "1g"), "dest-u1"));

        await new CoolifyProvider(handler.ToHttpClient())
            .EnsureDatastoreAsync(platform, "app-api", engine, null, null, CancellationToken.None);

        var body = Assert.Single(bodies);
        Assert.Equal("dest-u1", Destination(body));
        Assert.Equal("1g", body.GetProperty("limits_memory").GetString());
    }

    [Theory]
    [MemberData(nameof(Engines))]
    public async Task OnAUsersOwnCoolify_ADatastore_NamesNoDestination_AsBefore(DatastoreEngine engine)
    {
        var bodies = new List<JsonElement>();
        var handler = DatabaseFixture(""", "destination": { "uuid": "dest-default" }""", (_, b) => bodies.Add(b));

        await new CoolifyProvider(handler.ToHttpClient())
            .EnsureDatastoreAsync(Own, "app-api", engine, null, null, CancellationToken.None);

        Assert.Null(Destination(Assert.Single(bodies)));
    }
}
