using DeployAI.Api.Services.Detection;
using DeployAI.Core.Deployments;
using DeployAI.Core.Deployments.Generation;
using DeployAI.Core.Detection;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.Detection;
using Microsoft.EntityFrameworkCore;
using Moq;
using static DeployAI.Tests.Services.DeploymentJobRunnerBuildConfigSyncTests;
using FakeCoolify = DeployAI.Tests.Services.DeploymentJobRunnerCommitPinTests.FakeCoolify;

namespace DeployAI.Tests.Services;

/// <summary>
/// Owner decision D-I (plan item 4.33): a preflight finding stops a deploy only when the deploy is
/// certain to fail, and the user can deploy anyway. Before, every finding was a deploy-log line and the
/// build was queued regardless: a .NET server whose committed chain had two migrations with one id —
/// which EF Core refuses to load — was built, started, and failed at <c>Migrate()</c> minutes later,
/// when the repository had said so before the build began.
/// </summary>
/// <remarks>
/// Drives the real job runner over the real Coolify provider and a faked Coolify, so "before the
/// provider is called" means no <c>/deploy</c> request was sent.
/// </remarks>
public class DeploymentPreflightBlockTests
{
    private const string DotnetServer =
        """{"role":"server","rootDirectory":"api","framework":"dotnet","serviceDirectory":"api"}""";

    private const string BlockedPrefix = "Stopped before building:";

    [Fact]
    public async Task DuplicateMigrationIds_StopTheDeployBeforeTheProviderBuildsIt()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await DotnetHarnessAsync(coolify, DuplicateMigrationIds());

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        Assert.True(
            coolify.IndexOf(r => r.Method == HttpMethod.Post && r.Path.EndsWith("/deploy")) < 0,
            "A deploy certain to fail was queued anyway. Requests: " + coolify.Describe());
        var target = await TargetAsync(harness);
        Assert.Equal(DeploymentStatuses.Failed, target.Status);
        var blocked = Assert.Single(await harness.LogLinesAsync(), line => line.StartsWith(BlockedPrefix, StringComparison.Ordinal));
        Assert.Contains("two migrations share the id 20240101120000", blocked, StringComparison.Ordinal);
        Assert.Contains("Deploy anyway", blocked, StringComparison.Ordinal);
        var analysis = DeploymentFailureAnalysisJson.Parse(target.FailureAnalysisJson);
        Assert.Equal(ReleaseFailureReason.PreflightBlocked, analysis?.Reason);
    }

    [Fact]
    public async Task DuplicateMigrationIds_WithTheOverride_AreBuiltAnyway_AndTheLogSaysTheUserChoseTo()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await DotnetHarnessAsync(coolify, DuplicateMigrationIds());
        var deployment = await harness.Db.Deployments.SingleAsync();
        deployment.PreflightOverride = true;
        await harness.Db.SaveChangesAsync();
        harness.Db.ChangeTracker.Clear();

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        LastBuildConfigBeforeDeploy(coolify);
        var lines = await harness.LogLinesAsync();
        Assert.DoesNotContain(lines, line => line.StartsWith(BlockedPrefix, StringComparison.Ordinal));
        var overridden = Assert.Single(lines, line => line.StartsWith("Deploying anyway:", StringComparison.Ordinal));
        Assert.Contains("you chose", overridden, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(DeploymentStatuses.Success, (await TargetAsync(harness)).Status);
    }

    [Fact]
    public async Task AFindingThatIsNotCertain_WarnsAndStillDeploys()
    {
        // A migration with no .Designer.cs is skipped silently by EF Core: worth saying, not certain to fail.
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await DotnetHarnessAsync(coolify, Repo(f => f.Path("api/Migrations/20240101120000_InitialCreate.cs")));

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        LastBuildConfigBeforeDeploy(coolify);
        var lines = await harness.LogLinesAsync();
        Assert.Single(lines, line => line.StartsWith("Migration check: EF Core will not find", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, line => line.StartsWith(BlockedPrefix, StringComparison.Ordinal));
        Assert.Equal(DeploymentStatuses.Success, (await TargetAsync(harness)).Status);
    }

    [Fact]
    public async Task AChainThatCouldNotBeListed_IsNotBlocked_EvenWhereItCouldHaveHeldDuplicates()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await DotnetHarnessAsync(coolify, DuplicateMigrationIds(truncated: true));

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        LastBuildConfigBeforeDeploy(coolify);
        var lines = await harness.LogLinesAsync();
        Assert.Single(lines, line => line.StartsWith("Migration check could not check", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, line => line.StartsWith(BlockedPrefix, StringComparison.Ordinal));
    }

    // ---- helpers ------------------------------------------------------------------------------------

    private static RepositorySnapshot DuplicateMigrationIds(bool truncated = false) => Repo(f =>
    {
        f.Path("api/Migrations/20240101120000_InitialCreate.cs")
            .Path("api/Migrations/20240101120000_InitialCreate.Designer.cs")
            .Path("api/Migrations/20240101120000_Seed.cs")
            .Path("api/Migrations/20240101120000_Seed.Designer.cs")
            .Path("api/Migrations/AppDbContextModelSnapshot.cs");
        if (truncated)
            f.Truncated("api/Migrations");
    });

    /// <summary>A .NET web project at <c>api/</c> with DeployAt's own Dockerfile beside it.</summary>
    private static RepositorySnapshot Repo(Action<DeployAI.Tests.Detection.SnapshotFixture> migrations)
    {
        var fixture = DeployAI.Tests.Detection.SnapshotFixture.Repo("tester/demo")
            .At("abc123")
            .File("api/Api.csproj", DeployAI.Tests.Detection.DotnetWorkspaceMapperTests.Web())
            .File("api/Dockerfile", GeneratedDockerfile.WithMarker("FROM mcr.microsoft.com/dotnet/aspnet:8.0\n"));
        migrations(fixture);
        return fixture.Build();
    }

    private static async Task<Harness> DotnetHarnessAsync(FakeCoolify coolify, RepositorySnapshot snapshot)
    {
        var harness = await Harness.CreateAsync(coolify, DotnetServer);
        var result = new DetectionPipeline().Detect(snapshot, []);
        var unit = Assert.Single(result.Deployables, d => d.AppRoot == "api");
        harness.Detection
            .Setup(d => d.DetectForTargetAsync(It.IsAny<Project>(), It.IsAny<DeployTarget>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TargetDetection(snapshot, result, unit, null, false));
        harness.Dockerfiles
            .Setup(p => p.EnsureDockerfileForUnitAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<DeployableUnit>(), It.IsAny<RepositorySnapshot>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>(), It.IsAny<string?>(), It.IsAny<IReadOnlyCollection<string>?>(), It.IsAny<IReadOnlyList<DockerfileProcessStages.ProcessStage>?>()))
            .ReturnsAsync(new DeployAI.Api.Services.ServerDockerfileResult("api", "/Dockerfile", 8080, DeployAI.Api.Services.DockerfileProvisionOutcome.Unchanged));
        return harness;
    }

    private static async Task<DeploymentTarget> TargetAsync(Harness harness)
    {
        harness.Db.ChangeTracker.Clear();
        return await harness.Db.DeploymentTargets.AsNoTracking().SingleAsync(t => t.Id == harness.DeploymentTargetId);
    }
}
