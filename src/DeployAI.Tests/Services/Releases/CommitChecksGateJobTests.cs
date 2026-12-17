using System.Net;
using DeployAI.Api.Services;
using DeployAI.Api.Services.Releases;
using DeployAI.Core.Deployments;
using DeployAI.Core.Security;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.GitHub;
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
using RichardSzalay.MockHttp;

namespace DeployAI.Tests.Services.Releases;

/// <summary>
/// Plan item 5.3: a push to a project that asked to wait for its GitHub checks is held as a pending
/// deployment until they finish. Exercised through the real <see cref="GitHubService"/> against faked
/// GitHub responses (the HTTP boundary) and a real SQLite database, because the gate is wiring: what
/// GitHub said, read correctly, turned into a deploy or a recorded skip.
/// </summary>
public class CommitChecksGateJobTests
{
    private const string Sha = "abc1234def5678abc1234def5678abc1234def56";
    private const string StatusUrl = $"https://api.github.com/repos/tester/demo/commits/{Sha}/status";
    private const string CheckRunsUrl = $"https://api.github.com/repos/tester/demo/commits/{Sha}/check-runs*";

    [Fact]
    public async Task AllChecksGreen_StartsTheHeldDeployment_AndSaysWhichPassed()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.GitHubReports(
            statuses: """[{ "context": "ci/circleci", "state": "success" }]""",
            checkRuns: """[{ "name": "build", "status": "completed", "conclusion": "success" }, { "name": "lint", "status": "completed", "conclusion": "skipped" }]""");

        await fixture.RunAsync(attempt: 0);

        Assert.Equal(fixture.HeldTargetIdsInOrder, fixture.EnqueuedRunners);
        Assert.Empty(fixture.ScheduledGates);
        await using var db = fixture.NewContext();
        Assert.Equal(DeploymentStatuses.Pending, (await db.Deployments.SingleAsync(d => d.Id == fixture.DeploymentId)).Status);
        Assert.Contains(await fixture.LogLinesAsync(),
            l => l == "Your GitHub checks for abc1234 passed (ci/circleci, build, lint); deploying.");
    }

    [Fact]
    public async Task AFailedCheck_DoesNotDeploy_AndRecordsASkippedDeploymentWithThePlainReason()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.GitHubReports(
            statuses: """[{ "context": "ci/circleci", "state": "failure" }]""",
            checkRuns: """[{ "name": "build", "status": "completed", "conclusion": "failure" }, { "name": "lint", "status": "in_progress", "conclusion": null }, { "name": "test", "status": "completed", "conclusion": "success" }]""");

        await fixture.RunAsync(attempt: 0);

        Assert.Empty(fixture.EnqueuedRunners);
        Assert.Empty(fixture.ScheduledGates);
        const string reason = "Not deployed: the checks for abc1234 failed (ci/circleci, build)";
        await using var db = fixture.NewContext();
        var deployment = await db.Deployments.Include(d => d.Targets).SingleAsync(d => d.Id == fixture.DeploymentId);
        Assert.Equal(DeploymentStatuses.Skipped, deployment.Status);
        Assert.NotNull(deployment.CompletedAt);
        Assert.All(deployment.Targets, t =>
        {
            Assert.Equal(DeploymentStatuses.Skipped, t.Status);
            Assert.Equal(ServiceReleaseStageValues.Skipped, t.Stage);
            Assert.Equal(reason, t.SkipReason);
        });
        Assert.Contains(await fixture.LogLinesAsync(), l => l == reason);
    }

    [Fact]
    public async Task ChecksStillRunning_ChecksAgainLater_WithABackoff_AndDeploysNothingYet()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.GitHubReports(
            statuses: """[{ "context": "ci/circleci", "state": "pending" }]""",
            checkRuns: """[{ "name": "build", "status": "queued", "conclusion": null }]""");

        await fixture.RunAsync(attempt: 2);

        Assert.Empty(fixture.EnqueuedRunners);
        var (attempt, delay) = Assert.Single(fixture.ScheduledGates);
        Assert.Equal(3, attempt);
        Assert.True(delay > TimeSpan.FromSeconds(30) && delay <= TimeSpan.FromMinutes(10), $"delay was {delay}");
        await using var db = fixture.NewContext();
        Assert.Equal(DeploymentStatuses.Pending, (await db.Deployments.SingleAsync(d => d.Id == fixture.DeploymentId)).Status);
    }

    [Fact]
    public async Task ChecksStillRunningAfterAnHour_GiveUp_AndRecordTheTimeoutReason()
    {
        await using var fixture = await Fixture.CreateAsync(heldFor: TimeSpan.FromMinutes(61));
        fixture.GitHubReports(
            statuses: "[]",
            checkRuns: """[{ "name": "build", "status": "in_progress", "conclusion": null }]""");

        await fixture.RunAsync(attempt: 9);

        Assert.Empty(fixture.EnqueuedRunners);
        Assert.Empty(fixture.ScheduledGates);
        await using var db = fixture.NewContext();
        var deployment = await db.Deployments.Include(d => d.Targets).SingleAsync(d => d.Id == fixture.DeploymentId);
        Assert.Equal(DeploymentStatuses.Skipped, deployment.Status);
        Assert.All(deployment.Targets, t =>
            Assert.Equal("Not deployed: the checks for abc1234 were still running after 60 minutes (build)", t.SkipReason));
    }

    [Fact]
    public async Task ARecheckIsNeverScheduledPastTheHour()
    {
        await using var fixture = await Fixture.CreateAsync(heldFor: TimeSpan.FromMinutes(59));
        fixture.GitHubReports(statuses: "[]", checkRuns: """[{ "name": "build", "status": "in_progress", "conclusion": null }]""");

        await fixture.RunAsync(attempt: 8);

        var (_, delay) = Assert.Single(fixture.ScheduledGates);
        Assert.True(delay <= TimeSpan.FromMinutes(1), $"delay was {delay}");
    }

    [Fact]
    public async Task NoChecksAtAll_Deploys_AndTheLogSaysThereWasNothingToWaitFor()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.GitHubReports(statuses: "[]", checkRuns: "[]");

        await fixture.RunAsync(attempt: 0);

        Assert.Equal(fixture.HeldTargetIdsInOrder, fixture.EnqueuedRunners);
        Assert.Contains(await fixture.LogLinesAsync(),
            l => l == "GitHub reports no checks for abc1234, so there was nothing to wait for; deploying.");
    }

    [Fact]
    public async Task DeployAtsOwnStatusesAndChecks_AreIgnored()
    {
        // DeployAt reports its own releases as deployat/production; waiting on it would wait on itself,
        // and its failure from an earlier release would block every later one.
        await using var fixture = await Fixture.CreateAsync();
        fixture.GitHubReports(
            statuses: """[{ "context": "deployat/production", "state": "failure" }, { "context": "deployat/preview", "state": "pending" }, { "context": "ci", "state": "success" }]""",
            checkRuns: """[{ "name": "deployat/production", "status": "in_progress", "conclusion": null }]""");

        await fixture.RunAsync(attempt: 0);

        Assert.Equal(fixture.HeldTargetIdsInOrder, fixture.EnqueuedRunners);
        Assert.Contains(await fixture.LogLinesAsync(), l => l == "Your GitHub checks for abc1234 passed (ci); deploying.");
    }

    [Fact]
    public async Task ChecksThatCouldNotBeRead_AreNotTakenAsNoChecks_AndAreAskedAgain()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Http.When(HttpMethod.Get, StatusUrl).Respond(HttpStatusCode.InternalServerError);
        fixture.Http.When(HttpMethod.Get, CheckRunsUrl).Respond("application/json", """{ "total_count": 0, "check_runs": [] }""");

        await fixture.RunAsync(attempt: 0);

        Assert.Empty(fixture.EnqueuedRunners);
        Assert.Single(fixture.ScheduledGates);
    }

    [Fact]
    public async Task ADeploymentANewerPushReplaced_IsLeftAlone_AndGitHubIsNotAsked()
    {
        await using var fixture = await Fixture.CreateAsync();
        await using (var db = fixture.NewContext())
        {
            await new DeploymentCoalescer(db, TimeProvider.System, NullLogger<DeploymentCoalescer>.Instance)
                .SupersedePendingAsync(fixture.ProjectId, "newer-sha", null, CancellationToken.None);
        }
        var anyGitHubCall = fixture.Http.When("*").Respond(HttpStatusCode.OK);

        await fixture.RunAsync(attempt: 0);

        Assert.Empty(fixture.EnqueuedRunners);
        Assert.Empty(fixture.ScheduledGates);
        Assert.Equal(0, fixture.Http.GetMatchCount(anyGitHubCall));
        await using var fresh = fixture.NewContext();
        Assert.Equal(DeploymentStatuses.Cancelled, (await fresh.Deployments.SingleAsync(d => d.Id == fixture.DeploymentId)).Status);
    }

    [Theory]
    [InlineData("timed_out", CommitChecksOutcome.Failed)]
    [InlineData("cancelled", CommitChecksOutcome.Failed)]
    [InlineData("startup_failure", CommitChecksOutcome.Failed)]
    [InlineData("neutral", CommitChecksOutcome.Passed)]
    [InlineData("skipped", CommitChecksOutcome.Passed)]
    public void ACompletedCheckRunsConclusion_DecidesTheOutcome(string conclusion, CommitChecksOutcome expected)
    {
        var verdict = CommitChecksVerdict.Evaluate(new GitHubCommitChecks(
            [], [new GitHubCheckRunEntry("build", "completed", conclusion)]));

        Assert.Equal(expected, verdict.Outcome);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly SqliteConnection _connection;
        private readonly DateTimeOffset _now = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

        private Fixture(SqliteConnection connection) => _connection = connection;

        public MockHttpMessageHandler Http { get; } = new();
        public Guid ProjectId { get; } = Guid.NewGuid();
        public Guid DeploymentId { get; } = Guid.NewGuid();
        public List<Guid> HeldTargetIdsInOrder { get; } = [];
        public List<Guid> EnqueuedRunners { get; } = [];
        public List<(int Attempt, TimeSpan Delay)> ScheduledGates { get; } = [];

        public static async Task<Fixture> CreateAsync(TimeSpan? heldFor = null)
        {
            var connection = new SqliteConnection("DataSource=:memory:");
            await connection.OpenAsync();
            var fixture = new Fixture(connection);
            await using var db = fixture.NewContext();
            await db.Database.EnsureCreatedAsync();
            await fixture.SeedAsync(db, heldFor ?? TimeSpan.FromSeconds(30));
            return fixture;
        }

        public DeployAIDbContext NewContext() =>
            new(new DbContextOptionsBuilder<DeployAIDbContext>()
                .UseSqlite(_connection)
                .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
                .Options);

        public void GitHubReports(string statuses, string checkRuns)
        {
            Http.When(HttpMethod.Get, StatusUrl)
                .Respond("application/json", $$"""{ "state": "pending", "statuses": {{statuses}} }""");
            Http.When(HttpMethod.Get, CheckRunsUrl)
                .Respond("application/json", $$"""{ "total_count": 0, "check_runs": {{checkRuns}} }""");
        }

        public async Task RunAsync(int attempt)
        {
            var jobs = new Mock<IBackgroundJobClient>();
            jobs.Setup(x => x.Create(It.IsAny<Job>(), It.IsAny<IState>()))
                .Callback<Job, IState>((job, state) =>
                {
                    if (job.Type == typeof(DeploymentJobRunner))
                    {
                        EnqueuedRunners.Add((Guid)job.Args[0]);
                    }
                    else if (job.Type == typeof(CommitChecksGateJob) && state is ScheduledState scheduled)
                    {
                        Assert.Equal(DeploymentId, (Guid)job.Args[0]);
                        ScheduledGates.Add(((int)job.Args[1], scheduled.EnqueueAt - _now.UtcDateTime));
                    }
                })
                .Returns("job-id");
            var encryption = new Mock<IEncryptionService>();
            encryption.Setup(e => e.Decrypt(It.IsAny<byte[]>())).Returns("token");
            var gitHub = new GitHubService(
                Http.ToHttpClient(),
                Options.Create(new GitHubOptions { ClientId = "id", ClientSecret = "secret", CallbackPath = "/callback" }),
                Options.Create(new AppOptions()));

            await using var db = NewContext();
            var job = new CommitChecksGateJob(
                db, gitHub, encryption.Object, jobs.Object, new FixedClock(_now), NullLogger<CommitChecksGateJob>.Instance);
            await job.RunAsync(DeploymentId, attempt, CancellationToken.None);
        }

        public async Task<List<string>> LogLinesAsync()
        {
            await using var db = NewContext();
            return await db.DeploymentLogs
                .Where(l => l.DeploymentTarget.DeploymentId == DeploymentId)
                .Select(l => l.Line)
                .ToListAsync();
        }

        private async Task SeedAsync(DeployAIDbContext db, TimeSpan heldFor)
        {
            var userId = Guid.NewGuid();
            var api = new Service { Id = Guid.NewGuid(), ProjectId = ProjectId, Name = "api", Kind = "web", UnitPath = "api" };
            var web = new Service { Id = Guid.NewGuid(), ProjectId = ProjectId, Name = "web", Kind = "static", UnitPath = "client" };
            var serverTargetId = Guid.NewGuid();
            var websiteTargetId = Guid.NewGuid();
            var credentialId = Guid.NewGuid();
            db.Users.Add(new User { Id = userId, GitHubId = 1, GitHubLogin = "tester", GitHubTokenEncrypted = [1], CreatedAt = _now, UpdatedAt = _now });
            db.ProviderCredentials.Add(new ProviderCredential { Id = credentialId, UserId = userId, ProviderName = "coolify", TokenEncrypted = [1], CreatedAt = _now });
            db.Services.AddRange(api, web);
            db.Projects.Add(new Project
            {
                Id = ProjectId, UserId = userId, Name = "Demo", GitHubRepoFullName = "tester/demo", DefaultBranch = "main",
                AutoDeployEnabled = true, WaitForChecksBeforeDeploy = true, CreatedAt = _now, UpdatedAt = _now,
                DeployTargets =
                [
                    new DeployTarget { Id = serverTargetId, ProjectId = ProjectId, ServiceId = api.Id, ProviderName = "coolify", CredentialId = credentialId, ProviderProjectId = "api", ConfigJson = """{"role":"server"}""", CreatedAt = _now },
                    new DeployTarget { Id = websiteTargetId, ProjectId = ProjectId, ServiceId = web.Id, ProviderName = "coolify", CredentialId = credentialId, ProviderProjectId = "web", ConfigJson = """{"role":"website"}""", CreatedAt = _now }
                ]
            });

            var created = _now - heldFor;
            var deployment = new Deployment
            {
                Id = DeploymentId, ProjectId = ProjectId, Branch = "main", Status = DeploymentStatuses.Pending,
                TriggeredBy = DeploymentTriggeredByValues.Webhook, CreatedAt = created, GitCommitSha = Sha
            };
            var serverRow = new DeploymentTarget
            {
                Id = Guid.NewGuid(), DeploymentId = DeploymentId, DeployTargetId = serverTargetId, ProviderName = "coolify",
                Status = DeploymentStatuses.Pending, Stage = ServiceReleaseStageValues.Queued
            };
            var websiteRow = new DeploymentTarget
            {
                Id = Guid.NewGuid(), DeploymentId = DeploymentId, DeployTargetId = websiteTargetId, ProviderName = "coolify",
                Status = DeploymentStatuses.Pending, Stage = ServiceReleaseStageValues.Queued
            };
            deployment.Targets.Add(serverRow);
            deployment.Targets.Add(websiteRow);
            db.Deployments.Add(deployment);
            db.DeploymentLogs.Add(new DeploymentLog
            {
                DeploymentTargetId = serverRow.Id, Sequence = 0, LoggedAt = created,
                Line = "Waiting for your GitHub checks on abc1234 to finish before deploying."
            });
            await db.SaveChangesAsync();

            // The run order the orchestrator would use: the server before the website that calls it.
            var project = await db.Projects.Include(p => p.DeployTargets).SingleAsync(p => p.Id == ProjectId);
            HeldTargetIdsInOrder.AddRange(DeploymentOrchestrator.OrderDeploymentTargetIds(
                deployment, project, [serverRow.Id, websiteRow.Id], [api, web]));
        }

        public async ValueTask DisposeAsync()
        {
            Http.Dispose();
            await _connection.DisposeAsync();
        }
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
