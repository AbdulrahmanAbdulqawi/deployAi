using DeployAI.Core.Detection;
using DeployAI.Infrastructure.Detection.Dotnet;

namespace DeployAI.Tests.Detection;

/// <summary>
/// What one project file says about itself: SDK, output type, whether it is a test project, what it
/// references. Classification is by SDK and <c>OutputType</c>, never by folder or file name — D6 in
/// <c>docs/research/deployat-current-detection.md</c> is the cost of the other way: a directory holding
/// <c>App.Tests.csproj</c> beside <c>App.csproj</c> had the test project chosen as the server because
/// it sorted first.
/// </summary>
public class CsprojFactsTests
{
    private static CsprojFacts Parse(string text, string path = "src/App/App.csproj") =>
        CsprojFacts.Parse(path, text) ?? throw new Xunit.Sdk.XunitException("expected the project file to parse");

    [Theory]
    [InlineData("""<Project Sdk="Microsoft.NET.Sdk.Web"></Project>""", DotnetProjectType.Web, UnitKind.Application)]
    [InlineData("""<Project Sdk="Microsoft.NET.Sdk.Worker"></Project>""", DotnetProjectType.Worker, UnitKind.Application)]
    [InlineData("""<Project Sdk="Microsoft.NET.Sdk.BlazorWebAssembly"></Project>""", DotnetProjectType.BlazorWasm, UnitKind.Application)]
    [InlineData("""<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType></PropertyGroup></Project>""", DotnetProjectType.Console, UnitKind.Application)]
    [InlineData("""<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>""", DotnetProjectType.Library, UnitKind.Library)]
    [InlineData("""<Project Sdk="Microsoft.NET.Sdk.Razor"></Project>""", DotnetProjectType.Library, UnitKind.Library)]
    [InlineData("""<Project Sdk="Microsoft.NET.Sdk"><ItemGroup><PackageReference Include="xunit" Version="2.9.0" /></ItemGroup></Project>""", DotnetProjectType.Test, UnitKind.Test)]
    [InlineData("""<Project Sdk="Microsoft.NET.Sdk"><ItemGroup><PackageReference Include="NUnit" Version="4.0.0" /></ItemGroup></Project>""", DotnetProjectType.Test, UnitKind.Test)]
    [InlineData("""<Project Sdk="Microsoft.NET.Sdk"><ItemGroup><PackageReference Include="MSTest.TestFramework" /></ItemGroup></Project>""", DotnetProjectType.Test, UnitKind.Test)]
    [InlineData("""<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><IsTestProject>true</IsTestProject></PropertyGroup></Project>""", DotnetProjectType.Test, UnitKind.Test)]
    // An integration-test project on the Web SDK is still a test project, not a second server.
    [InlineData("""<Project Sdk="Microsoft.NET.Sdk.Web"><ItemGroup><PackageReference Include="Microsoft.NET.Test.Sdk" Version="17.0.0" /></ItemGroup></Project>""", DotnetProjectType.Test, UnitKind.Test)]
    // The SDK as an element, and with a version.
    [InlineData("""<Project><Sdk Name="Microsoft.NET.Sdk.Web" /></Project>""", DotnetProjectType.Web, UnitKind.Application)]
    [InlineData("""<Project Sdk="Microsoft.NET.Sdk.Web/8.0.0"></Project>""", DotnetProjectType.Web, UnitKind.Application)]
    // An old-style project with the MSBuild namespace.
    [InlineData("""<Project ToolsVersion="15.0" xmlns="http://schemas.microsoft.com/developer/msbuild/2003"><PropertyGroup><OutputType>Exe</OutputType></PropertyGroup></Project>""", DotnetProjectType.Console, UnitKind.Application)]
    public void Classification_ComesFromSdkOutputTypeAndTestMarkers(string text, DotnetProjectType type, UnitKind kind)
    {
        var facts = Parse(text);

        Assert.Equal(type, facts.ProjectType);
        Assert.Equal(kind, facts.Kind);
    }

    [Fact]
    public void Fixture36_BlazorWasmStandalone_IsAWebsiteProject_NotAServer()
    {
        var facts = Parse("""
            <Project Sdk="Microsoft.NET.Sdk.BlazorWebAssembly">
              <PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup>
            </Project>
            """);

        Assert.Equal("Microsoft.NET.Sdk.BlazorWebAssembly", facts.Sdk);
        Assert.Equal(DotnetProjectType.BlazorWasm, facts.ProjectType);
        Assert.NotEqual(DotnetProjectType.Web, facts.ProjectType);
    }

    [Fact]
    public void Fixture37_PlainSdkWithOutputTypeExe_IsConsole_NeverWeb()
    {
        var facts = Parse("""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net8.0</TargetFramework></PropertyGroup>
            </Project>
            """, "tools/Seeder/Seeder.csproj");

        Assert.Equal("Exe", facts.OutputType);
        Assert.Equal(DotnetProjectType.Console, facts.ProjectType);
    }

    [Fact]
    public void TestPackages_AreListed()
    {
        var facts = Parse("""
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                <PackageReference Include="Microsoft.NET.Test.Sdk" Version="17.10.0" />
                <PackageReference Include="xunit" Version="2.9.0" />
                <PackageReference Include="Moq" Version="4.20.0" />
              </ItemGroup>
            </Project>
            """);

        Assert.True(facts.IsTestProject);
        Assert.Equal(["Microsoft.NET.Test.Sdk", "xunit"], facts.TestPackages);
    }

    [Fact]
    public void ExplicitIsTestProjectFalse_BeatsATestPackage()
    {
        // A shared test-helpers library references xunit and says plainly it is not a test project.
        var facts = Parse("""
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup><IsTestProject>false</IsTestProject></PropertyGroup>
              <ItemGroup><PackageReference Include="xunit" Version="2.9.0" /></ItemGroup>
            </Project>
            """);

        Assert.False(facts.IsTestProject);
        Assert.Equal(DotnetProjectType.Library, facts.ProjectType);
    }

    [Fact]
    public void ProjectReferences_ResolveToRepoRelativePaths()
    {
        var facts = Parse("""
            <Project Sdk="Microsoft.NET.Sdk.Web">
              <ItemGroup>
                <ProjectReference Include="..\..\shared\Lib\Lib.csproj" />
                <ProjectReference Include="$(MSBuildThisFileDirectory)..\Domain\Domain.csproj" />
                <ProjectReference Include="../Contracts/Contracts.fsproj" />
                <ProjectReference Include="$(SolutionDir)Generated\Generated.csproj" />
              </ItemGroup>
            </Project>
            """, "services/api/Api.csproj");

        Assert.Equal(
            [
                new DotnetProjectReference(@"..\..\shared\Lib\Lib.csproj", "shared/Lib/Lib.csproj"),
                new DotnetProjectReference(@"$(MSBuildThisFileDirectory)..\Domain\Domain.csproj", "services/Domain/Domain.csproj"),
                new DotnetProjectReference("../Contracts/Contracts.fsproj", "services/Contracts/Contracts.fsproj"),
                // $(SolutionDir) depends on which solution builds it; no single path to name.
                new DotnetProjectReference(@"$(SolutionDir)Generated\Generated.csproj", null),
            ],
            facts.ProjectReferences);
    }

    [Fact]
    public void AReferenceLeavingTheRepository_HasNoPath()
    {
        var facts = Parse("""<Project Sdk="Microsoft.NET.Sdk"><ItemGroup><ProjectReference Include="..\..\..\Lib.csproj" /></ItemGroup></Project>""",
            "src/Api/Api.csproj");

        Assert.Null(Assert.Single(facts.ProjectReferences).Path);
    }

    [Fact]
    public void AssemblyName_DefaultsToTheFileName_AndHonoursAnExplicitOne()
    {
        Assert.Equal("Shop.Api", Parse("""<Project Sdk="Microsoft.NET.Sdk.Web" />""", "backend/Api/Shop.Api.csproj").AssemblyName);
        Assert.Equal("Company.Api", Parse("""
            <Project Sdk="Microsoft.NET.Sdk.Web"><PropertyGroup><AssemblyName>Company.Api</AssemblyName></PropertyGroup></Project>
            """, "Api/Api.csproj").AssemblyName);
    }

    [Fact]
    public void TargetFrameworks_ReadsTheSingularAndThePluralForm()
    {
        Assert.Equal(["net8.0"], Parse("""<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>""").TargetFrameworks);
        Assert.Equal(["net8.0", "net9.0"], Parse("""<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFrameworks>net8.0;net9.0</TargetFrameworks></PropertyGroup></Project>""").TargetFrameworks);
    }

    [Fact]
    public void NotXml_IsNull()
    {
        Assert.Null(CsprojFacts.Parse("src/App/App.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\">"));
    }

    [Theory]
    [InlineData("src/App/App.csproj", true)]
    [InlineData("src/App/App.fsproj", true)]
    [InlineData("src/App/App.CSPROJ", true)]
    [InlineData("src/App/App.sln", false)]
    [InlineData("src/App/App.csproj.user", false)]
    public void IsProjectFile(string path, bool expected)
    {
        Assert.Equal(expected, CsprojFacts.IsProjectFile(path));
    }
}
