using DeployAI.Api.Services.Detection;
using DeployAI.Core.Deployments;
using DeployAI.Core.Detection;
using DeployAI.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Moq;
using Harness = DeployAI.Tests.Services.DeploymentOrchestratorRailwayDockerTests.Harness;

namespace DeployAI.Tests.Services;

/// <summary>
/// A Railway server whose bound unit settles a release command gets it as Railway's own
/// <c>preDeployCommand</c> on every deploy (plan item 2.12), so Railway runs it in a container of the
/// new image before traffic moves and stops the deploy if it fails.
/// </summary>
/// <remarks>
/// Before this, a Prisma, Django, Alembic or Laravel app on Railway met an empty database: plans 2.4,
/// 2.5 and 2.8 taught detection the migrate step, and only Coolify Nixpacks builds ever ran it. What
/// DeployAt writes it records (<see cref="DeployTargetConfig.ManagedPreDeployCommand"/>), so it can
/// take back its own command when the repository stops declaring one without ever clearing a command
/// the user set in Railway's dashboard. These drive the real job runner with a faked Railway provider
/// and read the environment it is handed.
/// </remarks>
public class DeploymentOrchestratorRailwayReleaseTests
{
    private const string NodeServer = """{"role":"server","framework":"node","rootDirectory":"api"}""";

    private const string NodeServerWithManagedRelease =
        """{"role":"server","framework":"node","rootDirectory":"api","managedPreDeployCommand":"npx prisma migrate deploy"}""";

    private static readonly Evidence PrismaSchema =
        new("api/prisma/schema.prisma", "api/prisma/schema.prisma declares a Prisma schema with migrations", "test", EvidenceTiers.OwnManifest);

    [Fact]
    public async Task ASettledReleaseCommandIsSentAsRailwaysPreDeployCommand_AndRecordedAsDeployAts()
    {
        await using var harness = await Harness.CreateAsync(NodeServer);
        harness.BindUnit(NodeUnit(DetectedValue<string>.Detected("npx prisma migrate deploy", 0.9, PrismaSchema)));

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        var environment = Assert.Single(harness.Environments);
        Assert.Equal("npx prisma migrate deploy", environment["preDeployCommand"]);
        Assert.Equal("npx prisma migrate deploy", (await StoredConfigAsync(harness)).ManagedPreDeployCommand);
        Assert.Contains(
            "Before the new version takes traffic Railway runs npx prisma migrate deploy "
            + "(api/prisma/schema.prisma declares a Prisma schema with migrations) in a container of the new image; "
            + "if it fails, the deploy stops and the current version keeps serving.",
            await harness.LogLinesAsync());
        Assert.Equal(DeploymentStatuses.Success, await harness.TargetStatusAsync());
    }

    [Fact]
    public async Task AReleaseCommandTheUserChoseIsSentToo_AndTheLogSaysTheyChoseIt()
    {
        await using var harness = await Harness.CreateAsync(NodeServer);
        harness.BindUnit(NodeUnit(DetectedValue<string>.UserSet("npm run migrate", [], false)));

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        var environment = Assert.Single(harness.Environments);
        Assert.Equal("npm run migrate", environment["preDeployCommand"]);
        Assert.Contains(await harness.LogLinesAsync(), line =>
            line.StartsWith("Before the new version takes traffic Railway runs npm run migrate (you chose it)", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AReleaseCommandTheRepositoryNoLongerDeclares_IsClearedOnRailway_AndTheRecordIsDropped()
    {
        await using var harness = await Harness.CreateAsync(NodeServerWithManagedRelease);
        harness.BindUnit(NodeUnit(DetectedValue<string>.NotApplicable("nothing in the repository declares a release command")));

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        var environment = Assert.Single(harness.Environments);
        Assert.True(environment.TryGetValue("preDeployCommand", out var sent));
        Assert.Equal(string.Empty, sent);
        Assert.Null((await StoredConfigAsync(harness)).ManagedPreDeployCommand);
        Assert.Contains(await harness.LogLinesAsync(), line =>
            line.StartsWith("DeployAt removed the release command it had set (npx prisma migrate deploy): ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task WithNoReleaseCommand_AndNoneDeployAtSet_NothingIsSent_SoTheUsersOwnStays()
    {
        await using var harness = await Harness.CreateAsync(NodeServer);
        harness.BindUnit(NodeUnit(DetectedValue<string>.NotApplicable("nothing in the repository declares a release command")));

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        var environment = Assert.Single(harness.Environments);
        Assert.False(environment.ContainsKey("preDeployCommand"));
        Assert.Null((await StoredConfigAsync(harness)).ManagedPreDeployCommand);
    }

    [Fact]
    public async Task ADetectionThatThrows_SendsNothing_KeepsTheRecord_AndTheDeployGoesOn()
    {
        await using var harness = await Harness.CreateAsync(NodeServerWithManagedRelease);
        harness.Detection
            .Setup(d => d.DetectForTargetAsync(It.IsAny<Project>(), It.IsAny<DeployTarget>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("GitHub said no"));

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        var environment = Assert.Single(harness.Environments);
        Assert.False(environment.ContainsKey("preDeployCommand"));
        Assert.Equal("npx prisma migrate deploy", (await StoredConfigAsync(harness)).ManagedPreDeployCommand);
        Assert.Equal(DeploymentStatuses.Success, await harness.TargetStatusAsync());
        Assert.Contains(await harness.LogLinesAsync(), line =>
            line.StartsWith("Release command not checked on this deploy: ", StringComparison.Ordinal)
            && line.Contains("GitHub said no", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnInconclusiveReleaseCommand_SendsNothing_AndKeepsTheRecord()
    {
        await using var harness = await Harness.CreateAsync(NodeServerWithManagedRelease);
        harness.BindUnit(NodeUnit(DetectedValue<string>.Inconclusive("two files name different release commands")));

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        var environment = Assert.Single(harness.Environments);
        Assert.False(environment.ContainsKey("preDeployCommand"));
        Assert.Equal("npx prisma migrate deploy", (await StoredConfigAsync(harness)).ManagedPreDeployCommand);
        Assert.Contains(await harness.LogLinesAsync(), line =>
            line.StartsWith("Release command not checked on this deploy: ", StringComparison.Ordinal)
            && line.Contains("two files name different release commands", StringComparison.Ordinal));
    }

    [Fact]
    public async Task WithNoBoundUnit_NothingIsSent_AndTheRecordIsKept()
    {
        // The harness's default detection reads nothing and binds no unit.
        await using var harness = await Harness.CreateAsync(NodeServerWithManagedRelease);

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        var environment = Assert.Single(harness.Environments);
        Assert.False(environment.ContainsKey("preDeployCommand"));
        Assert.Equal("npx prisma migrate deploy", (await StoredConfigAsync(harness)).ManagedPreDeployCommand);
        Assert.Contains(
            "Release command not checked on this deploy: the repository was not read in this test.",
            await harness.LogLinesAsync());
    }

    [Fact]
    public async Task AWebsiteTargetIsLeftAlone()
    {
        await using var harness = await Harness.CreateAsync("""{"role":"website","framework":"vite","rootDirectory":"web"}""");
        harness.BindUnit(NodeUnit(DetectedValue<string>.Detected("npx prisma migrate deploy", 0.9, PrismaSchema)));

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        var environment = Assert.Single(harness.Environments);
        Assert.False(environment.ContainsKey("preDeployCommand"));
        Assert.Null((await StoredConfigAsync(harness)).ManagedPreDeployCommand);
        Assert.DoesNotContain(await harness.LogLinesAsync(), line => line.Contains("release command", StringComparison.OrdinalIgnoreCase)
            || line.Contains("Railway runs", StringComparison.Ordinal));
    }

    private static async Task<DeployTargetConfig> StoredConfigAsync(Harness harness)
    {
        harness.Db.ChangeTracker.Clear();
        return DeployTargetConfig.Parse((await harness.Db.DeployTargets.AsNoTracking().SingleAsync()).ConfigJson);
    }

    private static DeployableUnit NodeUnit(DetectedValue<string> release)
    {
        var evidence = new Evidence("api/package.json", "api/package.json names express", "test", EvidenceTiers.OwnManifest);
        DetectedValue<string> Str(string value) => DetectedValue<string>.Detected(value, 0.95, evidence);
        return new DeployableUnit(
            "api",
            UnitRole.Server,
            Str("express"),
            DetectedValue<string>.Defaulted("20", "current LTS"),
            new DetectedBuild(
                DetectedValue<Builder>.Detected(Builder.Railpack, 0.9, evidence),
                Str("api"),
                Str("api"),
                Str("npm ci"),
                DetectedValue<string>.NotApplicable("no build script"),
                DetectedValue<string>.NotApplicable("a server"),
                DetectedValue<string>.NotApplicable("no Dockerfile")),
            new DetectedRun(
                Str("node server.js"),
                DetectedValue<int>.Defaulted(3000, "express default"),
                DetectedValue<string>.Defaulted("/", "root"),
                release),
            0.95,
            "api/package.json");
    }
}
