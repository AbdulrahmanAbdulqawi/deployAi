using System.Net;
using System.Text;
using System.Text.Json;
using DeployAI.Api.Controllers;
using DeployAI.Api.Services;
using DeployAI.Api.Services.Detection;
using DeployAI.Core.Detection;
using DeployAI.Core.Providers;
using DeployAI.Core.Security;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Providers.Coolify;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using RichardSzalay.MockHttp;
using static DeployAI.Api.Controllers.CoolifyManagementController;

namespace DeployAI.Tests.Controllers;

/// <summary>
/// Plan item 4.24: the Coolify server and the Coolify GitHub App are asked once per connection and
/// reused, and a GitHub App is taken without asking when it is the only one that can read the
/// repository. Asserted at the boundaries: the infrastructure answer the wizard reads, the Coolify
/// requests faked with MockHttp, and the connection row in the database.
/// </summary>
/// <remarks>
/// On 2026-12-10 an instance with two servers showed the wizard a blank Server select, and the API
/// refused (<c>coolify_server_ambiguous</c>) only after Create was clicked. Every new app on that
/// instance would have asked the same question again, with the same answer.
/// </remarks>
public class CoolifyRememberedChoicesTests
{
    private const string InstanceUrl = "https://coolify.example.com";
    private const string Api = InstanceUrl + "/api/v1";

    private sealed class PassthroughEncryption : IEncryptionService
    {
        public byte[] Encrypt(string plainText) => Encoding.UTF8.GetBytes(plainText);
        public string Decrypt(byte[] cipherText) => Encoding.UTF8.GetString(cipherText);
    }

    private sealed class Harness
    {
        public required CoolifyManagementController Controller { get; init; }
        public required MockHttpMessageHandler Coolify { get; init; }
        public required DeployAIDbContext Db { get; init; }
        public required Guid CredentialId { get; init; }
    }

    private static Harness CreateHarness(
        string servers = """[{ "uuid": "server-1", "name": "localhost" }, { "uuid": "server-2", "name": "hetzner-hel1" }]""",
        string githubApps = """[{ "id": 1, "uuid": "gh-app-1", "name": "Personal" }, { "id": 2, "uuid": "gh-app-2", "name": "Work org" }]""")
    {
        var encryption = new PassthroughEncryption();
        var db = new DeployAIDbContext(new DbContextOptionsBuilder<DeployAIDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options);
        var userId = Guid.NewGuid();
        var credentialId = Guid.NewGuid();
        db.Users.Add(new User
        {
            Id = userId,
            GitHubId = 1,
            GitHubLogin = "tester",
            GitHubTokenEncrypted = encryption.Encrypt("gh-token"),
            CreatedAt = DateTimeOffset.UtcNow,
        });
        db.ProviderCredentials.Add(new ProviderCredential
        {
            Id = credentialId,
            UserId = userId,
            ProviderName = "coolify",
            Kind = CredentialKind.Deployment,
            Label = "Default",
            TokenEncrypted = encryption.Encrypt(CoolifyCredentialStorage.Serialize(InstanceUrl, "coolify-token")),
            CreatedAt = DateTimeOffset.UtcNow,
        });
        db.SaveChanges();

        var coolify = new MockHttpMessageHandler();
        coolify.When(HttpMethod.Get, $"{Api}/projects")
            .Respond("application/json", """[{ "uuid": "proj-1", "name": "Main" }]""");
        coolify.When(HttpMethod.Get, $"{Api}/servers").Respond("application/json", servers);
        coolify.When(HttpMethod.Get, $"{Api}/github-apps").Respond("application/json", githubApps);
        coolify.When(HttpMethod.Get, $"{Api}/projects/proj-1/environments")
            .Respond("application/json", """[{ "uuid": "env-1", "name": "production" }]""");
        coolify.When(HttpMethod.Get, $"{Api}/projects/proj-1")
            .Respond("application/json", """{ "uuid": "proj-1", "name": "Main", "environments": [{ "uuid": "env-1", "name": "production" }] }""");
        coolify.When(HttpMethod.Get, $"{Api}/applications").Respond("application/json", "[]");
        coolify.When(HttpMethod.Post, $"{Api}/applications/private-github-app")
            .Respond(HttpStatusCode.Created, "application/json", """{ "uuid": "app-new" }""");
        coolify.When(HttpMethod.Get, $"{Api}/applications/app-new")
            .Respond("application/json", """{ "uuid": "app-new", "name": "shop" }""");

        var currentUser = new Mock<ICurrentUserService>();
        currentUser.SetupGet(c => c.UserId).Returns(userId);

        var detection = new Mock<IDetectionService>();
        detection
            .Setup(d => d.DetectRepositoryAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProjectDetection(null, null, "not in this test"));

        var controller = new CoolifyManagementController(
            db,
            currentUser.Object,
            new CoolifyProvider(coolify.ToHttpClient()),
            encryption,
            new Mock<IServerDockerfileProvisioner>().Object,
            detection.Object,
            new DeployAI.Tests.Services.DecryptingCredentialTokens(encryption),
            Mock.Of<DeployAI.Api.Services.Platform.IPlatformConnectionService>(),
            NullLogger<CoolifyManagementController>.Instance);

        return new Harness { Controller = controller, Coolify = coolify, Db = db, CredentialId = credentialId };
    }

    private static CreateCoolifyProjectRequest Create(Guid credentialId, string? server, string? githubApp) =>
        new(
            credentialId,
            "shop",
            "acme/shop",
            "main",
            IsPrivateRepository: true,
            Framework: "node",
            RootDirectory: null,
            OutputDirectory: null,
            BuildCommand: null,
            InstallCommand: null,
            DockerfilePath: null,
            ServiceDirectory: null,
            StartCommand: null,
            CoolifyProjectUuid: "proj-1",
            CoolifyServerUuid: server,
            CoolifyEnvironmentName: "production",
            CoolifyGithubAppUuid: githubApp,
            BuildPack: "nixpacks",
            Role: "server");

    private static async Task<JsonElement> InfrastructureAsync(Harness harness, string? repository = "acme/shop")
    {
        var result = await harness.Controller.ListInfrastructure(harness.CredentialId, repository, CancellationToken.None);
        var ok = Assert.IsType<OkObjectResult>(result);
        return JsonSerializer.SerializeToElement(ok.Value);
    }

    private static string? Field(JsonElement body, string name) =>
        body.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static void RepositoriesOf(Harness harness, int githubAppId, params string[] fullNames) =>
        harness.Coolify.When(HttpMethod.Get, $"{Api}/github-apps/{githubAppId}/repositories")
            .Respond("application/json", JsonSerializer.Serialize(new
            {
                repositories = fullNames.Select(name => new { full_name = name }),
            }));

    [Fact]
    public async Task TwoServers_NoneChosenBefore_LeavesTheServerToAsk()
    {
        var harness = CreateHarness();

        var body = await InfrastructureAsync(harness);

        Assert.Null(Field(body, "defaultServerId"));
    }

    [Fact]
    public async Task OneServer_IsTheDefaultWithoutAsking()
    {
        var harness = CreateHarness(servers: """[{ "uuid": "server-1", "name": "localhost" }]""");

        var body = await InfrastructureAsync(harness);

        Assert.Equal("server-1", Field(body, "defaultServerId"));
    }

    [Fact]
    public async Task TheServerAndGitHubAppChosenForOneApp_AreTheDefaultsForTheNext()
    {
        var harness = CreateHarness();
        RepositoriesOf(harness, 1, "acme/shop");
        RepositoriesOf(harness, 2, "acme/shop");

        await harness.Controller.CreateCoolifyProject(Create(harness.CredentialId, "server-2", "gh-app-2"), CancellationToken.None);
        var body = await InfrastructureAsync(harness);

        Assert.Equal("server-2", Field(body, "defaultServerId"));
        Assert.Equal("gh-app-2", Field(body, "defaultGithubAppId"));
    }

    [Fact]
    public async Task ARememberedServerCoolifyNoLongerLists_IsNotOffered()
    {
        var harness = CreateHarness();
        await harness.Controller.CreateCoolifyProject(Create(harness.CredentialId, "server-gone", "gh-app-1"), CancellationToken.None);

        var body = await InfrastructureAsync(harness);

        Assert.Null(Field(body, "defaultServerId"));
    }

    [Fact]
    public async Task OnlyOneGitHubAppCanReadTheRepository_ItIsChosen()
    {
        var harness = CreateHarness();
        RepositoriesOf(harness, 1, "someone/else");
        RepositoriesOf(harness, 2, "acme/other", "acme/shop");

        var body = await InfrastructureAsync(harness);

        Assert.Equal("gh-app-2", Field(body, "defaultGithubAppId"));
    }

    [Fact]
    public async Task ARememberedGitHubAppThatCannotReadTheRepository_GivesWayToTheOneThatCan()
    {
        var harness = CreateHarness();
        await harness.Controller.CreateCoolifyProject(Create(harness.CredentialId, "server-1", "gh-app-1"), CancellationToken.None);
        RepositoriesOf(harness, 1, "someone/else");
        RepositoriesOf(harness, 2, "acme/shop");

        var body = await InfrastructureAsync(harness);

        Assert.Equal("gh-app-2", Field(body, "defaultGithubAppId"));
    }

    // "Could not look" is not "only one can": an unreadable repository list picks nothing.
    [Fact]
    public async Task RepositoryListsCoolifyCannotAnswer_ChooseNoGitHubApp()
    {
        var harness = CreateHarness();
        harness.Coolify.When(HttpMethod.Get, $"{Api}/github-apps/1/repositories").Respond(HttpStatusCode.InternalServerError);
        RepositoriesOf(harness, 2, "acme/shop");

        var body = await InfrastructureAsync(harness);

        Assert.Null(Field(body, "defaultGithubAppId"));
    }

    // 2026-12-11, live: a connection whose only app was created before 4.24 had nothing remembered,
    // so the wizard asked for the server again although every app on it ran on one.
    [Fact]
    public async Task NothingRemembered_TheServerTheConnectionsAppsAlreadyRunOn_IsTheDefault()
    {
        var harness = CreateHarness();
        AddExistingApp(harness, "server-2");

        var body = await InfrastructureAsync(harness);

        Assert.Equal("server-2", Field(body, "defaultServerId"));
    }

    [Fact]
    public async Task NothingRemembered_AppsOnTwoServers_LeaveTheServerToAsk()
    {
        var harness = CreateHarness();
        AddExistingApp(harness, "server-1");
        AddExistingApp(harness, "server-2");

        var body = await InfrastructureAsync(harness);

        Assert.Null(Field(body, "defaultServerId"));
    }

    [Fact]
    public async Task ARemovedApp_DoesNotChooseTheServer()
    {
        var harness = CreateHarness();
        AddExistingApp(harness, "server-2", removed: true);

        var body = await InfrastructureAsync(harness);

        Assert.Null(Field(body, "defaultServerId"));
    }

    // 2026-12-11, live: Coolify's built-in "Public GitHub" entry (id 0) answers 500 for its
    // repositories, and that one refusal hid the only private app that could read the repository.
    // The public entry has no installation, so it can never read a private repository.
    [Fact]
    public async Task CoolifysPublicGitHubEntry_DoesNotHideTheOneAppThatCanRead()
    {
        var harness = CreateHarness(githubApps: """
            [{ "id": 0, "uuid": "public-gh", "name": "Public GitHub", "is_public": true },
             { "id": 2, "uuid": "gh-app-2", "name": "Work org", "is_public": false }]
            """);
        harness.Coolify.When(HttpMethod.Get, $"{Api}/github-apps/0/repositories").Respond(HttpStatusCode.InternalServerError);
        RepositoriesOf(harness, 2, "acme/shop");

        var body = await InfrastructureAsync(harness);

        Assert.Equal("gh-app-2", Field(body, "defaultGithubAppId"));
    }

    private static void AddExistingApp(Harness harness, string serverUuid, bool removed = false)
    {
        var credential = harness.Db.ProviderCredentials.Single();
        var project = new Project
        {
            Id = Guid.NewGuid(),
            UserId = credential.UserId,
            Name = "existing",
            GitHubRepoFullName = "acme/existing",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        };
        harness.Db.Projects.Add(project);
        harness.Db.DeployTargets.Add(new DeployTarget
        {
            Id = Guid.NewGuid(),
            ProjectId = project.Id,
            ProviderName = "coolify",
            CredentialId = credential.Id,
            ProviderProjectId = "app-" + Guid.NewGuid().ToString("N")[..6],
            CreatedAt = DateTimeOffset.UtcNow,
            CoolifyServerUuid = serverUuid,
            RemovedAt = removed ? DateTimeOffset.UtcNow : null,
        });
        harness.Db.SaveChanges();
    }

    [Fact]
    public async Task TheChoiceIsKeptOnTheConnection()
    {
        var harness = CreateHarness();

        await harness.Controller.CreateCoolifyProject(Create(harness.CredentialId, "server-2", "gh-app-1"), CancellationToken.None);

        var stored = JsonSerializer.SerializeToElement(await harness.Db.ProviderCredentials.AsNoTracking().SingleAsync());
        Assert.Equal("server-2", Field(stored, "RememberedServerUuid"));
        Assert.Equal("gh-app-1", Field(stored, "RememberedGithubAppUuid"));
    }
}
