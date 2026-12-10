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

        public static async Task<Fixture> CreateAsync(bool workerConfirmed, bool workerTarget = false, string provider = ProviderNameValues.Coolify)
        {
            var db = new DeployAIDbContext(new DbContextOptionsBuilder<DeployAIDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .Options);
            var fixture = new Fixture(db);
            await fixture.SeedAsync(workerConfirmed, workerTarget, provider);
            fixture.Service = fixture.Build();
            return fixture;
        }

        public async Task<AppReconcileResult> ReconcileAsync(IReadOnlyList<string>? noLongerDeclared = null)
        {
            Db.ChangeTracker.Clear();
            var project = await Db.Projects.Include(p => p.DeployTargets).SingleAsync(p => p.Id == ProjectId);
            var result = await Service.ReconcileAsync(project, new AppModelSyncResult([], 0, [], noLongerDeclared), CancellationToken.None);
            await Db.SaveChangesAsync();
            return result;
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

            return new AppReconcileService(Db, Providers.Object, tokens.Object, NullLogger<AppReconcileService>.Instance);
        }

        private ActionOutcome Outcome(ReconcileAction action) => action switch
        {
            ReconcileAction.CreateApplication when CreateRefusal is not null =>
                new ActionOutcome(action, ReconcileActionStatus.Refused, CreateRefusal),
            ReconcileAction.CreateApplication =>
                new ActionOutcome(action, ReconcileActionStatus.Applied, CreatedApplicationId: CreatedApplicationId,
                    CreatedPlacement: new KnownPlacement("proj-1", "env-1")),
            ReconcileAction.DeleteApplication delete =>
                new ActionOutcome(action, ReconcileActionStatus.SkippedNeedsConsent, delete.Reason),
            ReconcileAction.ApplyKindSettings => new ActionOutcome(action, ReconcileActionStatus.Unchanged),
            _ => new ActionOutcome(action, ReconcileActionStatus.Unchanged)
        };

        public async ValueTask DisposeAsync() => await Db.DisposeAsync();
    }
}
