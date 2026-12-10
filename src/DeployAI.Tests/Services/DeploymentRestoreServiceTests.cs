using DeployAI.Api.Services;
using DeployAI.Core.Exceptions;
using DeployAI.Core.Providers;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Providers.Coolify;
using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using Microsoft.EntityFrameworkCore;
using Moq;
using RichardSzalay.MockHttp;

namespace DeployAI.Tests.Services;

public class DeploymentRestoreServiceTests
{
    [Fact]
    public async Task RestorePreviousAsync_WhenDeploymentNotFound_ThrowsNotFound()
    {
        await using var db = CreateDb();
        var service = CreateService(db);

        var ex = await Assert.ThrowsAsync<DeployAIException>(() =>
            service.RestorePreviousAsync(Guid.NewGuid(), Guid.NewGuid(), CancellationToken.None));

        Assert.Equal("not_found", ex.ErrorCode);
    }

    [Fact]
    public async Task RestorePreviousAsync_WhenDeploymentSucceeded_ThrowsInvalidState()
    {
        await using var db = CreateDb();
        var userId = Guid.NewGuid();
        var deploymentId = Guid.NewGuid();
        var projectId = Guid.NewGuid();

        SeedProject(db, userId, projectId);
        db.Deployments.Add(new Deployment
        {
            Id = deploymentId,
            ProjectId = projectId,
            Branch = "main",
            TriggeredBy = "user",
            Status = DeploymentStatuses.Success,
            CreatedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();

        var service = CreateService(db);
        var ex = await Assert.ThrowsAsync<DeployAIException>(() =>
            service.RestorePreviousAsync(deploymentId, userId, CancellationToken.None));

        Assert.Equal("invalid_state", ex.ErrorCode);
    }

    [Fact]
    public async Task RestorePreviousAsync_WhenNoPreviousSuccess_ThrowsNoPrevious()
    {
        await using var db = CreateDb();
        var userId = Guid.NewGuid();
        var deploymentId = Guid.NewGuid();
        var projectId = Guid.NewGuid();

        SeedProject(db, userId, projectId);
        db.Deployments.Add(new Deployment
        {
            Id = deploymentId,
            ProjectId = projectId,
            Branch = "main",
            TriggeredBy = "user",
            Status = DeploymentStatuses.Failed,
            CreatedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();

        var service = CreateService(db);
        var ex = await Assert.ThrowsAsync<DeployAIException>(() =>
            service.RestorePreviousAsync(deploymentId, userId, CancellationToken.None));

        Assert.Equal("no_previous", ex.ErrorCode);
    }

    /// <summary>
    /// D-G (plan 4.10): a removed app keeps its runs, so a failed update can name one. Restoring it is
    /// skipped and says the app was removed, not that its connection is missing.
    /// </summary>
    [Fact]
    public async Task RestorePreviousAsync_ForARemovedApp_SkipsItAndSaysItWasRemoved()
    {
        await using var db = CreateDb();
        var userId = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        var deployTargetId = Guid.NewGuid();
        SeedProject(db, userId, projectId, deployTargetId: deployTargetId, providerName: "railway");
        var failedDeploymentId = Guid.NewGuid();
        foreach (var (id, status, age) in new[] { (Guid.NewGuid(), DeploymentStatuses.Success, 1), (failedDeploymentId, DeploymentStatuses.Failed, 0) })
        {
            db.Deployments.Add(new Deployment
            {
                Id = id, ProjectId = projectId, Branch = "main", Status = status, CreatedAt = DateTimeOffset.UtcNow.AddHours(-age),
                Targets = [new DeploymentTarget { Id = Guid.NewGuid(), DeployTargetId = deployTargetId, ProviderName = "railway", ProviderDeploymentId = "dep", Status = status }]
            });
        }

        await db.SaveChangesAsync();
        (await db.DeployTargets.SingleAsync(t => t.Id == deployTargetId)).RemovedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var result = await CreateService(db).RestorePreviousAsync(failedDeploymentId, userId, CancellationToken.None);

        var target = Assert.Single(result.Targets);
        Assert.Equal("skipped", target.Status);
        Assert.Equal("This app was removed, so it is not restored.", target.Message);
    }

    [Fact]
    public async Task RestorePreviousAsync_WhenRailwayTargetFailed_RollsBackToPreviousDeployment()
    {
        await using var db = CreateDb();
        var userId = Guid.NewGuid();
        var credentialId = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        var deployTargetId = Guid.NewGuid();
        var previousDeploymentId = Guid.NewGuid();
        var failedDeploymentId = Guid.NewGuid();
        var previousProviderDeploymentId = "dep_prev";
        var rollbackCalled = false;

        SeedProject(db, userId, projectId, credentialId, deployTargetId, "railway");

        db.Deployments.Add(new Deployment
        {
            Id = previousDeploymentId,
            ProjectId = projectId,
            Branch = "main",
            TriggeredBy = "user",
            Status = DeploymentStatuses.Success,
            CreatedAt = DateTimeOffset.UtcNow.AddHours(-1),
            Targets =
            [
                new DeploymentTarget
                {
                    Id = Guid.NewGuid(),
                    DeploymentId = previousDeploymentId,
                    DeployTargetId = deployTargetId,
                    ProviderName = "railway",
                    ProviderDeploymentId = previousProviderDeploymentId,
                    Status = DeploymentStatuses.Success,
                    DeployUrl = "https://api.example.com"
                }
            ]
        });

        db.Deployments.Add(new Deployment
        {
            Id = failedDeploymentId,
            ProjectId = projectId,
            Branch = "main",
            TriggeredBy = "user",
            Status = DeploymentStatuses.Failed,
            CreatedAt = DateTimeOffset.UtcNow,
            Targets =
            [
                new DeploymentTarget
                {
                    Id = Guid.NewGuid(),
                    DeploymentId = failedDeploymentId,
                    DeployTargetId = deployTargetId,
                    ProviderName = "railway",
                    ProviderDeploymentId = "dep_failed",
                    Status = DeploymentStatuses.Failed
                }
            ]
        });
        await db.SaveChangesAsync();

        var serviceOps = new Mock<IProviderServiceOperations>();
        serviceOps.SetupGet(ops => ops.ProviderName).Returns("railway");
        serviceOps
            .Setup(ops => ops.RollbackDeploymentAsync(
                It.IsAny<ProviderCredentials>(),
                previousProviderDeploymentId,
                It.IsAny<CancellationToken>()))
            .Callback(() => rollbackCalled = true)
            .Returns(Task.CompletedTask);

        var serviceOpsFactory = new Mock<IProviderServiceOperationsFactory>();
        serviceOpsFactory.Setup(factory => factory.GetServiceOperations("railway")).Returns(serviceOps.Object);

        var service = CreateService(db, serviceOpsFactory: serviceOpsFactory.Object);
        var result = await service.RestorePreviousAsync(failedDeploymentId, userId, CancellationToken.None);

        Assert.True(rollbackCalled);
        Assert.Equal(DeploymentStatuses.Success, result.Status);
        Assert.Single(result.Targets);
        Assert.Equal("restored", result.Targets[0].Status);

        var updatedTarget = await db.Deployments
            .Include(d => d.Targets)
            .Where(d => d.Id == failedDeploymentId)
            .SelectMany(d => d.Targets)
            .FirstAsync();
        Assert.Equal(DeploymentStatuses.Success, updatedTarget.Status);
        Assert.Equal("https://api.example.com", updatedTarget.DeployUrl);
    }

    [Fact]
    public async Task RestorePreviousAsync_AfterAScopedDeploySkippedTheTarget_RestoresFromTheLastDeploymentThatBuiltIt()
    {
        // Since plan 3.46 a push can deploy only the website: that deployment is Success while the
        // server's row is skipped, with no provider deployment. Restore used to take the latest
        // Success deployment as a whole and found nothing to roll the server back to.
        await using var db = CreateDb();
        var userId = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        var deployTargetId = Guid.NewGuid();
        SeedProject(db, userId, projectId, Guid.NewGuid(), deployTargetId, "railway");

        var fullId = Guid.NewGuid();
        db.Deployments.Add(new Deployment
        {
            Id = fullId, ProjectId = projectId, Branch = "main", TriggeredBy = "user",
            Status = DeploymentStatuses.Success, CreatedAt = DateTimeOffset.UtcNow.AddHours(-2),
            Targets =
            [
                new DeploymentTarget
                {
                    Id = Guid.NewGuid(), DeploymentId = fullId, DeployTargetId = deployTargetId,
                    ProviderName = "railway", ProviderDeploymentId = "dep_full",
                    Status = DeploymentStatuses.Success, DeployUrl = "https://api.example.com"
                }
            ]
        });
        var scopedId = Guid.NewGuid();
        db.Deployments.Add(new Deployment
        {
            Id = scopedId, ProjectId = projectId, Branch = "main", TriggeredBy = "github-push",
            Status = DeploymentStatuses.Success, CreatedAt = DateTimeOffset.UtcNow.AddHours(-1),
            Targets =
            [
                new DeploymentTarget
                {
                    Id = Guid.NewGuid(), DeploymentId = scopedId, DeployTargetId = deployTargetId,
                    ProviderName = "railway", Status = DeploymentStatuses.Skipped
                }
            ]
        });
        var failedId = Guid.NewGuid();
        db.Deployments.Add(new Deployment
        {
            Id = failedId, ProjectId = projectId, Branch = "main", TriggeredBy = "user",
            Status = DeploymentStatuses.Failed, CreatedAt = DateTimeOffset.UtcNow,
            Targets =
            [
                new DeploymentTarget
                {
                    Id = Guid.NewGuid(), DeploymentId = failedId, DeployTargetId = deployTargetId,
                    ProviderName = "railway", ProviderDeploymentId = "dep_failed",
                    Status = DeploymentStatuses.Failed
                },
                // The website this push did not touch: skipped, so it must not hold the restored
                // deployment at partial.
                new DeploymentTarget
                {
                    Id = Guid.NewGuid(), DeploymentId = failedId, DeployTargetId = Guid.NewGuid(),
                    ProviderName = "railway", Status = DeploymentStatuses.Skipped
                }
            ]
        });
        await db.SaveChangesAsync();

        var serviceOps = new Mock<IProviderServiceOperations>();
        serviceOps.SetupGet(ops => ops.ProviderName).Returns("railway");
        serviceOps
            .Setup(ops => ops.RollbackDeploymentAsync(It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        var serviceOpsFactory = new Mock<IProviderServiceOperationsFactory>();
        serviceOpsFactory.Setup(factory => factory.GetServiceOperations("railway")).Returns(serviceOps.Object);

        var service = CreateService(db, serviceOpsFactory: serviceOpsFactory.Object);
        var result = await service.RestorePreviousAsync(failedId, userId, CancellationToken.None);

        Assert.Equal("restored", Assert.Single(result.Targets).Status);
        serviceOps.Verify(ops => ops.RollbackDeploymentAsync(
            It.IsAny<ProviderCredentials>(), "dep_full", It.IsAny<CancellationToken>()), Times.Once);
        Assert.Equal(DeploymentStatuses.Success, result.Status);
    }

    private static readonly string CoolifyToken =
        CoolifyCredentialStorage.Serialize("https://coolify.example.com", "coolify-token");

    [Fact]
    public async Task RestorePreviousAsync_OnCoolify_RedeploysThePreviousDeploymentsCommitNotItsBranchHead()
    {
        // Restore used to redeploy the previous deployment's *branch*, and Coolify builds HEAD of
        // it: "restored" meant "rebuilt today's code" -- the very code that had just failed.
        await using var db = CreateDb();
        var userId = Guid.NewGuid();
        var credentialId = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        var deployTargetId = Guid.NewGuid();
        SeedProject(db, userId, projectId, credentialId, deployTargetId, "coolify");
        var failedDeploymentId = SeedFailedAfterSuccess(db, projectId, deployTargetId, "coolify", previousCommit: "old-sha");
        await db.SaveChangesAsync();

        var requests = new List<(HttpMethod Method, string Path, string? Body)>();
        var handler = new MockHttpMessageHandler();
        handler.Fallback.Respond(request =>
        {
            requests.Add((request.Method, request.RequestUri!.AbsolutePath, request.Content?.ReadAsStringAsync().Result));
            var json = request.Method == HttpMethod.Post && request.RequestUri.AbsolutePath.EndsWith("/deploy")
                ? """{"deployments":[{"deployment_uuid":"dep-restore"}]}"""
                : "{}";
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
            };
        });

        var providerFactory = new Mock<IProviderFactory>();
        providerFactory.Setup(f => f.GetProvider("coolify")).Returns(new CoolifyProvider(handler.ToHttpClient()));
        var jobs = new Mock<IBackgroundJobClient>();
        jobs.Setup(j => j.Create(It.IsAny<Job>(), It.IsAny<IState>())).Returns("job-1");

        var service = CreateService(db, providerFactory: providerFactory.Object, backgroundJobs: jobs.Object, token: CoolifyToken);
        var result = await service.RestorePreviousAsync(failedDeploymentId, userId, CancellationToken.None);

        Assert.Equal("redeployed", Assert.Single(result.Targets).Status);
        var describe = string.Join(" | ", requests.Select(r => $"{r.Method} {r.Path} {r.Body}"));
        var pin = requests.FindIndex(r => r.Method == HttpMethod.Patch && r.Body!.Contains("git_branch"));
        var deploy = requests.FindIndex(r => r.Method == HttpMethod.Post && r.Path.EndsWith("/deploy"));
        Assert.True(pin >= 0 && pin < deploy, "The old commit must be pinned before the deploy is queued: " + describe);
        var pinBody = System.Text.Json.JsonDocument.Parse(requests[pin].Body!).RootElement;
        Assert.Equal("old-sha", pinBody.GetProperty("git_commit_sha").GetString());
        Assert.Equal("main", pinBody.GetProperty("git_branch").GetString());

        // The pin is app state: something has to take it off once that deploy is over, and restore
        // returns before it is, so the release goes to a job that waits for it.
        jobs.Verify(j => j.Create(
            It.Is<Job>(job => job.Type == typeof(CommitPinReleaseJob)
                && (Guid)job.Args[0] == deployTargetId
                && (string)job.Args[1] == "dep-restore"),
            It.IsAny<IState>()), Times.Once);
    }

    [Fact]
    public async Task RestorePreviousAsync_OnCoolify_ReleasesThePinAtOnceWhenTheDeployIsRefused()
    {
        await using var db = CreateDb();
        var userId = Guid.NewGuid();
        var credentialId = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        var deployTargetId = Guid.NewGuid();
        SeedProject(db, userId, projectId, credentialId, deployTargetId, "coolify");
        var failedDeploymentId = SeedFailedAfterSuccess(db, projectId, deployTargetId, "coolify", previousCommit: "old-sha");
        await db.SaveChangesAsync();

        var patches = new List<string>();
        var handler = new MockHttpMessageHandler();
        handler.Fallback.Respond(request =>
        {
            if (request.Method == HttpMethod.Patch)
            {
                patches.Add(request.Content!.ReadAsStringAsync().Result);
            }

            return request.Method == HttpMethod.Post
                ? new HttpResponseMessage(System.Net.HttpStatusCode.BadRequest) { Content = new StringContent("""{"message":"nope"}""") }
                : new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("{}") };
        });

        var providerFactory = new Mock<IProviderFactory>();
        providerFactory.Setup(f => f.GetProvider("coolify")).Returns(new CoolifyProvider(handler.ToHttpClient()));
        var jobs = new Mock<IBackgroundJobClient>();

        var service = CreateService(db, providerFactory: providerFactory.Object, backgroundJobs: jobs.Object, token: CoolifyToken);
        var result = await service.RestorePreviousAsync(failedDeploymentId, userId, CancellationToken.None);

        Assert.Equal("failed", Assert.Single(result.Targets).Status);
        Assert.Equal(2, patches.Count);
        var release = System.Text.Json.JsonDocument.Parse(patches[1]).RootElement;
        Assert.Equal("HEAD", release.GetProperty("git_commit_sha").GetString());
        jobs.Verify(j => j.Create(It.IsAny<Job>(), It.IsAny<IState>()), Times.Never);
    }

    // Plan item 2.18 (2.2 open): restore pinned and deployed outside the run gate, so a restore while a
    // deploy of the same app was running replaced that deploy's pin mid-flight -- the deploy then built
    // the restored commit, and its release unpinned the restore. It now asks first and stands aside.
    [Fact]
    public async Task RestorePreviousAsync_OnCoolify_WhileADeployOfTheAppIsRunning_IsSkipped_AndPinsNothing()
    {
        await using var db = CreateDb();
        var userId = Guid.NewGuid();
        var credentialId = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        var deployTargetId = Guid.NewGuid();
        SeedProject(db, userId, projectId, credentialId, deployTargetId, "coolify");
        var failedDeploymentId = SeedFailedAfterSuccess(db, projectId, deployTargetId, "coolify", previousCommit: "old-sha");
        await db.SaveChangesAsync();

        var provider = new Mock<IDeploymentProvider>();
        var pinning = provider.As<IProviderCommitPinning>();
        var providerFactory = new Mock<IProviderFactory>();
        providerFactory.Setup(f => f.GetProvider("coolify")).Returns(provider.Object);
        var startedAt = new DateTimeOffset(2026, 12, 9, 11, 56, 0, TimeSpan.Zero);
        var gate = new Mock<IDeployTargetRunGate>();
        gate.Setup(g => g.FindRunInProgressAsync(deployTargetId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RunInTheWay(Guid.NewGuid(), startedAt));
        var jobs = new Mock<IBackgroundJobClient>();

        var service = CreateService(db, providerFactory: providerFactory.Object, backgroundJobs: jobs.Object, token: CoolifyToken, runGate: gate.Object);
        var result = await service.RestorePreviousAsync(failedDeploymentId, userId, CancellationToken.None);

        var target = Assert.Single(result.Targets);
        Assert.Equal("skipped", target.Status);
        Assert.Contains("is still running; restore once it finishes.", target.Message);
        pinning.Verify(p => p.PinCommitAsync(It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
        provider.Verify(p => p.TriggerDeploymentAsync(It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()), Times.Never);
        jobs.Verify(j => j.Create(It.IsAny<Job>(), It.IsAny<IState>()), Times.Never);
    }

    [Fact]
    public async Task RestorePreviousAsync_OnCoolify_WithNoDeployRunning_PinsAndDeploysAsBefore()
    {
        await using var db = CreateDb();
        var userId = Guid.NewGuid();
        var credentialId = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        var deployTargetId = Guid.NewGuid();
        SeedProject(db, userId, projectId, credentialId, deployTargetId, "coolify");
        var failedDeploymentId = SeedFailedAfterSuccess(db, projectId, deployTargetId, "coolify", previousCommit: "old-sha");
        await db.SaveChangesAsync();

        var provider = new Mock<IDeploymentProvider>();
        var pinning = provider.As<IProviderCommitPinning>();
        provider
            .Setup(p => p.TriggerDeploymentAsync(It.IsAny<ProviderCredentials>(), "svc_1", "main", It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeploymentResponse("dep-restore", null));
        var providerFactory = new Mock<IProviderFactory>();
        providerFactory.Setup(f => f.GetProvider("coolify")).Returns(provider.Object);
        var gate = new Mock<IDeployTargetRunGate>();
        gate.Setup(g => g.FindRunInProgressAsync(deployTargetId, It.IsAny<CancellationToken>()))
            .ReturnsAsync((RunInTheWay?)null);
        var jobs = new Mock<IBackgroundJobClient>();
        jobs.Setup(j => j.Create(It.IsAny<Job>(), It.IsAny<IState>())).Returns("job-1");

        var service = CreateService(db, providerFactory: providerFactory.Object, backgroundJobs: jobs.Object, token: CoolifyToken, runGate: gate.Object);
        var result = await service.RestorePreviousAsync(failedDeploymentId, userId, CancellationToken.None);

        Assert.Equal("redeployed", Assert.Single(result.Targets).Status);
        gate.Verify(g => g.FindRunInProgressAsync(deployTargetId, It.IsAny<CancellationToken>()), Times.Once);
        pinning.Verify(p => p.PinCommitAsync(It.IsAny<ProviderCredentials>(), "svc_1", "main", "old-sha", It.IsAny<CancellationToken>()), Times.Once);
        provider.Verify(p => p.TriggerDeploymentAsync(It.IsAny<ProviderCredentials>(), "svc_1", "main", It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    private static Guid SeedFailedAfterSuccess(
        DeployAIDbContext db,
        Guid projectId,
        Guid deployTargetId,
        string providerName,
        string previousCommit)
    {
        var previousDeploymentId = Guid.NewGuid();
        var failedDeploymentId = Guid.NewGuid();
        db.Deployments.Add(new Deployment
        {
            Id = previousDeploymentId,
            ProjectId = projectId,
            Branch = "main",
            GitCommitSha = previousCommit,
            TriggeredBy = "user",
            Status = DeploymentStatuses.Success,
            CreatedAt = DateTimeOffset.UtcNow.AddHours(-1),
            Targets =
            [
                new DeploymentTarget
                {
                    Id = Guid.NewGuid(),
                    DeploymentId = previousDeploymentId,
                    DeployTargetId = deployTargetId,
                    ProviderName = providerName,
                    ProviderDeploymentId = "dep_prev",
                    Status = DeploymentStatuses.Success
                }
            ]
        });
        db.Deployments.Add(new Deployment
        {
            Id = failedDeploymentId,
            ProjectId = projectId,
            Branch = "main",
            GitCommitSha = "new-sha",
            TriggeredBy = "user",
            Status = DeploymentStatuses.Failed,
            CreatedAt = DateTimeOffset.UtcNow,
            Targets =
            [
                new DeploymentTarget
                {
                    Id = Guid.NewGuid(),
                    DeploymentId = failedDeploymentId,
                    DeployTargetId = deployTargetId,
                    ProviderName = providerName,
                    ProviderDeploymentId = "dep_failed",
                    Status = DeploymentStatuses.Failed
                }
            ]
        });
        return failedDeploymentId;
    }

    private static DeployAIDbContext CreateDb()
    {
        var options = new DbContextOptionsBuilder<DeployAIDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        return new DeployAIDbContext(options);
    }

    private static void SeedProject(
        DeployAIDbContext db,
        Guid userId,
        Guid projectId,
        Guid? credentialId = null,
        Guid? deployTargetId = null,
        string providerName = "vercel")
    {
        var resolvedCredentialId = credentialId ?? Guid.NewGuid();
        var resolvedDeployTargetId = deployTargetId ?? Guid.NewGuid();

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
            Id = resolvedCredentialId,
            UserId = userId,
            ProviderName = providerName,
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
                    Id = resolvedDeployTargetId,
                    ProjectId = projectId,
                    ProviderName = providerName,
                    CredentialId = resolvedCredentialId,
                    ProviderProjectId = "svc_1",
                    CreatedAt = DateTimeOffset.UtcNow
                }
            ]
        });
    }

    private static DeploymentRestoreService CreateService(
        DeployAIDbContext db,
        IProviderServiceOperationsFactory? serviceOpsFactory = null,
        IProviderFactory? providerFactory = null,
        IBackgroundJobClient? backgroundJobs = null,
        string token = "token",
        IDeployTargetRunGate? runGate = null)
    {
        var serviceOps = serviceOpsFactory ?? CreateDefaultServiceOpsFactory();
        var tokens = new Mock<IProviderCredentialTokenService>();
        tokens
            .Setup(t => t.GetTokenAsync(It.IsAny<ProviderCredential>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(token);

        return new DeploymentRestoreService(
            db,
            providerFactory ?? new Mock<IProviderFactory>().Object,
            serviceOps,
            tokens.Object,
            backgroundJobs ?? new Mock<IBackgroundJobClient>().Object,
            runGate ?? PassThroughRunGate.Instance);
    }

    private static IProviderServiceOperationsFactory CreateDefaultServiceOpsFactory()
    {
        var factory = new Mock<IProviderServiceOperationsFactory>();
        factory.Setup(f => f.GetServiceOperations(It.IsAny<string>())).Returns((IProviderServiceOperations?)null);
        return factory.Object;
    }
}
