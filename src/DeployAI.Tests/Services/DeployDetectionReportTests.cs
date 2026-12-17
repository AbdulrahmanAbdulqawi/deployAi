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

    // ---- Migration chain (plan item 2.9) -------------------------------------------------------------

    private static DeployableUnit DotnetUnit(UnitRole role)
    {
        var evidence = new Evidence("api/Api.csproj", "Sdk=Microsoft.NET.Sdk.Web", "dotnet", EvidenceTiers.OwnManifest);
        DetectedValue<string> Str(string value) => DetectedValue<string>.Detected(value, 0.95, evidence);
        DetectedValue<string> NotHere() => DetectedValue<string>.NotApplicable("not in this test");
        return new DeployableUnit(
            "api",
            role,
            Str("dotnet"),
            DetectedValue<string>.Defaulted("net8.0", "test"),
            new DetectedBuild(
                DetectedValue<Builder>.Detected(Builder.Nixpacks, 0.95, evidence),
                Str("api"),
                Str("api"),
                NotHere(),
                NotHere(),
                NotHere(),
                NotHere()),
            new DetectedRun(NotHere(), DetectedValue<int>.NotApplicable("none"), DetectedValue<string>.Defaulted("/", "root")),
            0.95,
            "api/Api.csproj");
    }

    private static RepositorySnapshot EfRepo(bool duplicate, bool truncated = false)
    {
        var f = SnapshotFixture.Repo("o/r")
            .File("api/Api.csproj", "<Project Sdk=\"Microsoft.NET.Sdk.Web\" />")
            .Path("api/Migrations/20240101120000_InitialCreate.cs")
            .Path("api/Migrations/20240101120000_InitialCreate.Designer.cs")
            .Path("api/Migrations/AppDbContextModelSnapshot.cs");
        if (duplicate)
        {
            f.Path("api/Migrations/20240101120000_Seed.cs")
                .Path("api/Migrations/20240101120000_Seed.Designer.cs");
        }

        if (truncated)
            f.Truncated("api/Migrations");
        return f.Build();
    }

    private static DeployTargetConfig NixpacksBuild() => new() { Role = "server", RootDirectory = "api" };

    [Fact]
    public void ABrokenMigrationChain_OnAServer_IsAMigrationCheckLine()
    {
        var unit = DotnetUnit(UnitRole.Server);
        var detection = new TargetDetection(EfRepo(duplicate: true), Result(unit), unit, null, false);

        var line = Assert.Single(DeployDetectionReport.Lines(detection, NixpacksBuild()));

        Assert.StartsWith("Migration check: two migrations share the id 20240101120000", line);
    }

    [Fact]
    public void AMigrationsFolderTheListingCouldNotSee_IsAMigrationCheckCouldNotCheckLine()
    {
        var unit = DotnetUnit(UnitRole.Server);
        var detection = new TargetDetection(EfRepo(duplicate: true, truncated: true), Result(unit), unit, null, false);

        var line = Assert.Single(DeployDetectionReport.Lines(detection, NixpacksBuild()));

        Assert.StartsWith("Migration check could not check api/Migrations: ", line);
        Assert.Contains("could not be listed in full, so the chain was not checked", line);
    }

    [Fact]
    public void ABrokenMigrationChain_OnAWebsite_IsNotReported()
    {
        var unit = DotnetUnit(UnitRole.Website);
        var detection = new TargetDetection(EfRepo(duplicate: true), Result(unit), unit, null, false);

        Assert.Empty(DeployDetectionReport.Lines(detection, NixpacksBuild()));
    }

    // ---- Severity (owner decision D-I, plan item 4.33) ------------------------------------------------

    [Fact]
    public void DuplicateMigrationIds_AreCertainToFail()
    {
        var unit = DotnetUnit(UnitRole.Server);
        var detection = new TargetDetection(EfRepo(duplicate: true), Result(unit), unit, null, false);

        var finding = Assert.Single(DeployDetectionReport.Findings(detection, NixpacksBuild()));

        Assert.Equal(PreflightSeverity.CertainFailure, finding.Severity);
        Assert.StartsWith("two migrations share the id", finding.Message);
    }

    [Fact]
    public void AMigrationsFolderTheListingCouldNotSee_IsOnlyAWarning()
    {
        var unit = DotnetUnit(UnitRole.Server);
        var detection = new TargetDetection(EfRepo(duplicate: true, truncated: true), Result(unit), unit, null, false);

        Assert.All(DeployDetectionReport.Findings(detection, NixpacksBuild()), f => Assert.Equal(PreflightSeverity.Warning, f.Severity));
    }

    [Fact]
    public void AMissingDockerfile_IsAWarning_UntilTheResolutionIsVerifiedLive()
    {
        var detection = new TargetDetection(Repo("FROM node:20\n"), Result(Unit()), Unit(), null, false);
        var config = RootDockerfileBuild();
        config.DockerfilePath = "/apps/api/Missing.Dockerfile";

        var finding = Assert.Single(DeployDetectionReport.Findings(detection, config));

        Assert.Contains("does not exist at this commit", finding.Line);
        Assert.Equal(PreflightSeverity.Warning, finding.Severity);
    }

    [Fact]
    public void TheBlockedLine_NamesTheFinding_AndTheWayPastIt()
    {
        var certain = new[]
        {
            new PreflightReportLine("Migration check: a.", "two migrations share the id 1 (a, b)", PreflightSeverity.CertainFailure),
            new PreflightReportLine("Migration check: b.", "two migrations are both named Seed (a, b); the project will not compile.", PreflightSeverity.CertainFailure),
        };

        var line = DeployDetectionReport.BlockedLine(certain);

        Assert.StartsWith(DeployAI.Core.Deployments.Generation.ReleaseLogMarkers.PreflightBlockedPrefix, line);
        Assert.Contains("did not start it: two migrations share the id 1 (a, b). Two migrations are both named Seed", line);
        Assert.EndsWith("or choose Deploy anyway to build it regardless.", line);
    }

    [Fact]
    public void ACleanMigrationChain_SaysNothing()
    {
        var unit = DotnetUnit(UnitRole.Server);
        var detection = new TargetDetection(EfRepo(duplicate: false), Result(unit), unit, null, false);

        Assert.Empty(DeployDetectionReport.Lines(detection, NixpacksBuild()));
    }
}
