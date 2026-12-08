using DeployAI.Api.Services;
using DeployAI.Api.Services.Detection;
using DeployAI.Core.Deployments;
using DeployAI.Core.Detection;
using DeployAI.Core.Security;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.Detection;
using DeployAI.Infrastructure.GitHub;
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
        DeploymentReadinessResult? readiness = null)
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
            encryption.Object);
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
                It.IsAny<DeployableUnit>(), It.IsAny<RepositorySnapshot>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync(result);

    private static void SetUpLegacyDockerfile(DeploymentJobRunnerBuildConfigSyncTests.Harness harness, ServerDockerfileResult result) =>
        harness.Dockerfiles
            .Setup(p => p.EnsureDockerfileAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>(), It.IsAny<string?>()))
            .ReturnsAsync(result);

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
            snapshot, It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()), Times.Once);
        harness.Dockerfiles.Verify(p => p.EnsureDockerfileAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>(), It.IsAny<string?>()), Times.Never);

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

    [Fact]
    public async Task RunAsync_WhenDetectionCouldNotReadTheRepository_UsesTheConfiguredFolders_AndSaysWhy()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await DeploymentJobRunnerBuildConfigSyncTests.Harness.CreateAsync(coolify, ServerAtItsOwnFolder);
        DetectionAnswers(harness, new TargetDetection(null, null, null, "Could not read the repository at abc123: GitHub returned 502", false));
        SetUpLegacyDockerfile(harness, new ServerDockerfileResult(
            "backend/src/YemenHub.Api", "/Dockerfile", 8080, DockerfileProvisionOutcome.Unchanged));

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        harness.Dockerfiles.Verify(p => p.EnsureDockerfileAsync(
            It.IsAny<string>(), "tester", "demo", "main",
            "backend/src/YemenHub.Api", "backend/src/YemenHub.Api", It.IsAny<CancellationToken>(), "abc123"), Times.Once);
        harness.Dockerfiles.Verify(p => p.EnsureDockerfileForUnitAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<DeployableUnit>(), It.IsAny<RepositorySnapshot>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()), Times.Never);

        Assert.Single(await harness.LogLinesAsync(), l => l ==
            "Detection could not decide this server's project (Could not read the repository at abc123: GitHub returned 502); using the configured folders.");
        Assert.Equal("/backend/src/YemenHub.Api",
            DeploymentJobRunnerBuildConfigSyncTests.LastBuildConfigBeforeDeploy(coolify).GetProperty("base_directory").GetString());
    }

    [Fact]
    public async Task RunAsync_WhenTheBoundUnitsBuildContextIsInconclusive_UsesTheConfiguredFolders_AndSaysWhy()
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
        SetUpLegacyDockerfile(harness, new ServerDockerfileResult(
            "backend/src/YemenHub.Api", "/Dockerfile", 8080, DockerfileProvisionOutcome.Unchanged));

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        harness.Dockerfiles.Verify(p => p.EnsureDockerfileAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>(), It.IsAny<string?>()), Times.Once);
        harness.Dockerfiles.Verify(p => p.EnsureDockerfileForUnitAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<DeployableUnit>(), It.IsAny<RepositorySnapshot>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()), Times.Never);
        Assert.Single(await harness.LogLinesAsync(), l => l ==
            "Detection could not decide this server's project (part of backend/ could not be listed); using the configured folders.");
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
    public async Task RunAsync_WhenTheBoundPathDeclines_UsesTheConfiguredFolders_AndTheDeployLogSaysWhy()
    {
        // Review finding on 1.16: a null from the bound path left "Building X from Y because ..." as
        // the last word in the user's log, and the build where it was.
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await DeploymentJobRunnerBuildConfigSyncTests.Harness.CreateAsync(coolify, ServerAtItsOwnFolder);
        DetectionAnswers(harness, Bound(YemenHubShape(), "backend/src/YemenHub.Api"));
        harness.Dockerfiles
            .Setup(p => p.EnsureDockerfileForUnitAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<DeployableUnit>(), It.IsAny<RepositorySnapshot>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Callback<string, string, string, string, DeployableUnit, RepositorySnapshot, CancellationToken, Action<string>?>(
                (_, _, _, _, _, _, _, declined) => declined?.Invoke("the snapshot holds no text for it"))
            .ReturnsAsync((ServerDockerfileResult?)null);
        SetUpLegacyDockerfile(harness, new ServerDockerfileResult(
            "backend/src/YemenHub.Api", "/Dockerfile", 8080, DockerfileProvisionOutcome.Unchanged));

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        harness.Dockerfiles.Verify(p => p.EnsureDockerfileAsync(
            It.IsAny<string>(), "tester", "demo", "main",
            "backend/src/YemenHub.Api", "backend/src/YemenHub.Api", It.IsAny<CancellationToken>(), "abc123"), Times.Once);
        Assert.Single(await harness.LogLinesAsync(), l => l ==
            "DeployAt could not build backend/src/YemenHub.Api/YemenHub.Api.csproj from the detected project "
            + "(the snapshot holds no text for it); using the configured folders.");
        Assert.Equal("/backend/src/YemenHub.Api",
            DeploymentJobRunnerBuildConfigSyncTests.LastBuildConfigBeforeDeploy(coolify).GetProperty("base_directory").GetString());
    }

    [Fact]
    public async Task RunAsync_WhenAUnitIsBoundButTheSnapshotIsMissing_TheReasonSaysThat_NotThatNothingWasBound()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await DeploymentJobRunnerBuildConfigSyncTests.Harness.CreateAsync(coolify, ServerAtItsOwnFolder);
        var bound = Bound(YemenHubShape(), "backend/src/YemenHub.Api");
        DetectionAnswers(harness, bound with { Snapshot = null });
        SetUpLegacyDockerfile(harness, new ServerDockerfileResult(
            "backend/src/YemenHub.Api", "/Dockerfile", 8080, DockerfileProvisionOutcome.Unchanged));

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        var line = Assert.Single(await harness.LogLinesAsync(), l => l.StartsWith("Detection could not decide", StringComparison.Ordinal));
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
}
