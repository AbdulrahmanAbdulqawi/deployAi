using DeployAI.Core.Deployments.Adapters;
using DeployAI.Core.Deployments.Graph;
using DeployAI.Core.Detection;
using DeployAI.Infrastructure.Adapters;
using DeployAI.Infrastructure.GitHub;
using DeployAI.Tests.Detection;
using Moq;

namespace DeployAI.Tests.Graph;

/// <summary>
/// The entry point: a repository in, a <see cref="DeploymentGraph"/> out. Composes the layout
/// resolver, the compose reader, the signals reader and the graph builder, so that for the first
/// time production code can answer "what shape is this app?" without the answer being keyed to
/// Angular and .NET.
/// </summary>
public class RepositoryGraphScannerTests
{
    private const string Token = "gh-token";

    private const string ReelHubCompose = """
        services:
          db:
            image: 'postgres:16-alpine'
            healthcheck:
              test: ['CMD-SHELL', 'pg_isready']
          api:
            build: ./server
            expose:
              - '8080'
            depends_on:
              - db
          worker:
            build: ./server
            command: dotnet Nabdah.Worker.dll
          web:
            build: ./client
            expose:
              - '80'
        """;

    private static RepositoryLayout Layout(params string[] directoriesRead) =>
        new("", "", null, [""], directoriesRead.Length == 0 ? [""] : directoriesRead);

    private static RepositoryGraphScanner CreateScanner(
        string? composeContent,
        ComposeSignalsScan? signals = null,
        RepositoryLayout? layout = null,
        string? composeFoundAt = "docker-compose.yml")
    {
        var resolver = new Mock<IRepositoryLayoutResolver>();
        resolver.Setup(r => r.ResolveAsync(Token, "acme", "app", "main", It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(layout ?? Layout());

        var reader = new Mock<IRepositoryReader>();
        reader.Setup(r => r.FindAsync(Token, "acme", "app", "main", It.IsAny<RepositoryLayout>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, string _, string _, string? _, RepositoryLayout _, string name, CancellationToken _) =>
                composeContent is not null && name == composeFoundAt
                    ? new RepositoryFile(name, composeContent)
                    : null);

        var signalsReader = new Mock<IComposeSignalsReader>();
        signalsReader.Setup(s => s.ReadAsync(Token, "acme", "app", "main", It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(signals ?? new ComposeSignalsScan(
                new Dictionary<string, RepositorySignals>(StringComparer.OrdinalIgnoreCase)
                {
                    ["client"] = new RepositorySignals("client",
                        PackageJson: """{ "dependencies": { "@angular/core": "19.0.0" } }""",
                        AngularJson: """{ "projects": {} }"""),
                    ["server"] = new RepositorySignals("server",
                        CsprojContent: "<Project><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>",
                        CsprojFileName: "Nabdah.Api.csproj")
                },
                []));

        var adapters = new Mock<IFrameworkAdapterFactory>();
        adapters.SetupGet(a => a.All).Returns([new AngularAdapter(), new DotnetAdapter(), new NodeExpressAdapter()]);

        return new RepositoryGraphScanner(resolver.Object, reader.Object, signalsReader.Object, adapters.Object);
    }

    private static Task<RepositoryGraphScan> ScanAsync(RepositoryGraphScanner scanner) =>
        scanner.ScanAsync(Token, "acme", "app", "main", null, CancellationToken.None);

    [Fact]
    public async Task ScanAsync_ProducesAGraphOfEveryServiceTheRepositoryDeclares()
    {
        var scan = await ScanAsync(CreateScanner(ReelHubCompose));

        Assert.False(scan.IsInconclusive);
        Assert.Equal("docker-compose.yml", scan.ComposePath);
        Assert.Equal(["db", "api", "worker", "web"], scan.Graph.Services.Select(s => s.Id));
        Assert.True(scan.Graph.FindService("db")!.Capabilities.HasCapability(ServiceCapability.Database));
        Assert.True(scan.Graph.FindService("worker")!.Capabilities.HasCapability(ServiceCapability.Worker));
        Assert.Equal("angular", scan.Graph.FindService("web")!.Framework);
    }

    /// <summary>
    /// The generated file wins over the repository's own dev stack. `docker-compose.yml` in most
    /// repos is the local development stack, which publishes host ports Traefik expects to own.
    /// </summary>
    [Fact]
    public async Task ScanAsync_PrefersTheCoolifyComposeFileOverTheDevelopmentOne()
    {
        var scanner = CreateScanner(ReelHubCompose, composeFoundAt: "docker-compose.coolify.yml");

        var scan = await ScanAsync(scanner);

        Assert.Equal("docker-compose.coolify.yml", scan.ComposePath);
    }

    /// <summary>
    /// A repository with no compose file is a conclusive answer, not a failure: plenty of apps
    /// are a single Dockerfile. The caller needs to tell that apart from a scan that went blind.
    /// </summary>
    [Fact]
    public async Task ScanAsync_NoComposeFileIsConclusiveAndEmpty()
    {
        var scan = await ScanAsync(CreateScanner(composeContent: null));

        Assert.False(scan.IsInconclusive);
        Assert.Null(scan.ComposePath);
        Assert.Empty(scan.Graph.Services);
    }

    /// <summary>
    /// A layout that listed no directories means the repository could not be read at all. Saying
    /// "no compose file" about a repository nobody could open is the absence bug exactly.
    /// </summary>
    [Fact]
    public async Task ScanAsync_IsInconclusiveWhenTheRepositoryCouldNotBeListed()
    {
        var blind = new RepositoryLayout("", "", null, [""], []);

        var scan = await ScanAsync(CreateScanner(composeContent: null, layout: blind));

        Assert.True(scan.IsInconclusive);
        Assert.Contains("could not", scan.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ScanAsync_IsInconclusiveWhenTheComposeFileCouldNotBeParsed()
    {
        var scan = await ScanAsync(CreateScanner("services:\n  api:\n   build: ./\n  \t- broken: [unclosed\n"));

        Assert.True(scan.IsInconclusive);
        Assert.Empty(scan.Graph.Services);
        Assert.False(string.IsNullOrWhiteSpace(scan.Reason));
    }

    /// <summary>
    /// A build context that could not be read is carried through. The graph still holds the
    /// service — it exists — but the caller can say which part of the answer is unreliable.
    /// </summary>
    [Fact]
    public async Task ScanAsync_CarriesUnreadableBuildContextsThrough()
    {
        var scanner = CreateScanner(
            ReelHubCompose,
            new ComposeSignalsScan(new Dictionary<string, RepositorySignals>(StringComparer.OrdinalIgnoreCase), ["server", "client"]));

        var scan = await ScanAsync(scanner);

        Assert.Equal(["server", "client"], scan.UnreadableDirectories);
        // The services are still there; only their frameworks are unknown.
        Assert.Equal(4, scan.Graph.Services.Count);
        Assert.Null(scan.Graph.FindService("api")!.Framework);
    }

    /// <summary>The signals reader is asked for the contexts the compose file names, and no others.</summary>
    [Fact]
    public async Task ScanAsync_AsksOnlyForTheBuildContextsTheComposeFileNames()
    {
        var signalsReader = new Mock<IComposeSignalsReader>();
        IReadOnlyCollection<string>? requested = null;
        signalsReader.Setup(s => s.ReadAsync(Token, "acme", "app", "main", It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .Callback((string _, string _, string _, string? _, IReadOnlyCollection<string> dirs, CancellationToken _) => requested = dirs)
            .ReturnsAsync(new ComposeSignalsScan(new Dictionary<string, RepositorySignals>(StringComparer.OrdinalIgnoreCase), []));

        var resolver = new Mock<IRepositoryLayoutResolver>();
        resolver.Setup(r => r.ResolveAsync(Token, "acme", "app", "main", It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Layout());
        var reader = new Mock<IRepositoryReader>();
        reader.Setup(r => r.FindAsync(Token, "acme", "app", "main", It.IsAny<RepositoryLayout>(), "docker-compose.yml", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RepositoryFile("docker-compose.yml", ReelHubCompose));
        reader.Setup(r => r.FindAsync(Token, "acme", "app", "main", It.IsAny<RepositoryLayout>(), It.Is<string>(n => n != "docker-compose.yml"), It.IsAny<CancellationToken>()))
            .ReturnsAsync((RepositoryFile?)null);
        var adapters = new Mock<IFrameworkAdapterFactory>();
        adapters.SetupGet(a => a.All).Returns([]);

        await ScanAsync(new RepositoryGraphScanner(resolver.Object, reader.Object, signalsReader.Object, adapters.Object));

        // `db` is a pulled image and has no build context; `api` and `worker` share one.
        Assert.Equal(["server", "client"], requested!.OrderByDescending(d => d).ToList());
    }

    // ---- Plan item 1.34: the snapshot entry readiness uses once detection has read the repository ----

    private const string DotnetProject =
        "<Project Sdk=\"Microsoft.NET.Sdk.Web\"><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>";

    /// <summary>
    /// A scanner whose repository-facing collaborators are strict mocks with nothing set up: the
    /// snapshot path must not list or read the repository again, and any call through them throws.
    /// </summary>
    private static RepositoryGraphScanner SnapshotScanner()
    {
        var adapters = new Mock<IFrameworkAdapterFactory>();
        adapters.SetupGet(a => a.All).Returns([new AngularAdapter(), new DotnetAdapter(), new NodeExpressAdapter()]);
        return new RepositoryGraphScanner(
            new Mock<IRepositoryLayoutResolver>(MockBehavior.Strict).Object,
            new Mock<IRepositoryReader>(MockBehavior.Strict).Object,
            new Mock<IComposeSignalsReader>(MockBehavior.Strict).Object,
            adapters.Object);
    }

    /// <summary>Signals read straight from the snapshot for a context, recording every context asked for.</summary>
    private static Func<string, (RepositorySignals, IReadOnlyList<string>)> SignalsFrom(
        RepositorySnapshot snapshot, List<string> asked) => directory =>
    {
        asked.Add(directory);
        string? Read(string name) =>
            snapshot.TryReadText(RepositoryPath.Combine(directory, name)!, out var text) ? text : null;
        var csproj = snapshot.Tree.Children(directory)
            .FirstOrDefault(e => e.Path.EndsWith(".csproj", StringComparison.Ordinal));
        return (new RepositorySignals(
            directory,
            PackageJson: Read("package.json"),
            CsprojContent: csproj is null ? null : Read(RepositoryPath.FileName(csproj.Path)),
            CsprojFileName: csproj is null ? null : RepositoryPath.FileName(csproj.Path),
            HasDockerfile: Read("Dockerfile") is not null,
            DockerfileContent: Read("Dockerfile")), []);
    };

    /// <summary>
    /// D13, first shape: <c>backend/docker-compose.yml</c> says <c>build: .</c>, which compose reads as
    /// <c>backend</c>. Read as repository-relative it became the repository root, so readiness judged
    /// a directory the service never builds from.
    /// </summary>
    [Fact]
    public void ScanSnapshot_ResolvesADotContextAgainstTheComposeFilesOwnDirectory()
    {
        var snapshot = SnapshotFixture.Repo("acme/app")
            .File("backend/docker-compose.yml", "services:\n  api:\n    build: .\n    expose:\n      - '8080'\n")
            .File("backend/Api.csproj", DotnetProject)
            .File("backend/Dockerfile", "FROM mcr.microsoft.com/dotnet/aspnet:8.0\nEXPOSE 8080\n")
            .Build();
        var asked = new List<string>();

        var scan = SnapshotScanner().ScanSnapshot(snapshot, "backend/docker-compose.yml", SignalsFrom(snapshot, asked));

        Assert.True(scan.HasCompose);
        Assert.Equal("backend", scan.Graph.FindService("api")!.Source.BuildContext);
        Assert.Equal(["backend"], asked);
        Assert.Empty(scan.UnreadableDirectories);
    }

    /// <summary>
    /// D13, second shape: <c>deploy/docker-compose.yml</c> says <c>build: ../server</c>. Handed on as
    /// written it named <c>../server</c>, a directory no reader could open, so a service that builds
    /// fine read as unreadable.
    /// </summary>
    [Fact]
    public void ScanSnapshot_ResolvesAParentRelativeContextToTheRepositoryDirectoryItNames()
    {
        var snapshot = SnapshotFixture.Repo("acme/app")
            .File("deploy/docker-compose.yml", "services:\n  api:\n    build: ../server\n    expose:\n      - '8080'\n")
            .File("server/Api.csproj", DotnetProject)
            .Build();
        var asked = new List<string>();

        var scan = SnapshotScanner().ScanSnapshot(snapshot, "deploy/docker-compose.yml", SignalsFrom(snapshot, asked));

        Assert.True(scan.HasCompose);
        Assert.Equal("server", scan.Graph.FindService("api")!.Source.BuildContext);
        Assert.Equal("dotnet", scan.Graph.FindService("api")!.Framework);
        Assert.Equal(["server"], asked);
        Assert.Empty(scan.UnreadableDirectories);
    }

    /// <summary>
    /// D15: the file judged is the one detection found. A compose file that lives only under
    /// <c>backend/</c> is the deployment when detection names it, and nothing is judged when no
    /// file is named and the root has none.
    /// </summary>
    [Fact]
    public void ScanSnapshot_UsesTheComposeFileDetectionFound_EvenOutsideTheRoot()
    {
        var snapshot = SnapshotFixture.Repo("acme/app")
            .File("backend/docker-compose.yml", "services:\n  api:\n    build: ./api\n    expose:\n      - '8080'\n")
            .File("backend/api/Api.csproj", DotnetProject)
            .Build();
        var asked = new List<string>();

        var named = SnapshotScanner().ScanSnapshot(snapshot, "backend/docker-compose.yml", SignalsFrom(snapshot, asked));
        var unnamed = SnapshotScanner().ScanSnapshot(snapshot, null, SignalsFrom(snapshot, []));

        Assert.Equal("backend/docker-compose.yml", named.ComposePath);
        Assert.Equal("backend/api", named.Graph.FindService("api")!.Source.BuildContext);
        Assert.Equal(["backend/api"], asked);
        Assert.False(unnamed.IsInconclusive);
        Assert.Null(unnamed.ComposePath);
    }

    /// <summary>
    /// A context that climbs out of the repository is not the repository root and not a directory
    /// that happens to be empty: it is a service nobody can read, and the reason says why.
    /// </summary>
    [Fact]
    public void ScanSnapshot_AContextOutsideTheRepositoryIsUnreadableWithTheReason()
    {
        var snapshot = SnapshotFixture.Repo("acme/app")
            .File("deploy/docker-compose.yml",
                "services:\n  api:\n    build: ../../outside\n    expose:\n      - '8080'\n  db:\n    image: postgres:16\n")
            .Build();
        var asked = new List<string>();

        var scan = SnapshotScanner().ScanSnapshot(snapshot, "deploy/docker-compose.yml", SignalsFrom(snapshot, asked));

        Assert.False(scan.IsInconclusive);
        Assert.Equal(["../../outside"], scan.UnreadableDirectories);
        Assert.Contains("outside the repository", scan.UnreadableReasons["../../outside"], StringComparison.Ordinal);
        Assert.Empty(asked);
        // The service is still in the graph: it exists, only what it builds is unknown.
        Assert.NotNull(scan.Graph.FindService("api"));
        Assert.NotEqual(string.Empty, scan.Graph.FindService("api")!.Source.BuildContext);
    }

    /// <summary>
    /// A listing cut short cannot say there is no compose file. "No compose services" from a scan
    /// that could not see is the absence bug; it is inconclusive, with the reason.
    /// </summary>
    [Fact]
    public void ScanSnapshot_ATruncatedSnapshotIsInconclusive_NotAnEmptyAnswer()
    {
        var snapshot = SnapshotFixture.Repo("acme/app")
            .Dir("src")
            .Truncated()
            .Build();

        var scan = SnapshotScanner().ScanSnapshot(snapshot, null, SignalsFrom(snapshot, []));

        Assert.True(scan.IsInconclusive);
        Assert.False(string.IsNullOrWhiteSpace(scan.Reason));
    }

    /// <summary>A compose file the snapshot lists but could not read is inconclusive, naming the file.</summary>
    [Fact]
    public void ScanSnapshot_AnUnreadComposeFileIsInconclusive()
    {
        var snapshot = SnapshotFixture.Repo("acme/app")
            .Path("deploy/docker-compose.yml", 3_000_000)
            .Unreadable("deploy/docker-compose.yml", UnreadableReason.TooLarge)
            .Build();

        var scan = SnapshotScanner().ScanSnapshot(snapshot, "deploy/docker-compose.yml", SignalsFrom(snapshot, []));

        Assert.True(scan.IsInconclusive);
        Assert.Contains("deploy/docker-compose.yml", scan.Reason, StringComparison.Ordinal);
    }

    /// <summary>
    /// A context the signals could not fully read is carried as unreadable with its reason — the
    /// service stays, its framework is unknown rather than absent.
    /// </summary>
    [Fact]
    public void ScanSnapshot_AContextWhoseFilesCouldNotBeReadIsUnreadable()
    {
        var snapshot = SnapshotFixture.Repo("acme/app")
            .File("docker-compose.yml", "services:\n  api:\n    build: ./server\n    expose:\n      - '8080'\n")
            .Path("server/Api.csproj")
            .Build();

        var scan = SnapshotScanner().ScanSnapshot(
            snapshot, "docker-compose.yml",
            directory => (new RepositorySignals(directory), ["server/Api.csproj"]));

        Assert.Equal(["server"], scan.UnreadableDirectories);
        Assert.Contains("server/Api.csproj", scan.UnreadableReasons["server"], StringComparison.Ordinal);
    }
}
