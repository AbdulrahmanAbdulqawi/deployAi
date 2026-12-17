using System.Net;
using System.Text.Json;
using DeployAI.Core.AppSpec;
using DeployAI.Core.Providers;
using DeployAI.Providers.Coolify;
using DeployAI.Tests.Services.AppModel;
using Microsoft.EntityFrameworkCore;
using RichardSzalay.MockHttp;
using Xunit;

namespace DeployAI.Tests.Integration;

/// <summary>
/// Plan item 3.36 at the Coolify boundary: a requested MySQL row reaches the real
/// <see cref="CoolifyProvider"/> as one <c>POST databases/mysql</c> carrying the row's name and image
/// tag, and a second deploy that finds it in <c>GET databases</c> posts nothing.
/// </summary>
public class DatastoreProvisioningCoolifyBoundaryTests
{
    private const string InstanceUrl = "https://coolify.example.com";
    private const string Api = InstanceUrl + "/api/v1";

    private const string ApplicationJson = """
        {
          "uuid": "app-api",
          "name": "Demo API",
          "project_uuid": "proj-1",
          "server_uuid": "server-1",
          "environment_id": 7,
          "environment_name": "production",
          "environment_uuid": "env-1"
        }
        """;

    [Fact]
    public async Task ARequestedMySql_IsPostedOnce_WithTheRowsNameAndTag_AndNotAgainOnceListed()
    {
        var databases = "[]";
        var posts = new List<JsonElement>();
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{Api}/applications/app-api").Respond("application/json", ApplicationJson);
        handler.When(HttpMethod.Get, $"{Api}/databases").Respond(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(databases, System.Text.Encoding.UTF8, "application/json")
        });
        handler.When(HttpMethod.Post, $"{Api}/databases/mysql").Respond(request =>
        {
            posts.Add(JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult()).RootElement.Clone());
            return new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent("""{ "uuid": "db-orders" }""") };
        });
        handler.Fallback.Respond(request => new HttpResponseMessage(HttpStatusCode.NotFound)
        {
            Content = new StringContent($"unexpected {request.Method} {request.RequestUri}")
        });

        await using var f = await DatastoreProvisioningServiceTests.Fixture.CreateAsync(
            provider: new CoolifyProvider(handler.ToHttpClient()),
            token: CoolifyCredentialStorage.Serialize(InstanceUrl, "coolify-token"));
        var row = await f.AddRowAsync("orders", DatastoreEngineValues.MySql, version: "8.4", requested: true);

        var first = await f.EnsureAsync();

        var body = Assert.Single(posts);
        Assert.Equal("orders", body.GetProperty("name").GetString());
        Assert.Equal("mysql:8.4", body.GetProperty("image").GetString());
        Assert.Equal("server-1", body.GetProperty("server_uuid").GetString());
        Assert.Equal(["Created the MySQL database 'orders' (version 8.4) on Coolify."], first);

        // What Coolify lists once the first deploy made it.
        databases = """[{ "uuid": "db-orders", "name": "orders", "database_type": "standalone-mysql", "environment_id": 7 }]""";
        var second = await f.EnsureAsync();

        Assert.Single(posts);
        Assert.Empty(second);
        await using var check = f.NewDb();
        var target = await check.DeployTargets.SingleAsync(t => t.Id != f.ServerId);
        Assert.Equal("db-orders|env-1", target.ProviderProjectId);
        Assert.Equal(target.Id, (await check.Datastores.SingleAsync(d => d.Id == row.Id)).DeployTargetId);
    }
}
