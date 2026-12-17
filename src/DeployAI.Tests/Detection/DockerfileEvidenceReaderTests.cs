using DeployAI.Core.Deployments.Generation;
using DeployAI.Core.Detection;
using DeployAI.Infrastructure.Detection.Explicit;

namespace DeployAI.Tests.Detection;

/// <summary>
/// A user's own Dockerfile, read as evidence: where it must be built from, which project it runs, and
/// the port it listens on.
///
/// D12 in <c>docs/research/deployat-current-detection.md</c>: the old analyzer compared the first
/// segment of each COPY source with the Dockerfile's directory, so <c>apps/api/Dockerfile</c> copying
/// <c>apps/api/package.json</c> saw <c>apps</c>, not <c>apps/api</c>, chose <c>apps/api</c> as the
/// context, and the build failed on a path that is not there. The context is now the directory in which
/// every COPY source actually exists in the snapshot.
///
/// D8: the entry project was returned relative to the build context and stored as if it were
/// repo-relative, so <c>backend/Dockerfile</c> copying <c>src/Api/Api.csproj</c> pointed every later scan
/// at <c>src/Api</c> at the root, where nothing is. AppRoot is now always a repository path.
/// </summary>
public class DockerfileEvidenceReaderTests
{
    private const string MirqabDockerfile = """
        FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
        WORKDIR /src
        COPY src/Mirqab.Api/Mirqab.Api.csproj src/Mirqab.Api/
        RUN dotnet restore src/Mirqab.Api/Mirqab.Api.csproj
        COPY . .
        RUN dotnet publish src/Mirqab.Api/Mirqab.Api.csproj -c Release -o /app

        FROM mcr.microsoft.com/dotnet/aspnet:8.0
        WORKDIR /app
        COPY --from=build /app .
        EXPOSE 8080
        ENTRYPOINT ["dotnet", "Mirqab.Api.dll"]
        """;

    private const string BackendApiDockerfile = """
        FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
        WORKDIR /src
        COPY src/Api/Api.csproj src/Api/
        RUN dotnet restore src/Api/Api.csproj
        COPY . .
        RUN dotnet publish src/Api/Api.csproj -c Release -o /app

        FROM mcr.microsoft.com/dotnet/aspnet:8.0
        WORKDIR /app
        COPY --from=build /app .
        EXPOSE 5000
        ENTRYPOINT dotnet Api.dll
        """;

    /// <summary>Fixture 21's Dockerfile: the standalone Next.js image from Next's own example.</summary>
    internal const string NextDockerfile = """
        FROM node:20-alpine AS deps
        WORKDIR /app
        COPY package.json package-lock.json ./
        RUN npm ci

        FROM node:20-alpine AS builder
        WORKDIR /app
        COPY --from=deps /app/node_modules ./node_modules
        COPY . .
        RUN npm run build

        FROM node:20-alpine AS runner
        WORKDIR /app
        ENV NODE_ENV=production
        COPY --from=builder /app/public ./public
        COPY --from=builder --chown=nextjs:nodejs /app/.next/standalone ./
        EXPOSE 3000
        CMD ["node", "server.js"]
        """;

    private static void AssertDetected<T>(DetectedValue<T> value, T expected, double confidence)
    {
        Assert.Equal(DetectionStatus.Detected, value.Status);
        Assert.Equal(expected, value.Value);
        Assert.Equal(confidence, value.Confidence, 3);
        Assert.NotEmpty(value.Evidence);
        Assert.All(value.Evidence, e =>
        {
            Assert.Equal(ExplicitConfig.Detector, e.Detector);
            Assert.Equal(EvidenceTiers.ExplicitConfig, e.Tier);
        });
    }

    // ---- Build context -------------------------------------------------------------------------

    [Fact]
    public void D12_AnAppsApiDockerfile_CopyingFromTheRoot_IsBuiltFromTheRoot()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("apps/api/Dockerfile", "FROM node:20\nWORKDIR /app\nCOPY apps/api/package.json ./\nRUN npm install\nCOPY apps/api/ ./\nEXPOSE 4000\nCMD [\"node\", \"index.js\"]\n")
            .File("apps/api/package.json", "{}")
            .Path("apps/api/index.js")
            .Build();

        var dockerfile = DockerfileEvidenceReader.Read(snapshot, "apps/api/Dockerfile");

        AssertDetected(dockerfile.BuildContext, "", 0.9);
        Assert.Contains(dockerfile.BuildContext.Evidence, e => e.Fact.Contains("apps/api/package.json", StringComparison.Ordinal));
        AssertDetected(dockerfile.EntryManifest, "apps/api/package.json", 0.8);
        Assert.Equal("apps/api", dockerfile.AppRoot.Value);
        Assert.Equal(DetectionStatus.Detected, dockerfile.AppRoot.Status);
        AssertDetected(dockerfile.Port, 4000, 1.0);
    }

    [Fact]
    public void D8_Mirqab_RootDockerfile_AppRootIsTheEntryProjectsDirectory()
    {
        var snapshot = SnapshotFixture.Repo("o/mirqab")
            .File("Dockerfile", MirqabDockerfile)
            .File("src/Mirqab.Api/Mirqab.Api.csproj", "<Project Sdk=\"Microsoft.NET.Sdk.Web\" />")
            .File("src/Mirqab.Domain/Mirqab.Domain.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />")
            .Build();

        var dockerfile = DockerfileEvidenceReader.Read(snapshot, "Dockerfile");

        Assert.Equal(DockerfileOwnership.User, dockerfile.Owner);
        AssertDetected(dockerfile.BuildContext, "", 1.0);
        AssertDetected(dockerfile.EntryManifest, "src/Mirqab.Api/Mirqab.Api.csproj", 0.9);
        Assert.Contains(dockerfile.EntryManifest.Evidence, e => e.Fact.Contains("Mirqab.Api.dll", StringComparison.Ordinal));
        Assert.Equal("src/Mirqab.Api", dockerfile.AppRoot.Value);
        AssertDetected(dockerfile.Port, 8080, 1.0);
    }

    [Fact]
    public void D8_BackendDockerfile_ContextIsBackend_AndAppRootIsRepositoryRelative()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("backend/Dockerfile", BackendApiDockerfile)
            .File("backend/src/Api/Api.csproj", "<Project Sdk=\"Microsoft.NET.Sdk.Web\" />")
            .Build();

        var dockerfile = DockerfileEvidenceReader.Read(snapshot, "backend/Dockerfile");

        AssertDetected(dockerfile.BuildContext, "backend", 1.0);
        Assert.Contains(dockerfile.BuildContext.Evidence, e => e.Fact == "COPY src/Api/Api.csproj exists under backend");
        AssertDetected(dockerfile.EntryManifest, "backend/src/Api/Api.csproj", 0.9);
        Assert.Equal("backend/src/Api", dockerfile.AppRoot.Value);
        Assert.Equal(DetectionStatus.Detected, dockerfile.AppRoot.Status);
    }

    [Fact]
    public void ASourceThatExistsNowhere_IsInconclusive_NamingIt()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("backend/Dockerfile", BackendApiDockerfile)
            .File("backend/src/Other/Other.csproj", "<Project />")
            .Build();

        var dockerfile = DockerfileEvidenceReader.Read(snapshot, "backend/Dockerfile");

        Assert.Equal(DetectionStatus.Inconclusive, dockerfile.BuildContext.Status);
        Assert.Contains("src/Api/Api.csproj", dockerfile.BuildContext.Reason, StringComparison.Ordinal);
        Assert.Equal(DetectionStatus.Inconclusive, dockerfile.AppRoot.Status);
    }

    [Fact]
    public void ATruncatedRegion_ThatWouldDecide_IsInconclusive_NamingTheRegion()
    {
        // Under backend/ the listing was cut short: backend/src/Api/Api.csproj may well exist there,
        // and if it does the context is backend. Falling through to the root would be a guess.
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("backend/Dockerfile", BackendApiDockerfile)
            .File("src/Api/Api.csproj", "<Project />")
            .Truncated("backend/src")
            .Build();

        var dockerfile = DockerfileEvidenceReader.Read(snapshot, "backend/Dockerfile");

        Assert.Equal(DetectionStatus.Inconclusive, dockerfile.BuildContext.Status);
        Assert.Contains("backend/src", dockerfile.BuildContext.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void OnlyCopyDotDot_IsTheDockerfilesOwnDirectory_WithLowConfidence()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("services/api/Dockerfile", "FROM golang:1.22\nWORKDIR /src\nCOPY . .\nRUN go build -o /app\nCMD [\"/app\"]\n")
            .Path("services/api/main.go")
            .Build();

        var dockerfile = DockerfileEvidenceReader.Read(snapshot, "services/api/Dockerfile");

        AssertDetected(dockerfile.BuildContext, "services/api", 0.6);
        Assert.Equal(DetectionStatus.Defaulted, dockerfile.AppRoot.Status);
        Assert.Equal("services/api", dockerfile.AppRoot.Value);
        Assert.Equal(DetectionStatus.Inconclusive, dockerfile.Port.Status);
        Assert.Equal("no EXPOSE DeployAt can read", dockerfile.Port.Reason);
    }

    [Fact]
    public void ASourceEscapingEveryCandidate_IsInconclusive()
    {
        // Docker cannot copy from above its context, so ../shared names nothing any context can hold.
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("services/api/Dockerfile", "FROM golang:1.22\nCOPY ../shared/lib.go ./shared/\nCOPY . .\n")
            .Path("services/api/main.go")
            .Path("services/shared/lib.go")
            .Build();

        var dockerfile = DockerfileEvidenceReader.Read(snapshot, "services/api/Dockerfile");

        Assert.Equal(DetectionStatus.Inconclusive, dockerfile.BuildContext.Status);
        Assert.Contains("../shared/lib.go", dockerfile.BuildContext.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void ADotDotThatStaysInsideTheCandidate_IsResolved()
    {
        // From services, api/../shared/lib.go is services/shared/lib.go; from services/api it would be
        // services/api/shared/lib.go, which is not there.
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("services/api/Dockerfile", "FROM golang:1.22\nCOPY api/../shared/lib.go ./shared/\nCOPY api/main.go ./\n")
            .Path("services/api/main.go")
            .Path("services/shared/lib.go")
            .Build();

        AssertDetected(DockerfileEvidenceReader.Read(snapshot, "services/api/Dockerfile").BuildContext, "services", 0.9);
    }

    [Fact]
    public void AGlobSource_NeedsItsDirectoryToExist()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("api/Dockerfile", "FROM node:20\nCOPY api/src/*.js ./\n")
            .Path("api/src/index.js")
            .Build();

        AssertDetected(DockerfileEvidenceReader.Read(snapshot, "api/Dockerfile").BuildContext, "", 0.9);
    }

    [Fact]
    public void FlagsBeforeTheSource_AreNotTakenForTheSource()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("web/Dockerfile", "FROM node:20\nCOPY --chown=node:node web/package.json ./\n")
            .File("web/package.json", "{}")
            .Build();

        var dockerfile = DockerfileEvidenceReader.Read(snapshot, "web/Dockerfile");

        AssertDetected(dockerfile.BuildContext, "", 0.9);
        Assert.Equal("web", dockerfile.AppRoot.Value);
    }

    // ---- Ownership -----------------------------------------------------------------------------

    [Fact]
    public void ADeployAtMarkedDockerfile_IsOwnedByDeployAt()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("backend/Dockerfile", GeneratedDockerfile.WithMarker(BackendApiDockerfile))
            .File("backend/src/Api/Api.csproj", "<Project />")
            .Build();

        Assert.Equal(DockerfileOwnership.DeployAt, DockerfileEvidenceReader.Read(snapshot, "backend/Dockerfile").Owner);
    }

    [Fact]
    public void Fixture21_NextAppWithAHandWrittenRootDockerfile_IsTheUsers_AndIsRead()
    {
        var result = ExplicitConfig.Read(Fixture21());

        var dockerfile = Assert.Single(result.Dockerfiles);
        Assert.Equal("Dockerfile", dockerfile.Path);
        Assert.Equal(DockerfileOwnership.User, dockerfile.Owner);
        AssertDetected(dockerfile.BuildContext, "", 1.0);
        AssertDetected(dockerfile.EntryManifest, "package.json", 0.8);
        Assert.Equal("", dockerfile.AppRoot.Value);
        AssertDetected(dockerfile.Port, 3000, 1.0);
        Assert.Empty(result.ComposeFiles);
    }

    [Fact]
    public void OnlyFilesNamedExactlyDockerfile_AreRead_VariantsAreLeftToCompose()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("Dockerfile.dev", "FROM node:20\nCOPY . .\n")
            .File("api.dockerfile", "FROM node:20\nCOPY . .\n")
            .File("api/Dockerfile", "FROM node:20\nCOPY . .\n")
            .File("node_modules/x/Dockerfile", "FROM node:20\n")
            .Build();

        var result = ExplicitConfig.Read(snapshot);

        Assert.Equal(["api/Dockerfile"], result.Dockerfiles.Select(d => d.Path));
    }

    // ---- Could not look ------------------------------------------------------------------------

    [Fact]
    public void AnUnreadableDockerfile_SaysSo_InsteadOfGuessing()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .Path("api/Dockerfile", 400_000)
            .Unreadable("api/Dockerfile", UnreadableReason.TooLarge)
            .Build();

        var result = ExplicitConfig.Read(snapshot);

        var dockerfile = Assert.Single(result.Dockerfiles);
        Assert.Equal(DetectionStatus.Inconclusive, dockerfile.BuildContext.Status);
        Assert.Equal(DetectionStatus.Inconclusive, dockerfile.AppRoot.Status);
        Assert.Equal(DetectionStatus.Inconclusive, dockerfile.Port.Status);
        Assert.Contains("api/Dockerfile", dockerfile.BuildContext.Reason, StringComparison.Ordinal);
        Assert.Contains("api/Dockerfile", dockerfile.Port.Reason, StringComparison.Ordinal);
        // Unread is not "nobody wrote it": DeployAt must not treat it as free to replace.
        Assert.Equal(DockerfileOwnership.User, dockerfile.Owner);
        Assert.Contains(result.InconclusiveReasons, r => r.Contains("api/Dockerfile", StringComparison.Ordinal));
    }

    // ---- The entry assembly (moved here from the deleted Dockerfile analyser, plan item 1.45) ----

    [Theory]
    [InlineData("ENTRYPOINT [\"dotnet\", \"Mirqab.Api.dll\"]", "Mirqab.Api")]
    [InlineData("ENTRYPOINT dotnet Mirqab.Api.dll", "Mirqab.Api")]
    [InlineData("CMD [\"dotnet\", \"Shop.Web.dll\"]", "Shop.Web")]
    public void TheEntryAssembly_IsReadFromBothEntrypointForms(string line, string expected)
    {
        Assert.Equal(expected, DockerfileEvidenceReader.ExtractEntryAssemblyName($"FROM base\nCOPY . .\n{line}\n"));
    }

    /// <summary>
    /// No <c>dotnet X.dll</c> means no anchor: "unknown", never "probably the last project copied" — a
    /// wrong guess here sends every later config lookup to the wrong directory with no sign anything is off.
    /// </summary>
    [Theory]
    [InlineData("COPY src/Mirqab.Api/Mirqab.Api.csproj src/Mirqab.Api/")]
    [InlineData("CMD [\"node\", \"server.js\"]")]
    public void NoDotnetEntrypoint_IsNoEntryAssembly(string dockerfile)
    {
        Assert.Null(DockerfileEvidenceReader.ExtractEntryAssemblyName(dockerfile));
    }

    /// <summary>
    /// An entry point naming an assembly that no COPY'd project matches places no project: the image's
    /// own declaration is the evidence, and it points at nothing in the context.
    /// </summary>
    [Fact]
    public void AnEntrypointNoCopiedProjectMatches_PlacesNoProjectByThatName()
    {
        var snapshot = SnapshotFixture.Repo("o/other")
            .File("Dockerfile", "FROM mcr.microsoft.com/dotnet/sdk:8.0\nWORKDIR /src\nCOPY src/Other.Api/Other.Api.csproj src/Other.Api/\nENTRYPOINT [\"dotnet\", \"Mirqab.Api.dll\"]\n")
            .File("src/Other.Api/Other.Api.csproj", """<Project Sdk="Microsoft.NET.Sdk.Web" />""")
            .Build();

        var dockerfile = DockerfileEvidenceReader.Read(snapshot, "Dockerfile");

        Assert.NotEqual("src/Mirqab.Api/Mirqab.Api.csproj", dockerfile.EntryManifest.Value);
        Assert.NotEqual("src/Mirqab.Api", dockerfile.AppRoot.Value);
    }

    internal static RepositorySnapshot Fixture21() => SnapshotFixture.Repo("o/next-docker")
        .File("Dockerfile", NextDockerfile)
        .File("package.json", """{ "name": "site", "dependencies": { "next": "14.2.0", "react": "18.3.0" } }""")
        .Path("package-lock.json")
        .File("next.config.js", "module.exports = { output: 'standalone' };")
        .Path("app/page.tsx")
        .Path("public/favicon.ico")
        .Build();
}
