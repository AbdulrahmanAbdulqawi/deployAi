using DeployAI.Api.Services;
using DeployAI.Core.Providers;
using DeployAI.Data;
using DeployAI.Data.Entities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace DeployAI.Tests.Services;

/// <summary>
/// Plan item 4.37: the first minutes of a release's runtime output are kept in that release's deploy
/// log. A container that fails Coolify's health check is stopped and removed, and an app that
/// crash-loops is eventually removed by a later deploy; after either, nothing <c>/logs</c> can read
/// still holds why it died. The deploy log outlives both.
/// </summary>
public class RuntimeLogCaptureJobTests
{
    [Fact]
    public async Task WritesTheAppsOutputIntoTheDeployLog_PrefixedAsRuntime_AfterTheLinesAlreadyThere()
    {
        await using var store = await DeployLogStore.CreateAsync();
        await store.AddLogAsync(store.DeploymentTargetId, "Deployment finished.");
        var logs = new ScriptedRuntimeLogs("info: started\nfail: Something[1]");

        await store.Job(logs).RunAsync(store.DeploymentTargetId, CancellationToken.None);

        Assert.Equal(
            ["Deployment finished.", "[runtime] info: started", "[runtime] fail: Something[1]"],
            await store.LogAsync(store.DeploymentTargetId));
    }

    [Fact]
    public async Task ReadsSeveralTimes_AndKeepsEachLineOnce_WhenTheReadsOverlap()
    {
        await using var store = await DeployLogStore.CreateAsync();
        var logs = new ScriptedRuntimeLogs("A\nB", "A\nB\nC", "B\nC\nD");

        await store.Job(logs, reads: 3).RunAsync(store.DeploymentTargetId, CancellationToken.None);

        Assert.Equal(3, logs.Calls);
        Assert.Equal(
            ["[runtime] A", "[runtime] B", "[runtime] C", "[runtime] D"],
            await store.LogAsync(store.DeploymentTargetId));
    }

    [Fact]
    public async Task KeepsALineTheAppGenuinelyRepeated()
    {
        // The same exception twice is two requests failing, and the exception check counts them.
        await using var store = await DeployLogStore.CreateAsync();
        var logs = new ScriptedRuntimeLogs("boom\nboom");

        await store.Job(logs).RunAsync(store.DeploymentTargetId, CancellationToken.None);

        Assert.Equal(["[runtime] boom", "[runtime] boom"], await store.LogAsync(store.DeploymentTargetId));
    }

    [Fact]
    public async Task ARetriedCaptureDoesNotWriteTheSameLinesTwice()
    {
        await using var store = await DeployLogStore.CreateAsync();

        await store.Job(new ScriptedRuntimeLogs("A\nB")).RunAsync(store.DeploymentTargetId, CancellationToken.None);
        await store.Job(new ScriptedRuntimeLogs("A\nB\nC")).RunAsync(store.DeploymentTargetId, CancellationToken.None);

        Assert.Equal(["[runtime] A", "[runtime] B", "[runtime] C"], await store.LogAsync(store.DeploymentTargetId));
    }

    [Fact]
    public async Task StopsAtTheLineCap_AndSaysItStopped()
    {
        await using var store = await DeployLogStore.CreateAsync();
        var logs = new ScriptedRuntimeLogs("1\n2\n3\n4\n5");

        await store.Job(logs, maxLines: 3).RunAsync(store.DeploymentTargetId, CancellationToken.None);

        var log = await store.LogAsync(store.DeploymentTargetId);
        Assert.Equal(["[runtime] 1", "[runtime] 2", "[runtime] 3"], log.Take(3));
        var capped = Assert.Single(log.Skip(3));
        Assert.StartsWith(RuntimeLogCaptureJob.Prefix, capped, StringComparison.Ordinal);
        Assert.Contains("3 lines", capped, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AReadThatFails_WritesOneCouldNotReadLine_NamingTheReason()
    {
        await using var store = await DeployLogStore.CreateAsync();
        var logs = new ScriptedRuntimeLogs { Failure = "Application is not running." };

        await store.Job(logs, reads: 3).RunAsync(store.DeploymentTargetId, CancellationToken.None);

        var line = Assert.Single(await store.LogAsync(store.DeploymentTargetId));
        Assert.Equal(RuntimeLogCaptureJob.CouldNotReadPrefix + "Application is not running.", line);
    }

    [Fact]
    public async Task AProviderWithNoRuntimeLogs_WritesNothing()
    {
        await using var store = await DeployLogStore.CreateAsync();
        var factory = new Mock<IProviderRuntimeLogsFactory>();
        factory.Setup(f => f.GetRuntimeLogs(It.IsAny<string>())).Returns((IProviderRuntimeLogs?)null);

        await store.Job(factory.Object).RunAsync(store.DeploymentTargetId, CancellationToken.None);

        Assert.Empty(await store.LogAsync(store.DeploymentTargetId));
    }

    /// <summary>Answers each read with the next scripted output (the last repeats), or throws.</summary>
    internal sealed class ScriptedRuntimeLogs(params string[] outputs) : IProviderRuntimeLogs
    {
        public string ProviderName => ProviderNameValues.Coolify;
        public string? Failure { get; init; }
        public int Calls { get; private set; }

        public Task<string> GetRuntimeLogsAsync(
            ProviderCredentials credentials, string providerProjectId, int lines, CancellationToken cancellationToken)
        {
            Calls++;
            if (Failure is not null)
            {
                throw new InvalidOperationException(Failure);
            }

            return Task.FromResult(outputs.Length == 0 ? string.Empty : outputs[Math.Min(Calls - 1, outputs.Length - 1)]);
        }
    }

    /// <summary>One Coolify server target with one release, on SQLite.</summary>
    internal sealed class DeployLogStore : IAsyncDisposable
    {
        private readonly SqliteConnection _connection;

        private DeployLogStore(SqliteConnection connection, DeployAIDbContext db)
        {
            _connection = connection;
            Db = db;
        }

        public DeployAIDbContext Db { get; }
        public Guid DeployTargetId { get; private set; }
        public Guid DeploymentTargetId { get; private set; }
        private Guid _projectId;

        public static async Task<DeployLogStore> CreateAsync()
        {
            var connection = new SqliteConnection("DataSource=:memory:");
            connection.Open();
            var db = new DeployAIDbContext(new DbContextOptionsBuilder<DeployAIDbContext>()
                .UseSqlite(connection)
                .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
                .Options);
            await db.Database.EnsureCreatedAsync();
            var store = new DeployLogStore(connection, db);

            var userId = Guid.NewGuid();
            var credentialId = Guid.NewGuid();
            store._projectId = Guid.NewGuid();
            store.DeployTargetId = Guid.NewGuid();

            db.Users.Add(new User
            {
                Id = userId,
                GitHubId = 1,
                GitHubLogin = "tester",
                GitHubTokenEncrypted = [1],
                CreatedAt = DateTimeOffset.UtcNow
            });
            db.ProviderCredentials.Add(new ProviderCredential
            {
                Id = credentialId,
                UserId = userId,
                ProviderName = ProviderNameValues.Coolify,
                TokenEncrypted = [1],
                CreatedAt = DateTimeOffset.UtcNow
            });
            db.Projects.Add(new Project
            {
                Id = store._projectId,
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
                        Id = store.DeployTargetId,
                        ProjectId = store._projectId,
                        ProviderName = ProviderNameValues.Coolify,
                        CredentialId = credentialId,
                        ProviderProjectId = "app-uuid",
                        ConfigJson = """{"role":"server"}""",
                        CreatedAt = DateTimeOffset.UtcNow
                    }
                ]
            });
            await db.SaveChangesAsync();
            store.DeploymentTargetId = await store.AddReleaseAsync(DateTimeOffset.UtcNow);
            return store;
        }

        /// <summary>Another release of the same app, started at <paramref name="startedAt"/>.</summary>
        public async Task<Guid> AddReleaseAsync(DateTimeOffset startedAt)
        {
            var deploymentId = Guid.NewGuid();
            var targetId = Guid.NewGuid();
            Db.Deployments.Add(new Deployment
            {
                Id = deploymentId,
                ProjectId = _projectId,
                Branch = "main",
                CreatedAt = startedAt,
                Targets =
                [
                    new DeploymentTarget
                    {
                        Id = targetId,
                        DeploymentId = deploymentId,
                        DeployTargetId = DeployTargetId,
                        ProviderName = ProviderNameValues.Coolify,
                        Status = DeploymentStatuses.Success,
                        StartedAt = startedAt,
                        CompletedAt = startedAt.AddMinutes(1)
                    }
                ]
            });
            await Db.SaveChangesAsync();
            Db.ChangeTracker.Clear();
            return targetId;
        }

        public async Task AddLogAsync(Guid deploymentTargetId, params string[] lines)
        {
            var next = (await Db.DeploymentLogs.Where(l => l.DeploymentTargetId == deploymentTargetId)
                .Select(l => (int?)l.Sequence).MaxAsync() ?? 0) + 1;
            foreach (var line in lines)
            {
                Db.DeploymentLogs.Add(new DeploymentLog
                {
                    DeploymentTargetId = deploymentTargetId,
                    Sequence = next++,
                    Line = line,
                    LoggedAt = DateTimeOffset.UtcNow
                });
            }

            await Db.SaveChangesAsync();
            Db.ChangeTracker.Clear();
        }

        public async Task<List<string>> LogAsync(Guid deploymentTargetId)
        {
            Db.ChangeTracker.Clear();
            return await Db.DeploymentLogs
                .Where(l => l.DeploymentTargetId == deploymentTargetId)
                .OrderBy(l => l.Sequence)
                .Select(l => l.Line)
                .ToListAsync();
        }

        public async Task<DeployTarget> DeployTargetAsync()
        {
            Db.ChangeTracker.Clear();
            return await Db.DeployTargets.Include(t => t.Credential).SingleAsync(t => t.Id == DeployTargetId);
        }

        public static Mock<IProviderCredentialTokenService> Tokens()
        {
            var tokens = new Mock<IProviderCredentialTokenService>();
            tokens.Setup(t => t.GetTokenAsync(It.IsAny<ProviderCredential>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync("token");
            return tokens;
        }

        public static IProviderRuntimeLogsFactory FactoryFor(IProviderRuntimeLogs logs)
        {
            var factory = new Mock<IProviderRuntimeLogsFactory>();
            factory.Setup(f => f.GetRuntimeLogs(ProviderNameValues.Coolify)).Returns(logs);
            return factory.Object;
        }

        public RuntimeLogCaptureJob Job(IProviderRuntimeLogs logs, int reads = 1, int maxLines = 500) =>
            Job(FactoryFor(logs), reads, maxLines);

        public RuntimeLogCaptureJob Job(IProviderRuntimeLogsFactory factory, int reads = 1, int maxLines = 500) =>
            new(
                Db,
                factory,
                Tokens().Object,
                Microsoft.Extensions.Options.Options.Create(new RuntimeLogCaptureOptions
                {
                    Window = TimeSpan.Zero,
                    Reads = reads,
                    MaxLines = maxLines
                }),
                TimeProvider.System,
                NullLogger<RuntimeLogCaptureJob>.Instance);

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }
}
