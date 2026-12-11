using System.Security.Cryptography;
using System.Text;
using DeployAI.Api.Services.Previews;
using DeployAI.Core.Exceptions;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.Options;
using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace DeployAI.Tests.Services.Previews;

/// <summary>
/// Plan item 5.4 (owner decision D-O): a <c>pull_request</c> delivery for a project that turned previews on
/// ensures one preview environment per pull request, renews its expiry on every push, queues its deploy, and
/// marks it for teardown when the pull request closes. A pull request from a fork is refused with the reason,
/// and a project with previews off gets nothing at all. A real SQLite database, because the one-row-per-pull-
/// request guarantee is the database's unique index as much as the handler's lookup.
/// </summary>
public class PullRequestPreviewHandlerTests
{
    private const string Secret = "webhook-secret";
    private static readonly DateTimeOffset Now = new(2026, 12, 11, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task Opened_CreatesThePreviewEnvironment_ExpiringSevenDaysOut_AndQueuesItsDeploy()
    {
        await using var fixture = await Fixture.CreateAsync(previewsEnabled: true);

        await fixture.DeliverAsync(PullRequest("opened"));

        await using var db = fixture.NewContext();
        var environment = await db.Environments.SingleAsync(e => e.ProjectId == fixture.ProjectId);
        Assert.Equal("pr-12", environment.Name);
        Assert.Equal("preview", environment.Kind);
        Assert.Equal("active", environment.State);
        Assert.Equal("pr-12", environment.CoolifyEnvironmentName);
        Assert.Equal(12, environment.PullRequestNumber);
        Assert.Equal("feature/login", environment.HeadBranch);
        Assert.Equal("head-sha-1", environment.HeadSha);
        Assert.Equal(Now.AddDays(7), environment.ExpiresAt);
        Assert.Equal([(environment.Id, "head-sha-1")], fixture.QueuedDeploys);
    }

    [Fact]
    public async Task Synchronize_KeepsOneEnvironmentPerPullRequest_AndRenewsItFromThisPush()
    {
        await using var fixture = await Fixture.CreateAsync(previewsEnabled: true);
        await fixture.DeliverAsync(PullRequest("opened"));

        fixture.Time.Advance(TimeSpan.FromDays(2));
        await fixture.DeliverAsync(PullRequest("synchronize", sha: "head-sha-2"));

        await using var db = fixture.NewContext();
        var environment = await db.Environments.SingleAsync(e => e.ProjectId == fixture.ProjectId);
        Assert.Equal("head-sha-2", environment.HeadSha);
        Assert.Equal(Now.AddDays(9), environment.ExpiresAt);
        Assert.Equal(2, fixture.QueuedDeploys.Count);
        Assert.Equal((environment.Id, "head-sha-2"), fixture.QueuedDeploys[1]);
    }

    [Fact]
    public async Task Closed_MarksThePreviewForTeardownNow_MergedOrNot()
    {
        await using var fixture = await Fixture.CreateAsync(previewsEnabled: true);
        await fixture.DeliverAsync(PullRequest("opened"));

        fixture.Time.Advance(TimeSpan.FromHours(3));
        await fixture.DeliverAsync(PullRequest("closed", merged: true));

        await using var db = fixture.NewContext();
        var environment = await db.Environments.SingleAsync(e => e.ProjectId == fixture.ProjectId);
        Assert.Equal(Now.AddHours(3), environment.ExpiresAt);
        Assert.Single(fixture.QueuedDeploys);
        // Torn down now, not at the next hourly sweep: a closed PR's preview should not linger up to an hour.
        Assert.Equal([environment.Id], fixture.QueuedTeardowns);
    }

    [Fact]
    public async Task Reopened_AfterTeardown_BringsTheSamePreviewBack()
    {
        await using var fixture = await Fixture.CreateAsync(previewsEnabled: true);
        await fixture.DeliverAsync(PullRequest("opened"));
        await using (var db = fixture.NewContext())
        {
            var removed = await db.Environments.SingleAsync();
            removed.RemovedAt = Now;
            removed.State = "removed";
            await db.SaveChangesAsync();
        }

        await fixture.DeliverAsync(PullRequest("reopened", sha: "head-sha-3"));

        await using var check = fixture.NewContext();
        var environment = await check.Environments.SingleAsync();
        Assert.Null(environment.RemovedAt);
        Assert.Equal("active", environment.State);
        Assert.Equal("head-sha-3", environment.HeadSha);
        Assert.Equal(2, fixture.QueuedDeploys.Count);
    }

    [Fact]
    public async Task AForkedPullRequest_IsRefusedWithTheReason_AndNothingIsBuilt()
    {
        await using var fixture = await Fixture.CreateAsync(previewsEnabled: true);

        await fixture.DeliverAsync(PullRequest("opened", headRepo: "stranger/breeze"));

        await using var db = fixture.NewContext();
        var environment = await db.Environments.SingleAsync(e => e.ProjectId == fixture.ProjectId);
        Assert.Equal("refused", environment.State);
        Assert.Equal(PullRequestPreviewHandler.ForkRefusedReason, environment.StateReason);
        Assert.Empty(fixture.QueuedDeploys);
    }

    [Fact]
    public async Task PreviewsOff_IgnoresThePullRequest_AndWritesNothing()
    {
        await using var fixture = await Fixture.CreateAsync(previewsEnabled: false);

        await fixture.DeliverAsync(PullRequest("opened"));

        await using var db = fixture.NewContext();
        Assert.False(await db.Environments.AnyAsync());
        Assert.Empty(fixture.QueuedDeploys);
    }

    [Fact]
    public async Task ABadSignature_IsRejected_AndWritesNothing()
    {
        await using var fixture = await Fixture.CreateAsync(previewsEnabled: true);

        await Assert.ThrowsAsync<DeployAIException>(() => fixture.DeliverAsync(PullRequest("opened"), signature: "sha256=00"));

        await using var db = fixture.NewContext();
        Assert.False(await db.Environments.AnyAsync());
    }

    private static string PullRequest(
        string action, string sha = "head-sha-1", string headRepo = "tester/breeze", bool merged = false) => $$"""
        {
          "action": "{{action}}",
          "number": 12,
          "pull_request": {
            "number": 12,
            "merged": {{(merged ? "true" : "false")}},
            "head": { "ref": "feature/login", "sha": "{{sha}}", "repo": { "full_name": "{{headRepo}}" } },
            "base": { "ref": "main", "repo": { "full_name": "tester/breeze" } }
          },
          "repository": { "full_name": "tester/breeze" }
        }
        """;

    private static string Sign(string payload)
    {
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(Secret));
        return "sha256=" + Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();
    }

    internal sealed class ManualTime(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public void Advance(TimeSpan by) => _now += by;

        public override DateTimeOffset GetUtcNow() => _now;
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly SqliteConnection _connection;
        private readonly Mock<IBackgroundJobClient> _jobs = new();

        private Fixture(SqliteConnection connection)
        {
            _connection = connection;
            _jobs.Setup(j => j.Create(It.IsAny<Job>(), It.IsAny<IState>()))
                .Callback<Job, IState>((job, _) =>
                {
                    if (job.Type == typeof(PreviewDeployJob))
                    {
                        QueuedDeploys.Add(((Guid)job.Args[0], (string)job.Args[1]));
                    }
                    else if (job.Type == typeof(DeployAI.Api.Services.PreviewTeardownJob))
                    {
                        QueuedTeardowns.Add((Guid)job.Args[0]);
                    }
                })
                .Returns("job-1");
        }

        public Guid ProjectId { get; } = Guid.NewGuid();
        public ManualTime Time { get; } = new(Now);
        public List<(Guid EnvironmentId, string HeadSha)> QueuedDeploys { get; } = [];
        public List<Guid> QueuedTeardowns { get; } = [];

        public static async Task<Fixture> CreateAsync(bool previewsEnabled)
        {
            var connection = new SqliteConnection("DataSource=:memory:");
            await connection.OpenAsync();
            var fixture = new Fixture(connection);
            await using var db = fixture.NewContext();
            await db.Database.EnsureCreatedAsync();
            var userId = Guid.NewGuid();
            db.Users.Add(new User
            {
                Id = userId, GitHubId = 1, GitHubLogin = "tester", GitHubTokenEncrypted = [1],
                CreatedAt = Now, UpdatedAt = Now
            });
            db.Projects.Add(new Project
            {
                Id = fixture.ProjectId, UserId = userId, Name = "breeze", GitHubRepoFullName = "tester/breeze",
                DefaultBranch = "main", PreviewsEnabled = previewsEnabled, CreatedAt = Now, UpdatedAt = Now
            });
            await db.SaveChangesAsync();
            return fixture;
        }

        public async Task DeliverAsync(string payload, string? signature = null)
        {
            await using var db = NewContext();
            var handler = new PullRequestPreviewHandler(
                db,
                _jobs.Object,
                Options.Create(new GitHubOptions { WebhookSecret = Secret }),
                Time,
                NullLogger<PullRequestPreviewHandler>.Instance);
            await handler.HandleAsync(payload, signature ?? Sign(payload), CancellationToken.None);
        }

        public DeployAIDbContext NewContext() =>
            new(new DbContextOptionsBuilder<DeployAIDbContext>()
                .UseSqlite(_connection)
                .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
                .Options);

        public async ValueTask DisposeAsync() => await _connection.DisposeAsync();
    }
}
