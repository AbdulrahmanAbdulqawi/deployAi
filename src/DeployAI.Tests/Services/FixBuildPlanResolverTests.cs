using DeployAI.Api.Services;
using DeployAI.Core.Deployments;
using DeployAI.Core.Detection;

namespace DeployAI.Tests.Services;

/// <summary>
/// Which Dockerfile the fix-build sandbox reads. It used to combine the repository root with the
/// configured path, and every path DeployAt records is rooted ("/Dockerfile", relative to the build
/// context) — so the combine returned the host's own <c>/Dockerfile</c>, the file was never found,
/// and the sandbox fell back to a bare <c>dotnet build</c> at the repository root for any server
/// whose Dockerfile DeployAt wrote.
/// </summary>
public sealed class FixBuildPlanResolverTests : IDisposable
{
    private readonly string _parent = Path.Combine(Path.GetTempPath(), $"deployai-fixplan-{Guid.NewGuid():N}");

    public FixBuildPlanResolverTests()
    {
        Directory.CreateDirectory(RepoRoot);
    }

    private string RepoRoot => Path.Combine(_parent, "repo");

    public void Dispose()
    {
        if (Directory.Exists(_parent))
        {
            Directory.Delete(_parent, recursive: true);
        }
    }

    [Fact]
    public void ReadsTheDockerfileDeployAtRecorded_RelativeToTheBuildContext()
    {
        Write("backend/Dockerfile", "FROM mcr.microsoft.com/dotnet/sdk:8.0\nRUN dotnet publish src/Api/Api.csproj -c Release\n");
        var config = DeployTargetConfig.Parse(
            """{"role":"server","buildContextDirectory":"/backend","dockerfilePath":"/Dockerfile"}""");

        var plan = Resolve(config);

        Assert.Contains("src/Api/Api.csproj", plan.BuildCommand, StringComparison.Ordinal);
    }

    [Fact]
    public void ReadsARootedDockerfilePathAtTheRepositoryRoot_WhenNoBuildContextIsRecorded()
    {
        Write("Dockerfile", "FROM mcr.microsoft.com/dotnet/sdk:8.0\nRUN dotnet publish Server/Server.csproj -c Release\n");
        var config = DeployTargetConfig.Parse("""{"role":"server","dockerfilePath":"/Dockerfile"}""");

        var plan = Resolve(config);

        Assert.Contains("Server/Server.csproj", plan.BuildCommand, StringComparison.Ordinal);
    }

    [Fact]
    public void ReadsTheDockerfileUnderTheRootDirectory_WhenThePathIsRelativeToIt()
    {
        Write("api/docker/api.Dockerfile", "RUN dotnet publish Api.Web/Api.Web.csproj -c Release\n");
        var config = DeployTargetConfig.Parse(
            """{"role":"server","rootDirectory":"api","dockerfilePath":"docker/api.Dockerfile"}""");

        var plan = Resolve(config);

        Assert.Contains("Api.Web/Api.Web.csproj", plan.BuildCommand, StringComparison.Ordinal);
    }

    [Fact]
    public void WithNoDockerfilePath_ReadsTheDockerfileInTheBuildContextFirst()
    {
        Write("Dockerfile", "RUN dotnet publish Wrong/Wrong.csproj\n");
        Write("backend/Dockerfile", "RUN dotnet publish Right/Right.csproj\n");
        var config = DeployTargetConfig.Parse("""{"role":"server","buildContextDirectory":"/backend"}""");

        var plan = Resolve(config);

        Assert.Contains("Right/Right.csproj", plan.BuildCommand, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("../outside/Dockerfile")]
    [InlineData("/../outside/Dockerfile")]
    [InlineData("../../etc/passwd")]
    public void RefusesADockerfilePathThatLeavesTheRepository(string dockerfilePath)
    {
        // A planted file one level above the checkout: if the path escaped, its csproj would show up
        // in the build command.
        Directory.CreateDirectory(Path.Combine(_parent, "outside"));
        File.WriteAllText(Path.Combine(_parent, "outside", "Dockerfile"), "RUN dotnet publish Evil/Evil.csproj\n");
        var config = DeployTargetConfig.Parse(
            $$"""{"role":"server","dockerfilePath":"{{dockerfilePath}}"}""");

        var plan = Resolve(config);

        Assert.DoesNotContain("Evil", plan.BuildCommand, StringComparison.Ordinal);
        Assert.Equal(PlanWithoutADockerfile(config), plan);
    }

    [Fact]
    public void WithTheDockerfileAbsent_ResolvesThePlanAsIfThereWereNone()
    {
        var config = DeployTargetConfig.Parse(
            """{"role":"server","buildContextDirectory":"/backend","dockerfilePath":"/Dockerfile"}""");

        var plan = Resolve(config);

        Assert.Equal(PlanWithoutADockerfile(config), plan);
    }

    // ---- the bound unit (plan item 1.28, D20) ---------------------------------------------------

    /// <summary>
    /// D20: a Node server's fix was verified with <c>dotnet build</c>, because anything that was not a
    /// website was assumed to be .NET. With the unit detection bound, it runs npm in its own directory.
    /// </summary>
    [Fact]
    public void WithABoundNodeServerUnit_VerifiesWithNpmInItsOwnDirectory()
    {
        Write("api/package.json", """{"name":"api","scripts":{"build":"tsc"}}""");
        var config = DeployTargetConfig.Parse("""{"role":"server","rootDirectory":"api"}""");
        var unit = DetectionUnitBindingTests.Deployable("api", UnitRole.Server) with { ManifestPath = "api/package.json" };

        var plan = Resolve(config, unit);

        Assert.Equal(new FixBuildPlan("api", "npm ci", "npm run build"), plan);
        Assert.DoesNotContain("dotnet", plan.BuildCommand, StringComparison.Ordinal);
    }

    [Fact]
    public void WithABoundDotnetUnit_BuildsTheDetectedProjectOnDisk()
    {
        Write("backend/src/Api/Company.Api.csproj", "<Project Sdk=\"Microsoft.NET.Sdk.Web\" />");
        var config = DeployTargetConfig.Parse("""{"role":"server","rootDirectory":"backend"}""");
        var unit = DetectionUnitBindingTests.Deployable("backend/src/Api", UnitRole.Server) with
        {
            ManifestPath = "backend/src/Api/Company.Api.csproj",
        };

        var plan = Resolve(config, unit);

        Assert.Equal(new FixBuildPlan("backend/src/Api", null, "dotnet build \"Company.Api.csproj\""), plan);
    }

    /// <summary>The compose path end to end: the website's configured build never runs in the server's folder.</summary>
    [Fact]
    public void WithAComposeTargetsServerUnit_IgnoresTheWebsitesConfiguredBuild()
    {
        Write("api/package.json", """{"name":"api","scripts":{"build":"tsc"}}""");
        Write("web/package.json", """{"name":"web","scripts":{"build":"ng build"}}""");
        var config = DeployTargetConfig.Parse("""
            {"role":"website","rootDirectory":"web","buildCommand":"ng build --configuration production",
             "composeFileLocation":"/docker-compose.yml","composeServerDirectory":"api"}
            """);
        var unit = DetectionUnitBindingTests.Deployable("api", UnitRole.Server) with { ManifestPath = "api/package.json" };

        var plan = Resolve(config, unit);

        Assert.Equal(new FixBuildPlan("api", "npm ci", "npm run build"), plan);
    }

    [Fact]
    public void WithNoUnit_TheLegacyPlanIsUnchanged()
    {
        Write("api/package.json", """{"name":"api"}""");
        var config = DeployTargetConfig.Parse("""{"role":"server","rootDirectory":"api"}""");

        var plan = Resolve(config, unit: null);

        Assert.Equal(PlanWithoutADockerfile(config), plan);
        Assert.Equal(Resolve(config), plan);
    }

    [Fact]
    public void WithAUnitItCannotBuild_FallsBackToTheLegacyPlan()
    {
        var config = DeployTargetConfig.Parse("""{"role":"server","rootDirectory":"api"}""");
        var unit = DetectionUnitBindingTests.Deployable("api", UnitRole.Server) with { ManifestPath = "api/requirements.txt" };

        var plan = Resolve(config, unit);

        Assert.Equal(PlanWithoutADockerfile(config), plan);
    }

    private FixBuildPlan Resolve(DeployTargetConfig config, DeployableUnit? unit) =>
        FixBuildPlanResolver.Resolve(RepoRoot, "coolify", config, "dotnet", Analysis(), unit);

    private FixBuildPlan Resolve(DeployTargetConfig config) =>
        FixBuildPlanResolver.Resolve(RepoRoot, "coolify", config, "dotnet", Analysis());

    private FixBuildPlan PlanWithoutADockerfile(DeployTargetConfig config) =>
        FixBuildPlanRefiner.Refine(
            RepoRoot,
            FixBuildCommandResolver.Resolve("coolify", config, "dotnet", [], dockerfileContent: null));

    private static DeploymentFailureAnalysis Analysis() =>
        new(DeploymentFailureCategory.CodeBuild, "build failed", null, [], CanRequestClaudeFix: true);

    private void Write(string relativePath, string content)
    {
        var full = Path.Combine(RepoRoot, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }
}
