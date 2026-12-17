using DeployAI.Core.Detection;
using DeployAI.Infrastructure.Detection;

namespace DeployAI.Tests.Detection;

/// <summary>
/// The .NET mapper (plan item 1.9): solutions become workspaces, every project file becomes a unit
/// classified by SDK and <c>OutputType</c>, and <c>ProjectReference</c>s become edges.
///
/// The fixture numbers are research §6.4's; the D-numbers are incidents in
/// <c>docs/research/deployat-current-detection.md</c>. D6: a test project sorted ahead of the app beside
/// it and was deployed as the server. D14: YemenHub's <c>backend/src</c> holds only project directories
/// and no solution, and setup refused it as "unreadable" — the same refusal followed a <c>.slnx</c>,
/// which nothing read.
/// </summary>
public class DotnetWorkspaceMapperTests
{
    internal const string WebSdk = """<Project Sdk="Microsoft.NET.Sdk.Web"><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup>{0}</Project>""";
    internal const string LibSdk = """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup>{0}</Project>""";
    internal const string WorkerSdk = """<Project Sdk="Microsoft.NET.Sdk.Worker">{0}</Project>""";

    internal static string Web(params string[] references) => Project(WebSdk, references);
    internal static string Lib(params string[] references) => Project(LibSdk, references);
    internal static string Worker(params string[] references) => Project(WorkerSdk, references);

    internal static string Test(params string[] references) => $"""
        <Project Sdk="Microsoft.NET.Sdk">
          <ItemGroup>
            <PackageReference Include="Microsoft.NET.Test.Sdk" Version="17.10.0" />
            <PackageReference Include="xunit" Version="2.9.0" />
          </ItemGroup>
          {Refs(references)}
        </Project>
        """;

    private static string Project(string template, string[] references) => string.Format(template, Refs(references));

    private static string Refs(string[] references) =>
        references.Length == 0
            ? ""
            : "<ItemGroup>" + string.Concat(references.Select(r => $"<ProjectReference Include=\"{r}\" />")) + "</ItemGroup>";

    internal static string Slnx(params string[] projects) =>
        "<Solution>\n  <Folder Name=\"/src/\">\n"
        + string.Concat(projects.Select(p => $"    <Project Path=\"{p}\" />\n"))
        + "  </Folder>\n</Solution>\n";

    internal static string Sln(params string[] projects) =>
        "Microsoft Visual Studio Solution File, Format Version 12.00\n"
        + string.Concat(projects.Select((p, i) =>
            $"Project(\"{{9A19103F-16F7-4668-BE54-9A1E7A4F7556}}\") = \"{Path.GetFileNameWithoutExtension(p.Replace('\\', '/'))}\", \"{p}\", \"{{00000000-0000-0000-0000-00000000000{i}}}\"\nEndProject\n"));

    /// <summary>
    /// Fixture 8: a <c>.slnx</c> with an API (Web SDK), a Worker, two libraries and a test project.
    /// </summary>
    internal static RepositorySnapshot Fixture8() => SnapshotFixture.Repo("o/r")
        .File("App.slnx", Slnx(
            "src/Api/Api.csproj", "src/Worker/Worker.csproj", "src/Domain/Domain.csproj",
            "src/Infrastructure/Infrastructure.csproj", "tests/Api.Tests/Api.Tests.csproj"))
        .File("src/Api/Api.csproj", Web(@"..\Domain\Domain.csproj", @"..\Infrastructure\Infrastructure.csproj"))
        .File("src/Worker/Worker.csproj", Worker(@"..\Infrastructure\Infrastructure.csproj"))
        .File("src/Domain/Domain.csproj", Lib())
        .File("src/Infrastructure/Infrastructure.csproj", Lib(@"..\Domain\Domain.csproj"))
        .File("tests/Api.Tests/Api.Tests.csproj", Test(@"..\..\src\Api\Api.csproj"))
        .Build();

    /// <summary>Fixture 9: a classic <c>.sln</c> at the root, no project file there.</summary>
    internal static RepositorySnapshot Fixture9() => SnapshotFixture.Repo("o/r")
        .File("Shop.sln", Sln(@"src\Api\Api.csproj", @"tests\Api.Tests\Api.Tests.csproj"))
        .File("src/Api/Api.csproj", Web())
        .File("tests/Api.Tests/Api.Tests.csproj", Test(@"..\..\src\Api\Api.csproj"))
        .Build();

    /// <summary>
    /// Fixture 11, YemenHub's shape (D14): <c>backend/src/{Api,Modules,Persistence}</c> with no solution
    /// file anywhere, and an Angular <c>frontend/</c>.
    /// </summary>
    internal static RepositorySnapshot Fixture11() => SnapshotFixture.Repo("o/r")
        .File("backend/src/YemenHub.Api/YemenHub.Api.csproj", Web(@"..\YemenHub.Modules\YemenHub.Modules.csproj", @"..\YemenHub.Persistence\YemenHub.Persistence.csproj"))
        .File("backend/src/YemenHub.Modules/YemenHub.Modules.csproj", Lib(@"..\YemenHub.Persistence\YemenHub.Persistence.csproj"))
        .File("backend/src/YemenHub.Persistence/YemenHub.Persistence.csproj", Lib())
        .File("frontend/package.json", """{"name":"frontend","dependencies":{"@angular/core":"^18"}}""")
        .Path("frontend/package-lock.json")
        .Build();

    /// <summary>D7: the API at <c>services/api</c> references <c>../../shared/Lib</c>.</summary>
    internal static RepositorySnapshot D7() => SnapshotFixture.Repo("o/r")
        .File("services/api/Api.csproj", Web(@"..\..\shared\Lib\Lib.csproj"))
        .File("shared/Lib/Lib.csproj", Lib())
        .Build();

    private static Unit UnitFor(WorkspaceMapResult result, string manifestPath) =>
        Assert.Single(result.Units, u => u.ManifestPath == manifestPath);

    [Fact]
    public void Fixture8_Slnx_IsOneWorkspace_TwoApplications_TwoLibraries_AndATest()
    {
        var result = WorkspaceMap.Build(Fixture8());

        var ws = Assert.Single(result.Workspaces);
        Assert.Equal("", ws.Path);
        Assert.Equal(Ecosystem.DotNet, ws.Ecosystem);
        Assert.Equal("App.slnx", ws.ManifestPath);
        Assert.Equal(PackageManagerNames.DotNet, ws.Manager.Value);
        Assert.Equal(DetectionStatus.Detected, ws.Manager.Status);
        Assert.Equal("App.slnx", Assert.Single(ws.Manager.Evidence).Path);

        Assert.Equal(5, result.Units.Count);
        Assert.All(result.Units, u => Assert.Equal("", u.WorkspaceRootPath));
        Assert.All(result.Units, u => Assert.Equal(Ecosystem.DotNet, u.Ecosystem));
        Assert.All(result.Units, u => Assert.True(u.ManifestReadable));

        Assert.Equal(UnitKind.Application, UnitFor(result, "src/Api/Api.csproj").Kind);
        Assert.Equal(UnitKind.Application, UnitFor(result, "src/Worker/Worker.csproj").Kind);
        Assert.Equal(UnitKind.Library, UnitFor(result, "src/Domain/Domain.csproj").Kind);
        Assert.Equal(UnitKind.Library, UnitFor(result, "src/Infrastructure/Infrastructure.csproj").Kind);
        Assert.Equal(UnitKind.Test, UnitFor(result, "tests/Api.Tests/Api.Tests.csproj").Kind);

        Assert.Equal(["src/Domain", "src/Infrastructure"], UnitFor(result, "src/Api/Api.csproj").DependsOn);
        Assert.Equal(["src/Infrastructure"], UnitFor(result, "src/Worker/Worker.csproj").DependsOn);
        Assert.Equal(["src/Domain"], UnitFor(result, "src/Infrastructure/Infrastructure.csproj").DependsOn);
        Assert.Equal(["src/Api"], UnitFor(result, "tests/Api.Tests/Api.Tests.csproj").DependsOn);
        Assert.Equal("Api", UnitFor(result, "src/Api/Api.csproj").Name);
        Assert.Empty(result.Ambiguities);
    }

    [Fact]
    public void Fixture9_RootSln_WithNoProjectAtTheRoot_MapsTheApiAndItsTests()
    {
        var result = WorkspaceMap.Build(Fixture9());

        var ws = Assert.Single(result.Workspaces);
        Assert.Equal("", ws.Path);
        Assert.Equal("Shop.sln", ws.ManifestPath);

        Assert.Equal(["src/Api", "tests/Api.Tests"], result.Units.Select(u => u.AppRoot));
        Assert.Equal(UnitKind.Application, UnitFor(result, "src/Api/Api.csproj").Kind);
        Assert.Equal(UnitKind.Test, UnitFor(result, "tests/Api.Tests/Api.Tests.csproj").Kind);
        Assert.Equal(["src/Api"], UnitFor(result, "tests/Api.Tests/Api.Tests.csproj").DependsOn);
        Assert.All(result.Units, u => Assert.Equal("", u.WorkspaceRootPath));
    }

    [Fact]
    public void Fixture11_NoSolution_EachProjectIsItsOwnWorkspace_AndTheEdgesAreStillThere()
    {
        var result = WorkspaceMap.Build(Fixture11());

        Assert.Equal(
            ["backend/src/YemenHub.Api", "backend/src/YemenHub.Modules", "backend/src/YemenHub.Persistence", "frontend"],
            result.Workspaces.Select(w => w.Path));
        Assert.All(result.Workspaces.Where(w => w.Path.StartsWith("backend", StringComparison.Ordinal)),
            w => Assert.Equal(Ecosystem.DotNet, w.Ecosystem));

        var api = UnitFor(result, "backend/src/YemenHub.Api/YemenHub.Api.csproj");
        Assert.Equal(UnitKind.Application, api.Kind);
        Assert.Equal("backend/src/YemenHub.Api", api.WorkspaceRootPath);
        Assert.Equal(["backend/src/YemenHub.Modules", "backend/src/YemenHub.Persistence"], api.DependsOn);
        Assert.Equal(["backend/src/YemenHub.Persistence"], UnitFor(result, "backend/src/YemenHub.Modules/YemenHub.Modules.csproj").DependsOn);
        Assert.Equal(UnitKind.Library, UnitFor(result, "backend/src/YemenHub.Persistence/YemenHub.Persistence.csproj").Kind);
        Assert.Equal(Ecosystem.Node, UnitFor(result, "frontend/package.json").Ecosystem);
    }

    [Fact]
    public void Fixture12_ASolutionThatIsASubsetOfAnother_OnlyTheSupersetIsAWorkspace()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("All.sln", Sln(@"src\Api\Api.csproj", @"src\Domain\Domain.csproj", @"src\Worker\Worker.csproj"))
            .File("Api.sln", Sln(@"src\Api\Api.csproj", @"src\Domain\Domain.csproj"))
            .File("src/Api/Api.csproj", Web(@"..\Domain\Domain.csproj"))
            .File("src/Domain/Domain.csproj", Lib())
            .File("src/Worker/Worker.csproj", Worker(@"..\Domain\Domain.csproj"))
            .Build();

        var result = WorkspaceMap.Build(snapshot);

        var ws = Assert.Single(result.Workspaces);
        Assert.Equal("All.sln", ws.ManifestPath);
        Assert.Equal(3, result.Units.Count);
        Assert.Empty(result.Ambiguities);
    }

    [Fact]
    public void Fixture12_ANestedSubsetSolutionInASubdirectory_IsAbsorbedByTheRootSolution()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("All.slnx", Slnx("backend/Api/Api.csproj", "backend/Domain/Domain.csproj", "tests/Api.Tests/Api.Tests.csproj"))
            .File("backend/Backend.sln", Sln(@"Api\Api.csproj", @"Domain\Domain.csproj"))
            .File("backend/Api/Api.csproj", Web(@"..\Domain\Domain.csproj"))
            .File("backend/Domain/Domain.csproj", Lib())
            .File("tests/Api.Tests/Api.Tests.csproj", Test(@"..\..\backend\Api\Api.csproj"))
            .Build();

        var result = WorkspaceMap.Build(snapshot);

        var ws = Assert.Single(result.Workspaces);
        Assert.Equal("All.slnx", ws.ManifestPath);
        Assert.All(result.Units, u => Assert.Equal("", u.WorkspaceRootPath));
    }

    [Fact]
    public void Fixture12_OverlappingSolutionsNeitherContainingTheOther_AreAnAmbiguity()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("Api.sln", Sln(@"src\Api\Api.csproj", @"src\Domain\Domain.csproj"))
            .File("Worker.sln", Sln(@"src\Worker\Worker.csproj", @"src\Domain\Domain.csproj"))
            .File("src/Api/Api.csproj", Web(@"..\Domain\Domain.csproj"))
            .File("src/Domain/Domain.csproj", Lib())
            .File("src/Worker/Worker.csproj", Worker(@"..\Domain\Domain.csproj"))
            .Build();

        var result = WorkspaceMap.Build(snapshot);

        var ambiguity = Assert.Single(result.Ambiguities);
        Assert.Equal(SpecOverrideFields.Solution, ambiguity.Field);
        Assert.Equal("solution", ambiguity.Field);
        Assert.Equal("", ambiguity.UnitPath);
        Assert.Equal(["Api.sln", "Worker.sln"], ambiguity.Candidates);
        Assert.False(string.IsNullOrWhiteSpace(ambiguity.Reason));

        // Every project is still exactly one unit, the shared library included.
        Assert.Equal(["src/Api", "src/Domain", "src/Worker"], result.Units.Select(u => u.AppRoot));
    }

    /// <summary>
    /// Fixture 12, disjoint folders that overlap: <c>a/A.sln</c> and <c>b/B.sln</c> live apart, and both
    /// list <c>shared/Domain</c>.
    /// </summary>
    internal static RepositorySnapshot Fixture12DisjointOverlap() => SnapshotFixture.Repo("o/r")
        .File("a/A.sln", Sln(@"Web\Web.csproj", @"..\shared\Domain\Domain.csproj"))
        .File("b/B.sln", Sln(@"Worker\Worker.csproj", @"..\shared\Domain\Domain.csproj"))
        .File("a/Web/Web.csproj", Web(@"..\..\shared\Domain\Domain.csproj"))
        .File("b/Worker/Worker.csproj", Worker(@"..\..\shared\Domain\Domain.csproj"))
        .File("shared/Domain/Domain.csproj", Lib())
        .Build();

    [Fact]
    public void Fixture12_DisjointFoldersThatOverlap_TheQuestionCarriesWhereEachSolutionPutsTheSharedProject()
    {
        var result = WorkspaceMap.Build(Fixture12DisjointOverlap());

        var ambiguity = Assert.Single(result.Ambiguities);
        Assert.Equal(SpecOverrideFields.Solution, ambiguity.Field);
        Assert.Equal("", ambiguity.UnitPath);
        Assert.Equal(["a/A.sln", "b/B.sln"], ambiguity.Candidates);
        Assert.Equal("a", UnitFor(result, "shared/Domain/Domain.csproj").WorkspaceRootPath);

        Assert.NotNull(ambiguity.Alternatives);
        Assert.Equal(["a/A.sln", "b/B.sln"], ambiguity.Alternatives!.Keys.OrderBy(k => k, StringComparer.Ordinal));
        foreach (var (solution, directory) in new[] { ("a/A.sln", "a"), ("b/B.sln", "b") })
        {
            var value = Assert.Single(ambiguity.Alternatives[solution]);
            Assert.Equal("shared/Domain", value.UnitPath);
            Assert.Equal(CandidateValue.WorkspaceRootField, value.Field);
            Assert.Equal(directory, value.Value);
            Assert.Equal(solution, value.Evidence.Path);
            Assert.Contains("shared/Domain/Domain.csproj", value.Evidence.Fact);
        }
    }

    [Fact]
    public void DisjointSolutions_AreTwoWorkspaces_WithNoQuestion()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("shop/Shop.sln", Sln(@"Shop.Api\Shop.Api.csproj"))
            .File("blog/Blog.slnx", Slnx("Blog.Api/Blog.Api.csproj"))
            .File("shop/Shop.Api/Shop.Api.csproj", Web())
            .File("blog/Blog.Api/Blog.Api.csproj", Web())
            .Build();

        var result = WorkspaceMap.Build(snapshot);

        Assert.Equal(["blog", "shop"], result.Workspaces.Select(w => w.Path));
        Assert.Equal("blog", UnitFor(result, "blog/Blog.Api/Blog.Api.csproj").WorkspaceRootPath);
        Assert.Equal("shop", UnitFor(result, "shop/Shop.Api/Shop.Api.csproj").WorkspaceRootPath);
        Assert.Empty(result.Ambiguities);
    }

    [Fact]
    public void D14_SlnxUnderBackend_IsRead_NotABlindSpot()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("backend/YemenHub.slnx", Slnx("src/YemenHub.Api/YemenHub.Api.csproj", "src/YemenHub.Modules/YemenHub.Modules.csproj"))
            .File("backend/src/YemenHub.Api/YemenHub.Api.csproj", Web(@"..\YemenHub.Modules\YemenHub.Modules.csproj"))
            .File("backend/src/YemenHub.Modules/YemenHub.Modules.csproj", Lib())
            .Build();

        var result = WorkspaceMap.Build(snapshot);

        var ws = Assert.Single(result.Workspaces);
        Assert.Equal("backend", ws.Path);
        Assert.Equal("backend/YemenHub.slnx", ws.ManifestPath);
        Assert.All(result.Units, u => Assert.Equal("backend", u.WorkspaceRootPath));
    }

    [Fact]
    public void D6_TestProjectBesideTheApp_IsTwoUnits_AndTheTestOneIsKindTest()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("App/App.csproj", Web())
            .File("App/App.Tests.csproj", Test("App.csproj"))
            .Build();

        var result = WorkspaceMap.Build(snapshot);

        Assert.Equal(2, result.Units.Count);
        Assert.All(result.Units, u => Assert.Equal("App", u.AppRoot));
        Assert.Equal(UnitKind.Application, UnitFor(result, "App/App.csproj").Kind);
        Assert.Equal(UnitKind.Test, UnitFor(result, "App/App.Tests.csproj").Kind);
        // A reference within the same directory is not an edge to another directory.
        Assert.Empty(UnitFor(result, "App/App.Tests.csproj").DependsOn);
        Assert.Single(result.Workspaces);
    }

    [Fact]
    public void Fixture36And37_BlazorWasmAndConsoleAreApplications_LibrariesAreNot()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("Client/Client.csproj", """<Project Sdk="Microsoft.NET.Sdk.BlazorWebAssembly"></Project>""")
            .File("Api/Api.csproj", Web())
            .File("Seeder/Seeder.csproj", """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType></PropertyGroup></Project>""")
            .Build();

        var result = WorkspaceMap.Build(snapshot);

        Assert.All(result.Units, u => Assert.Equal(UnitKind.Application, u.Kind));
    }

    [Fact]
    public void ProjectsListedBySolution_ThatAreNotInTheRepository_AreNotUnits()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("App.sln", Sln(@"src\Api\Api.csproj", @"src\Gone\Gone.csproj"))
            .File("src/Api/Api.csproj", Web())
            .Build();

        var result = WorkspaceMap.Build(snapshot);

        Assert.Equal(["src/Api"], result.Units.Select(u => u.AppRoot));
    }

    [Fact]
    public void UnreadableProjectFile_KeepsTheUnit_AndNamesThePath()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("App.slnx", Slnx("src/Api/Api.csproj", "src/Domain/Domain.csproj"))
            .File("src/Api/Api.csproj", Web(@"..\Domain\Domain.csproj"))
            .Path("src/Domain/Domain.csproj")
            .Unreadable("src/Domain/Domain.csproj", UnreadableReason.ReadFailed, "403 Forbidden")
            .Build();

        var result = WorkspaceMap.Build(snapshot);

        var domain = UnitFor(result, "src/Domain/Domain.csproj");
        Assert.False(domain.ManifestReadable);
        Assert.Equal(UnitKind.Unknown, domain.Kind);
        Assert.Equal("", domain.WorkspaceRootPath);
        Assert.Contains(result.InconclusiveReasons, r => r.Contains("'src/Domain/Domain.csproj'", StringComparison.Ordinal));
        Assert.Equal(["src/Domain"], UnitFor(result, "src/Api/Api.csproj").DependsOn);
    }

    [Fact]
    public void UnparseableProjectFile_IsKept_AsUnreadable()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("src/Api/Api.csproj", "<Project Sdk=")
            .Build();

        var unit = Assert.Single(WorkspaceMap.Build(snapshot).Units);
        Assert.False(unit.ManifestReadable);
        Assert.Contains(WorkspaceMap.Build(snapshot).InconclusiveReasons, r => r.Contains("'src/Api/Api.csproj'", StringComparison.Ordinal));
    }

    [Fact]
    public void UnreadableSolution_ItsProjectsAreStillMapped_AndTheSolutionIsNamed()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .Path("App.sln")
            .Unreadable("App.sln", UnreadableReason.TooLarge)
            .File("src/Api/Api.csproj", Web())
            .Build();

        var result = WorkspaceMap.Build(snapshot);

        Assert.Equal(UnitKind.Application, Assert.Single(result.Units).Kind);
        Assert.Contains(result.InconclusiveReasons, r => r.Contains("'App.sln'", StringComparison.Ordinal));
    }

    [Fact]
    public void EveryProjectFileIsClaimed_SoTheFallbackDoesNotDuplicateIt()
    {
        var result = WorkspaceMap.Build(Fixture8());

        Assert.Equal(5, result.Units.Count);
        Assert.Equal(5, result.Units.Select(u => u.ManifestPath).Distinct().Count());
        Assert.Single(result.Workspaces);
    }

    [Fact]
    public void AReferenceIntoATruncatedRegion_SaysTheEdgeMayBeMissing()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("src/Api/Api.csproj", Web(@"..\..\vendor-src\Lib\Lib.csproj"))
            .Truncated("vendor-src")
            .Build();

        var result = WorkspaceMap.Build(snapshot);

        Assert.Contains(result.InconclusiveReasons, r => r.Contains("vendor-src/Lib/Lib.csproj", StringComparison.Ordinal));
    }

    [Fact]
    public void ASlnThatIsNotASolutionFile_IsNoWorkspace_AndSaysSo()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("App.sln", "this is not a solution file at all")
            .File("src/Api/Api.csproj", Web())
            .Build();

        var result = WorkspaceMap.Build(snapshot);

        Assert.Equal("src/Api", Assert.Single(result.Workspaces).Path);
        Assert.Equal(UnitKind.Application, Assert.Single(result.Units).Kind);
        Assert.Contains(result.InconclusiveReasons, r => r.Contains("'App.sln'", StringComparison.Ordinal));
    }

    [Fact]
    public void ASolutionWhoseProjectsAreAllMissing_IsNoWorkspace_AndNamesWhatIsMissing()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("App.sln", Sln(@"src\Gone\Gone.csproj"))
            .File("src/Api/Api.csproj", Web())
            .Build();

        var result = WorkspaceMap.Build(snapshot);

        Assert.DoesNotContain(result.Workspaces, w => w.ManifestPath == "App.sln");
        Assert.Equal("src/Api", Assert.Single(result.Workspaces).Path);
        Assert.Contains(result.InconclusiveReasons, r => r.Contains("'App.sln'", StringComparison.Ordinal)
                                                         && r.Contains("src/Gone/Gone.csproj", StringComparison.Ordinal));
    }

    [Fact]
    public void ASolutionListingAMissingProject_KeepsTheRest_AndNamesTheMissingOne()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("App.sln", Sln(@"src\Api\Api.csproj", @"src\Gone\Gone.csproj"))
            .File("src/Api/Api.csproj", Web())
            .Build();

        var result = WorkspaceMap.Build(snapshot);

        Assert.Equal("App.sln", Assert.Single(result.Workspaces).ManifestPath);
        Assert.Contains(result.InconclusiveReasons, r => r.Contains("src/Gone/Gone.csproj", StringComparison.Ordinal));
    }

    [Fact]
    public void AReferenceToAFileTheRepositoryDoesNotHave_IsNamed_AndACaseOnlyMismatchIsCalledOut()
    {
        // Authored on Windows, where ..\..\Shared\lib finds shared/Lib; a Linux build does not.
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("services/api/Api.csproj", Web(@"..\..\Shared\lib\Lib.csproj", @"..\Gone\Gone.csproj"))
            .File("shared/Lib/Lib.csproj", Lib())
            .Build();

        var reasons = WorkspaceMap.Build(snapshot).InconclusiveReasons;

        Assert.Contains(reasons, r => r.Contains(@"..\..\Shared\lib\Lib.csproj", StringComparison.Ordinal)
                                      && r.Contains("'shared/Lib/Lib.csproj'", StringComparison.Ordinal)
                                      && r.Contains("letter case", StringComparison.Ordinal));
        Assert.Contains(reasons, r => r.Contains(@"..\Gone\Gone.csproj", StringComparison.Ordinal)
                                      && r.Contains("does not exist", StringComparison.Ordinal));
    }
}
