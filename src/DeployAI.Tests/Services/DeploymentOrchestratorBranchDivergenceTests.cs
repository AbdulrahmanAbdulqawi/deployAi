using DeployAI.Api.Services;
using DeployAI.Api.Services.AppModel;
using DeployAI.Core.Deployments;
using DeployAI.Core.Security;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.GitHub;
using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace DeployAI.Tests.Services;

/// <summary>
/// Plan item 5.2 at the orchestrator: whatever started the deploy (Publish, a push, a redeploy of one service),
/// the branch comparison is the first line of the log the user watches — including "could not compare", which
/// must never be silence.
/// </summary>
public class DeploymentOrchestratorBranchDivergenceTests
{
    private const string Warning =
        "The branch you're deploying, feature-x, is 5 commits ahead and 22 commits behind main, your repository's default branch.";

    [Fact]
    public async Task ATrigger_OpensTheDeployLogWithTheBranchWarning_AndReturnsIt()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Divergence.Setup(d => d.CheckAsync(fixture.ProjectId, "token", "tester", "demo", "feature-x", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BranchDivergence(BranchDivergenceKind.Diverged, Warning, 5, 22));

        var result = await fixture.Orchestrator.TriggerAsync(fixture.ProjectId, fixture.UserId, "feature-x", CancellationToken.None);

        Assert.Equal(Warning, result.BranchWarning);
        var first = await fixture.Db.DeploymentLogs.SingleAsync(l => l.DeploymentTargetId == fixture.Enqueued[0] && l.Sequence == 0);
        Assert.Equal(Warning, first.Line);
    }

    [Fact]
    public async Task ATrigger_CouldNotCompare_IsStillTheFirstLine()
    {
        await using var fixture = await Fixture.CreateAsync();
        var couldNot = BranchDivergence.CouldNotCompare("feature-x", "main", "GitHub could not be reached");
        fixture.Divergence.Setup(d => d.CheckAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(couldNot);

        var result = await fixture.Orchestrator.TriggerAsync(fixture.ProjectId, fixture.UserId, "feature-x", CancellationToken.None);

        Assert.Equal("DeployAt could not compare feature-x with main: GitHub could not be reached.", result.BranchWarning);
        var first = await fixture.Db.DeploymentLogs.SingleAsync(l => l.DeploymentTargetId == fixture.Enqueued[0] && l.Sequence == 0);
        Assert.Equal(result.BranchWarning, first.Line);
    }

    [Fact]
    public async Task ATrigger_WithNothingToSay_WritesNoBranchLine()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Divergence.Setup(d => d.CheckAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(BranchDivergence.None);

        var result = await fixture.Orchestrator.TriggerAsync(fixture.ProjectId, fixture.UserId, "main", CancellationToken.None);

        Assert.Null(result.BranchWarning);
        Assert.Empty(await fixture.Db.DeploymentLogs.ToListAsync());
        fixture.Divergence.Verify(d => d.CheckAsync(fixture.ProjectId, "token", "tester", "demo", "main", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task RedeployingOneService_AlsoOpensItsLogWithTheBranchWarning()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Divergence.Setup(d => d.CheckAsync(fixture.ProjectId, "token", "tester", "demo", "feature-x", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BranchDivergence(BranchDivergenceKind.Diverged, Warning, 5, 22));

        var result = await fixture.Orchestrator.TriggerTargetAsync(
            fixture.ProjectId, fixture.UserId, fixture.ServerTargetId, "feature-x", CancellationToken.None);

        Assert.Equal(Warning, result.BranchWarning);
        var first = await fixture.Db.DeploymentLogs.SingleAsync(l => l.DeploymentTargetId == fixture.Enqueued[0] && l.Sequence == 0);
        Assert.Equal(Warning, first.Line);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private Fixture(DeployAIDbContext db) => Db = db;

        public DeployAIDbContext Db { get; }
        public DeploymentOrchestrator Orchestrator { get; private set; } = null!;
        public Mock<IBranchDivergenceCheck> Divergence { get; } = new();
        public List<Guid> Enqueued { get; } = [];
        public Guid UserId { get; } = Guid.NewGuid();
        public Guid ProjectId { get; } = Guid.NewGuid();
        public Guid ServerTargetId { get; } = Guid.NewGuid();

        public static async Task<Fixture> CreateAsync()
        {
            var fixture = new Fixture(new DeployAIDbContext(
                new DbContextOptionsBuilder<DeployAIDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options));
            var now = DateTimeOffset.UtcNow;
            fixture.Db.Users.Add(new User { Id = fixture.UserId, GitHubId = 1, GitHubLogin = "tester", CreatedAt = now, UpdatedAt = now });
            fixture.Db.Projects.Add(new Project
            {
                Id = fixture.ProjectId, UserId = fixture.UserId, Name = "Demo", GitHubRepoFullName = "tester/demo", DefaultBranch = "main",
                CreatedAt = now, UpdatedAt = now,
                DeployTargets =
                [
                    new DeployTarget { Id = fixture.ServerTargetId, ProjectId = fixture.ProjectId, ProviderName = "coolify", CredentialId = Guid.NewGuid(), ProviderProjectId = "api", ConfigJson = """{"role":"server"}""", CreatedAt = now }
                ]
            });
            await fixture.Db.SaveChangesAsync();

            var readiness = new Mock<IDeploymentReadinessService>();
            readiness.Setup(r => r.ScanProjectAsync(It.IsAny<Guid>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new DeploymentReadinessResult(true, null, false, [], []));
            var jobs = new Mock<IBackgroundJobClient>();
            jobs.Setup(x => x.Create(It.IsAny<Job>(), It.IsAny<IState>()))
                .Callback<Job, IState>((job, _) => fixture.Enqueued.Add((Guid)job.Args[0]))
                .Returns("job-id");
            var encryption = new Mock<IEncryptionService>();
            encryption.Setup(e => e.Decrypt(It.IsAny<byte[]>())).Returns("token");
            var appModel = new Mock<IAppModelService>();
            appModel.Setup(a => a.EnsureAsync(It.IsAny<Project>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new AppModelSyncResult([], 0, []));

            fixture.Orchestrator = new DeploymentOrchestrator(
                fixture.Db, jobs.Object, readiness.Object, new Mock<IGitHubService>().Object, encryption.Object,
                appModel.Object, DeploymentOrchestratorTests.NoReconcile(), divergence: fixture.Divergence.Object);
            return fixture;
        }

        public ValueTask DisposeAsync() => Db.DisposeAsync();
    }
}
