using DeployAI.Api.Services;
using DeployAI.Api.Services.AppModel;
using DeployAI.Core.AppSpec;
using DeployAI.Core.Deployments;
using DeployAI.Core.Providers;
using DeployAI.Core.Security;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.GitHub;
using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Data.Sqlite;
using Moq;
using Xunit;

namespace DeployAI.Tests.Services.AppModel;

/// <summary>
/// Plan item 3.16: every Coolify deploy reconciles the app's applications with its services. A worker the
/// user confirmed gets an application of its own, copied from the server on the same code, and a deploy
/// target so it is deployed in the same run; what was planned, refused or held back for consent is said
/// in the deploy log. Before this a confirmed Procfile worker was recorded and never run.
/// </summary>
public class AppReconcileServiceTests
{
    private const string ServerApp = "app-api";
    private const string WorkerApp = "app-worker";

    [Fact]
    public async Task AConfirmedWorkerGetsOneDeployTargetWithRoleWorker_AndTheServersPlacement()
    {
        await using var fixture = await Fixture.CreateAsync(workerConfirmed: true);

        var result = await fixture.ReconcileAsync();

        var create = Assert.Single(fixture.Applied.SelectMany(p => p.Actions).OfType<ReconcileAction.CreateApplication>());
        Assert.Equal(ServerApp, create.TemplateApplicationId);
        Assert.Equal("node worker.js", create.StartCommand);
        Assert.Equal(ServiceKind.Worker, create.Kind);
        // The target's own environment uuid is known, so no 'production' environment is listed or made.
        Assert.DoesNotContain(fixture.Applied.SelectMany(p => p.Actions), a => a is ReconcileAction.EnsureEnvironment);
        Assert.DoesNotContain(result.LogLines, l => l.Contains("environment", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(fixture.LiveReads.Single().Applications, a => a.Id == ServerApp && a.Placement == new KnownPlacement("proj-1", "env-1"));

        var worker = Assert.Single(await fixture.WorkerTargetsAsync());
        Assert.Equal(ProviderNameValues.Coolify, worker.ProviderName);
        Assert.Equal(WorkerApp, worker.ProviderProjectId);
        Assert.Equal(fixture.Server.CredentialId, worker.CredentialId);
        Assert.Equal("proj-1", worker.CoolifyProjectUuid);
        Assert.Equal("env-1", worker.CoolifyEnvironmentUuid);
        Assert.Equal("srv-1", worker.CoolifyServerUuid);
        Assert.Equal("dest-1", worker.CoolifyDestinationUuid);
        Assert.Equal(fixture.Server.EnvironmentId, worker.EnvironmentId);
        Assert.Equal(fixture.WorkerService.Id, worker.ServiceId);

        var config = DeployTargetConfig.Parse(worker.ConfigJson);
        Assert.Equal(DeploymentPartRoles.Worker, config.Role);
        Assert.Equal("node worker.js", config.StartCommand);
        Assert.Equal("api", config.RootDirectory);
        Assert.Null(config.CustomDomain);
        Assert.Null(config.DomainServiceName);
        Assert.Null(config.ManagedPort);
        Assert.True(config.IsDeployableTarget);

        Assert.Equal([worker.Id], result.CreatedTargetIds);
        // Worded as what happened: the worker exists by now, so the deploy log must not say DeployAt "would" make it.
        Assert.Contains(result.LogLines, l => l.Contains("Created 'worker' as a worker service", StringComparison.Ordinal));
        Assert.DoesNotContain(result.LogLines, l => l.Contains("Would create", StringComparison.Ordinal));

        // The next deploy reads the instance it made and creates nothing more.
        var second = await fixture.ReconcileAsync();
        Assert.Empty(second.CreatedTargetIds);
        Assert.Single(await fixture.WorkerTargetsAsync());
        Assert.DoesNotContain(fixture.Applied[^1].Actions, a => a is ReconcileAction.CreateApplication);
        Assert.Contains(fixture.Applied[^1].Actions, a => a is ReconcileAction.ApplyKindSettings { ApplicationId: WorkerApp, RemoveDomains: true });

        // ...and says nothing about a setting that already matched, instead of "Would keep ..." every deploy.
        Assert.Empty(second.LogLines);
    }

    [Fact]
    public async Task AWorkerWhoseApplicationIsGoneKeepsItsTargetAndTheSettingsTheUserChanged()
    {
        await using var fixture = await Fixture.CreateAsync(workerConfirmed: true, workerTarget: true);
        fixture.GoneApplications.Add(WorkerApp);
        await fixture.SetWorkerConfigAsync(new DeployTargetConfig
        {
            Role = DeploymentPartRoles.Worker, StartCommand = "node custom-worker.js", BuildCommand = "npm run build:worker"
        });
        fixture.CreatedApplicationId = "app-worker-2";

        var result = await fixture.ReconcileAsync();

        Assert.Empty(result.CreatedTargetIds);
        var worker = Assert.Single(await fixture.WorkerTargetsAsync());
        Assert.Equal("app-worker-2", worker.ProviderProjectId);
        var config = DeployTargetConfig.Parse(worker.ConfigJson);
        Assert.Equal("node custom-worker.js", config.StartCommand);
        Assert.Equal("npm run build:worker", config.BuildCommand);
        Assert.Equal(DeploymentPartRoles.Worker, config.Role);
    }

    [Fact]
    public async Task AnUnconfirmedWorkerGetsNoTarget_AndTheLogSaysToConfirmIt()
    {
        await using var fixture = await Fixture.CreateAsync(workerConfirmed: false);

        var result = await fixture.ReconcileAsync();

        Assert.Empty(await fixture.WorkerTargetsAsync());
        Assert.Empty(result.CreatedTargetIds);
        Assert.DoesNotContain(fixture.Applied.SelectMany(p => p.Actions), a => a is ReconcileAction.CreateApplication);
        Assert.Contains(result.LogLines, l => l.Contains("'worker' is declared but not confirmed", StringComparison.Ordinal));
    }

    /// <summary>
    /// Plan item 3.26: a worker confirmed in the wizard is stored with no command, which the app model
    /// sync fills from the repository. Where it could not (the repository was unreadable at the deploy),
    /// creating it would copy the server and run the server's own start command a second time.
    /// </summary>
    [Fact]
    public async Task AConfirmedDeclaredWorkerWithNoCommandYet_IsNotCreated_AndTheLogSaysWhy()
    {
        await using var fixture = await Fixture.CreateAsync(workerConfirmed: true);
        var worker = await fixture.Db.Services.SingleAsync(s => s.Id == fixture.WorkerService.Id);
        worker.StartCommand = null;
        await fixture.Db.SaveChangesAsync();

        var result = await fixture.ReconcileAsync();

        Assert.Empty(await fixture.WorkerTargetsAsync());
        Assert.DoesNotContain(fixture.Applied.SelectMany(p => p.Actions), a => a is ReconcileAction.CreateApplication);
        Assert.Contains(result.LogLines, l => l.Contains("'worker'", StringComparison.Ordinal) && l.Contains("no command", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ARefusedCreateFromADockerfileServerGivesALogLineAndNoTarget()
    {
        await using var fixture = await Fixture.CreateAsync(workerConfirmed: true);
        fixture.CreateRefusal = "Coolify runs a Dockerfile's own start command and has no way to give this worker a different one, so DeployAt did not create it.";

        var result = await fixture.ReconcileAsync();

        Assert.Empty(await fixture.WorkerTargetsAsync());
        Assert.Contains(result.LogLines, l => l.Contains("'worker'", StringComparison.Ordinal) && l.Contains(fixture.CreateRefusal, StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnOrphanedWorkerIsOfferedForRemovalBehindConsent_AndNothingIsDeleted()
    {
        await using var fixture = await Fixture.CreateAsync(workerConfirmed: true, workerTarget: true);

        var result = await fixture.ReconcileAsync(noLongerDeclared: ["worker"]);

        var delete = Assert.Single(fixture.Applied.SelectMany(p => p.Actions).OfType<ReconcileAction.DeleteApplication>());
        Assert.True(delete.RequiresConsent);
        Assert.Equal(WorkerApp, delete.ApplicationId);
        Assert.Contains(result.LogLines, l => l.Contains("Would remove 'worker'", StringComparison.Ordinal) && l.Contains("waiting for your go-ahead", StringComparison.Ordinal));
        Assert.Single(await fixture.WorkerTargetsAsync());
        Assert.DoesNotContain(fixture.Applied.SelectMany(p => p.Actions), a => a is ReconcileAction.CreateApplication);
    }

    /// <summary>
    /// Plan item 3.43 moved client-side SPAs from Web to Static. The reconcile only plans Web, Private and
    /// Worker services, so the wizard's website application must drop out of it untouched: never read as
    /// an orphan, never offered for removal.
    /// </summary>
    [Fact]
    public async Task AWizardMadeStaticWebsite_IsLeftUntouched_AndNeverOfferedForRemoval()
    {
        await using var fixture = await Fixture.CreateAsync(workerConfirmed: true, workerTarget: true);
        var now = DateTimeOffset.UtcNow;
        var web = new Service
        {
            Id = Guid.NewGuid(), ProjectId = fixture.ProjectId, Name = "web", Kind = ServiceKindValues.Static, UnitPath = "client",
            Origin = DeployAI.Data.Entities.Service.Origins.Target, ConfirmedAt = now, CreatedAt = now.AddSeconds(2), UpdatedAt = now
        };
        fixture.Db.Services.Add(web);
        fixture.Db.DeployTargets.Add(new DeployTarget
        {
            Id = Guid.NewGuid(), ProjectId = fixture.ProjectId, ProviderName = ProviderNameValues.Coolify,
            CredentialId = fixture.Server.CredentialId, ProviderProjectId = "app-web", ServiceId = web.Id,
            EnvironmentId = fixture.Server.EnvironmentId, CreatedAt = now.AddSeconds(2),
            CoolifyProjectUuid = "proj-1", CoolifyEnvironmentUuid = "env-1",
            ConfigJson = new DeployTargetConfig
            {
                Role = DeploymentPartRoles.Website, Framework = "angular", RootDirectory = "client", DetectionUnitPath = "client",
                OutputDirectory = "dist/browser"
            }.ToJson()
        });
        await fixture.Db.SaveChangesAsync();

        await fixture.ReconcileAsync(noLongerDeclared: ["web"]);

        var actions = fixture.Applied.SelectMany(p => p.Actions).ToList();
        Assert.DoesNotContain(actions.OfType<ReconcileAction.DeleteApplication>(), d => d.ApplicationId == "app-web");
        Assert.DoesNotContain(fixture.LiveReads.SelectMany(r => r.Applications), a => a.Id == "app-web");
        Assert.Empty(await fixture.RemovalsAsync());
        Assert.Contains(await fixture.Db.DeployTargets.AsNoTracking().ToListAsync(), t => t.ProviderProjectId == "app-web");
    }

    [Fact]
    public async Task AnApplyThatThrowsIsOneLine_AndTheDeployStillTriggers()
    {
        await using var fixture = await Fixture.CreateAsync(workerConfirmed: true);
        fixture.ApplyThrows = new HttpRequestException("connection refused by coolify-token-abc");

        var result = await fixture.ReconcileAsync();

        var line = Assert.Single(result.LogLines);
        Assert.Contains("HttpRequestException", line);
        Assert.DoesNotContain("coolify-token-abc", line);
        Assert.Empty(await fixture.WorkerTargetsAsync());

        var backgroundJobs = new Mock<IBackgroundJobClient>();
        backgroundJobs.Setup(x => x.Create(It.IsAny<Job>(), It.IsAny<IState>())).Returns("job-id");
        var readiness = new Mock<IDeploymentReadinessService>();
        readiness.Setup(r => r.ScanProjectAsync(It.IsAny<Guid>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeploymentReadinessResult(true, "abc123", false, [], []));
        var appModel = new Mock<IAppModelService>();
        appModel.Setup(a => a.EnsureAsync(It.IsAny<Project>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AppModelSyncResult([], 0, []));
        var encryption = new Mock<IEncryptionService>();
        encryption.Setup(e => e.Decrypt(It.IsAny<byte[]>())).Returns("token");
        fixture.Db.ChangeTracker.Clear();

        var trigger = await new DeploymentOrchestrator(
                fixture.Db, backgroundJobs.Object, readiness.Object, new Mock<IGitHubService>().Object,
                encryption.Object, appModel.Object, fixture.Service)
            .TriggerAsync(fixture.ProjectId, fixture.UserId, "main", CancellationToken.None);

        Assert.Equal(DeploymentStatuses.Pending, trigger.Status);
        var logs = await fixture.Db.DeploymentLogs.ToListAsync();
        Assert.Single(logs, l => l.Line.Contains("HttpRequestException", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AProjectWithNothingOnCoolifyCallsNoProviderAndSaysNothing()
    {
        await using var fixture = await Fixture.CreateAsync(workerConfirmed: true, provider: ProviderNameValues.Railway);

        var result = await fixture.ReconcileAsync();

        Assert.Empty(result.LogLines);
        Assert.Empty(fixture.LiveReads);
        Assert.Empty(fixture.Applied);
        fixture.Providers.Verify(p => p.GetProvider(It.IsAny<string>()), Times.Never);
    }

    // ---- Plan item 3.23: removals are recorded for consent, and only the approved ones are applied ----

    [Fact]
    public async Task AnAppliedCreateIsWordedAsDone_NotAsAPlan()
    {
        await using var fixture = await Fixture.CreateAsync(workerConfirmed: true);

        var result = await fixture.ReconcileAsync();

        var line = Assert.Single(result.LogLines, l => l.Contains("'worker' as a worker service", StringComparison.Ordinal));
        Assert.False(line.StartsWith("Would", StringComparison.Ordinal), line);
        Assert.StartsWith("Created 'worker'", line, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnOrphanedWorkerIsProposedOnce_AndTheApplyStillWaitsForConsent()
    {
        await using var fixture = await Fixture.CreateAsync(workerConfirmed: true, workerTarget: true);

        var result = await fixture.ReconcileAsync(noLongerDeclared: ["worker"]);
        await fixture.ReconcileAsync(noLongerDeclared: ["worker"]);

        var row = Assert.Single(await fixture.RemovalsAsync());
        Assert.Equal(RemovalKindValues.Application, row.Kind);
        Assert.Equal(RemovalStatusValues.Proposed, row.Status);
        Assert.Equal(WorkerApp, row.Subject);
        Assert.Null(row.DeployTargetId);
        Assert.Equal(fixture.WorkerService.Id, row.ServiceId);
        Assert.Contains("'worker' is no longer declared in your repository", row.Reason, StringComparison.Ordinal);
        Assert.Contains("volumes are kept", row.Reason, StringComparison.Ordinal);

        Assert.NotEmpty(fixture.Applied.SelectMany(p => p.Actions).OfType<ReconcileAction.DeleteApplication>());
        Assert.Empty(fixture.DeletesSent);
        Assert.Contains(result.LogLines, l => l.Contains("Approve or dismiss it in Settings, Removals.", StringComparison.Ordinal));
        Assert.Single(await fixture.WorkerTargetsAsync());
    }

    [Fact]
    public async Task AnApprovedRemovalIsAppliedOnTheNextDeploy_AndItsTargetAndServiceAreGone()
    {
        await using var fixture = await Fixture.CreateAsync(workerConfirmed: true, workerTarget: true);
        await fixture.ReconcileAsync(noLongerDeclared: ["worker"]);
        await fixture.ApproveAsync(Assert.Single(await fixture.RemovalsAsync()).Id);

        var result = await fixture.ReconcileAsync(noLongerDeclared: ["worker"]);

        var delete = Assert.Single(fixture.DeletesSent);
        Assert.Equal(WorkerApp, delete.ApplicationId);
        var row = Assert.Single(await fixture.RemovalsAsync());
        Assert.Equal(RemovalStatusValues.Applied, row.Status);
        Assert.NotNull(row.Outcome);
        Assert.Empty(await fixture.WorkerTargetsAsync());
        Assert.False(await fixture.Db.Services.AnyAsync(s => s.Id == fixture.WorkerService.Id));
        Assert.True(await fixture.Db.DeployTargets.AnyAsync(t => t.Id == fixture.Server.Id));
        Assert.Contains(result.LogLines, l => l.StartsWith("Removed 'worker'", StringComparison.Ordinal));
    }

    /// <summary>
    /// Owner decision D-G (plan 4.10): removing an app keeps its deploy history. The removal used to
    /// delete the target, and the database cascade took its runs and their logs with it, so an app
    /// the user approved removing vanished from Activity as if it had never been deployed. Run on
    /// SQLite so the cascade is the database's, not the change tracker's.
    /// </summary>
    [Fact]
    public async Task AnApprovedRemoval_KeepsTheTargetRowMarkedRemoved_AndItsRunsAndLogs()
    {
        await using var fixture = await Fixture.CreateAsync(workerConfirmed: true, workerTarget: true, sqlite: true);
        var (workerTargetId, runId) = await fixture.SeedWorkerRunAsync();
        await fixture.ReconcileAsync(noLongerDeclared: ["worker"]);
        await fixture.ApproveAsync(Assert.Single(await fixture.RemovalsAsync()).Id);

        await fixture.ReconcileAsync(noLongerDeclared: ["worker"]);

        Assert.Single(fixture.DeletesSent);
        fixture.Db.ChangeTracker.Clear();
        var kept = await fixture.Db.DeployTargets.IgnoreQueryFilters().SingleOrDefaultAsync(t => t.Id == workerTargetId);
        Assert.NotNull(kept);
        Assert.NotNull(fixture.Db.Entry(kept!).Property<DateTimeOffset?>("RemovedAt").CurrentValue);
        Assert.Null(kept!.ServiceId);
        Assert.True(await fixture.Db.DeploymentTargets.AnyAsync(t => t.Id == runId && t.DeployTargetId == workerTargetId));
        Assert.Equal(2, await fixture.Db.DeploymentLogs.CountAsync(l => l.DeploymentTargetId == runId));
        Assert.Empty(await fixture.WorkerTargetsAsync());
        Assert.False(await fixture.Db.Services.AnyAsync(s => s.Id == fixture.WorkerService.Id));
    }

    [Fact]
    public async Task AnApprovedRemoval_TakesTheRemovedAppsDomainsWithIt()
    {
        // The old delete cascaded these away; a kept row must not leave them listed and probed hourly.
        await using var fixture = await Fixture.CreateAsync(workerConfirmed: true, workerTarget: true, sqlite: true);
        var worker = Assert.Single(await fixture.WorkerTargetsAsync());
        fixture.Db.ProjectDomains.Add(new ProjectDomain
        {
            Id = Guid.NewGuid(), ProjectId = worker.ProjectId, DeployTargetId = worker.Id, Hostname = "worker.example.com",
            DisplayHostname = "worker.example.com", Status = DomainStatus.Active,
            CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
        });
        await fixture.Db.SaveChangesAsync();
        await fixture.ReconcileAsync(noLongerDeclared: ["worker"]);
        await fixture.ApproveAsync(Assert.Single(await fixture.RemovalsAsync()).Id);

        await fixture.ReconcileAsync(noLongerDeclared: ["worker"]);

        fixture.Db.ChangeTracker.Clear();
        Assert.True(await fixture.Db.DeployTargets.IgnoreQueryFilters().AnyAsync(t => t.Id == worker.Id));
        Assert.False(await fixture.Db.ProjectDomains.AnyAsync(d => d.DeployTargetId == worker.Id));
    }

    [Fact]
    public async Task AnApprovedRemovalCoolifyReportsAlreadyGone_IsRecordedAppliedAndForgotten()
    {
        await using var fixture = await Fixture.CreateAsync(workerConfirmed: true, workerTarget: true);
        await fixture.ReconcileAsync(noLongerDeclared: ["worker"]);
        await fixture.ApproveAsync(Assert.Single(await fixture.RemovalsAsync()).Id);
        fixture.DeleteStatus = ReconcileActionStatus.Unchanged;
        fixture.DeleteReason = "it was already gone from Coolify";

        var result = await fixture.ReconcileAsync(noLongerDeclared: ["worker"]);

        Assert.Equal(RemovalStatusValues.Applied, Assert.Single(await fixture.RemovalsAsync()).Status);
        Assert.Empty(await fixture.WorkerTargetsAsync());
        Assert.DoesNotContain(result.LogLines, l => l.StartsWith("Would", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnApprovedRemovalThatFails_IsRecordedFailed_AndTheTargetIsKept()
    {
        await using var fixture = await Fixture.CreateAsync(workerConfirmed: true, workerTarget: true);
        await fixture.ReconcileAsync(noLongerDeclared: ["worker"]);
        await fixture.ApproveAsync(Assert.Single(await fixture.RemovalsAsync()).Id);
        fixture.DeleteStatus = ReconcileActionStatus.Failed;
        fixture.DeleteReason = "Coolify said 500";

        var result = await fixture.ReconcileAsync(noLongerDeclared: ["worker"]);

        Assert.Single(fixture.DeletesSent);
        var row = Assert.Single(await fixture.RemovalsAsync());
        Assert.Equal(RemovalStatusValues.Failed, row.Status);
        Assert.Contains("Coolify said 500", row.Outcome);
        Assert.Single(await fixture.WorkerTargetsAsync());
        Assert.True(await fixture.Db.Services.AnyAsync(s => s.Id == fixture.WorkerService.Id));
        Assert.Contains(result.LogLines, l => l.Contains("could not be removed", StringComparison.Ordinal) && l.Contains("Coolify said 500", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AWorkerDeclaredAgain_WithdrawsItsApproval_AndNothingIsDeleted()
    {
        await using var fixture = await Fixture.CreateAsync(workerConfirmed: true, workerTarget: true);
        await fixture.ReconcileAsync(noLongerDeclared: ["worker"]);
        await fixture.ApproveAsync(Assert.Single(await fixture.RemovalsAsync()).Id);

        await fixture.ReconcileAsync(noLongerDeclared: []);

        Assert.Equal(RemovalStatusValues.Withdrawn, Assert.Single(await fixture.RemovalsAsync()).Status);
        Assert.Empty(fixture.DeletesSent);
        Assert.Single(await fixture.WorkerTargetsAsync());
    }

    [Fact]
    public async Task ADismissedRemoval_IsNeverSent()
    {
        await using var fixture = await Fixture.CreateAsync(workerConfirmed: true, workerTarget: true);
        await fixture.ReconcileAsync(noLongerDeclared: ["worker"]);
        await fixture.DismissAsync(Assert.Single(await fixture.RemovalsAsync()).Id);

        var result = await fixture.ReconcileAsync(noLongerDeclared: ["worker"]);

        Assert.Equal(RemovalStatusValues.Dismissed, Assert.Single(await fixture.RemovalsAsync()).Status);
        Assert.Empty(fixture.DeletesSent);
        Assert.Single(await fixture.WorkerTargetsAsync());
        Assert.Contains(result.LogLines, l => l.Contains("you chose to keep it", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AGroupWhoseLiveReadThrows_LeavesTheApprovalUntouched()
    {
        await using var fixture = await Fixture.CreateAsync(workerConfirmed: true, workerTarget: true);
        var synced = await fixture.Consent.SyncAsync(fixture.ProjectId, RemovalKind.Application, null,
            [new RemovalCandidate(RemovalKind.Application, null, fixture.WorkerService.Id, WorkerApp, "no longer declared")], CancellationToken.None);
        await fixture.ApproveAsync(synced[WorkerApp].Id);
        fixture.LiveReadThrows = new HttpRequestException("coolify unreachable");

        var result = await fixture.ReconcileAsync(noLongerDeclared: []);

        Assert.Equal(RemovalStatusValues.Approved, Assert.Single(await fixture.RemovalsAsync()).Status);
        Assert.Empty(fixture.DeletesSent);
        Assert.Contains(result.LogLines, l => l.Contains("HttpRequestException", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ARunThatCouldNotReadTheDeclarations_LeavesTheApprovalUntouched()
    {
        await using var fixture = await Fixture.CreateAsync(workerConfirmed: true, workerTarget: true);
        await fixture.ReconcileAsync(noLongerDeclared: ["worker"]);
        await fixture.ApproveAsync(Assert.Single(await fixture.RemovalsAsync()).Id);

        // A partial read reports nothing as no longer declared: that is "could not look", not "declared again".
        await fixture.ReconcileAsync(noLongerDeclared: [], declarationsRead: false);

        Assert.Equal(RemovalStatusValues.Approved, Assert.Single(await fixture.RemovalsAsync()).Status);
        Assert.Empty(fixture.DeletesSent);
    }


    [Fact]
    public void WebsiteServerPairingIgnoresAWorkerTarget()
    {
        DeploymentTarget Run(string role) => new()
        {
            Id = Guid.NewGuid(),
            ProviderName = ProviderNameValues.Coolify,
            DeployTarget = new DeployTarget { Id = Guid.NewGuid(), ProviderName = ProviderNameValues.Coolify, ConfigJson = $$"""{"role":"{{role}}"}""" }
        };
        var worker = Run(DeploymentPartRoles.Worker);
        var website = Run(DeploymentPartRoles.Website);
        var server = Run(DeploymentPartRoles.Server);

        var pair = Assert.Single(DeploymentTargetResolution.ResolveProviderPairs([worker, website, server]));
        Assert.Same(website, pair.Website);
        Assert.Same(server, pair.Server);
        Assert.Same(server, DeploymentTargetResolution.FindServerTarget([worker, server]));
        Assert.Null(DeploymentTargetResolution.FindWebsiteTarget([worker]));
        Assert.Null(DeploymentTargetResolution.FindServerTarget([worker]));
    }

    internal sealed class Fixture : IAsyncDisposable
    {
        private Fixture(DeployAIDbContext db) => Db = db;

        public DeployAIDbContext Db { get; }
        public Guid UserId { get; } = Guid.NewGuid();
        public Guid ProjectId { get; } = Guid.NewGuid();
        public DeployTarget Server { get; private set; } = null!;
        public Service WorkerService { get; private set; } = null!;
        public AppReconcileService Service { get; private set; } = null!;
        public Mock<IProviderFactory> Providers { get; } = new();
        public List<LiveStateRequest> LiveReads { get; } = [];
        public List<ReconcilePlan> Applied { get; } = [];
        public string? CreateRefusal { get; set; }
        public HashSet<string> GoneApplications { get; } = [];
        public string CreatedApplicationId { get; set; } = WorkerApp;
        public Exception? ApplyThrows { get; set; }
        public Exception? LiveReadThrows { get; set; }
        public ReconcileActionStatus DeleteStatus { get; set; } = ReconcileActionStatus.Applied;
        public string? DeleteReason { get; set; }
        public RemovalConsentService Consent { get; private set; } = null!;

        public async Task<List<RemovalProposal>> RemovalsAsync()
        {
            Db.ChangeTracker.Clear();
            return await Db.RemovalProposals.AsNoTracking().Where(r => r.ProjectId == ProjectId).ToListAsync();
        }

        public async Task ApproveAsync(Guid removalId)
        {
            Db.ChangeTracker.Clear();
            var decided = await Consent.ApproveAsync(ProjectId, removalId, UserId, CancellationToken.None);
            Assert.Equal(RemovalDecisionOutcome.Decided, decided.Outcome);
        }

        public async Task DismissAsync(Guid removalId)
        {
            Db.ChangeTracker.Clear();
            var decided = await Consent.DismissAsync(ProjectId, removalId, UserId, CancellationToken.None);
            Assert.Equal(RemovalDecisionOutcome.Decided, decided.Outcome);
        }

        /// <summary>The deletes handed to the provider carrying the user's go-ahead: the only ones it may send.</summary>
        public IEnumerable<ReconcileAction.DeleteApplication> DeletesSent =>
            Applied.SelectMany(p => p.Actions).OfType<ReconcileAction.DeleteApplication>().Where(d => !d.RequiresConsent);

        public static async Task<Fixture> CreateAsync(
            bool workerConfirmed, bool workerTarget = false, string provider = ProviderNameValues.Coolify, bool sqlite = false)
        {
            // SQLite where a test needs the database's own cascades and foreign keys; InMemory has neither.
            SqliteConnection? connection = null;
            var options = new DbContextOptionsBuilder<DeployAIDbContext>();
            if (sqlite)
            {
                connection = new SqliteConnection("DataSource=:memory:");
                await connection.OpenAsync();
                options.UseSqlite(connection)
                    .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.CoreEventId.ManyServiceProvidersCreatedWarning));
            }
            else
            {
                options.UseInMemoryDatabase(Guid.NewGuid().ToString());
            }

            var db = new DeployAIDbContext(options.Options);
            if (sqlite)
            {
                await db.Database.EnsureCreatedAsync();
            }

            var fixture = new Fixture(db) { _connection = connection };
            await fixture.SeedAsync(workerConfirmed, workerTarget, provider);
            fixture.Service = fixture.Build();
            return fixture;
        }

        public async Task<AppReconcileResult> ReconcileAsync(IReadOnlyList<string>? noLongerDeclared = null, bool declarationsRead = true)
        {
            Db.ChangeTracker.Clear();
            var project = await Db.Projects.Include(p => p.DeployTargets).SingleAsync(p => p.Id == ProjectId);
            var result = await Service.ReconcileAsync(project,
                new AppModelSyncResult([], 0, [], noLongerDeclared) { DeclarationsRead = declarationsRead }, CancellationToken.None);
            await Db.SaveChangesAsync();
            return result;
        }

        /// <summary>One finished run of the worker target, with two log lines: the history a removal must keep.</summary>
        public async Task<(Guid WorkerTargetId, Guid RunId)> SeedWorkerRunAsync()
        {
            var worker = Assert.Single(await WorkerTargetsAsync());
            var now = DateTimeOffset.UtcNow;
            var run = new DeploymentTarget
            {
                Id = Guid.NewGuid(), DeployTargetId = worker.Id, ProviderName = worker.ProviderName,
                Status = DeploymentStatuses.Success, StartedAt = now, CompletedAt = now,
                Logs =
                [
                    new DeploymentLog { Sequence = 1, Line = "building", LoggedAt = now },
                    new DeploymentLog { Sequence = 2, Line = "done", LoggedAt = now }
                ]
            };
            Db.Deployments.Add(new Deployment
            {
                Id = Guid.NewGuid(), ProjectId = ProjectId, Branch = "main", Status = DeploymentStatuses.Success,
                CreatedAt = now, Targets = [run]
            });
            await Db.SaveChangesAsync();
            Db.ChangeTracker.Clear();
            return (worker.Id, run.Id);
        }

        public async Task SetWorkerConfigAsync(DeployTargetConfig config)
        {
            var target = await Db.DeployTargets.SingleAsync(t => t.ServiceId == WorkerService.Id);
            target.ConfigJson = config.ToJson();
            await Db.SaveChangesAsync();
        }

        public async Task<List<DeployTarget>> WorkerTargetsAsync()
        {
            Db.ChangeTracker.Clear();
            return (await Db.DeployTargets.AsNoTracking().Where(t => t.ProjectId == ProjectId).ToListAsync())
                .Where(t => DeployTargetConfig.Parse(t.ConfigJson).Role == DeploymentPartRoles.Worker)
                .ToList();
        }

        private async Task SeedAsync(bool workerConfirmed, bool workerTarget, string provider)
        {
            var now = DateTimeOffset.UtcNow;
            var credentialId = Guid.NewGuid();
            var environment = new DeployEnvironment
            {
                Id = Guid.NewGuid(), ProjectId = ProjectId, Name = "production", Kind = "production", State = "active", CreatedAt = now
            };
            var api = new Service
            {
                Id = Guid.NewGuid(), ProjectId = ProjectId, Name = "api", Kind = ServiceKindValues.Web, UnitPath = "api",
                Origin = DeployAI.Data.Entities.Service.Origins.Target, ConfirmedAt = now, CreatedAt = now, UpdatedAt = now
            };
            WorkerService = new Service
            {
                Id = Guid.NewGuid(), ProjectId = ProjectId, Name = "worker", Kind = ServiceKindValues.Worker, UnitPath = "api",
                Origin = DeployAI.Data.Entities.Service.Origins.Declared, ProcessName = "worker", StartCommand = "node worker.js",
                ConfirmedAt = workerConfirmed ? now : null, CreatedAt = now.AddSeconds(1), UpdatedAt = now
            };

            Db.Users.Add(new User { Id = UserId, GitHubId = 1, GitHubLogin = "tester", GitHubTokenEncrypted = [1], CreatedAt = now });
            Db.ProviderCredentials.Add(new ProviderCredential
            {
                Id = credentialId, UserId = UserId, ProviderName = provider, TokenEncrypted = [1], CreatedAt = now
            });
            Db.Projects.Add(new Project
            {
                Id = ProjectId, UserId = UserId, Name = "Demo", GitHubRepoFullName = "tester/demo", DefaultBranch = "main",
                CreatedAt = now, UpdatedAt = now
            });
            Db.Environments.Add(environment);
            Db.Services.AddRange(api, WorkerService);

            Server = new DeployTarget
            {
                Id = Guid.NewGuid(), ProjectId = ProjectId, ProviderName = provider, CredentialId = credentialId,
                ProviderProjectId = ServerApp, ServiceId = api.Id, EnvironmentId = environment.Id, CreatedAt = now,
                CoolifyProjectUuid = "proj-1", CoolifyEnvironmentUuid = "env-1", CoolifyServerUuid = "srv-1", CoolifyDestinationUuid = "dest-1",
                ConfigJson = new DeployTargetConfig
                {
                    Role = DeploymentPartRoles.Server, Framework = "node", RootDirectory = "api", DetectionUnitPath = "api",
                    StartCommand = "node server.js", ExposedPort = "3000", CustomDomain = "api.example.com", ManagedPort = "3000"
                }.ToJson()
            };
            Db.DeployTargets.Add(Server);

            if (workerTarget)
            {
                Db.DeployTargets.Add(new DeployTarget
                {
                    Id = Guid.NewGuid(), ProjectId = ProjectId, ProviderName = provider, CredentialId = credentialId,
                    ProviderProjectId = WorkerApp, ServiceId = WorkerService.Id, EnvironmentId = environment.Id, CreatedAt = now.AddSeconds(1),
                    CoolifyProjectUuid = "proj-1", CoolifyEnvironmentUuid = "env-1",
                    ConfigJson = new DeployTargetConfig { Role = DeploymentPartRoles.Worker, StartCommand = "node worker.js" }.ToJson()
                });
            }

            await Db.SaveChangesAsync();
        }

        private AppReconcileService Build()
        {
            var provider = new Mock<IDeploymentProvider>();
            provider.As<IProviderAppReconciler>()
                .Setup(r => r.ReadLiveStateAsync(It.IsAny<ProviderCredentials>(), It.IsAny<LiveStateRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((ProviderCredentials _, LiveStateRequest request, CancellationToken _) =>
                {
                    LiveReads.Add(request);
                    if (LiveReadThrows is not null)
                    {
                        throw LiveReadThrows;
                    }

                    return new ProviderLiveState(
                        request.Applications.Select(a => GoneApplications.Contains(a.Id)
                            ? new LiveApplication(a.Id, LiveReadState.NotFound, null, [], null, null, null, null, null, null)
                            : new LiveApplication(a.Id, LiveReadState.Found, null, [], 3000, a.Id,
                                "proj-1", "env-1", "srv-1", "dest-1")).ToList(),
                        []);
                });
            provider.As<IProviderReconcileApply>()
                .Setup(a => a.ApplyAsync(It.IsAny<ProviderCredentials>(), It.IsAny<ReconcilePlan>(), It.IsAny<CancellationToken>()))
                .Returns((ProviderCredentials _, ReconcilePlan plan, CancellationToken _) =>
                {
                    Applied.Add(plan);
                    if (ApplyThrows is not null)
                    {
                        throw ApplyThrows;
                    }

                    return Task.FromResult(new ReconcileApplyResult(plan.Actions.Select(Outcome).ToList()));
                });
            Providers.Setup(p => p.GetProvider(ProviderNameValues.Coolify)).Returns(provider.Object);

            var tokens = new Mock<IProviderCredentialTokenService>();
            tokens.Setup(t => t.GetTokenAsync(It.IsAny<ProviderCredential>(), It.IsAny<CancellationToken>())).ReturnsAsync("coolify-token-abc");

            Consent = new RemovalConsentService(Db, TimeProvider.System);
            return new AppReconcileService(Db, Providers.Object, tokens.Object, Consent, NullLogger<AppReconcileService>.Instance);
        }

        private ActionOutcome Outcome(ReconcileAction action) => action switch
        {
            ReconcileAction.CreateApplication when CreateRefusal is not null =>
                new ActionOutcome(action, ReconcileActionStatus.Refused, CreateRefusal),
            ReconcileAction.CreateApplication =>
                new ActionOutcome(action, ReconcileActionStatus.Applied, CreatedApplicationId: CreatedApplicationId,
                    CreatedPlacement: new KnownPlacement("proj-1", "env-1")),
            ReconcileAction.DeleteApplication { RequiresConsent: true } delete =>
                new ActionOutcome(action, ReconcileActionStatus.SkippedNeedsConsent, delete.Reason),
            ReconcileAction.DeleteApplication =>
                new ActionOutcome(action, DeleteStatus, DeleteReason),
            ReconcileAction.ApplyKindSettings => new ActionOutcome(action, ReconcileActionStatus.Unchanged),
            _ => new ActionOutcome(action, ReconcileActionStatus.Unchanged)
        };

        private SqliteConnection? _connection;

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            if (_connection is not null)
            {
                await _connection.DisposeAsync();
            }
        }
    }
}
