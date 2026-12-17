using DeployAI.Core.Deployments.Generation;
using DeployAI.Core.Detection;
using DeployAI.Infrastructure.Detection;

namespace DeployAI.Tests.Detection;

/// <summary>
/// Doc 14 §5 Phase 1 item 7 (plan item 1.26): before Coolify builds, check that what the build needs
/// exists in the repository at the pinned commit — the build context, the Dockerfile, every file a
/// user's Dockerfile COPYs, and the entry project. D12 is the failure this predicts:
/// <c>apps/api/Dockerfile</c> with <c>COPY apps/api/package.json ./</c> built from <c>apps/api</c>
/// fails on a path that is not there, and the user saw it only as Coolify's build log. Advisory: a
/// finding is a line in the deploy log, never a refusal. "Could not check" stays distinct from
/// "missing" (the absence rule).
/// </summary>
public class StaticPreflightTests
{
    private const string D12Dockerfile = """
        FROM node:20-alpine
        WORKDIR /app
        COPY apps/api/package.json ./
        RUN npm install
        COPY . .
        CMD ["node", "index.js"]
        """;

    private static DeployableUnit Unit(
        string appRoot = "apps/api",
        string? manifest = "apps/api/package.json",
        Builder builder = Builder.UserDockerfile)
    {
        var evidence = new Evidence(appRoot, "test", "test", EvidenceTiers.OwnManifest);
        DetectedValue<string> Str(string value) => DetectedValue<string>.Detected(value, 0.95, evidence);
        DetectedValue<string> NotHere() => DetectedValue<string>.NotApplicable("not in this test");
        return new DeployableUnit(
            appRoot,
            UnitRole.Server,
            Str("node"),
            DetectedValue<string>.Defaulted("20", "current LTS"),
            new DetectedBuild(
                DetectedValue<Builder>.Detected(builder, 0.95, evidence),
                Str(appRoot),
                Str(appRoot),
                NotHere(),
                NotHere(),
                NotHere(),
                NotHere()),
            new DetectedRun(NotHere(), DetectedValue<int>.NotApplicable("none"), DetectedValue<string>.Defaulted("/", "root")),
            0.95,
            manifest);
    }

    private static RepositorySnapshot D12Repo() => SnapshotFixture.Repo("o/r")
        .File("apps/api/Dockerfile", D12Dockerfile)
        .File("apps/api/package.json", "{}")
        .File("apps/api/index.js", "")
        .Build();

    [Fact]
    public void D12_ACopySourceWrittenFromTheRoot_IsMissingFromAContextAtTheDockerfilesFolder()
    {
        var findings = StaticPreflight.Check(D12Repo(), Unit(), "apps/api", "apps/api/Dockerfile");

        var finding = Assert.Single(findings);
        Assert.Equal(PreflightOutcome.Missing, finding.Outcome);
        Assert.Equal("apps/api/apps/api/package.json", finding.Path);
        Assert.Contains("apps/api/Dockerfile copies apps/api/package.json", finding.Message);
        Assert.Contains("build context apps/api", finding.Message);
    }

    [Fact]
    public void D12_TheSameDockerfileBuiltFromTheRoot_HasEverythingItNeeds()
    {
        Assert.Empty(StaticPreflight.Check(D12Repo(), Unit(), "", "apps/api/Dockerfile"));
    }

    [Fact]
    public void ACopyThatClimbsAboveTheContext_IsOutsideTheBuildContext()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("apps/api/Dockerfile", "FROM node:20\nCOPY ../shared ./shared\nCOPY package.json ./\n")
            .File("apps/api/package.json", "{}")
            .File("apps/shared/index.js", "")
            .Build();

        var finding = Assert.Single(StaticPreflight.Check(snapshot, Unit(), "apps/api", "apps/api/Dockerfile"));

        Assert.Equal(PreflightOutcome.Missing, finding.Outcome);
        Assert.Contains("../shared", finding.Message);
        Assert.Contains("outside its build context apps/api", finding.Message);
    }

    [Fact]
    public void ACopyFromAnotherStage_IsNotCheckedAgainstTheRepository()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("apps/api/Dockerfile", """
                FROM node:20 AS build
                COPY package.json ./
                RUN npm ci
                FROM node:20
                COPY --from=build /app/dist ./dist
                COPY --from=build --chown=node:node /app/node_modules ./node_modules
                """)
            .File("apps/api/package.json", "{}")
            .Build();

        Assert.Empty(StaticPreflight.Check(snapshot, Unit(), "apps/api", "apps/api/Dockerfile"));
    }

    [Fact]
    public void AnEntryProjectThatIsNotInTheRepository_IsMissing()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("api/Program.cs", "")
            .Build();

        var finding = Assert.Single(StaticPreflight.Check(
            snapshot, Unit("api", "api/Api.csproj", Builder.Nixpacks), "api", null));

        Assert.Equal(PreflightOutcome.Missing, finding.Outcome);
        Assert.Equal("api/Api.csproj", finding.Path);
    }

    [Fact]
    public void ABuildContextThatIsNotInTheRepository_IsMissing()
    {
        var finding = Assert.Single(StaticPreflight.Check(D12Repo(), Unit(), "apps/server", "apps/server/Dockerfile"));

        Assert.Equal(PreflightOutcome.Missing, finding.Outcome);
        Assert.Equal("apps/server", finding.Path);
    }

    [Fact]
    public void ADockerfileThatIsNotInTheContext_IsMissing()
    {
        var finding = Assert.Single(StaticPreflight.Check(D12Repo(), Unit(), "apps/api", "apps/api/Dockerfile.prod"));

        Assert.Equal(PreflightOutcome.Missing, finding.Outcome);
        Assert.Equal("apps/api/Dockerfile.prod", finding.Path);
    }

    [Fact]
    public void AContextUnderATruncatedSubtree_CouldNotBeChecked_NotMissing()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("package.json", "{}")
            .Truncated("apps")
            .Build();

        var findings = StaticPreflight.Check(snapshot, Unit(), "apps/api", "apps/api/Dockerfile");

        Assert.NotEmpty(findings);
        Assert.All(findings, f => Assert.Equal(PreflightOutcome.CouldNotCheck, f.Outcome));
        Assert.Contains(findings, f => f.Path == "apps/api" && f.Message.Contains("apps"));
    }

    [Fact]
    public void DeployAtsOwnDockerfile_IsNotCopyChecked()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("apps/api/Dockerfile", GeneratedDockerfile.Marker + "\nFROM node:20\nCOPY not/here ./\n")
            .File("apps/api/package.json", "{}")
            .Build();

        Assert.Empty(StaticPreflight.Check(
            snapshot, Unit(builder: Builder.OwnedDockerfile), "apps/api", "apps/api/Dockerfile"));
    }
}
