using DeployAI.Core.Deployments;
using DeployAI.Core.Detection;
using DeployAI.Infrastructure.Detection;
using DeployAI.Infrastructure.Detection.Dotnet;

namespace DeployAI.Tests.Detection;

/// <summary>
/// Fixture 10 (plan item 1.40; research §6.4): an ASP.NET Core project with an Angular <c>ClientApp/</c>
/// inside it, the SPA proxy template. MSBuild builds the SPA as part of publishing the project, so the
/// repository is one server. Before this mapper <c>ClientApp/package.json</c> was mapped as a Node unit
/// of its own, and the repository became two targets — a website nobody would ever reach and a server
/// that serves the same pages.
/// </summary>
public class DotnetSpaClientMapperTests
{
    private static readonly DetectionPipeline Pipeline = new();

    private const string AngularPackage = """
        {"name":"shop-client","scripts":{"start":"ng serve","build":"ng build"},
         "dependencies":{"@angular/core":"^17.3.0","@angular/common":"^17.3.0"},
         "devDependencies":{"@angular/cli":"^17.3.0","@angular-devkit/build-angular":"^17.3.0"}}
        """;

    private const string AngularJson = """
        {"version":1,"projects":{"shop-client":{"projectType":"application","root":"","sourceRoot":"src",
         "architect":{"build":{"builder":"@angular-devkit/build-angular:application","options":{"outputPath":"dist/shop-client"}}}}}}
        """;

    internal static string SpaProxyCsproj(string? spaRoot = @"ClientApp\", string package = "Microsoft.AspNetCore.SpaProxy") => $"""
        <Project Sdk="Microsoft.NET.Sdk.Web">
          <PropertyGroup>
            <TargetFramework>net8.0</TargetFramework>
            {(spaRoot is null ? "" : $"<SpaRoot>{spaRoot}</SpaRoot>")}
            <SpaProxyServerUrl>https://localhost:44412</SpaProxyServerUrl>
            <SpaProxyLaunchCommand>npm start</SpaProxyLaunchCommand>
          </PropertyGroup>
          <ItemGroup>
            {(package.Length == 0 ? "" : $"<PackageReference Include=\"{package}\" Version=\"8.0.0\" />")}
          </ItemGroup>
        </Project>
        """;

    private static SnapshotFixture WithClient(string csproj, string clientDir = "src/Shop.Web/ClientApp") => SnapshotFixture.Repo("o/r")
        .File("src/Shop.Web/Shop.Web.csproj", csproj)
        .Path("src/Shop.Web/Program.cs")
        .File($"{clientDir}/package.json", AngularPackage)
        .Path($"{clientDir}/package-lock.json")
        .File($"{clientDir}/angular.json", AngularJson)
        .Path($"{clientDir}/src/main.ts");

    [Fact]
    public void Fixture10_TheSpaProxyTemplate_IsOneServer_AndClientAppIsBuiltByMsBuild()
    {
        var result = Pipeline.Detect(WithClient(SpaProxyCsproj()).Build(), []);

        var server = Assert.Single(result.Deployables);
        Assert.Equal("src/Shop.Web", server.AppRoot);
        Assert.Equal(UnitRole.Server, server.Role);
        Assert.Equal(DeploymentPlanKind.CoolifySingle, result.PlanShape);

        var client = Assert.Single(result.Units, u => u.AppRoot == "src/Shop.Web/ClientApp");
        Assert.Equal(Ecosystem.Node, client.Ecosystem);
        Assert.Equal(UnitKind.Library, client.Kind);
        Assert.Equal("src/Shop.Web/ClientApp/package.json", client.ManifestPath);
        Assert.Contains("built by MSBuild as part of src/Shop.Web/Shop.Web.csproj", client.NotDeployedReason);
        Assert.Contains("not deployed on its own", client.NotDeployedReason);
        Assert.False(result.IsInconclusive, string.Join(" | ", result.InconclusiveReasons));
    }

    [Fact]
    public void ACustomSpaRoot_ClaimsThatFolder()
    {
        var result = WorkspaceMap.Build(WithClient(SpaProxyCsproj(@"frontend\"), "src/Shop.Web/frontend").Build());

        var client = Assert.Single(result.Units, u => u.AppRoot == "src/Shop.Web/frontend");
        Assert.Equal(UnitKind.Library, client.Kind);
        Assert.Contains("Shop.Web.csproj", client.NotDeployedReason);
    }

    [Fact]
    public void TheSpaServicesPackage_WithNoSpaRoot_ClaimsClientApp()
    {
        var csproj = SpaProxyCsproj(spaRoot: null, package: "Microsoft.AspNetCore.SpaServices.Extensions");
        var result = WorkspaceMap.Build(WithClient(csproj).Build());

        Assert.Equal(UnitKind.Library, Assert.Single(result.Units, u => u.AppRoot == "src/Shop.Web/ClientApp").Kind);
    }

    [Fact]
    public void ACsprojWithoutSpaRootOrSpaPackages_LeavesClientAppItsOwnNodeUnit()
    {
        var csproj = """<Project Sdk="Microsoft.NET.Sdk.Web"><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>""";
        var result = Pipeline.Detect(WithClient(csproj).Build(), []);

        var client = Assert.Single(result.Units, u => u.AppRoot == "src/Shop.Web/ClientApp");
        Assert.Equal(Ecosystem.Node, client.Ecosystem);
        Assert.NotEqual(UnitKind.Library, client.Kind);
        Assert.Null(client.NotDeployedReason);
        Assert.Contains(result.Deployables, d => d.AppRoot == "src/Shop.Web/ClientApp" && d.Role == UnitRole.Website);
    }

    [Fact]
    public void AnUnreadableCsproj_DoesNotClaimClientApp_AndSaysWhy()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .Path("src/Shop.Web/Shop.Web.csproj")
            .Unreadable("src/Shop.Web/Shop.Web.csproj", UnreadableReason.TooLarge)
            .File("src/Shop.Web/ClientApp/package.json", AngularPackage)
            .Path("src/Shop.Web/ClientApp/package-lock.json")
            .Build();

        var result = WorkspaceMap.Build(snapshot);

        var client = Assert.Single(result.Units, u => u.AppRoot == "src/Shop.Web/ClientApp");
        Assert.NotEqual(UnitKind.Library, client.Kind);
        Assert.Contains(result.InconclusiveReasons, r =>
            r.Contains("src/Shop.Web/Shop.Web.csproj", StringComparison.Ordinal)
            && r.Contains("src/Shop.Web/ClientApp", StringComparison.Ordinal));
    }

    [Fact]
    public void CsprojFacts_ReadSpaRoot_AndPackageReferences()
    {
        var facts = CsprojFacts.Parse("src/Shop.Web/Shop.Web.csproj", SpaProxyCsproj())!;

        Assert.Equal(@"ClientApp\", facts.SpaRoot);
        Assert.Contains("Microsoft.AspNetCore.SpaProxy", facts.PackageReferences!);
    }
}
