using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DeployAI.Api.Services.Platform;
using DeployAI.Core.Providers;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.Auth;
using DeployAI.Infrastructure.GitHub;
using Moq;
using DeployAI.Providers.Coolify;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using RichardSzalay.MockHttp;

namespace DeployAI.Tests.Integration;

/// <summary>
/// Plan item 6.1 through the real host: a user who has only signed in with GitHub is offered
/// DeployAt's own servers, and creating an app there goes to the operator's Coolify, on the operator's
/// server, without the operator token ever being stored or returned.
/// </summary>
/// <remarks>
/// Exercised end to end — configuration binding, the startup write check, the credentials list the
/// wizard reads, the infrastructure and create endpoints — because the parts that can go wrong are the
/// wiring: an endpoint that still decrypts the row itself, a listing that shows another tenant's
/// projects, a response that carries the token. Coolify is faked at the HTTP boundary.
/// </remarks>
public class PlatformModeEndpointTests : IClassFixture<DeployAIWebApplicationFactory>
{
    private const string OperatorUrl = "https://coolify.deployat.test";
    private const string OperatorToken = "operator-secret-token-6-1";
    private const string PlatformServer = "server-platform";

    private readonly DeployAIWebApplicationFactory _factory;

    public PlatformModeEndpointTests(DeployAIWebApplicationFactory factory) => _factory = factory;

    private sealed class FakeCoolify
    {
        public MockHttpMessageHandler Handler { get; } = new();
        public List<string> CreatedProjectNames { get; } = [];
        public JsonElement? CreatedApplication { get; set; }
        public List<string?> Authorizations { get; } = [];
        public int ApplicationsCreated { get; set; }
        public bool CreatedThroughGithubApp { get; set; }

        /// <summary>The networks made on the platform server, by name (plan item 6.2).</summary>
        public List<string> DestinationsCreated { get; } = [];

        /// <summary>The uuids the next application creates answer with; <c>app-new</c> once empty.</summary>
        public System.Collections.Concurrent.ConcurrentQueue<string> ApplicationUuids { get; } = new();
    }

    /// <summary>The user's own GitHub token, as the sign-in stored it; the operator's GitHub App never stands in for it.</summary>
    private const string UserGitHubToken = "user-github-token";

    /// <summary>Reads the user can make on GitHub: their own repository, and nothing of the victim's.</summary>
    private static Mock<IGitHubService> GitHub()
    {
        var gitHub = new Mock<IGitHubService>();
        gitHub.Setup(g => g.GetRepositoryAsync(UserGitHubToken, "acme", "shop", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitHubRepo("acme/shop", "main", false));
        gitHub.Setup(g => g.GetRepositoryAsync(It.IsAny<string>(), "victim", "private", It.IsAny<CancellationToken>()))
            .ReturnsAsync((GitHubRepo?)null);
        return gitHub;
    }

    /// <summary>DeployAt's one GitHub App as registered in the operator's Coolify (plan item 6.7), and its numeric id there.</summary>
    private const string PlatformGithubApp = "gh-deployat";
    private const int PlatformGithubAppId = 7;
    private const string PlatformGithubAppInstallUrl = "https://github.com/apps/deployat/installations/new";

    /// <param name="installedOn">The repositories the DeployAt GitHub App's installation can read.</param>
    private static FakeCoolify Coolify(bool readOnly = false, bool platformServerListed = true, string[]? installedOn = null)
    {
        var fake = new FakeCoolify();
        var h = fake.Handler;
        h.When(HttpMethod.Post, $"{OperatorUrl}/api/v1/projects").Respond(async request =>
        {
            fake.Authorizations.Add(request.Headers.Authorization?.ToString());
            if (readOnly)
            {
                return Json(HttpStatusCode.Forbidden, """{ "message": "Missing required permissions: write" }""");
            }

            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            var name = body.RootElement.GetProperty("name").GetString()!;
            fake.CreatedProjectNames.Add(name);
            return Json(HttpStatusCode.Created, name.StartsWith("deployat-write-check-", StringComparison.Ordinal)
                ? """{ "uuid": "write-check" }"""
                : """{ "uuid": "proj-user" }""");
        });
        h.When(HttpMethod.Delete, $"{OperatorUrl}/api/v1/projects/write-check").Respond("application/json", "{}");
        // Another tenant's project and application live on the same Coolify.
        h.When(HttpMethod.Get, $"{OperatorUrl}/api/v1/projects")
            .Respond("application/json", """[{ "uuid": "proj-other", "name": "someone-elses-shop" }]""");
        h.When(HttpMethod.Get, $"{OperatorUrl}/api/v1/projects/proj-user/environments")
            .Respond("application/json", """[{ "uuid": "env-1", "name": "production" }]""");
        h.When(HttpMethod.Get, $"{OperatorUrl}/api/v1/projects/proj-user")
            .Respond("application/json", """{ "uuid": "proj-user", "name": "x", "environments": [{ "uuid": "env-1", "name": "production" }] }""");
        h.When(HttpMethod.Get, $"{OperatorUrl}/api/v1/servers")
            .Respond("application/json", platformServerListed
                ? $$"""[{ "uuid": "{{PlatformServer}}", "name": "fsn1-shared" }, { "uuid": "server-dedicated", "name": "someone-elses-box" }]"""
                : """[{ "uuid": "server-dedicated", "name": "someone-elses-box" }]""");
        // The platform server's destinations: the default every user used to share, plus whatever the
        // test run has made (plan item 6.2). Coolify refuses a network name that already exists.
        h.When(HttpMethod.Get, $"{OperatorUrl}/api/v1/servers/{PlatformServer}/destinations").Respond(_ =>
        {
            lock (fake.DestinationsCreated)
            {
                var made = fake.DestinationsCreated.Select(n => $$"""{ "uuid": "dest-{{n}}", "name": "{{n}}", "network": "{{n}}" }""");
                return Json(HttpStatusCode.OK, $"[{string.Join(",", made.Prepend("""{ "uuid": "dest-default", "name": "coolify", "network": "coolify" }"""))}]");
            }
        });
        h.When(HttpMethod.Post, $"{OperatorUrl}/api/v1/servers/{PlatformServer}/destinations").Respond(async request =>
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            var network = body.RootElement.GetProperty("network").GetString()!;
            lock (fake.DestinationsCreated)
            {
                if (fake.DestinationsCreated.Contains(network))
                {
                    return Json(HttpStatusCode.UnprocessableEntity, """{ "message": "Network already exists." }""");
                }

                fake.DestinationsCreated.Add(network);
            }

            return Json(HttpStatusCode.Created, $$"""{ "uuid": "dest-{{network}}" }""");
        });
        // Coolify's built-in public source, DeployAt's app, and another app the operator keeps for itself.
        h.When(HttpMethod.Get, $"{OperatorUrl}/api/v1/github-apps")
            .Respond("application/json", $$"""
                [{ "id": 0, "uuid": "public-gh", "name": "Public GitHub", "is_public": true, "html_url": "https://github.com" },
                 { "id": {{PlatformGithubAppId}}, "uuid": "{{PlatformGithubApp}}", "name": "DeployAt", "is_public": false, "html_url": "https://github.com" },
                 { "id": 9, "uuid": "gh-operator-own", "name": "Operator internal", "is_public": false, "html_url": "https://github.com" }]
                """);
        h.When(HttpMethod.Get, $"{OperatorUrl}/api/v1/github-apps/{PlatformGithubAppId}/repositories")
            .Respond("application/json", JsonSerializer.Serialize(new
            {
                repositories = (installedOn ?? ["acme/shop"]).Select(name => new { full_name = name }),
            }));
        h.When(HttpMethod.Post, $"{OperatorUrl}/api/v1/applications/private-github-app").Respond(async request =>
        {
            fake.Authorizations.Add(request.Headers.Authorization?.ToString());
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            fake.CreatedApplication = body.RootElement.Clone();
            fake.CreatedThroughGithubApp = true;
            fake.ApplicationsCreated++;
            var uuid = fake.ApplicationUuids.TryDequeue(out var next) ? next : "app-new";
            return Json(HttpStatusCode.Created, $$"""{ "uuid": "{{uuid}}" }""");
        });
        h.When(HttpMethod.Get, $"{OperatorUrl}/api/v1/applications")
            .Respond("application/json", """[{ "uuid": "other-app", "name": "someone-elses-shop" }]""");
        h.When(HttpMethod.Post, $"{OperatorUrl}/api/v1/applications/public").Respond(async request =>
        {
            fake.Authorizations.Add(request.Headers.Authorization?.ToString());
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            fake.CreatedApplication = body.RootElement.Clone();
            fake.ApplicationsCreated++;
            var uuid = fake.ApplicationUuids.TryDequeue(out var next) ? next : "app-new";
            return Json(HttpStatusCode.Created, $$"""{ "uuid": "{{uuid}}" }""");
        });
        h.When(HttpMethod.Get, $"{OperatorUrl}/api/v1/applications/app-new")
            .Respond("application/json", """{ "uuid": "app-new", "name": "shop" }""");
        h.When(HttpMethod.Get, $"{OperatorUrl}/api/v1/applications/other-app/envs")
            .Respond("application/json", """[{ "uuid": "env-x", "key": "DATABASE_PASSWORD", "value": "someone-elses-secret" }]""");
        return fake;
    }

    private WebApplicationFactory<Program> Host(
        FakeCoolify coolify, bool configured = true, string? githubApp = PlatformGithubApp, IPlatformPlacement? placement = null) =>
        _factory.WithWebHostBuilder(b =>
        {
            if (configured)
            {
                b.UseSetting("Platform:CoolifyUrl", OperatorUrl);
                b.UseSetting("Platform:CoolifyToken", OperatorToken);
                b.UseSetting("Platform:ServerUuid", PlatformServer);
                if (githubApp is not null)
                {
                    b.UseSetting("Platform:GithubAppUuid", githubApp);
                }
            }

            b.ConfigureTestServices(services =>
            {
                services.RemoveAll<CoolifyProvider>();
                services.AddSingleton(new CoolifyProvider(coolify.Handler.ToHttpClient()));
                services.RemoveAll<IGitHubService>();
                services.AddSingleton(GitHub().Object);
                if (placement is not null)
                {
                    services.RemoveAll<IPlatformPlacement>();
                    services.AddSingleton(placement);
                }
            });
        });

    [Fact]
    public async Task AGitHubOnlyUser_IsOfferedDeployAtsServers_WithNoSecretInTheResponseOrTheDatabase()
    {
        var coolify = Coolify();
        await using var app = Host(coolify);
        var (client, userId) = await SignedInUserAsync(app);

        var response = await client.GetAsync("/api/credentials");
        var raw = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(raw);
        var platform = Assert.Single(json.RootElement.GetProperty("credentials").EnumerateArray());
        Assert.Equal(ProviderNameValues.Coolify, platform.GetProperty("providerName").GetString());
        Assert.True(platform.GetProperty("isPlatform").GetBoolean());
        Assert.True(platform.GetProperty("isValid").GetBoolean());
        Assert.Equal("DeployAt's servers", platform.GetProperty("label").GetString());
        Assert.DoesNotContain(OperatorToken, raw);
        Assert.DoesNotContain(OperatorUrl, raw);

        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
        var row = await db.ProviderCredentials.AsNoTracking().SingleAsync(c => c.UserId == userId);
        Assert.True(row.IsPlatform);
        Assert.Empty(row.TokenEncrypted);

        // The startup write check proved a write with the operator's token, and cleaned up after itself.
        Assert.Contains(coolify.CreatedProjectNames, name => name.StartsWith("deployat-write-check-", StringComparison.Ordinal));
        Assert.All(coolify.Authorizations, header => Assert.Equal($"Bearer {OperatorToken}", header));
    }

    [Fact]
    public async Task AUserWithTheirOwnCoolify_KeepsItAsTheDefault_AndSeesDeployAtsServersSecond()
    {
        await using var app = Host(Coolify());
        var (client, userId) = await SignedInUserAsync(app);
        using (var scope = app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
            var encryption = scope.ServiceProvider.GetRequiredService<DeployAI.Core.Security.IEncryptionService>();
            db.ProviderCredentials.Add(new ProviderCredential
            {
                Id = Guid.NewGuid(), UserId = userId, ProviderName = ProviderNameValues.Coolify, IsValid = true,
                Label = "Mine", CreatedAt = DateTimeOffset.UtcNow,
                TokenEncrypted = encryption.Encrypt(CoolifyCredentialStorage.Serialize("https://mine.example.com", "mine")),
            });
            await db.SaveChangesAsync();
        }

        using var json = await client.GetFromJsonAsync<JsonDocument>("/api/credentials");

        var labels = json!.RootElement.GetProperty("credentials").EnumerateArray()
            .Select(c => c.GetProperty("label").GetString()).ToList();
        Assert.Equal(["Mine", "DeployAt's servers"], labels);
    }

    /// <summary>
    /// The 2026-09-22 shape on the operator's token: it authenticates and cannot write. DeployAt's
    /// servers are not offered, and the status says read-only rather than connected.
    /// </summary>
    [Fact]
    public async Task AReadOnlyOperatorToken_IsNotOffered_AndTheStatusSaysReadOnly()
    {
        await using var app = Host(Coolify(readOnly: true));
        var (client, _) = await SignedInUserAsync(app);

        using var credentials = await client.GetFromJsonAsync<JsonDocument>("/api/credentials");
        using var status = await client.GetFromJsonAsync<JsonDocument>("/api/platform");

        Assert.Empty(credentials!.RootElement.GetProperty("credentials").EnumerateArray());
        Assert.False(status!.RootElement.GetProperty("available").GetBoolean());
        Assert.Equal(nameof(PlatformHealth.ReadOnly), status.RootElement.GetProperty("status").GetString());
    }

    [Fact]
    public async Task WithPlatformModeOff_NothingIsOffered_AndTheStatusSaysNotConfigured()
    {
        await using var app = Host(Coolify(), configured: false);
        var (client, _) = await SignedInUserAsync(app);

        using var credentials = await client.GetFromJsonAsync<JsonDocument>("/api/credentials");
        using var status = await client.GetFromJsonAsync<JsonDocument>("/api/platform");

        Assert.Empty(credentials!.RootElement.GetProperty("credentials").EnumerateArray());
        Assert.Equal(nameof(PlatformHealth.NotConfigured), status!.RootElement.GetProperty("status").GetString());
    }

    /// <summary>
    /// The wizard's infrastructure step on the shared Coolify: the fixed server only, chosen already, and
    /// none of the projects other tenants have there.
    /// </summary>
    [Fact]
    public async Task TheInfrastructureStep_OffersOnlyThePlatformServer_AndNoOtherTenantsProjects()
    {
        await using var app = Host(Coolify());
        var (client, _) = await SignedInUserAsync(app);
        var platformId = await PlatformCredentialIdAsync(client);

        var response = await client.GetAsync($"/api/credentials/{platformId}/coolify/infrastructure?repository=acme/shop");
        var raw = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(raw);
        Assert.Empty(json.RootElement.GetProperty("projects").EnumerateArray());
        var server = Assert.Single(json.RootElement.GetProperty("servers").EnumerateArray());
        Assert.Equal(PlatformServer, server.GetProperty("id").GetString());
        Assert.Equal(PlatformServer, json.RootElement.GetProperty("defaultServerId").GetString());
        Assert.DoesNotContain("someone-elses", raw);
    }

    /// <summary>
    /// Plan item 6.1's "done when": creating the app goes to the operator's Coolify, on the operator's
    /// server, in a project named for this user, and the app is recorded as theirs.
    /// </summary>
    [Fact]
    public async Task CreatingAnApp_GoesToTheOperatorsCoolify_OnThePlatformServer_AndIsRecordedAsTheUsers()
    {
        var coolify = Coolify();
        await using var app = Host(coolify);
        var (client, userId) = await SignedInUserAsync(app);
        var platformId = await PlatformCredentialIdAsync(client);

        var response = await client.PostAsJsonAsync("/api/credentials/coolify/projects", new
        {
            credentialId = platformId,
            name = "shop",
            gitHubRepoFullName = "acme/shop",
            gitBranch = "main",
            isPrivateRepository = false,
            framework = "node",
            dockerfilePath = "Dockerfile",
            buildPack = "dockerfile",
            coolifyProjectName = "shop",
            // A client that sends a server of its own choosing is overruled: the server is fixed.
            coolifyServerUuid = "server-dedicated",
            // And so is a GitHub App (plan item 6.7): the source is DeployAt's one app, never the operator's others.
            coolifyGithubAppUuid = "gh-operator-own",
            role = "server",
        });
        var raw = await response.Content.ReadAsStringAsync();

        Assert.True(response.IsSuccessStatusCode, raw);
        Assert.DoesNotContain(OperatorToken, raw);
        var created = Assert.IsType<JsonElement>(coolify.CreatedApplication);
        Assert.Equal(PlatformServer, created.GetProperty("server_uuid").GetString());
        // A public repository builds through DeployAt's app too: one source for every app on the platform.
        Assert.True(coolify.CreatedThroughGithubApp);
        Assert.Equal(PlatformGithubApp, created.GetProperty("github_app_uuid").GetString());
        Assert.Equal("proj-user", created.GetProperty("project_uuid").GetString());
        Assert.All(coolify.Authorizations, header => Assert.Equal($"Bearer {OperatorToken}", header));

        // Named for this user, so a second user's "shop" can never be reused into it.
        var userProject = Assert.Single(coolify.CreatedProjectNames, name => !name.StartsWith("deployat-write-check-", StringComparison.Ordinal));
        Assert.Contains(userId.ToString("N")[..12], userProject);

        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
        Assert.True(await db.PlatformApplications.AnyAsync(a => a.UserId == userId && a.ApplicationUuid == "app-new"));
        // Nothing the client sent is remembered as this user's choice: there is no choice on the platform.
        Assert.Null((await db.ProviderCredentials.AsNoTracking().SingleAsync(c => c.Id == platformId)).RememberedGithubAppUuid);
    }

    /// <summary>
    /// Plan item 6.7: with no GitHub App named, DeployAt's servers can build nothing, so they are not
    /// offered, and the status says which setting the operator has not set — not "connected".
    /// </summary>
    [Fact]
    public async Task WithNoGithubAppConfigured_DeployAtsServersAreNotOffered_AndTheStatusSaysWhy()
    {
        await using var app = Host(Coolify(), githubApp: null);
        var (client, _) = await SignedInUserAsync(app);

        using var credentials = await client.GetFromJsonAsync<JsonDocument>("/api/credentials");
        using var status = await client.GetFromJsonAsync<JsonDocument>("/api/platform");

        Assert.Empty(credentials!.RootElement.GetProperty("credentials").EnumerateArray());
        Assert.False(status!.RootElement.GetProperty("available").GetBoolean());
        Assert.Equal(nameof(PlatformHealth.GithubAppNotConfigured), status.RootElement.GetProperty("status").GetString());
        Assert.Contains("Platform__GithubAppUuid", status.RootElement.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task WithAGithubAppCoolifyDoesNotList_DeployAtsServersAreNotOffered_AndTheStatusSaysWhy()
    {
        await using var app = Host(Coolify(), githubApp: "gh-mistyped");
        var (client, _) = await SignedInUserAsync(app);

        using var status = await client.GetFromJsonAsync<JsonDocument>("/api/platform");
        var raw = status!.RootElement.GetRawText();

        Assert.False(status.RootElement.GetProperty("available").GetBoolean());
        Assert.Equal(nameof(PlatformHealth.GithubAppNotListed), status.RootElement.GetProperty("status").GetString());
        Assert.Contains("Platform__GithubAppUuid", status.RootElement.GetProperty("reason").GetString());
        Assert.DoesNotContain(OperatorUrl, raw);
        Assert.DoesNotContain(OperatorToken, raw);
    }

    /// <summary>
    /// The wizard's infrastructure step on the platform: no GitHub App to pick (not the operator's other
    /// apps either), and whether DeployAt's app can read this repository, with where to install it.
    /// </summary>
    [Fact]
    public async Task TheInfrastructureStep_OffersNoGithubAppChoice_AndSaysTheAppIsNotInstalledOnTheRepository()
    {
        await using var app = Host(Coolify(installedOn: ["acme/other"]));
        var (client, _) = await SignedInUserAsync(app);
        var platformId = await PlatformCredentialIdAsync(client);

        var response = await client.GetAsync($"/api/credentials/{platformId}/coolify/infrastructure?repository=acme/shop");
        var raw = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(raw);
        Assert.Empty(json.RootElement.GetProperty("githubApps").EnumerateArray());
        Assert.False(json.RootElement.GetProperty("githubAppInstalled").GetBoolean());
        Assert.Equal(PlatformGithubAppInstallUrl, json.RootElement.GetProperty("githubAppInstallUrl").GetString());
        Assert.DoesNotContain("Operator internal", raw);
    }

    [Fact]
    public async Task TheInfrastructureStep_SaysTheAppIsInstalled_WhenItsInstallationReadsTheRepository()
    {
        await using var app = Host(Coolify(installedOn: ["acme/shop"]));
        var (client, _) = await SignedInUserAsync(app);
        var platformId = await PlatformCredentialIdAsync(client);

        using var json = await client.GetFromJsonAsync<JsonDocument>(
            $"/api/credentials/{platformId}/coolify/infrastructure?repository=acme/shop");

        Assert.True(json!.RootElement.GetProperty("githubAppInstalled").GetBoolean());
    }

    /// <summary>
    /// The operator's GitHub App is installed on other users' repositories too, so answering
    /// <c>githubAppInstalled</c> for any name the caller types turned it into an existence oracle for
    /// private repositories the caller cannot see. A repository the user's own GitHub token cannot read
    /// gets the same "could not look" answer, whether or not the App is installed on it.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheInfrastructureStep_SaysNothingAboutARepositoryTheUserCannotRead(bool installedOnTheVictim)
    {
        await using var app = Host(Coolify(installedOn: installedOnTheVictim ? ["victim/private"] : ["acme/shop"]));
        var (client, _) = await SignedInUserAsync(app);
        var platformId = await PlatformCredentialIdAsync(client);

        var response = await client.GetAsync($"/api/credentials/{platformId}/coolify/infrastructure?repository=victim/private");
        var raw = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(raw);
        Assert.Equal(JsonValueKind.Null, json.RootElement.GetProperty("githubAppInstalled").ValueKind);
    }

    /// <summary>
    /// The failure this replaces: Coolify accepted the app, and the first build failed at clone, in a
    /// log a non-technical user cannot read. The create is refused before anything is made, with a
    /// sentence that says what to do.
    /// </summary>
    [Fact]
    public async Task CreatingAnApp_WhereDeployAtsGithubAppIsNotInstalled_IsRefused_BeforeAnythingIsCreated()
    {
        var coolify = Coolify(installedOn: ["acme/other"]);
        await using var app = Host(coolify);
        var (client, _) = await SignedInUserAsync(app);
        var platformId = await PlatformCredentialIdAsync(client);

        var response = await client.PostAsJsonAsync("/api/credentials/coolify/projects", new
        {
            credentialId = platformId,
            name = "shop",
            gitHubRepoFullName = "acme/shop",
            gitBranch = "main",
            isPrivateRepository = true,
            framework = "node",
            dockerfilePath = "Dockerfile",
            buildPack = "dockerfile",
            role = "server",
        });
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(PlatformErrorCodes.GithubAppNotInstalled, json.RootElement.GetProperty("error").GetProperty("code").GetString());
        Assert.Contains("acme/shop", json.RootElement.GetProperty("error").GetProperty("message").GetString());
        Assert.Equal(0, coolify.ApplicationsCreated);
    }

    /// <summary>The next application creates answer with these uuids, each readable afterwards.</summary>
    private static void ExpectApplications(FakeCoolify coolify, params string[] uuids)
    {
        foreach (var uuid in uuids)
        {
            coolify.ApplicationUuids.Enqueue(uuid);
            coolify.Handler.When(HttpMethod.Get, $"{OperatorUrl}/api/v1/applications/{uuid}")
                .Respond("application/json", $$"""{ "uuid": "{{uuid}}", "name": "shop" }""");
        }
    }

    private static object ShopRequest(Guid platformId) => new
    {
        credentialId = platformId,
        name = "shop",
        gitHubRepoFullName = "acme/shop",
        gitBranch = "main",
        isPrivateRepository = false,
        framework = "node",
        dockerfilePath = "Dockerfile",
        buildPack = "dockerfile",
        coolifyProjectName = "shop",
        role = "server",
    };

    /// <summary>
    /// Plan item 6.2 (D-Q) through the real host: the first app a user creates on DeployAt's servers makes
    /// their own network on the platform server and is created on it, the network is stored on their
    /// connection, and their next app reuses it rather than making another. Before this every user's app
    /// joined the one network Coolify gives a server, where it could reach every other user's database.
    /// </summary>
    [Fact]
    public async Task CreatingAnApp_PlacesItOnTheUsersOwnNetwork_MadeOnceAndStoredOnTheirConnection()
    {
        var coolify = Coolify();
        // The class shares one database, where another test's user already owns app-new.
        ExpectApplications(coolify, $"app-first-{Guid.NewGuid():N}", $"app-second-{Guid.NewGuid():N}");
        await using var app = Host(coolify);
        var (client, userId) = await SignedInUserAsync(app);
        var platformId = await PlatformCredentialIdAsync(client);
        var network = PlatformDestinationService.NetworkNameFor(userId);

        var first = await client.PostAsJsonAsync("/api/credentials/coolify/projects", ShopRequest(platformId));
        Assert.True(first.IsSuccessStatusCode, await first.Content.ReadAsStringAsync());
        var firstBody = Assert.IsType<JsonElement>(coolify.CreatedApplication);
        var second = await client.PostAsJsonAsync("/api/credentials/coolify/projects", ShopRequest(platformId));
        Assert.True(second.IsSuccessStatusCode, await second.Content.ReadAsStringAsync());

        Assert.Equal([network], coolify.DestinationsCreated);
        Assert.Equal($"dest-{network}", firstBody.GetProperty("destination_uuid").GetString());
        Assert.Equal($"dest-{network}", coolify.CreatedApplication!.Value.GetProperty("destination_uuid").GetString());

        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
        Assert.Equal($"dest-{network}", (await db.ProviderCredentials.SingleAsync(c => c.Id == platformId)).PlatformDestinationUuid);
    }

    /// <summary>
    /// A destination belongs to one server. The create asked placement twice, once for the network and
    /// once for the server, so a dedicated server that became ready between the two got an app whose
    /// server_uuid and destination_uuid named different servers (review of 6.2/6.5). One read decides both.
    /// </summary>
    [Fact]
    public async Task CreatingAnApp_NamesTheServerItsNetworkIsOn_EvenWhenPlacementChangesMidCreate()
    {
        var coolify = Coolify();
        ExpectApplications(coolify, $"app-placed-{Guid.NewGuid():N}");
        var placement = new Mock<IPlatformPlacement>();
        placement.SetupSequence(p => p.PlaceAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PlatformPlacement(PlatformServer, false))
            .ReturnsAsync(new PlatformPlacement("server-dedicated", true))
            .ReturnsAsync(new PlatformPlacement("server-dedicated", true));
        await using var app = Host(coolify, placement: placement.Object);
        var (client, userId) = await SignedInUserAsync(app);

        var response = await client.PostAsJsonAsync("/api/credentials/coolify/projects", ShopRequest(await PlatformCredentialIdAsync(client)));

        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var body = Assert.IsType<JsonElement>(coolify.CreatedApplication);
        Assert.Equal(PlatformServer, body.GetProperty("server_uuid").GetString());
        Assert.Equal($"dest-{PlatformDestinationService.NetworkNameFor(userId)}", body.GetProperty("destination_uuid").GetString());
    }

    /// <summary>Two users, two networks: the isolation is per user, not one "platform" network for everyone.</summary>
    [Fact]
    public async Task TwoUsers_CreatingOnDeployAtsServers_AreEachPlacedOnTheirOwnNetwork()
    {
        var coolify = Coolify();
        // Each app is recorded as its creator's; one uuid for both would be refused as another tenant's.
        ExpectApplications(coolify, $"app-alice-{Guid.NewGuid():N}", $"app-bob-{Guid.NewGuid():N}");
        await using var app = Host(coolify);
        var (alice, aliceId) = await SignedInUserAsync(app);
        var (bob, bobId) = await SignedInUserAsync(app);

        var a = await alice.PostAsJsonAsync("/api/credentials/coolify/projects", ShopRequest(await PlatformCredentialIdAsync(alice)));
        Assert.True(a.IsSuccessStatusCode, await a.Content.ReadAsStringAsync());
        var aliceDestination = coolify.CreatedApplication!.Value.GetProperty("destination_uuid").GetString();
        var b = await bob.PostAsJsonAsync("/api/credentials/coolify/projects", ShopRequest(await PlatformCredentialIdAsync(bob)));
        Assert.True(b.IsSuccessStatusCode, await b.Content.ReadAsStringAsync());
        var bobDestination = coolify.CreatedApplication!.Value.GetProperty("destination_uuid").GetString();

        Assert.Equal($"dest-{PlatformDestinationService.NetworkNameFor(aliceId)}", aliceDestination);
        Assert.Equal($"dest-{PlatformDestinationService.NetworkNameFor(bobId)}", bobDestination);
        Assert.NotEqual(aliceDestination, bobDestination);
    }

    /// <summary>
    /// The token reaches every tenant's apps; an id from the request must not. Each of these took an
    /// application id from the caller and used the connection's token on it unchecked.
    /// </summary>
    [Fact]
    public async Task AnotherTenantsApp_CannotBeReadOrBoundOrListed_ThroughTheSharedConnection()
    {
        await using var app = Host(Coolify());
        // The other tenant is real: their app is recorded as theirs, so a check that only asked "was
        // this uuid ever recorded" would let it through.
        await SeedOtherTenantsAppAsync(app, "other-app");
        var (client, userId) = await SignedInUserAsync(app);
        var platformId = await PlatformCredentialIdAsync(client);

        var env = await client.GetAsync($"/api/credentials/{platformId}/projects/other-app/env");
        var envBody = await env.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.NotFound, env.StatusCode);
        Assert.DoesNotContain("someone-elses-secret", envBody);

        var write = await client.PostAsJsonAsync(
            $"/api/credentials/{platformId}/projects/other-app/env", new { key = "PWNED", value = "1" });
        Assert.Equal(HttpStatusCode.NotFound, write.StatusCode);

        var remove = await client.DeleteAsync($"/api/credentials/{platformId}/projects/other-app/env/env-x");
        Assert.Equal(HttpStatusCode.NotFound, remove.StatusCode);

        var composeDomain = await client.PostAsJsonAsync(
            "/api/credentials/coolify/applications/other-app/compose-domain", new { credentialId = platformId, domain = "shop.example.com" });
        Assert.Equal(HttpStatusCode.NotFound, composeDomain.StatusCode);

        var import = await client.PostAsJsonAsync(
            "/api/storage/connections/import", new { credentialId = platformId, providerProjectId = "other-app" });
        Assert.Equal(HttpStatusCode.NotFound, import.StatusCode);
        Assert.DoesNotContain("someone-elses-secret", await import.Content.ReadAsStringAsync());

        var inventory = await client.GetAsync($"/api/credentials/{platformId}/coolify/inventory");
        Assert.Equal(HttpStatusCode.BadRequest, inventory.StatusCode);

        var environments = await client.GetAsync($"/api/credentials/{platformId}/coolify/projects/proj-other/environments");
        Assert.Equal(HttpStatusCode.BadRequest, environments.StatusCode);

        var projects = await client.GetAsync($"/api/credentials/{platformId}/projects");
        Assert.Equal(HttpStatusCode.OK, projects.StatusCode);
        Assert.DoesNotContain("other-app", await projects.Content.ReadAsStringAsync());

        var delete = await client.DeleteAsync($"/api/credentials/coolify/applications/other-app?credentialId={platformId}");
        Assert.Equal(HttpStatusCode.NotFound, delete.StatusCode);

        var projectId = await SeedProjectAsync(app, userId);
        var bind = await client.PutAsJsonAsync($"/api/projects/{projectId}", new
        {
            targets = new[]
            {
                new { providerName = "coolify", credentialId = platformId, providerProjectId = "other-app", config = """{"role":"server"}""" }
            }
        });
        Assert.Equal(HttpStatusCode.NotFound, bind.StatusCode);
    }

    /// <summary>
    /// Review finding 1: the ownership check read the role from the request, and a target named by id
    /// keeps its stored role whatever the request says. "role: database" on the user's own server target
    /// skipped the check and rebound the server to the other tenant's app.
    /// </summary>
    [Fact]
    public async Task RebindingAnExistingTarget_ToAnotherTenantsApp_IsRefused_WhateverRoleTheRequestClaims()
    {
        await using var app = Host(Coolify());
        await SeedOtherTenantsAppAsync(app, "other-app");
        var (client, userId) = await SignedInUserAsync(app);
        var platformId = await PlatformCredentialIdAsync(client);
        await RecordAsync(app, userId, "app-mine");
        var projectId = await SeedProjectAsync(app, userId);
        var targetId = await SeedTargetAsync(app, projectId, platformId, "app-mine", """{"role":"server"}""");

        var bind = await client.PutAsJsonAsync($"/api/projects/{projectId}", new
        {
            targets = new[]
            {
                new { providerName = "coolify", credentialId = platformId, providerProjectId = "other-app", config = """{"role":"database"}""", id = targetId }
            }
        });

        Assert.Equal(HttpStatusCode.NotFound, bind.StatusCode);
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
        var stored = await db.DeployTargets.AsNoTracking().SingleAsync(t => t.Id == targetId);
        Assert.Equal("app-mine", stored.ProviderProjectId);
    }

    /// <summary>
    /// Review finding 2: a database target was skipped by the check, and a database uuid bound through
    /// it is connected to by data-info, wired into the app's settings, and deleted by teardown.
    /// </summary>
    [Fact]
    public async Task CreatingAProject_WithADatabaseTargetOnAnotherTenantsDatabase_IsRefused()
    {
        await using var app = Host(Coolify());
        await SeedOtherTenantsAppAsync(app, "db-other");
        var (client, userId) = await SignedInUserAsync(app);
        var platformId = await PlatformCredentialIdAsync(client);
        await RecordAsync(app, userId, "app-mine");

        var create = await client.PostAsJsonAsync("/api/projects", new
        {
            name = "Shop",
            gitHubRepoFullName = $"acme/shop-{Guid.NewGuid():N}",
            defaultBranch = "main",
            targets = new object[]
            {
                new { providerName = "coolify", credentialId = platformId, providerProjectId = "app-mine", config = """{"role":"server"}""" },
                new { providerName = "coolify", credentialId = platformId, providerProjectId = "db-other", config = """{"role":"database"}""" },
            }
        });

        Assert.Equal(HttpStatusCode.NotFound, create.StatusCode);
    }

    [Fact]
    public async Task BindingTheUsersOwnRecordedApp_IsAccepted()
    {
        await using var app = Host(Coolify());
        var (client, userId) = await SignedInUserAsync(app);
        var platformId = await PlatformCredentialIdAsync(client);
        await RecordAsync(app, userId, "app-mine");
        var projectId = await SeedProjectAsync(app, userId);
        var targetId = await SeedTargetAsync(app, projectId, platformId, "app-before", """{"role":"server"}""");

        var bind = await client.PutAsJsonAsync($"/api/projects/{projectId}", new
        {
            targets = new[]
            {
                new { providerName = "coolify", credentialId = platformId, providerProjectId = "app-mine", config = """{"role":"server"}""", id = targetId }
            }
        });

        Assert.Equal(HttpStatusCode.OK, bind.StatusCode);
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
        Assert.Equal("app-mine", (await db.DeployTargets.AsNoTracking().SingleAsync(t => t.Id == targetId)).ProviderProjectId);
    }

    /// <summary>
    /// Review finding 5: an app DeployAt itself bound to the target (the two-app switch, a worker, a
    /// database) and never recorded made every later Settings save of that target 404. A binding that
    /// does not change is not a new claim and is not re-checked.
    /// </summary>
    [Fact]
    public async Task SavingSettings_OfATargetWhoseAppIsUnchanged_IsAccepted()
    {
        await using var app = Host(Coolify());
        var (client, userId) = await SignedInUserAsync(app);
        var platformId = await PlatformCredentialIdAsync(client);
        var projectId = await SeedProjectAsync(app, userId);
        var targetId = await SeedTargetAsync(app, projectId, platformId, "app-made-by-deployat", """{"role":"server"}""");

        var save = await client.PutAsJsonAsync($"/api/projects/{projectId}", new
        {
            targets = new[]
            {
                new { providerName = "coolify", credentialId = platformId, providerProjectId = "app-made-by-deployat", config = """{"buildCommand":"npm run build"}""", id = targetId }
            }
        });

        Assert.Equal(HttpStatusCode.OK, save.StatusCode);
    }

    /// <summary>
    /// Review finding 4: the platform builds through the operator's GitHub App, which can read every
    /// repository it is installed on. The user has to prove they can read the repository themselves.
    /// </summary>
    [Fact]
    public async Task CreatingAnApp_FromARepositoryTheUserCannotRead_IsRefused_BeforeAnythingIsCreated()
    {
        var coolify = Coolify();
        await using var app = Host(coolify);
        var (client, _) = await SignedInUserAsync(app);
        var platformId = await PlatformCredentialIdAsync(client);

        var response = await client.PostAsJsonAsync("/api/credentials/coolify/projects", new
        {
            credentialId = platformId,
            name = "loot",
            gitHubRepoFullName = "victim/private",
            gitBranch = "main",
            isPrivateRepository = true,
            framework = "node",
            dockerfilePath = "Dockerfile",
            buildPack = "dockerfile",
            coolifyGithubAppUuid = "gh-app-1",
            role = "server",
        });

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(0, coolify.ApplicationsCreated);
    }

    [Fact]
    public async Task CreatingAnApp_InAnotherTenantsCoolifyProject_IsRefused()
    {
        var coolify = Coolify();
        await using var app = Host(coolify);
        var (client, _) = await SignedInUserAsync(app);
        var platformId = await PlatformCredentialIdAsync(client);

        var response = await client.PostAsJsonAsync("/api/credentials/coolify/projects", new
        {
            credentialId = platformId,
            name = "shop",
            gitHubRepoFullName = "acme/shop",
            gitBranch = "main",
            isPrivateRepository = false,
            framework = "node",
            dockerfilePath = "Dockerfile",
            buildPack = "dockerfile",
            coolifyProjectUuid = "proj-other",
            role = "server",
        });

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(0, coolify.ApplicationsCreated);
    }

    /// <summary>
    /// A server uuid that is not on the operator's Coolify used to be offered anyway, under a made-up
    /// entry; every create would then fail at Coolify. Misconfiguration is said, not papered over.
    /// </summary>
    [Fact]
    public async Task TheInfrastructureStep_WhenThePlatformServerIsNotOnTheCoolify_SaysUnavailable()
    {
        await using var app = Host(Coolify(platformServerListed: false));
        var (client, _) = await SignedInUserAsync(app);
        var platformId = await PlatformCredentialIdAsync(client);

        var response = await client.GetAsync($"/api/credentials/{platformId}/coolify/infrastructure?repository=acme/shop");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.DoesNotContain(OperatorUrl, await response.Content.ReadAsStringAsync());
    }

    /// <summary>A partly configured platform fails at boot and says which key, never at first use.</summary>
    [Fact]
    public void APartlyConfiguredPlatform_FailsStartup_NamingTheMissingKey()
    {
        using var app = _factory.WithWebHostBuilder(b =>
        {
            b.UseSetting("Platform:CoolifyUrl", OperatorUrl);
            b.UseSetting("Platform:ServerUuid", PlatformServer);
        });

        var ex = Assert.ThrowsAny<Exception>(() => app.CreateClient());

        Assert.Contains("Platform__CoolifyToken", ex.ToString());
    }

    private static async Task<Guid> PlatformCredentialIdAsync(HttpClient client)
    {
        using var json = await client.GetFromJsonAsync<JsonDocument>("/api/credentials");
        return json!.RootElement.GetProperty("credentials").EnumerateArray()
            .Single(c => c.GetProperty("isPlatform").GetBoolean())
            .GetProperty("id").GetGuid();
    }

    private static async Task<(HttpClient Client, Guid UserId)> SignedInUserAsync(WebApplicationFactory<Program> app)
    {
        var userId = await SeedUserAsync(app);

        string accessToken;
        using (var scope = app.Services.CreateScope())
        {
            accessToken = scope.ServiceProvider.GetRequiredService<IJwtTokenService>()
                .CreateTokenPair(userId, $"user-{userId:N}").AccessToken;
        }

        var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        await WaitForTheStartupWriteCheckAsync(client);
        return (client, userId);
    }

    /// <summary>
    /// The startup write check runs in the background and a request never waits for it, so a test that
    /// reads the offer first waits for the check to have answered, as a user's later visit would.
    /// </summary>
    private static async Task WaitForTheStartupWriteCheckAsync(HttpClient client)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            using var status = await client.GetFromJsonAsync<JsonDocument>("/api/platform");
            if (status!.RootElement.GetProperty("status").GetString() != nameof(PlatformHealth.Unchecked) ||
                DateTime.UtcNow > deadline)
            {
                return;
            }

            await Task.Delay(25);
        }
    }

    private static async Task<Guid> SeedUserAsync(WebApplicationFactory<Program> app)
    {
        var userId = Guid.NewGuid();
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
        var encryption = scope.ServiceProvider.GetRequiredService<DeployAI.Core.Security.IEncryptionService>();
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
        return userId;
    }

    /// <summary>A second tenant on the same Coolify, with <paramref name="uuid"/> recorded as theirs.</summary>
    private static async Task SeedOtherTenantsAppAsync(WebApplicationFactory<Program> app, string uuid)
    {
        var otherTenant = await SeedUserAsync(app);
        await RecordAsync(app, otherTenant, uuid);
    }

    private static async Task RecordAsync(WebApplicationFactory<Program> app, Guid userId, string uuid)
    {
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
        db.PlatformApplications.Add(new PlatformApplication
        {
            Id = Guid.NewGuid(), UserId = userId, ApplicationUuid = uuid, CreatedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();
    }

    private static async Task<Guid> SeedTargetAsync(
        WebApplicationFactory<Program> app, Guid projectId, Guid credentialId, string uuid, string config)
    {
        var targetId = Guid.NewGuid();
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
        db.DeployTargets.Add(new DeployTarget
        {
            Id = targetId,
            ProjectId = projectId,
            ProviderName = ProviderNameValues.Coolify,
            CredentialId = credentialId,
            ProviderProjectId = uuid,
            ConfigJson = config,
            CreatedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();
        return targetId;
    }

    private static async Task<Guid> SeedProjectAsync(WebApplicationFactory<Program> app, Guid userId)
    {
        var projectId = Guid.NewGuid();
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
        db.Projects.Add(new Project
        {
            Id = projectId,
            UserId = userId,
            Name = "Shop",
            GitHubRepoFullName = $"acme/shop-{projectId:N}",
            DefaultBranch = "main",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();
        return projectId;
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
}
