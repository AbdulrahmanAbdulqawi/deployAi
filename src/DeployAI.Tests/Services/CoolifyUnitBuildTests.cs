using DeployAI.Api.Services.Detection;
using DeployAI.Core.Deployments;
using DeployAI.Core.Detection;

namespace DeployAI.Tests.Services;

/// <summary>
/// What the Coolify config sync sends, built from the unit detection bound to the target (plan item
/// 1.22). Before it, the sync was built from the stored target alone, so a user's Dockerfile whose
/// COPY lines need the repository root was still built from the configured folder (D8/D12) and
/// failed on a path the build context could not see.
/// </summary>
public class CoolifyUnitBuildTests
{
    private static readonly Evidence Fact = new("apps/api/Dockerfile", "COPY packages/shared", "test", EvidenceTiers.OwnManifest);

    private static DetectedValue<T> Detected<T>(T value, double confidence = 0.95) =>
        DetectedValue<T>.Detected(value, confidence, Fact);

    private static DeployableUnit Unit(
        Builder builder,
        string appRoot = "apps/api",
        DetectedValue<Builder>? builderValue = null,
        DetectedValue<string>? context = null,
        DetectedValue<string>? workingDirectory = null,
        DetectedValue<string>? dockerfile = null,
        DetectedValue<string>? output = null,
        DetectedValue<string>? install = null,
        DetectedValue<string>? build = null,
        DetectedValue<string>? start = null,
        DetectedValue<int>? port = null) =>
        new(
            appRoot,
            UnitRole.Server,
            Detected("node"),
            DetectedValue<string>.Defaulted("20", "current LTS"),
            new DetectedBuild(
                builderValue ?? Detected(builder),
                context ?? Detected(appRoot),
                workingDirectory ?? Detected(appRoot),
                install ?? DetectedValue<string>.NotApplicable("not in this test"),
                build ?? DetectedValue<string>.NotApplicable("not in this test"),
                output ?? DetectedValue<string>.NotApplicable("not in this test"),
                dockerfile ?? DetectedValue<string>.NotApplicable("not in this test")),
            new DetectedRun(
                start ?? DetectedValue<string>.NotApplicable("not in this test"),
                port ?? DetectedValue<int>.NotApplicable("not in this test"),
                DetectedValue<string>.Defaulted("/", "site root")),
            0.9,
            RepositoryPath.Combine(appRoot, "package.json"));

    private static DeployTargetConfig Config(string? root = "apps/api") => new() { Role = "server", RootDirectory = root };

    [Fact]
    public void AUsersDockerfileThatNeedsTheRepositoryRootIsBuiltFromIt()
    {
        var unit = Unit(
            Builder.UserDockerfile,
            context: Detected(RepositoryPath.Root),
            dockerfile: Detected("apps/api/Dockerfile"),
            port: Detected(5000));

        var build = CoolifyUnitBuild.From(unit, Config(), out var why, "abcdef1234567");

        Assert.NotNull(build);
        Assert.Null(why);
        Assert.Equal("dockerfile", build!.BuildPack);
        Assert.Equal("/", build.BaseDirectory);
        Assert.Equal("/apps/api/Dockerfile", build.DockerfileLocation);
        Assert.Equal("5000", build.ExposedPort);
        Assert.Contains("apps/api/Dockerfile", build.LogLine);
        Assert.Contains("the repository root", build.LogLine);
        Assert.Contains("COPY packages/shared", build.LogLine);
        Assert.Contains("abcdef1", build.LogLine);
        // The configured folder was apps/api; the user is told it was not the one used.
        Assert.Contains("apps/api", build.LogLine[build.LogLine.IndexOf("configured", StringComparison.Ordinal)..]);
    }

    [Fact]
    public void TheDockerfileLocationIsReadRelativeToTheBuildContext()
    {
        var unit = Unit(
            Builder.UserDockerfile,
            context: Detected("apps"),
            dockerfile: Detected("apps/api/Dockerfile"));

        var build = CoolifyUnitBuild.From(unit, Config(), out _);

        Assert.Equal("/apps", build!.BaseDirectory);
        Assert.Equal("/api/Dockerfile", build.DockerfileLocation);
    }

    [Fact]
    public void ABuildDeployAtRecordedThisDeployIsLeftToTheProvisioners()
    {
        var unit = Unit(Builder.UserDockerfile, context: Detected(""), dockerfile: Detected("apps/api/Dockerfile"));
        var config = Config();
        config.BuildContextDirectory = "/apps/api";
        config.DockerfilePath = "/Dockerfile";

        Assert.Null(CoolifyUnitBuild.From(unit, config, out var why));
        Assert.NotNull(why);
    }

    [Fact]
    public void AComposeTargetIsLeftAlone()
    {
        var unit = Unit(Builder.UserDockerfile, context: Detected(""), dockerfile: Detected("apps/api/Dockerfile"));
        var config = Config();
        config.ComposeFileLocation = "docker-compose.yml";

        Assert.Null(CoolifyUnitBuild.From(unit, config, out _));
    }

    [Fact]
    public void ABuilderDetectionCouldNotDecideIsNotActedOn()
    {
        var unit = Unit(
            Builder.UserDockerfile,
            builderValue: DetectedValue<Builder>.Inconclusive("two Dockerfiles"),
            context: Detected(""),
            dockerfile: Detected("apps/api/Dockerfile"));

        Assert.Null(CoolifyUnitBuild.From(unit, Config(), out var why));
        Assert.NotNull(why);
    }

    [Fact]
    public void AnInconclusiveBuildContextIsNotActedOn()
    {
        var unit = Unit(
            Builder.UserDockerfile,
            context: DetectedValue<string>.Inconclusive("a COPY line could not be read"),
            dockerfile: Detected("apps/api/Dockerfile"));

        Assert.Null(CoolifyUnitBuild.From(unit, Config(), out var why));
        Assert.NotNull(why);
    }

    [Fact]
    public void ABuildContextReadOnlyInPartIsNotActedOn()
    {
        var unit = Unit(
            Builder.UserDockerfile,
            context: Detected("", confidence: 0.6),
            dockerfile: Detected("apps/api/Dockerfile"));

        Assert.Null(CoolifyUnitBuild.From(unit, Config(), out _));
    }

    [Fact]
    public void ABuildContextTheUserChoseIsHonoured()
    {
        var unit = Unit(
            Builder.UserDockerfile,
            context: DetectedValue<string>.UserSet("", [], changedSinceChosen: false),
            dockerfile: Detected("apps/api/Dockerfile"));

        var build = CoolifyUnitBuild.From(unit, Config(), out _);

        Assert.Equal("/", build!.BaseDirectory);
        Assert.Contains("you chose", build.LogLine);
    }

    [Fact]
    public void APortTheTargetAlreadyRecordedWinsOverTheUnits()
    {
        var unit = Unit(
            Builder.UserDockerfile,
            context: Detected(""),
            dockerfile: Detected("apps/api/Dockerfile"),
            port: Detected(5000));
        var config = Config();
        config.ExposedPort = "7000";

        var build = CoolifyUnitBuild.From(unit, config, out _);

        Assert.Null(build!.ExposedPort);
    }

    [Fact]
    public void AStaticUnitPublishesItsOutputRelativeToItsAppRoot()
    {
        var unit = Unit(Builder.Static, appRoot: "web", output: Detected("web/public"));

        var build = CoolifyUnitBuild.From(unit, Config("web"), out _);

        Assert.Equal("static", build!.BuildPack);
        Assert.Equal("/web", build.BaseDirectory);
        Assert.Equal("/public", build.PublishDirectory);
        Assert.Null(build.DockerfileLocation);
    }

    [Fact]
    public void AStaticUnitWhoseOutputIsItsRootPublishesTheRoot()
    {
        var unit = Unit(Builder.Static, appRoot: "web", output: Detected("web"));

        Assert.Equal("/", CoolifyUnitBuild.From(unit, Config("web"), out _)!.PublishDirectory);
    }

    [Fact]
    public void AStaticUnitOnATargetWithABuildCommandIsNotSentToTheStaticPack()
    {
        // Coolify's static pack copies the tree unbuilt; the build command the user added would never run.
        var unit = Unit(Builder.Static, appRoot: "web", output: Detected("web"));
        var config = Config("web");
        config.BuildCommand = "npm run build";

        Assert.Null(CoolifyUnitBuild.From(unit, config, out var why));
        Assert.NotNull(why);
    }

    [Fact]
    public void ANixpacksUnitRunsFromItsWorkingDirectoryWithItsOwnCommandsWhereTheTargetHasNone()
    {
        var unit = Unit(
            Builder.Nixpacks,
            appRoot: "apps/api",
            workingDirectory: Detected(""),
            install: Detected("pnpm install"),
            build: Detected("pnpm --filter api build"),
            start: Detected("node apps/api/dist/main.js"));
        var config = Config();
        config.BuildCommand = "npm run build:api";

        var build = CoolifyUnitBuild.From(unit, config, out _);

        Assert.Equal("nixpacks", build!.BuildPack);
        Assert.Equal("/", build.BaseDirectory);
        Assert.Equal("pnpm install", build.InstallCommand);
        // The target's own command wins, as in 1.17.
        Assert.Null(build.BuildCommand);
        Assert.Equal("node apps/api/dist/main.js", build.StartCommand);
    }

    [Fact]
    public void ANixpacksUnitWithAnUndecidedWorkingDirectoryRunsFromItsAppRoot()
    {
        var unit = Unit(
            Builder.Nixpacks,
            appRoot: "apps/api",
            workingDirectory: DetectedValue<string>.Inconclusive("no lockfile"));

        Assert.Equal("/apps/api", CoolifyUnitBuild.From(unit, Config(), out _)!.BaseDirectory);
    }

    [Theory]
    [InlineData(Builder.OwnedDockerfile)]
    [InlineData(Builder.Railpack)]
    public void BuildersTheSyncCannotDescribeAloneAreLeftAlone(Builder builder)
    {
        var unit = Unit(builder, context: Detected(""));

        Assert.Null(CoolifyUnitBuild.From(unit, Config(), out var why));
        Assert.NotNull(why);
    }
}
