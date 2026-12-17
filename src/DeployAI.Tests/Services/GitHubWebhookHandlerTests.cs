using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DeployAI.Api.Services;
using DeployAI.Api.Services.Releases;
using DeployAI.Core.Deployments;
using DeployAI.Core.Exceptions;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.Options;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace DeployAI.Tests.Services;

/// <summary>
/// Plan item 3.46: a push deploys only the services whose watched files it changed, records every skipped
/// one with its reason, and deploys everything whenever it cannot tell what changed. Plan item 4.5: a push
/// replaces a deployment that has not started instead of being dropped while one is active (DD-14).
/// </summary>
public class GitHubWebhookHandlerTests
{
    private const string Secret = "webhook-secret";

    [Fact]
    public async Task AClientOnlyPush_DeploysTheWebsiteOnly_AndSaysWhyTheServerWasSkipped()
    {
        await using var fixture = await Fixture.CreateAsync();

        await fixture.PushAsync(Push(commits: [Commit(modified: ["client/src/app.ts"])]));

        fixture.Orchestrator.Verify(o => o.TriggerAsync(
            fixture.ProjectId, fixture.UserId, "main",
            It.Is<DeployScope>(s =>
                s.DeployTargetIds.Contains(fixture.WebsiteTargetId) &&
                !s.DeployTargetIds.Contains(fixture.ServerTargetId) &&
                s.SkipReasons.Count == 1 &&
                s.SkipReasons[fixture.ServerTargetId] == "nothing under api/ changed"),
            DeploymentTriggeredBy.Webhook, It.IsAny<CancellationToken>()), Times.Once);
        fixture.Orchestrator.Verify(o => o.RecordSkippedAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string?>(),
            It.IsAny<IReadOnlyDictionary<Guid, string>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ADocsOnlyPush_RecordsASkippedDeployment_WithEachReason_AndTriggersNothing()
    {
        await using var fixture = await Fixture.CreateAsync();

        await fixture.PushAsync(Push(commits: [Commit(added: ["docs/setup.md"]), Commit(modified: ["README.md"])]));

        fixture.Orchestrator.Verify(o => o.RecordSkippedAsync(
            fixture.ProjectId, "main", "after-sha",
            It.Is<IReadOnlyDictionary<Guid, string>>(r =>
                r.Count == 2 &&
                r[fixture.ServerTargetId] == "nothing under api/ changed" &&
                r[fixture.WebsiteTargetId] == "nothing under client/ changed"),
            It.IsAny<CancellationToken>()), Times.Once);
        fixture.VerifyNoTrigger();
    }

    [Fact]
    public async Task ATargetNeverDeployed_IsDeployed_EvenWhenNothingItWatchesChanged()
    {
        await using var fixture = await Fixture.CreateAsync(serverEverDeployed: false);

        await fixture.PushAsync(Push(commits: [Commit(modified: ["client/src/app.ts"])]));

        fixture.Orchestrator.Verify(o => o.TriggerAsync(
            fixture.ProjectId, fixture.UserId, "main",
            It.Is<DeployScope>(s =>
                s.DeployTargetIds.Contains(fixture.WebsiteTargetId) &&
                s.DeployTargetIds.Contains(fixture.ServerTargetId) &&
                s.SkipReasons.Count == 0),
            DeploymentTriggeredBy.Webhook, It.IsAny<CancellationToken>()), Times.Once);
    }

    public static TheoryData<string> CouldNotTell => new() { "twenty", "forced", "created", "empty", "missing", "fileless" };

    [Theory]
    [MemberData(nameof(CouldNotTell))]
    public async Task APushThatDoesNotSayWhatChanged_DeploysEverything_WithTheReason(string shape)
    {
        await using var fixture = await Fixture.CreateAsync();
        var docsOnly = Commit(modified: ["docs/setup.md"]);
        var payload = shape switch
        {
            "twenty" => Push(commits: Enumerable.Repeat(docsOnly, 20).ToArray()),
            "forced" => Push(commits: [docsOnly], forced: true),
            "created" => Push(commits: [docsOnly], created: true),
            "empty" => Push(commits: []),
            // A merge commit can list no files while bringing in conflict resolutions the union never sees.
            "fileless" => Push(commits: [docsOnly, Commit()]),
            _ => Push(commits: null)
        };

        await fixture.PushAsync(payload);

        fixture.Orchestrator.Verify(o => o.TriggerAsync(
            fixture.ProjectId, fixture.UserId, "main",
            It.Is<DeployScope>(s => s.SkipReasons.Count == 0 && s.Notes.Count == 1 && s.Notes[0].Length > 0),
            DeploymentTriggeredBy.Webhook, It.IsAny<CancellationToken>()), Times.Once);
        fixture.Orchestrator.Verify(o => o.RecordSkippedAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string?>(),
            It.IsAny<IReadOnlyDictionary<Guid, string>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ADeletedBranch_DoesNothing()
    {
        await using var fixture = await Fixture.CreateAsync();

        await fixture.PushAsync(Push(commits: [], deleted: true));

        fixture.VerifyNoTrigger();
        fixture.Orchestrator.Verify(o => o.RecordSkippedAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string?>(),
            It.IsAny<IReadOnlyDictionary<Guid, string>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task APushWhileOneDeployIsRunningAndAnotherPending_ReplacesThePendingOne_AndIsDeployed()
    {
        // The webhook used to drop this push because a deployment was active, so its commit never
        // deployed until somebody pushed again. Now the running one finishes, the pending one is
        // superseded, and this push waits at the run gate behind the running one.
        await using var fixture = await Fixture.CreateAsync();
        var running = await fixture.AddDeploymentAsync(DeploymentStatuses.InProgress);
        var pending = await fixture.AddDeploymentAsync(DeploymentStatuses.Pending);

        await fixture.PushAsync(Push(commits: [Commit(modified: ["client/src/app.ts"])]));

        fixture.Orchestrator.Verify(o => o.TriggerAsync(
            fixture.ProjectId, fixture.UserId, "main", It.IsAny<DeployScope?>(),
            DeploymentTriggeredBy.Webhook, It.IsAny<CancellationToken>()), Times.Once);
        await using var fresh = fixture.NewContext();
        var stored = await fresh.Deployments.Include(d => d.Targets).ToDictionaryAsync(d => d.Id);
        Assert.Equal(DeploymentStatuses.Cancelled, stored[pending].Status);
        Assert.All(stored[pending].Targets, t => Assert.Equal(ServiceReleaseStageValues.Superseded, t.Stage));
        Assert.Equal(DeploymentStatuses.InProgress, stored[running].Status);
        Assert.All(stored[running].Targets, t => Assert.Equal(DeploymentStatuses.InProgress, t.Status));
    }

    [Fact]
    public async Task APushThatTouchesNothing_StillDeploysWhatThePendingOneItReplacedWould()
    {
        // The pending deployment's change was never deployed, and this push's commit contains it:
        // scoping the replacement to this push alone would drop that change for good.
        await using var fixture = await Fixture.CreateAsync();
        await fixture.AddDeploymentAsync(DeploymentStatuses.InProgress);
        var pending = await fixture.AddDeploymentAsync(DeploymentStatuses.Pending);

        await fixture.PushAsync(Push(commits: [Commit(modified: ["docs/setup.md"])]));

        fixture.Orchestrator.Verify(o => o.TriggerAsync(
            fixture.ProjectId, fixture.UserId, "main",
            It.Is<DeployScope>(s =>
                s.DeployTargetIds.Contains(fixture.ServerTargetId) &&
                s.DeployTargetIds.Contains(fixture.WebsiteTargetId) &&
                s.SkipReasons.Count == 0 &&
                s.Notes.Count == 1),
            DeploymentTriggeredBy.Webhook, It.IsAny<CancellationToken>()), Times.Once);
        fixture.Orchestrator.Verify(o => o.RecordSkippedAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string?>(),
            It.IsAny<IReadOnlyDictionary<Guid, string>>(), It.IsAny<CancellationToken>()), Times.Never);
        await using var fresh = fixture.NewContext();
        Assert.Equal(DeploymentStatuses.Cancelled, (await fresh.Deployments.SingleAsync(d => d.Id == pending)).Status);
    }

    [Fact]
    public async Task APushWhoseDeploymentCannotBeTriggered_LeavesThePendingDeploymentAlone()
    {
        // Superseding before the trigger cancelled the older deployment with "Replaced by a newer push"
        // even when the trigger then failed, so nothing had replaced it and its change was never deployed.
        await using var fixture = await Fixture.CreateAsync();
        await fixture.AddDeploymentAsync(DeploymentStatuses.InProgress);
        var pending = await fixture.AddDeploymentAsync(DeploymentStatuses.Pending);
        fixture.Orchestrator
            .Setup(o => o.TriggerAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<DeployScope?>(),
                It.IsAny<DeploymentTriggeredBy>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new DeployAIException("deployment_not_ready", "not ready"));

        await fixture.PushAsync(Push(commits: [Commit(modified: ["client/src/app.ts"])]));

        await using var fresh = fixture.NewContext();
        var stored = await fresh.Deployments.Include(d => d.Targets).SingleAsync(d => d.Id == pending);
        Assert.Equal(DeploymentStatuses.Pending, stored.Status);
        Assert.All(stored.Targets, t => Assert.Equal(DeploymentStatuses.Pending, t.Status));
    }

    [Fact]
    public async Task TheDeploymentTriggeredForThePush_IsNeverTheOneSuperseded()
    {
        // The new deployment is itself pending by the time the older ones are superseded.
        await using var fixture = await Fixture.CreateAsync();
        await fixture.AddDeploymentAsync(DeploymentStatuses.InProgress);
        var older = await fixture.AddDeploymentAsync(DeploymentStatuses.Pending);
        var triggered = Guid.Empty;
        fixture.Orchestrator
            .Setup(o => o.TriggerAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<DeployScope?>(),
                It.IsAny<DeploymentTriggeredBy>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                triggered = await fixture.AddDeploymentAsync(DeploymentStatuses.Pending);
                return new TriggerDeploymentResult(triggered, DeploymentStatuses.Pending, []);
            });

        await fixture.PushAsync(Push(commits: [Commit(modified: ["client/src/app.ts"])]));

        await using var fresh = fixture.NewContext();
        var stored = await fresh.Deployments.ToDictionaryAsync(d => d.Id);
        Assert.Equal(DeploymentStatuses.Cancelled, stored[older].Status);
        Assert.Equal(DeploymentStatuses.Pending, stored[triggered].Status);
    }

    [Fact]
    public async Task APushToAProjectHeldByARollback_IsRecordedAsSkippedWithTheHeldReason_AndDeploysNothing()
    {
        await using var fixture = await Fixture.CreateAsync();
        var project = await fixture.Db.Projects.SingleAsync(p => p.Id == fixture.ProjectId);
        project.AutoDeployPausedByRollback = true;
        project.AutoDeployPausedAt = DateTimeOffset.UtcNow;
        await fixture.Db.SaveChangesAsync();

        await fixture.PushAsync(Push(commits: [Commit(modified: ["client/src/app.ts", "api/Program.cs"])]));

        fixture.Orchestrator.Verify(o => o.RecordSkippedAsync(
            fixture.ProjectId, "main", "after-sha",
            It.Is<IReadOnlyDictionary<Guid, string>>(r =>
                r.Count == 2 &&
                r[fixture.ServerTargetId] == GitHubWebhookHandler.HeldByRollbackReason &&
                r[fixture.WebsiteTargetId] == GitHubWebhookHandler.HeldByRollbackReason),
            It.IsAny<CancellationToken>()), Times.Once);
        fixture.VerifyNoTrigger();
        Assert.Equal(
            "Held because you went back to an earlier version; resume automatic deploys to publish new pushes.",
            GitHubWebhookHandler.HeldByRollbackReason);
    }

    [Fact]
    public async Task APushWithNothingActive_TriggersOnce_AndCancelsNothing()
    {
        await using var fixture = await Fixture.CreateAsync();

        await fixture.PushAsync(Push(commits: [Commit(modified: ["client/src/app.ts", "api/Program.cs"])]));

        fixture.Orchestrator.Verify(o => o.TriggerAsync(
            fixture.ProjectId, fixture.UserId, "main", It.IsAny<DeployScope?>(),
            DeploymentTriggeredBy.Webhook, It.IsAny<CancellationToken>()), Times.Once);
        await using var fresh = fixture.NewContext();
        Assert.DoesNotContain(await fresh.Deployments.Select(d => d.Status).ToListAsync(), s => s == DeploymentStatuses.Cancelled);
    }

    // Plan item 5.3: a project that asked to wait for its GitHub checks has its push held, not started.
    [Fact]
    public async Task WithWaitForChecksOn_APushIsTriggeredHeldUntilItsChecksFinish()
    {
        await using var fixture = await Fixture.CreateAsync(waitForChecks: true);

        await fixture.PushAsync(Push(commits: [Commit(modified: ["client/src/app.ts"])]));

        fixture.Orchestrator.Verify(o => o.TriggerAsync(
            fixture.ProjectId, fixture.UserId, "main",
            It.Is<DeployScope>(s => s.WaitForChecks && s.DeployTargetIds.Contains(fixture.WebsiteTargetId)),
            DeploymentTriggeredBy.Webhook, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task WithWaitForChecksOff_APushIsTriggeredAsBefore_WithoutWaiting()
    {
        await using var fixture = await Fixture.CreateAsync();

        await fixture.PushAsync(Push(commits: [Commit(modified: ["client/src/app.ts"])]));

        fixture.Orchestrator.Verify(o => o.TriggerAsync(
            fixture.ProjectId, fixture.UserId, "main",
            It.Is<DeployScope>(s => !s.WaitForChecks),
            DeploymentTriggeredBy.Webhook, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task WithWaitForChecksOn_ANewerPushReplacesTheOneStillWaiting_AndAlsoWaits()
    {
        // The waiting push is a pending deployment, so a newer push supersedes it exactly as plan 4.5
        // supersedes any deployment that has not started, and carries the services it would have deployed.
        await using var fixture = await Fixture.CreateAsync(waitForChecks: true);
        var waiting = await fixture.AddDeploymentAsync(DeploymentStatuses.Pending);

        await fixture.PushAsync(Push(commits: [Commit(modified: ["docs/setup.md"])]));

        fixture.Orchestrator.Verify(o => o.TriggerAsync(
            fixture.ProjectId, fixture.UserId, "main",
            It.Is<DeployScope>(s =>
                s.WaitForChecks &&
                s.DeployTargetIds.Contains(fixture.ServerTargetId) &&
                s.DeployTargetIds.Contains(fixture.WebsiteTargetId)),
            DeploymentTriggeredBy.Webhook, It.IsAny<CancellationToken>()), Times.Once);
        await using var fresh = fixture.NewContext();
        Assert.Equal(DeploymentStatuses.Cancelled, (await fresh.Deployments.SingleAsync(d => d.Id == waiting)).Status);
    }

    internal static object Commit(string[]? added = null, string[]? modified = null, string[]? removed = null) => new
    {
        id = Guid.NewGuid().ToString("N"),
        added = added ?? [],
        modified = modified ?? [],
        removed = removed ?? []
    };

    internal static string Push(object[]? commits, bool forced = false, bool created = false, bool deleted = false)
    {
        var payload = new Dictionary<string, object?>
        {
            ["ref"] = "refs/heads/main",
            ["after"] = "after-sha",
            ["forced"] = forced,
            ["created"] = created,
            ["deleted"] = deleted,
            ["repository"] = new { full_name = "tester/demo" }
        };
        if (commits is not null)
        {
            payload["commits"] = commits;
        }

        return JsonSerializer.Serialize(payload);
    }

    internal static string Sign(string payload, string secret = Secret)
    {
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        return "sha256=" + Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly SqliteConnection _connection;

        private Fixture(SqliteConnection connection)
        {
            _connection = connection;
            Db = NewContext();
        }

        public DeployAIDbContext Db { get; }
        public Mock<IDeploymentOrchestrator> Orchestrator { get; } = new();
        public Guid UserId { get; } = Guid.NewGuid();
        public Guid ProjectId { get; } = Guid.NewGuid();
        public Guid ServerTargetId { get; } = Guid.NewGuid();
        public Guid WebsiteTargetId { get; } = Guid.NewGuid();

        public static async Task<Fixture> CreateAsync(bool serverEverDeployed = true, bool waitForChecks = false)
        {
            // SQLite rather than the in-memory provider: superseding a pending deployment is a
            // conditional UPDATE, which the in-memory provider cannot run.
            var connection = new SqliteConnection("DataSource=:memory:");
            await connection.OpenAsync();
            var fixture = new Fixture(connection);
            await fixture.Db.Database.EnsureCreatedAsync();
            await fixture.SeedAsync(serverEverDeployed, waitForChecks);
            fixture.Orchestrator
                .Setup(o => o.TriggerAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<DeployScope?>(),
                    It.IsAny<DeploymentTriggeredBy>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new TriggerDeploymentResult(Guid.NewGuid(), DeploymentStatuses.Pending, []));
            return fixture;
        }

        public Task PushAsync(string payload)
        {
            var handler = new GitHubWebhookHandler(
                Db,
                Orchestrator.Object,
                new DeploymentCoalescer(Db, TimeProvider.System, NullLogger<DeploymentCoalescer>.Instance),
                Options.Create(new GitHubOptions { WebhookSecret = Secret }),
                NullLogger<GitHubWebhookHandler>.Instance);
            return handler.HandlePushAsync(payload, Sign(payload), CancellationToken.None);
        }

        public DeployAIDbContext NewContext() =>
            new(new DbContextOptionsBuilder<DeployAIDbContext>()
                .UseSqlite(_connection)
                .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
                .Options);

        public async Task<Guid> AddDeploymentAsync(string status)
        {
            var deployment = new Deployment
            {
                Id = Guid.NewGuid(), ProjectId = ProjectId, Branch = "main", Status = status, CreatedAt = DateTimeOffset.UtcNow,
                GitCommitSha = "older-sha"
            };
            foreach (var deployTargetId in new[] { ServerTargetId, WebsiteTargetId })
            {
                deployment.Targets.Add(new DeploymentTarget
                {
                    Id = Guid.NewGuid(), DeploymentId = deployment.Id, DeployTargetId = deployTargetId, ProviderName = "coolify",
                    Status = status, StartedAt = status == DeploymentStatuses.InProgress ? DateTimeOffset.UtcNow : null
                });
            }

            Db.Deployments.Add(deployment);
            await Db.SaveChangesAsync();
            Db.ChangeTracker.Clear();
            return deployment.Id;
        }

        public void VerifyNoTrigger()
        {
            Orchestrator.Verify(o => o.TriggerAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<DeployScope?>(),
                It.IsAny<DeploymentTriggeredBy>(), It.IsAny<CancellationToken>()), Times.Never);
            Orchestrator.Verify(o => o.TriggerAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<string>(),
                It.IsAny<CancellationToken>(), It.IsAny<DeploymentTriggeredBy>()), Times.Never);
        }

        private async Task SeedAsync(bool serverEverDeployed, bool waitForChecks)
        {
            var now = DateTimeOffset.UtcNow;
            var api = new Service { Id = Guid.NewGuid(), ProjectId = ProjectId, Name = "api", Kind = "web", UnitPath = "api" };
            var web = new Service { Id = Guid.NewGuid(), ProjectId = ProjectId, Name = "web", Kind = "static", UnitPath = "client" };
            var credentialId = Guid.NewGuid();
            Db.Users.Add(new User { Id = UserId, GitHubId = 1, GitHubLogin = "tester", GitHubTokenEncrypted = [1], CreatedAt = now, UpdatedAt = now });
            Db.ProviderCredentials.Add(new ProviderCredential
            {
                Id = credentialId, UserId = UserId, ProviderName = "coolify", TokenEncrypted = [1], CreatedAt = now
            });
            Db.Services.AddRange(api, web);
            Db.Projects.Add(new Project
            {
                Id = ProjectId, UserId = UserId, Name = "Demo", GitHubRepoFullName = "tester/demo", DefaultBranch = "main",
                AutoDeployEnabled = true, WaitForChecksBeforeDeploy = waitForChecks, CreatedAt = now, UpdatedAt = now,
                DeployTargets =
                [
                    new DeployTarget { Id = ServerTargetId, ProjectId = ProjectId, ServiceId = api.Id, ProviderName = "coolify", CredentialId = credentialId, ProviderProjectId = "api", ConfigJson = """{"role":"server"}""", CreatedAt = now },
                    new DeployTarget { Id = WebsiteTargetId, ProjectId = ProjectId, ServiceId = web.Id, ProviderName = "coolify", CredentialId = credentialId, ProviderProjectId = "web", ConfigJson = """{"role":"website"}""", CreatedAt = now }
                ]
            });
            var earlier = new Deployment { Id = Guid.NewGuid(), ProjectId = ProjectId, Branch = "main", Status = DeploymentStatuses.Success, CreatedAt = now.AddDays(-1) };
            earlier.Targets.Add(new DeploymentTarget { Id = Guid.NewGuid(), DeploymentId = earlier.Id, DeployTargetId = WebsiteTargetId, ProviderName = "coolify", Status = DeploymentStatuses.Success });
            earlier.Targets.Add(new DeploymentTarget
            {
                Id = Guid.NewGuid(), DeploymentId = earlier.Id, DeployTargetId = ServerTargetId, ProviderName = "coolify",
                Status = serverEverDeployed ? DeploymentStatuses.Success : DeploymentStatuses.Failed
            });
            Db.Deployments.Add(earlier);
            await Db.SaveChangesAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }
}
