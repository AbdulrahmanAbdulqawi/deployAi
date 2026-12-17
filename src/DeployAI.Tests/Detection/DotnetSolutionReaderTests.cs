using DeployAI.Infrastructure.Detection.Dotnet;

namespace DeployAI.Tests.Detection;

/// <summary>
/// The Heroku-style solution reader (doc 14 §2.3): a <c>.sln</c> or <c>.slnx</c> names the projects
/// that belong together, as repository paths.
///
/// The <c>.slnx</c> half is the blind spot it closes: the legacy .NET project locator only ever matched
/// <c>.sln</c>, so a repository that had moved to the XML solution format read as having no solution
/// at all (D14 in <c>docs/research/deployat-current-detection.md</c>, "with <c>.slnx</c> instead of
/// <c>.sln</c> the same refusal happens").
/// </summary>
public class DotnetSolutionReaderTests
{
    private const string FolderGuid = "2150E333-8FDC-42A3-9474-1A3956D46DE8";
    private const string CsharpGuid = "9A19103F-16F7-4668-BE54-9A1E7A4F7556";
    private const string FsharpGuid = "F2A71F9B-5D33-465A-A702-920D77279786";

    private static readonly string Sln = $$"""
        Microsoft Visual Studio Solution File, Format Version 12.00
        # Visual Studio Version 17
        Project("{{{FolderGuid}}}") = "src", "src", "{11111111-1111-1111-1111-111111111111}"
        EndProject
        Project("{{{CsharpGuid}}}") = "Shop.Api", "src\Shop.Api\Shop.Api.csproj", "{22222222-2222-2222-2222-222222222222}"
        EndProject
        Project("{{{FolderGuid}}}") = "tests", "tests", "{33333333-3333-3333-3333-333333333333}"
        EndProject
        Project("{{{FsharpGuid}}}") = "Shop.Tests", "tests\Shop.Tests\Shop.Tests.fsproj", "{44444444-4444-4444-4444-444444444444}"
        EndProject
        Global
            GlobalSection(NestedProjects) = preSolution
                {22222222-2222-2222-2222-222222222222} = {11111111-1111-1111-1111-111111111111}
            EndGlobalSection
        EndGlobal
        """;

    [Fact]
    public void Sln_SkipsSolutionFolders_AndReturnsRepoRelativeProjectPaths()
    {
        var projects = DotnetSolutionReader.ReadProjects("backend/Shop.sln", Sln);

        Assert.Equal(["backend/src/Shop.Api/Shop.Api.csproj", "backend/tests/Shop.Tests/Shop.Tests.fsproj"], projects);
    }

    [Fact]
    public void Sln_AtTheRoot_ReturnsPathsFromTheRoot()
    {
        var projects = DotnetSolutionReader.ReadProjects("Shop.sln", Sln);

        Assert.Equal(["src/Shop.Api/Shop.Api.csproj", "tests/Shop.Tests/Shop.Tests.fsproj"], projects);
    }

    [Fact]
    public void Slnx_FindsProjectsAtAnyDepthOfNestedFolders()
    {
        const string slnx = """
            <Solution>
              <Folder Name="/src/">
                <Project Path="src/Api/Api.csproj" />
                <Folder Name="/src/core/">
                  <Project Path="src\Core\Domain\Domain.csproj" />
                </Folder>
              </Folder>
              <Folder Name="/tests/">
                <Project Path="tests/Api.Tests/Api.Tests.csproj" Type="Classic C#" />
              </Folder>
              <Project Path="tools/Seed/Seed.csproj" />
            </Solution>
            """;

        var projects = DotnetSolutionReader.ReadProjects("backend/App.slnx", slnx);

        Assert.Equal(
            ["backend/src/Api/Api.csproj", "backend/src/Core/Domain/Domain.csproj",
             "backend/tests/Api.Tests/Api.Tests.csproj", "backend/tools/Seed/Seed.csproj"],
            projects);
    }

    [Fact]
    public void ParentSegments_ResolveAgainstTheSolutionsDirectory()
    {
        var sln = $$"""
            Project("{{{CsharpGuid}}}") = "Lib", "..\shared\Lib\Lib.csproj", "{55555555-5555-5555-5555-555555555555}"
            EndProject
            """;

        Assert.Equal(["shared/Lib/Lib.csproj"], DotnetSolutionReader.ReadProjects("backend/App.sln", sln));
    }

    [Fact]
    public void APathThatLeavesTheRepository_IsDropped()
    {
        var sln = $$"""
            Project("{{{CsharpGuid}}}") = "Outside", "..\..\elsewhere\Outside.csproj", "{55555555-5555-5555-5555-555555555555}"
            EndProject
            Project("{{{CsharpGuid}}}") = "Api", "Api\Api.csproj", "{66666666-6666-6666-6666-666666666666}"
            EndProject
            """;

        Assert.Equal(["backend/Api/Api.csproj"], DotnetSolutionReader.ReadProjects("backend/App.sln", sln));
    }

    [Fact]
    public void UnparseableSlnx_IsNull_NotAnEmptySolution()
    {
        Assert.Null(DotnetSolutionReader.ReadProjects("App.slnx", "<Solution><Project Path="));
    }

    [Theory]
    [InlineData("this is not a solution file at all")]
    [InlineData("version https://git-lfs.github.com/spec/v1\noid sha256:4d7a214614ab2935c943f9e0ff69d22eadbb8f32b1258daaa5e2ca24d17e2393\nsize 12345\n")]
    [InlineData("")]
    public void ASlnThatIsNotASolutionFile_IsNull_NotAnEmptySolution(string text)
    {
        // A Git LFS pointer or stray text named .sln came back as "lists 0 projects", and the mapper
        // turned that into a phantom workspace with no units and no word of doubt.
        Assert.Null(DotnetSolutionReader.ReadProjects("App.sln", text));
    }

    [Fact]
    public void ASlnWithOnlyItsHeader_IsAnEmptySolution_NotAnUnreadableOne()
    {
        var sln = "\uFEFF\nMicrosoft Visual Studio Solution File, Format Version 12.00\n# Visual Studio Version 17\nGlobal\nEndGlobal\n";

        Assert.Empty(DotnetSolutionReader.ReadProjects("App.sln", sln)!);
    }

    [Theory]
    [InlineData("App.sln", true)]
    [InlineData("backend/App.slnx", true)]
    [InlineData("App.SLN", true)]
    [InlineData("App.csproj", false)]
    [InlineData("App.sln.bak", false)]
    public void IsSolutionFile_RecognisesBothFormats(string path, bool expected)
    {
        Assert.Equal(expected, DotnetSolutionReader.IsSolutionFile(path));
    }
}
