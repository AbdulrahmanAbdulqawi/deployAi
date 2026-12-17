using DeployAI.Api.Services;
using DeployAI.Api.Services.Detection;
using DeployAI.Core.Deployments;
using DeployAI.Core.Deployments.Adapters;
using DeployAI.Core.Deployments.Graph;
using DeployAI.Core.Detection;
using DeployAI.Core.Security;
using DeployAI.Data;
using DeployAI.Infrastructure.Adapters;
using DeployAI.Infrastructure.Detection;
using DeployAI.Infrastructure.GitHub;
using DeployAI.Tests.Detection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace DeployAI.Tests.Services;

/// <summary>
/// Plan item 1.34: single-origin compose readiness judges the compose file detection found, read from
/// the snapshot detection took, with every build context resolved against that file's own directory.
/// </summary>
/// <remarks>
/// D15 is the incident: readiness searched for a compose file on its own, so a repository whose
/// deployment lives at <c>deploy/docker-compose.yml</c> was judged by whatever the search found first
/// — usually the root dev stack — while the deploy built something else. D13 is the other half: the
/// contexts in a nested file were read as if written from the repository root.
/// </remarks>
public class DeploymentReadinessComposeDetectionTests
{
    private const string Token = "gh-token";
    private const string Sha = SnapshotFixture.DefaultSha;

    private static readonly DeploymentPlanPart[] Parts =
    [
        new("website", "coolify", RootDirectory: "client", Framework: "angular", ComposeFileLocation: "docker-compose.coolify.yml"),
        new("server", "coolify", RootDirectory: "server", Framework: "dotnet")
    ];

    /// <summary>The root dev stack: what a search of the root finds, and not what deploys.</summary>
    private const string RootDevCompose = """
        services:
          api:
            build: ./server
            expose:
              - '8080'
          web:
            build: ./client
            expose:
              - '80'
        """;

    /// <summary>The deployment detection found. Only this file has an <c>edge</c> service.</summary>
    private const string DeployCompose = """
        services:
          edge:
            image: nginx:1.27
            ports:
              - '8081:80'
          api:
            build: ../server
            expose:
              - '8080'
          web:
            build: ../client
            expose:
              - '80'
        """;

    private static RepositorySnapshot Snapshot() => SnapshotFixture.Repo("acme/app")
        .File("docker-compose.yml", RootDevCompose)
        .File("deploy/docker-compose.yml", DeployCompose)
        .File("server/Api.csproj",
            "<Project Sdk=\"Microsoft.NET.Sdk.Web\"><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>")
        .File("server/Program.cs", "var app = WebApplication.CreateBuilder(args).Build(); app.Run();")
        .File("client/package.json", """{ "name": "web", "dependencies": { "@angular/core": "19.0.0" } }""")
        .File("client/angular.json", """{ "projects": {} }""")
        .Build();

    /// <summary>
    /// GitHub as readiness may use it: the branch head and single files, nothing else. Strict, so a
    /// directory listing on the detected path fails the test.
    /// </summary>
    private static Mock<IGitHubService> GitHub()
    {
        var gitHub = new Mock<IGitHubService>(MockBehavior.Strict);
        gitHub.Setup(g => g.GetBranchHeadShaAsync(Token, "acme", "app", "main", It.IsAny<CancellationToken>()))
            .ReturnsAsync(Sha);
        gitHub.Setup(g => g.GetFileContentAsync(Token, "acme", "app", It.IsAny<string>(), Sha, It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, string _, string _, string path, string? _, CancellationToken _) =>
                path == "docker-compose.yml" ? RootDevCompose : null);
        return gitHub;
    }

    /// <summary>The real scanner, which since plan item 1.39 can only read a snapshot: it lists nothing.</summary>
    private static RepositoryGraphScanner SnapshotOnlyScanner() =>
        new(new FrameworkAdapterFactory([new AngularAdapter(), new ViteAdapter(), new DotnetAdapter(), new NodeExpressAdapter()]));

    private static DeploymentReadinessService Service(
        Mock<IGitHubService> gitHub, IRepositoryGraphScanner scanner, Mock<IDetectionService> detection)
    {
        var db = new DeployAIDbContext(new DbContextOptionsBuilder<DeployAIDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);
        var httpFactory = new Mock<IHttpClientFactory>();
        httpFactory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(new HttpClient());
        return new DeploymentReadinessService(
            db, gitHub.Object, scanner, detection.Object, new Mock<IEncryptionService>().Object, httpFactory.Object,
            NullLogger<DeploymentReadinessService>.Instance);
    }

    [Fact]
    public async Task Readiness_JudgesTheComposeFileDetectionFound_FromTheSnapshot()
    {
        var snapshot = Snapshot();
        var result = new DetectionPipeline().Detect(snapshot, []) with
        {
            PlanShape = DeploymentPlanKind.CoolifyCompose,
            ComposePath = "deploy/docker-compose.yml",
        };
        var detection = new Mock<IDetectionService>();
        detection.Setup(d => d.DetectRepositoryAsync(Token, "acme", "app", Sha, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProjectDetection(snapshot, result, null, result));

        var readiness = await Service(GitHub(), SnapshotOnlyScanner(), detection)
            .ScanRepositoryAsync(Token, "acme", "app", "main", Parts, CancellationToken.None);

        // Only deploy/docker-compose.yml publishes a host port, on a service only it declares.
        Assert.Contains(readiness.MissingFiles, f => f.Reason.Contains("`edge` publishes host ports", StringComparison.Ordinal));
        // Its contexts resolve to the directories they name; ../server read from the root would be unreadable.
        Assert.DoesNotContain(readiness.MissingFiles, f => f.Reason.Contains("could not be read", StringComparison.Ordinal));
        Assert.DoesNotContain(readiness.Warnings, w => w.Contains("older", StringComparison.OrdinalIgnoreCase));
        detection.Verify(d => d.DetectRepositoryAsync(Token, "acme", "app", Sha, It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>A root dev stack that publishes host ports: correct for a laptop, refused by Coolify.</summary>
    private const string RootDevComposeWithPorts = """
        services:
          api:
            build: ./server
            ports:
              - '5000:8080'
          web:
            build: ./client
            ports:
              - '4200:80'
        """;

    /// <summary>A deployment file with nothing the file checks object to: no host ports, restart set.</summary>
    private const string CleanDeployCompose = """
        services:
          api:
            build: ../server
            restart: unless-stopped
            expose:
              - '8080'
          web:
            build: ../client
            restart: unless-stopped
            expose:
              - '80'
        """;

    private static RepositorySnapshot SnapshotWith(string? rootCompose, string deployCompose)
    {
        var builder = SnapshotFixture.Repo("acme/app");
        if (rootCompose is not null)
            builder = builder.File("docker-compose.yml", rootCompose);
        return builder
            .File("deploy/docker-compose.yml", deployCompose)
            .File("server/Dockerfile", "FROM mcr.microsoft.com/dotnet/aspnet:8.0\nEXPOSE 8080\n")
            .File("client/Dockerfile", "FROM nginx:1.27\nCOPY nginx.conf /etc/nginx/conf.d/default.conf\nEXPOSE 80\n")
            .File("server/Api.csproj",
                "<Project Sdk=\"Microsoft.NET.Sdk.Web\"><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>")
            .File("server/Program.cs", "var app = WebApplication.CreateBuilder(args).Build(); app.Run();")
            .File("client/package.json", """{ "name": "web", "dependencies": { "@angular/core": "19.0.0" } }""")
            .File("client/angular.json", """{ "projects": {} }""")
            .Build();
    }

    private static Mock<IDetectionService> DetectionNaming(RepositorySnapshot snapshot, string composePath)
    {
        var result = new DetectionPipeline().Detect(snapshot, []) with
        {
            PlanShape = DeploymentPlanKind.CoolifyCompose,
            ComposePath = composePath,
        };
        var detection = new Mock<IDetectionService>();
        detection.Setup(d => d.DetectRepositoryAsync(Token, "acme", "app", Sha, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProjectDetection(snapshot, result, null, result));
        return detection;
    }

    private static Mock<IGitHubService> GitHubServing(string? rootCompose)
    {
        var gitHub = new Mock<IGitHubService>(MockBehavior.Strict);
        gitHub.Setup(g => g.GetBranchHeadShaAsync(Token, "acme", "app", "main", It.IsAny<CancellationToken>()))
            .ReturnsAsync(Sha);
        gitHub.Setup(g => g.GetFileContentAsync(Token, "acme", "app", It.IsAny<string>(), Sha, It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, string _, string _, string path, string? _, CancellationToken _) =>
                path == "docker-compose.yml" ? rootCompose : null);
        return gitHub;
    }

    /// <summary>
    /// The D15 incident itself, and the review finding on 1.34: the structure came from the file
    /// detection named while the file checks still judged the first root candidate, so one answer
    /// judged two files and the root dev stack's host ports blocked a deployment that does not use it.
    /// </summary>
    [Fact]
    public async Task Readiness_DoesNotBlockOnTheRootDevStack_WhenDetectionNamedAnotherComposeFile()
    {
        var snapshot = SnapshotWith(RootDevComposeWithPorts, CleanDeployCompose);

        var readiness = await Service(GitHubServing(RootDevComposeWithPorts), SnapshotOnlyScanner(),
                DetectionNaming(snapshot, "deploy/docker-compose.yml"))
            .ScanRepositoryAsync(Token, "acme", "app", "main", Parts, CancellationToken.None);

        Assert.DoesNotContain(readiness.MissingFiles, f => f.Reason.Contains("publishes host ports", StringComparison.Ordinal));
        Assert.DoesNotContain(readiness.MissingFiles, f => f.Reason.Contains("`docker-compose.yml`", StringComparison.Ordinal));
        Assert.DoesNotContain(readiness.MissingFiles, f => f.Severity == DeploymentFileSeverity.Blocking);
        Assert.True(readiness.IsReady);
    }

    /// <summary>
    /// A repository whose only compose file is nested was told it needed one, and the structure
    /// detection had read from that very file was thrown away.
    /// </summary>
    [Fact]
    public async Task Readiness_AcceptsANestedOnlyComposeFile_WhenDetectionFoundIt()
    {
        var snapshot = SnapshotWith(rootCompose: null, CleanDeployCompose);

        var readiness = await Service(GitHubServing(rootCompose: null), SnapshotOnlyScanner(),
                DetectionNaming(snapshot, "deploy/docker-compose.yml"))
            .ScanRepositoryAsync(Token, "acme", "app", "main", Parts, CancellationToken.None);

        Assert.DoesNotContain(readiness.MissingFiles, f => f.Reason.Contains("A Docker Compose file is required", StringComparison.Ordinal));
        Assert.True(readiness.IsReady);
    }

    /// <summary>
    /// Plan item 1.39. When detection could not read the repository, readiness used to fall back to the
    /// listing scan — a second, independent answer that searched for the compose file itself and read
    /// every build context from the repository root (D13, D15). It now answers "could not check": an
    /// inconclusive structure carrying why, so the structural evaluators neither pass nor fail what
    /// nobody read. The scanner's listing collaborators and GitHub are strict: any listing fails the test.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Readiness_WhenDetectionCannotReadTheRepository_IsInconclusive_WithoutAListingScan(bool throws)
    {
        var detection = new Mock<IDetectionService>();
        var setup = detection.Setup(d => d.DetectRepositoryAsync(Token, "acme", "app", Sha, It.IsAny<CancellationToken>()));
        if (throws)
            setup.ThrowsAsync(new HttpRequestException("internal.example: connection refused"));
        else
            setup.ReturnsAsync(new ProjectDetection(null, null, "the repository could not be read"));
        var gitHub = GitHub();

        var readiness = await Service(gitHub, SnapshotOnlyScanner(), detection)
            .ScanRepositoryAsync(Token, "acme", "app", "main", Parts, CancellationToken.None);

        var failure = throws ? "it failed while reading the repository" : "the repository could not be read";
        Assert.Contains(readiness.Warnings, w => w.Contains(
            $"Detection could not read this repository ({failure}), so its compose structure could not be checked.",
            StringComparison.Ordinal));
        Assert.DoesNotContain(readiness.Warnings, w => w.Contains("older", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(readiness.Warnings, w => w.Contains("internal.example", StringComparison.Ordinal));
        gitHub.Verify(g => g.ListAllContentsAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        gitHub.Verify(g => g.ListContentsAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>
    /// Applyat's live run (2026-12-10): the root Dockerfile was DeployAt's, generated on .NET 8, while
    /// <c>global.json</c> pinned 10.0.102. Readiness found every file present and passed it, and the
    /// build failed with exit code 145 on every Publish. A generated file that has fallen behind the
    /// repository is a gap like a missing one, and readiness already holds its corrected text.
    /// </summary>
    [Fact]
    public async Task A_generated_api_Dockerfile_on_an_older_dotnet_than_the_repository_pins_blocks_with_its_correction()
    {
        const string compose = """
            services:
              web:
                build: ./web
                expose:
                  - '80'
                depends_on:
                  - api
              api:
                build: ./
            """;
        var staleDockerfile = DeployAI.Core.Deployments.Generation.GeneratedDockerfile.Marker + "\n" + """
            FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
            WORKDIR /src
            COPY . .
            RUN dotnet publish src/Applyat.Api/Applyat.Api.csproj -c Release -o /app
            FROM mcr.microsoft.com/dotnet/aspnet:8.0
            WORKDIR /app
            COPY --from=build /app .
            EXPOSE 8080
            ENTRYPOINT ["dotnet", "Applyat.Api.dll"]
            """.Replace("\r\n", "\n");
        var files = new Dictionary<string, string>
        {
            ["docker-compose.coolify.yml"] = compose,
            ["Dockerfile"] = staleDockerfile,
            ["global.json"] = """{ "sdk": { "version": "10.0.102", "rollForward": "latestFeature" } }""",
            ["Directory.Build.props"] = "<Project><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>",
            ["src/Applyat.Api/Applyat.Api.csproj"] = "<Project Sdk=\"Microsoft.NET.Sdk.Web\"></Project>",
            ["src/Applyat.Api/Program.cs"] = "var app = WebApplication.CreateBuilder(args).Build(); app.Run();",
            ["web/package.json"] = """{ "name": "web", "dependencies": { "@angular/core": "19.0.0" } }""",
            ["web/angular.json"] = """{ "projects": {} }""",
            ["web/Dockerfile"] = "FROM node:22-alpine AS build\nCOPY nginx.conf /etc/nginx/conf.d/default.conf\nEXPOSE 80\n",
            ["web/nginx.conf"] = "server { listen 80; location /api/ { proxy_pass http://api:8080; } }",
        };
        var builder = SnapshotFixture.Repo("acme/app");
        foreach (var (path, text) in files)
        {
            builder = builder.File(path, text);
        }

        var snapshot = builder.Build();
        var result = new DetectionPipeline().Detect(snapshot, []) with
        {
            PlanShape = DeploymentPlanKind.CoolifyCompose,
            ComposePath = "docker-compose.coolify.yml",
        };
        var detection = new Mock<IDetectionService>();
        detection.Setup(d => d.DetectRepositoryAsync(Token, "acme", "app", Sha, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProjectDetection(snapshot, result, null, result));
        var gitHub = new Mock<IGitHubService>(MockBehavior.Strict);
        gitHub.Setup(g => g.GetBranchHeadShaAsync(Token, "acme", "app", "main", It.IsAny<CancellationToken>()))
            .ReturnsAsync(Sha);
        gitHub.Setup(g => g.GetFileContentAsync(Token, "acme", "app", It.IsAny<string>(), Sha, It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, string _, string _, string path, string? _, CancellationToken _) =>
                files.GetValueOrDefault(path));
        DeploymentPlanPart[] parts =
        [
            new("website", "coolify", RootDirectory: "web", Framework: "angular", ComposeFileLocation: "docker-compose.coolify.yml"),
            new("server", "coolify", RootDirectory: "", ServiceDirectory: "src/Applyat.Api", Framework: "dotnet",
                ComposeFileLocation: "docker-compose.coolify.yml")
        ];

        var readiness = await Service(gitHub, SnapshotOnlyScanner(), detection)
            .ScanRepositoryAsync(Token, "acme", "app", "main", parts, CancellationToken.None);

        var stale = Assert.Single(readiness.MissingFiles, f => f.Path == "Dockerfile");
        Assert.Equal(DeploymentFileSeverity.Blocking, stale.Severity);
        Assert.Contains(".NET 10", stale.Reason, StringComparison.Ordinal);
        Assert.NotNull(stale.Replacement);
        Assert.Contains("FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build", stale.Replacement);
        Assert.Contains("FROM mcr.microsoft.com/dotnet/aspnet:10.0", stale.Replacement);
        Assert.False(readiness.IsReady);
    }
}
