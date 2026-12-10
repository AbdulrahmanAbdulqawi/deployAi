using DeployAI.Api.Services.AppModel;
using DeployAI.Core.AppSpec;
using DeployAI.Core.Deployments;
using DeployAI.Core.Providers;
using DeployAI.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Moq;
using Xunit;
using FakeCoolify = DeployAI.Tests.Services.DeploymentJobRunnerCommitPinTests.FakeCoolify;
using Harness = DeployAI.Tests.Services.DeploymentJobRunnerBuildConfigSyncTests.Harness;
using RailwayHarness = DeployAI.Tests.Services.DeploymentOrchestratorRailwayDockerTests.Harness;

namespace DeployAI.Tests.Services;

/// <summary>
/// Plan item 3.18: a cron job is scheduled on every Coolify deploy of the app that runs its code, after
/// the deploy reached its end whichever way it went — a failed deploy leaves the old container running,
/// and its tasks still have to match what is declared. The sync is advisory: it never changes a
/// target's status, and a sync that throws is one line in the deploy log.
/// </summary>
public class DeploymentJobRunnerCronSyncTests
{
    private const string Server = """{"role":"server","framework":"node","rootDirectory":"api"}""";

    private static void SyncAnswers(Harness harness, params string[] lines) =>
        harness.CronTasks
            .Setup(s => s.SyncAsync(It.IsAny<Project>(), It.IsAny<DeployTarget>(), It.IsAny<ProviderCredentials>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CronSyncResult(lines));

    private static void VerifySynced(Harness harness, Times times) =>
        harness.CronTasks.Verify(
            s => s.SyncAsync(It.IsAny<Project>(), It.IsAny<DeployTarget>(), It.IsAny<ProviderCredentials>(), It.IsAny<CancellationToken>()),
            times);

    internal static async Task AddCronAsync(
        DeployAI.Data.DeployAIDbContext db, string name, string? unitPath, bool confirmed = true,
        string command = "node jobs/nightly.js", string schedule = "0 3 * * *")
    {
        var projectId = (await db.Projects.SingleAsync()).Id;
        db.Services.Add(new Service
        {
            Id = Guid.NewGuid(),
            ProjectId = projectId,
            Name = name,
            Kind = ServiceKindValues.Cron,
            UnitPath = unitPath,
            StartCommand = command,
            CronSchedule = schedule,
            ConfirmedAt = confirmed ? DateTimeOffset.UtcNow : null,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
    }

    private static async Task<string> StatusAsync(Harness harness)
    {
        harness.Db.ChangeTracker.Clear();
        return (await harness.Db.DeploymentTargets.SingleAsync(t => t.Id == harness.DeploymentTargetId)).Status;
    }

    [Fact]
    public async Task ASuccessfulServerDeploySyncsItsCronJobsOnce_WithThatTarget_AndTheLinesReachTheLog()
    {
        await using var harness = await Harness.CreateAsync(new FakeCoolify(deploymentStatus: "finished"), Server, withService: true);
        await AddCronAsync(harness.Db, "nightly", null);
        SyncAnswers(harness, "Scheduled cron job 'nightly' (0 3 * * *)");

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        harness.CronTasks.Verify(
            s => s.SyncAsync(
                It.IsAny<Project>(),
                It.Is<DeployTarget>(t => t.ProviderProjectId == "app-uuid-1"),
                It.IsAny<ProviderCredentials>(),
                It.IsAny<CancellationToken>()),
            Times.Once);
        Assert.Contains("Scheduled cron job 'nightly' (0 3 * * *)", await harness.LogLinesAsync());
        Assert.Equal(DeploymentStatuses.Success, await StatusAsync(harness));
    }

    [Fact]
    public async Task AFailedDeployStillSyncs_TheOldContainerKeepsRunningTheTasks()
    {
        await using var harness = await Harness.CreateAsync(new FakeCoolify(deploymentStatus: "failed"), Server, withService: true);
        await AddCronAsync(harness.Db, "nightly", null);
        SyncAnswers(harness, "Cron job 'nightly' unchanged.");

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        VerifySynced(harness, Times.Once());
        Assert.Contains("Cron job 'nightly' unchanged.", await harness.LogLinesAsync());
        Assert.Equal(DeploymentStatuses.Failed, await StatusAsync(harness));
    }

    [Fact]
    public async Task AnAppWithNoCronJobsIsStillSynced_SoTasksDeployAtMadeEarlierAreRemoved()
    {
        await using var harness = await Harness.CreateAsync(new FakeCoolify(deploymentStatus: "finished"), Server, withService: true);

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        VerifySynced(harness, Times.Once());
    }

    [Fact]
    public async Task AWebsiteTargetIsNotSynced()
    {
        await using var harness = await Harness.CreateAsync(
            new FakeCoolify(deploymentStatus: "finished"),
            """{"role":"website","framework":"nextjs","rootDirectory":"web"}""",
            withService: true);
        await AddCronAsync(harness.Db, "nightly", null);

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        VerifySynced(harness, Times.Never());
    }

    [Fact]
    public async Task ARailwayServerIsNotSynced()
    {
        await using var harness = await RailwayHarness.CreateAsync(
            """{"role":"server","framework":"docker","rootDirectory":"apps/api","serviceDirectory":"apps/api"}""");
        await AddCronAsync(harness.Db, "nightly", null);

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        harness.CronTasks.Verify(
            s => s.SyncAsync(It.IsAny<Project>(), It.IsAny<DeployTarget>(), It.IsAny<ProviderCredentials>(), It.IsAny<CancellationToken>()),
            Times.Never);
        Assert.Contains("Cron job 'nightly' has no app to run in on Coolify.", await harness.LogLinesAsync());
    }

    [Fact]
    public async Task ASyncThatThrowsIsOneLogLine_AndTheStatusIsUnchanged()
    {
        await using var harness = await Harness.CreateAsync(new FakeCoolify(deploymentStatus: "finished"), Server, withService: true);
        await AddCronAsync(harness.Db, "nightly", null);
        harness.CronTasks
            .Setup(s => s.SyncAsync(It.IsAny<Project>(), It.IsAny<DeployTarget>(), It.IsAny<ProviderCredentials>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("token=secret"));

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        var lines = await harness.LogLinesAsync();
        var line = Assert.Single(lines, l => l.Contains("cron", StringComparison.OrdinalIgnoreCase));
        Assert.StartsWith("Could not schedule cron jobs", line, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", line, StringComparison.Ordinal);
        Assert.Equal(DeploymentStatuses.Success, await StatusAsync(harness));
    }

    [Fact]
    public async Task ASecondServerInTheSameUnitIsNotSynced_SoACronDoesNotRunTwice()
    {
        await using var harness = await Harness.CreateAsync(new FakeCoolify(deploymentStatus: "finished"), Server, withService: true);
        await AddCronAsync(harness.Db, "nightly", null);
        await AddOlderServerInTheRootUnitAsync(harness);

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        VerifySynced(harness, Times.Never());
    }

    [Fact]
    public async Task ACronWhoseUnitHasNoServer_IsNamedOnceOnTheFirstTargetOfTheRun()
    {
        await using var harness = await Harness.CreateAsync(new FakeCoolify(deploymentStatus: "finished"), Server, withService: true);
        await AddCronAsync(harness.Db, "cleanup", "jobs");
        await AddCronAsync(harness.Db, "draft", "jobs", confirmed: false);

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        var lines = await harness.LogLinesAsync();
        Assert.Single(lines, l => l == "Cron job 'cleanup' has no app to run in on Coolify.");
        Assert.DoesNotContain(lines, l => l.Contains("'draft'", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnEarlierTargetThePushSkipped_DoesNotSwallowTheOncePerRunCronLine()
    {
        // Plan 3.46: a skipped target has a row in the run but never runs. When it was the
        // earliest-configured target, the once-per-run line was owed to it and written by no one.
        await using var harness = await Harness.CreateAsync(new FakeCoolify(deploymentStatus: "finished"), Server, withService: true);
        await AddCronAsync(harness.Db, "cleanup", "jobs");
        await AddOlderServerInTheRootUnitAsync(harness);
        var run = await harness.Db.DeploymentTargets.AsNoTracking().SingleAsync(t => t.Id == harness.DeploymentTargetId);
        var older = (await harness.Db.DeployTargets.AsNoTracking().ToListAsync()).OrderBy(t => t.CreatedAt).First();
        harness.Db.DeploymentTargets.Add(new DeploymentTarget
        {
            Id = Guid.NewGuid(),
            DeploymentId = run.DeploymentId,
            DeployTargetId = older.Id,
            ProviderName = ProviderNameValues.Coolify,
            Status = DeploymentStatuses.Skipped
        });
        await harness.Db.SaveChangesAsync();
        harness.Db.ChangeTracker.Clear();

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        Assert.Single(await harness.LogLinesAsync(), l => l == "Cron job 'cleanup' has no app to run in on Coolify.");
    }

    [Fact]
    public async Task AWorkerIsNeverTheOwnerOfACron_SoItIsNotSyncedAgainstTheUnitsCrons()
    {
        await using var harness = await Harness.CreateAsync(
            new FakeCoolify(deploymentStatus: "finished"),
            """{"role":"worker","framework":"node","rootDirectory":"api"}""",
            withService: true);
        await AddCronAsync(harness.Db, "nightly", null);

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        // Only a server owns a unit's crons: a cron whose unit has just a worker is named, not scheduled
        // onto the worker, and the worker is left alone rather than synced against an empty set.
        VerifySynced(harness, Times.Never());
        Assert.Contains("Cron job 'nightly' has no app to run in on Coolify.", await harness.LogLinesAsync());
    }

    [Fact]
    public async Task AWorkerInAUnitWithoutCronsIsSyncedAgainstAnEmptySet()
    {
        await using var harness = await Harness.CreateAsync(
            new FakeCoolify(deploymentStatus: "finished"),
            """{"role":"worker","framework":"node","rootDirectory":"api"}""",
            withService: true);
        await AddCronAsync(harness.Db, "cleanup", "jobs");

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        VerifySynced(harness, Times.Once());
    }

    [Fact]
    public async Task AnAppWhoseServiceIsUnknownIsStillAskedToSync_SoTheLogSaysItCouldNotLook()
    {
        await using var harness = await Harness.CreateAsync(new FakeCoolify(deploymentStatus: "finished"), Server);
        await AddCronAsync(harness.Db, "nightly", null);
        SyncAnswers(harness, "Could not schedule cron jobs: DeployAt does not know which part of your repository this app runs.");

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        VerifySynced(harness, Times.Once());
        Assert.Contains(
            "Could not schedule cron jobs: DeployAt does not know which part of your repository this app runs.",
            await harness.LogLinesAsync());
    }

    [Fact]
    public async Task ACronsLinesComeAfterTheDeployLinesInTheSameSequence()
    {
        await using var harness = await Harness.CreateAsync(new FakeCoolify(deploymentStatus: "finished"), Server, withService: true);
        await AddCronAsync(harness.Db, "nightly", null);
        SyncAnswers(harness, "cron line one", "cron line two");

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        harness.Db.ChangeTracker.Clear();
        var logs = await harness.Db.DeploymentLogs.AsNoTracking()
            .Where(l => l.DeploymentTargetId == harness.DeploymentTargetId)
            .OrderBy(l => l.Sequence)
            .ToListAsync();
        var first = logs.FindIndex(l => l.Line == "cron line one");
        Assert.True(first >= 0);
        Assert.Equal("cron line two", logs[first + 1].Line);
        Assert.Equal(logs[first].Sequence + 1, logs[first + 1].Sequence);
        Assert.True(logs[first].Sequence > logs.Take(first).Max(l => l.Sequence));
    }

    private static async Task AddOlderServerInTheRootUnitAsync(Harness harness)
    {
        var db = harness.Db;
        var existing = await db.DeployTargets.AsNoTracking().SingleAsync();
        var serviceId = Guid.NewGuid();
        db.Services.Add(new Service
        {
            Id = serviceId,
            ProjectId = existing.ProjectId,
            Name = "api2",
            Kind = "web",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();
        db.DeployTargets.Add(new DeployTarget
        {
            Id = Guid.NewGuid(),
            ProjectId = existing.ProjectId,
            ProviderName = ProviderNameValues.Coolify,
            CredentialId = existing.CredentialId,
            ProviderProjectId = "app-uuid-0",
            ConfigJson = Server,
            ServiceId = serviceId,
            CreatedAt = existing.CreatedAt.AddMinutes(-5)
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
    }
}
