using DeployAI.Api.Services;
using DeployAI.Core.Deployments;
using DeployAI.Core.Detection;

namespace DeployAI.Tests.Services;

/// <summary>
/// Which build the fix sandbox runs to verify a fix: the bound unit's, else a build command the user
/// configured, else none — never a guess.
/// </summary>
/// <remarks>
/// D20, and plan item 1.39. Without a unit the sandbox used to guess from the role: npm for a website,
/// <c>dotnet build</c> for anything else, with the project named after its folder or scraped from a
/// Dockerfile. A Node server's fix was therefore verified with <c>dotnet build</c>, which can never
/// pass, so every fix was rejected. "Could not tell how to build this" is now its own answer.
/// </remarks>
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

    // ---- no unit to build from (plan item 1.39) ---------------------------------------------------

    /// <summary>
    /// D20 without a unit: the role-only guess verified a Node server with <c>dotnet build</c>. With
    /// nothing detected and nothing configured there is no build to run, and none is invented.
    /// </summary>
    [Fact]
    public void WithNoUnit_ANodeServerIsNeverVerifiedWithDotnetBuild()
    {
        Write("api/package.json", """{"name":"api","scripts":{"build":"tsc"}}""");
        var config = DeployTargetConfig.Parse("""{"role":"server","rootDirectory":"api"}""");

        var plan = Resolve(config, unit: null);

        Assert.Null(plan);
    }

    /// <summary>A Dockerfile is not a build plan: the guess used to scrape a project path out of one.</summary>
    [Fact]
    public void WithNoUnit_AndNoConfiguredCommand_IsNull_EvenWithADockerfile()
    {
        Write("backend/Dockerfile", "FROM mcr.microsoft.com/dotnet/sdk:8.0\nRUN dotnet publish src/Api/Api.csproj -c Release\n");
        var config = DeployTargetConfig.Parse(
            """{"role":"server","buildContextDirectory":"/backend","dockerfilePath":"/Dockerfile"}""");

        Assert.Null(Resolve(config, unit: null));
    }

    /// <summary>The website guess (<c>npm install</c> + <c>npm run build</c>) is retired too.</summary>
    [Fact]
    public void WithNoUnit_AWebsiteWithNoConfiguredCommand_IsNull()
    {
        var config = DeployTargetConfig.Parse("""{"role":"website","rootDirectory":"web"}""");

        Assert.Null(Resolve(config, unit: null));
    }

    /// <summary>A build command the user set says how to build this target; it runs where they said.</summary>
    [Fact]
    public void WithNoUnit_TheConfiguredCommandsRunInTheConfiguredRoot()
    {
        Write("api/package.json", """{"name":"api"}""");
        var config = DeployTargetConfig.Parse(
            """{"role":"server","rootDirectory":"api","installCommand":"pnpm install","buildCommand":"pnpm run compile"}""");

        var plan = Resolve(config, unit: null);

        Assert.Equal(new FixBuildPlan("api", "pnpm install", "pnpm run compile"), plan);
    }

    [Fact]
    public void WithNoUnit_AConfiguredCommandWithNoRoot_RunsAtTheRepositoryRoot()
    {
        var config = DeployTargetConfig.Parse("""{"role":"server","buildCommand":"make build"}""");

        var plan = Resolve(config, unit: null);

        Assert.Equal(new FixBuildPlan(".", null, "make build"), plan);
    }

    [Fact]
    public void WithAUnitItCannotBuild_AndNoConfiguredCommand_IsNull()
    {
        var config = DeployTargetConfig.Parse("""{"role":"server","rootDirectory":"api"}""");
        var unit = DetectionUnitBindingTests.Deployable("api", UnitRole.Server) with { ManifestPath = "api/requirements.txt" };

        Assert.Null(Resolve(config, unit));
    }

    [Fact]
    public void WithAUnitItCannotBuild_UsesTheConfiguredCommand()
    {
        var config = DeployTargetConfig.Parse(
            """{"role":"server","rootDirectory":"api","buildCommand":"python -m compileall ."}""");
        var unit = DetectionUnitBindingTests.Deployable("api", UnitRole.Server) with { ManifestPath = "api/requirements.txt" };

        Assert.Equal(new FixBuildPlan("api", null, "python -m compileall ."), Resolve(config, unit));
    }

    private FixBuildPlan? Resolve(DeployTargetConfig config, DeployableUnit? unit) =>
        FixBuildPlanResolver.Resolve(RepoRoot, config, unit);

    private void Write(string relativePath, string content)
    {
        var full = Path.Combine(RepoRoot, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
    }
}
