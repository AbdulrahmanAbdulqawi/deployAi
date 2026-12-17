using DeployAI.Api.Services;
using DeployAI.Core.Deployments;
using DeployAI.Core.Detection;

namespace DeployAI.Tests.Services;

public class FixBuildCommandResolverTests
{
    // ---- FromUnit: the plan from the unit detection bound (plan item 1.28, D20) ------------------

    [Fact]
    public void FromUnit_AnExpressServer_RunsNpmInItsOwnDirectory()
    {
        var unit = Node("api", UnitRole.Server);

        var plan = FixBuildCommandResolver.FromUnit(unit, Config("""{"role":"server","rootDirectory":"api"}"""));

        Assert.Equal(new FixBuildPlan("api", "npm ci", "npm run build"), plan);
    }

    [Fact]
    public void FromUnit_AnInconclusiveInstall_FallsBackToNpmInstall()
    {
        var unit = Node("api", UnitRole.Server);
        unit = unit with { Build = unit.Build with { InstallCommand = DetectedValue<string>.Inconclusive("the package manager is unknown") } };

        var plan = FixBuildCommandResolver.FromUnit(unit, Config("""{"role":"server"}"""));

        Assert.Equal("npm install", plan!.InstallCommand);
    }

    [Fact]
    public void FromUnit_AServerThatNeedsNoBuild_DoesNotFailOnAMissingBuildScript()
    {
        var unit = Node("api", UnitRole.Server);
        unit = unit with
        {
            Build = unit.Build with { BuildCommand = DetectedValue<string>.NotApplicable("an express server needs none") },
        };

        var plan = FixBuildCommandResolver.FromUnit(unit, Config("""{"role":"server"}"""));

        Assert.Equal("npm run build --if-present", plan!.BuildCommand);
    }

    [Fact]
    public void FromUnit_ConfiguredCommandsWinOverTheUnits()
    {
        var unit = Node("web", UnitRole.Website);

        var plan = FixBuildCommandResolver.FromUnit(
            unit, Config("""{"role":"website","installCommand":"pnpm install","buildCommand":"pnpm run build:prod"}"""));

        Assert.Equal(new FixBuildPlan("web", "pnpm install", "pnpm run build:prod"), plan);
    }

    /// <summary>
    /// A compose target is stored as its website half, so its configured commands are the website's.
    /// When the fix is about the server half, those commands must not run in the server's directory:
    /// <c>ng build</c> in an Express folder fails and rejects every fix (review of plan item 1.28).
    /// </summary>
    [Fact]
    public void FromUnit_AComposeTargetsServerHalf_DoesNotRunTheWebsitesConfiguredCommands()
    {
        var unit = Node("api", UnitRole.Server);
        var config = Config("""
            {"role":"website","rootDirectory":"web","installCommand":"npm ci --legacy-peer-deps",
             "buildCommand":"ng build --configuration production",
             "composeFileLocation":"/docker-compose.yml","composeServerDirectory":"api"}
            """);

        var plan = FixBuildCommandResolver.FromUnit(unit, config);

        Assert.Equal(new FixBuildPlan("api", "npm ci", "npm run build"), plan);
    }

    [Fact]
    public void FromUnit_AComposeTargetsWebsiteHalf_StillRunsItsConfiguredCommands()
    {
        var unit = Node("web", UnitRole.Website);
        var config = Config("""
            {"role":"website","rootDirectory":"web","buildCommand":"ng build --configuration production",
             "composeFileLocation":"/docker-compose.yml","composeServerDirectory":"api"}
            """);

        var plan = FixBuildCommandResolver.FromUnit(unit, config);

        Assert.Equal(new FixBuildPlan("web", "npm ci", "ng build --configuration production"), plan);
    }

    [Fact]
    public void FromUnit_AConfigForAnotherRole_DoesNotLendTheUnitItsCommands()
    {
        var unit = Node("api", UnitRole.Server);

        var plan = FixBuildCommandResolver.FromUnit(
            unit, Config("""{"role":"website","buildCommand":"ng build"}"""));

        Assert.Equal(new FixBuildPlan("api", "npm ci", "npm run build"), plan);
    }

    /// <summary>D7: the folder is <c>Api</c>, the project is <c>Company.Api.csproj</c> — never <c>{dir}/{leaf}.csproj</c>.</summary>
    [Fact]
    public void FromUnit_ADotnetServer_BuildsTheDetectedProject_NotOneNamedAfterItsFolder()
    {
        var unit = Dotnet("backend/src/Api", "backend/src/Api/Company.Api.csproj", workingDirectory: "backend/src/Api");

        var plan = FixBuildCommandResolver.FromUnit(unit, Config("""{"role":"server","rootDirectory":"backend"}"""));

        Assert.Equal(new FixBuildPlan("backend/src/Api", null, "dotnet build \"Company.Api.csproj\""), plan);
    }

    [Fact]
    public void FromUnit_AWorkspaceMember_BuildsItsProjectRelativeToTheWorkspaceRoot()
    {
        var unit = Dotnet("backend/src/Api", "backend/src/Api/Company.Api.csproj", workingDirectory: "backend");

        var plan = FixBuildCommandResolver.FromUnit(unit, Config("""{"role":"server"}"""));

        Assert.Equal(new FixBuildPlan("backend", null, "dotnet build \"src/Api/Company.Api.csproj\""), plan);
    }

    [Fact]
    public void FromUnit_AnUndetectedWorkingDirectory_UsesTheAppRoot_AndTheRepositoryRootIsDot()
    {
        var unit = Dotnet("", "Server.csproj", workingDirectory: null);

        var plan = FixBuildCommandResolver.FromUnit(unit, Config("""{"role":"server"}"""));

        Assert.Equal(new FixBuildPlan(".", null, "dotnet build \"Server.csproj\""), plan);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("api/requirements.txt")]
    [InlineData("api/go.mod")]
    public void FromUnit_AUnitItCannotBuild_FallsBack(string? manifest)
    {
        var unit = Node("api", UnitRole.Server) with { ManifestPath = manifest };

        Assert.Null(FixBuildCommandResolver.FromUnit(unit, Config("""{"role":"server"}""")));
    }

    private static DeployTargetConfig Config(string json) => DeployTargetConfig.Parse(json);

    private static DeployableUnit Node(string appRoot, UnitRole role) =>
        DetectionUnitBindingTests.Deployable(appRoot, role) with { ManifestPath = $"{appRoot}/package.json" };

    private static DeployableUnit Dotnet(string appRoot, string manifest, string? workingDirectory)
    {
        var unit = DetectionUnitBindingTests.Deployable(appRoot, UnitRole.Server);
        var evidence = new Evidence(manifest, "test", "test", EvidenceTiers.OwnManifest);
        return unit with
        {
            ManifestPath = manifest,
            Build = unit.Build with
            {
                WorkingDirectory = workingDirectory is null
                    ? DetectedValue<string>.Inconclusive("not read")
                    : DetectedValue<string>.Detected(workingDirectory, 0.9, evidence),
                InstallCommand = DetectedValue<string>.NotApplicable("dotnet build restores"),
                BuildCommand = DetectedValue<string>.Detected("dotnet publish", 0.9, evidence),
            },
        };
    }
}
