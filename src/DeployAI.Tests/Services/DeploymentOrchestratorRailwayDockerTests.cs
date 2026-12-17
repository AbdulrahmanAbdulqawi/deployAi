using DeployAI.Api.Hubs;
using DeployAI.Api.Services;
using DeployAI.Api.Services.Detection;
using DeployAI.Core.Deployments;
using DeployAI.Core.Detection;
using DeployAI.Core.Providers;
using DeployAI.Core.Security;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.GitHub;
using DeployAI.Infrastructure.Options;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using static DeployAI.Tests.GitHub.DockerBuildEnvironmentResolverTests;

namespace DeployAI.Tests.Services;

/// <summary>
/// A Railway target that builds from a Dockerfile is told where to build from by the unit detection
/// bound to it at the commit this deploy builds (plan item 1.29), not by a heuristic re-read of the
/// Dockerfile at the branch.
/// </summary>
/// <remarks>
/// D12 (docs/research/deployat-current-detection.md): <c>apps/api/Dockerfile</c> with
/// <c>COPY apps/api/package.json ./</c> -- paths from the repository root. The heuristic gave it the
/// context <c>apps/api</c>, where no <c>apps/api/package.json</c> exists, and the build failed. And it
/// read the Dockerfile at the branch, not the pinned SHA (DD-1), so a deploy of an older commit was
/// configured from a newer file. These drive the real job runner with a faked Railway provider and
/// read the environment it is handed.
/// </remarks>
public class DeploymentOrchestratorRailwayDockerTests
{
    private const string PinnedSha = "abc123";

    // What the target stores for D12: the service folder, which the heuristic took for the context.
    private const string D12TargetConfig =
        """{"role":"server","framework":"docker","rootDirectory":"apps/api","serviceDirectory":"apps/api"}""";

    private const string D12Dockerfile = """
        FROM node:20
        WORKDIR /app
        COPY apps/api/package.json ./
        RUN npm install
        COPY apps/api/ ./
        CMD ["node", "index.js"]
        """;

    [Fact]
    public async Task ABoundDockerfileUnitDecidesTheRailwayBuild_WithoutReadingTheDockerfileAgain()
    {
        await using var harness = await Harness.CreateAsync(D12TargetConfig);
        harness.BindUnit(DockerfileUnit("apps/api", Context(""), "apps/api/Dockerfile"));

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        var environment = Assert.Single(harness.Environments);
        Assert.Equal(".", environment["rootDirectory"]);
        Assert.Equal("true", environment["dockerUsesRepositoryRoot"]);
        Assert.Equal("apps/api/Dockerfile", environment["dockerfilePath"]);
        Assert.Equal("apps/api", environment["serviceDirectory"]);

        harness.GitHub.Verify(
            g => g.GetFileContentAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
        harness.Detection.Verify(
            d => d.DetectForTargetAsync(It.IsAny<Project>(), It.IsAny<DeployTarget>(), PinnedSha, It.IsAny<CancellationToken>()),
            Times.AtLeastOnce);

        Assert.Contains(
            "Building from apps/api/Dockerfile with context the repository root (detected).",
            await harness.LogLinesAsync());
    }

    // Plan item 1.41: with no settled unit the build is the one the target stores. The fallback used to
    // re-read the Dockerfile and re-guess the context from its COPY lines -- D12's wrong answer, given
    // again whenever detection could not answer.

    [Fact]
    public async Task WithNoBoundUnit_TheStoredPathsAreUsed_AndTheDockerfileIsNotRead()
    {
        await using var harness = await Harness.CreateAsync(D12TargetConfig);
        harness.GitHub
            .Setup(g => g.GetFileContentAsync(
                It.IsAny<string>(), "tester", "demo", "apps/api/Dockerfile", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(D12Dockerfile);

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        harness.GitHub.Verify(
            g => g.GetFileContentAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), "apps/api/Dockerfile", It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Never);

        var environment = Assert.Single(harness.Environments);
        Assert.Equal("apps/api", environment["rootDirectory"]);
        Assert.Equal("apps/api", environment["serviceDirectory"]);
        Assert.False(environment.ContainsKey("dockerfilePath"));
        Assert.False(environment.ContainsKey("dockerUsesRepositoryRoot"));

        Assert.Contains(
            "Building from the configured Dockerfile apps/api/Dockerfile with context apps/api; "
            + "detection could not settle the build (the repository was not read in this test).",
            await harness.LogLinesAsync());
    }

    [Fact]
    public async Task WithNoBoundUnit_AConfiguredDockerfilePathIsKeptAsStored()
    {
        await using var harness = await Harness.CreateAsync(
            """{"role":"server","framework":"docker","rootDirectory":".","serviceDirectory":"apps/api","dockerfilePath":"docker/api.Dockerfile","dockerUsesRepositoryRoot":true}""");

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        var environment = Assert.Single(harness.Environments);
        Assert.Equal(".", environment["rootDirectory"]);
        Assert.Equal("docker/api.Dockerfile", environment["dockerfilePath"]);
        Assert.Equal("true", environment["dockerUsesRepositoryRoot"]);
        Assert.Equal("apps/api", environment["serviceDirectory"]);
        harness.GitHub.Verify(
            g => g.GetFileContentAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ADetectionThatThrows_KeepsTheStoredPaths_AndTheDeployGoesOn()
    {
        await using var harness = await Harness.CreateAsync(D12TargetConfig);
        harness.Detection
            .Setup(d => d.DetectForTargetAsync(It.IsAny<Project>(), It.IsAny<DeployTarget>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("GitHub said no"));
        harness.GitHub
            .Setup(g => g.GetFileContentAsync(
                It.IsAny<string>(), "tester", "demo", "apps/api/Dockerfile", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(D12Dockerfile);

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        var environment = Assert.Single(harness.Environments);
        Assert.Equal("apps/api", environment["rootDirectory"]);
        Assert.False(environment.ContainsKey("dockerfilePath"));
        Assert.Equal(DeploymentStatuses.Success, await harness.TargetStatusAsync());
        Assert.Contains(await harness.LogLinesAsync(), line =>
            line.StartsWith("Building from the configured Dockerfile apps/api/Dockerfile with context apps/api; ", StringComparison.Ordinal)
            && line.Contains("detection failed: GitHub said no", StringComparison.Ordinal));
        harness.GitHub.Verify(
            g => g.GetFileContentAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), "apps/api/Dockerfile", It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    internal sealed class Harness : IAsyncDisposable
    {
        private readonly SqliteConnection _connection;

        private Harness(SqliteConnection connection, DeployAIDbContext db)
        {
            _connection = connection;
            Db = db;
        }

        public DeployAIDbContext Db { get; }
        public DeploymentJobRunner Runner { get; private set; } = null!;
        public Guid DeploymentTargetId { get; private set; }
        public Mock<IGitHubService> GitHub { get; } = new();
        public Mock<IDetectionService> Detection { get; } = new();
        public List<Dictionary<string, string>> Environments { get; } = [];

        /// <summary>The cron sync (plan item 3.18); a recording mock that schedules nothing.</summary>
        public Mock<DeployAI.Api.Services.AppModel.ICronTaskSync> CronTasks { get; } = new() { DefaultValue = DefaultValue.Mock };

        public void BindUnit(DeployableUnit unit) =>
            Detection
                .Setup(d => d.DetectForTargetAsync(It.IsAny<Project>(), It.IsAny<DeployTarget>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new TargetDetection(null, null, unit, null, false));

        public static async Task<Harness> CreateAsync(string targetConfigJson)
        {
            var connection = new SqliteConnection("DataSource=:memory:");
            connection.Open();
            var db = new DeployAIDbContext(new DbContextOptionsBuilder<DeployAIDbContext>()
                .UseSqlite(connection)
                .Options);
            await db.Database.EnsureCreatedAsync();
            var harness = new Harness(connection, db);

            // Not read unless a test says otherwise, as when the repository cannot be read.
            harness.Detection
                .Setup(d => d.DetectForTargetAsync(It.IsAny<Project>(), It.IsAny<DeployTarget>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new TargetDetection(null, null, null, "the repository was not read in this test", false));

            var userId = Guid.NewGuid();
            var credentialId = Guid.NewGuid();
            var projectId = Guid.NewGuid();
            var deploymentId = Guid.NewGuid();
            var deployTargetId = Guid.NewGuid();
            harness.DeploymentTargetId = Guid.NewGuid();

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
                ProviderName = ProviderNameValues.Railway,
                TokenEncrypted = [1],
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
                        Id = deployTargetId,
                        ProjectId = projectId,
                        ProviderName = ProviderNameValues.Railway,
                        CredentialId = credentialId,
                        ProviderProjectId = "svc_1|env_1",
                        ConfigJson = targetConfigJson,
                        CreatedAt = DateTimeOffset.UtcNow
                    }
                ]
            });
            db.Deployments.Add(new Deployment
            {
                Id = deploymentId,
                ProjectId = projectId,
                Branch = "main",
                GitCommitSha = PinnedSha,
                CreatedAt = DateTimeOffset.UtcNow,
                Targets =
                [
                    new DeploymentTarget
                    {
                        Id = harness.DeploymentTargetId,
                        DeploymentId = deploymentId,
                        DeployTargetId = deployTargetId,
                        ProviderName = ProviderNameValues.Railway
                    }
                ]
            });
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();

            var railway = new Mock<IDeploymentProvider>();
            railway
                .Setup(p => p.TriggerDeploymentAsync(
                    It.IsAny<ProviderCredentials>(), It.IsAny<string?>(), It.IsAny<string>(),
                    It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()))
                .Callback((ProviderCredentials _, string? _, string _, IReadOnlyDictionary<string, string> environment, CancellationToken _) =>
                    harness.Environments.Add(new Dictionary<string, string>(environment)))
                .ReturnsAsync(new DeploymentResponse("dep_1", null));
            railway
                .Setup(p => p.StreamLogsAsync(It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns(NoLines());
            railway
                .Setup(p => p.GetStatusAsync(It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new DeploymentStatus(DeploymentStatusKind.Success, null, null));

            var providers = new Mock<IProviderFactory>();
            providers.Setup(f => f.GetProvider(ProviderNameValues.Railway)).Returns(railway.Object);

            var encryption = new Mock<IEncryptionService>();
            encryption.Setup(e => e.Decrypt(It.IsAny<byte[]>())).Returns("gh-token");

            var tokens = new Mock<IProviderCredentialTokenService>();
            tokens.Setup(t => t.GetTokenAsync(It.IsAny<ProviderCredential>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync("railway-token");

            var requiredConfiguration = new Mock<IRequiredConfigurationCheck>();
            requiredConfiguration
                .Setup(c => c.CheckAsync(It.IsAny<Project>(), It.IsAny<DeployTarget>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new RequiredConfigurationResult([], false, null));

            var storage = new Mock<IObjectStorageAutoProvisioner>();
            storage
                .Setup(s => s.EnsureAsync(It.IsAny<Project>(), It.IsAny<DeployTarget>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ObjectStorageAutoOutcome(false, null));

            var runtime = new Mock<IRuntimeExceptionCheck>();
            runtime
                .Setup(r => r.ScanAsync(It.IsAny<DeployTarget>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new RuntimeExceptionScan([], true, "not read in this test"));

            var management = new Mock<IProviderManagementFactory>();
            management.Setup(f => f.GetManagement(It.IsAny<string>())).Returns((IProviderManagement?)null);

            var configSync = new Mock<IProviderApplicationConfigSyncFactory>();
            var hub = new Mock<IHubContext<DeploymentHub>> { DefaultValue = DefaultValue.Mock };

            harness.Runner = new DeploymentJobRunner(
                db,
                providers.Object,
                encryption.Object,
                tokens.Object,
                harness.GitHub.Object,
                new Mock<IRailwayDatabaseProvisioningService>().Object,
                new Mock<IFrontendEnvironmentWiringService>().Object,
                Mock.Of<DeployAI.Api.Services.AppModel.IServiceEnvironmentWriter>(w => w.WriteAsync(It.IsAny<Project>(), It.IsAny<DeployTarget>(), It.IsAny<Deployment>(), It.IsAny<ProviderCredentials>(), It.IsAny<CancellationToken>()) == Task.FromResult(new DeployAI.Api.Services.AppModel.ServiceEnvWriteResult(false, Array.Empty<string>()))),
                harness.CronTasks.Object,
                Mock.Of<DeployAI.Api.Services.AppModel.IVolumeSync>(v => v.SyncAsync(It.IsAny<Project>(), It.IsAny<DeployTarget>(), It.IsAny<ProviderCredentials>(), It.IsAny<CancellationToken>()) == Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>())),
                Mock.Of<DeployAI.Api.Services.AppModel.IDatastoreProvisioningService>(d => d.EnsureRequestedAsync(It.IsAny<Project>(), It.IsAny<CancellationToken>()) == Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>())),
                Mock.Of<DeployAI.Api.Services.AppModel.IWorkerStagePullRequestService>(),
                new Mock<ISsrWebsiteBuildProvisioner>().Object,
                storage.Object,
                requiredConfiguration.Object,
                runtime.Object,
                management.Object,
                new Mock<IServerDockerfileProvisioner>().Object,
                harness.Detection.Object,
                configSync.Object,
                new DeploymentFailureAnalyzer(),
                hub.Object,
                Microsoft.Extensions.Options.Options.Create(new AnthropicOptions()),
                new Mock<IDeploymentNotificationService>().Object,
                PassThroughRunGate.Instance,
                Microsoft.Extensions.Options.Options.Create(new DeployRunGateOptions()),
                new DeployAI.Api.Services.Releases.ReleaseLedger(db),
                new Mock<DeployAI.Api.Services.Releases.IGitHubReleaseStatusReporter>().Object,
                TimeProvider.System,
                NullLogger<DeploymentJobRunner>.Instance);

            return harness;
        }

        /// <summary>The deploy log the user reads for this target, in order.</summary>
        public async Task<IReadOnlyList<string>> LogLinesAsync()
        {
            Db.ChangeTracker.Clear();
            return await Db.DeploymentLogs
                .Where(l => l.DeploymentTargetId == DeploymentTargetId)
                .OrderBy(l => l.Sequence)
                .Select(l => l.Line)
                .ToListAsync();
        }

        public async Task<string> TargetStatusAsync()
        {
            Db.ChangeTracker.Clear();
            return (await Db.DeploymentTargets.SingleAsync(t => t.Id == DeploymentTargetId)).Status;
        }

        private static async IAsyncEnumerable<string> NoLines()
        {
            await Task.CompletedTask;
            yield break;
        }

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }
}
