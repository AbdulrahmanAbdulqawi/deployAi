using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DeployAI.Api.Services;
using DeployAI.Core.Deployments;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace DeployAI.Tests.Services;

/// <summary>
/// Plan item 3.46: a push deploys only the services whose watched files it changed, records every skipped
/// one with its reason, and deploys everything whenever it cannot tell what changed.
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
        private Fixture(DeployAIDbContext db) => Db = db;

        public DeployAIDbContext Db { get; }
        public Mock<IDeploymentOrchestrator> Orchestrator { get; } = new();
        public Guid UserId { get; } = Guid.NewGuid();
        public Guid ProjectId { get; } = Guid.NewGuid();
        public Guid ServerTargetId { get; } = Guid.NewGuid();
        public Guid WebsiteTargetId { get; } = Guid.NewGuid();

        public static async Task<Fixture> CreateAsync(bool serverEverDeployed = true)
        {
            var options = new DbContextOptionsBuilder<DeployAIDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .Options;
            var fixture = new Fixture(new DeployAIDbContext(options));
            await fixture.SeedAsync(serverEverDeployed);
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
                Options.Create(new GitHubOptions { WebhookSecret = Secret }),
                NullLogger<GitHubWebhookHandler>.Instance);
            return handler.HandlePushAsync(payload, Sign(payload), CancellationToken.None);
        }

        public void VerifyNoTrigger()
        {
            Orchestrator.Verify(o => o.TriggerAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<DeployScope?>(),
                It.IsAny<DeploymentTriggeredBy>(), It.IsAny<CancellationToken>()), Times.Never);
            Orchestrator.Verify(o => o.TriggerAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<string>(),
                It.IsAny<CancellationToken>(), It.IsAny<DeploymentTriggeredBy>()), Times.Never);
        }

        private async Task SeedAsync(bool serverEverDeployed)
        {
            var now = DateTimeOffset.UtcNow;
            var api = new Service { Id = Guid.NewGuid(), ProjectId = ProjectId, Name = "api", Kind = "web", UnitPath = "api" };
            var web = new Service { Id = Guid.NewGuid(), ProjectId = ProjectId, Name = "web", Kind = "static", UnitPath = "client" };
            Db.Users.Add(new User { Id = UserId, GitHubId = 1, GitHubLogin = "tester", CreatedAt = now, UpdatedAt = now });
            Db.Services.AddRange(api, web);
            Db.Projects.Add(new Project
            {
                Id = ProjectId, UserId = UserId, Name = "Demo", GitHubRepoFullName = "tester/demo", DefaultBranch = "main",
                AutoDeployEnabled = true, CreatedAt = now, UpdatedAt = now,
                DeployTargets =
                [
                    new DeployTarget { Id = ServerTargetId, ProjectId = ProjectId, ServiceId = api.Id, ProviderName = "coolify", CredentialId = Guid.NewGuid(), ProviderProjectId = "api", ConfigJson = """{"role":"server"}""", CreatedAt = now },
                    new DeployTarget { Id = WebsiteTargetId, ProjectId = ProjectId, ServiceId = web.Id, ProviderName = "coolify", CredentialId = Guid.NewGuid(), ProviderProjectId = "web", ConfigJson = """{"role":"website"}""", CreatedAt = now }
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

        public ValueTask DisposeAsync() => Db.DisposeAsync();
    }
}
