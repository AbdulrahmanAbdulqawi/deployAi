using DeployAI.Api.Services.Detection;
using DeployAI.Core.Deployments;
using DeployAI.Core.Deployments.Generation;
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
        DetectedValue<int>? port = null,
        DetectedValue<string>? release = null) =>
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
                DetectedValue<string>.Defaulted("/", "site root"),
                release),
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

    // Plan item 2.5 (DD-10). Coolify's pre_deployment_command runs in the OLD container, so a
    // migration declared by the repository (a Procfile's release:) either never ran or ran against
    // code that was not the code being deployed. For a Nixpacks build the start command is the only
    // hook DeployAt controls, so the release step becomes part of the new container's start.

    private static readonly Evidence ProcfileRelease = new("Procfile", "Procfile release:", "test", EvidenceTiers.ExplicitConfig);

    private static DetectedValue<string> DetectedRelease(string command) =>
        DetectedValue<string>.Detected(command, 0.95, ProcfileRelease);

    [Fact]
    public void ANixpacksUnitWithADetectedReleaseCommandStartsWithItsMigrationFirst()
    {
        var unit = Unit(
            Builder.Nixpacks,
            start: Detected("node dist/index.js"),
            release: DetectedRelease("npx prisma migrate deploy"));

        var build = CoolifyUnitBuild.From(unit, Config(), out _);

        Assert.StartsWith("sh -c 'npx prisma migrate deploy ||", build!.StartCommand);
        Assert.Equal(
            ReleaseCommandWrapper.Wrap("npx prisma migrate deploy", "node dist/index.js"),
            build.StartCommand);
        Assert.Contains("Before the new version starts it runs npx prisma migrate deploy", build.LogLine);
        Assert.Contains("Procfile release:", build.LogLine);
        Assert.Contains("if that fails, the new version does not start.", build.LogLine);
    }

    [Fact]
    public void TheTargetsConfiguredStartCommandIsTheOneWrapped()
    {
        var unit = Unit(
            Builder.Nixpacks,
            start: Detected("node dist/index.js"),
            release: DetectedRelease("npx prisma migrate deploy"));
        var config = Config();
        config.StartCommand = "npm run start:prod";

        var build = CoolifyUnitBuild.From(unit, config, out _);

        Assert.StartsWith("sh -c '", build!.StartCommand);
        Assert.Equal(
            ReleaseCommandWrapper.Wrap("npx prisma migrate deploy", "npm run start:prod"),
            build.StartCommand);
        // Per deploy only (DD-7): the stored target keeps the start command the user set.
        Assert.Equal("npm run start:prod", config.StartCommand);
    }

    [Fact]
    public void AReleaseCommandTheUserChoseIsRunToo()
    {
        var unit = Unit(
            Builder.Nixpacks,
            start: Detected("node dist/index.js"),
            release: DetectedValue<string>.UserSet("npm run migrate", [], changedSinceChosen: false));

        var build = CoolifyUnitBuild.From(unit, Config(), out _);

        Assert.StartsWith("sh -c '", build!.StartCommand);
        Assert.Equal(ReleaseCommandWrapper.Wrap("npm run migrate", "node dist/index.js"), build.StartCommand);
        Assert.Contains("Before the new version starts it runs npm run migrate", build.LogLine);
    }

    public static TheoryData<string> UnsettledReleases => new() { "null", "notApplicable", "inconclusive", "defaulted" };

    [Theory]
    [MemberData(nameof(UnsettledReleases))]
    public void AReleaseCommandThatIsNotSettledIsNotRun(string shape)
    {
        DetectedValue<string>? release = shape switch
        {
            "notApplicable" => DetectedValue<string>.NotApplicable("nothing in the repository declares a release command"),
            "inconclusive" => DetectedValue<string>.Inconclusive("two files name different release commands"),
            "defaulted" => DetectedValue<string>.Defaulted("npm run migrate", "a guess"),
            _ => null,
        };
        var unit = Unit(Builder.Nixpacks, start: Detected("node dist/index.js"), release: release);

        var build = CoolifyUnitBuild.From(unit, Config(), out _);

        Assert.Equal("node dist/index.js", build!.StartCommand);
        Assert.DoesNotContain("release", build.LogLine, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void WithNoStartCommandKnownTheReleaseIsNotRunAndTheLogSaysSo()
    {
        var unit = Unit(Builder.Nixpacks, release: DetectedRelease("npx prisma migrate deploy"));

        var build = CoolifyUnitBuild.From(unit, Config(), out _);

        Assert.Null(build!.StartCommand);
        Assert.Contains(
            "The release command npx prisma migrate deploy is not run: DeployAt knows no start command to run it before. "
            + "Set a start command for this app to have it run on every deploy.",
            build.LogLine);
    }

    [Fact]
    public void AStartCommandThatAlreadyRunsTheReleaseIsNotWrappedAgain()
    {
        var unit = Unit(Builder.Nixpacks, release: DetectedRelease("npx prisma migrate deploy"));
        var config = Config();
        config.StartCommand = "npx prisma migrate deploy && node dist/index.js";

        var build = CoolifyUnitBuild.From(unit, config, out _);

        // The target's own start goes out as it is (the orchestrator falls back to it).
        Assert.Null(build!.StartCommand);
        Assert.DoesNotContain("Before the new version starts", build.LogLine);
        Assert.DoesNotContain("is not run", build.LogLine);
        // "Found it already wired" is said, so it never reads like "no release command found".
        Assert.Contains(
            "Your start command already runs npx prisma migrate deploy, so DeployAt leaves it as it is.",
            build.LogLine);
    }

    [Fact]
    public void AStartRunningADifferentCommandThatMerelyBeginsLikeTheReleaseIsStillWrapped()
    {
        var unit = Unit(Builder.Nixpacks, release: DetectedRelease("npm run migrate"));
        var config = Config();
        config.StartCommand = "npm run migrate:prod && node dist/index.js";

        var build = CoolifyUnitBuild.From(unit, config, out _);

        Assert.Equal(
            ReleaseCommandWrapper.Wrap("npm run migrate", "npm run migrate:prod && node dist/index.js"),
            build!.StartCommand);
        Assert.Contains("Before the new version starts it runs npm run migrate", build.LogLine);
    }

    [Fact]
    public void ACompoundStartIsWrappedWithoutExecSoAllOfItStillRuns()
    {
        // A Procfile `web: cd api && node server.js`: behind `exec`, this fails with
        // `exec: cd: not found` on every deploy (review of plan item 2.5).
        var unit = Unit(
            Builder.Nixpacks,
            start: Detected("cd api && node server.js"),
            release: DetectedRelease("npx prisma migrate deploy"));

        var build = CoolifyUnitBuild.From(unit, Config(), out _);

        Assert.Equal(
            $"sh -c 'npx prisma migrate deploy || {{ echo \"{ReleaseLogMarkers.MigrationFailed}\"; exit 1; }}; cd api && node server.js'",
            build!.StartCommand);
        Assert.True(DeployAI.Providers.Coolify.CoolifyCommandRules.IsAccepted(build.StartCommand!));
    }

    [Theory]
    [InlineData("npx prisma migrate deploy", "node -e 'require(\"./dist\")'")]
    [InlineData("echo 'migrating' && npm run migrate", "node dist/index.js")]
    public void AQuoteCoolifyWouldRefuseLeavesTheStartUnwrappedAndTheLogSaysWhy(string release, string start)
    {
        // The '\'' escape puts a backslash outside quotes; Coolify's API refuses any backslash in
        // start_command (SHELL_SAFE_COMMAND_PATTERN), so wrapping would turn an accepted start command
        // into a 422 on every deploy and at creation.
        var unit = Unit(Builder.Nixpacks, start: Detected(start), release: DetectedRelease(release));

        var build = CoolifyUnitBuild.From(unit, Config(), out _);

        Assert.Equal(start, build!.StartCommand);
        Assert.DoesNotContain("Before the new version starts", build.LogLine);
        Assert.Contains($"The release command {release} is not run:", build.LogLine);
        Assert.Contains("Coolify does not accept in a start command", build.LogLine);
    }

    [Fact]
    public void AQuoteInTheConfiguredStartLeavesTheConfiguredStartToTheOrchestrator()
    {
        var unit = Unit(Builder.Nixpacks, release: DetectedRelease("npm run migrate"));
        var config = Config();
        config.StartCommand = "node -e 'require(1)'";

        var build = CoolifyUnitBuild.From(unit, config, out _);

        Assert.Null(build!.StartCommand);
        Assert.Contains("The release command npm run migrate is not run:", build.LogLine);
    }

    [Theory]
    [InlineData("node dist/index.js")]
    [InlineData("cd api && node server.js")]
    [InlineData("bundle exec puma -C config/puma.rb")]
    [InlineData("gunicorn app:app --bind 0.0.0.0:8000")]
    public void EveryWrappedStartCommandIsOneCoolifyAccepts(string start)
    {
        var unit = Unit(Builder.Nixpacks, start: Detected(start), release: DetectedRelease("npx prisma migrate deploy"));

        var build = CoolifyUnitBuild.From(unit, Config(), out _);

        Assert.StartsWith("sh -c '", build!.StartCommand);
        Assert.True(DeployAI.Providers.Coolify.CoolifyCommandRules.IsAccepted(build.StartCommand!), build.StartCommand);
    }

    [Fact]
    public void AUsersDockerfileWithAReleaseCommandIsToldToRunItInTheEntrypoint()
    {
        var unit = Unit(
            Builder.UserDockerfile,
            context: Detected("apps/api"),
            dockerfile: Detected("apps/api/Dockerfile"),
            start: Detected("node dist/index.js"),
            release: DetectedRelease("npx prisma migrate deploy"));

        var build = CoolifyUnitBuild.From(unit, Config(), out _);

        Assert.Null(build!.StartCommand);
        Assert.Contains(
            "Your Dockerfile builds this app, so DeployAt cannot run npx prisma migrate deploy before it starts; "
            + "run it in your image's entrypoint.",
            build.LogLine);
    }
}
