using DeployAI.Api.Services;
using DeployAI.Core.Deployments;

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
