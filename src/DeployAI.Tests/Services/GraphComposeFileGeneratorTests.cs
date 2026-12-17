using DeployAI.Api.Services;
using DeployAI.Api.Services.Detection;
using DeployAI.Api.Services.DeploymentTemplates;
using DeployAI.Core.Deployments;
using DeployAI.Core.Detection;
using DeployAI.Core.Exceptions;
using DeployAI.Infrastructure.Adapters;
using DeployAI.Infrastructure.Detection;
using DeployAI.Infrastructure.GitHub;
using DeployAI.Tests.Detection;
using Moq;

namespace DeployAI.Tests.Services;

/// <summary>
/// The generator that replaces the Angular-plus-.NET compose templates with the graph.
///
/// What it writes is proved against the existing gate in <c>ComposeGeneratorParityTests</c>; what
/// is checked here is the part that only exists in production — reading a real repository, and
/// refusing clearly rather than writing a deployment that cannot work. Both refusals it makes are
/// for cases that would otherwise deploy green: a build context nobody could read produces
/// services with no Dockerfile, and a pair the shape does not fit produces a compose file with no
/// ingress at all.
/// </summary>
public class GraphComposeFileGeneratorTests
{
    private const string Token = "gh-token";

    private static readonly DeploymentPlanPart[] Parts =
    [
        new("website", "coolify", RootDirectory: "client", Framework: "angular"),
        new("server", "coolify", RootDirectory: "server", Framework: "dotnet")
    ];

    private static readonly MissingDeploymentFile[] Missing =
    [
        new("docker-compose.coolify.yml", "required", DeploymentFileSeverity.Blocking),
        new("client/Dockerfile", "required", DeploymentFileSeverity.Blocking),
        new("client/nginx.conf", "required", DeploymentFileSeverity.Blocking),
        new("server/Dockerfile", "required", DeploymentFileSeverity.Blocking)
    ];

    private static GraphComposeFileGenerator Generator(
        Mock<IGitHubService> gitHub,
        IDetectionService? detection = null)
    {
        var resolver = new DeploymentTemplateResolver(new DeploymentTemplateCatalog());
        return new GraphComposeFileGenerator(
            new FrameworkAdapterFactory(
                [new AngularAdapter(), new ViteAdapter(), new DotnetAdapter(), new NodeExpressAdapter()]),
            new TemplateDeploymentFileGenerator(
                new DeploymentFileScaffolder(resolver),
                new DeploymentSetupFileFetcher(gitHub.Object)),
            detection ?? FailingDetection().Object,
            gitHub.Object,
            new EnvVarDetector(),
            new DatabaseRequirementDetector());
    }

    /// <summary>Detection that could not read the repository.</summary>
    private static Mock<IDetectionService> FailingDetection()
    {
        var detection = new Mock<IDetectionService>();
        detection.Setup(d => d.DetectRepositoryAsync(Token, "acme", "app", "main", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProjectDetection(null, null, "the repository could not be read"));
        return detection;
    }

    /// <summary>Detection that read <paramref name="snapshot"/> and ran the real pipeline over it.</summary>
    private static Mock<IDetectionService> DetectionOf(RepositorySnapshot snapshot, RepositorySnapshot? served = null)
    {
        var result = new DetectionPipeline().Detect(snapshot, []);
        var detection = new Mock<IDetectionService>();
        detection.Setup(d => d.DetectRepositoryAsync(Token, "acme", "app", "main", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProjectDetection(served ?? snapshot, result, null, result));
        return detection;
    }

    /// <summary>
    /// An Angular bundle and a .NET API in their own directories — the yemeni-breeze shape — as the
    /// snapshot detection reads it.
    /// </summary>
    private static SnapshotFixture AngularAndDotnet() =>
        SnapshotFixture.Repo("acme/app")
            .File("client/package.json", """{ "dependencies": { "@angular/core": "19.0.0" } }""")
            .File("client/angular.json",
                """{ "projects": { "client": { "architect": { "build": { "options": { "outputPath": "dist/client" } } } } } }""")
            .File("server/Breeze.Api.csproj", DotnetWorkspaceMapperTests.Web())
            .File("server/appsettings.json", """{ "ConnectionStrings": { "Default": "" } }""");

    /// <summary>
    /// GitHub as the generator may use it: single files for the template scaffolder, which answer
    /// "not there", and nothing else. Strict, so a directory listing — the retired listing path —
    /// fails the test.
    /// </summary>
    private static Mock<IGitHubService> NoListings()
    {
        var gitHub = new Mock<IGitHubService>(MockBehavior.Strict);
        gitHub.Setup(g => g.GetFileContentAsync(Token, "acme", "app", It.IsAny<string>(), "main", It.IsAny<CancellationToken>()))
            .ReturnsAsync((string?)null);
        return gitHub;
    }

    private Task<IReadOnlyList<GeneratedDeploymentFile>> GenerateAsync(
        RepositorySnapshot snapshot,
        IReadOnlyList<MissingDeploymentFile>? missing = null,
        Mock<IGitHubService>? gitHub = null) =>
        Generator(gitHub ?? NoListings(), DetectionOf(snapshot).Object).GenerateMissingFilesAsync(
            "acme", "app", "main", Token, Parts, missing ?? Missing, null, CancellationToken.None);

    [Fact]
    public async Task Generate_WritesTheTopologyFilesAtThePathsTheGateLooksFor()
    {
        var files = await GenerateAsync(AngularAndDotnet().Build());
        var paths = files.Select(file => file.Path).ToArray();

        Assert.Contains("docker-compose.coolify.yml", paths);
        Assert.Contains("client/Dockerfile", paths);
        Assert.Contains("client/nginx.conf", paths);
        Assert.Contains("server/Dockerfile", paths);
    }

    /// <summary>
    /// The compose file is the deployment: if it does not route traffic to the site, every request
    /// reaches a proxy with nowhere to send it, and the SPA's relative /api calls hit the static
    /// bundle instead of the API.
    /// </summary>
    [Fact]
    public async Task Generate_RoutesTheDomainToTheSiteAndProxiesApiToTheServer()
    {
        var files = await GenerateAsync(AngularAndDotnet().Build());

        var compose = files.Single(file => file.Path == "docker-compose.coolify.yml").Content;
        Assert.Contains("web:", compose, StringComparison.Ordinal);
        Assert.Contains("api:", compose, StringComparison.Ordinal);
        // A `ports:` key, not the word — the file's own header explains why there are none, and
        // matching that comment would make this assertion pass on a file that publishes them.
        Assert.DoesNotContain(
            compose.Split('\n'),
            line => line.TrimStart().StartsWith("ports:", StringComparison.Ordinal));

        var nginx = files.Single(file => file.Path == "client/nginx.conf").Content;
        Assert.Contains("proxy_pass http://api:8080;", nginx, StringComparison.Ordinal);
        Assert.Contains("try_files $uri $uri/ /index.html;", nginx, StringComparison.Ordinal);
    }

    /// <summary>
    /// Nothing the graph writes is framework-shaped, but the Dockerfiles it asks adapters for are —
    /// and a client Dockerfile that never copies nginx.conf is the Mirqab incident: the proxy config
    /// is generated, nothing puts it in the image, and /api 405s on a static bundle.
    /// </summary>
    [Fact]
    public async Task Generate_PutsTheProxyConfigIntoTheImageThatServesIt()
    {
        var files = await GenerateAsync(AngularAndDotnet().Build());

        var dockerfile = files.Single(file => file.Path == "client/Dockerfile").Content;
        Assert.Contains("COPY nginx.conf", dockerfile, StringComparison.Ordinal);
        Assert.Contains("dist/client", dockerfile, StringComparison.Ordinal);
    }

    /// <summary>
    /// Regenerating an unchanged repository must produce byte-identical files, or every deploy
    /// appends a commit that changes nothing to someone's history.
    /// </summary>
    [Fact]
    public async Task Generate_IsByteIdenticalOnASecondRun()
    {
        var snapshot = AngularAndDotnet().Build();

        var first = await GenerateAsync(snapshot);
        var second = await GenerateAsync(snapshot);

        Assert.Equal(
            first.Select(file => (file.Path, file.Content)),
            second.Select(file => (file.Path, file.Content)));
    }

    /// <summary>
    /// A part detection found no app for is not an empty directory. Generating from silence writes a
    /// compose file whose services have no Dockerfile: the deploy reports success and the build
    /// fails, with the plan looking correct the whole way.
    /// </summary>
    [Fact]
    public async Task Generate_RefusesWhenAPartHasNoDetectedApp_AndNamesIt()
    {
        var snapshot = SnapshotFixture.Repo("acme/app")
            .File("client/package.json", """{ "dependencies": { "@angular/core": "19.0.0" } }""")
            .File("client/angular.json", """{ "projects": {} }""")
            .Build();

        var error = await Assert.ThrowsAsync<DeployAIException>(() => GenerateAsync(snapshot));

        Assert.Equal("setup_generation_failed", error.ErrorCode);
        Assert.Contains("server", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Two APIs and no site is not a single-origin deployment. The transform is a no-op on an
    /// ambiguous pair, so generating anyway would write a compose file with no ingress and no
    /// proxy route at all — the deployment would come up and answer nothing.
    /// </summary>
    [Fact]
    public async Task Generate_RefusesWhenTheRepositoryIsNotASiteFrontingAnApi()
    {
        var snapshot = SnapshotFixture.Repo("acme/app")
            .File("client/Client.Api.csproj", DotnetWorkspaceMapperTests.Web())
            .File("server/Breeze.Api.csproj", DotnetWorkspaceMapperTests.Web())
            .Build();

        var error = await Assert.ThrowsAsync<DeployAIException>(() => GenerateAsync(snapshot));

        Assert.Equal("setup_generation_failed", error.ErrorCode);
        Assert.Contains("client", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The invariant that makes widening the shape safe: a stack the classifier now routes to the
    /// compose path is one this generator can actually write files for. Widening
    /// <c>SingleOriginComposeShape</c> on its own would have sent every Vite repository — portfolio
    /// and tickethub among them — to a generator with no adapter that claims a Vite bundle, which
    /// refuses the pair for having two APIs and no site.
    /// </summary>
    [Fact]
    public async Task Generate_ProducesADeploymentForAViteFrontEnd_NowThatTheShapeAcceptsOne()
    {
        var viteParts = new DeploymentPlanPart[]
        {
            new("website", "coolify", RootDirectory: "client", Framework: "vite"),
            new("server", "coolify", RootDirectory: "server", Framework: "dotnet")
        };

        Assert.True(
            SingleOriginComposeShape.Supports("vite", "dotnet", "coolify", "coolify"),
            "The classifier no longer routes this stack here, so this test proves nothing.");

        var snapshot = SnapshotFixture.Repo("acme/app")
            .File("client/package.json",
                """{ "dependencies": { "react": "^18.3.0" }, "devDependencies": { "vite": "^5.4.0" }, "scripts": { "build": "vite build" } }""")
            .File("client/vite.config.ts", "export default defineConfig({ build: { outDir: 'build' } })")
            .File("server/Portfolio.Api.csproj", DotnetWorkspaceMapperTests.Web())
            .Build();

        var files = await Generator(NoListings(), DetectionOf(snapshot).Object).GenerateMissingFilesAsync(
            "acme", "app", "main", Token, viteParts, Missing, null, CancellationToken.None);

        var paths = files.Select(file => file.Path).ToArray();
        Assert.Contains("docker-compose.coolify.yml", paths);
        Assert.Contains("client/nginx.conf", paths);
        // The directory this project's own config declares, not Vite's default.
        Assert.Contains("/src/build /usr/share/nginx/html", files.Single(f => f.Path == "client/Dockerfile").Content);
    }

    /// <summary>
    /// A compose container receives only the variables its compose file names. Settings entered in
    /// Coolify land in a .env file that compose uses for substitution and nothing else, so an api
    /// service with no `environment:` block starts with none of its configuration — the generated
    /// file had none, and neither had the template before it. This is the shape of DeployAt's own
    /// API: a JWT key committed empty, and a connection string committed with a local value that
    /// the deployment has to override. Both have to be passed through, or the API signs with
    /// nothing and connects to localhost.
    /// </summary>
    [Fact]
    public async Task Generate_PassesTheApisSettingsIntoItsContainer()
    {
        var snapshot = AngularAndDotnet()
            .File("server/Program.cs", "app.Run();")
            .File("server/appsettings.json", """
                {
                  "ConnectionStrings": { "Default": "Host=localhost;Database=dev" },
                  "Jwt": { "Key": "" }
                }
                """)
            .Build();

        var files = await GenerateAsync(snapshot);
        var compose = files.Single(f => f.Path == "docker-compose.coolify.yml").Content.Replace("\r\n", "\n");

        var api = compose[compose.IndexOf("  api:", StringComparison.Ordinal)..];
        Assert.Contains("- Jwt__Key=${Jwt__Key}", api);
        // Committed with a local value, so the scan does not call it missing — and it is exactly
        // the setting the deployment must replace.
        Assert.Contains("- ConnectionStrings__Default=${ConnectionStrings__Default}", api);
    }

    /// <summary>
    /// The graph writes topology, not prose. Dropping the documentation and health-endpoint files
    /// the template path produced would be a silent regression in what a setup PR contains, so
    /// anything the graph did not write is still asked for from the templates.
    /// </summary>
    [Fact]
    public async Task Generate_StillScaffoldsTheFilesTheGraphDoesNotWrite()
    {
        var missing = Missing
            .Append(new MissingDeploymentFile("docs/DEPLOYMENT.md", "recommended", DeploymentFileSeverity.Recommended))
            .ToArray();

        var files = await GenerateAsync(AngularAndDotnet().Build(), missing);

        Assert.Contains(files, file => file.Path == "docs/DEPLOYMENT.md");
    }

    // ---- Plan item 1.32: the graph from detected units and snapshot signals (D14) ----

    private const string AngularPackageJson =
        """{ "name": "frontend", "dependencies": { "@angular/core": "^18.0.0" }, "scripts": { "build": "ng build" } }""";

    private const string AngularJson =
        """{ "projects": { "frontend": { "architect": { "build": { "options": { "outputPath": "dist/frontend" } } } } } }""";

    /// <summary>
    /// YemenHub's shape (D14): <c>backend/src/{Api,Modules,Persistence}</c> with no solution file, and
    /// an Angular <c>frontend/</c>. <paramref name="slnx"/> adds the <c>.slnx</c> the same refusal
    /// followed, because nothing read it either.
    /// </summary>
    private static RepositorySnapshot YemenHub(bool slnx = false)
    {
        var fixture = SnapshotFixture.Repo("acme/app")
            .File("frontend/package.json", AngularPackageJson)
            .File("frontend/angular.json", AngularJson)
            .Path("frontend/package-lock.json")
            .File("backend/src/YemenHub.Api/YemenHub.Api.csproj", DotnetWorkspaceMapperTests.Web(
                @"..\YemenHub.Modules\YemenHub.Modules.csproj", @"..\YemenHub.Persistence\YemenHub.Persistence.csproj"))
            .File("backend/src/YemenHub.Modules/YemenHub.Modules.csproj", DotnetWorkspaceMapperTests.Lib(
                @"..\YemenHub.Persistence\YemenHub.Persistence.csproj"))
            .File("backend/src/YemenHub.Persistence/YemenHub.Persistence.csproj", DotnetWorkspaceMapperTests.Lib());
        if (slnx)
        {
            fixture = fixture.File("backend/YemenHub.slnx", DotnetWorkspaceMapperTests.Slnx(
                "src/YemenHub.Api/YemenHub.Api.csproj",
                "src/YemenHub.Modules/YemenHub.Modules.csproj",
                "src/YemenHub.Persistence/YemenHub.Persistence.csproj"));
        }

        return fixture.Build();
    }

    private static readonly DeploymentPlanPart[] YemenHubParts =
    [
        new("website", "coolify", RootDirectory: "frontend", Framework: "angular"),
        new("server", "coolify", RootDirectory: "backend/src", Framework: "dotnet")
    ];

    private static readonly MissingDeploymentFile[] YemenHubMissing =
    [
        new("docker-compose.coolify.yml", "required", DeploymentFileSeverity.Blocking),
        new("frontend/Dockerfile", "required", DeploymentFileSeverity.Blocking),
        new("frontend/nginx.conf", "required", DeploymentFileSeverity.Blocking),
        new("backend/src/Dockerfile", "required", DeploymentFileSeverity.Blocking)
    ];

    /// <summary>
    /// D14. The listing reader found no file directly in <c>backend/src</c>, called it unreadable, and
    /// setup refused a repository that deploys fine as a two-app CoolifyFullStack. Detection already
    /// knows the API is <c>backend/src/YemenHub.Api</c> and that it builds from <c>backend/src</c>, where
    /// its sibling projects are, so setup builds from that. The GitHub mock is strict: the detected path
    /// asks GitHub nothing of its own.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Generate_D14_BuildsTheApiFromTheDetectedContext_WithoutAskingGitHub(bool slnx)
    {
        var gitHub = new Mock<IGitHubService>(MockBehavior.Strict);

        var files = await Generator(gitHub, DetectionOf(YemenHub(slnx)).Object).GenerateMissingFilesAsync(
            "acme", "app", "main", Token, YemenHubParts, YemenHubMissing, null, CancellationToken.None);

        var paths = files.Select(file => file.Path).ToArray();
        Assert.Contains("docker-compose.coolify.yml", paths);
        Assert.Contains("frontend/nginx.conf", paths);

        var compose = files.Single(file => file.Path == "docker-compose.coolify.yml").Content.Replace("\r\n", "\n");
        Assert.Contains("build: ./backend/src\n", compose, StringComparison.Ordinal);
        Assert.Contains("build: ./frontend\n", compose, StringComparison.Ordinal);

        var api = files.Single(file => file.Path == "backend/src/Dockerfile").Content;
        Assert.Contains("dotnet publish \"YemenHub.Api/YemenHub.Api.csproj\"", api, StringComparison.Ordinal);
        Assert.Contains("YemenHub.Api.dll", api, StringComparison.Ordinal);

        gitHub.VerifyNoOtherCalls();
    }

    /// <summary>
    /// The detected path must not trade "could not look" for a quiet empty answer: a manifest the
    /// snapshot could not read is the same refusal the listing path gives an unreadable directory,
    /// naming the file.
    /// </summary>
    [Fact]
    public async Task Generate_RefusesWhenTheSnapshotCouldNotReadAFileTheGraphNeeds_AndNamesIt()
    {
        var snapshot = YemenHub();
        var served = snapshot with
        {
            Unreadable = [.. snapshot.Unreadable, new UnreadablePath("frontend/angular.json", UnreadableReason.ReadFailed)]
        };

        var error = await Assert.ThrowsAsync<DeployAIException>(() =>
            Generator(new Mock<IGitHubService>(MockBehavior.Strict), DetectionOf(snapshot, served).Object)
                .GenerateMissingFilesAsync(
                    "acme", "app", "main", Token, YemenHubParts, YemenHubMissing, null, CancellationToken.None));

        Assert.Equal("setup_generation_failed", error.ErrorCode);
        Assert.Contains("frontend/angular.json", error.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// Plan item 1.39. Detection failing used to cost only the detected graph: setup fell back to
    /// listing the plan's directories through GitHub, an independent second answer to "what is here".
    /// An unreadable repository now gets an explicit could-not-read refusal saying why, and no listing
    /// is made.
    /// </summary>
    [Fact]
    public async Task Generate_RefusesWhenDetectionFails_SayingWhy_WithoutListingTheRepository()
    {
        var gitHub = NoListings();

        var error = await Assert.ThrowsAsync<DeployAIException>(() =>
            Generator(gitHub, FailingDetection().Object).GenerateMissingFilesAsync(
                "acme", "app", "main", Token, Parts, Missing, null, CancellationToken.None));

        Assert.Equal("setup_generation_failed", error.ErrorCode);
        Assert.Contains("the repository could not be read", error.Message, StringComparison.Ordinal);
        Assert.Contains("Nothing was generated", error.Message, StringComparison.Ordinal);
        gitHub.Verify(g => g.ListAllContentsAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>
    /// Plan item 1.39. A listing cut short under the site (a committed <c>node_modules</c>, a repository
    /// too large for one request) leaves the snapshot unable to say whether <c>client/Dockerfile</c> and
    /// friends exist. Setup used to fall back to listing the directory through a second reader; it now
    /// refuses, naming the directory GitHub listed only part of — "could not look", kept apart from
    /// "nothing there" — and lists nothing.
    /// </summary>
    [Fact]
    public async Task Generate_ATruncatedListing_RefusesNamingTheDirectory_WithoutListingIt()
    {
        var snapshot = AngularAndDotnet().Truncated("client").Build();
        var gitHub = NoListings();

        var error = await Assert.ThrowsAsync<DeployAIException>(() => GenerateAsync(snapshot, gitHub: gitHub));

        Assert.Equal("setup_generation_failed", error.ErrorCode);
        Assert.Contains("listed only part of `client` on `main`", error.Message, StringComparison.Ordinal);
        Assert.Contains("too large to list in one request", error.Message, StringComparison.Ordinal);
        Assert.Contains("Nothing was generated", error.Message, StringComparison.Ordinal);
        gitHub.Verify(g => g.ListAllContentsAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>
    /// A root <c>Directory.Build.props</c> moves the API's build context to the repository root, above
    /// the plan's <c>server</c>. The graph writes the API's Dockerfile there; readiness had asked for
    /// <c>server/Dockerfile</c>, and the template scaffolded it too — a second Dockerfile nothing builds
    /// from, naming the wrong dll, committed into the user's repository.
    /// </summary>
    [Fact]
    public async Task Generate_AnApiBuiltFromAboveItsPlanDirectory_GetsNoDeadDockerfileAtThePlanDirectory()
    {
        var snapshot = SnapshotFixture.Repo("acme/app")
            .File("Directory.Build.props", "<Project><PropertyGroup><Nullable>enable</Nullable></PropertyGroup></Project>")
            .File("client/package.json", """{ "dependencies": { "@angular/core": "19.0.0" } }""")
            .File("client/angular.json",
                """{ "projects": { "client": { "architect": { "build": { "options": { "outputPath": "dist/client" } } } } } }""")
            .File("server/Api.csproj", DotnetWorkspaceMapperTests.Web())
            .Build();

        var files = await Generator(NoListings(), DetectionOf(snapshot).Object).GenerateMissingFilesAsync(
            "acme", "app", "main", Token, Parts, Missing, null, CancellationToken.None);

        var paths = files.Select(file => file.Path).ToArray();
        Assert.DoesNotContain("server/Dockerfile", paths);
        Assert.Contains("Dockerfile", paths);
        Assert.Contains("dotnet publish \"server/Api.csproj\"", files.Single(f => f.Path == "Dockerfile").Content, StringComparison.Ordinal);
        Assert.Contains("client/Dockerfile", paths);
    }
}
