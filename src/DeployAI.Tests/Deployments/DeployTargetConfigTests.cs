using DeployAI.Core.Deployments;

namespace DeployAI.Tests.Deployments;

public class DeployTargetConfigTests
{
    [Fact]
    public void Parse_ReturnsEmptyConfig_WhenJsonIsEmpty()
    {
        var config = DeployTargetConfig.Parse("{}");
        Assert.Null(config.RootDirectory);
        Assert.Empty(config.ToEnvironmentEntries());
    }

    [Fact]
    public void Parse_DeserializesRootDirectory()
    {
        var config = DeployTargetConfig.Parse("""{"rootDirectory":"client","role":"website"}""");
        Assert.Equal("client", config.RootDirectory);
        Assert.Equal("website", config.Role);
    }

    [Fact]
    public void ToEnvironmentEntries_TrimsSlashes()
    {
        var config = DeployTargetConfig.Parse("""{"rootDirectory":"/client/"}""");
        var entries = config.ToEnvironmentEntries();
        Assert.Equal("client", entries["rootDirectory"]);
    }

    [Fact]
    public void FromProfile_MapsAllBuildFields()
    {
        var profile = new FrontendBuildProfile("idaara.client", "npm run build", "npm install", "dist/idaara.client", "angular");
        var config = DeployTargetConfig.FromProfile(profile, "website");

        Assert.Equal("idaara.client", config.RootDirectory);
        Assert.Equal("website", config.Role);
        Assert.Equal("dist/idaara.client", config.OutputDirectory);
        Assert.Equal("npm run build", config.BuildCommand);
        Assert.Equal("angular", config.Framework);

        var entries = config.ToEnvironmentEntries();
        Assert.Equal("dist/idaara.client", entries["outputDirectory"]);
        Assert.Equal("angular", entries["framework"]);
    }

    [Fact]
    public void FromServerProfile_MapsStartCommand()
    {
        var profile = new ServerBuildProfile("src/api", "dotnet build", null, "dotnet run", "dotnet");
        var config = DeployTargetConfig.FromServerProfile(profile, "server");

        Assert.Equal("src/api", config.RootDirectory);
        Assert.Equal("dotnet run", config.StartCommand);
        Assert.Equal("dotnet", config.Framework);

        var entries = config.ToEnvironmentEntries();
        Assert.Equal("dotnet run", entries["startCommand"]);
    }

    [Fact]
    public void ToEnvironmentEntries_PreservesDockerRootDirectory()
    {
        var config = DeployTargetConfig.FromServerProfile(
            new ServerBuildProfile("src", null, null, null, "docker", null, "src"),
            "server");

        var entries = config.ToEnvironmentEntries();

        Assert.Equal("src", entries["rootDirectory"]);
        Assert.False(entries.ContainsKey("dockerfilePath"));
    }

    [Fact]
    public void ToEnvironmentEntries_UsesRepositoryRoot_ForCrossFolderDockerfile()
    {
        var config = DeployTargetConfig.FromServerProfile(
            new ServerBuildProfile(string.Empty, null, null, null, "docker", "iDaara.Server/Dockerfile", "iDaara.Server", true),
            "server");

        var entries = config.ToEnvironmentEntries();

        Assert.Equal(".", entries["rootDirectory"]);
        Assert.Equal("iDaara.Server/Dockerfile", entries["dockerfilePath"]);
        Assert.Equal("true", entries["dockerUsesRepositoryRoot"]);
    }

    private const string StoredCompose = """
        {"role":"website","rootDirectory":"client","framework":"angular","composeFileLocation":"/docker-compose.yml",
         "customDomain":"app.example.com","ExposedPort":"8080","dockerUsesRepositoryRoot":true}
        """;

    [Fact]
    public void MergeUpdate_OverwritesSentKeys_AndKeepsKeysTheUpdateLeftOut()
    {
        var merged = DeployTargetConfig.Parse(StoredCompose).MergeUpdate("""{"rootDirectory":"web","buildCommand":"npm run build"}""");

        Assert.Equal("web", merged.RootDirectory);
        Assert.Equal("npm run build", merged.BuildCommand);
        Assert.Equal("angular", merged.Framework);
        Assert.Equal("/docker-compose.yml", merged.ComposeFileLocation);
        Assert.Equal("app.example.com", merged.CustomDomain);
        Assert.Equal("8080", merged.ExposedPort);
        Assert.True(merged.DockerUsesRepositoryRoot);
    }

    [Fact]
    public void MergeUpdate_ClearsAField_SentAsNullOrEmpty()
    {
        var merged = DeployTargetConfig.Parse(StoredCompose)
            .MergeUpdate("""{"customDomain":null,"framework":"  ","dockerUsesRepositoryRoot":null}""");

        Assert.Null(merged.CustomDomain);
        Assert.Null(merged.Framework);
        Assert.False(merged.DockerUsesRepositoryRoot);
        Assert.Equal("client", merged.RootDirectory);
    }

    [Fact]
    public void MergeUpdate_NeverChangesTheRole()
    {
        var merged = DeployTargetConfig.Parse(StoredCompose).MergeUpdate("""{"role":"server"}""");
        var cleared = DeployTargetConfig.Parse(StoredCompose).MergeUpdate("""{"role":null}""");

        Assert.Equal("website", merged.Role);
        Assert.Equal("website", cleared.Role);
    }

    // ExposedPort is stored under its PascalCase name; a client naturally sends camelCase.
    [Fact]
    public void MergeUpdate_MatchesKeysCaseInsensitively_AndIgnoresUnknownKeys()
    {
        var merged = DeployTargetConfig.Parse(StoredCompose).MergeUpdate("""{"exposedPort":"3000","notAField":"x"}""");

        Assert.Equal("3000", merged.ExposedPort);
        Assert.DoesNotContain("notAField", merged.ToJson());
    }

    [Fact]
    public void MergeUpdate_LeavesTheOriginalUntouched()
    {
        var stored = DeployTargetConfig.Parse(StoredCompose);

        stored.MergeUpdate("""{"rootDirectory":"web","customDomain":null}""");

        Assert.Equal("client", stored.RootDirectory);
        Assert.Equal("app.example.com", stored.CustomDomain);
    }

    [Theory]
    [InlineData("""[1,2]""")]
    [InlineData("""not json""")]
    [InlineData("""{"dockerUsesRepositoryRoot":"yes"}""")]
    public void MergeUpdate_RefusesAnUpdateItCannotRead(string update)
    {
        var ex = Assert.Throws<DeployAI.Core.Exceptions.DeployAIException>(
            () => DeployTargetConfig.Parse(StoredCompose).MergeUpdate(update));

        Assert.Equal("invalid_target_config", ex.ErrorCode);
    }
}
