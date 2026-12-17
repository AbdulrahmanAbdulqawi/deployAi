using DeployAI.Core.Deployments.Adapters;
using DeployAI.Core.Deployments.Graph;
using DeployAI.Core.Detection;
using DeployAI.Infrastructure.Adapters;
using DeployAI.Infrastructure.GitHub;
using DeployAI.Tests.Detection;
using Moq;

namespace DeployAI.Tests.Graph;

/// <summary>
/// The entry point: a repository snapshot in, a <see cref="DeploymentGraph"/> out. Composes the compose
/// reader, the signals for each build context and the graph builder, so that production code can answer
/// "what shape is this app?" without the answer being keyed to Angular and .NET.
/// </summary>
/// <remarks>
/// The listing scan (<c>ScanAsync</c>) and its tests went in plan item 1.39: readiness's fallback for a
/// repository detection could not read now answers "could not check" instead of scanning again.
/// </remarks>
public class RepositoryGraphScannerTests
{
    // ---- Plan item 1.34: the snapshot entry readiness uses once detection has read the repository ----

    private const string DotnetProject =
        "<Project Sdk=\"Microsoft.NET.Sdk.Web\"><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>";

    /// <summary>A scanner with the real adapters; it has no way to list or read the repository.</summary>
    private static RepositoryGraphScanner SnapshotScanner()
    {
        var adapters = new Mock<IFrameworkAdapterFactory>();
        adapters.SetupGet(a => a.All).Returns([new AngularAdapter(), new DotnetAdapter(), new NodeExpressAdapter()]);
        return new RepositoryGraphScanner(adapters.Object);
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
