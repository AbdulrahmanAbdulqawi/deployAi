using DeployAI.Api.Services.Detection;
using DeployAI.Core.Deployments;
using DeployAI.Core.Detection;
using DeployAI.Tests.Detection;

namespace DeployAI.Tests.Services;

/// <summary>
/// The deploy-log half of plan item 1.26: the static preflight's findings and DD-5's "the repository
/// changed since you chose this" notice, as lines the user reads before Coolify's build log.
/// </summary>
public class DeployDetectionReportTests
{
    private static readonly Evidence DockerfileFact =
        new("apps/api/Dockerfile", "COPY packages/shared exists under the repository root", "explicit-config", EvidenceTiers.ExplicitConfig);

    private static DeployableUnit Unit(
        DetectedValue<string>? buildCommand = null,
        DetectedValue<string>? installCommand = null)
    {
        DetectedValue<string> Str(string value) => DetectedValue<string>.Detected(value, 0.95, DockerfileFact);
        DetectedValue<string> NotHere() => DetectedValue<string>.NotApplicable("not in this test");
        return new DeployableUnit(
            "apps/api",
            UnitRole.Server,
            Str("node"),
            DetectedValue<string>.Defaulted("20", "current LTS"),
            new DetectedBuild(
                DetectedValue<Builder>.Detected(Builder.UserDockerfile, 0.95, DockerfileFact),
                Str(""),
                Str("apps/api"),
                installCommand ?? NotHere(),
                buildCommand ?? NotHere(),
                NotHere(),
                Str("apps/api/Dockerfile")),
            new DetectedRun(NotHere(), DetectedValue<int>.NotApplicable("none"), DetectedValue<string>.Defaulted("/", "root")),
            0.95,
            "apps/api/package.json");
    }

    private static DetectionResult Result(DeployableUnit unit, params SpecOverride[] overrides) =>
        new(SnapshotFixture.DefaultSha, 2, [], [], [unit], [], overrides, false, []);

    private static SpecOverride Chose(string field, string value) =>
        new("apps/api", field, value, "fingerprint", "user", DateTimeOffset.UnixEpoch);

    private static RepositorySnapshot Repo(string dockerfile) => SnapshotFixture.Repo("o/r")
        .File("apps/api/Dockerfile", dockerfile)
        .File("apps/api/package.json", "{}")
        .File("packages/shared/index.js", "")
        .Build();

    private static DeployTargetConfig RootDockerfileBuild() => new()
    {
        Role = "server",
        RootDirectory = "/",
        BuildContextDirectory = "/",
        DockerfilePath = "/apps/api/Dockerfile",
    };

    [Fact]
    public void AChoiceTheRepositoryChangedUnder_IsNoticed_NamingFieldValueAndUnit()
    {
        var unit = Unit(
            buildCommand: DetectedValue<string>.UserSet("pnpm build", [DockerfileFact], changedSinceChosen: true),
            installCommand: DetectedValue<string>.UserSet("pnpm install", [DockerfileFact], changedSinceChosen: false));
        var detection = new TargetDetection(
            Repo("FROM node:20\nCOPY . .\n"),
            Result(unit, Chose(SpecOverrideFields.BuildCommand, "pnpm build"), Chose(SpecOverrideFields.InstallCommand, "pnpm install")),
            unit, null, false);

        var lines = DeployDetectionReport.Lines(detection, RootDockerfileBuild());

        var notice = Assert.Single(lines);
        Assert.StartsWith("You chose pnpm build for the build command of apps/api; the repository changed since you chose this (", notice);
        Assert.Contains(DockerfileFact.Fact, notice);
        Assert.EndsWith("DeployAt kept your choice — check it still fits.", notice);
    }

    [Fact]
    public void AChoiceDetectionStillAgreesWith_IsNotNoticed()
    {
        var unit = Unit(buildCommand: DetectedValue<string>.UserSet("pnpm build", [DockerfileFact], changedSinceChosen: false));
        var detection = new TargetDetection(
            Repo("FROM node:20\nCOPY . .\n"),
            Result(unit, Chose(SpecOverrideFields.BuildCommand, "pnpm build")),
            unit, null, false);

        Assert.Empty(DeployDetectionReport.Lines(detection, RootDockerfileBuild()));
    }

    [Fact]
    public void AMissingCopySource_IsAPreflightLine_NamingTheDockerfileTheSourceAndTheContext()
    {
        var unit = Unit();
        var detection = new TargetDetection(
            Repo("FROM node:20\nCOPY packages/shared ./shared\nCOPY package.json ./\n"), Result(unit), unit, null, false);
        var config = new DeployTargetConfig { Role = "server", RootDirectory = "apps/api", DockerfilePath = "Dockerfile" };

        var lines = DeployDetectionReport.Lines(detection, config);

        Assert.Single(lines);
        Assert.Equal(
            "Preflight: apps/api/Dockerfile copies packages/shared, which is not in its build context apps/api; the build will fail on that COPY.",
            lines[0]);
    }

    [Fact]
    public void ACopyOutsideTheContext_IsAPreflightLineSayingSo()
    {
        var unit = Unit();
        var detection = new TargetDetection(
            Repo("FROM node:20\nCOPY ../../packages/shared ./shared\n"), Result(unit), unit, null, false);
        var config = new DeployTargetConfig { Role = "server", RootDirectory = "/apps/api", DockerfilePath = "/Dockerfile" };

        var line = Assert.Single(DeployDetectionReport.Lines(detection, config));

        Assert.Equal(
            "Preflight: apps/api/Dockerfile copies ../../packages/shared, which is outside its build context apps/api; the build will fail on that COPY.",
            line);
    }

    [Fact]
    public void WhatCouldNotBeChecked_IsSaid_AsCouldNotCheck()
    {
        var unit = Unit();
        var snapshot = SnapshotFixture.Repo("o/r").File("package.json", "{}").Truncated("apps").Build();
        var detection = new TargetDetection(snapshot, Result(unit), unit, null, false);
        var config = new DeployTargetConfig { Role = "server", RootDirectory = "apps/api", DockerfilePath = "Dockerfile" };

        var lines = DeployDetectionReport.Lines(detection, config);

        Assert.NotEmpty(lines);
        Assert.All(lines, l => Assert.StartsWith("Preflight could not check ", l));
        Assert.Contains(lines, l => l.Contains("apps/api") && l.Contains(": "));
    }

    [Fact]
    public void ABuildWithEverythingInPlace_SaysNothing()
    {
        var unit = Unit();
        var detection = new TargetDetection(
            Repo("FROM node:20\nCOPY packages/shared ./shared\nCOPY apps/api/package.json ./\n"), Result(unit), unit, null, false);

        Assert.Empty(DeployDetectionReport.Lines(detection, RootDockerfileBuild()));
    }

    [Fact]
    public void NoBoundUnit_SaysNothing()
    {
        var detection = new TargetDetection(Repo("FROM node:20\n"), null, null, "ambiguous", false);

        Assert.Empty(DeployDetectionReport.Lines(detection, RootDockerfileBuild()));
    }
}
