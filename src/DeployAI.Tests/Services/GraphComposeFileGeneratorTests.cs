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
            new ComposeSignalsReader(gitHub.Object, new DotnetProjectLocator(gitHub.Object)),
            new FrameworkAdapterFactory(
                [new AngularAdapter(), new ViteAdapter(), new DotnetAdapter(), new NodeExpressAdapter()]),
            new TemplateDeploymentFileGenerator(
                new DeploymentFileScaffolder(resolver),
                new DeploymentSetupFileFetcher(gitHub.Object)),
            detection ?? FailingDetection().Object);
    }

    /// <summary>
    /// Detection that could not read the repository — what every test written before plan item 1.32
    /// runs under, so each still exercises the listing-based path it was written for.
    /// </summary>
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

    private static Mock<IGitHubService> Repository(
        Dictionary<string, string[]> listings,
        Dictionary<string, string>? files = null)
    {
        var gitHub = new Mock<IGitHubService>();

        // ListAllContentsAsync is the one that returns files; ListContentsAsync filters its result
        // to directories and can never return one. A fake that ignored the difference is how the
        // reader shipped calling the wrong method, and every test here still passed.
        gitHub.Setup(g => g.ListAllContentsAsync(Token, "acme", "app", It.IsAny<string>(), "main", It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, string _, string _, string? path, string? _, CancellationToken _) =>
                listings.TryGetValue(path ?? string.Empty, out var names)
                    ? names.Select(name => new GitHubContentItem(
                        name, string.IsNullOrEmpty(path) ? name : $"{path}/{name}", "file")).ToList()
                    : []);

        gitHub.Setup(g => g.ListContentsAsync(Token, "acme", "app", It.IsAny<string>(), "main", It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        gitHub.Setup(g => g.GetFileContentAsync(Token, "acme", "app", It.IsAny<string>(), "main", It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, string _, string _, string path, string? _, CancellationToken _) =>
                files is not null && files.TryGetValue(path, out var content) ? content : null);

        return gitHub;
    }

    /// <summary>An Angular bundle and a .NET API in their own directories — the yemeni-breeze shape.</summary>
    private static Mock<IGitHubService> AngularAndDotnetRepository() =>
        Repository(
            new Dictionary<string, string[]>
            {
                ["client"] = ["package.json", "angular.json"],
                ["server"] = ["Breeze.Api.csproj", "appsettings.json"]
            },
            new Dictionary<string, string>
            {
                ["client/package.json"] = """{ "dependencies": { "@angular/core": "19.0.0" } }""",
                ["client/angular.json"] =
                    """{ "projects": { "client": { "architect": { "build": { "options": { "outputPath": "dist/client" } } } } } }""",
                ["server/Breeze.Api.csproj"] =
                    "<Project><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>",
                ["server/appsettings.json"] = """{ "ConnectionStrings": { "Default": "" } }"""
            });

    private Task<IReadOnlyList<GeneratedDeploymentFile>> GenerateAsync(
        Mock<IGitHubService> gitHub,
        IReadOnlyList<MissingDeploymentFile>? missing = null) =>
        Generator(gitHub).GenerateMissingFilesAsync(
            "acme", "app", "main", Token, Parts, missing ?? Missing, null, CancellationToken.None);

    [Fact]
    public async Task Generate_WritesTheTopologyFilesAtThePathsTheGateLooksFor()
    {
        var files = await GenerateAsync(AngularAndDotnetRepository());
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
        var files = await GenerateAsync(AngularAndDotnetRepository());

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
        var files = await GenerateAsync(AngularAndDotnetRepository());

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
        var gitHub = AngularAndDotnetRepository();

        var first = await GenerateAsync(gitHub);
        var second = await GenerateAsync(gitHub);

        Assert.Equal(
            first.Select(file => (file.Path, file.Content)),
            second.Select(file => (file.Path, file.Content)));
    }

    /// <summary>
    /// A directory nobody could read is not an empty directory. Generating from silence writes a
    /// compose file whose services have no Dockerfile: the deploy reports success and the build
    /// fails, with the plan looking correct the whole way.
    /// </summary>
    [Fact]
    public async Task Generate_RefusesWhenABuildContextCouldNotBeRead_AndNamesIt()
    {
        var gitHub = Repository(
            new Dictionary<string, string[]> { ["client"] = ["package.json", "angular.json"] });

        var error = await Assert.ThrowsAsync<DeployAIException>(() => GenerateAsync(gitHub));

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
        var gitHub = Repository(
            new Dictionary<string, string[]>
            {
                ["client"] = ["Client.Api.csproj"],
                ["server"] = ["Breeze.Api.csproj"]
            },
            new Dictionary<string, string>
            {
                ["client/Client.Api.csproj"] = "<Project />",
                ["server/Breeze.Api.csproj"] = "<Project />"
            });

        var error = await Assert.ThrowsAsync<DeployAIException>(() => GenerateAsync(gitHub));

        Assert.Contains("one static site", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("dotnet", error.Message, StringComparison.OrdinalIgnoreCase);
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

        var gitHub = Repository(
            new Dictionary<string, string[]>
            {
                ["client"] = ["package.json", "vite.config.ts"],
                ["server"] = ["Portfolio.Api.csproj"]
            },
            new Dictionary<string, string>
            {
                ["client/package.json"] =
                    """{ "dependencies": { "react": "^18.3.0" }, "devDependencies": { "vite": "^5.4.0" }, "scripts": { "build": "vite build" } }""",
                ["client/vite.config.ts"] = "export default defineConfig({ build: { outDir: 'build' } })",
                ["server/Portfolio.Api.csproj"] =
                    "<Project><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>"
            });

        var files = await Generator(gitHub).GenerateMissingFilesAsync(
            "acme", "app", "main", Token, viteParts, Missing, null, CancellationToken.None);

        var paths = files.Select(file => file.Path).ToArray();
        Assert.Contains("docker-compose.coolify.yml", paths);
        Assert.Contains("client/nginx.conf", paths);
        // The directory this project's own config declares, not Vite's default.
        Assert.Contains("/src/build /usr/share/nginx/html", files.Single(f => f.Path == "client/Dockerfile").Content);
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

        var files = await GenerateAsync(AngularAndDotnetRepository(), missing);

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
    /// Detection failing costs the detected graph, never the setup: the listing path runs exactly as
    /// before, and the activity log says detection was not used and why.
    /// </summary>
    [Fact]
    public async Task Generate_FallsBackToTheListingPath_WhenDetectionFails_AndSaysSo()
    {
        var activity = new List<string>();

        var files = await Generator(AngularAndDotnetRepository(), FailingDetection().Object).GenerateMissingFilesAsync(
            "acme", "app", "main", Token, Parts, Missing,
            message => { activity.Add(message); return Task.CompletedTask; },
            CancellationToken.None);

        Assert.Contains(files, file => file.Path == "server/Dockerfile");
        Assert.Contains(activity, line =>
            line.Contains("detection", StringComparison.OrdinalIgnoreCase)
            && line.Contains("the repository could not be read", StringComparison.Ordinal));
    }

    /// <summary>
    /// A listing cut short under the site (a committed <c>node_modules</c>) left the snapshot unable to
    /// say whether <c>client/Dockerfile</c> and friends exist. Setup refused, naming files the repository
    /// never had and telling the user to check they were not too large. The listing reader looks at the
    /// directory itself, so it answers instead — as it did before plan item 1.32.
    /// </summary>
    [Fact]
    public async Task Generate_ATruncatedListing_FallsBackToTheListingPath_RatherThanRefusing()
    {
        var snapshot = SnapshotFixture.Repo("acme/app")
            .File("client/package.json", """{ "dependencies": { "@angular/core": "19.0.0" } }""")
            .File("client/angular.json",
                """{ "projects": { "client": { "architect": { "build": { "options": { "outputPath": "dist/client" } } } } } }""")
            .File("server/Breeze.Api.csproj", DotnetWorkspaceMapperTests.Web())
            .Truncated("client")
            .Build();
        var activity = new List<string>();

        var files = await Generator(AngularAndDotnetRepository(), DetectionOf(snapshot).Object).GenerateMissingFilesAsync(
            "acme", "app", "main", Token, Parts, Missing,
            message => { activity.Add(message); return Task.CompletedTask; },
            CancellationToken.None);

        var paths = files.Select(file => file.Path).ToArray();
        Assert.Contains("docker-compose.coolify.yml", paths);
        Assert.Contains("server/Dockerfile", paths);
        Assert.Contains(activity, line => line.Contains("cut short", StringComparison.Ordinal));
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

        var files = await Generator(Repository([]), DetectionOf(snapshot).Object).GenerateMissingFilesAsync(
            "acme", "app", "main", Token, Parts, Missing, null, CancellationToken.None);

        var paths = files.Select(file => file.Path).ToArray();
        Assert.DoesNotContain("server/Dockerfile", paths);
        Assert.Contains("Dockerfile", paths);
        Assert.Contains("dotnet publish \"server/Api.csproj\"", files.Single(f => f.Path == "Dockerfile").Content, StringComparison.Ordinal);
        Assert.Contains("client/Dockerfile", paths);
    }
}
