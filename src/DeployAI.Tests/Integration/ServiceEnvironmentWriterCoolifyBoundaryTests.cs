using System.Net;
using System.Text.Json;
using DeployAI.Core.Providers;
using DeployAI.Providers.Coolify;
using DeployAI.Tests.Services.AppModel;
using RichardSzalay.MockHttp;
using Xunit;

namespace DeployAI.Tests.Integration;

/// <summary>
/// Plan item 3.9 at the Coolify boundary: the reference writer over the real <see cref="CoolifyProvider"/>
/// reads each application and database once, and writes each service's settings in exactly one
/// <c>PATCH envs/bulk</c>, production scope only, with values taken from what Coolify returned — not
/// from what DeployAI remembers writing.
/// </summary>
public class ServiceEnvironmentWriterCoolifyBoundaryTests
{
    private const string InstanceUrl = "https://coolify.example.com";
    private const string Api = InstanceUrl + "/api/v1";

    private const string WebJson = """
        { "uuid": "app-web", "fqdn": "https://shop.example.com", "ports_exposes": "3000", "environment_id": 7,
          "destination": { "uuid": "dest-1", "server": { "uuid": "server-1" } } }
        """;

    private const string ApiJson = """
        { "uuid": "app-api", "fqdn": "https://shop-api.example.com", "ports_exposes": "8080", "environment_id": 7,
          "destination": { "uuid": "dest-1", "server": { "uuid": "server-1" } } }
        """;

    private const string PostgresJson = """
        { "uuid": "db-pg", "database_type": "standalone-postgresql",
          "internal_db_url": "postgres://shop:s3cret@db-pg:5432/shopdb", "status": "running:healthy" }
        """;

    private static (MockHttpMessageHandler Handler, Dictionary<string, List<string>> Bulk) Coolify()
    {
        var handler = new MockHttpMessageHandler();
        var bulk = new Dictionary<string, List<string>>();
        handler.When(HttpMethod.Get, $"{Api}/applications/app-web").Respond("application/json", WebJson);
        handler.When(HttpMethod.Get, $"{Api}/applications/app-api").Respond("application/json", ApiJson);
        handler.When(HttpMethod.Get, $"{Api}/databases/db-pg").Respond("application/json", PostgresJson);
        handler.When(HttpMethod.Get, $"{Api}/applications/app-web/envs").Respond("application/json", "[]");
        handler.When(HttpMethod.Get, $"{Api}/applications/app-api/envs").Respond("application/json", "[]");
        foreach (var app in new[] { "app-web", "app-api" })
        {
            bulk[app] = [];
            var bodies = bulk[app];
            handler.When(new HttpMethod("PATCH"), $"{Api}/applications/{app}/envs/bulk")
                .Respond(async request =>
                {
                    bodies.Add(await request.Content!.ReadAsStringAsync());
                    return new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent("[]") };
                });
        }

        handler.Fallback.Respond(request => new HttpResponseMessage(HttpStatusCode.NotImplemented)
        {
            Content = new StringContent($"unexpected {request.Method} {request.RequestUri}")
        });
        return (handler, bulk);
    }

    private static Dictionary<string, JsonElement> Entries(string body) =>
        JsonDocument.Parse(body).RootElement.GetProperty("data").EnumerateArray()
            .ToDictionary(e => e.GetProperty("key").GetString()!, e => e.Clone());

    [Fact]
    public async Task EachServiceIsWrittenInOneBulkPatch_WithValuesReadFromCoolify()
    {
        var (handler, bulk) = Coolify();
        var coolify = new CoolifyProvider(handler.ToHttpClient());
        await using var fixture = await ServiceEnvironmentWriterTests.Fixture.CreateAsync(
            provider: coolify,
            management: coolify,
            token: CoolifyCredentialStorage.Serialize(InstanceUrl, "coolify-token"),
            placement: true);

        var api = await fixture.WriteAsync(fixture.ApiTarget);
        var web = await fixture.WriteAsync(fixture.WebTarget);

        Assert.True(api.Wrote);
        Assert.True(web.Wrote);

        var apiEntries = Entries(Assert.Single(bulk["app-api"]));
        Assert.Equal("https://shop.example.com", apiEntries["Cors__Origins__0"].GetProperty("value").GetString());
        Assert.Equal(
            "Host=db-pg;Port=5432;Database=shopdb;Username=shop;Password=s3cret",
            apiEntries["ConnectionStrings__Default"].GetProperty("value").GetString());
        Assert.False(apiEntries.ContainsKey("App__BaseUrl"));
        Assert.False(apiEntries.ContainsKey("App__FrontendUrl"));

        var webEntries = Entries(Assert.Single(bulk["app-web"]));
        Assert.Equal("https://shop-api.example.com", webEntries["NEXT_PUBLIC_API_URL"].GetProperty("value").GetString());
        Assert.True(webEntries["NEXT_PUBLIC_API_URL"].GetProperty("is_buildtime").GetBoolean());

        foreach (var entry in apiEntries.Values.Concat(webEntries.Values))
        {
            Assert.Equal(JsonValueKind.False, entry.GetProperty("is_preview").ValueKind);
        }
    }

    /// <summary>
    /// Plan item 3.47: a compose app's one resource gets one bulk PATCH holding exactly the keys its compose
    /// file passes to a container — the proxy path for the frontend's API base, its own origin for CORS, the
    /// database Coolify returned — and none of the guessed names the legacy wiring wrote.
    /// </summary>
    [Fact]
    public async Task AComposeAppIsWrittenInOneBulkPatch_CarryingExactlyTheKeysItsComposeFilePasses()
    {
        var (handler, bulk) = Coolify();
        var coolify = new CoolifyProvider(handler.ToHttpClient());
        await using var fixture = await ServiceEnvironmentWriterTests.Fixture.CreateAsync(
            provider: coolify,
            management: coolify,
            token: CoolifyCredentialStorage.Serialize(InstanceUrl, "coolify-token"),
            placement: true,
            compose: true);

        var result = await fixture.WriteAsync(fixture.WebTarget);

        Assert.True(result.Wrote);
        Assert.Empty(bulk["app-api"]);
        var entries = Entries(Assert.Single(bulk["app-web"]));
        Assert.Equal(
            ["CORS_ORIGINS", "DATABASE_URL", "VITE_API_URL"],
            entries.Keys.Where(k => !DeployAI.Core.AppSpec.SystemVariables.All.Contains(k)).OrderBy(k => k, StringComparer.Ordinal));
        Assert.Equal("/api", entries["VITE_API_URL"].GetProperty("value").GetString());
        Assert.True(entries["VITE_API_URL"].GetProperty("is_buildtime").GetBoolean());
        Assert.Equal("https://shop.example.com", entries["CORS_ORIGINS"].GetProperty("value").GetString());
        Assert.Equal("postgres://shop:s3cret@db-pg:5432/shopdb", entries["DATABASE_URL"].GetProperty("value").GetString());
        Assert.All(entries.Values, e => Assert.Equal(JsonValueKind.False, e.GetProperty("is_preview").ValueKind));
    }
}
