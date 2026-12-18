using DeployAI.Api.Services;
using DeployAI.Api.Services.AppModel;
using DeployAI.Api.Services.Detection;
using DeployAI.Core.AppSpec;
using DeployAI.Core.Deployments;
using DeployAI.Core.Deployments.Generation;
using DeployAI.Core.Detection;
using DeployAI.Core.Providers;
using DeployAI.Core.Security;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.Detection;
using DeployAI.Infrastructure.GitHub;
using DeployAI.Providers.Coolify;
using DeployAI.Tests.Detection;
using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using Microsoft.EntityFrameworkCore;
using Moq;
using FakeCoolify = DeployAI.Tests.Services.DeploymentJobRunnerCommitPinTests.FakeCoolify;

namespace DeployAI.Tests.Services;

public class DeploymentOrchestratorTests
{
    private static DeploymentOrchestrator CreateOrchestrator(
        DeployAIDbContext db,
        IBackgroundJobClient backgroundJobs,
        DeploymentReadinessResult? readiness = null,
        IAppModelService? appModel = null,
        IAppReconcileService? appReconcile = null)
    {
        var readinessService = new Mock<IDeploymentReadinessService>();
        readinessService
            .Setup(service => service.ScanProjectAsync(It.IsAny<Guid>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(readiness ?? new DeploymentReadinessResult(true, "abc123", false, [], []));

        var gitHubService = new Mock<IGitHubService>();
        var encryption = new Mock<IEncryptionService>();
        encryption.Setup(e => e.Decrypt(It.IsAny<byte[]>())).Returns("token");

        return new DeploymentOrchestrator(
            db,
            backgroundJobs,
            readinessService.Object,
            gitHubService.Object,
            encryption.Object,
            appModel ?? NoAppModelChanges(),
            appReconcile ?? NoReconcile());
    }
    [Fact]
    public async Task TriggerAsync_CreatesDeploymentAndEnqueuesJobs()
    {
        var options = new DbContextOptionsBuilder<DeployAIDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;

        await using var db = new DeployAIDbContext(options);
        var userId = Guid.NewGuid();
        var credentialId = Guid.NewGuid();
        var projectId = Guid.NewGuid();

        db.Users.Add(new User
        {
            Id = userId,
            GitHubId = 1,
            GitHubLogin = "tester",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        });

        db.ProviderCredentials.Add(new ProviderCredential
        {
            Id = credentialId,
            UserId = userId,
            ProviderName = "vercel",
            Label = "Default",
            TokenEncrypted = [1, 2, 3],
            CreatedAt = DateTimeOffset.UtcNow
        });

        db.Projects.Add(new Project
        {
            Id = projectId,
            UserId = userId,
            Name = "Demo",
            GitHubRepoFullName = "tester/demo",
            DefaultBranch = "main",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            DeployTargets =
            [
                new DeployTarget
                {
                    Id = Guid.NewGuid(),
                    ProjectId = projectId,
                    ProviderName = "vercel",
                    CredentialId = credentialId,
                    ProviderProjectId = "demo",
                    CreatedAt = DateTimeOffset.UtcNow
                }
            ]
        });

        await db.SaveChangesAsync();

        var backgroundJobs = new Mock<IBackgroundJobClient>();
        backgroundJobs
            .Setup(x => x.Create(It.IsAny<Job>(), It.IsAny<IState>()))
            .Returns("job-id");

        IDeploymentOrchestrator orchestrator = CreateOrchestrator(db, backgroundJobs.Object);
        var result = await orchestrator.TriggerAsync(projectId, userId, "main", CancellationToken.None);

        Assert.Equal(DeploymentStatuses.Pending, result.Status);
        Assert.Single(result.Targets);
        backgroundJobs.Verify(x => x.Create(It.IsAny<Job>(), It.IsAny<IState>()), Times.Once);

        var saved = await db.Deployments.Include(d => d.Targets).SingleAsync();
        Assert.Equal(projectId, saved.ProjectId);
        Assert.Single(saved.Targets);
    }

    /// <summary>
    /// Plan item 3.5: the app-model sync runs on every trigger, at the commit being deployed, and what
    /// it has to say opens the deploy log the user is watching rather than only the server log.
    /// </summary>
    [Fact]
    public async Task TriggerAsync_SyncsTheAppModelAtTheCommit_AndOpensTheFirstTargetsLogWithItsNotes()
    {
        var options = new DbContextOptionsBuilder<DeployAIDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        await using var db = new DeployAIDbContext(options);
        var userId = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        var websiteId = Guid.NewGuid();
        var serverId = Guid.NewGuid();
        db.Users.Add(new User { Id = userId, GitHubId = 1, GitHubLogin = "tester", CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow });
        db.Projects.Add(new Project
        {
            Id = projectId, UserId = userId, Name = "Demo", GitHubRepoFullName = "tester/demo", DefaultBranch = "main",
            CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
            DeployTargets =
            [
                new DeployTarget { Id = websiteId, ProjectId = projectId, ProviderName = "coolify", CredentialId = Guid.NewGuid(), ProviderProjectId = "web", ConfigJson = """{"role":"website"}""", CreatedAt = DateTimeOffset.UtcNow },
                new DeployTarget { Id = serverId, ProjectId = projectId, ProviderName = "coolify", CredentialId = Guid.NewGuid(), ProviderProjectId = "api", ConfigJson = """{"role":"server"}""", CreatedAt = DateTimeOffset.UtcNow }
            ]
        });
        await db.SaveChangesAsync();

        var appModel = new Mock<IAppModelService>();
        appModel
            .Setup(a => a.EnsureAsync(It.Is<Project>(p => p.Id == projectId), "abc123", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AppModelSyncResult(["worker"], 2, ["first note", "second note"]));
        var backgroundJobs = new Mock<IBackgroundJobClient>();
        backgroundJobs.Setup(x => x.Create(It.IsAny<Job>(), It.IsAny<IState>())).Returns("job-id");

        await CreateOrchestrator(db, backgroundJobs.Object, appModel: appModel.Object)
            .TriggerAsync(projectId, userId, "main", CancellationToken.None);

        appModel.Verify(a => a.EnsureAsync(It.IsAny<Project>(), "abc123", It.IsAny<CancellationToken>()), Times.Once);
        var serverRun = await db.DeploymentTargets.SingleAsync(t => t.DeployTargetId == serverId);
        var logs = await db.DeploymentLogs.OrderBy(l => l.Sequence).ToListAsync();
        Assert.All(logs, l => Assert.Equal(serverRun.Id, l.DeploymentTargetId));
        Assert.Equal(new[] { 0, 1 }, logs.Select(l => l.Sequence).ToArray());
        Assert.Equal(new[] { "first note", "second note" }, logs.Select(l => l.Line).ToArray());
    }

    /// <summary>
    /// Plan item 3.16: the reconcile runs after the app-model sync and before the run's targets are
    /// made, so a worker instance it creates now is deployed in this same run, after the server it
    /// copies (3.10's order), and what it planned follows the app-model notes in the first log.
    /// </summary>
    [Fact]
    public async Task TriggerAsync_DeploysAWorkerCreatedByTheReconcileInTheSameRun_AfterTheServer()
    {
        var options = new DbContextOptionsBuilder<DeployAIDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        await using var db = new DeployAIDbContext(options);
        var userId = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        var credentialId = Guid.NewGuid();
        var serverId = new Guid("00000000-0000-0000-0000-000000000009");
        var workerTargetId = new Guid("00000000-0000-0000-0000-000000000001");
        var apiService = new Service { Id = Guid.NewGuid(), ProjectId = projectId, Name = "api", Kind = "web", UnitPath = "api" };
        var workerService = new Service
        {
            Id = Guid.NewGuid(), ProjectId = projectId, Name = "worker", Kind = "worker", UnitPath = "api",
            Origin = Service.Origins.Declared, ProcessName = "worker", StartCommand = "node worker.js", ConfirmedAt = DateTimeOffset.UtcNow
        };
        db.Users.Add(new User { Id = userId, GitHubId = 1, GitHubLogin = "tester", CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow });
        db.Services.AddRange(apiService, workerService);
        db.Projects.Add(new Project
        {
            Id = projectId, UserId = userId, Name = "Demo", GitHubRepoFullName = "tester/demo", DefaultBranch = "main",
            CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
            DeployTargets =
            [
                new DeployTarget { Id = serverId, ProjectId = projectId, ServiceId = apiService.Id, ProviderName = "coolify", CredentialId = credentialId, ProviderProjectId = "api", ConfigJson = """{"role":"server"}""", CreatedAt = DateTimeOffset.UtcNow }
            ]
        });
        await db.SaveChangesAsync();

        var appModel = new Mock<IAppModelService>();
        appModel
            .Setup(a => a.EnsureAsync(It.IsAny<Project>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AppModelSyncResult([], 0, ["app-model note"]));
        var reconcile = new Mock<IAppReconcileService>();
        reconcile
            .Setup(r => r.ReconcileAsync(It.Is<Project>(p => p.Id == projectId), It.IsAny<AppModelSyncResult>(), It.IsAny<CancellationToken>()))
            .Returns(async (Project _, AppModelSyncResult _, CancellationToken ct) =>
            {
                // What the real service does for a created worker: one new target, saved.
                db.DeployTargets.Add(new DeployTarget
                {
                    Id = workerTargetId, ProjectId = projectId, ServiceId = workerService.Id, ProviderName = "coolify",
                    CredentialId = credentialId, ProviderProjectId = "api-worker",
                    ConfigJson = """{"role":"worker","startCommand":"node worker.js"}""", CreatedAt = DateTimeOffset.UtcNow
                });
                await db.SaveChangesAsync(ct);
                return new AppReconcileResult(["Would create 'worker' as a worker service."], [workerTargetId]);
            });
        var enqueued = new List<Guid>();
        var backgroundJobs = new Mock<IBackgroundJobClient>();
        backgroundJobs
            .Setup(x => x.Create(It.IsAny<Job>(), It.IsAny<IState>()))
            .Callback<Job, IState>((job, _) => enqueued.Add((Guid)job.Args[0]))
            .Returns(() => $"job-{enqueued.Count}");

        var result = await CreateOrchestrator(db, backgroundJobs.Object, appModel: appModel.Object, appReconcile: reconcile.Object)
            .TriggerAsync(projectId, userId, "main", CancellationToken.None);

        Assert.Equal(2, result.Targets.Count);
        var runOf = await db.DeploymentTargets.ToDictionaryAsync(t => t.DeployTargetId, t => t.Id);
        Assert.Equal(new[] { runOf[serverId], runOf[workerTargetId] }, enqueued.ToArray());

        var logs = await db.DeploymentLogs.OrderBy(l => l.Sequence).ToListAsync();
        Assert.All(logs, l => Assert.Equal(runOf[serverId], l.DeploymentTargetId));
        Assert.Equal(new[] { "app-model note", "Would create 'worker' as a worker service." }, logs.Select(l => l.Line).ToArray());
        Assert.Equal(new[] { 0, 1 }, logs.Select(l => l.Sequence).ToArray());
    }

    /// <summary>
    /// Plan item 3.10: the run follows the reference graph built from the bindings 3.9 stored, and a cycle it
    /// had to break is said in the deploy log the user reads first, after the app-model notes.
    /// </summary>
    [Fact]
    public async Task TriggerAsync_OrdersByReferences_AndNamesABrokenCycleInTheFirstTargetsLog()
    {
        var options = new DbContextOptionsBuilder<DeployAIDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        await using var db = new DeployAIDbContext(options);
        var userId = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        var workerId = new Guid("00000000-0000-0000-0000-000000000001");
        var websiteId = new Guid("00000000-0000-0000-0000-000000000002");
        var serverId = new Guid("00000000-0000-0000-0000-000000000003");
        var webService = new Service
        {
            Id = Guid.NewGuid(), ProjectId = projectId, Name = "web", Kind = "static",
            EnvBindingsJson = """[{"key":"API_URL","source":"reference","value":"${{api.PUBLIC_URL}}","buildTime":true,"secret":false,"why":"x"}]"""
        };
        var apiService = new Service
        {
            Id = Guid.NewGuid(), ProjectId = projectId, Name = "api", Kind = "web",
            EnvBindingsJson = """[{"key":"Cors__Origins__0","source":"reference","value":"${{web.PUBLIC_ORIGINS}}","buildTime":false,"secret":false,"why":"x"}]"""
        };
        // A server-role target whose service reads the website's address: the old rank put it with the
        // API, ahead of the website, by id.
        var workerService = new Service
        {
            Id = Guid.NewGuid(), ProjectId = projectId, Name = "mailer", Kind = "worker",
            EnvBindingsJson = """[{"key":"SITE_URL","source":"reference","value":"${{web.PUBLIC_URL}}","buildTime":false,"secret":false,"why":"x"}]"""
        };
        db.Users.Add(new User { Id = userId, GitHubId = 1, GitHubLogin = "tester", CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow });
        db.Services.AddRange(webService, apiService, workerService);
        db.Projects.Add(new Project
        {
            Id = projectId, UserId = userId, Name = "Demo", GitHubRepoFullName = "tester/demo", DefaultBranch = "main",
            CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
            DeployTargets =
            [
                new DeployTarget { Id = workerId, ProjectId = projectId, ServiceId = workerService.Id, ProviderName = "coolify", CredentialId = Guid.NewGuid(), ProviderProjectId = "mailer", ConfigJson = """{"role":"server"}""", CreatedAt = DateTimeOffset.UtcNow },
                new DeployTarget { Id = websiteId, ProjectId = projectId, ServiceId = webService.Id, ProviderName = "coolify", CredentialId = Guid.NewGuid(), ProviderProjectId = "web", ConfigJson = """{"role":"website"}""", CreatedAt = DateTimeOffset.UtcNow },
                new DeployTarget { Id = serverId, ProjectId = projectId, ServiceId = apiService.Id, ProviderName = "coolify", CredentialId = Guid.NewGuid(), ProviderProjectId = "api", ConfigJson = """{"role":"server"}""", CreatedAt = DateTimeOffset.UtcNow }
            ]
        });
        await db.SaveChangesAsync();

        var appModel = new Mock<IAppModelService>();
        appModel
            .Setup(a => a.EnsureAsync(It.IsAny<Project>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AppModelSyncResult([], 0, ["first note"]));
        var enqueued = new List<(Guid TargetRunId, IState State)>();
        var backgroundJobs = new Mock<IBackgroundJobClient>();
        backgroundJobs
            .Setup(x => x.Create(It.IsAny<Job>(), It.IsAny<IState>()))
            .Callback<Job, IState>((job, state) => enqueued.Add(((Guid)job.Args[0], state)))
            .Returns(() => $"job-{enqueued.Count}");

        await CreateOrchestrator(db, backgroundJobs.Object, appModel: appModel.Object)
            .TriggerAsync(projectId, userId, "main", CancellationToken.None);

        var runOf = await db.DeploymentTargets.ToDictionaryAsync(t => t.DeployTargetId, t => t.Id);
        Assert.Equal(new[] { runOf[serverId], runOf[websiteId], runOf[workerId] }, enqueued.Select(e => e.TargetRunId).ToArray());
        Assert.IsType<EnqueuedState>(enqueued[0].State);
        Assert.All(enqueued.Skip(1), e => Assert.IsType<AwaitingState>(e.State));
        Assert.Equal("job-1", ((AwaitingState)enqueued[1].State).ParentId);
        Assert.Equal("job-2", ((AwaitingState)enqueued[2].State).ParentId);

        var logs = await db.DeploymentLogs.OrderBy(l => l.Sequence).ToListAsync();
        Assert.All(logs, l => Assert.Equal(runOf[serverId], l.DeploymentTargetId));
        Assert.Equal(new[] { 0, 1 }, logs.Select(l => l.Sequence).ToArray());
        Assert.Equal("first note", logs[0].Line);
        Assert.Equal(
            "api and web read each other's addresses, so DeployAt deploys api first; " +
            "on a first deploy api picks up web's address from its next deploy.",
            logs[1].Line);
    }

    [Fact]
    public async Task TriggerAsync_EnqueuesJobPerTarget_ForDualTargetProject()
    {
        var options = new DbContextOptionsBuilder<DeployAIDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;

        await using var db = new DeployAIDbContext(options);
        var userId = Guid.NewGuid();
        var vercelCredentialId = Guid.NewGuid();
        var railwayCredentialId = Guid.NewGuid();
        var projectId = Guid.NewGuid();

        db.Users.Add(new User
        {
            Id = userId,
            GitHubId = 1,
            GitHubLogin = "tester",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        });

        db.ProviderCredentials.AddRange(
            new ProviderCredential
            {
                Id = vercelCredentialId,
                UserId = userId,
                ProviderName = "vercel",
                Label = "Vercel",
                TokenEncrypted = [1, 2, 3],
                CreatedAt = DateTimeOffset.UtcNow
            },
            new ProviderCredential
            {
                Id = railwayCredentialId,
                UserId = userId,
                ProviderName = "railway",
                Label = "Railway",
                TokenEncrypted = [4, 5, 6],
                CreatedAt = DateTimeOffset.UtcNow
            });

        db.Projects.Add(new Project
        {
            Id = projectId,
            UserId = userId,
            Name = "Full stack",
            GitHubRepoFullName = "tester/full-stack",
            DefaultBranch = "main",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            DeployTargets =
            [
                new DeployTarget
                {
                    Id = Guid.NewGuid(),
                    ProjectId = projectId,
                    ProviderName = "vercel",
                    CredentialId = vercelCredentialId,
                    ProviderProjectId = "website",
                    ConfigJson = """{"rootDirectory":"client","role":"website"}""",
                    CreatedAt = DateTimeOffset.UtcNow
                },
                new DeployTarget
                {
                    Id = Guid.NewGuid(),
                    ProjectId = projectId,
                    ProviderName = "railway",
                    CredentialId = railwayCredentialId,
                    ProviderProjectId = "svc_1|env_1",
                    ConfigJson = """{"rootDirectory":"src/api","role":"server"}""",
                    CreatedAt = DateTimeOffset.UtcNow
                }
            ]
        });

        await db.SaveChangesAsync();

        var backgroundJobs = new Mock<IBackgroundJobClient>();
        backgroundJobs
            .Setup(x => x.Create(It.IsAny<Job>(), It.IsAny<IState>()))
            .Returns("job-id");

        IDeploymentOrchestrator orchestrator = CreateOrchestrator(db, backgroundJobs.Object);
        var result = await orchestrator.TriggerAsync(projectId, userId, "main", CancellationToken.None);

        Assert.Equal(2, result.Targets.Count);
        backgroundJobs.Verify(x => x.Create(It.IsAny<Job>(), It.IsAny<IState>()), Times.Exactly(2));

        var saved = await db.Deployments.Include(d => d.Targets).SingleAsync();
        Assert.Equal(2, saved.Targets.Count);
        Assert.Contains(saved.Targets, t => t.ProviderName == "vercel");
        Assert.Contains(saved.Targets, t => t.ProviderName == "railway");
    }

    [Fact]
    public async Task TriggerAsync_SkipsDatabaseTargets()
    {
        var options = new DbContextOptionsBuilder<DeployAIDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;

        await using var db = new DeployAIDbContext(options);
        var userId = Guid.NewGuid();
        var railwayCredentialId = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        var serverTargetId = Guid.NewGuid();
        var postgresTargetId = Guid.NewGuid();

        db.Users.Add(new User
        {
            Id = userId,
            GitHubId = 1,
            GitHubLogin = "tester",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        });

        db.ProviderCredentials.Add(new ProviderCredential
        {
            Id = railwayCredentialId,
            UserId = userId,
            ProviderName = "railway",
            Label = "Railway",
            TokenEncrypted = [4, 5, 6],
            CreatedAt = DateTimeOffset.UtcNow
        });

        db.Projects.Add(new Project
        {
            Id = projectId,
            UserId = userId,
            Name = "API",
            GitHubRepoFullName = "tester/api",
            DefaultBranch = "main",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            DeployTargets =
            [
                new DeployTarget
                {
                    Id = serverTargetId,
                    ProjectId = projectId,
                    ProviderName = "railway",
                    CredentialId = railwayCredentialId,
                    ProviderProjectId = "svc_1|env_1",
                    ConfigJson = """{"rootDirectory":"src/api","role":"server"}""",
                    CreatedAt = DateTimeOffset.UtcNow
                },
                new DeployTarget
                {
                    Id = postgresTargetId,
                    ProjectId = projectId,
                    ProviderName = "railway",
                    CredentialId = railwayCredentialId,
                    ProviderProjectId = "svc_pg|env_1",
                    ConfigJson = """{"role":"database","databaseEngine":"postgres","linkedServiceName":"Postgres"}""",
                    CreatedAt = DateTimeOffset.UtcNow
                }
            ]
        });

        await db.SaveChangesAsync();

        var backgroundJobs = new Mock<IBackgroundJobClient>();
        backgroundJobs
            .Setup(x => x.Create(It.IsAny<Job>(), It.IsAny<IState>()))
            .Returns("job-id");

        IDeploymentOrchestrator orchestrator = CreateOrchestrator(db, backgroundJobs.Object);
        var result = await orchestrator.TriggerAsync(projectId, userId, "main", CancellationToken.None);

        Assert.Single(result.Targets);
        backgroundJobs.Verify(x => x.Create(It.IsAny<Job>(), It.IsAny<IState>()), Times.Once);

        var saved = await db.Deployments.Include(d => d.Targets).SingleAsync();
        Assert.Single(saved.Targets);
        Assert.Equal(serverTargetId, saved.Targets.First().DeployTargetId);
    }

    [Fact]
    public void OrderDeploymentTargetIds_PlacesServerBeforeWebsite()
    {
        var projectId = Guid.NewGuid();
        var vercelTargetId = Guid.NewGuid();
        var railwayTargetId = Guid.NewGuid();
        var vercelDeploymentTargetId = Guid.NewGuid();
        var railwayDeploymentTargetId = Guid.NewGuid();

        var project = new Project
        {
            Id = projectId,
            DeployTargets =
            [
                new DeployTarget
                {
                    Id = vercelTargetId,
                    ProviderName = "vercel",
                    ConfigJson = """{"role":"website"}"""
                },
                new DeployTarget
                {
                    Id = railwayTargetId,
                    ProviderName = "railway",
                    ConfigJson = """{"role":"server"}"""
                }
            ]
        };

        var deployment = new Deployment
        {
            Id = Guid.NewGuid(),
            ProjectId = projectId,
            Targets =
            [
                new DeploymentTarget
                {
                    Id = vercelDeploymentTargetId,
                    DeployTargetId = vercelTargetId,
                    ProviderName = "vercel"
                },
                new DeploymentTarget
                {
                    Id = railwayDeploymentTargetId,
                    DeployTargetId = railwayTargetId,
                    ProviderName = "railway"
                }
            ]
        };

        var ordered = DeploymentOrchestrator.OrderDeploymentTargetIds(
            deployment,
            project,
            [vercelDeploymentTargetId, railwayDeploymentTargetId]);

        Assert.Equal(railwayDeploymentTargetId, ordered[0]);
        Assert.Equal(vercelDeploymentTargetId, ordered[1]);
    }

    [Fact]
    public void OrderDeploymentTargetIds_PlacesCoolifyServerBeforeWebsite()
    {
        var projectId = Guid.NewGuid();
        var websiteTargetId = Guid.NewGuid();
        var serverTargetId = Guid.NewGuid();
        var websiteDeploymentTargetId = Guid.NewGuid();
        var serverDeploymentTargetId = Guid.NewGuid();

        var project = new Project
        {
            Id = projectId,
            DeployTargets =
            [
                new DeployTarget
                {
                    Id = websiteTargetId,
                    ProviderName = "coolify",
                    ConfigJson = """{"role":"website"}"""
                },
                new DeployTarget
                {
                    Id = serverTargetId,
                    ProviderName = "coolify",
                    ConfigJson = """{"role":"server"}"""
                }
            ]
        };

        var deployment = new Deployment
        {
            Id = Guid.NewGuid(),
            ProjectId = projectId,
            Targets =
            [
                new DeploymentTarget
                {
                    Id = websiteDeploymentTargetId,
                    DeployTargetId = websiteTargetId,
                    ProviderName = "coolify"
                },
                new DeploymentTarget
                {
                    Id = serverDeploymentTargetId,
                    DeployTargetId = serverTargetId,
                    ProviderName = "coolify"
                }
            ]
        };

        var ordered = DeploymentOrchestrator.OrderDeploymentTargetIds(
            deployment,
            project,
            [websiteDeploymentTargetId, serverDeploymentTargetId]);

        Assert.Equal(serverDeploymentTargetId, ordered[0]);
        Assert.Equal(websiteDeploymentTargetId, ordered[1]);
    }

    [Theory]
    // Mirqab's compose app never got a domain at creation -- Coolify rejects one before the
    // first deploy -- and its top-level fqdn stayed empty forever after, because nothing ever
    // assigned one. Traefik routes a compose app off docker_compose_domains, never fqdn, so the
    // site 404'd at the proxy despite both containers starting cleanly. This is the gate deciding
    // when the post-deploy call that fixes that should attempt to run; it does not wait for a URL
    // to already exist; the provider derives its own default.
    [InlineData("coolify", true, true)]
    // Not compose: a single-app Coolify deploy's fqdn already routes correctly on its own.
    [InlineData("coolify", false, false)]
    // Not Coolify: no other provider needs this per-service domain call.
    [InlineData("vercel", true, false)]
    public void ShouldAssignComposeDomain_OnlyForACoolifyComposeTarget(
        string providerName, bool isCompose, bool expected)
    {
        var config = DeployTargetConfig.Parse(isCompose
            ? """{"role":"website","composeFileLocation":"docker-compose.coolify.yml"}"""
            : """{"role":"website"}""");

        var result = DeploymentJobRunner.ShouldAssignComposeDomain(providerName, config);

        Assert.Equal(expected, result);
    }

    // The wizard shows its domain field only on compose plans, and a compose app is exactly the
    // one that cannot be given a domain at creation -- so the typed value had to survive until the
    // post-deploy hook, and nothing persisted it. Every compose app therefore came up on sslip.io
    // no matter what its owner asked for, with no error to say so.
    [Fact]
    public void ResolveComposeDomain_UsesTheDomainTheUserTyped_NotSslip()
    {
        var config = DeployTargetConfig.Parse(
            """
            {"role":"website","composeFileLocation":"docker-compose.coolify.yml","customDomain":"breeze.example.com"}
            """);

        Assert.Equal("http://breeze.example.com", DeploymentJobRunner.ResolveComposeDomain(config));
    }

    // Coolify upgrades a scheme-less domain to https:// on the way in, and an https:// FQDN makes
    // Traefik attempt an ACME challenge immediately. Nothing checks DNS yet, so that challenge
    // would fail against a domain not yet pointed here, spend one of Let's Encrypt's five failed
    // validations an hour, and leave a self-signed certificate behind a green deploy. Until the
    // DNS gate exists, the scheme is stated rather than inferred.
    [Theory]
    [InlineData("breeze.example.com")]
    [InlineData("http://breeze.example.com")]
    [InlineData("https://breeze.example.com")]
    [InlineData("  breeze.example.com/  ")]
    public void ResolveComposeDomain_KeepsTheHttpScheme_SoNoCertificateIsRequestedBeforeDnsIsChecked(
        string typed)
    {
        var config = new DeployTargetConfig { CustomDomain = typed };

        Assert.Equal("http://breeze.example.com", DeploymentJobRunner.ResolveComposeDomain(config));
    }

    // Null is what lets the provider fall back to its own sslip.io convention, so "the user typed
    // nothing" has to stay distinguishable from "the user typed something".
    [Theory]
    [InlineData("""{"role":"website","composeFileLocation":"c.yml"}""")]
    [InlineData("""{"role":"website","composeFileLocation":"c.yml","customDomain":""}""")]
    [InlineData("""{"role":"website","composeFileLocation":"c.yml","customDomain":"   "}""")]
    public void ResolveComposeDomain_IsNull_WhenNoDomainWasTyped(string configJson)
    {
        Assert.Null(DeploymentJobRunner.ResolveComposeDomain(DeployTargetConfig.Parse(configJson)));
    }

    // The compose step runs after every deploy, including the routing deploy the domain reconciler
    // triggers right after it attached https://<app>.deployat.com (plan item 6.6). Writing the sslip.io
    // default there replaced the proven domain on the one deploy meant to route it, so the certificate
    // could never issue. A domain past the DNS gate is the one the compose step keeps.
    [Fact]
    public void ResolveComposeDomain_KeepsADomainAlreadyProvenToReachTheServer_OnHttps()
    {
        Assert.Equal(
            "https://shop-k3x9q2.deployat.com",
            DeploymentJobRunner.ResolveComposeDomain(
                DeployTargetConfig.Parse("""{"role":"website","composeFileLocation":"c.yml"}"""), ["shop-k3x9q2.deployat.com"]));
    }

    // docker_compose_domains replaces the service's whole list, so sending one proven hostname dropped the
    // route of every other: an app with a custom domain and a .deployat.com address lost one of them on each
    // deploy (review of the compose fix merged with 6.6). Every proven domain goes, comma-separated, and a
    // typed domain not yet proven keeps the http:// route it had before 6.6.
    [Fact]
    public void ResolveComposeDomain_SendsEveryProvenDomain_NotOnlyTheFirst()
    {
        var config = DeployTargetConfig.Parse("""{"role":"website","composeFileLocation":"c.yml"}""");

        Assert.Equal(
            "https://shop.example.com,https://shop-k3x9q2.deployat.com",
            DeploymentJobRunner.ResolveComposeDomain(config, ["shop.example.com", "shop-k3x9q2.deployat.com"]));
    }

    [Fact]
    public void ResolveComposeDomain_KeepsATypedDomainNotYetProven_BesideTheProvenOnes()
    {
        var config = DeployTargetConfig.Parse(
            """{"role":"website","composeFileLocation":"c.yml","customDomain":"breeze.example.com"}""");

        Assert.Equal(
            "https://shop-k3x9q2.deployat.com,http://breeze.example.com",
            DeploymentJobRunner.ResolveComposeDomain(config, ["shop-k3x9q2.deployat.com"]));
    }

    [Fact]
    public void ResolveComposeDomain_ATypedDomainAlreadyProven_IsSentOnce_OnHttps()
    {
        var config = new DeployTargetConfig { CustomDomain = "https://Breeze.example.com/" };

        Assert.Equal(
            "https://breeze.example.com",
            DeploymentJobRunner.ResolveComposeDomain(config, ["breeze.example.com"]));
    }

    [Fact]
    public void ResolveComposeDomain_WithNothingProven_IsUnchanged()
    {
        var config = new DeployTargetConfig { CustomDomain = "breeze.example.com" };

        Assert.Equal("http://breeze.example.com", DeploymentJobRunner.ResolveComposeDomain(config, []));
        Assert.Null(DeploymentJobRunner.ResolveComposeDomain(new DeployTargetConfig(), []));
    }

    [Fact]
    public async Task TriggerTargetAsync_CreatesSingleTargetDeployment()
    {
        var options = new DbContextOptionsBuilder<DeployAIDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;

        await using var db = new DeployAIDbContext(options);
        var userId = Guid.NewGuid();
        var credentialId = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        var vercelTargetId = Guid.NewGuid();

        db.Users.Add(new User
        {
            Id = userId,
            GitHubId = 1,
            GitHubLogin = "tester",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        });

        db.ProviderCredentials.Add(new ProviderCredential
        {
            Id = credentialId,
            UserId = userId,
            ProviderName = "vercel",
            Label = "Default",
            TokenEncrypted = [1, 2, 3],
            CreatedAt = DateTimeOffset.UtcNow
        });

        db.Projects.Add(new Project
        {
            Id = projectId,
            UserId = userId,
            Name = "Demo",
            GitHubRepoFullName = "tester/demo",
            DefaultBranch = "main",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            DeployTargets =
            [
                new DeployTarget
                {
                    Id = vercelTargetId,
                    ProjectId = projectId,
                    ProviderName = "vercel",
                    CredentialId = credentialId,
                    ProviderProjectId = "demo",
                    ConfigJson = """{"role":"website","framework":"angular"}""",
                    CreatedAt = DateTimeOffset.UtcNow
                }
            ]
        });

        await db.SaveChangesAsync();

        var backgroundJobs = new Mock<IBackgroundJobClient>();
        backgroundJobs
            .Setup(x => x.Create(It.IsAny<Job>(), It.IsAny<IState>()))
            .Returns("job-id");

        IDeploymentOrchestrator orchestrator = CreateOrchestrator(db, backgroundJobs.Object);
        var result = await orchestrator.TriggerTargetAsync(projectId, userId, vercelTargetId, "main", CancellationToken.None);

        Assert.Equal(DeploymentStatuses.Pending, result.Status);
        Assert.Single(result.Targets);
        Assert.Equal("vercel", result.Targets[0].ProviderName);
        backgroundJobs.Verify(x => x.Create(It.IsAny<Job>(), It.IsAny<IState>()), Times.Once);

        var saved = await db.Deployments.Include(d => d.Targets).SingleAsync();
        Assert.Single(saved.Targets);
        Assert.Equal(vercelTargetId, saved.Targets.Single().DeployTargetId);
    }

    // Plan item 1.16, through the real job runner: the Coolify server's Dockerfile is generated from
    // the deployable unit detection bound to the target at the deployment's pinned commit, and the
    // configured folders are used only when detection could not decide.

    private const string ServerAtItsOwnFolder =
        """{"role":"server","rootDirectory":"backend/src/YemenHub.Api","framework":"dotnet","serviceDirectory":"backend/src/YemenHub.Api"}""";

    private static TargetDetection Bound(RepositorySnapshot snapshot, string appRoot, Func<DeployableUnit, DeployableUnit>? change = null)
    {
        var result = new DetectionPipeline().Detect(snapshot, []);
        var unit = Assert.Single(result.Deployables, d => d.AppRoot == appRoot);
        return new TargetDetection(snapshot, result, change is null ? unit : change(unit), null, false);
    }

    private static RepositorySnapshot YemenHubShape() => SnapshotFixture.Repo("tester/demo")
        .At("abc123")
        .File("backend/src/YemenHub.Api/YemenHub.Api.csproj", DotnetWorkspaceMapperTests.Web(@"..\YemenHub.Modules\YemenHub.Modules.csproj"))
        .File("backend/src/YemenHub.Modules/YemenHub.Modules.csproj", DotnetWorkspaceMapperTests.Lib())
        .Build();

    private static void DetectionAnswers(DeploymentJobRunnerBuildConfigSyncTests.Harness harness, TargetDetection detection) =>
        harness.Detection
            .Setup(d => d.DetectForTargetAsync(It.IsAny<Project>(), It.IsAny<DeployTarget>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(detection);

    private static void SetUpUnitDockerfile(DeploymentJobRunnerBuildConfigSyncTests.Harness harness, ServerDockerfileResult result) =>
        harness.Dockerfiles
            .Setup(p => p.EnsureDockerfileForUnitAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<DeployableUnit>(), It.IsAny<RepositorySnapshot>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>(), It.IsAny<string?>(), It.IsAny<IReadOnlyCollection<string>?>(), It.IsAny<IReadOnlyList<DockerfileProcessStages.ProcessStage>?>()))
            .ReturnsAsync(result);

    // Plan item 3.33: the server's Dockerfile carries a stage for each worker of its unit, so the
    // orchestrator hands the provisioner the workers the reconcile creates from this server -- and
    // never a cron, which runs inside the server's own container.

    private static async Task AddWorkersOnTheServersUnitAsync(DeploymentJobRunnerBuildConfigSyncTests.Harness harness)
    {
        var server = await harness.Db.Services.SingleAsync();
        server.UnitPath = "backend/src/YemenHub.Api";
        foreach (var (name, kind) in new[] { ("mailer", ServiceKindValues.Worker), ("nightly", ServiceKindValues.Cron) })
        {
            harness.Db.Services.Add(new Service
            {
                Id = Guid.NewGuid(),
                ProjectId = server.ProjectId,
                Name = name,
                Kind = kind,
                UnitPath = "backend/src/YemenHub.Api",
                Origin = Service.Origins.Declared,
                StartCommand = $"dotnet YemenHub.Api.dll --{name}",
                ConfirmedAt = DateTimeOffset.UtcNow,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            });
        }

        await harness.Db.SaveChangesAsync();
        harness.Db.ChangeTracker.Clear();
    }

    [Fact]
    public async Task RunAsync_AConfirmedWorkerOnTheServersUnit_IsPassedToTheProvisioner_AndTheLogNamesItsStage()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await DeploymentJobRunnerBuildConfigSyncTests.Harness.CreateAsync(
            coolify, ServerAtItsOwnFolder, withService: true);
        await AddWorkersOnTheServersUnitAsync(harness);
        DetectionAnswers(harness, Bound(YemenHubShape(), "backend/src/YemenHub.Api"));
        SetUpUnitDockerfile(harness, new ServerDockerfileResult(
            "backend/src", "/Dockerfile", 8080, DockerfileProvisionOutcome.Created, CommitSha: "def456")
        {
            WorkerStages = ["deployat-worker-mailer"]
        });

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        harness.Dockerfiles.Verify(p => p.EnsureDockerfileForUnitAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<DeployableUnit>(), It.IsAny<RepositorySnapshot>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>(),
            It.IsAny<string?>(), It.IsAny<IReadOnlyCollection<string>?>(),
            It.Is<IReadOnlyList<DockerfileProcessStages.ProcessStage>?>(w =>
                w != null && w.Count == 1 && w[0].ServiceName == "mailer" && w[0].Command == "dotnet YemenHub.Api.dll --mailer")),
            Times.Once);
        Assert.Single(await harness.LogLinesAsync(), l => l ==
            "DeployAt's Dockerfile for this server also builds deployat-worker-mailer for the worker 'mailer'.");
    }

    [Fact]
    public async Task RunAsync_AUsersDockerfileWithoutTheWorkersStage_IsNamedInTheLog()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await DeploymentJobRunnerBuildConfigSyncTests.Harness.CreateAsync(
            coolify, ServerAtItsOwnFolder, withService: true);
        await AddWorkersOnTheServersUnitAsync(harness);
        DetectionAnswers(harness, Bound(YemenHubShape(), "backend/src/YemenHub.Api"));
        SetUpUnitDockerfile(harness, new ServerDockerfileResult(
            "backend/src", "/Dockerfile", 8080, DockerfileProvisionOutcome.UserOwned)
        {
            MissingWorkerStages = ["deployat-worker-mailer"]
        });

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        Assert.Single(await harness.LogLinesAsync(), l => l ==
            "Your Dockerfile has no stage for the worker(s) 'mailer' (deployat-worker-mailer); DeployAt will not change it. "
            + "The worker waits until a stage is added (DeployAt opens a pull request for it when the worker deploys).");
    }

    [Fact]
    public async Task RunAsync_ABoundDotnetUnit_IsBuiltFromItsDetectedContext_NotTheConfiguredFolder()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await DeploymentJobRunnerBuildConfigSyncTests.Harness.CreateAsync(coolify, ServerAtItsOwnFolder);
        var snapshot = YemenHubShape();
        DetectionAnswers(harness, Bound(snapshot, "backend/src/YemenHub.Api"));
        SetUpUnitDockerfile(harness, new ServerDockerfileResult(
            "backend/src", "/Dockerfile", 8080, DockerfileProvisionOutcome.Created, CommitSha: "def456"));

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        harness.Dockerfiles.Verify(p => p.EnsureDockerfileForUnitAsync(
            It.IsAny<string>(), "tester", "demo", "main",
            It.Is<DeployableUnit>(u => u.ManifestPath == "backend/src/YemenHub.Api/YemenHub.Api.csproj"),
            snapshot, It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>(), It.IsAny<string?>(), It.IsAny<IReadOnlyCollection<string>?>(), It.IsAny<IReadOnlyList<DockerfileProcessStages.ProcessStage>?>()), Times.Once);

        var sync = DeploymentJobRunnerBuildConfigSyncTests.LastBuildConfigBeforeDeploy(coolify);
        Assert.Equal("dockerfile", sync.GetProperty("build_pack").GetString());
        Assert.Equal("/backend/src", sync.GetProperty("base_directory").GetString());
        Assert.Equal("/Dockerfile", sync.GetProperty("dockerfile_location").GetString());

        var line = Assert.Single(await harness.LogLinesAsync(), l => l.StartsWith("Building ", StringComparison.Ordinal));
        Assert.StartsWith("Building backend/src/YemenHub.Api/YemenHub.Api.csproj from backend/src because ", line);
        Assert.DoesNotContain(await harness.LogLinesAsync(), l => l.Contains("Detection could not decide", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RunAsync_DetectsAtTheCommitTheDeploymentIsPinnedTo()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await DeploymentJobRunnerBuildConfigSyncTests.Harness.CreateAsync(coolify, ServerAtItsOwnFolder);

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        // Asked by the Dockerfile step and again by the config sync (1.22); the real service memoises
        // per (project, ref), so the repository is read once. What matters is the ref.
        harness.Detection.Verify(d => d.DetectForTargetAsync(
            It.Is<Project>(p => p.GitHubRepoFullName == "tester/demo"),
            It.IsAny<DeployTarget>(), "abc123", It.IsAny<CancellationToken>()), Times.AtLeastOnce);
        harness.Detection.Verify(d => d.DetectForTargetAsync(
            It.IsAny<Project>(), It.IsAny<DeployTarget>(), It.Is<string>(r => r != "abc123"), It.IsAny<CancellationToken>()), Times.Never);
    }

    // Plan item 1.41: no unit, or a unit the bound path declines, generates no Dockerfile. The configured
    // folders used to be the fallback, through the layout resolver's one-level descent (that generator is
    // gone from IServerDockerfileProvisioner); now the target keeps building with its current settings
    // and the deploy log says why, in one line.

    private static void AssertTheBuildKeptItsCurrentSettings(FakeCoolify coolify)
    {
        var sync = DeploymentJobRunnerBuildConfigSyncTests.LastBuildConfigBeforeDeploy(coolify);
        Assert.Equal("/backend/src/YemenHub.Api", sync.GetProperty("base_directory").GetString());
        Assert.False(sync.TryGetProperty("dockerfile_location", out _));
    }

    [Fact]
    public async Task RunAsync_WhenDetectionCouldNotReadTheRepository_GeneratesNoDockerfile_AndSaysWhy()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await DeploymentJobRunnerBuildConfigSyncTests.Harness.CreateAsync(coolify, ServerAtItsOwnFolder);
        DetectionAnswers(harness, new TargetDetection(null, null, null, "Could not read the repository at abc123: GitHub returned 502", false));

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        harness.Dockerfiles.Verify(p => p.EnsureDockerfileForUnitAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<DeployableUnit>(), It.IsAny<RepositorySnapshot>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>(), It.IsAny<string?>(), It.IsAny<IReadOnlyCollection<string>?>(), It.IsAny<IReadOnlyList<DockerfileProcessStages.ProcessStage>?>()), Times.Never);

        var lines = await harness.LogLinesAsync();
        Assert.Single(lines, l => l ==
            "No Dockerfile was generated: DeployAt could not tell which app this target is "
            + "(Could not read the repository at abc123: GitHub returned 502). The app builds with its current settings.");
        Assert.DoesNotContain(lines, l => l.Contains("configured folders", StringComparison.Ordinal));
        // Advisory: the deploy is still queued (the helper fails when it was not).
        AssertTheBuildKeptItsCurrentSettings(coolify);
    }

    [Fact]
    public async Task RunAsync_WhenTheBoundUnitsBuildContextIsInconclusive_GeneratesNoDockerfile_AndSaysWhy()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await DeploymentJobRunnerBuildConfigSyncTests.Harness.CreateAsync(coolify, ServerAtItsOwnFolder);
        DetectionAnswers(harness, Bound(YemenHubShape(), "backend/src/YemenHub.Api", unit => unit with
        {
            Build = unit.Build with
            {
                BuildContext = DetectedValue<string>.Inconclusive("part of backend/ could not be listed")
            }
        }));

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        harness.Dockerfiles.Verify(p => p.EnsureDockerfileForUnitAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<DeployableUnit>(), It.IsAny<RepositorySnapshot>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>(), It.IsAny<string?>(), It.IsAny<IReadOnlyCollection<string>?>(), It.IsAny<IReadOnlyList<DockerfileProcessStages.ProcessStage>?>()), Times.Never);
        Assert.Single(await harness.LogLinesAsync(), l => l ==
            "No Dockerfile was generated: DeployAt could not tell which app this target is "
            + "(part of backend/ could not be listed). The app builds with its current settings.");
    }

    [Fact]
    public async Task RunAsync_WhenTheDetectedContextMovesFromTheRecordedOne_TheDeployLogSaysSo()
    {
        // The Dockerfile generated at the old context is not deleted; the log names it so the user
        // can tell which of two generated files Coolify now builds.
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await DeploymentJobRunnerBuildConfigSyncTests.Harness.CreateAsync(
            coolify,
            """{"role":"server","rootDirectory":"backend/src/YemenHub.Api","framework":"dotnet","serviceDirectory":"backend/src/YemenHub.Api","dockerfilePath":"/Dockerfile","buildContextDirectory":"/backend/src/YemenHub.Api","ExposedPort":"8080"}""");
        DetectionAnswers(harness, Bound(YemenHubShape(), "backend/src/YemenHub.Api"));
        SetUpUnitDockerfile(harness, new ServerDockerfileResult(
            "backend/src", "/Dockerfile", 8080, DockerfileProvisionOutcome.Created, CommitSha: "def456"));

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        var moved = Assert.Single(await harness.LogLinesAsync(), l => l.Contains("moved", StringComparison.Ordinal));
        Assert.Contains("backend/src/YemenHub.Api", moved);
        Assert.Contains("backend/src/YemenHub.Api/Dockerfile", moved);
        Assert.Equal("/backend/src", (await harness.StoredConfigAsync()).BuildContextDirectory);
        Assert.Equal("/backend/src",
            DeploymentJobRunnerBuildConfigSyncTests.LastBuildConfigBeforeDeploy(coolify).GetProperty("base_directory").GetString());
    }

    [Fact]
    public async Task RunAsync_PassesTheRecordedDockerfilePathToTheProvisioner_AndLogsItsRemoval()
    {
        // Plan item 2.15: the provisioner can delete DeployAt's Dockerfile at the old context only if
        // it is told where that was -- which only the target's stored config knows.
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await DeploymentJobRunnerBuildConfigSyncTests.Harness.CreateAsync(
            coolify,
            """{"role":"server","rootDirectory":"backend/src/YemenHub.Api","framework":"dotnet","serviceDirectory":"backend/src/YemenHub.Api","dockerfilePath":"/Dockerfile","buildContextDirectory":"/backend/src/YemenHub.Api","ExposedPort":"8080"}""");
        DetectionAnswers(harness, Bound(YemenHubShape(), "backend/src/YemenHub.Api"));
        SetUpUnitDockerfile(harness, new ServerDockerfileResult(
            "backend/src", "/Dockerfile", 8080, DockerfileProvisionOutcome.Created, CommitSha: "def456",
            RemovedDockerfilePath: "backend/src/YemenHub.Api/Dockerfile"));

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        harness.Dockerfiles.Verify(p => p.EnsureDockerfileForUnitAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<DeployableUnit>(), It.IsAny<RepositorySnapshot>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>(),
            "backend/src/YemenHub.Api/Dockerfile", It.IsAny<IReadOnlyCollection<string>?>(), It.IsAny<IReadOnlyList<DockerfileProcessStages.ProcessStage>?>()), Times.Once);
        var moved = Assert.Single(await harness.LogLinesAsync(), l => l.Contains("moved", StringComparison.Ordinal));
        Assert.Contains("removed its old Dockerfile at backend/src/YemenHub.Api/Dockerfile", moved);
        Assert.DoesNotContain("left in place", moved);
    }

    [Fact]
    public async Task RunAsync_WithNoRecordedBuildContext_PassesNoPreviousDockerfilePath()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await DeploymentJobRunnerBuildConfigSyncTests.Harness.CreateAsync(coolify, ServerAtItsOwnFolder);
        DetectionAnswers(harness, Bound(YemenHubShape(), "backend/src/YemenHub.Api"));
        SetUpUnitDockerfile(harness, new ServerDockerfileResult(
            "backend/src", "/Dockerfile", 8080, DockerfileProvisionOutcome.Created, CommitSha: "def456"));

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        harness.Dockerfiles.Verify(p => p.EnsureDockerfileForUnitAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<DeployableUnit>(), It.IsAny<RepositorySnapshot>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>(),
            (string?)null, It.IsAny<IReadOnlyCollection<string>?>(), It.IsAny<IReadOnlyList<DockerfileProcessStages.ProcessStage>?>()), Times.Once);
    }

    [Fact]
    public async Task RunAsync_WhenTheBoundPathDeclines_GeneratesNoDockerfile_AndTheDeployLogSaysWhy()
    {
        // Review finding on 1.16: a null from the bound path left "Building X from Y because ..." as
        // the last word in the user's log. It is still followed by why -- and now by nothing else: the
        // configured folders are no longer a second guess.
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await DeploymentJobRunnerBuildConfigSyncTests.Harness.CreateAsync(coolify, ServerAtItsOwnFolder);
        DetectionAnswers(harness, Bound(YemenHubShape(), "backend/src/YemenHub.Api"));
        harness.Dockerfiles
            .Setup(p => p.EnsureDockerfileForUnitAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<DeployableUnit>(), It.IsAny<RepositorySnapshot>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>(), It.IsAny<string?>(), It.IsAny<IReadOnlyCollection<string>?>(), It.IsAny<IReadOnlyList<DockerfileProcessStages.ProcessStage>?>()))
            .Callback<string, string, string, string, DeployableUnit, RepositorySnapshot, CancellationToken, Action<string>?, string?, IReadOnlyCollection<string>?, IReadOnlyList<DockerfileProcessStages.ProcessStage>?>(
                (_, _, _, _, _, _, _, declined, _, _, _) => declined?.Invoke("the snapshot holds no text for it"))
            .ReturnsAsync((ServerDockerfileResult?)null);

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        Assert.Single(await harness.LogLinesAsync(), l => l ==
            "No Dockerfile was generated: DeployAt could not build backend/src/YemenHub.Api/YemenHub.Api.csproj "
            + "from the detected project (the snapshot holds no text for it). The app builds with its current settings.");
        AssertTheBuildKeptItsCurrentSettings(coolify);
    }

    [Fact]
    public async Task RunAsync_WhenAUnitIsBoundButTheSnapshotIsMissing_TheReasonSaysThat_NotThatNothingWasBound()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await DeploymentJobRunnerBuildConfigSyncTests.Harness.CreateAsync(coolify, ServerAtItsOwnFolder);
        var bound = Bound(YemenHubShape(), "backend/src/YemenHub.Api");
        DetectionAnswers(harness, bound with { Snapshot = null });

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        var line = Assert.Single(await harness.LogLinesAsync(), l => l.StartsWith("No Dockerfile was generated", StringComparison.Ordinal));
        Assert.DoesNotContain("no deployable unit was bound", line);
        Assert.Contains("could not be read at the commit", line);
    }

    [Fact]
    public async Task RunAsync_ABuildContextDetectionCouldNotFullyRead_IsUsed_ButTheDeployLogWarns()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await DeploymentJobRunnerBuildConfigSyncTests.Harness.CreateAsync(coolify, ServerAtItsOwnFolder);
        DetectionAnswers(harness, Bound(YemenHubShape(), "backend/src/YemenHub.Api", unit => unit with
        {
            Build = unit.Build with
            {
                BuildContext = DetectedValue<string>.Detected("backend/src", 0.5,
                    new Evidence("backend/src/YemenHub.Api/YemenHub.Api.csproj",
                        "references '..\\Gone\\Gone.csproj', which DeployAI could not follow, so the build context may be too narrow",
                        "test", EvidenceTiers.ExplicitConfig))
            }
        }));
        SetUpUnitDockerfile(harness, new ServerDockerfileResult(
            "backend/src", "/Dockerfile", 8080, DockerfileProvisionOutcome.Created, CommitSha: "def456"));

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        var line = Assert.Single(await harness.LogLinesAsync(), l => l.StartsWith("Building ", StringComparison.Ordinal));
        Assert.Contains("could not follow", line);
        Assert.EndsWith("so the build may not see every project it needs.", line);
    }
    // Plan item 2.6: DeployAt injects PORT (and ASPNETCORE_HTTP_PORTS for .NET) equal to the port the
    // proxy routes to, and names a port the app actually took when it is not that one. A Node, Python
    // or Go app on another port was a healthy container behind a 502 with nothing said about why.

    private const string NodeServerOn3000 =
        """{"role":"server","framework":"node","rootDirectory":"api","ExposedPort":"3000"}""";

    private const string DotnetServerOn8080 =
        """{"role":"server","framework":"dotnet","rootDirectory":"api","ExposedPort":"8080"}""";

    private sealed class EnvStore
    {
        public List<ProviderEnvVar> Existing { get; } = [];
        public List<UpsertProviderEnvVarRequest> Upserts { get; } = [];
        public Mock<IProviderManagement> Management { get; } = new();
        public bool ListThrows { get; set; }

        public EnvStore()
        {
            Management.SetupGet(m => m.ProviderName).Returns(ProviderNameValues.Coolify);
            Management
                .Setup(m => m.ListEnvVarsAsync(It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns(() => ListThrows
                    ? Task.FromException<IReadOnlyList<ProviderEnvVar>>(new InvalidOperationException("Coolify said 500"))
                    : Task.FromResult<IReadOnlyList<ProviderEnvVar>>(Existing.ToList()));
            Management
                .Setup(m => m.UpsertEnvVarAsync(It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<UpsertProviderEnvVarRequest>(), It.IsAny<CancellationToken>()))
                .Returns((ProviderCredentials _, string _, UpsertProviderEnvVarRequest r, CancellationToken _) =>
                {
                    Upserts.Add(r);
                    return Task.FromResult(new ProviderEnvVar(Guid.NewGuid().ToString(), r.Key, r.Value, r.Type, r.Targets, false));
                });
        }

        public void Has(string key, string value) =>
            Existing.Add(new ProviderEnvVar(Guid.NewGuid().ToString(), key, value, ProviderEnvVarTypes.Plain, [], false));

        public void AttachTo(DeploymentJobRunnerBuildConfigSyncTests.Harness harness) =>
            harness.Management.Setup(f => f.GetManagement(It.IsAny<string>())).Returns(Management.Object);
    }

    /// <summary>The real provider, except the deploy streams the given lines and ends with the given status.</summary>
    private sealed class ScriptedDeploy(CoolifyProvider inner, DeploymentStatusKind status, params string[] lines) : IDeploymentProvider
    {
        public string ProviderName => inner.ProviderName;
        public string DisplayName => inner.DisplayName;
        public string ApiStyle => inner.ApiStyle;

        public Task<DeploymentResponse> TriggerDeploymentAsync(ProviderCredentials credentials, string providerProjectId, string branch, IReadOnlyDictionary<string, string> environment, CancellationToken cancellationToken) =>
            inner.TriggerDeploymentAsync(credentials, providerProjectId, branch, environment, cancellationToken);

        public Task<DeploymentStatus> GetStatusAsync(ProviderCredentials credentials, string deploymentId, CancellationToken cancellationToken) =>
            Task.FromResult(new DeploymentStatus(status, null, status == DeploymentStatusKind.Failed ? "Deployment failed." : null));

        public async IAsyncEnumerable<string> StreamLogsAsync(ProviderCredentials credentials, string deploymentId, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.CompletedTask;
            foreach (var line in lines)
            {
                yield return line;
            }
        }

        public Task<bool> ValidateCredentialsAsync(ProviderCredentials credentials, CancellationToken cancellationToken) =>
            inner.ValidateCredentialsAsync(credentials, cancellationToken);

        public Task<IReadOnlyList<ProviderProject>> ListProjectsAsync(ProviderCredentials credentials, CancellationToken cancellationToken) =>
            inner.ListProjectsAsync(credentials, cancellationToken);
    }

    private static void RuntimeSays(DeploymentJobRunnerBuildConfigSyncTests.Harness harness, params string[] lines) =>
        harness.Runtime
            .Setup(r => r.ScanAsync(It.IsAny<DeployTarget>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RuntimeExceptionScan([], false, null, ListeningPortCheck.Parse(lines)));

    [Fact]
    public async Task RunAsync_InjectsPort_WhenTheAppHasNone_WithTheRoutedPort()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await DeploymentJobRunnerBuildConfigSyncTests.Harness.CreateAsync(coolify, NodeServerOn3000);
        var env = new EnvStore();
        env.AttachTo(harness);

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        var port = Assert.Single(env.Upserts);
        Assert.Equal("PORT", port.Key);
        Assert.Equal("3000", port.Value);
        Assert.Equal(ProviderEnvVarTypes.Plain, port.Type);
    }

    [Fact]
    public async Task RunAsync_DoesNotOverwriteAPortTheUserSet_WhenItAgrees()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await DeploymentJobRunnerBuildConfigSyncTests.Harness.CreateAsync(coolify, NodeServerOn3000);
        var env = new EnvStore();
        env.Has("PORT", "3000");
        env.AttachTo(harness);

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        Assert.Empty(env.Upserts);
        Assert.DoesNotContain(await harness.LogLinesAsync(), l => l.StartsWith(ReleaseLogMarkers.PortMismatchPrefix, StringComparison.Ordinal));
    }

    [Fact]
    public async Task RunAsync_AUserPortThatDiffers_IsKept_AndNamedInTheLog()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await DeploymentJobRunnerBuildConfigSyncTests.Harness.CreateAsync(coolify, NodeServerOn3000);
        var env = new EnvStore();
        env.Has("PORT", "5000");
        env.AttachTo(harness);

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        Assert.Empty(env.Upserts);
        var lines = await harness.LogLinesAsync();
        Assert.Contains(lines, l => l ==
            "Port setting: this app's PORT setting is 5000 but DeployAt routes traffic to 3000; "
            + "the app will not be reachable unless they agree.");
        // Said before the build, from a setting the app may not read: not evidence of what it bound.
        Assert.DoesNotContain(lines, l => l.Contains(ReleaseLogMarkers.PortMismatchPrefix, StringComparison.Ordinal));
        Assert.Null(DeployTargetConfig.Parse((await harness.Db.DeployTargets.AsNoTracking().SingleAsync()).ConfigJson).ManagedPort);
    }

    [Fact]
    public async Task RunAsync_RecordsThePortItWrote()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await DeploymentJobRunnerBuildConfigSyncTests.Harness.CreateAsync(coolify, NodeServerOn3000);
        var env = new EnvStore();
        env.AttachTo(harness);

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        var stored = DeployTargetConfig.Parse((await harness.Db.DeployTargets.AsNoTracking().SingleAsync()).ConfigJson);
        Assert.Equal("3000", stored.ManagedPort);
        Assert.Equal("3000", stored.ExposedPort);
        Assert.Equal("api", stored.RootDirectory);
    }

    // The review's scenario: deploy 1 routed 3000 and wrote PORT=3000; the routed port then moved to
    // 8080 (a Dockerfile EXPOSE read per deploy, or a port changed in Settings). DeployAt's own PORT
    // was read as the user's, kept at 3000, and the app sat behind a 502 the log blamed on the user.
    [Fact]
    public async Task RunAsync_WhenTheRoutedPortMoved_MovesThePortItWroteItself()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await DeploymentJobRunnerBuildConfigSyncTests.Harness.CreateAsync(
            coolify,
            """{"role":"server","framework":"dotnet","rootDirectory":"api","ExposedPort":"8080","managedPort":"3000"}""");
        var env = new EnvStore();
        env.Has("PORT", "3000");
        env.Has("ASPNETCORE_HTTP_PORTS", "3000");
        env.AttachTo(harness);

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        Assert.Contains(env.Upserts, u => u.Key == "PORT" && u.Value == "8080");
        Assert.Contains(env.Upserts, u => u.Key == "ASPNETCORE_HTTP_PORTS" && u.Value == "8080");
        var lines = await harness.LogLinesAsync();
        Assert.DoesNotContain(lines, l => l.StartsWith("Port setting:", StringComparison.Ordinal));
        Assert.Contains(lines, l => l.StartsWith("PORT was 3000, set by DeployAt", StringComparison.Ordinal));
        var stored = DeployTargetConfig.Parse((await harness.Db.DeployTargets.AsNoTracking().SingleAsync()).ConfigJson);
        Assert.Equal("8080", stored.ManagedPort);
    }

    [Fact]
    public async Task RunAsync_WhenTheRoutedPortMoved_StillKeepsAPortTheUserSet()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await DeploymentJobRunnerBuildConfigSyncTests.Harness.CreateAsync(
            coolify,
            """{"role":"server","framework":"node","rootDirectory":"api","ExposedPort":"8080","managedPort":"3000"}""");
        var env = new EnvStore();
        env.Has("PORT", "5000");
        env.AttachTo(harness);

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        Assert.Empty(env.Upserts);
        Assert.Contains(await harness.LogLinesAsync(), l => l.StartsWith("Port setting: this app's PORT setting is 5000", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RunAsync_ADotnetServer_NamesAUserAspNetCoreHttpPortsThatDiffers()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await DeploymentJobRunnerBuildConfigSyncTests.Harness.CreateAsync(coolify, DotnetServerOn8080);
        var env = new EnvStore();
        env.Has("ASPNETCORE_HTTP_PORTS", "5000");
        env.AttachTo(harness);

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        Assert.Equal("PORT", Assert.Single(env.Upserts, u => u.Key != "AllowedHosts").Key);
        Assert.Contains(await harness.LogLinesAsync(), l => l ==
            "Port setting: this app's ASPNETCORE_HTTP_PORTS setting is 5000 but DeployAt routes traffic to 8080; "
            + "the app will not be reachable unless they agree.");
    }

    // The review's probe: a compile error on an app whose PORT differs was classified port_mismatch,
    // because the pre-build PORT warning carried the prefix the analyzer ranks above everything, and
    // the code_build fix flow was never offered.
    [Fact]
    public async Task RunAsync_ABuildErrorOnAnAppWithADifferingPort_IsStillACodeBuildFailure()
    {
        var coolify = new FakeCoolify(deploymentStatus: "failed");
        await using var harness = await DeploymentJobRunnerBuildConfigSyncTests.Harness.CreateAsync(
            coolify,
            NodeServerOn3000,
            provider => new ScriptedDeploy(provider, DeploymentStatusKind.Failed,
                "Running npm run build",
                "src/app/app.component.ts:12:5 - error TS2304: Cannot find name 'foo'.",
                "npm ERR! code ELIFECYCLE",
                "Build failed."));
        var env = new EnvStore();
        env.Has("PORT", "5000");
        env.AttachTo(harness);

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        harness.Db.ChangeTracker.Clear();
        var target = await harness.Db.DeploymentTargets.SingleAsync(t => t.Id == harness.DeploymentTargetId);
        var analysis = DeploymentFailureAnalysisJson.Parse(target.FailureAnalysisJson);
        Assert.NotNull(analysis);
        Assert.Equal(ReleaseFailureReason.CodeBuild, analysis!.Reason);
    }

    // Plan item 2.18 (2.1 open): the live FailureAnalysisReady broadcast carried category and summary
    // but not the reason, so the dashboard showed "migration failed" only after a page reload read it
    // from GET /api/deployments/{id}. The broadcast now carries the same snake_case value.
    [Fact]
    public async Task RunAsync_AFailedMigration_BroadcastsTheReasonWithTheFailureAnalysis()
    {
        var coolify = new FakeCoolify(deploymentStatus: "failed");
        await using var harness = await DeploymentJobRunnerBuildConfigSyncTests.Harness.CreateAsync(
            coolify,
            NodeServerOn3000,
            provider => new ScriptedDeploy(provider, DeploymentStatusKind.Failed,
                "Applying migration '20261201_AddEvents'.",
                ReleaseLogMarkers.MigrationFailed,
                "Container exited with code 1."));
        var proxy = new Mock<Microsoft.AspNetCore.SignalR.IClientProxy>();
        var sent = new List<(string Method, object?[] Args)>();
        proxy
            .Setup(p => p.SendCoreAsync(It.IsAny<string>(), It.IsAny<object?[]>(), It.IsAny<CancellationToken>()))
            .Callback((string method, object?[] args, CancellationToken _) => sent.Add((method, args)))
            .Returns(Task.CompletedTask);
        harness.Hub.Setup(h => h.Clients.Group(It.IsAny<string>())).Returns(proxy.Object);

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        var ready = Assert.Single(sent, s => s.Method == "FailureAnalysisReady");
        var payload = System.Text.Json.JsonSerializer.SerializeToElement(ready.Args[3]);
        Assert.True(payload.TryGetProperty("reason", out var reason), $"No reason in {payload}");
        Assert.Equal(ReleaseFailureReasonValues.MigrationFailed, reason.GetString());
    }

    // A website and a server on one Coolify share the provider name, which was all a live update carried:
    // the page marked both online when the first one was, and mixed their logs.
    [Fact]
    public async Task RunAsync_LiveUpdates_SayWhichTargetTheyAreAbout()
    {
        await using var harness = await DeploymentJobRunnerBuildConfigSyncTests.Harness.CreateAsync(
            new FakeCoolify(deploymentStatus: "failed"),
            NodeServerOn3000,
            provider => new ScriptedDeploy(provider, DeploymentStatusKind.Failed, "Build failed."));
        var proxy = new Mock<Microsoft.AspNetCore.SignalR.IClientProxy>();
        var sent = new List<(string Method, object?[] Args)>();
        proxy
            .Setup(p => p.SendCoreAsync(It.IsAny<string>(), It.IsAny<object?[]>(), It.IsAny<CancellationToken>()))
            .Callback((string method, object?[] args, CancellationToken _) => sent.Add((method, args)))
            .Returns(Task.CompletedTask);
        harness.Hub.Setup(h => h.Clients.Group(It.IsAny<string>())).Returns(proxy.Object);

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        var updates = sent.Where(s => s.Method is "StatusChanged" or "LogLine").ToList();
        Assert.Contains(updates, s => s.Method == "StatusChanged");
        Assert.Contains(updates, s => s.Method == "LogLine");
        Assert.All(updates, s => Assert.Contains(harness.DeploymentTargetId, s.Args.OfType<Guid>()));
    }

    // A RUN step that starts a test server during the build is not the app announcing its port: only a
    // release whose container started and never became healthy is read for one.
    [Fact]
    public async Task RunAsync_ABuildFailureWhoseBuildStartedAServer_IsNotAPortMismatch()
    {
        var coolify = new FakeCoolify(deploymentStatus: "failed");
        await using var harness = await DeploymentJobRunnerBuildConfigSyncTests.Harness.CreateAsync(
            coolify,
            NodeServerOn3000,
            provider => new ScriptedDeploy(provider, DeploymentStatusKind.Failed,
                "#12 [build 6/7] RUN npm test",
                "#12 Test server listening on port 45123",
                "#12 FAIL src/app.test.ts",
                "src/app.ts:4:1 - error TS2304: Cannot find name 'bar'.",
                "Build failed."));

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        Assert.DoesNotContain(await harness.LogLinesAsync(), l => l.StartsWith(ReleaseLogMarkers.PortMismatchPrefix, StringComparison.Ordinal));
        harness.Db.ChangeTracker.Clear();
        var target = await harness.Db.DeploymentTargets.SingleAsync(t => t.Id == harness.DeploymentTargetId);
        Assert.Equal(ReleaseFailureReason.CodeBuild, DeploymentFailureAnalysisJson.Parse(target.FailureAnalysisJson)!.Reason);
    }

    [Fact]
    public async Task RunAsync_ADotnetServer_AlsoGetsAspNetCoreHttpPorts()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await DeploymentJobRunnerBuildConfigSyncTests.Harness.CreateAsync(coolify, DotnetServerOn8080);
        var env = new EnvStore();
        env.AttachTo(harness);

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        Assert.Contains(env.Upserts, u => u.Key == "PORT" && u.Value == "8080");
        Assert.Contains(env.Upserts, u => u.Key == "ASPNETCORE_HTTP_PORTS" && u.Value == "8080");
    }

    [Fact]
    public async Task RunAsync_ADotnetServer_KeepsTheUsersAspNetCoreHttpPorts()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await DeploymentJobRunnerBuildConfigSyncTests.Harness.CreateAsync(coolify, DotnetServerOn8080);
        var env = new EnvStore();
        env.Has("ASPNETCORE_HTTP_PORTS", "8080");
        env.AttachTo(harness);

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        Assert.Equal("PORT", Assert.Single(env.Upserts, u => u.Key != "AllowedHosts").Key);
    }

    [Theory]
    [InlineData("""{"role":"server","composeFileLocation":"docker-compose.coolify.yml","ExposedPort":"3000"}""")]
    [InlineData("""{"role":"website","framework":"static","outputDirectory":"public","ExposedPort":"80"}""")]
    [InlineData("""{"role":"server","framework":"node","rootDirectory":"api"}""")]
    public async Task RunAsync_ComposeStaticOrUnroutedApps_GetNoPort(string config)
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await DeploymentJobRunnerBuildConfigSyncTests.Harness.CreateAsync(coolify, config);
        var env = new EnvStore();
        env.AttachTo(harness);

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        Assert.Empty(env.Upserts);
    }

    // A detected unit that builds with Coolify's static pack serves nginx on its own port: nothing of
    // the app's listens, so no PORT. The unit's pack is what the sync sends, whatever the fields say.
    [Theory]
    [InlineData("static", null)]
    [InlineData("nixpacks", 3000)]
    [InlineData("dockerfile", 3000)]
    public void RoutedPortOf_FollowsTheBuildPackTheSyncSends(string buildPack, int? expected)
    {
        var sent = new UpdateProviderApplicationConfigRequest(
            "node", RootDirectory: "/api", BuildCommand: "npm run build", CoolifyBuildPack: buildPack, ExposedPort: "3000");

        Assert.Equal(expected, DeploymentJobRunner.RoutedPortOf(sent));
    }

    [Fact]
    public async Task RunAsync_WhenTheEnvironmentCannotBeRead_TheDeployStillSucceeds()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await DeploymentJobRunnerBuildConfigSyncTests.Harness.CreateAsync(coolify, NodeServerOn3000);
        var env = new EnvStore { ListThrows = true };
        env.AttachTo(harness);

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        harness.Db.ChangeTracker.Clear();
        var target = await harness.Db.DeploymentTargets.SingleAsync(t => t.Id == harness.DeploymentTargetId);
        Assert.Equal(DeploymentStatuses.Success, target.Status);
        Assert.Empty(env.Upserts);
        // The PORT step's own read: once for it, besides whatever else reads the environment.
        env.Management.Verify(m => m.ListEnvVarsAsync(It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.AtLeastOnce);
    }

    [Fact]
    public async Task RunAsync_AFailedDeployWhoseAppListensElsewhere_NamesThePort_AndTheReasonIsPortMismatch()
    {
        var coolify = new FakeCoolify(deploymentStatus: "failed");
        await using var harness = await DeploymentJobRunnerBuildConfigSyncTests.Harness.CreateAsync(
            coolify,
            NodeServerOn3000,
            provider => new ScriptedDeploy(provider, DeploymentStatusKind.Failed,
                "Starting container.",
                "INFO:     Uvicorn running on http://0.0.0.0:8000 (Press CTRL+C to quit)",
                ReleaseLogMarkers.CoolifyNeverHealthy));

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        Assert.Contains(await harness.LogLinesAsync(), l => l ==
            $"{ReleaseLogMarkers.PortMismatchPrefix} the app listens on port 8000 but DeployAt routes to 3000. "
            + "Make it listen on $PORT (3000), or change the port in Settings.");

        harness.Db.ChangeTracker.Clear();
        var target = await harness.Db.DeploymentTargets.SingleAsync(t => t.Id == harness.DeploymentTargetId);
        var analysis = DeploymentFailureAnalysisJson.Parse(target.FailureAnalysisJson);
        Assert.NotNull(analysis);
        Assert.Equal(ReleaseFailureReason.PortMismatch, analysis!.Reason);
    }

    /// <summary>
    /// The Next.js test app (2026-12-15) refused to start without SESSION_SECRET. Coolify's health gate rolled
    /// the release back before DeployAt read the container, so it ended a plain "Failed"; its own words were
    /// in the deploy log all along.
    /// </summary>
    [Fact]
    public async Task RunAsync_AReleaseThatNeverBecameHealthyBecauseSettingsAreMissing_NeedsSettings()
    {
        var coolify = new FakeCoolify(deploymentStatus: "failed");
        await using var harness = await DeploymentJobRunnerBuildConfigSyncTests.Harness.CreateAsync(
            coolify,
            NodeServerOn3000,
            provider => new ScriptedDeploy(provider, DeploymentStatusKind.Failed,
                "Starting container.",
                "missing required environment variable: SESSION_SECRET",
                "missing required environment variable: SESSION_SECRET",
                ReleaseLogMarkers.CoolifyNeverHealthy));

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        var line = Assert.Single(await harness.LogLinesAsync(), l => l.StartsWith(ReleaseLogMarkers.NeedsSettingsPrefix, StringComparison.Ordinal));
        Assert.Contains("SESSION_SECRET", line);
        harness.Db.ChangeTracker.Clear();
        var target = await harness.Db.DeploymentTargets.SingleAsync(t => t.Id == harness.DeploymentTargetId);
        Assert.Equal(DeploymentStatuses.NeedsSettings, target.Status);
    }

    /// <summary>
    /// Coolify called the Next.js test app's deploy finished although its new container never became healthy
    /// and was rolled back, with no old one to fall back to (2026-12-15): DeployAt said success and the site
    /// served "Site not available".
    /// </summary>
    [Fact]
    public async Task RunAsync_AFinishedDeployWhoseNewContainerWasRolledBack_IsNotASuccess()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await DeploymentJobRunnerBuildConfigSyncTests.Harness.CreateAsync(
            coolify,
            NodeServerOn3000,
            provider => new ScriptedDeploy(provider, DeploymentStatusKind.Success,
                "Starting container.",
                "Error: listen EADDRINUSE",
                ReleaseLogMarkers.CoolifyNeverHealthy + ", rolling back to the old container.",
                "Rolling update completed."));

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        harness.Db.ChangeTracker.Clear();
        var target = await harness.Db.DeploymentTargets.SingleAsync(t => t.Id == harness.DeploymentTargetId);
        Assert.Equal(DeploymentStatuses.Failed, target.Status);
    }

    [Fact]
    public async Task RunAsync_AFinishedDeployRolledBackForAMissingSetting_NeedsSettings()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await DeploymentJobRunnerBuildConfigSyncTests.Harness.CreateAsync(
            coolify,
            NodeServerOn3000,
            provider => new ScriptedDeploy(provider, DeploymentStatusKind.Success,
                "missing required environment variable: SESSION_SECRET",
                ReleaseLogMarkers.CoolifyNeverHealthy + ", rolling back to the old container.",
                "Rolling update completed."));

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        harness.Db.ChangeTracker.Clear();
        var target = await harness.Db.DeploymentTargets.SingleAsync(t => t.Id == harness.DeploymentTargetId);
        Assert.Equal(DeploymentStatuses.NeedsSettings, target.Status);
        Assert.Contains(await harness.LogLinesAsync(), l => l.StartsWith(ReleaseLogMarkers.NeedsSettingsPrefix, StringComparison.Ordinal) && l.Contains("SESSION_SECRET"));
    }

    [Fact]
    public async Task RunAsync_ABuildThatFailsNamingAVariable_StaysFailed()
    {
        // A build step's output is not the app talking: only a release that started and never became
        // healthy is read for missing settings.
        var coolify = new FakeCoolify(deploymentStatus: "failed");
        await using var harness = await DeploymentJobRunnerBuildConfigSyncTests.Harness.CreateAsync(
            coolify,
            NodeServerOn3000,
            provider => new ScriptedDeploy(provider, DeploymentStatusKind.Failed,
                "#8 12.1 missing required environment variable: SESSION_SECRET",
                "ERROR: failed to build"));

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        harness.Db.ChangeTracker.Clear();
        var target = await harness.Db.DeploymentTargets.SingleAsync(t => t.Id == harness.DeploymentTargetId);
        Assert.Equal(DeploymentStatuses.Failed, target.Status);
    }

    [Fact]
    public async Task RunAsync_ASuccessfulDeployOnLoopbackOnly_SaysTheProxyCannotReachIt()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await DeploymentJobRunnerBuildConfigSyncTests.Harness.CreateAsync(coolify, NodeServerOn3000);
        RuntimeSays(harness, "INFO:     Uvicorn running on http://127.0.0.1:3000");

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        Assert.Contains(await harness.LogLinesAsync(), l => l ==
            $"{ReleaseLogMarkers.PortMismatchPrefix} the app listens only on 127.0.0.1:3000, which the proxy cannot reach. "
            + "Make it listen on 0.0.0.0.");
        // The after-deploy scan is reused: one read before the deploy and one after, never a third.
        harness.Runtime.Verify(r => r.ScanAsync(It.IsAny<DeployTarget>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task RunAsync_ASuccessfulDeployOnTheRoutedPort_SaysNothingAboutPorts()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await DeploymentJobRunnerBuildConfigSyncTests.Harness.CreateAsync(coolify, NodeServerOn3000);
        RuntimeSays(harness, "Server listening on port 3000");

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        Assert.DoesNotContain(await harness.LogLinesAsync(), l => l.StartsWith(ReleaseLogMarkers.PortMismatchPrefix, StringComparison.Ordinal));
    }

    // Plan item 4.35. With its health check off, Coolify answers "finished" once the new container is
    // started, whatever it does next; a crash-looping release was recorded as live and promoted.
    [Fact]
    public async Task RunAsync_AFinishedDeployWhoseAppCrashLoops_FailsAsCrashLoop_AndSaysSoInPlainWords()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished")
        {
            ApplicationExtraJson =
                $$"""
                "status":"restarting:unknown","restart_count":7,"last_restart_type":"crash",
                "last_restart_at":"{{DateTimeOffset.UtcNow.AddMinutes(5):O}}","max_restart_count":10,"restart_limit_reached":true
                """
        };
        await using var harness = await DeploymentJobRunnerBuildConfigSyncTests.Harness.CreateAsync(coolify, NodeServerOn3000);
        harness.Runner.ContainerSettleDelay = TimeSpan.Zero;

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        Assert.Contains(await harness.LogLinesAsync(), l => l.StartsWith(
            $"{ReleaseLogMarkers.CrashLoopPrefix} the app crashed and restarted 7 times; Coolify stopped it after its restart limit of 10.",
            StringComparison.Ordinal));
        harness.Db.ChangeTracker.Clear();
        var target = await harness.Db.DeploymentTargets.SingleAsync(t => t.Id == harness.DeploymentTargetId);
        Assert.Equal(DeploymentStatuses.Failed, target.Status);
        Assert.Equal(ReleaseFailureReason.CrashLoop, DeploymentFailureAnalysisJson.Parse(target.FailureAnalysisJson)!.Reason);
    }

    /// <summary>
    /// A Go test app that refused to start without ADMIN_EMAIL and ADMIN_PASSWORD (2026-12-15) ended as a plain
    /// "Failed" with the reason nine lines down the log. Nothing in its code or build was wrong: the user had
    /// only to add two settings, so the release says that, by name, instead of failing.
    /// </summary>
    [Fact]
    public async Task RunAsync_AnAppThatStopsBecauseItsSettingsAreMissing_NeedsSettings_NotFailed()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished")
        {
            ApplicationExtraJson =
                $$"""
                "status":"restarting:unknown","restart_count":7,"last_restart_type":"crash",
                "last_restart_at":"{{DateTimeOffset.UtcNow.AddMinutes(5):O}}","max_restart_count":10,"restart_limit_reached":true
                """,
            RuntimeOutput =
                "2026/12/15 14:29:52 missing required environment variable: ADMIN_EMAIL\n"
                + "2026/12/15 14:30:19 missing required environment variable: ADMIN_PASSWORD\n"
        };
        await using var harness = await DeploymentJobRunnerBuildConfigSyncTests.Harness.CreateAsync(coolify, NodeServerOn3000);
        harness.Runner.ContainerSettleDelay = TimeSpan.Zero;

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        var line = Assert.Single(await harness.LogLinesAsync(), l => l.StartsWith(ReleaseLogMarkers.NeedsSettingsPrefix, StringComparison.Ordinal));
        Assert.Contains("ADMIN_EMAIL", line, StringComparison.Ordinal);
        Assert.Contains("ADMIN_PASSWORD", line, StringComparison.Ordinal);
        harness.Db.ChangeTracker.Clear();
        var target = await harness.Db.DeploymentTargets.SingleAsync(t => t.Id == harness.DeploymentTargetId);
        Assert.Equal(DeploymentStatuses.NeedsSettings, target.Status);
        var deployment = await harness.Db.Deployments.SingleAsync(d => d.Id == target.DeploymentId);
        Assert.Equal(DeploymentStatuses.NeedsSettings, deployment.Status);
    }

    /// <summary>
    /// The Go test app's second deploy reused its image, so Coolify answered "finished" seconds after the
    /// container started; it had crashed twice by then, under the three that make a crash loop, and the
    /// release was called live while it went on restarting (2026-12-15). A reading that shows the app still
    /// restarting is read again after the settle delay, like a bad one.
    /// </summary>
    [Fact]
    public async Task RunAsync_AnAppStillRestartingAtTheFirstReading_IsReadAgain_AndItsCrashLoopIsCaught()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished")
        {
            RuntimeOutput = "missing required environment variable: ADMIN_EMAIL\n"
        };
        var soon = DateTimeOffset.UtcNow.AddMinutes(5).ToString("O");
        coolify.ApplicationExtraJsonAfterDeploy.Add($$"""
            "status":"restarting:unknown","restart_count":2,"last_restart_type":"crash","last_restart_at":"{{soon}}","restart_limit_reached":false
            """);
        coolify.ApplicationExtraJsonAfterDeploy.Add($$"""
            "status":"restarting:unknown","restart_count":6,"last_restart_type":"crash","last_restart_at":"{{soon}}","restart_limit_reached":false
            """);
        await using var harness = await DeploymentJobRunnerBuildConfigSyncTests.Harness.CreateAsync(coolify, NodeServerOn3000);
        harness.Runner.ContainerSettleDelay = TimeSpan.Zero;

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        harness.Db.ChangeTracker.Clear();
        var target = await harness.Db.DeploymentTargets.SingleAsync(t => t.Id == harness.DeploymentTargetId);
        Assert.Equal(DeploymentStatuses.NeedsSettings, target.Status);
        Assert.Contains(await harness.LogLinesAsync(), l => l.StartsWith(ReleaseLogMarkers.NeedsSettingsPrefix, StringComparison.Ordinal));
    }

    [Fact]
    public async Task RunAsync_AFinishedDeployWhoseAppExited_FailsAsEarlyExit()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished")
        {
            ApplicationExtraJson = """ "status":"exited","restart_count":0,"max_restart_count":0,"restart_limit_reached":false """
        };
        await using var harness = await DeploymentJobRunnerBuildConfigSyncTests.Harness.CreateAsync(coolify, NodeServerOn3000);
        harness.Runner.ContainerSettleDelay = TimeSpan.Zero;

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        Assert.Contains(await harness.LogLinesAsync(), l => l.StartsWith(ReleaseLogMarkers.EarlyExitPrefix, StringComparison.Ordinal));
        harness.Db.ChangeTracker.Clear();
        var target = await harness.Db.DeploymentTargets.SingleAsync(t => t.Id == harness.DeploymentTargetId);
        Assert.Equal(DeploymentStatuses.Failed, target.Status);
        Assert.Equal(ReleaseFailureReason.EarlyExit, DeploymentFailureAnalysisJson.Parse(target.FailureAnalysisJson)!.Reason);
    }

    [Fact]
    public async Task RunAsync_AFinishedDeployWhoseAppRuns_StaysSuccessful_AndSaysNothingAboutCrashes()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished")
        {
            ApplicationExtraJson = """ "status":"running:healthy","restart_count":0,"max_restart_count":10,"restart_limit_reached":false """
        };
        await using var harness = await DeploymentJobRunnerBuildConfigSyncTests.Harness.CreateAsync(coolify, NodeServerOn3000);
        harness.Runner.ContainerSettleDelay = TimeSpan.Zero;

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        var lines = await harness.LogLinesAsync();
        Assert.DoesNotContain(lines, l => l.StartsWith(ReleaseLogMarkers.CrashLoopPrefix, StringComparison.Ordinal)
                                          || l.StartsWith(ReleaseLogMarkers.EarlyExitPrefix, StringComparison.Ordinal)
                                          || l.Contains("container restarts", StringComparison.Ordinal));
        harness.Db.ChangeTracker.Clear();
        var target = await harness.Db.DeploymentTargets.SingleAsync(t => t.Id == harness.DeploymentTargetId);
        Assert.Equal(DeploymentStatuses.Success, target.Status);
    }

    // Coolify refreshes status on its own schedule: a first read can still say "exited" from before
    // the new container started. One bad reading must not fail a good release.
    [Fact]
    public async Task RunAsync_ABadFirstReadingThatTheSecondDoesNotConfirm_KeepsTheDeploySuccessful()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        coolify.ApplicationExtraJsonAfterDeploy.Add(""" "status":"exited","restart_count":0,"restart_limit_reached":false """);
        coolify.ApplicationExtraJsonAfterDeploy.Add(""" "status":"running:healthy","restart_count":0,"restart_limit_reached":false """);
        await using var harness = await DeploymentJobRunnerBuildConfigSyncTests.Harness.CreateAsync(coolify, NodeServerOn3000);
        harness.Runner.ContainerSettleDelay = TimeSpan.Zero;

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        Assert.DoesNotContain(await harness.LogLinesAsync(), l => l.StartsWith(ReleaseLogMarkers.EarlyExitPrefix, StringComparison.Ordinal));
        harness.Db.ChangeTracker.Clear();
        var target = await harness.Db.DeploymentTargets.SingleAsync(t => t.Id == harness.DeploymentTargetId);
        Assert.Equal(DeploymentStatuses.Success, target.Status);
    }

    // An older Coolify: the deploy stands, and the log says the check could not be made.
    [Fact]
    public async Task RunAsync_ACoolifyThatReportsNoRestarts_StaysSuccessful_AndSaysItCouldNotCheck()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished") { ApplicationExtraJson = """ "status":"running" """ };
        await using var harness = await DeploymentJobRunnerBuildConfigSyncTests.Harness.CreateAsync(coolify, NodeServerOn3000);
        harness.Runner.ContainerSettleDelay = TimeSpan.Zero;

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        Assert.Contains(
            "This Coolify version does not report container restarts, so DeployAt could not check whether the app is crash-looping.",
            await harness.LogLinesAsync());
        harness.Db.ChangeTracker.Clear();
        var target = await harness.Db.DeploymentTargets.SingleAsync(t => t.Id == harness.DeploymentTargetId);
        Assert.Equal(DeploymentStatuses.Success, target.Status);
    }

    // Plan item 4.37: the first minutes of the new container's output are kept in the deploy log by a
    // follow-up job, so the deploy is marked live without waiting minutes for it.
    [Fact]
    public async Task RunAsync_AFinishedCoolifyDeploy_HandsTheRuntimeLogCaptureToAFollowUpJob_AfterItsStatusIsSaved()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished")
        {
            ApplicationExtraJson = """ "status":"running:healthy","restart_count":0,"max_restart_count":10,"restart_limit_reached":false """
        };
        await using var harness = await DeploymentJobRunnerBuildConfigSyncTests.Harness.CreateAsync(coolify, NodeServerOn3000);
        harness.Runner.ContainerSettleDelay = TimeSpan.Zero;
        string? statusWhenEnqueued = null;
        harness.BackgroundJobs
            .Setup(c => c.Create(It.Is<Job>(j => j.Type == typeof(RuntimeLogCaptureJob)), It.IsAny<IState>()))
            .Callback(() =>
            {
                using var reader = new DeployAI.Data.DeployAIDbContext(
                    new DbContextOptionsBuilder<DeployAI.Data.DeployAIDbContext>()
                        .UseSqlite(harness.Db.Database.GetDbConnection())
                        .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.CoreEventId.ManyServiceProvidersCreatedWarning))
                        .Options);
                statusWhenEnqueued = reader.DeploymentTargets.AsNoTracking().Single(t => t.Id == harness.DeploymentTargetId).Status;
            })
            .Returns("job-1");

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        harness.BackgroundJobs.Verify(c => c.Create(
            It.Is<Job>(j => j.Type == typeof(RuntimeLogCaptureJob) && (Guid)j.Args[0] == harness.DeploymentTargetId),
            It.IsAny<EnqueuedState>()), Times.Once);
        Assert.Equal(DeploymentStatuses.Success, statusWhenEnqueued);
    }

    // A crash-looping release is exactly the one whose output is worth keeping.
    [Fact]
    public async Task RunAsync_AFinishedDeployWhoseAppCrashLoops_StillCapturesItsRuntimeLog()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished")
        {
            ApplicationExtraJson =
                $$"""
                "status":"restarting:unknown","restart_count":7,"last_restart_type":"crash",
                "last_restart_at":"{{DateTimeOffset.UtcNow.AddMinutes(5):O}}","max_restart_count":10,"restart_limit_reached":true
                """
        };
        await using var harness = await DeploymentJobRunnerBuildConfigSyncTests.Harness.CreateAsync(coolify, NodeServerOn3000);
        harness.Runner.ContainerSettleDelay = TimeSpan.Zero;

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        harness.BackgroundJobs.Verify(c => c.Create(
            It.Is<Job>(j => j.Type == typeof(RuntimeLogCaptureJob)), It.IsAny<IState>()), Times.Once);
    }

    // A failed build ran no new container; reading /logs now would read the old one and file its
    // output under this release.
    [Fact]
    public async Task RunAsync_AFailedCoolifyDeploy_DoesNotCaptureTheOldContainersLog()
    {
        var coolify = new FakeCoolify(deploymentStatus: "failed");
        await using var harness = await DeploymentJobRunnerBuildConfigSyncTests.Harness.CreateAsync(coolify, NodeServerOn3000);
        harness.Runner.ContainerSettleDelay = TimeSpan.Zero;

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        harness.BackgroundJobs.Verify(c => c.Create(
            It.Is<Job>(j => j.Type == typeof(RuntimeLogCaptureJob)), It.IsAny<IState>()), Times.Never);
    }

    // Plan item 3.36: a database the user asked for is ensured on every Coolify server deploy, before
    // the reference write, so ${{mysql.*}} resolves against a datastore that exists by then.
    [Fact]
    public async Task RunAsync_ACoolifyServerDeploy_EnsuresRequestedDatastores_BeforeTheReferenceWrite_AndLogsWhatItCreated()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await DeploymentJobRunnerBuildConfigSyncTests.Harness.CreateAsync(coolify, NodeServerOn3000, withService: true);
        var order = new List<string>();
        harness.RequestedDatastores
            .Setup(d => d.EnsureRequestedAsync(It.IsAny<Project>(), It.IsAny<CancellationToken>()))
            .Callback(() => order.Add("ensure"))
            .ReturnsAsync(["Created the MySQL database 'mysql' (version 8.4) on Coolify."]);
        harness.EnvWriter
            .Setup(w => w.WriteAsync(It.IsAny<Project>(), It.IsAny<DeployTarget>(), It.IsAny<Deployment>(), It.IsAny<ProviderCredentials>(), It.IsAny<CancellationToken>()))
            .Callback(() => order.Add("write"))
            .ReturnsAsync(new ServiceEnvWriteResult(false, []));

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        Assert.Contains("Created the MySQL database 'mysql' (version 8.4) on Coolify.", await harness.LogLinesAsync());
        Assert.Equal(["ensure", "write"], order);
    }

    internal static IAppReconcileService NoReconcile()
    {
        var reconcile = new Mock<IAppReconcileService>();
        reconcile
            .Setup(r => r.ReconcileAsync(It.IsAny<Project>(), It.IsAny<AppModelSyncResult>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AppReconcileResult([], []));
        return reconcile.Object;
    }

    private static IAppModelService NoAppModelChanges()
    {
        var appModel = new Mock<IAppModelService>();
        appModel
            .Setup(a => a.EnsureAsync(It.IsAny<Project>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AppModelSyncResult([], 0, []));
        return appModel.Object;
    }

    // Plan item 4.4: every deploy is an immutable service release (DD-8). The run records where the
    // release got to, what it pushed (settings, environment, image), and moves the deploy target's
    // pointer only when the release went live.

    private static async Task<Guid> SeedLiveReleaseAsync(DeploymentJobRunnerBuildConfigSyncTests.Harness harness)
    {
        harness.Db.ChangeTracker.Clear();
        var deployTarget = await harness.Db.DeployTargets.SingleAsync();
        var deployment = new Deployment
        {
            Id = Guid.NewGuid(),
            ProjectId = deployTarget.ProjectId,
            Branch = "main",
            Status = DeploymentStatuses.Success,
            CreatedAt = DateTimeOffset.UtcNow.AddHours(-1)
        };
        var previous = new DeploymentTarget
        {
            Id = Guid.NewGuid(),
            DeploymentId = deployment.Id,
            DeployTargetId = deployTarget.Id,
            ProviderName = ProviderNameValues.Coolify,
            Status = DeploymentStatuses.Success,
            Stage = ServiceReleaseStageValues.Live
        };
        harness.Db.AddRange(deployment, previous);
        await harness.Db.SaveChangesAsync();
        deployTarget.CurrentReleaseId = previous.Id;
        await harness.Db.SaveChangesAsync();
        harness.Db.ChangeTracker.Clear();
        return previous.Id;
    }

    [Fact]
    public async Task RunAsync_ASuccessfulCoolifyRelease_GoesLive_MovesThePointer_AndKeepsItsFingerprint()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await DeploymentJobRunnerBuildConfigSyncTests.Harness.CreateAsync(coolify, NodeServerOn3000);
        var env = new EnvStore();
        env.Has("DATABASE_URL", "postgres://db/app");
        env.Has("FEATURE_X", "on");
        env.AttachTo(harness);
        var previous = await SeedLiveReleaseAsync(harness);

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        harness.Db.ChangeTracker.Clear();
        var release = await harness.Db.DeploymentTargets.SingleAsync(t => t.Id == harness.DeploymentTargetId);
        Assert.Equal(DeploymentStatuses.Success, release.Status);
        Assert.Equal(ServiceReleaseStageValues.Live, release.Stage);
        Assert.Equal(release.Id, (await harness.Db.DeployTargets.SingleAsync()).CurrentReleaseId);
        Assert.Equal(ServiceReleaseStageValues.Replaced,
            (await harness.Db.DeploymentTargets.SingleAsync(t => t.Id == previous)).Stage);
        Assert.StartsWith("sha256:", release.SettingsHash);
        Assert.Equal(ReleaseFingerprint.EnvHash(new Dictionary<string, string>
        {
            ["DATABASE_URL"] = "postgres://db/app",
            ["FEATURE_X"] = "on"
        }), release.EnvHash);
        Assert.Equal($"{DeploymentJobRunnerBuildConfigSyncTests.AppUuid}:abc123", release.ImageTag);
        Assert.NotNull(release.EnvSnapshotEncrypted);
        var snapshot = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(
            System.Text.Encoding.UTF8.GetString(release.EnvSnapshotEncrypted!));
        Assert.Equal(new Dictionary<string, string>
        {
            ["DATABASE_URL"] = "postgres://db/app",
            ["FEATURE_X"] = "on"
        }, snapshot);
        Assert.Null(release.FailureReason);
    }

    [Fact]
    public async Task RunAsync_ANeverHealthyRelease_LeavesTheOldPointer_AndRecordsWhy()
    {
        var coolify = new FakeCoolify(deploymentStatus: "failed");
        await using var harness = await DeploymentJobRunnerBuildConfigSyncTests.Harness.CreateAsync(
            coolify,
            NodeServerOn3000,
            provider => new ScriptedDeploy(provider, DeploymentStatusKind.Failed,
                "Rolling update started.",
                "Waiting for healthcheck to pass on the new container.",
                "New container is not healthy, rolling back to the old container."));
        var env = new EnvStore();
        env.AttachTo(harness);
        var previous = await SeedLiveReleaseAsync(harness);

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        harness.Db.ChangeTracker.Clear();
        var release = await harness.Db.DeploymentTargets.SingleAsync(t => t.Id == harness.DeploymentTargetId);
        Assert.Equal(DeploymentStatuses.Failed, release.Status);
        Assert.Equal(ServiceReleaseStageValues.Failed, release.Stage);
        Assert.Equal(ReleaseFailureReasonValues.NeverHealthy, release.FailureReason);
        Assert.Equal(previous, (await harness.Db.DeployTargets.SingleAsync()).CurrentReleaseId);
        Assert.Equal(ServiceReleaseStageValues.Live,
            (await harness.Db.DeploymentTargets.SingleAsync(t => t.Id == previous)).Stage);
    }

    [Fact]
    public async Task RunAsync_WhenTheEnvironmentCannotBeRead_StillDeploys_AndSaysSo()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await DeploymentJobRunnerBuildConfigSyncTests.Harness.CreateAsync(coolify, NodeServerOn3000);
        var env = new EnvStore { ListThrows = true };
        env.AttachTo(harness);

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        harness.Db.ChangeTracker.Clear();
        var release = await harness.Db.DeploymentTargets.SingleAsync(t => t.Id == harness.DeploymentTargetId);
        Assert.Equal(DeploymentStatuses.Success, release.Status);
        Assert.Equal(ServiceReleaseStageValues.Live, release.Stage);
        Assert.Null(release.EnvHash);
        Assert.Null(release.EnvSnapshotEncrypted);
        Assert.StartsWith("sha256:", release.SettingsHash);
        Assert.Contains(await harness.LogLinesAsync(), l => l ==
            "Could not read this app's settings to keep with this release, so going back to it will reuse the settings it has then.");
    }

    [Fact]
    public async Task RunAsync_AnEnvironmentWithAHiddenValue_IsTreatedAsUnread_NotAsASnapshotMissingThatKey()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await DeploymentJobRunnerBuildConfigSyncTests.Harness.CreateAsync(coolify, NodeServerOn3000);
        var env = new EnvStore();
        env.Has("FEATURE_X", "on");
        env.Existing.Add(new ProviderEnvVar(Guid.NewGuid().ToString(), "API_SECRET", null, ProviderEnvVarTypes.Plain, [], true));
        env.AttachTo(harness);

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        harness.Db.ChangeTracker.Clear();
        var release = await harness.Db.DeploymentTargets.SingleAsync(t => t.Id == harness.DeploymentTargetId);
        Assert.Equal(DeploymentStatuses.Success, release.Status);
        Assert.Null(release.EnvHash);
        Assert.Null(release.EnvSnapshotEncrypted);
        Assert.Contains(await harness.LogLinesAsync(), l => l ==
            "Could not read this app's settings to keep with this release, so going back to it will reuse the settings it has then.");
    }

    [Fact]
    public async Task RunAsync_WhenTheLedgerCannotBeWritten_TheDeployStillSucceeds()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await DeploymentJobRunnerBuildConfigSyncTests.Harness.CreateAsync(
            coolify, NodeServerOn3000, releaseLedger: _ => new ThrowingLedger());
        var env = new EnvStore();
        env.AttachTo(harness);

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        harness.Db.ChangeTracker.Clear();
        var release = await harness.Db.DeploymentTargets.SingleAsync(t => t.Id == harness.DeploymentTargetId);
        Assert.Equal(DeploymentStatuses.Success, release.Status);
    }

    // Plan item 4.9: GitHub is told a release started when the run's first target starts, and how it
    // ended once the run finalizes, carrying the GitHub deployment id from one to the other.

    /// <summary>Adds a second deployable target, configured after the harness's own, to the harness's deployment.</summary>
    private static async Task<Guid> AddSecondTargetAsync(DeploymentJobRunnerBuildConfigSyncTests.Harness harness)
    {
        var first = await harness.Db.DeploymentTargets.Include(t => t.DeployTarget)
            .SingleAsync(t => t.Id == harness.DeploymentTargetId);
        var deployTarget = new DeployTarget
        {
            Id = Guid.NewGuid(),
            ProjectId = first.DeployTarget.ProjectId,
            ProviderName = ProviderNameValues.Coolify,
            CredentialId = first.DeployTarget.CredentialId,
            ProviderProjectId = DeploymentJobRunnerBuildConfigSyncTests.AppUuid,
            ConfigJson = NodeServerOn3000,
            CreatedAt = first.DeployTarget.CreatedAt.AddMinutes(1)
        };
        harness.Db.DeployTargets.Add(deployTarget);
        var second = new DeploymentTarget
        {
            Id = Guid.NewGuid(),
            DeploymentId = first.DeploymentId,
            DeployTargetId = deployTarget.Id,
            ProviderName = ProviderNameValues.Coolify
        };
        harness.Db.DeploymentTargets.Add(second);
        await harness.Db.SaveChangesAsync();
        harness.Db.ChangeTracker.Clear();
        return second.Id;
    }

    /// <summary>
    /// D-G (plan 4.10): a removal now keeps the target's row, so a run queued just before the app was
    /// removed no longer disappears with it. Hidden by the query filter, it would have stayed pending and
    /// held its deployment in progress for good.
    /// </summary>
    [Fact]
    public async Task RunAsync_ARunQueuedBeforeItsAppWasRemoved_IsSkippedWithItsReason_AndNothingIsSentToCoolify()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await DeploymentJobRunnerBuildConfigSyncTests.Harness.CreateAsync(coolify, NodeServerOn3000);
        var secondRunId = await AddSecondTargetAsync(harness);
        var second = await harness.Db.DeploymentTargets.Include(t => t.DeployTarget).SingleAsync(t => t.Id == secondRunId);
        second.DeployTarget.RemovedAt = DateTimeOffset.UtcNow;
        await harness.Db.SaveChangesAsync();
        harness.Db.ChangeTracker.Clear();
        var requestsBefore = coolify.Requests.Count;

        await harness.Runner.RunAsync(secondRunId, CancellationToken.None);

        harness.Db.ChangeTracker.Clear();
        var skipped = await harness.Db.DeploymentTargets.SingleAsync(t => t.Id == secondRunId);
        Assert.Equal(DeploymentStatuses.Skipped, skipped.Status);
        Assert.Equal("this app was removed before it was deployed", skipped.SkipReason);
        Assert.NotNull(skipped.CompletedAt);
        Assert.Contains("Skipped: this app was removed before it was deployed",
            await harness.Db.DeploymentLogs.Where(l => l.DeploymentTargetId == secondRunId).Select(l => l.Line).ToListAsync());
        Assert.Equal(requestsBefore, coolify.Requests.Count);
    }

    private static async Task<Guid> DeploymentIdAsync(DeploymentJobRunnerBuildConfigSyncTests.Harness harness)
    {
        harness.Db.ChangeTracker.Clear();
        return (await harness.Db.DeploymentTargets.SingleAsync(t => t.Id == harness.DeploymentTargetId)).DeploymentId;
    }

    [Fact]
    public async Task RunAsync_TellsGitHubTheReleaseStartedOncePerDeployment_AndFinishesWithTheStoredId()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await DeploymentJobRunnerBuildConfigSyncTests.Harness.CreateAsync(coolify, NodeServerOn3000);
        new EnvStore().AttachTo(harness);
        var secondId = await AddSecondTargetAsync(harness);
        var deploymentId = await DeploymentIdAsync(harness);
        harness.ReleaseStatus
            .Setup(r => r.ReportStartedAsync(deploymentId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(4242L);

        // The later-configured target runs first: it is not the run's first target, so it reports nothing.
        await harness.Runner.RunAsync(secondId, CancellationToken.None);
        harness.ReleaseStatus.Verify(r => r.ReportStartedAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        harness.ReleaseStatus.Verify(r => r.ReportStartedAsync(deploymentId, It.IsAny<CancellationToken>()), Times.Once);
        harness.ReleaseStatus.Verify(r => r.ReportFinishedAsync(deploymentId, 4242L, It.IsAny<CancellationToken>()), Times.Once);
        harness.Db.ChangeTracker.Clear();
        Assert.Equal(DeploymentStatuses.Success, (await harness.Db.Deployments.SingleAsync(d => d.Id == deploymentId)).Status);
    }

    [Fact]
    public async Task RunAsync_ARerunOfTheFirstTarget_DoesNotStartASecondGitHubDeployment()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await DeploymentJobRunnerBuildConfigSyncTests.Harness.CreateAsync(coolify, NodeServerOn3000);
        new EnvStore().AttachTo(harness);
        var secondId = await AddSecondTargetAsync(harness);
        var deploymentId = await DeploymentIdAsync(harness);
        harness.ReleaseStatus
            .Setup(r => r.ReportStartedAsync(deploymentId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(4242L);

        // Hangfire retries a job whose worker died: the first target runs twice before the run ends.
        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);
        harness.Db.ChangeTracker.Clear();
        var first = await harness.Db.DeploymentTargets.SingleAsync(t => t.Id == harness.DeploymentTargetId);
        first.Status = DeploymentStatuses.Pending;
        await harness.Db.SaveChangesAsync();
        harness.Db.ChangeTracker.Clear();
        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);
        await harness.Runner.RunAsync(secondId, CancellationToken.None);

        harness.ReleaseStatus.Verify(r => r.ReportStartedAsync(deploymentId, It.IsAny<CancellationToken>()), Times.Once);
        harness.ReleaseStatus.Verify(r => r.ReportFinishedAsync(deploymentId, 4242L, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task RunAsync_AFailedRelease_IsReportedToGitHubAfterItsFailureAnalysisIsWritten()
    {
        var coolify = new FakeCoolify(deploymentStatus: "failed");
        await using var harness = await DeploymentJobRunnerBuildConfigSyncTests.Harness.CreateAsync(
            coolify,
            NodeServerOn3000,
            provider => new ScriptedDeploy(provider, DeploymentStatusKind.Failed,
                "Rolling update started.",
                "New container is not healthy, rolling back to the old container."));
        new EnvStore().AttachTo(harness);
        var deploymentId = await DeploymentIdAsync(harness);
        harness.ReleaseStatus
            .Setup(r => r.ReportStartedAsync(deploymentId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(7L);
        string? analysisWhenReported = null;
        string? statusWhenReported = null;
        harness.ReleaseStatus
            .Setup(r => r.ReportFinishedAsync(deploymentId, 7L, It.IsAny<CancellationToken>()))
            .Returns(async (Guid id, long? _, CancellationToken ct) =>
            {
                var target = await harness.Db.DeploymentTargets.AsNoTracking().SingleAsync(t => t.Id == harness.DeploymentTargetId, ct);
                analysisWhenReported = target.FailureAnalysisJson;
                statusWhenReported = (await harness.Db.Deployments.AsNoTracking().SingleAsync(d => d.Id == id, ct)).Status;
            });

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        harness.ReleaseStatus.Verify(r => r.ReportFinishedAsync(deploymentId, 7L, It.IsAny<CancellationToken>()), Times.Once);
        Assert.NotNull(analysisWhenReported);
        Assert.Equal(DeploymentStatuses.Failed, statusWhenReported);
    }

    [Fact]
    public async Task RunAsync_WhenGitHubCannotBeTold_TheDeployStillSucceeds_AndSaysSo()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await DeploymentJobRunnerBuildConfigSyncTests.Harness.CreateAsync(coolify, NodeServerOn3000);
        new EnvStore().AttachTo(harness);
        harness.ReleaseStatus
            .Setup(r => r.ReportStartedAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("token ghp_secret rejected"));
        harness.ReleaseStatus
            .Setup(r => r.ReportFinishedAsync(It.IsAny<Guid>(), It.IsAny<long?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("token ghp_secret rejected"));

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        harness.Db.ChangeTracker.Clear();
        var release = await harness.Db.DeploymentTargets.Include(t => t.Deployment).SingleAsync(t => t.Id == harness.DeploymentTargetId);
        Assert.Equal(DeploymentStatuses.Success, release.Status);
        Assert.Equal(DeploymentStatuses.Success, release.Deployment.Status);
        harness.ReleaseStatus.Verify(r => r.ReportFinishedAsync(release.DeploymentId, null, It.IsAny<CancellationToken>()), Times.Once);
        var lines = await harness.LogLinesAsync();
        // The exception text never reaches the log the user reads: a GitHub response can echo the request.
        Assert.Equal(2, lines.Count(l => l == "Could not tell GitHub about this release (GitHub could not be reached)."));
        Assert.DoesNotContain(lines, l => l.Contains("ghp_secret", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RunAsync_ADeploymentWhoseTargetsWereAllSkipped_TellsGitHubNothing()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await DeploymentJobRunnerBuildConfigSyncTests.Harness.CreateAsync(coolify, NodeServerOn3000);
        new EnvStore().AttachTo(harness);
        var target = await harness.Db.DeploymentTargets.SingleAsync(t => t.Id == harness.DeploymentTargetId);
        target.Status = DeploymentStatuses.Skipped;
        await harness.Db.SaveChangesAsync();
        harness.Db.ChangeTracker.Clear();

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        harness.ReleaseStatus.Verify(r => r.ReportStartedAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
        harness.ReleaseStatus.Verify(r => r.ReportFinishedAsync(It.IsAny<Guid>(), It.IsAny<long?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>A ledger whose every write fails, as a database that rejects the update would.</summary>
    private sealed class ThrowingLedger : DeployAI.Api.Services.Releases.IReleaseLedger
    {
        private static Task Fail() => Task.FromException(new InvalidOperationException("ledger write failed"));

        public Task MarkStageAsync(Guid deploymentTargetId, ServiceReleaseStage stage, CancellationToken cancellationToken) => Fail();
        public Task RecordFingerprintAsync(Guid deploymentTargetId, string? settingsHash, string? envHash, byte[]? envSnapshotEncrypted, string? imageTag, CancellationToken cancellationToken) => Fail();
        public Task RecordFailureReasonAsync(Guid deploymentTargetId, ReleaseFailureReason reason, CancellationToken cancellationToken) => Fail();
        public Task RecordSkippedAsync(Guid deploymentTargetId, string reason, CancellationToken cancellationToken) => Fail();
        public Task PromoteAsync(Guid deploymentTargetId, CancellationToken cancellationToken) => Fail();
    }
}
