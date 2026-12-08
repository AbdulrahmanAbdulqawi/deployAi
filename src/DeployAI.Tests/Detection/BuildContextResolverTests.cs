using DeployAI.Core.Detection;
using DeployAI.Infrastructure.Detection;
using static DeployAI.Tests.Detection.DotnetWorkspaceMapperTests;

namespace DeployAI.Tests.Detection;

/// <summary>
/// DD-3's build context: the lowest directory holding the unit and everything it references, widened
/// to where restore or install must run.
///
/// D7 in <c>docs/research/deployat-current-detection.md</c> is the failure this exists for: an API
/// referencing <c>../../shared/Lib/Lib.csproj</c> got a build root of only its own parent, so the
/// generated Dockerfile's <c>COPY . .</c> never saw <c>shared/</c> and the build could not restore. The
/// answer here names the reference that widened the context, so the user sees why it is not the
/// project's own folder.
/// </summary>
public class BuildContextResolverTests
{
    private static ResolvedBuildContext Resolve(RepositorySnapshot snapshot, string manifestPath)
    {
        var map = WorkspaceMap.Build(snapshot);
        var unit = Assert.Single(map.Units, u => u.ManifestPath == manifestPath);
        return BuildContextResolver.Resolve(unit, map, snapshot);
    }

    private static void AssertDetected(DetectedValue<string> value, string expected)
    {
        Assert.Equal(DetectionStatus.Detected, value.Status);
        Assert.Equal(expected, value.Value);
        Assert.NotEmpty(value.Evidence);
    }

    // ---- .NET ------------------------------------------------------------------------------------

    [Fact]
    public void Fixture8_TheApi_IsWidenedByTheLibrariesItReferences()
    {
        var resolved = Resolve(Fixture8(), "src/Api/Api.csproj");

        AssertDetected(resolved.BuildContext, "src");
        Assert.Contains(resolved.BuildContext.Evidence, e => e.Path == "src/Api/Api.csproj" && e.Fact.Contains("src/Domain/Domain.csproj", StringComparison.Ordinal));
        Assert.Contains(resolved.BuildContext.Evidence, e => e.Path == "src/Api/Api.csproj" && e.Fact.Contains("src/Infrastructure/Infrastructure.csproj", StringComparison.Ordinal));
        Assert.Equal(resolved.BuildContext.Value, resolved.WorkingDirectory.Value);
    }

    [Fact]
    public void Fixture8_TheWorker_ReachesDomainTransitively_ThroughInfrastructure()
    {
        var resolved = Resolve(Fixture8(), "src/Worker/Worker.csproj");

        AssertDetected(resolved.BuildContext, "src");
        Assert.Contains(resolved.BuildContext.Evidence, e => e.Path == "src/Infrastructure/Infrastructure.csproj"
                                                             && e.Fact.Contains("src/Domain/Domain.csproj", StringComparison.Ordinal));
    }

    [Fact]
    public void Fixture8_TheTestProject_ReachesAcrossToSrc_SoItsContextIsTheRoot()
    {
        AssertDetected(Resolve(Fixture8(), "tests/Api.Tests/Api.Tests.csproj").BuildContext, "");
    }

    [Fact]
    public void Fixture9_AnApiThatReferencesNothing_IsItsOwnDirectory()
    {
        var resolved = Resolve(Fixture9(), "src/Api/Api.csproj");

        AssertDetected(resolved.BuildContext, "src/Api");
        AssertDetected(resolved.WorkingDirectory, "src/Api");
    }

    [Fact]
    public void Fixture11_NoSolution_TheContextIsBackendSrc()
    {
        var resolved = Resolve(Fixture11(), "backend/src/YemenHub.Api/YemenHub.Api.csproj");

        AssertDetected(resolved.BuildContext, "backend/src");
        AssertDetected(resolved.WorkingDirectory, "backend/src");
    }

    [Fact]
    public void D7_AReferenceToSharedTwoLevelsUp_WidensToTheCommonAncestor_AndSaysWhich()
    {
        var resolved = Resolve(D7(), "services/api/Api.csproj");

        AssertDetected(resolved.BuildContext, "");
        Assert.Contains(resolved.BuildContext.Evidence, e => e.Path == "services/api/Api.csproj"
                                                             && e.Fact.Contains(@"..\..\shared\Lib\Lib.csproj", StringComparison.Ordinal)
                                                             && e.Fact.Contains("shared/Lib/Lib.csproj", StringComparison.Ordinal));
    }

    [Fact]
    public void DirectoryBuildPropsAboveTheProjects_WidensTheContextToItsDirectory()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("backend/Directory.Build.props", "<Project><PropertyGroup><Nullable>enable</Nullable></PropertyGroup></Project>")
            .File("backend/src/Api/Api.csproj", Web(@"..\Domain\Domain.csproj"))
            .File("backend/src/Domain/Domain.csproj", Lib())
            .Build();

        var resolved = Resolve(snapshot, "backend/src/Api/Api.csproj");

        AssertDetected(resolved.BuildContext, "backend");
        Assert.Contains(resolved.BuildContext.Evidence, e => e.Path == "backend/Directory.Build.props");
        Assert.Equal("backend", resolved.WorkingDirectory.Value);
    }

    [Theory]
    [InlineData("global.json")]
    [InlineData("Directory.Packages.props")]
    [InlineData("nuget.config")]
    [InlineData("NuGet.Config")]
    public void RestoreFilesAtTheRoot_WidenToTheRoot(string file)
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File(file, "<configuration />")
            .File("backend/src/Api/Api.csproj", Web())
            .Build();

        var resolved = Resolve(snapshot, "backend/src/Api/Api.csproj");

        AssertDetected(resolved.BuildContext, "");
        Assert.Contains(resolved.BuildContext.Evidence, e => e.Path == file);
    }

    [Fact]
    public void TheHighestRestoreFile_Wins_AndEveryOneAboveTheProjectsIsEvidence()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("global.json", """{"sdk":{"version":"8.0.100"}}""")
            .File("backend/Directory.Build.props", "<Project />")
            .File("backend/src/Api/Api.csproj", Web())
            .Build();

        var resolved = Resolve(snapshot, "backend/src/Api/Api.csproj");

        AssertDetected(resolved.BuildContext, "");
        Assert.Contains(resolved.BuildContext.Evidence, e => e.Path == "global.json");
        Assert.Contains(resolved.BuildContext.Evidence, e => e.Path == "backend/Directory.Build.props");
    }

    [Fact]
    public void ARestoreFileBelowTheProject_DoesNotWiden()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("backend/src/Api/Api.csproj", Web())
            .File("backend/src/Api/nuget.config", "<configuration />")
            .Build();

        AssertDetected(Resolve(snapshot, "backend/src/Api/Api.csproj").BuildContext, "backend/src/Api");
    }

    [Fact]
    public void AnUnreadableReferencedProject_StillWidens_ButWithLessConfidence()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("src/Api/Api.csproj", Web(@"..\Domain\Domain.csproj"))
            .Path("src/Domain/Domain.csproj")
            .Unreadable("src/Domain/Domain.csproj", UnreadableReason.ReadFailed)
            .Build();

        var full = Resolve(Fixture8(), "src/Api/Api.csproj").BuildContext;
        var partial = Resolve(snapshot, "src/Api/Api.csproj").BuildContext;

        AssertDetected(partial, "src");
        Assert.True(partial.Confidence < full.Confidence);
        Assert.Contains(partial.Evidence, e => e.Path == "src/Domain/Domain.csproj");
    }

    [Fact]
    public void D6_TheAppBesideItsTests_IsNotWidenedByTheTestProject()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("App/App.csproj", Web())
            .File("App/App.Tests.csproj", Test("App.csproj", @"..\shared\Testing\Testing.csproj"))
            .File("shared/Testing/Testing.csproj", Lib())
            .Build();

        AssertDetected(Resolve(snapshot, "App/App.csproj").BuildContext, "App");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("backend")]
    public void ARestoreFileTheListingCouldNotSee_LowersConfidence_AndSaysWhere(string? truncatedSubtree)
    {
        // A Directory.Packages.props cut from a truncated listing would give a context that cannot
        // restore — D7 again — so "could not look" must not read as "nothing there".
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("backend/src/Api/Api.csproj", Web())
            .Truncated(truncatedSubtree)
            .Build();
        var complete = SnapshotFixture.Repo("o/r").File("backend/src/Api/Api.csproj", Web()).Build();

        var partial = Resolve(snapshot, "backend/src/Api/Api.csproj").BuildContext;
        var full = Resolve(complete, "backend/src/Api/Api.csproj").BuildContext;

        AssertDetected(partial, "backend/src/Api");
        Assert.True(partial.Confidence < full.Confidence);
        Assert.Contains(partial.Evidence, e => e.Fact.Contains("could not see 'backend'", StringComparison.Ordinal));
    }

    [Fact]
    public void ATruncatedRegionBesideTheProjects_DoesNotLowerConfidence()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("backend/src/Api/Api.csproj", Web())
            .Truncated("frontend")
            .Build();

        var resolved = Resolve(snapshot, "backend/src/Api/Api.csproj").BuildContext;

        AssertDetected(resolved, "backend/src/Api");
        Assert.Equal(0.9, resolved.Confidence);
    }

    [Fact]
    public void AReferenceThatDiffersOnlyInLetterCase_IsNamed_AndLowersConfidence()
    {
        // Authored on Windows: ..\..\Shared\lib resolves there, and fails a Linux build.
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("services/api/Api.csproj", Web(@"..\..\Shared\lib\Lib.csproj"))
            .File("shared/Lib/Lib.csproj", Lib())
            .Build();

        var resolved = Resolve(snapshot, "services/api/Api.csproj").BuildContext;

        Assert.Equal(DetectionStatus.Detected, resolved.Status);
        Assert.True(resolved.Confidence < 0.9);
        Assert.Contains(resolved.Evidence, e => e.Path == "services/api/Api.csproj"
                                                && e.Fact.Contains(@"..\..\Shared\lib\Lib.csproj", StringComparison.Ordinal)
                                                && e.Fact.Contains("'shared/Lib/Lib.csproj'", StringComparison.Ordinal)
                                                && e.Fact.Contains("letter case", StringComparison.Ordinal));
    }

    [Fact]
    public void AReferenceToAFileTheRepositoryDoesNotHave_IsNamed()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("services/api/Api.csproj", Web(@"..\Gone\Gone.csproj"))
            .Build();

        var resolved = Resolve(snapshot, "services/api/Api.csproj").BuildContext;

        Assert.True(resolved.Confidence < 0.9);
        Assert.Contains(resolved.Evidence, e => e.Fact.Contains(@"..\Gone\Gone.csproj", StringComparison.Ordinal)
                                                && e.Fact.Contains("does not exist", StringComparison.Ordinal));
    }

    // ---- Node ------------------------------------------------------------------------------------

    private static RepositorySnapshot Fixture2() => SnapshotFixture.Repo("o/r")
        .File("package.json", """{"name":"monorepo","private":true,"scripts":{"build":"turbo build"},"devDependencies":{"turbo":"^2.0.0"}}""")
        .File("pnpm-workspace.yaml", "packages:\n  - \"apps/*\"\n  - 'packages/*'\n")
        .Path("pnpm-lock.yaml", 120_000)
        .File("turbo.json", """{"tasks":{"build":{"dependsOn":["^build"]}}}""")
        .File("apps/web/package.json", """{"name":"web","dependencies":{"next":"14.2.0","ui":"workspace:*"},"devDependencies":{"tsconfig":"workspace:*"}}""")
        .File("packages/ui/package.json", """{"name":"ui","devDependencies":{"tsconfig":"workspace:*"}}""")
        .File("packages/tsconfig/package.json", """{"name":"tsconfig"}""")
        .Build();

    [Fact]
    public void Fixture2_AWorkspaceMemberWithALockfileAtTheRoot_BuildsFromTheRoot_AndTurboRunsThere()
    {
        var resolved = Resolve(Fixture2(), "apps/web/package.json");

        AssertDetected(resolved.BuildContext, "");
        Assert.Contains(resolved.BuildContext.Evidence, e => e.Path == "pnpm-lock.yaml");
        AssertDetected(resolved.WorkingDirectory, "");
        Assert.Contains(resolved.WorkingDirectory.Evidence, e => e.Path == "turbo.json");
    }

    [Fact]
    public void AWorkspaceMemberWithNoOrchestrator_WorksInItsOwnDirectory()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("package.json", """{"name":"root","private":true,"workspaces":["apps/*"]}""")
            .Path("package-lock.json")
            .File("apps/web/package.json", """{"name":"web","dependencies":{"vite":"^5"}}""")
            .Build();

        var resolved = Resolve(snapshot, "apps/web/package.json");

        AssertDetected(resolved.BuildContext, "");
        AssertDetected(resolved.WorkingDirectory, "apps/web");
    }

    [Fact]
    public void Fixture23_IsolatedClientAndServer_EachIsItsOwnContext()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("client/package.json", """{"name":"client","dependencies":{"react":"^18"},"devDependencies":{"vite":"^5"}}""")
            .Path("client/package-lock.json")
            .File("server/package.json", """{"name":"server","dependencies":{"express":"^4"}}""")
            .Path("server/yarn.lock")
            .Build();

        var client = Resolve(snapshot, "client/package.json");
        var server = Resolve(snapshot, "server/package.json");

        AssertDetected(client.BuildContext, "client");
        AssertDetected(client.WorkingDirectory, "client");
        AssertDetected(server.BuildContext, "server");
        AssertDetected(server.WorkingDirectory, "server");
    }

    // ---- Everything else -------------------------------------------------------------------------

    [Fact]
    public void OtherEcosystems_DefaultToTheAppRoot_AndSayWhy()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("services/api/pyproject.toml", "[project]\nname = \"api\"\n")
            .Build();

        var resolved = Resolve(snapshot, "services/api/pyproject.toml");

        Assert.Equal(DetectionStatus.Defaulted, resolved.BuildContext.Status);
        Assert.Equal("services/api", resolved.BuildContext.Value);
        Assert.False(string.IsNullOrWhiteSpace(resolved.BuildContext.Reason));
        Assert.Equal(DetectionStatus.Defaulted, resolved.WorkingDirectory.Status);
        Assert.Equal("services/api", resolved.WorkingDirectory.Value);
    }
}
