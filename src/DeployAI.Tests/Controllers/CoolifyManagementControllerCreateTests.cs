using DeployAI.Core.Deployments.Generation;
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
using DeployAI.Tests.Detection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using RichardSzalay.MockHttp;
using static DeployAI.Api.Controllers.CoolifyManagementController;

namespace DeployAI.Tests.Controllers;

/// <summary>
/// Creating a Coolify application from the wizard (plan item 1.27): the build pack, base directory,
/// Dockerfile and port come from the unit detection finds, the same answers every deploy's config sync
/// uses, with the wizard's request as the fallback when detection cannot answer.
/// </summary>
/// <remarks>
/// Creation was the one place those four were still decided from the wizard's request alone (D9). A
/// repository whose own Dockerfile sat at <c>apps/api/Dockerfile</c> and COPYed <c>packages/shared</c>
/// was created with <c>base_directory</c> <c>/apps/api</c> and the Nixpacks pack the wizard derived
/// for want of a Dockerfile path, so its first build could not succeed; only the sync before a later
/// deploy would have corrected it. Asserted at the Coolify boundary: the body of the create request.
/// </remarks>
public class CoolifyManagementControllerCreateTests
{
    private const string InstanceUrl = "https://coolify.example.com";
    private const string GitHubToken = "gh-token";
    private const string Sha = SnapshotFixture.DefaultSha;

    private static readonly Evidence Fact = new("apps/api/Dockerfile", "COPY packages/shared", "test", EvidenceTiers.OwnManifest);

    private sealed class PassthroughEncryption : IEncryptionService
    {
        public byte[] Encrypt(string plainText) => Encoding.UTF8.GetBytes(plainText);
        public string Decrypt(byte[] cipherText) => Encoding.UTF8.GetString(cipherText);
    }

    private sealed class Harness
    {
        public required CoolifyManagementController Controller { get; init; }
        public required Mock<IDetectionService> Detection { get; init; }
        public required Mock<IServerDockerfileProvisioner> Provisioner { get; init; }
        public required Guid CredentialId { get; init; }
        public required Func<JsonElement> Body { get; init; }
    }

    private static Harness CreateHarness(ProjectDetection? detection = null)
    {
        var encryption = new PassthroughEncryption();
        var db = new DeployAIDbContext(new DbContextOptionsBuilder<DeployAIDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);
        var userId = Guid.NewGuid();
        var credentialId = Guid.NewGuid();
        db.Users.Add(new User
        {
            Id = userId,
            GitHubId = 1,
            GitHubLogin = "tester",
            GitHubTokenEncrypted = encryption.Encrypt(GitHubToken),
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

        string? body = null;
        var coolify = new MockHttpMessageHandler();
        coolify.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/projects")
            .Respond("application/json", """[{ "uuid": "proj-1", "name": "Main" }]""");
        coolify.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/servers")
            .Respond("application/json", """[{ "uuid": "server-1", "name": "localhost" }]""");
        coolify.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/projects/proj-1/environments")
            .Respond("application/json", """[{ "uuid": "env-1", "name": "production" }]""");
        coolify.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/projects/proj-1")
            .Respond("application/json", """{ "uuid": "proj-1", "name": "Main", "environments": [{ "uuid": "env-1", "name": "production" }] }""");
        coolify.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/applications")
            .Respond("application/json", "[]");
        coolify.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/github-apps")
            .Respond("application/json", """[{ "uuid": "gh-app-1", "name": "Deploy" }]""");
        coolify.When(HttpMethod.Post, $"{InstanceUrl}/api/v1/applications/private-github-app")
            .Respond(async request =>
            {
                body = await request.Content!.ReadAsStringAsync();
                return new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent("""{ "uuid": "app-new" }""", Encoding.UTF8, "application/json"),
                };
            });
        coolify.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/applications/app-new")
            .Respond("application/json", """{ "uuid": "app-new", "name": "shop" }""");

        var currentUser = new Mock<ICurrentUserService>();
        currentUser.SetupGet(c => c.UserId).Returns(userId);

        var detectionService = new Mock<IDetectionService>(MockBehavior.Strict);
        detectionService
            .Setup(d => d.DetectRepositoryAsync(GitHubToken, "acme", "shop", "main", It.IsAny<CancellationToken>()))
            .ReturnsAsync(detection ?? new ProjectDetection(null, null, "Could not read the repository at main: not in this test."));

        var provisioner = new Mock<IServerDockerfileProvisioner>();

        var controller = new CoolifyManagementController(
            db,
            currentUser.Object,
            new CoolifyProvider(coolify.ToHttpClient()),
            encryption,
            provisioner.Object,
            detectionService.Object,
            new DeployAI.Tests.Services.DecryptingCredentialTokens(encryption),
            Mock.Of<DeployAI.Api.Services.Platform.IPlatformConnectionService>(),
            NullLogger<CoolifyManagementController>.Instance);

        return new Harness
        {
            Controller = controller,
            Detection = detectionService,
            Provisioner = provisioner,
            CredentialId = credentialId,
            Body = () => JsonDocument.Parse(body ?? throw new InvalidOperationException("No application was created.")).RootElement,
        };
    }

    private static CreateCoolifyProjectRequest Request(
        Guid credentialId,
        string? framework = "node",
        string? rootDirectory = "apps/api",
        string? outputDirectory = null,
        string? buildCommand = null,
        string? installCommand = null,
        string? dockerfilePath = null,
        string? serviceDirectory = null,
        string? startCommand = null,
        string? buildPack = "nixpacks",
        string? composeFileLocation = null,
        string? role = null) =>
        new(
            credentialId,
            "shop",
            "acme/shop",
            "main",
            IsPrivateRepository: true,
            framework,
            rootDirectory,
            outputDirectory,
            buildCommand,
            installCommand,
            dockerfilePath,
            serviceDirectory,
            startCommand,
            CoolifyProjectUuid: "proj-1",
            CoolifyServerUuid: "server-1",
            CoolifyEnvironmentName: "production",
            CoolifyGithubAppUuid: "gh-app-1",
            BuildPack: buildPack,
            ComposeFileLocation: composeFileLocation,
            Role: role);

    private static DetectedValue<T> Detected<T>(T value, double confidence = 0.95) =>
        DetectedValue<T>.Detected(value, confidence, Fact);

    private static DeployableUnit Unit(
        Builder builder,
        string appRoot,
        UnitRole role = UnitRole.Server,
        string? manifestPath = null,
        DetectedValue<string>? context = null,
        DetectedValue<string>? dockerfile = null,
        DetectedValue<string>? output = null,
        DetectedValue<string>? install = null,
        DetectedValue<string>? build = null,
        DetectedValue<string>? start = null,
        DetectedValue<int>? port = null) =>
        new(
            appRoot,
            role,
            Detected("node"),
            DetectedValue<string>.Defaulted("20", "current LTS"),
            new DetectedBuild(
                Detected(builder),
                context ?? Detected(appRoot),
                Detected(appRoot),
                install ?? DetectedValue<string>.NotApplicable("not in this test"),
                build ?? DetectedValue<string>.NotApplicable("not in this test"),
                output ?? DetectedValue<string>.NotApplicable("not in this test"),
                dockerfile ?? DetectedValue<string>.NotApplicable("not in this test")),
            new DetectedRun(
                start ?? DetectedValue<string>.NotApplicable("not in this test"),
                port ?? DetectedValue<int>.NotApplicable("not in this test"),
                DetectedValue<string>.Defaulted("/", "site root")),
            0.9,
            manifestPath ?? RepositoryPath.Combine(appRoot, "package.json"));

    private static ProjectDetection Found(params DeployableUnit[] units)
    {
        var snapshot = SnapshotFixture.Repo("acme/shop").At(Sha).File("README.md", "shop").Build();
        var result = new DetectionResult(
            Sha,
            PipelineVersion: 1,
            Workspaces: [],
            Units: [],
            Deployables: units,
            Ambiguities: [],
            OverridesApplied: [],
            IsInconclusive: false,
            InconclusiveReasons: []);
        return new ProjectDetection(snapshot, result, null, result);
    }

    private static CreationDetection DetectionOf(IActionResult result)
    {
        var ok = Assert.IsType<OkObjectResult>(result);
        Assert.NotNull(ok.Value!.GetType().GetProperty("project")!.GetValue(ok.Value));
        return Assert.IsType<CreationDetection>(ok.Value.GetType().GetProperty("detection")!.GetValue(ok.Value));
    }

    private static string? Field(JsonElement body, string name) =>
        body.TryGetProperty(name, out var value) ? value.ToString() : null;

    [Fact]
    public async Task AUsersDockerfileThatNeedsTheRepositoryRoot_IsCreatedBuildingFromTheRoot()
    {
        var harness = CreateHarness(Found(Unit(
            Builder.UserDockerfile,
            "apps/api",
            context: Detected(RepositoryPath.Root),
            dockerfile: Detected("apps/api/Dockerfile"),
            port: Detected(5000))));

        var result = await harness.Controller.CreateCoolifyProject(
            Request(harness.CredentialId, role: "server"), CancellationToken.None);

        var body = harness.Body();
        Assert.Equal("dockerfile", Field(body, "build_pack"));
        Assert.Equal("/", Field(body, "base_directory"));
        Assert.Equal("/apps/api/Dockerfile", Field(body, "dockerfile_location"));
        Assert.Equal("5000", Field(body, "ports_exposes"));

        var detection = DetectionOf(result);
        Assert.Equal("apps/api", detection.UnitPath);
        Assert.Equal(Builder.UserDockerfile, detection.Builder);
        Assert.Null(detection.Reason);
    }

    [Fact]
    public async Task ADotnetUnit_GetsItsDockerfileFromTheUnit_NotFromTheConfiguredFolders()
    {
        var unit = Unit(
            Builder.OwnedDockerfile,
            "src/Api",
            manifestPath: "src/Api/Api.csproj",
            context: Detected(RepositoryPath.Root));
        var harness = CreateHarness(Found(unit));
        harness.Provisioner
            .Setup(p => p.EnsureDockerfileForUnitAsync(
                GitHubToken, "acme", "shop", "main", unit, It.IsAny<RepositorySnapshot>(),
                It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>(), It.IsAny<string?>(), It.IsAny<IReadOnlyCollection<string>?>(), It.IsAny<IReadOnlyList<DockerfileProcessStages.ProcessStage>?>()))
            .ReturnsAsync(new ServerDockerfileResult("/", "/src/Api/Dockerfile", 8080, DockerfileProvisionOutcome.Created));

        var result = await harness.Controller.CreateCoolifyProject(
            Request(harness.CredentialId, framework: "dotnet", rootDirectory: "src/Api"), CancellationToken.None);

        var body = harness.Body();
        Assert.Equal("dockerfile", Field(body, "build_pack"));
        Assert.Equal("/", Field(body, "base_directory"));
        Assert.Equal("/src/Api/Dockerfile", Field(body, "dockerfile_location"));
        Assert.Equal("8080", Field(body, "ports_exposes"));
        Assert.Equal("src/Api", DetectionOf(result).UnitPath);
    }

    // Plan item 1.41: when creation detection declines, no Dockerfile is generated. The configured
    // folders used to be the fallback, through the layout resolver's one-level descent (the generator
    // that took them is gone from IServerDockerfileProvisioner); now the app is created with the
    // request's own build settings and the response's detection block says why.

    [Fact]
    public async Task ADotnetUnitTheProvisionerDeclines_CommitsNoDockerfile_AndCreatesWhatWasAsked()
    {
        var unit = Unit(
            Builder.OwnedDockerfile,
            "src/Api",
            manifestPath: "src/Api/Api.csproj",
            context: Detected(RepositoryPath.Root));
        var harness = CreateHarness(Found(unit));
        harness.Provisioner
            .Setup(p => p.EnsureDockerfileForUnitAsync(
                GitHubToken, "acme", "shop", "main", unit, It.IsAny<RepositorySnapshot>(),
                It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>(), It.IsAny<string?>(), It.IsAny<IReadOnlyCollection<string>?>(), It.IsAny<IReadOnlyList<DockerfileProcessStages.ProcessStage>?>()))
            .Callback((string _, string _, string _, string _, DeployableUnit _, RepositorySnapshot _, CancellationToken _, Action<string>? declined, string? _, IReadOnlyCollection<string>? _, IReadOnlyList<DockerfileProcessStages.ProcessStage>? _) =>
                declined?.Invoke("the project file could not be read"))
            .ReturnsAsync((ServerDockerfileResult?)null);

        var result = await harness.Controller.CreateCoolifyProject(
            Request(harness.CredentialId, framework: "dotnet", rootDirectory: "src/Api"), CancellationToken.None);

        var body = harness.Body();
        Assert.NotEqual("dockerfile", Field(body, "build_pack"));
        Assert.Equal("/src/Api", Field(body, "base_directory"));
        Assert.Null(Field(body, "dockerfile_location"));

        var detection = DetectionOf(result);
        Assert.Null(detection.UnitPath);
        Assert.Null(detection.Builder);
        Assert.Contains("the project file could not be read", detection.Reason);
    }

    [Fact]
    public async Task DetectionUnavailable_CreatesExactlyWhatTheWizardAskedFor()
    {
        var harness = CreateHarness();

        var result = await harness.Controller.CreateCoolifyProject(
            Request(
                harness.CredentialId,
                framework: "vite",
                rootDirectory: "web",
                outputDirectory: "dist",
                installCommand: "npm ci",
                buildPack: "static"),
            CancellationToken.None);

        var body = harness.Body();
        var keys = body.EnumerateObject().Select(p => p.Name).OrderBy(k => k, StringComparer.Ordinal).ToArray();
        Assert.Equal(
            new[]
            {
                "autogenerate_domain", "base_directory", "build_pack", "environment_name", "environment_uuid",
                "git_branch", "git_repository", "github_app_uuid", "install_command", "instant_deploy",
                "is_auto_deploy_enabled", "is_static", "name", "ports_exposes", "project_uuid",
                "publish_directory", "server_uuid",
            },
            keys);
        Assert.Equal("static", Field(body, "build_pack"));
        Assert.Equal("/web", Field(body, "base_directory"));
        Assert.Equal("/dist", Field(body, "publish_directory"));
        Assert.Equal("80", Field(body, "ports_exposes"));
        Assert.Equal("npm ci", Field(body, "install_command"));

        var detection = DetectionOf(result);
        Assert.Null(detection.UnitPath);
        Assert.Equal("Could not read the repository at main: not in this test.", detection.Reason);
    }

    [Fact]
    public async Task DetectionUnavailable_ADotnetServerCommitsNoDockerfile_AndSaysWhy()
    {
        var harness = CreateHarness();

        var result = await harness.Controller.CreateCoolifyProject(
            Request(harness.CredentialId, framework: "dotnet", rootDirectory: "src/Api"), CancellationToken.None);

        harness.Provisioner.Verify(p => p.EnsureDockerfileForUnitAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DeployableUnit>(),
            It.IsAny<RepositorySnapshot>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>(), It.IsAny<string?>(), It.IsAny<IReadOnlyCollection<string>?>(), It.IsAny<IReadOnlyList<DockerfileProcessStages.ProcessStage>?>()), Times.Never);

        var body = harness.Body();
        Assert.NotEqual("dockerfile", Field(body, "build_pack"));
        Assert.Equal("/src/Api", Field(body, "base_directory"));
        Assert.Null(Field(body, "dockerfile_location"));
        Assert.Equal("Could not read the repository at main: not in this test.", DetectionOf(result).Reason);
    }

    [Fact]
    public async Task AStaticUnit_IsCreatedAtItsOwnFolder_WithItsOutput()
    {
        var harness = CreateHarness(Found(Unit(
            Builder.Static,
            "apps/site",
            role: UnitRole.Website,
            output: Detected("apps/site/dist"))));

        var result = await harness.Controller.CreateCoolifyProject(
            Request(harness.CredentialId, framework: "vite", rootDirectory: null, buildPack: null), CancellationToken.None);

        var body = harness.Body();
        Assert.Equal("static", Field(body, "build_pack"));
        Assert.Equal("/apps/site", Field(body, "base_directory"));
        Assert.Equal("/dist", Field(body, "publish_directory"));
        Assert.Equal(Builder.Static, DetectionOf(result).Builder);
    }

    // 2026-12-15, the notes test app: a Vite site was created on the static pack and port 80, and its
    // first deploy moved it onto DeployAt's Dockerfile on 3000. Coolify had saved its proxy labels at
    // creation, so the proxy kept sending visitors to 80 and the live site answered 502. A site whose
    // build inlines its settings is going to run on that Dockerfile, so it is created on its port.
    [Fact]
    public async Task ASiteThatInlinesItsSettings_IsCreatedOnThePortItWillRunOn()
    {
        var harness = CreateHarness(Found(Unit(
            Builder.Static,
            "web",
            role: UnitRole.Website,
            output: Detected("web/dist"))));

        await harness.Controller.CreateCoolifyProject(
            Request(harness.CredentialId, framework: "vite", rootDirectory: null, buildPack: "static"), CancellationToken.None);

        Assert.Equal("3000", Field(harness.Body(), "ports_exposes"));
    }

    [Fact]
    public async Task APlainStaticSite_KeepsPort80()
    {
        var harness = CreateHarness(Found(Unit(
            Builder.Static,
            "site",
            role: UnitRole.Website,
            output: Detected("site"))));

        await harness.Controller.CreateCoolifyProject(
            Request(harness.CredentialId, framework: null, rootDirectory: null, buildPack: "static"), CancellationToken.None);

        Assert.Equal("80", Field(harness.Body(), "ports_exposes"));
    }

    [Fact]
    public async Task TheWizardsExplicitBuildPack_StillWinsAtCreation()
    {
        var harness = CreateHarness(Found(Unit(
            Builder.Static,
            "apps/site",
            role: UnitRole.Website,
            output: Detected("apps/site/dist"))));

        await harness.Controller.CreateCoolifyProject(
            Request(harness.CredentialId, framework: "vite", rootDirectory: null, buildPack: "nixpacks"), CancellationToken.None);

        var body = harness.Body();
        Assert.Equal("nixpacks", Field(body, "build_pack"));
        Assert.Equal("/apps/site", Field(body, "base_directory"));
        Assert.Null(Field(body, "publish_directory"));
    }

    [Fact]
    public async Task ANixpacksUnit_FillsOnlyTheCommandsTheWizardLeftBlank()
    {
        var harness = CreateHarness(Found(Unit(
            Builder.Nixpacks,
            "apps/api",
            install: Detected("npm ci"),
            build: Detected("npm run build"),
            start: Detected("node dist/server.js"))));

        await harness.Controller.CreateCoolifyProject(
            Request(harness.CredentialId, rootDirectory: "apps/api", buildCommand: "pnpm build", role: "server"),
            CancellationToken.None);

        var body = harness.Body();
        Assert.Equal("nixpacks", Field(body, "build_pack"));
        Assert.Equal("/apps/api", Field(body, "base_directory"));
        Assert.Equal("pnpm build", Field(body, "build_command"));
        Assert.Equal("npm ci", Field(body, "install_command"));
        Assert.Equal("node dist/server.js", Field(body, "start_command"));
    }

    [Theory]
    // The wizard sends a server's folder as serviceDirectory even when it is the repository root (""),
    // and sends no role. Treating "" as "no service folder" bound a root Node server to the only website
    // unit in the repository, and created it at /client.
    [InlineData("", null)]
    // A server whose folder profile carried no serviceDirectory still sends its start command, which
    // the wizard sends for a server only.
    [InlineData(null, "node server.js")]
    public async Task ARootNodeServerBesideAWebsite_IsCreatedAsTheServer_NotAsTheWebsite(
        string? serviceDirectory, string? startCommand)
    {
        var harness = CreateHarness(Found(
            Unit(Builder.Nixpacks, RepositoryPath.Root, start: Detected("node server.js")),
            Unit(Builder.Static, "client", role: UnitRole.Website, output: Detected("client/dist"))));

        var result = await harness.Controller.CreateCoolifyProject(
            Request(
                harness.CredentialId,
                framework: "node",
                rootDirectory: "",
                serviceDirectory: serviceDirectory,
                startCommand: startCommand,
                buildPack: "nixpacks"),
            CancellationToken.None);

        var body = harness.Body();
        Assert.Equal("/", Field(body, "base_directory"));
        Assert.Equal("nixpacks", Field(body, "build_pack"));
        Assert.Null(Field(body, "publish_directory"));
        Assert.Equal("node server.js", Field(body, "start_command"));
        Assert.Equal(string.Empty, DetectionOf(result).UnitPath);
    }

    [Fact]
    public async Task ADetectionThatThrows_FallsBack_WithoutHandingTheExceptionTextToTheClient()
    {
        var harness = CreateHarness();
        harness.Detection
            .Setup(d => d.DetectRepositoryAsync(GitHubToken, "acme", "shop", "main", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("connection to 10.0.0.5 refused"));

        var result = await harness.Controller.CreateCoolifyProject(
            Request(harness.CredentialId, role: "server"), CancellationToken.None);

        Assert.Equal("/apps/api", Field(harness.Body(), "base_directory"));
        var detection = DetectionOf(result);
        Assert.Null(detection.UnitPath);
        Assert.NotNull(detection.Reason);
        Assert.DoesNotContain("10.0.0.5", detection.Reason);
    }

    [Fact]
    public async Task AComposeRequest_NeverDetects()
    {
        var harness = CreateHarness();

        var result = await harness.Controller.CreateCoolifyProject(
            Request(harness.CredentialId, buildPack: null, composeFileLocation: "docker-compose.coolify.yml"),
            CancellationToken.None);

        harness.Detection.Verify(
            d => d.DetectRepositoryAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
        Assert.Equal("dockercompose", Field(harness.Body(), "build_pack"));
        Assert.Null(DetectionOf(result).UnitPath);
    }
}
