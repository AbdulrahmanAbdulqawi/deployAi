using System.Text.Json;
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

    [Fact]
    public void MergeUpdate_MovingTheAppDropsTheBuildContextDeployAtChoseForItsOldPlace()
    {
        // The build context is where DeployAt's Dockerfile build runs for the app *where it was*.
        // Kept after the user points the target somewhere else, it would outrank their choice on the
        // next config sync and keep building the old directory.
        var stored = DeployTargetConfig.Parse(
            """{"role":"website","framework":"next","rootDirectory":"apps","dockerfilePath":"/Dockerfile","buildContextDirectory":"/apps/web"}""");

        var merged = stored.MergeUpdate("""{"rootDirectory":"web"}""");

        Assert.Equal("web", merged.RootDirectory);
        Assert.Null(merged.BuildContextDirectory);
    }

    [Fact]
    public void MergeUpdate_PointingAtTheUsersOwnDockerfileDropsTheBuildContext_SoTheDockerfileStaysTheirs()
    {
        // A build context is what marks the Dockerfile record as DeployAt's. Kept after the user
        // names their own Dockerfile, the next deploy would read the record as DeployAt's and put
        // "/Dockerfile" back over the user's path — silently ignoring their Dockerfile every deploy.
        var stored = DeployTargetConfig.Parse(
            """{"role":"server","framework":"dotnet","rootDirectory":"api","dockerfilePath":"/Dockerfile","buildContextDirectory":"/api"}""");

        var merged = stored.MergeUpdate("""{"rootDirectory":"api","dockerfilePath":"docker/api.Dockerfile"}""");

        Assert.Equal("docker/api.Dockerfile", merged.DockerfilePath);
        Assert.Null(merged.BuildContextDirectory);
    }

    [Fact]
    public void MergeUpdate_ResendingTheSameDockerfileKeepsTheBuildContext()
    {
        var stored = DeployTargetConfig.Parse(
            """{"role":"server","framework":"dotnet","rootDirectory":"api","dockerfilePath":"/Dockerfile","buildContextDirectory":"/api"}""");

        var merged = stored.MergeUpdate("""{"rootDirectory":"api","dockerfilePath":"/Dockerfile"}""");

        Assert.Equal("/api", merged.BuildContextDirectory);
    }

    [Fact]
    public void MergeUpdate_KeepsTheBuildContextWhenTheAppHasNotMoved()
    {
        var stored = DeployTargetConfig.Parse(
            """{"role":"website","framework":"next","rootDirectory":"apps","dockerfilePath":"/Dockerfile","buildContextDirectory":"/apps/web"}""");

        var merged = stored.MergeUpdate("""{"rootDirectory":"apps","buildCommand":"npm run build"}""");

        Assert.Equal("/apps/web", merged.BuildContextDirectory);
    }

    [Fact]
    public void DetectionUnitPath_RoundTrips_AndTheRepositoryRootStaysDistinctFromUnbound()
    {
        var bound = DeployTargetConfig.Parse("""{"role":"website","rootDirectory":"apps","detectionUnitPath":"apps/web"}""");
        var atRoot = DeployTargetConfig.Parse("""{"role":"website","detectionUnitPath":""}""");
        var unbound = DeployTargetConfig.Parse("""{"role":"website"}""");

        Assert.Equal("apps/web", bound.DetectionUnitPath);
        Assert.Equal("apps/web", StoredString(bound.ToJson(), "detectionUnitPath"));
        Assert.Equal("apps/web", DeployTargetConfig.Parse(bound.ToJson()).DetectionUnitPath);

        // "" is the repository root in detection's path form; null is "not bound yet".
        Assert.Equal(string.Empty, DeployTargetConfig.Parse(atRoot.ToJson()).DetectionUnitPath);
        Assert.Null(DeployTargetConfig.Parse(unbound.ToJson()).DetectionUnitPath);
    }

    [Theory]
    [InlineData("""{"rootDirectory":"web"}""")]
    [InlineData("""{"serviceDirectory":"src/Other"}""")]
    public void MergeUpdate_MovingTheAppDropsTheBoundDetectionUnit(string update)
    {
        // The binding was made for the app where it was. Kept after the user points the target
        // somewhere else, the stored path would outrank their choice and the next deploy would keep
        // reading the old unit's build and run settings.
        var stored = DeployTargetConfig.Parse(
            """{"role":"server","rootDirectory":"apps","serviceDirectory":"apps/api","detectionUnitPath":"apps/api"}""");

        var merged = stored.MergeUpdate(update);

        Assert.Null(merged.DetectionUnitPath);
    }

    [Theory]
    [InlineData("""{"rootDirectory":"apps","buildCommand":"npm run build"}""")]
    [InlineData("""{"rootDirectory":"/apps/","serviceDirectory":"apps/api"}""")]
    [InlineData("""{"dockerfilePath":"docker/api.Dockerfile"}""")]
    public void MergeUpdate_KeepsTheBoundDetectionUnitWhenTheAppHasNotMoved(string update)
    {
        var stored = DeployTargetConfig.Parse(
            """{"role":"server","rootDirectory":"apps","serviceDirectory":"apps/api","detectionUnitPath":"apps/api"}""");

        var merged = stored.MergeUpdate(update);

        Assert.Equal("apps/api", merged.DetectionUnitPath);
    }

    [Fact]
    public void RecordDockerfileBuild_StoresWhereTheBuildRunsWithoutMovingTheConfiguredRoot()
    {
        // DD-3: the build context is its own field. The configured root is still what the user
        // chose and what env wiring, scans and the settings page read.
        var config = DeployTargetConfig.Parse("""{"role":"website","framework":"next","rootDirectory":"apps"}""");

        config.RecordDockerfileBuild("apps/web", "/Dockerfile", 3000);

        Assert.Equal("apps", config.RootDirectory);
        Assert.Equal("/apps/web", config.BuildContextDirectory);
        Assert.Equal("/Dockerfile", config.DockerfilePath);
        Assert.Equal("3000", config.ExposedPort);
    }

    [Fact]
    public void RecordDockerfileBuild_RecordsTheRepositoryRootAsSlash_SoItIsNotReadAsAbsent()
    {
        var config = DeployTargetConfig.Parse("""{"role":"website","framework":"next","rootDirectory":"frontend"}""");

        config.RecordDockerfileBuild(string.Empty, "/Dockerfile", 3000);

        Assert.Equal("/", config.BuildContextDirectory);
    }

    // What the wizard writes for a Coolify target and the config model never declared: the branch
    // the application was created on (read back for the branch-mismatch warning) and its build pack.
    private const string StoredCoolify = """
        {"role":"server","rootDirectory":"api","framework":"dotnet",
         "coolifyGitBranch":"release","coolifyBuildPack":"dockerfile"}
        """;

    [Fact]
    public void ParseAndToJson_KeepKeysTheConfigDoesNotModel()
    {
        var json = DeployTargetConfig.Parse(StoredCoolify).ToJson();

        Assert.Equal("release", StoredString(json, "coolifyGitBranch"));
        Assert.Equal("dockerfile", StoredString(json, "coolifyBuildPack"));
        Assert.Equal("api", StoredString(json, "rootDirectory"));
    }

    [Fact]
    public void RecordDockerfileBuild_KeepsKeysTheConfigDoesNotModel()
    {
        var config = DeployTargetConfig.Parse(StoredCoolify);

        config.RecordDockerfileBuild("api", "/Dockerfile", 8080);
        var json = config.ToJson();

        Assert.Equal("release", StoredString(json, "coolifyGitBranch"));
        Assert.Equal("dockerfile", StoredString(json, "coolifyBuildPack"));
        Assert.Equal("/api", StoredString(json, "buildContextDirectory"));
    }

    [Fact]
    public void MergeUpdate_KeepsStoredKeysTheConfigDoesNotModel()
    {
        var json = DeployTargetConfig.Parse(StoredCoolify).MergeUpdate("""{"rootDirectory":"server"}""").ToJson();

        Assert.Equal("server", StoredString(json, "rootDirectory"));
        Assert.Equal("release", StoredString(json, "coolifyGitBranch"));
        Assert.Equal("dockerfile", StoredString(json, "coolifyBuildPack"));
    }

    [Fact]
    public void MergeUpdate_ClearsAStoredUnmodelledKey_SentAsNull()
    {
        var json = DeployTargetConfig.Parse(StoredCoolify).MergeUpdate("""{"coolifyGitBranch":null}""").ToJson();

        Assert.False(Stored(json).TryGetProperty("coolifyGitBranch", out _));
        Assert.Equal("dockerfile", StoredString(json, "coolifyBuildPack"));
    }

    [Fact]
    public void MergeUpdate_OverwritesAStoredUnmodelledKey()
    {
        var json = DeployTargetConfig.Parse(StoredCoolify).MergeUpdate("""{"coolifyGitBranch":"main"}""").ToJson();

        Assert.Equal("main", StoredString(json, "coolifyGitBranch"));
    }

    [Fact]
    public void MergeUpdate_StillIgnoresAnUnknownKeyNothingStored()
    {
        // Keeping what is stored is not the same as storing whatever a client sends: a key that is
        // neither a config field nor already on the target is still dropped.
        var json = DeployTargetConfig.Parse(StoredCoolify).MergeUpdate("""{"somethingNew":"x"}""").ToJson();

        Assert.False(Stored(json).TryGetProperty("somethingNew", out _));
        Assert.Equal("release", StoredString(json, "coolifyGitBranch"));
    }

    [Fact]
    public void ToJson_IsStableAcrossRoundTrips_WithUnmodelledKeys()
    {
        // Computed properties (IsDatabaseTarget and friends) are written but cannot be read back;
        // they must not land in the unmodelled-key bag and be written twice on the next save.
        var once = DeployTargetConfig.Parse(StoredCoolify).ToJson();
        var twice = DeployTargetConfig.Parse(once).ToJson();

        Assert.Equal(once, twice);
    }

    [Fact]
    public void MergeUpdate_DoesNotThrow_WhenAStoredKeyDiffersFromAFieldOnlyInCase()
    {
        var merged = DeployTargetConfig.Parse("""{"role":"server","ExposedPort":"8080","exposedPort":"3000"}""")
            .MergeUpdate("""{"exposedPort":"5000"}""");

        Assert.Equal("5000", merged.ExposedPort);
    }

    [Fact]
    public void UnmodelledKeys_AreNotPassedToTheProviderAsEnvironmentEntries()
    {
        var entries = DeployTargetConfig.Parse(StoredCoolify).ToEnvironmentEntries();

        Assert.False(entries.ContainsKey("coolifyGitBranch"));
        Assert.False(entries.ContainsKey("coolifyBuildPack"));
    }

    [Fact]
    public void ManagedPreDeployCommand_RoundTrips_AndIsNeverAnEnvironmentEntry()
    {
        var config = DeployTargetConfig.Parse(
            """{"role":"server","framework":"node","managedPreDeployCommand":"npx prisma migrate deploy"}""");

        Assert.Equal("npx prisma migrate deploy", config.ManagedPreDeployCommand);
        Assert.Equal("npx prisma migrate deploy", StoredString(config.ToJson(), "managedPreDeployCommand"));
        Assert.Equal("npx prisma migrate deploy", DeployTargetConfig.Parse(config.ToJson()).ManagedPreDeployCommand);

        // What DeployAt last wrote is bookkeeping; the command itself goes out per deploy (2.12).
        var entries = config.ToEnvironmentEntries();
        Assert.False(entries.ContainsKey("managedPreDeployCommand"));
        Assert.False(entries.ContainsKey("preDeployCommand"));

        var written = new DeployTargetConfig { Role = "server", ManagedPreDeployCommand = "python manage.py migrate" };
        Assert.Equal("python manage.py migrate", StoredString(written.ToJson(), "managedPreDeployCommand"));
    }

    [Fact]
    public void MergeUpdate_KeepsTheManagedPreDeployCommand_WhenTheUpdateLeavesItOut()
    {
        var stored = DeployTargetConfig.Parse(
            """{"role":"server","rootDirectory":"api","managedPreDeployCommand":"npx prisma migrate deploy"}""");

        var merged = stored.MergeUpdate("""{"rootDirectory":"backend","startCommand":"node server.js"}""");

        Assert.Equal("npx prisma migrate deploy", merged.ManagedPreDeployCommand);
        Assert.Equal("backend", merged.RootDirectory);
    }

    private static JsonElement Stored(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static string? StoredString(string json, string key) =>
        Stored(json).TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
