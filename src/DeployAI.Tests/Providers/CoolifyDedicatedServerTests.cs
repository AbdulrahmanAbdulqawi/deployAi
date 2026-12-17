using System.Net;
using System.Text;
using System.Text.Json;
using DeployAI.Core.Providers;
using DeployAI.Providers.Coolify;
using RichardSzalay.MockHttp;

namespace DeployAI.Tests.Providers;

/// <summary>
/// A dedicated server for one user through Coolify's own Hetzner integration (plan item 6.5): the
/// <c>POST /servers/hetzner</c> body built, and the answers read — including the two that must never be
/// confused, "there is no such server" and "could not look", because the step after the first is to buy
/// one. Asserted at the boundary against faked payloads; no real Coolify or Hetzner is called.
/// </summary>
public class CoolifyDedicatedServerTests
{
    private const string InstanceUrl = "https://coolify.example.com";
    private const string Token = "operator-token";

    private static readonly ProviderCredentials Credentials =
        new(CoolifyCredentialStorage.Serialize(InstanceUrl, Token));

    private static readonly DedicatedServerRequest Request = new(
        Name: "deployat-0123456789ab",
        CloudProviderTokenUuid: "cloud-token-1",
        Location: "nbg1",
        ServerType: "cx22",
        ImageId: 161547269,
        PrivateKeyUuid: "key-1",
        CloudInitScript: "#cloud-config\n",
        FirewallIds: [42]);

    private static CoolifyProvider Provider(MockHttpMessageHandler handler) => new(handler.ToHttpClient());

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    [Fact]
    public async Task Create_PostsTheHetznerBody_WithTheStoredIds_AndReadsTheNewServersUuid()
    {
        JsonElement? body = null;
        string? authorization = null;
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Post, $"{InstanceUrl}/api/v1/servers/hetzner").Respond(async request =>
        {
            authorization = request.Headers.Authorization?.ToString();
            body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync()).RootElement.Clone();
            return Json(HttpStatusCode.Created, """{ "uuid": "srv-dedicated", "hetzner_server_id": 9, "ip": "203.0.113.7" }""");
        });

        var result = await Provider(handler).CreateHetznerServerAsync(Credentials, Request, CancellationToken.None);

        Assert.Equal(DedicatedServerCreateOutcome.Created, result.Outcome);
        Assert.Equal("srv-dedicated", result.ServerUuid);
        Assert.Equal($"Bearer {Token}", authorization);
        var sent = Assert.IsType<JsonElement>(body);
        Assert.Equal("cloud-token-1", sent.GetProperty("cloud_provider_token_uuid").GetString());
        Assert.Equal("nbg1", sent.GetProperty("location").GetString());
        Assert.Equal("cx22", sent.GetProperty("server_type").GetString());
        // Coolify's image is the integer Hetzner id; a string is a validation error there.
        Assert.Equal(JsonValueKind.Number, sent.GetProperty("image").ValueKind);
        Assert.Equal(161547269, sent.GetProperty("image").GetInt64());
        Assert.Equal("key-1", sent.GetProperty("private_key_uuid").GetString());
        Assert.Equal("deployat-0123456789ab", sent.GetProperty("name").GetString());
        Assert.Equal("#cloud-config\n", sent.GetProperty("cloud_init_script").GetString());
        Assert.True(sent.GetProperty("instant_validate").GetBoolean());
        Assert.True(sent.GetProperty("enable_ipv4").GetBoolean());
        Assert.Equal([42L], sent.GetProperty("hetzner_firewall_ids").EnumerateArray().Select(e => e.GetInt64()));
    }

    [Fact]
    public async Task Create_WithNoFirewalls_SendsNoFirewallField()
    {
        JsonElement? body = null;
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Post, $"{InstanceUrl}/api/v1/servers/hetzner").Respond(async request =>
        {
            body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync()).RootElement.Clone();
            return Json(HttpStatusCode.Created, """{ "uuid": "srv-dedicated" }""");
        });

        await Provider(handler).CreateHetznerServerAsync(Credentials, Request with { FirewallIds = [] }, CancellationToken.None);

        Assert.False(Assert.IsType<JsonElement>(body).TryGetProperty("hetzner_firewall_ids", out _));
    }

    /// <summary>A validation failure is Coolify's verdict, with the field it names; asking again will not change it.</summary>
    [Fact]
    public async Task Create_ThatCoolifyRejects_IsRefused_WithCoolifysReason()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Post, $"{InstanceUrl}/api/v1/servers/hetzner").Respond(_ =>
            Json(HttpStatusCode.UnprocessableEntity,
                """{ "message": "Validation failed.", "errors": { "server_type": ["The selected server type is invalid."] } }"""));

        var result = await Provider(handler).CreateHetznerServerAsync(Credentials, Request, CancellationToken.None);

        Assert.Equal(DedicatedServerCreateOutcome.Refused, result.Outcome);
        Assert.Null(result.ServerUuid);
        Assert.Contains("server_type", result.Detail);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task Create_ThatCoolifyRefusesTheTokenOrTheIdsFor_IsRefused(HttpStatusCode status)
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Post, $"{InstanceUrl}/api/v1/servers/hetzner").Respond(_ => Json(status, """{ "message": "no" }"""));

        var result = await Provider(handler).CreateHetznerServerAsync(Credentials, Request, CancellationToken.None);

        Assert.Equal(DedicatedServerCreateOutcome.Refused, result.Outcome);
        Assert.DoesNotContain(Token, result.Detail);
    }

    /// <summary>A 500 or a dropped connection may have bought the server anyway; it is not a refusal.</summary>
    [Fact]
    public async Task Create_ThatCoolifyFailsOrCannotBeReached_IsUnreachable_NotRefused()
    {
        var failing = new MockHttpMessageHandler();
        failing.When(HttpMethod.Post, $"{InstanceUrl}/api/v1/servers/hetzner").Respond(HttpStatusCode.InternalServerError);
        var dropped = new MockHttpMessageHandler();
        dropped.When(HttpMethod.Post, $"{InstanceUrl}/api/v1/servers/hetzner").Throw(new HttpRequestException("reset"));

        var failed = await Provider(failing).CreateHetznerServerAsync(Credentials, Request, CancellationToken.None);
        var unreached = await Provider(dropped).CreateHetznerServerAsync(Credentials, Request, CancellationToken.None);

        Assert.Equal(DedicatedServerCreateOutcome.Unreachable, failed.Outcome);
        Assert.Equal(DedicatedServerCreateOutcome.Unreachable, unreached.Outcome);
    }

    [Fact]
    public async Task Create_AcceptedWithNoUuid_IsUnreachable_SoTheNextRunLooksItUpByName()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Post, $"{InstanceUrl}/api/v1/servers/hetzner").Respond(_ => Json(HttpStatusCode.Created, "{}"));

        var result = await Provider(handler).CreateHetznerServerAsync(Credentials, Request, CancellationToken.None);

        Assert.Equal(DedicatedServerCreateOutcome.Unreachable, result.Outcome);
    }

    [Fact]
    public async Task Find_MatchesTheExactName_AmongTheServersCoolifyLists()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/servers").Respond("application/json",
            """[{ "uuid": "srv-shared", "name": "fsn1-shared" }, { "uuid": "srv-mine", "name": "deployat-0123456789ab" }, { "uuid": "srv-x", "name": "deployat-0123456789ab-old" }]""");

        var found = await Provider(handler).FindServerByNameAsync(Credentials, "deployat-0123456789ab", CancellationToken.None);

        Assert.True(found.Looked);
        Assert.Equal("srv-mine", found.ServerUuid);
    }

    [Fact]
    public async Task Find_WithNoSuchServer_LookedAndFoundNothing()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/servers").Respond("application/json", """[{ "uuid": "srv-shared", "name": "fsn1-shared" }]""");

        var found = await Provider(handler).FindServerByNameAsync(Credentials, "deployat-0123456789ab", CancellationToken.None);

        Assert.True(found.Looked);
        Assert.Null(found.ServerUuid);
    }

    /// <summary>"Could not look" read as "there is none" would buy a second server.</summary>
    [Fact]
    public async Task Find_ThatCannotList_SaysItCouldNotLook()
    {
        var failing = new MockHttpMessageHandler();
        failing.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/servers").Respond(HttpStatusCode.BadGateway);
        var garbled = new MockHttpMessageHandler();
        garbled.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/servers").Respond("text/html", "<html>proxy</html>");

        var failed = await Provider(failing).FindServerByNameAsync(Credentials, "deployat-0123456789ab", CancellationToken.None);
        var unread = await Provider(garbled).FindServerByNameAsync(Credentials, "deployat-0123456789ab", CancellationToken.None);

        Assert.False(failed.Looked);
        Assert.False(unread.Looked);
    }

    [Theory]
    // Top-level, as the server endpoints answer on current Coolify; and under settings, as ServerSetting is shaped.
    [InlineData("""{ "uuid": "srv-mine", "is_reachable": true, "is_usable": true }""", DedicatedServerReadiness.Usable)]
    [InlineData("""{ "uuid": "srv-mine", "settings": { "is_reachable": true, "is_usable": true } }""", DedicatedServerReadiness.Usable)]
    [InlineData("""{ "uuid": "srv-mine", "is_reachable": true, "is_usable": false }""", DedicatedServerReadiness.NotYet)]
    [InlineData("""{ "uuid": "srv-mine", "settings": { "is_reachable": false, "is_usable": false } }""", DedicatedServerReadiness.NotYet)]
    [InlineData("""{ "uuid": "srv-mine" }""", DedicatedServerReadiness.NotYet)]
    public async Task Check_ReadsWhetherCoolifyHasValidatedTheServer(string payload, DedicatedServerReadiness expected)
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/servers/srv-mine").Respond("application/json", payload);

        var check = await Provider(handler).CheckServerAsync(Credentials, "srv-mine", CancellationToken.None);

        Assert.Equal(expected, check.Readiness);
    }

    [Fact]
    public async Task Check_OfAServerCoolifyNoLongerHas_IsMissing()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/servers/srv-gone").Respond(_ => Json(HttpStatusCode.NotFound, """{ "message": "Server not found." }"""));

        var check = await Provider(handler).CheckServerAsync(Credentials, "srv-gone", CancellationToken.None);

        Assert.Equal(DedicatedServerReadiness.Missing, check.Readiness);
    }

    [Fact]
    public async Task Check_ThatCannotAsk_IsUnreachable_NotMissing()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/servers/srv-mine").Throw(new HttpRequestException("reset"));

        var check = await Provider(handler).CheckServerAsync(Credentials, "srv-mine", CancellationToken.None);

        Assert.Equal(DedicatedServerReadiness.Unreachable, check.Readiness);
    }
}
