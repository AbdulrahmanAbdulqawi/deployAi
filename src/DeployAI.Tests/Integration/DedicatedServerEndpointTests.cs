using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DeployAI.Api.Services.Platform;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.Auth;
using DeployAI.Infrastructure.GitHub;
using DeployAI.Providers.Coolify;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;
using RichardSzalay.MockHttp;

namespace DeployAI.Tests.Integration;

/// <summary>
/// Plan item 6.5 through the real host: only an operator can switch a user's dedicated server on; the
/// job, resolved from the app's own container, buys it through the operator's Coolify and waits for
/// Coolify to validate it; and from then on that user's new apps are created on it, while every other
/// user's stay on the shared server. Coolify is faked at the HTTP boundary.
/// </summary>
public class DedicatedServerEndpointTests : IClassFixture<DeployAIWebApplicationFactory>
{
    private const string OperatorUrl = "https://coolify.deployat.test";
    private const string OperatorToken = "operator-secret-token-6-5";
    private const string SharedServer = "server-shared";
    private const string DedicatedServerUuid = "server-dedicated-1";
    private const string UserGitHubToken = "user-github-token";
    private static readonly Guid OperatorId = Guid.NewGuid();

    private readonly DeployAIWebApplicationFactory _factory;

    public DedicatedServerEndpointTests(DeployAIWebApplicationFactory factory) => _factory = factory;

    private sealed class FakeCoolify
    {
        public MockHttpMessageHandler Handler { get; } = new();
        public List<JsonElement> HetznerCreates { get; } = [];
        public List<JsonElement> CreatedApplications { get; } = [];
        public bool DedicatedListed { get; set; }
        public bool DedicatedUsable { get; set; }
        public List<(string Server, string Network)> Destinations { get; } = [];
    }

    private static FakeCoolify Coolify()
    {
        var fake = new FakeCoolify();
        var h = fake.Handler;
        h.When(HttpMethod.Post, $"{OperatorUrl}/api/v1/projects").Respond(async request =>
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            var name = body.RootElement.GetProperty("name").GetString()!;
            return Json(HttpStatusCode.Created, name.StartsWith("deployat-write-check-", StringComparison.Ordinal)
                ? """{ "uuid": "write-check" }"""
                : """{ "uuid": "proj-user" }""");
        });
        h.When(HttpMethod.Delete, $"{OperatorUrl}/api/v1/projects/write-check").Respond("application/json", "{}");
        h.When(HttpMethod.Get, $"{OperatorUrl}/api/v1/projects").Respond("application/json", "[]");
        h.When(HttpMethod.Get, $"{OperatorUrl}/api/v1/projects/proj-user/environments")
            .Respond("application/json", """[{ "uuid": "env-1", "name": "production" }]""");
        h.When(HttpMethod.Get, $"{OperatorUrl}/api/v1/projects/proj-user")
            .Respond("application/json", """{ "uuid": "proj-user", "name": "x", "environments": [{ "uuid": "env-1", "name": "production" }] }""");
        // Each user's network (plan item 6.2), made on whichever server their new apps go to.
        h.When(HttpMethod.Get, $"{OperatorUrl}/api/v1/servers/*/destinations").Respond(request =>
        {
            var server = request.RequestUri!.Segments[^2].TrimEnd('/');
            lock (fake.Destinations)
            {
                var made = fake.Destinations.Where(d => d.Server == server)
                    .Select(d => $$"""{ "uuid": "dest-{{server}}-{{d.Network}}", "network": "{{d.Network}}" }""");
                return Json(HttpStatusCode.OK, $"[{string.Join(",", made)}]");
            }
        });
        h.When(HttpMethod.Post, $"{OperatorUrl}/api/v1/servers/*/destinations").Respond(async request =>
        {
            var server = request.RequestUri!.Segments[^2].TrimEnd('/');
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            var network = body.RootElement.GetProperty("network").GetString()!;
            lock (fake.Destinations)
            {
                fake.Destinations.Add((server, network));
            }

            return Json(HttpStatusCode.Created, $$"""{ "uuid": "dest-{{server}}-{{network}}" }""");
        });
        h.When(HttpMethod.Get, $"{OperatorUrl}/api/v1/servers/{DedicatedServerUuid}").Respond(_ =>
            Json(HttpStatusCode.OK, $$"""{ "uuid": "{{DedicatedServerUuid}}", "is_reachable": {{(fake.DedicatedUsable ? "true" : "false")}}, "is_usable": {{(fake.DedicatedUsable ? "true" : "false")}} }"""));
        h.When(HttpMethod.Get, $"{OperatorUrl}/api/v1/servers").Respond(_ => Json(HttpStatusCode.OK, fake.DedicatedListed
            ? $$"""[{ "uuid": "{{SharedServer}}", "name": "fsn1-shared" }, { "uuid": "{{DedicatedServerUuid}}", "name": "deployat-dedicated" }]"""
            : $$"""[{ "uuid": "{{SharedServer}}", "name": "fsn1-shared" }]"""));
        h.When(HttpMethod.Post, $"{OperatorUrl}/api/v1/servers/hetzner").Respond(async request =>
        {
            fake.HetznerCreates.Add(JsonDocument.Parse(await request.Content!.ReadAsStringAsync()).RootElement.Clone());
            fake.DedicatedListed = true;
            return Json(HttpStatusCode.Created, $$"""{ "uuid": "{{DedicatedServerUuid}}" }""");
        });
        h.When(HttpMethod.Get, $"{OperatorUrl}/api/v1/github-apps")
            .Respond("application/json", """[{ "id": 7, "uuid": "gh-app-1", "name": "DeployAt", "is_public": false, "html_url": "https://github.com" }]""");
        h.When(HttpMethod.Get, $"{OperatorUrl}/api/v1/github-apps/7/repositories")
            .Respond("application/json", """{ "repositories": [{ "full_name": "acme/shop" }] }""");
        h.When(HttpMethod.Get, $"{OperatorUrl}/api/v1/applications").Respond("application/json", "[]");
        h.When(HttpMethod.Post, $"{OperatorUrl}/api/v1/applications/private-github-app").Respond(async request =>
        {
            fake.CreatedApplications.Add(JsonDocument.Parse(await request.Content!.ReadAsStringAsync()).RootElement.Clone());
            return Json(HttpStatusCode.Created, $$"""{ "uuid": "app-{{fake.CreatedApplications.Count}}" }""");
        });
        h.When(HttpMethod.Get, $"{OperatorUrl}/api/v1/applications/*")
            .Respond("application/json", """{ "uuid": "app-1", "name": "shop" }""");
        return fake;
    }

    private WebApplicationFactory<Program> Host(FakeCoolify coolify, bool dedicatedConfigured = true) =>
        _factory.WithWebHostBuilder(b =>
        {
            b.UseSetting("Platform:CoolifyUrl", OperatorUrl);
            b.UseSetting("Platform:CoolifyToken", OperatorToken);
            b.UseSetting("Platform:ServerUuid", SharedServer);
            b.UseSetting("Platform:OperatorUserIds", OperatorId.ToString());
            b.UseSetting("Platform:GithubAppUuid", "gh-app-1");
            if (dedicatedConfigured)
            {
                b.UseSetting("Platform:HetznerCloudTokenUuid", "cloud-token-1");
                b.UseSetting("Platform:PrivateKeyUuid", "key-1");
                b.UseSetting("Platform:DedicatedServerType", "cx22");
                b.UseSetting("Platform:DedicatedLocation", "nbg1");
                b.UseSetting("Platform:DedicatedImageId", "161547269");
            }

            b.ConfigureTestServices(services =>
            {
                services.RemoveAll<CoolifyProvider>();
                services.AddSingleton(new CoolifyProvider(coolify.Handler.ToHttpClient()));
                var gitHub = new Mock<IGitHubService>();
                gitHub.Setup(g => g.GetRepositoryAsync(UserGitHubToken, "acme", "shop", It.IsAny<CancellationToken>()))
                    .ReturnsAsync(new GitHubRepo("acme/shop", "main", false));
                services.RemoveAll<IGitHubService>();
                services.AddSingleton(gitHub.Object);
            });
        });

    [Fact]
    public async Task ASignedInUserWhoIsNotAnOperator_CannotSwitchOneOn_AndCannotTellTheEndpointExists()
    {
        await using var app = Host(Coolify());
        var (client, userId) = await SignedInUserAsync(app);

        var switchOn = await client.PostAsync($"/api/platform/operator/dedicated-servers/{userId}", null);
        var list = await client.GetAsync("/api/platform/operator/dedicated-servers");

        Assert.Equal(HttpStatusCode.NotFound, switchOn.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, list.StatusCode);
        using var scope = app.Services.CreateScope();
        Assert.False(await scope.ServiceProvider.GetRequiredService<DeployAIDbContext>().DedicatedServers.AnyAsync(s => s.UserId == userId));
    }

    [Fact]
    public async Task AnOperator_WithDedicatedServersNotConfigured_IsToldSo_AndNothingIsRecorded()
    {
        await using var app = Host(Coolify(), dedicatedConfigured: false);
        var (operatorClient, _) = await SignedInUserAsync(app, OperatorId);
        var (_, userId) = await SignedInUserAsync(app);

        var response = await operatorClient.PostAsync($"/api/platform/operator/dedicated-servers/{userId}", null);
        var raw = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("Platform__HetznerCloudTokenUuid", raw);
    }

    [Fact]
    public async Task AnOperator_SwitchingOnAnUnknownUser_IsNotFound()
    {
        await using var app = Host(Coolify());
        var (operatorClient, _) = await SignedInUserAsync(app, OperatorId);

        var response = await operatorClient.PostAsync($"/api/platform/operator/dedicated-servers/{Guid.NewGuid()}", null);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    /// <summary>
    /// The whole of 6.5: switched on by the operator, bought through the operator's Coolify by the job,
    /// ready once Coolify validates it, and then where that user's new app goes — and only theirs.
    /// </summary>
    [Fact]
    public async Task SwitchedOnAndValidated_TheUsersNewAppsGoOnTheirOwnServer_AndEveryoneElsesStayShared()
    {
        var coolify = Coolify();
        await using var app = Host(coolify);
        var (operatorClient, _) = await SignedInUserAsync(app, OperatorId);
        var (client, userId) = await SignedInUserAsync(app);
        var (otherClient, _) = await SignedInUserAsync(app);

        var switchOn = await operatorClient.PostAsync($"/api/platform/operator/dedicated-servers/{userId}", null);
        Assert.Equal(HttpStatusCode.Accepted, switchOn.StatusCode);
        using (var json = JsonDocument.Parse(await switchOn.Content.ReadAsStringAsync()))
        {
            Assert.Equal("Requested", json.RootElement.GetProperty("state").GetString());
        }

        // First run: bought, waiting on Coolify's validation. The user's apps still go to the shared server.
        await RunJobAsync(app);
        Assert.Single(coolify.HetznerCreates);
        Assert.Equal(SharedServer, await CreatedOnAsync(client, coolify));

        // Second run: validated. A third buys nothing more.
        coolify.DedicatedUsable = true;
        await RunJobAsync(app);
        await RunJobAsync(app);
        Assert.Single(coolify.HetznerCreates);
        var sent = coolify.HetznerCreates[0];
        Assert.Equal("cloud-token-1", sent.GetProperty("cloud_provider_token_uuid").GetString());
        Assert.StartsWith("#cloud-config", sent.GetProperty("cloud_init_script").GetString());

        using (var list = await operatorClient.GetFromJsonAsync<JsonDocument>("/api/platform/operator/dedicated-servers"))
        {
            var row = Assert.Single(list!.RootElement.GetProperty("servers").EnumerateArray(),
                s => s.GetProperty("userId").GetGuid() == userId);
            Assert.Equal("Ready", row.GetProperty("state").GetString());
            Assert.Equal(DedicatedServerUuid, row.GetProperty("serverUuid").GetString());
        }

        Assert.Equal(DedicatedServerUuid, await CreatedOnAsync(client, coolify));
        Assert.Equal(SharedServer, await CreatedOnAsync(otherClient, coolify));

        // The wizard offers the user their own server, and the default is it.
        var platformId = await PlatformCredentialIdAsync(client);
        using var infrastructure = await client.GetFromJsonAsync<JsonDocument>($"/api/credentials/{platformId}/coolify/infrastructure");
        var offered = Assert.Single(infrastructure!.RootElement.GetProperty("servers").EnumerateArray());
        Assert.Equal(DedicatedServerUuid, offered.GetProperty("id").GetString());
        Assert.Equal(DedicatedServerUuid, infrastructure.RootElement.GetProperty("defaultServerId").GetString());
    }

    private static async Task RunJobAsync(WebApplicationFactory<Program> app)
    {
        using var scope = app.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<DedicatedServerProvisioningJob>().RunAsync(CancellationToken.None);
    }

    /// <summary>Creates an app through the wizard's endpoint and returns the server Coolify was asked to put it on.</summary>
    private static async Task<string?> CreatedOnAsync(HttpClient client, FakeCoolify coolify)
    {
        var response = await client.PostAsJsonAsync("/api/credentials/coolify/projects", new
        {
            credentialId = await PlatformCredentialIdAsync(client),
            name = "shop",
            gitHubRepoFullName = "acme/shop",
            gitBranch = "main",
            isPrivateRepository = false,
            framework = "node",
            dockerfilePath = "Dockerfile",
            buildPack = "dockerfile",
            coolifyProjectName = "shop",
            coolifyServerUuid = SharedServer,
            role = "server",
        });
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var created = coolify.CreatedApplications[^1];
        var server = created.GetProperty("server_uuid").GetString();
        // Plan item 6.2: on the user's own network on that same server; a destination belongs to one server.
        Assert.StartsWith($"dest-{server}-deployat-u", created.GetProperty("destination_uuid").GetString());
        return server;
    }

    private static async Task<Guid> PlatformCredentialIdAsync(HttpClient client)
    {
        using var json = await client.GetFromJsonAsync<JsonDocument>("/api/credentials");
        return json!.RootElement.GetProperty("credentials").EnumerateArray()
            .Single(c => c.GetProperty("isPlatform").GetBoolean())
            .GetProperty("id").GetGuid();
    }

    private static async Task<(HttpClient Client, Guid UserId)> SignedInUserAsync(WebApplicationFactory<Program> app, Guid? id = null)
    {
        var userId = id ?? Guid.NewGuid();
        string accessToken;
        using (var scope = app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
            var encryption = scope.ServiceProvider.GetRequiredService<DeployAI.Core.Security.IEncryptionService>();
            // The operator is one fixed id, and the class's hosts can share a database.
            if (!await db.Users.AnyAsync(u => u.Id == userId))
            {
                db.Users.Add(new User
                {
                    Id = userId,
                    GitHubId = Random.Shared.NextInt64(1, long.MaxValue),
                    GitHubLogin = $"user-{userId:N}",
                    GitHubTokenEncrypted = encryption.Encrypt(UserGitHubToken),
                    CreatedAt = DateTimeOffset.UtcNow,
                    UpdatedAt = DateTimeOffset.UtcNow,
                });
                await db.SaveChangesAsync();
            }

            accessToken = scope.ServiceProvider.GetRequiredService<IJwtTokenService>()
                .CreateTokenPair(userId, $"user-{userId:N}").AccessToken;
        }

        var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            using var status = await client.GetFromJsonAsync<JsonDocument>("/api/platform");
            if (status!.RootElement.GetProperty("status").GetString() != nameof(PlatformHealth.Unchecked))
            {
                break;
            }

            await Task.Delay(25);
        }

        return (client, userId);
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
}
