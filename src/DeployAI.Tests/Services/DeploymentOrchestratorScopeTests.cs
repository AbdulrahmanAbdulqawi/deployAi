using DeployAI.Api.Services;
using DeployAI.Api.Services.AppModel;
using DeployAI.Api.Services.Releases;
using DeployAI.Core.Deployments;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Core.Security;
using DeployAI.Infrastructure.Email;
using DeployAI.Infrastructure.GitHub;
using DeployAI.Infrastructure.Options;
using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Moq;

namespace DeployAI.Tests.Services;

/// <summary>
/// Plan item 3.46 at the orchestrator: a scoped trigger runs only the targets the push affected, gives
/// every other one a <c>skipped</c> row with its reason, and a skipped target never turns a deployment
/// partial.
/// </summary>
public class DeploymentOrchestratorScopeTests
{
    [Fact]
    public async Task AScopedTrigger_EnqueuesOnlyScopedTargets_AndWritesSkippedRowsWithTheirReason()
    {
        await using var fixture = await Fixture.CreateAsync();
        var scope = new DeployScope(
            [fixture.WebsiteTargetId],
            new Dictionary<Guid, string> { [fixture.ServerTargetId] = "nothing under api/ changed" },
            []);

        var result = await fixture.Orchestrator.TriggerAsync(
            fixture.ProjectId, fixture.UserId, "main", scope, DeploymentTriggeredBy.Webhook, CancellationToken.None);

        var rows = await fixture.Db.DeploymentTargets.Where(t => t.DeploymentId == result.DeploymentId).ToListAsync();
        var website = rows.Single(r => r.DeployTargetId == fixture.WebsiteTargetId);
        var server = rows.Single(r => r.DeployTargetId == fixture.ServerTargetId);
        Assert.Equal([website.Id], fixture.Enqueued);
        Assert.Equal(DeploymentStatuses.Pending, website.Status);
        Assert.Equal(DeploymentStatuses.Skipped, server.Status);
        Assert.NotNull(server.CompletedAt);
        var serverLog = await fixture.Db.DeploymentLogs.Where(l => l.DeploymentTargetId == server.Id).Select(l => l.Line).ToListAsync();
        Assert.Equal(["Skipped: nothing under api/ changed"], serverLog);
    }

    [Fact]
    public async Task AnAllScope_DeploysEveryTarget_AndOpensTheFirstLogWithItsNote()
    {
        await using var fixture = await Fixture.CreateAsync();

        var result = await fixture.Orchestrator.TriggerAsync(
            fixture.ProjectId, fixture.UserId, "main", DeployScope.All("GitHub did not list the changed files."),
            DeploymentTriggeredBy.Webhook, CancellationToken.None);

        Assert.Equal(2, fixture.Enqueued.Count);
        var lines = await fixture.Db.DeploymentLogs.Select(l => l.Line).ToListAsync();
        Assert.Contains("GitHub did not list the changed files.", lines);
        Assert.DoesNotContain(await fixture.Db.DeploymentTargets.Where(t => t.DeploymentId == result.DeploymentId).ToListAsync(),
            t => t.Status == DeploymentStatuses.Skipped);
    }

    // Plan item 5.3: a push that waits for its checks becomes a pending deployment that runs nothing
    // until the checks gate says so; the first log says what it is waiting for.
    [Fact]
    public async Task AScopeThatWaitsForChecks_StartsNoDeploy_AndSchedulesTheChecksGate()
    {
        await using var fixture = await Fixture.CreateAsync();
        var scope = DeployScope.All("note") with { WaitForChecks = true };

        var result = await fixture.Orchestrator.TriggerAsync(
            fixture.ProjectId, fixture.UserId, "main", scope, DeploymentTriggeredBy.Webhook, CancellationToken.None);

        Assert.DoesNotContain(fixture.Created, c => c.Job.Type == typeof(DeploymentJobRunner));
        var gate = Assert.Single(fixture.Created, c => c.Job.Type == typeof(CommitChecksGateJob));
        Assert.Equal(result.DeploymentId, (Guid)gate.Job.Args[0]);
        Assert.Equal(0, (int)gate.Job.Args[1]);
        Assert.IsType<ScheduledState>(gate.State);
        var deployment = await fixture.Db.Deployments.Include(d => d.Targets).SingleAsync(d => d.Id == result.DeploymentId);
        Assert.Equal(DeploymentStatuses.Pending, deployment.Status);
        Assert.All(deployment.Targets, t => Assert.Equal(DeploymentStatuses.Pending, t.Status));
        Assert.Contains("Waiting for your GitHub checks on abc123 to finish before deploying.",
            await fixture.Db.DeploymentLogs.Select(l => l.Line).ToListAsync());
    }

    [Fact]
    public async Task ADeployFromTheUI_IsNeverHeldForChecks_EvenWhenTheProjectWaitsForThem()
    {
        await using var fixture = await Fixture.CreateAsync();
        var project = await fixture.Db.Projects.SingleAsync(p => p.Id == fixture.ProjectId);
        project.WaitForChecksBeforeDeploy = true;
        await fixture.Db.SaveChangesAsync();

        await fixture.Orchestrator.TriggerAsync(fixture.ProjectId, fixture.UserId, "main", CancellationToken.None);

        Assert.Equal(2, fixture.Enqueued.Count);
        Assert.DoesNotContain(fixture.Created, c => c.Job.Type == typeof(CommitChecksGateJob));
    }

    [Fact]
    public async Task RecordSkipped_WritesACompletedSkippedDeployment_WithOneReasonPerTarget_AndNoJobs()
    {
        await using var fixture = await Fixture.CreateAsync();
        var reasons = new Dictionary<Guid, string>
        {
            [fixture.ServerTargetId] = "nothing under api/ changed",
            [fixture.WebsiteTargetId] = "nothing under client/ changed"
        };

        var deploymentId = await fixture.Orchestrator.RecordSkippedAsync(fixture.ProjectId, "main", "after-sha", reasons, CancellationToken.None);

        var deployment = await fixture.Db.Deployments.Include(d => d.Targets).SingleAsync(d => d.Id == deploymentId);
        Assert.Equal(DeploymentStatuses.Skipped, deployment.Status);
        Assert.Equal(DeploymentTriggeredByValues.Webhook, deployment.TriggeredBy);
        Assert.Equal("after-sha", deployment.GitCommitSha);
        Assert.NotNull(deployment.CompletedAt);
        Assert.Equal(2, deployment.Targets.Count);
        Assert.All(deployment.Targets, t => Assert.Equal(DeploymentStatuses.Skipped, t.Status));
        var serverRow = deployment.Targets.Single(t => t.DeployTargetId == fixture.ServerTargetId);
        Assert.Equal(["Skipped: nothing under api/ changed"],
            await fixture.Db.DeploymentLogs.Where(l => l.DeploymentTargetId == serverRow.Id).Select(l => l.Line).ToListAsync());
        Assert.Empty(fixture.Enqueued);
        fixture.Readiness.Verify(r => r.ScanProjectAsync(It.IsAny<Guid>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // Plan item 4.4: every row is a service release from the moment it is made. A row that will run
    // starts queued; a skipped one says so as its stage and keeps the same reason its log line gives.
    [Fact]
    public async Task AScopedTrigger_StartsRunningRowsQueued_AndSkippedRowsSkippedWithTheirReason()
    {
        await using var fixture = await Fixture.CreateAsync();
        var scope = new DeployScope(
            [fixture.WebsiteTargetId],
            new Dictionary<Guid, string> { [fixture.ServerTargetId] = "nothing under api/ changed" },
            []);

        var result = await fixture.Orchestrator.TriggerAsync(
            fixture.ProjectId, fixture.UserId, "main", scope, DeploymentTriggeredBy.Webhook, CancellationToken.None);

        var rows = await fixture.Db.DeploymentTargets.Where(t => t.DeploymentId == result.DeploymentId).ToListAsync();
        var website = rows.Single(r => r.DeployTargetId == fixture.WebsiteTargetId);
        var server = rows.Single(r => r.DeployTargetId == fixture.ServerTargetId);
        Assert.Equal(ServiceReleaseStageValues.Queued, website.Stage);
        Assert.Null(website.SkipReason);
        Assert.Equal(ServiceReleaseStageValues.Skipped, server.Stage);
        Assert.Equal("nothing under api/ changed", server.SkipReason);
    }

    [Fact]
    public async Task RecordSkipped_GivesEveryRowTheSkippedStage_AndItsReason()
    {
        await using var fixture = await Fixture.CreateAsync();
        var reasons = new Dictionary<Guid, string> { [fixture.ServerTargetId] = "nothing under api/ changed" };

        var deploymentId = await fixture.Orchestrator.RecordSkippedAsync(fixture.ProjectId, "main", "after-sha", reasons, CancellationToken.None);

        var rows = await fixture.Db.DeploymentTargets.Where(t => t.DeploymentId == deploymentId).ToListAsync();
        Assert.All(rows, r => Assert.Equal(ServiceReleaseStageValues.Skipped, r.Stage));
        Assert.Equal("nothing under api/ changed", rows.Single(r => r.DeployTargetId == fixture.ServerTargetId).SkipReason);
        Assert.Equal("nothing it builds from changed", rows.Single(r => r.DeployTargetId == fixture.WebsiteTargetId).SkipReason);
    }

    [Theory]
    [InlineData(new[] { "success", "skipped" }, "success")]
    [InlineData(new[] { "failed", "skipped" }, "failed")]
    [InlineData(new[] { "success", "failed", "skipped" }, "partial")]
    [InlineData(new[] { "cancelled", "skipped" }, "cancelled")]
    [InlineData(new[] { "in_progress", "skipped" }, null)]
    public void Finalize_IgnoresSkippedTargets(string[] statuses, string? expected)
    {
        Assert.Equal(expected, DeploymentJobRunner.RollUpStatus(statuses));
    }

    /// <summary>
    /// Plan item 4.30 (owner decision D-C): a target waiting on the user (a worker's stage pull request) is
    /// neither a success nor a failure, so it never makes a deployment partial. Only when nothing else ran
    /// does the deployment itself wait for the user.
    /// </summary>
    [Theory]
    [InlineData(new[] { "success", "waiting_for_you" }, "success")]
    [InlineData(new[] { "success", "waiting_for_you", "skipped" }, "success")]
    [InlineData(new[] { "failed", "waiting_for_you" }, "failed")]
    [InlineData(new[] { "success", "failed", "waiting_for_you" }, "partial")]
    [InlineData(new[] { "waiting_for_you" }, "waiting_for_you")]
    [InlineData(new[] { "waiting_for_you", "skipped" }, "waiting_for_you")]
    [InlineData(new[] { "in_progress", "waiting_for_you" }, null)]
    public void Finalize_ATargetWaitingForYouIsNeitherSuccessNorFailure(string[] statuses, string? expected)
    {
        Assert.Equal(expected, DeploymentJobRunner.RollUpStatus(statuses));
    }

    /// <summary>
    /// A release that only needs settings is not a failure, but it is not live either: with nothing failed
    /// the deployment needs settings; beside a real failure it is one more thing that did not go live.
    /// </summary>
    [Theory]
    [InlineData(new[] { "needs_settings" }, "needs_settings")]
    [InlineData(new[] { "success", "needs_settings" }, "needs_settings")]
    [InlineData(new[] { "needs_settings", "skipped" }, "needs_settings")]
    [InlineData(new[] { "needs_settings", "waiting_for_you" }, "needs_settings")]
    [InlineData(new[] { "failed", "needs_settings" }, "failed")]
    [InlineData(new[] { "success", "failed", "needs_settings" }, "partial")]
    [InlineData(new[] { "in_progress", "needs_settings" }, null)]
    public void Finalize_ATargetThatNeedsSettingsIsNotAFailure(string[] statuses, string? expected)
    {
        Assert.Equal(expected, DeploymentJobRunner.RollUpStatus(statuses));
    }

    [Theory]
    [InlineData(DeploymentStatuses.Skipped)]
    [InlineData(DeploymentStatuses.WaitingForYou)]
    [InlineData(DeploymentStatuses.NeedsSettings)]
    public async Task ADeploymentThatIsNotAFailure_NeverSendsTheFailureEmail(string status)
    {
        await using var fixture = await Fixture.CreateAsync();
        var deploymentId = Guid.NewGuid();
        fixture.Db.Deployments.Add(new Deployment
        {
            Id = deploymentId, ProjectId = fixture.ProjectId, Branch = "main", Status = status,
            CreatedAt = DateTimeOffset.UtcNow
        });
        await fixture.Db.SaveChangesAsync();
        var email = new Mock<IEmailSender>();
        var notifications = new DeploymentNotificationService(fixture.Db, email.Object, Options.Create(new AppOptions { FrontendUrl = "https://app" }));

        await notifications.NotifyDeploymentCompletedAsync(deploymentId, CancellationToken.None);

        email.Verify(e => e.SendAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private Fixture(DeployAIDbContext db) => Db = db;

        public DeployAIDbContext Db { get; }
        public DeploymentOrchestrator Orchestrator { get; private set; } = null!;
        public Mock<IDeploymentReadinessService> Readiness { get; } = new();
        public List<Guid> Enqueued { get; } = [];
        public List<(Job Job, IState State)> Created { get; } = [];
        public Guid UserId { get; } = Guid.NewGuid();
        public Guid ProjectId { get; } = Guid.NewGuid();
        public Guid ServerTargetId { get; } = Guid.NewGuid();
        public Guid WebsiteTargetId { get; } = Guid.NewGuid();

        public static async Task<Fixture> CreateAsync()
        {
            var options = new DbContextOptionsBuilder<DeployAIDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .Options;
            var fixture = new Fixture(new DeployAIDbContext(options));
            var now = DateTimeOffset.UtcNow;
            fixture.Db.Users.Add(new User { Id = fixture.UserId, GitHubId = 1, GitHubLogin = "tester", Email = "t@example.com", CreatedAt = now, UpdatedAt = now });
            fixture.Db.Projects.Add(new Project
            {
                Id = fixture.ProjectId, UserId = fixture.UserId, Name = "Demo", GitHubRepoFullName = "tester/demo", DefaultBranch = "main",
                CreatedAt = now, UpdatedAt = now,
                DeployTargets =
                [
                    new DeployTarget { Id = fixture.ServerTargetId, ProjectId = fixture.ProjectId, ProviderName = "coolify", CredentialId = Guid.NewGuid(), ProviderProjectId = "api", ConfigJson = """{"role":"server"}""", CreatedAt = now },
                    new DeployTarget { Id = fixture.WebsiteTargetId, ProjectId = fixture.ProjectId, ProviderName = "coolify", CredentialId = Guid.NewGuid(), ProviderProjectId = "web", ConfigJson = """{"role":"website"}""", CreatedAt = now },
                    new DeployTarget { Id = Guid.NewGuid(), ProjectId = fixture.ProjectId, ProviderName = "coolify", CredentialId = Guid.NewGuid(), ProviderProjectId = "db", ConfigJson = """{"role":"database"}""", CreatedAt = now }
                ]
            });
            await fixture.Db.SaveChangesAsync();

            fixture.Readiness
                .Setup(r => r.ScanProjectAsync(It.IsAny<Guid>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new DeploymentReadinessResult(true, "abc123", false, [], []));
            var jobs = new Mock<IBackgroundJobClient>();
            jobs.Setup(x => x.Create(It.IsAny<Job>(), It.IsAny<IState>()))
                .Callback<Job, IState>((job, state) =>
                {
                    fixture.Created.Add((job, state));
                    if (job.Type == typeof(DeploymentJobRunner))
                    {
                        fixture.Enqueued.Add((Guid)job.Args[0]);
                    }
                })
                .Returns("job-id");
            var encryption = new Mock<IEncryptionService>();
            encryption.Setup(e => e.Decrypt(It.IsAny<byte[]>())).Returns("token");
            var appModel = new Mock<IAppModelService>();
            appModel.Setup(a => a.EnsureAsync(It.IsAny<Project>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new AppModelSyncResult([], 0, []));

            fixture.Orchestrator = new DeploymentOrchestrator(
                fixture.Db, jobs.Object, fixture.Readiness.Object, new Mock<IGitHubService>().Object, encryption.Object,
                appModel.Object, DeploymentOrchestratorTests.NoReconcile());
            return fixture;
        }

        public ValueTask DisposeAsync() => Db.DisposeAsync();
    }
}
