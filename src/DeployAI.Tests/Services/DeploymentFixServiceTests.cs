using DeployAI.Api.Services;
using DeployAI.Api.Services.Detection;
using DeployAI.Core.Deployments;
using DeployAI.Core.Detection;
using DeployAI.Core.Security;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.GitHub;
using DeployAI.Tests.Detection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace DeployAI.Tests.Services;

public class DeploymentFixServiceTests
{
    private const string Sha = "abc123";

    [Fact]
    public async Task GenerateFixPullRequestAsync_UsesDeploymentBranchAsPrBase()
    {
        await using var db = CreateDb();
        var ids = await SeedAsync(db, "vercel", """{"role":"website","framework":"angular"}""", ["src/app/app.component.ts"]);

        var generator = new Mock<IDeploymentFixGenerator>();
        generator
            .Setup(g => g.GenerateFixFilesAsync(
                It.IsAny<Guid>(),
                "owner",
                "repo",
                Sha,
                "token",
                "vercel",
                "angular",
                It.IsAny<DeployTargetConfig>(),
                It.IsAny<DeploymentFailureAnalysis>(),
                It.IsAny<Func<string, Task>>(),
                It.IsAny<CancellationToken>(),
                null,
                It.IsAny<DeployableUnit?>()))
            .ReturnsAsync([new GeneratedDeploymentFile("src/app/app.component.ts", "fixed")]);

        var gitHub = GitHub();
        var service = Service(db, gitHub.Object, generator.Object, NoDetection());
        var result = await service.GenerateFixPullRequestAsync(ids.UserId, ids.DeploymentId, ids.DeploymentTargetId, null, CancellationToken.None);

        Assert.Equal(7, result.PullRequestNumber);
        gitHub.Verify(s => s.CreatePullRequestAsync(
            "token",
            "owner",
            "repo",
            It.IsAny<string>(),
            It.IsAny<string>(),
            "feature/deploy",
            It.IsAny<string>(),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>
    /// D20: the fix flow's verification build was chosen by role alone, so a Node server was verified
    /// with <c>dotnet build</c>. The unit detection binds the failed target to at the deployment's ref is
    /// what the build should come from, and it has to reach the generator.
    /// </summary>
    [Fact]
    public async Task TheGeneratorReceivesTheUnitDetectionBindsTheFailedTargetTo()
    {
        await using var db = CreateDb();
        const string config = """{"role":"server","rootDirectory":"api"}""";
        var ids = await SeedAsync(db, "coolify", config, ["api/src/index.js"]);

        var detection = new Mock<IDetectionService>(MockBehavior.Strict);
        detection.Setup(d => d.DetectAsync(It.IsAny<Project>(), Sha, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Detected(NodeServer("api"), Website("web")));

        var generator = CapturingGenerator(out var received);
        var service = Service(db, GitHub().Object, generator.Object, detection.Object);

        await service.GenerateFixPullRequestAsync(ids.UserId, ids.DeploymentId, ids.DeploymentTargetId, null, CancellationToken.None);

        var unit = Assert.Single(received);
        Assert.NotNull(unit);
        Assert.Equal("api", unit!.AppRoot);
        Assert.Equal("api/package.json", unit.ManifestPath);

        // Read-only: the fix flow never writes the target's binding (the strict mock would throw on
        // DetectForTargetAsync, the call that stores one).
        detection.Verify(d => d.DetectForTargetAsync(
            It.IsAny<Project>(), It.IsAny<DeployTarget>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        var stored = await db.DeployTargets.AsNoTracking().SingleAsync();
        Assert.Equal(config, stored.ConfigJson);
    }

    [Fact]
    public async Task WhenDetectionThrows_TheGeneratorReceivesNoUnit_AndThePullRequestIsStillOpened()
    {
        await using var db = CreateDb();
        const string config = """{"role":"server","rootDirectory":"api"}""";
        var ids = await SeedAsync(db, "coolify", config, ["api/src/index.js"]);

        var detection = new Mock<IDetectionService>(MockBehavior.Strict);
        detection.Setup(d => d.DetectAsync(It.IsAny<Project>(), Sha, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("GitHub rate limited"));

        var generator = CapturingGenerator(out var received);
        var service = Service(db, GitHub().Object, generator.Object, detection.Object);

        var result = await service.GenerateFixPullRequestAsync(ids.UserId, ids.DeploymentId, ids.DeploymentTargetId, null, CancellationToken.None);

        Assert.Equal(7, result.PullRequestNumber);
        Assert.Null(Assert.Single(received));
        var stored = await db.DeployTargets.AsNoTracking().SingleAsync();
        Assert.Equal(config, stored.ConfigJson);
    }

    [Fact]
    public async Task AComposeTarget_WhoseFailureIsInTheServerCode_BindsTheServerHalf()
    {
        await using var db = CreateDb();
        const string config = """{"role":"website","rootDirectory":"web","composeFileLocation":"/docker-compose.yml","composeServerDirectory":"api"}""";
        var ids = await SeedAsync(db, "coolify", config, ["api/src/index.js"]);

        var detection = new Mock<IDetectionService>(MockBehavior.Strict);
        detection.Setup(d => d.DetectAsync(It.IsAny<Project>(), Sha, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Detected(NodeServer("api"), Website("web")));

        var generator = CapturingGenerator(out var received);
        var service = Service(db, GitHub().Object, generator.Object, detection.Object);

        await service.GenerateFixPullRequestAsync(ids.UserId, ids.DeploymentId, ids.DeploymentTargetId, null, CancellationToken.None);

        Assert.Equal("api", Assert.Single(received)!.AppRoot);
        var stored = await db.DeployTargets.AsNoTracking().SingleAsync();
        Assert.Equal(config, stored.ConfigJson);
    }

    [Fact]
    public async Task AComposeTarget_WhoseFailureIsInTheWebsite_BindsAsStored()
    {
        await using var db = CreateDb();
        const string config = """{"role":"website","rootDirectory":"web","composeFileLocation":"/docker-compose.yml","composeServerDirectory":"api"}""";
        var ids = await SeedAsync(db, "coolify", config, ["web/src/main.ts"]);

        var detection = new Mock<IDetectionService>(MockBehavior.Strict);
        detection.Setup(d => d.DetectAsync(It.IsAny<Project>(), Sha, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Detected(NodeServer("api"), Website("web")));

        var generator = CapturingGenerator(out var received);
        var service = Service(db, GitHub().Object, generator.Object, detection.Object);

        await service.GenerateFixPullRequestAsync(ids.UserId, ids.DeploymentId, ids.DeploymentTargetId, null, CancellationToken.None);

        Assert.Equal("web", Assert.Single(received)!.AppRoot);
    }

    // ---- plumbing -------------------------------------------------------------------------------

    /// <summary>A detection service that could not read the repository: every caller falls back.</summary>
    internal static IDetectionService NoDetection()
    {
        var detection = new Mock<IDetectionService>();
        detection.Setup(d => d.DetectAsync(It.IsAny<Project>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProjectDetection(null, null, "Detection is not under test here."));
        return detection.Object;
    }

    private static ProjectDetection Detected(params DeployableUnit[] deployables) =>
        new(SnapshotFixture.Repo("owner/repo").At(Sha).Build(), DetectionUnitBindingTests.Result(deployables), null);

    private static DeployableUnit NodeServer(string appRoot) =>
        DetectionUnitBindingTests.Deployable(appRoot, UnitRole.Server) with { ManifestPath = $"{appRoot}/package.json" };

    private static DeployableUnit Website(string appRoot) =>
        DetectionUnitBindingTests.Deployable(appRoot, UnitRole.Website) with { ManifestPath = $"{appRoot}/package.json" };

    private static Mock<IDeploymentFixGenerator> CapturingGenerator(out List<DeployableUnit?> received)
    {
        var captured = new List<DeployableUnit?>();
        received = captured;
        var generator = new Mock<IDeploymentFixGenerator>();
        generator
            .Setup(g => g.GenerateFixFilesAsync(
                It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<DeployTargetConfig>(), It.IsAny<DeploymentFailureAnalysis>(),
                It.IsAny<Func<string, Task>?>(), It.IsAny<CancellationToken>(), It.IsAny<DeploymentVerificationFixContext?>(),
                It.IsAny<DeployableUnit?>()))
            .Callback(new InvocationAction(invocation => captured.Add((DeployableUnit?)invocation.Arguments[12])))
            .ReturnsAsync([new GeneratedDeploymentFile("api/src/index.js", "fixed")]);
        return generator;
    }

    private static DeploymentFixService Service(
        DeployAIDbContext db, IGitHubService gitHub, IDeploymentFixGenerator generator, IDetectionService detection)
    {
        var encryption = new Mock<IEncryptionService>();
        encryption.Setup(e => e.Decrypt(It.IsAny<byte[]>())).Returns("token");
        return new DeploymentFixService(
            db,
            gitHub,
            generator,
            new Mock<IDeploymentFailureAnalyzer>().Object,
            new Mock<IDeploymentVerificationService>().Object,
            encryption.Object,
            detection,
            NullLogger<DeploymentFixService>.Instance);
    }

    private static Mock<IGitHubService> GitHub()
    {
        var gitHub = new Mock<IGitHubService>();
        gitHub
            .Setup(s => s.GetBranchHeadShaAsync("token", "owner", "repo", "feature/deploy", It.IsAny<CancellationToken>()))
            .ReturnsAsync(Sha);
        gitHub
            .Setup(s => s.CreateBranchAsync("token", "owner", "repo", It.IsAny<string>(), Sha, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Sha);
        gitHub
            .Setup(s => s.CommitFilesAsync("token", "owner", "repo", It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<(string, string)>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("commit456");
        gitHub
            .Setup(s => s.CreatePullRequestAsync(
                "token",
                "owner",
                "repo",
                It.IsAny<string>(),
                It.IsAny<string>(),
                "feature/deploy",
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitHubPullRequestResponse(7, "https://github.com/owner/repo/pull/7"));
        return gitHub;
    }

    private static async Task<(Guid UserId, Guid DeploymentId, Guid DeploymentTargetId)> SeedAsync(
        DeployAIDbContext db, string provider, string configJson, string[] referencedFiles)
    {
        var userId = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        var deploymentId = Guid.NewGuid();
        var deploymentTargetId = Guid.NewGuid();
        var deployTargetId = Guid.NewGuid();

        db.Users.Add(new User
        {
            Id = userId,
            GitHubId = 1,
            GitHubLogin = "tester",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            GitHubTokenEncrypted = [1]
        });

        db.Projects.Add(new Project
        {
            Id = projectId,
            UserId = userId,
            Name = "Demo",
            GitHubRepoFullName = "owner/repo",
            DefaultBranch = "main",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        });

        var analysis = new DeploymentFailureAnalysis(
            DeploymentFailureCategory.CodeBuild,
            "Build failed",
            "error",
            referencedFiles,
            true);

        db.Deployments.Add(new Deployment
        {
            Id = deploymentId,
            ProjectId = projectId,
            Branch = "feature/deploy",
            Status = DeploymentStatuses.Failed,
            CreatedAt = DateTimeOffset.UtcNow,
            GitCommitSha = Sha
        });

        var deployTarget = new DeployTarget
        {
            Id = deployTargetId,
            ProjectId = projectId,
            ProviderName = provider,
            CredentialId = Guid.NewGuid(),
            ProviderProjectId = "demo",
            ConfigJson = configJson,
            CreatedAt = DateTimeOffset.UtcNow
        };

        db.DeployTargets.Add(deployTarget);

        db.DeploymentTargets.Add(new DeploymentTarget
        {
            Id = deploymentTargetId,
            DeploymentId = deploymentId,
            DeployTargetId = deployTargetId,
            ProviderName = provider,
            Status = DeploymentStatuses.Failed,
            FailureAnalysisJson = DeploymentFailureAnalysisJson.ToJson(analysis),
            DeployTarget = deployTarget
        });

        await db.SaveChangesAsync();
        return (userId, deploymentId, deploymentTargetId);
    }

    private static DeployAIDbContext CreateDb()
    {
        var options = new DbContextOptionsBuilder<DeployAIDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        return new DeployAIDbContext(options);
    }
}
