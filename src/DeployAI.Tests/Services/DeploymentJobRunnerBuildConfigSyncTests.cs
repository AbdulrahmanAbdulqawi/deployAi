using System.Text.Json;
using DeployAI.Api.Hubs;
using DeployAI.Api.Services;
using DeployAI.Core.Deployments;
using DeployAI.Core.Providers;
using DeployAI.Core.Security;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.GitHub;
using DeployAI.Infrastructure.Options;
using DeployAI.Providers.Coolify;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using FakeCoolify = DeployAI.Tests.Services.DeploymentJobRunnerCommitPinTests.FakeCoolify;
using RecordedRequest = DeployAI.Tests.Services.DeploymentJobRunnerCommitPinTests.RecordedRequest;

namespace DeployAI.Tests.Services;

/// <summary>
/// One deploy, one answer to "how does this app build". The provisioners decide it — where the
/// build runs, which Dockerfile, which port — and the config sync that runs a few lines later in
/// the same deploy is the last thing to reach Coolify before <c>/deploy</c>, so it must send exactly
/// that decision rather than re-deriving its own from the stored target.
/// </summary>
/// <remarks>
/// Two ways it did not (docs/research/deployat-current-detection.md D9 and D11). A Next.js app at
/// <c>apps/web</c> under a target configured at <c>apps</c>: the SSR provisioner moved Coolify's
/// base directory to <c>/apps/web</c>, and the sync moved it straight back to <c>/apps</c>, where
/// there is no Dockerfile. And a .NET server whose Dockerfile DeployAt generates: the target never
/// recorded a Dockerfile path, so the sync resolved Nixpacks before every deploy and undid the
/// Dockerfile build the app was created with. These drive the real job runner, the real Coolify
/// provider over a faked Coolify, and read the last application PATCH before the deploy is queued.
/// </remarks>
public class DeploymentJobRunnerBuildConfigSyncTests
{
    private const string InstanceUrl = "https://coolify.example.com";
    private const string AppUuid = "app-uuid-1";

    [Fact]
    public async Task ANextJsAppBelowItsConfiguredRootIsBuiltFromTheDirectoryTheProvisionerChose()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(
            coolify,
            """{"role":"website","framework":"next","rootDirectory":"apps"}""");
        harness.Dockerfiles
            .Setup(d => d.EnsureSsrWebsiteDockerfileAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                "apps", It.IsAny<string?>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<string?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            // What the real generator answers for this layout: the package.json, and so the build
            // context, is one level below the configured directory.
            .ReturnsAsync(new ServerDockerfileResult("apps/web", "/Dockerfile", 3000, DockerfileProvisionOutcome.Created));

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        var sync = LastBuildConfigBeforeDeploy(coolify);
        Assert.Equal("dockerfile", sync.GetProperty("build_pack").GetString());
        Assert.Equal("/apps/web", sync.GetProperty("base_directory").GetString());
        Assert.Equal("/Dockerfile", sync.GetProperty("dockerfile_location").GetString());
        Assert.Equal("3000", sync.GetProperty("ports_exposes").GetString());
    }

    [Fact]
    public async Task TheSsrProvisionersBuildContextIsRecordedOnTheTargetWithoutMovingItsConfiguredRoot()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(
            coolify,
            """{"role":"website","framework":"next","rootDirectory":"apps"}""");
        harness.Dockerfiles
            .Setup(d => d.EnsureSsrWebsiteDockerfileAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<string?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ServerDockerfileResult("apps/web", "/Dockerfile", 3000, DockerfileProvisionOutcome.Unchanged));

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        var stored = await harness.StoredConfigAsync();
        Assert.Equal("apps", stored.RootDirectory);
        Assert.Equal("/apps/web", stored.BuildContextDirectory);
        Assert.Equal("/Dockerfile", stored.DockerfilePath);
    }

    [Fact]
    public async Task ADotnetServerWithAGeneratedDockerfileStaysOnTheDockerfileBuildPackThroughTheConfigSync()
    {
        // D9. Created with a generated Dockerfile and the Dockerfile build pack, stored with no
        // Dockerfile path -- which is what the wizard persists -- and regenerated on this deploy.
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(
            coolify,
            """{"role":"server","rootDirectory":"api","framework":"dotnet","serviceDirectory":"api"}""");
        harness.Dockerfiles
            .Setup(p => p.EnsureDockerfileAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ServerDockerfileResult("api", "/Dockerfile", 8080, DockerfileProvisionOutcome.Unchanged));

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        var sync = LastBuildConfigBeforeDeploy(coolify);
        Assert.Equal("dockerfile", sync.GetProperty("build_pack").GetString());
        Assert.Equal("/api", sync.GetProperty("base_directory").GetString());
        Assert.Equal("/Dockerfile", sync.GetProperty("dockerfile_location").GetString());
        Assert.Equal("8080", sync.GetProperty("ports_exposes").GetString());

        var stored = await harness.StoredConfigAsync();
        Assert.Equal("/Dockerfile", stored.DockerfilePath);
        Assert.Equal("/api", stored.BuildContextDirectory);
    }

    [Fact]
    public async Task AServerWhoseOwnDockerfileWasFoundByTheScanKeepsBuildingFromIt()
    {
        // The provisioner's answer is recorded only where DeployAt owns the Dockerfile record. A
        // Dockerfile path the scan found in the repository is the user's choice and is not replaced
        // by the location of a file the provisioner wrote somewhere else.
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(
            coolify,
            """{"role":"server","rootDirectory":"api","framework":"dotnet","dockerfilePath":"docker/api.Dockerfile"}""");
        harness.Dockerfiles
            .Setup(p => p.EnsureDockerfileAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ServerDockerfileResult("api", "/Dockerfile", 8080, DockerfileProvisionOutcome.Unchanged));

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        var sync = LastBuildConfigBeforeDeploy(coolify);
        Assert.Equal("dockerfile", sync.GetProperty("build_pack").GetString());
        Assert.Equal("docker/api.Dockerfile", sync.GetProperty("dockerfile_location").GetString());
        Assert.Equal("/api", sync.GetProperty("base_directory").GetString());
        Assert.Null((await harness.StoredConfigAsync()).BuildContextDirectory);
    }

    /// <summary>
    /// The config sync's body: the last application PATCH carrying a build pack before the deploy
    /// was queued. The SSR provisioner's own switch also carries one, earlier; the sync is what
    /// Coolify holds when it builds.
    /// </summary>
    private static JsonElement LastBuildConfigBeforeDeploy(FakeCoolify coolify)
    {
        var deploy = coolify.IndexOf(r => r.Method == HttpMethod.Post && r.Path.EndsWith("/deploy"));
        Assert.True(deploy >= 0, "The deploy was never queued. Requests: " + coolify.Describe());

        var sync = coolify.Requests
            .Take(deploy)
            .Where(IsBuildConfigPatch)
            .LastOrDefault();
        Assert.True(sync is not null, "No config sync was sent before the deploy. Requests: " + coolify.Describe());

        return JsonDocument.Parse(sync!.Body!).RootElement.Clone();
    }

    private static bool IsBuildConfigPatch(RecordedRequest request) =>
        request.IsPatch && request.Body is not null && request.Body.Contains("\"build_pack\"");

    /// <summary>
    /// The real <see cref="DeploymentJobRunner"/> on SQLite (it and the provisioners write through raw
    /// SQL the in-memory provider cannot run), one Coolify target, the real
    /// <see cref="SsrWebsiteBuildProvisioner"/> and the real provider as the config sync; every other
    /// advisory step is stubbed quiet.
    /// </summary>
    private sealed class Harness : IAsyncDisposable
    {
        private readonly SqliteConnection _connection;
        private Guid _deployTargetId;

        private Harness(SqliteConnection connection, DeployAIDbContext db)
        {
            _connection = connection;
            Db = db;
        }

        public DeployAIDbContext Db { get; }
        public DeploymentJobRunner Runner { get; private set; } = null!;
        public Guid DeploymentTargetId { get; private set; }
        public Mock<IServerDockerfileProvisioner> Dockerfiles { get; } = new();

        public static async Task<Harness> CreateAsync(FakeCoolify coolify, string targetConfigJson)
        {
            var connection = new SqliteConnection("DataSource=:memory:");
            connection.Open();
            var db = new DeployAIDbContext(new DbContextOptionsBuilder<DeployAIDbContext>()
                .UseSqlite(connection)
                .Options);
            await db.Database.EnsureCreatedAsync();
            var harness = new Harness(connection, db);

            var userId = Guid.NewGuid();
            var credentialId = Guid.NewGuid();
            var projectId = Guid.NewGuid();
            var deploymentId = Guid.NewGuid();
            harness._deployTargetId = Guid.NewGuid();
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
                ProviderName = ProviderNameValues.Coolify,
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
                        Id = harness._deployTargetId,
                        ProjectId = projectId,
                        ProviderName = ProviderNameValues.Coolify,
                        CredentialId = credentialId,
                        ProviderProjectId = AppUuid,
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
                GitCommitSha = "abc123",
                CreatedAt = DateTimeOffset.UtcNow,
                Targets =
                [
                    new DeploymentTarget
                    {
                        Id = harness.DeploymentTargetId,
                        DeploymentId = deploymentId,
                        DeployTargetId = harness._deployTargetId,
                        ProviderName = ProviderNameValues.Coolify
                    }
                ]
            });
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();

            var provider = new CoolifyProvider(coolify.Handler.ToHttpClient());
            var providers = new Mock<IProviderFactory>();
            providers.Setup(f => f.GetProvider(ProviderNameValues.Coolify)).Returns(provider);

            var encryption = new Mock<IEncryptionService>();
            encryption.Setup(e => e.Decrypt(It.IsAny<byte[]>())).Returns("gh-token");

            var tokens = new Mock<IProviderCredentialTokenService>();
            tokens.Setup(t => t.GetTokenAsync(It.IsAny<ProviderCredential>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(CoolifyCredentialStorage.Serialize(InstanceUrl, "coolify-token"));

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

            // The real provider is the config sync, as in production.
            var configSync = new Mock<IProviderApplicationConfigSyncFactory>();
            configSync.Setup(f => f.GetConfigSync(ProviderNameValues.Coolify)).Returns(provider);

            var management = new Mock<IProviderManagementFactory>();
            management.Setup(f => f.GetManagement(It.IsAny<string>())).Returns((IProviderManagement?)null);

            var ssr = new SsrWebsiteBuildProvisioner(
                db,
                harness.Dockerfiles.Object,
                provider,
                tokens.Object,
                encryption.Object,
                NullLogger<SsrWebsiteBuildProvisioner>.Instance);

            var hub = new Mock<IHubContext<DeploymentHub>> { DefaultValue = DefaultValue.Mock };

            harness.Runner = new DeploymentJobRunner(
                db,
                providers.Object,
                encryption.Object,
                tokens.Object,
                new Mock<IGitHubService>().Object,
                new Mock<IRailwayDatabaseProvisioningService>().Object,
                new Mock<IFrontendEnvironmentWiringService>().Object,
                ssr,
                storage.Object,
                requiredConfiguration.Object,
                runtime.Object,
                management.Object,
                harness.Dockerfiles.Object,
                configSync.Object,
                new DeploymentFailureAnalyzer(),
                hub.Object,
                Microsoft.Extensions.Options.Options.Create(new AnthropicOptions()),
                new Mock<IDeploymentNotificationService>().Object,
                NullLogger<DeploymentJobRunner>.Instance);

            return harness;
        }

        public async Task<DeployTargetConfig> StoredConfigAsync()
        {
            Db.ChangeTracker.Clear();
            var target = await Db.DeployTargets.SingleAsync(t => t.Id == _deployTargetId);
            return DeployTargetConfig.Parse(target.ConfigJson);
        }

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }
}
