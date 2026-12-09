using DeployAI.Core.Providers;
using DeployAI.Providers.Coolify;

namespace DeployAI.Tests.Providers;

public class CoolifyBuildPackTests
{
    /// <summary>
    /// Plan item 2.19: the orchestrator decides whether to wrap a start command in a release step from
    /// the pack the config sync will send, so both must read the same answer off the same request.
    /// </summary>
    [Theory]
    [InlineData("compose", "dockercompose", null, "dotnet", null, null, "docker-compose.yml", null)]
    [InlineData("recorded Dockerfile", "dockerfile", "static", "node", "dist", null, null, "api")]
    [InlineData("explicit pack", "static", "static", "node", null, "npm run build", null, null)]
    [InlineData("docker framework", "dockerfile", null, "docker", null, null, null, null)]
    [InlineData("static", "static", null, "html", "dist", null, null, null)]
    [InlineData("SSR with output", "nixpacks", null, "next", ".next", null, null, null)]
    [InlineData("plain", "nixpacks", null, "rails", null, null, null, null)]
    public void SyncBuildPack_AgreesWithTheFieldFormResolver(
        string because,
        string expected,
        string? explicitPack,
        string? framework,
        string? outputDirectory,
        string? buildCommand,
        string? composeFileLocation,
        string? buildContextDirectory)
    {
        var dockerfilePath = buildContextDirectory is null ? null : "/Dockerfile";
        var request = new UpdateProviderApplicationConfigRequest(
            framework,
            RootDirectory: "api",
            OutputDirectory: outputDirectory,
            BuildCommand: buildCommand,
            DockerfilePath: dockerfilePath,
            CoolifyBuildPack: explicitPack,
            ComposeFileLocation: composeFileLocation,
            BuildContextDirectory: buildContextDirectory);

        var resolved = CoolifySyncBuildPack.Resolve(request);

        Assert.True(expected == resolved, $"{because}: expected {expected}, got {resolved}");
        Assert.Equal(
            CoolifyApiSupport.ResolveBuildPack(
                explicitPack, dockerfilePath, framework, outputDirectory, buildCommand, composeFileLocation, buildContextDirectory),
            resolved);
    }

    [Theory]
    [InlineData("nixpacks", CoolifyBuildPack.Nixpacks)]
    [InlineData("static", CoolifyBuildPack.Static)]
    [InlineData("dockerfile", CoolifyBuildPack.Dockerfile)]
    public void TryParse_ParsesKnownValues(string value, CoolifyBuildPack expected)
    {
        Assert.True(CoolifyBuildPackValues.TryParse(value, out var parsed));
        Assert.Equal(expected, parsed);
        Assert.Equal(value, CoolifyBuildPackValues.ToApiValue(parsed));
    }

    [Fact]
    public void ResolveBuildPack_UsesDockerfileWhenFrameworkIsDocker()
    {
        var request = new CreateProviderProjectRequest("app", "owner/repo", "docker");
        Assert.Equal(CoolifyBuildPackValues.Dockerfile, CoolifyApiSupport.ResolveBuildPack(request));
    }

    [Fact]
    public void ResolveBuildPack_UsesStaticWhenOutputDirectoryProvidedWithNoBuildCommand()
    {
        var request = new CreateProviderProjectRequest(
            "app",
            "owner/repo",
            null,
            OutputDirectory: "dist");
        Assert.Equal(CoolifyBuildPackValues.Static, CoolifyApiSupport.ResolveBuildPack(request));
    }

    // Next.js has a .next output dir but is an SSR app — serving it as static files gives a
    // blank page. It must build with Nixpacks so Coolify runs `next start`.
    [Theory]
    [InlineData("next", ".next")]
    [InlineData("nuxt", ".output")]
    [InlineData("sveltekit", "build")]
    public void ResolveBuildPack_UsesNixpacksForServerRenderedFrontends(string framework, string outputDirectory)
    {
        var request = new CreateProviderProjectRequest(
            "app",
            "owner/repo",
            framework,
            OutputDirectory: outputDirectory);

        Assert.Equal(CoolifyBuildPackValues.Nixpacks, CoolifyApiSupport.ResolveBuildPack(request));
    }

    // Compose is checked before the Dockerfile branch: a compose app's services have their own
    // Dockerfiles, but compose is what Coolify actually deploys.
    [Fact]
    public void ResolveBuildPack_PrefersComposeOverDockerfile()
    {
        var request = new CreateProviderProjectRequest(
            "app",
            "owner/repo",
            "docker",
            DockerfilePath: "server/Dockerfile",
            ComposeFileLocation: "docker-compose.coolify.yml");

        Assert.Equal(CoolifyBuildPackValues.DockerCompose, CoolifyApiSupport.ResolveBuildPack(request));
    }

    [Fact]
    public void ResolveExposedPort_IsNullForCompose()
    {
        var request = new CreateProviderProjectRequest(
            "app", "owner/repo", "dotnet", ComposeFileLocation: "docker-compose.coolify.yml");

        Assert.Null(CoolifyApiSupport.ResolveExposedPort(CoolifyBuildPackValues.DockerCompose, request));
    }

    /// <summary>
    /// The config sync runs before every deploy and re-describes the application from its stored
    /// config. That overload had no compose parameter, so a compose app arrived as a framework and
    /// a build command, resolved to Nixpacks, and overwrote the compose selection made when the
    /// application was created — seconds before the build. Mirqab's deploy then ran
    /// <c>npm run build</c> at the repo root and failed, with a correct docker-compose.coolify.yml
    /// sitting in the repository unused.
    /// </summary>
    [Fact]
    public void ConfigSync_KeepsAComposeAppOnCompose_DespiteHavingAFrameworkAndBuildCommand()
    {
        var buildPack = CoolifyApiSupport.ResolveBuildPack(
            coolifyBuildPack: null,
            dockerfilePath: null,
            framework: "angular",
            outputDirectory: "dist/client/browser",
            buildCommand: "npm run build",
            composeFileLocation: "docker-compose.coolify.yml");

        Assert.Equal(CoolifyBuildPackValues.DockerCompose, buildPack);
    }

    [Fact]
    public void ConfigSync_StillResolvesNormallyWhenThereIsNoComposeFile()
    {
        var buildPack = CoolifyApiSupport.ResolveBuildPack(
            coolifyBuildPack: null,
            dockerfilePath: null,
            framework: "angular",
            outputDirectory: "dist/client/browser",
            buildCommand: "npm run build",
            composeFileLocation: null);

        Assert.Equal(CoolifyBuildPackValues.Nixpacks, buildPack);
    }

    /// <summary>
    /// Plan item 1.18: the precedence of the config sync's build pack. The explicit pack is a
    /// creation-time choice (the wizard's coolifyBuildPack); a DeployAt Dockerfile build recorded on
    /// the target (BuildContextDirectory and DockerfilePath both set) is a decision made after it, and
    /// the explicit pack must not undo it. Compose stays first.
    /// </summary>
    [Theory]
    // compose beats everything, a recorded build and an explicit pack included
    [InlineData("dockerfile", "/Dockerfile", "/api", "docker-compose.coolify.yml", null, null, null, "dockercompose")]
    [InlineData("nixpacks", "/Dockerfile", "/api", "docker-compose.coolify.yml", null, null, null, "dockercompose")]
    // a recorded Dockerfile build beats an explicit nixpacks or static
    [InlineData("nixpacks", "/Dockerfile", "/apps/web", null, "next", ".next", "npm run build", "dockerfile")]
    [InlineData("static", "/Dockerfile", "/", null, "angular", "dist", null, "dockerfile")]
    // with no recorded build the explicit pack wins over a Dockerfile path and over the framework
    [InlineData("nixpacks", "/Dockerfile", null, null, "dotnet", null, null, "nixpacks")]
    [InlineData("static", null, null, null, "angular", "dist", "npm run build", "static")]
    [InlineData("static", null, "/client", null, "angular", "dist", null, "static")]
    [InlineData("nixpacks", null, null, null, "docker", null, null, "nixpacks")]
    // a context alone is not a record: with no Dockerfile path the usual rules apply
    [InlineData(null, null, "/client", null, "angular", "dist", "npm run build", "nixpacks")]
    // no explicit pack: Dockerfile path or framework docker -> dockerfile, then static, then nixpacks
    [InlineData(null, "/Dockerfile", null, null, "dotnet", null, null, "dockerfile")]
    [InlineData(null, null, null, null, "docker", null, null, "dockerfile")]
    [InlineData(null, null, null, null, null, "dist", null, "static")]
    [InlineData(null, null, null, null, "angular", "dist", "npm run build", "nixpacks")]
    // an unparseable explicit pack is ignored
    [InlineData("heroku", null, null, null, null, "dist", null, "static")]
    public void ConfigSync_BuildPackPrecedence(
        string? coolifyBuildPack,
        string? dockerfilePath,
        string? buildContextDirectory,
        string? composeFileLocation,
        string? framework,
        string? outputDirectory,
        string? buildCommand,
        string expected)
    {
        var buildPack = CoolifyApiSupport.ResolveBuildPack(
            coolifyBuildPack: coolifyBuildPack,
            dockerfilePath: dockerfilePath,
            framework: framework,
            outputDirectory: outputDirectory,
            buildCommand: buildCommand,
            composeFileLocation: composeFileLocation,
            buildContextDirectory: buildContextDirectory);

        Assert.Equal(expected, buildPack);
    }

    [Fact]
    public void CreateRequest_KeepsTheExplicitPackFirst_ItIsACreationTimeChoice()
    {
        var request = new CreateProviderProjectRequest(
            "app",
            "owner/repo",
            "next",
            DockerfilePath: "/Dockerfile",
            CoolifyBuildPack: "nixpacks");

        Assert.Equal(CoolifyBuildPackValues.Nixpacks, CoolifyApiSupport.ResolveBuildPack(request));
    }

    // A blanket "3000" pointed Coolify's proxy at a port nothing was listening on.
    [Theory]
    [InlineData("dotnet", "8080")]
    [InlineData("aspnetcore", "8080")]
    [InlineData("python", "8000")]
    [InlineData("node", "3000")]
    [InlineData(null, "3000")]
    public void ResolveExposedPort_MatchesTheFrameworkDefault(string? framework, string expected)
    {
        var request = new CreateProviderProjectRequest("app", "owner/repo", framework);

        Assert.Equal(expected, CoolifyApiSupport.ResolveExposedPort(CoolifyBuildPackValues.Nixpacks, request));
    }

    [Fact]
    public void ResolveExposedPort_IsEightyForStaticSites()
    {
        var request = new CreateProviderProjectRequest("app", "owner/repo", null, OutputDirectory: "dist");

        Assert.Equal("80", CoolifyApiSupport.ResolveExposedPort(CoolifyBuildPackValues.Static, request));
    }

    [Fact]
    public void ResolveBuildPack_UsesNixpacksWhenOutputDirectoryHasBuildCommand()
    {
        // "static" skips the build step entirely - an app with a build command (Angular,
        // React, etc.) needs nixpacks to actually compile before serving OutputDirectory.
        var request = new CreateProviderProjectRequest(
            "app",
            "owner/repo",
            "angular",
            OutputDirectory: "dist/app/browser",
            BuildCommand: "npm run build");
        Assert.Equal(CoolifyBuildPackValues.Nixpacks, CoolifyApiSupport.ResolveBuildPack(request));
    }

    [Fact]
    public void ResolveExposedPort_UsesDotNetDefaultForDockerfileBuilds()
    {
        Assert.Equal("8080", CoolifyApiSupport.ResolveExposedPort(
            CoolifyBuildPackValues.Dockerfile, exposedPort: null, framework: null));
        Assert.Equal("80", CoolifyApiSupport.ResolveExposedPort(
            CoolifyBuildPackValues.Static, exposedPort: null, framework: null));
        Assert.Equal("3000", CoolifyApiSupport.ResolveExposedPort(
            CoolifyBuildPackValues.Nixpacks, exposedPort: null, framework: null));
    }

    [Fact]
    public void NormalizeGitHubRepoUrl_BuildsHttpsUrl()
    {
        Assert.Equal(
            "https://github.com/acme/widget",
            CoolifyApiSupport.NormalizeGitHubRepoUrl("acme/widget"));
    }
}
