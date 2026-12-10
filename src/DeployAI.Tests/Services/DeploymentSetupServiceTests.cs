using DeployAI.Api.Services;
using DeployAI.Core.Deployments;
using DeployAI.Core.Security;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.GitHub;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace DeployAI.Tests.Services;

public class DeploymentSetupServiceTests
{
    /// <summary>
    /// The pull request DeployAI opened is one DeployAI can still find.
    ///
    /// The merge was offered only while the page that opened it stayed loaded; after a refresh the
    /// state was gone and the only way to finish was GitHub — the manual step this whole flow
    /// exists to remove, reached by pressing F5. Regenerating instead is worse: it opens a second
    /// pull request for the same work, which is how TicketHub ended up with two.
    ///
    /// The search has to match what creating it produced, which is why both sides read one prefix
    /// constant rather than spelling it twice.
    /// </summary>
    [Fact]
    public async Task FindPendingSetupAsync_FindsTheSetupPullRequestThisServiceWouldHaveOpened()
    {
        await using var db = CreateDb();
        var userId = await SeedUserAsync(db);

        var gitHub = new Mock<IGitHubService>();
        gitHub
            .Setup(service => service.FindOpenPullRequestAsync(
                "token", "owner", "repo", "master", DeploymentSetupService.SetupBranchPrefix,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitHubOpenPullRequest(
                30,
                "https://github.com/owner/repo/pull/30",
                new GitHubPullRequestRef("deployai/setup-20260922-123537")));

        var pending = await CreateService(db, gitHub).FindPendingSetupAsync(
            userId, "owner", "repo", "master", CancellationToken.None);

        Assert.NotNull(pending);
        Assert.Equal(30, pending!.PullRequestNumber);
        Assert.Equal("deployai/setup-20260922-123537", pending.BranchName);
        Assert.StartsWith(DeploymentSetupService.SetupBranchPrefix, pending.BranchName);
    }

    /// <summary>
    /// No open setup pull request is an ordinary answer, not an error — it is what a repository
    /// looks like before anything has been generated for it.
    /// </summary>
    [Fact]
    public async Task FindPendingSetupAsync_ReturnsNothing_WhenTheRepositoryHasNoOpenSetup()
    {
        await using var db = CreateDb();
        var userId = await SeedUserAsync(db);

        var gitHub = new Mock<IGitHubService>();
        gitHub
            .Setup(service => service.FindOpenPullRequestAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((GitHubOpenPullRequest?)null);

        var pending = await CreateService(db, gitHub).FindPendingSetupAsync(
            userId, "owner", "repo", "master", CancellationToken.None);

        Assert.Null(pending);
    }

    private static async Task<Guid> SeedUserAsync(DeployAIDbContext db)
    {
        var userId = Guid.NewGuid();
        db.Users.Add(new User
        {
            Id = userId,
            GitHubId = 9,
            GitHubLogin = "tester",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            GitHubTokenEncrypted = [1]
        });
        await db.SaveChangesAsync();
        return userId;
    }

    private static DeploymentSetupService CreateService(DeployAIDbContext db, Mock<IGitHubService> gitHub)
    {
        var encryption = new Mock<IEncryptionService>();
        encryption.Setup(e => e.Decrypt(It.IsAny<byte[]>())).Returns("token");

        return new DeploymentSetupService(
            db,
            gitHub.Object,
            new Mock<IDeploymentReadinessService>().Object,
            SelectorReturning(new Mock<IDeploymentFileGenerator>().Object),
            new Mock<IFrontendEnvironmentWiringService>().Object,
            encryption.Object,
            new Mock<IProjectBranchDeployService>().Object);
    }

    [Fact]
    public async Task GenerateSetupBranchAsync_UsesRepositoryDefaultBranch_ForPullRequestBase()
    {
        await using var db = CreateDb();
        var userId = Guid.NewGuid();
        db.Users.Add(new User
        {
            Id = userId,
            GitHubId = 1,
            GitHubLogin = "tester",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            GitHubTokenEncrypted = [1]
        });
        await db.SaveChangesAsync();

        var readiness = new Mock<IDeploymentReadinessService>();
        readiness
            .Setup(service => service.ScanRepositoryAsync(
                It.IsAny<string>(),
                "owner",
                "repo",
                "feature/x",
                It.IsAny<IReadOnlyList<DeploymentPlanPart>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeploymentReadinessResult(
                false,
                "sha123",
                true,
                [new MissingDeploymentFile("vercel.json", "missing", DeploymentFileSeverity.Blocking)],
                []));

        var generator = new Mock<IDeploymentFileGenerator>();
        generator
            .Setup(g => g.GenerateMissingFilesAsync(
                "owner",
                "repo",
                "feature/x",
                "token",
                It.IsAny<IReadOnlyList<DeploymentPlanPart>>(),
                It.IsAny<IReadOnlyList<MissingDeploymentFile>>(),
                It.IsAny<Func<string, Task>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([new GeneratedDeploymentFile("vercel.json", "{}")]);

        var gitHub = new Mock<IGitHubService>();
        gitHub
            .Setup(service => service.CreateBranchAsync(It.IsAny<string>(), "owner", "repo", It.IsAny<string>(), "sha123", It.IsAny<CancellationToken>()))
            .ReturnsAsync("sha123");
        gitHub
            .Setup(service => service.CommitFilesAsync(It.IsAny<string>(), "owner", "repo", It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<(string, string)>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("commit456");
        gitHub
            .Setup(service => service.GetRepositoryAsync(It.IsAny<string>(), "owner", "repo", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitHubRepo("owner/repo", "develop", false));
        gitHub
            .Setup(service => service.CreatePullRequestAsync(
                It.IsAny<string>(),
                "owner",
                "repo",
                It.IsAny<string>(),
                It.IsAny<string>(),
                "develop",
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitHubPullRequestResponse(42, "https://github.com/owner/repo/pull/42"));

        var encryption = new Mock<IEncryptionService>();
        encryption.Setup(e => e.Decrypt(It.IsAny<byte[]>())).Returns("token");

        var environmentWiring = new Mock<IFrontendEnvironmentWiringService>();

        var service = new DeploymentSetupService(
            db,
            gitHub.Object,
            readiness.Object,
            SelectorReturning(generator.Object),
            environmentWiring.Object,
            encryption.Object,
            new Mock<IProjectBranchDeployService>().Object);

        var parts = new[]
        {
            new DeploymentPlanPart("website", "vercel", "client", null, null, null, null, null, "angular", null, null),
            new DeploymentPlanPart("server", "railway", "api", "api", null, null, null, null, "dotnet", null, null)
        };

        var result = await service.GenerateSetupBranchAsync(
            userId,
            "owner",
            "repo",
            new DeploymentSetupRequest("feature/x", parts),
            null,
            CancellationToken.None);

        Assert.Equal(42, result.PullRequestNumber);
        gitHub.Verify(service => service.CreatePullRequestAsync(
            "token",
            "owner",
            "repo",
            It.IsAny<string>(),
            It.IsAny<string>(),
            "develop",
            It.IsAny<string>(),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task GenerateSetupBranchAsync_UsesCoolifyPullRequestMessaging_ForCoolifyFullStack()
    {
        await using var db = CreateDb();
        var userId = Guid.NewGuid();
        db.Users.Add(new User
        {
            Id = userId,
            GitHubId = 1,
            GitHubLogin = "tester",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            GitHubTokenEncrypted = [1]
        });
        await db.SaveChangesAsync();

        var readiness = new Mock<IDeploymentReadinessService>();
        readiness
            .Setup(service => service.ScanRepositoryAsync(
                It.IsAny<string>(),
                "owner",
                "repo",
                "main",
                It.IsAny<IReadOnlyList<DeploymentPlanPart>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeploymentReadinessResult(
                false,
                "sha123",
                true,
                [new MissingDeploymentFile("client/scripts/write-api-env.mjs", "missing", DeploymentFileSeverity.Blocking)],
                []));

        var generator = new Mock<IDeploymentFileGenerator>();
        generator
            .Setup(g => g.GenerateMissingFilesAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<IReadOnlyList<DeploymentPlanPart>>(),
                It.IsAny<IReadOnlyList<MissingDeploymentFile>>(),
                It.IsAny<Func<string, Task>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([new GeneratedDeploymentFile("client/scripts/write-api-env.mjs", "// coolify")]);

        string? capturedCommitMessage = null;
        string? capturedPrTitle = null;
        string? capturedPrBody = null;

        var gitHub = new Mock<IGitHubService>();
        gitHub.Setup(service => service.CreateBranchAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("sha123");
        gitHub.Setup(service => service.CommitFilesAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<(string, string)>>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, string, string, string, IReadOnlyList<(string, string)>, CancellationToken>(
                (_, _, _, _, message, _, _) => capturedCommitMessage = message)
            .ReturnsAsync("commit456");
        gitHub.Setup(service => service.GetRepositoryAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitHubRepo("owner/repo", "main", false));
        gitHub.Setup(service => service.CreatePullRequestAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, string, string, string, string, string, CancellationToken>(
                (_, _, _, title, _, _, body, _) =>
                {
                    capturedPrTitle = title;
                    capturedPrBody = body;
                })
            .ReturnsAsync(new GitHubPullRequestResponse(9, "https://example.com/pr/9"));

        var encryption = new Mock<IEncryptionService>();
        encryption.Setup(e => e.Decrypt(It.IsAny<byte[]>())).Returns("token");

        var service = new DeploymentSetupService(
            db,
            gitHub.Object,
            readiness.Object,
            SelectorReturning(generator.Object),
            new Mock<IFrontendEnvironmentWiringService>().Object,
            encryption.Object,
            new Mock<IProjectBranchDeployService>().Object);

        var parts = new[]
        {
            new DeploymentPlanPart("website", "coolify", "client", null, null, null, null, null, "angular", null, null),
            new DeploymentPlanPart("server", "coolify", "src/Api", "src/Api", null, null, null, null, "dotnet", null, null)
        };

        await service.GenerateSetupBranchAsync(
            userId,
            "owner",
            "repo",
            new DeploymentSetupRequest("main", parts),
            null,
            CancellationToken.None);

        Assert.Equal("DeployAt: add Coolify full-stack deployment files", capturedCommitMessage);
        Assert.Equal("DeployAt: Coolify full-stack deployment setup", capturedPrTitle);
        Assert.Contains("FRONTEND_URL", capturedPrBody);
        Assert.DoesNotContain("vercel.json", capturedPrBody, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task GenerateSetupBranchAsync_IncludesRecommendedMissingFiles()
    {
        await using var db = CreateDb();
        var userId = Guid.NewGuid();
        db.Users.Add(new User
        {
            Id = userId,
            GitHubId = 1,
            GitHubLogin = "tester",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            GitHubTokenEncrypted = [1]
        });
        await db.SaveChangesAsync();

        var readiness = new Mock<IDeploymentReadinessService>();
        readiness
            .Setup(service => service.ScanRepositoryAsync(
                It.IsAny<string>(),
                "owner",
                "repo",
                "main",
                It.IsAny<IReadOnlyList<DeploymentPlanPart>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeploymentReadinessResult(
                true,
                "sha123",
                true,
                [new MissingDeploymentFile("Program.cs", "CORS", DeploymentFileSeverity.Recommended)],
                []));

        IReadOnlyList<MissingDeploymentFile>? capturedMissing = null;
        var generator = new Mock<IDeploymentFileGenerator>();
        generator
            .Setup(g => g.GenerateMissingFilesAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<IReadOnlyList<DeploymentPlanPart>>(),
                It.IsAny<IReadOnlyList<MissingDeploymentFile>>(),
                It.IsAny<Func<string, Task>>(),
                It.IsAny<CancellationToken>()))
            .Callback<string, string, string, string, IReadOnlyList<DeploymentPlanPart>, IReadOnlyList<MissingDeploymentFile>, Func<string, Task>?, CancellationToken>(
                (_, _, _, _, _, missing, _, _) => capturedMissing = missing)
            .ReturnsAsync([new GeneratedDeploymentFile("Program.cs", "// patched")]);

        var gitHub = new Mock<IGitHubService>();
        gitHub.Setup(service => service.CreateBranchAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("sha123");
        gitHub.Setup(service => service.CommitFilesAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<(string, string)>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("commit456");
        gitHub.Setup(service => service.GetRepositoryAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitHubRepo("owner/repo", "main", false));
        gitHub.Setup(service => service.CreatePullRequestAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitHubPullRequestResponse(1, "https://example.com/pr/1"));

        var encryption = new Mock<IEncryptionService>();
        encryption.Setup(e => e.Decrypt(It.IsAny<byte[]>())).Returns("token");

        var service = new DeploymentSetupService(
            db,
            gitHub.Object,
            readiness.Object,
            SelectorReturning(generator.Object),
            new Mock<IFrontendEnvironmentWiringService>().Object,
            encryption.Object,
            new Mock<IProjectBranchDeployService>().Object);

        var parts = new[]
        {
            new DeploymentPlanPart("website", "vercel", "client", null, null, null, null, null, "angular", null, null),
            new DeploymentPlanPart("server", "railway", "api", "api", null, null, null, null, "dotnet", null, null)
        };

        await service.GenerateSetupBranchAsync(userId, "owner", "repo", new DeploymentSetupRequest("main", parts), null, CancellationToken.None);

        Assert.NotNull(capturedMissing);
        Assert.Contains(capturedMissing!, file => file.Severity == DeploymentFileSeverity.Recommended);
    }

    [Fact]
    public async Task MergeSetupPullRequestAsync_SyncsEnvironment_WhenProjectIdProvided()
    {
        await using var db = CreateDb();
        var userId = Guid.NewGuid();
        var projectId = Guid.NewGuid();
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
            Name = "App",
            GitHubRepoFullName = "owner/repo",
            DefaultBranch = "main",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();

        var gitHub = new Mock<IGitHubService>();
        gitHub.Setup(service => service.MergePullRequestAsync(It.IsAny<string>(), "owner", "repo", 7, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var environmentWiring = new Mock<IFrontendEnvironmentWiringService>();
        environmentWiring
            .Setup(service => service.SyncCrossProviderEnvironmentAsync(
                projectId,
                It.IsAny<EnvironmentSyncOptions>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EnvironmentSyncResult(
                Success: true,
                DriftDetected: false,
                Skipped: false,
                SkipReason: null,
                ResolvedWebsiteUrl: "https://app.vercel.app",
                ResolvedApiUrl: "https://api.railway.app",
                RailwayKeysApplied: ["AllowedOrigins__0"],
                VercelKeysApplied: ["IDAARA_API_URL"],
                VerificationMessages: [],
                DriftDetails: [],
                Source: "deployment-setup",
                CompletedAt: DateTimeOffset.UtcNow));

        var encryption = new Mock<IEncryptionService>();
        encryption.Setup(e => e.Decrypt(It.IsAny<byte[]>())).Returns("token");

        var service = new DeploymentSetupService(
            db,
            gitHub.Object,
            new Mock<IDeploymentReadinessService>().Object,
            SelectorReturning(new Mock<IDeploymentFileGenerator>().Object),
            environmentWiring.Object,
            encryption.Object,
            new Mock<IProjectBranchDeployService>().Object);

        var result = await service.MergeSetupPullRequestAsync(
            userId,
            "owner",
            "repo",
            7,
            projectId,
            CancellationToken.None);

        Assert.True(result.Merged);
        Assert.Equal("completed", result.EnvSyncStatus);
        Assert.Contains("AllowedOrigins__0", result.RailwayKeysApplied);
        Assert.Contains("IDAARA_API_URL", result.VercelKeysApplied);
    }

    [Fact]
    public async Task GenerateSetupBranchAsync_ForceRegenerate_UsesFullChecklistWhenScanIsClean()
    {
        await using var db = CreateDb();
        var userId = Guid.NewGuid();
        db.Users.Add(new User
        {
            Id = userId,
            GitHubId = 1,
            GitHubLogin = "tester",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            GitHubTokenEncrypted = [1]
        });
        await db.SaveChangesAsync();

        var parts = new[]
        {
            new DeploymentPlanPart("website", "vercel", "client", null, null, null, null, null, "angular", null, null),
            new DeploymentPlanPart("server", "railway", "api", "api", null, null, null, null, "dotnet", null, null)
        };

        var readiness = new Mock<IDeploymentReadinessService>();
        readiness
            .Setup(service => service.ScanRepositoryAsync(
                It.IsAny<string>(),
                "owner",
                "repo",
                "main",
                parts,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeploymentReadinessResult(true, "sha123", true, [], []));

        IReadOnlyList<MissingDeploymentFile>? capturedMissing = null;
        var generator = new Mock<IDeploymentFileGenerator>();
        generator
            .Setup(g => g.GenerateMissingFilesAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                parts,
                It.IsAny<IReadOnlyList<MissingDeploymentFile>>(),
                It.IsAny<Func<string, Task>>(),
                It.IsAny<CancellationToken>()))
            .Callback<string, string, string, string, IReadOnlyList<DeploymentPlanPart>, IReadOnlyList<MissingDeploymentFile>, Func<string, Task>?, CancellationToken>(
                (_, _, _, _, _, missing, _, _) => capturedMissing = missing)
            .ReturnsAsync([new GeneratedDeploymentFile("client/vercel.json", "{}")]);

        var gitHub = new Mock<IGitHubService>();
        gitHub.Setup(service => service.CreateBranchAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("sha123");
        gitHub.Setup(service => service.CommitFilesAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<(string, string)>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("commit456");
        gitHub.Setup(service => service.GetRepositoryAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitHubRepo("owner/repo", "main", false));
        gitHub.Setup(service => service.CreatePullRequestAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitHubPullRequestResponse(1, "https://example.com/pr/1"));

        var encryption = new Mock<IEncryptionService>();
        encryption.Setup(e => e.Decrypt(It.IsAny<byte[]>())).Returns("token");

        var service = new DeploymentSetupService(
            db,
            gitHub.Object,
            readiness.Object,
            SelectorReturning(generator.Object),
            new Mock<IFrontendEnvironmentWiringService>().Object,
            encryption.Object,
            new Mock<IProjectBranchDeployService>().Object);

        await service.GenerateSetupBranchAsync(
            userId,
            "owner",
            "repo",
            new DeploymentSetupRequest("main", parts, ForceRegenerate: true),
            null,
            CancellationToken.None);

        Assert.NotNull(capturedMissing);
        Assert.Contains(capturedMissing!, file => file.Path.Contains("vercel.json", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(capturedMissing!, file => file.Path.Contains("Program.cs", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// A file readiness already corrected (a generated Dockerfile on an older .NET, Applyat 2026-12-10) is
    /// committed as readiness wrote it. Sent to a template, it would come back as the template's file and
    /// lose what the generator put there; sent to Claude, it would cost a call for an answer already known.
    /// </summary>
    [Fact]
    public async Task GenerateSetupBranchAsync_CommitsAFileReadinessCorrected_AsItIs_WithoutTheGenerator()
    {
        await using var db = CreateDb();
        var userId = await SeedUserAsync(db);

        var readiness = new Mock<IDeploymentReadinessService>();
        readiness
            .Setup(service => service.ScanRepositoryAsync(
                It.IsAny<string>(), "owner", "repo", "main",
                It.IsAny<IReadOnlyList<DeploymentPlanPart>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeploymentReadinessResult(
                false, "sha123", false,
                [new MissingDeploymentFile("Dockerfile", "older .NET", DeploymentFileSeverity.Blocking, "FROM mcr.microsoft.com/dotnet/sdk:10.0")],
                [],
                UsesSingleOriginCompose: true));

        var generator = new Mock<IDeploymentFileGenerator>(MockBehavior.Strict);

        IReadOnlyList<(string Path, string Content)>? committed = null;
        var gitHub = new Mock<IGitHubService>();
        gitHub.Setup(service => service.CreateBranchAsync(It.IsAny<string>(), "owner", "repo", It.IsAny<string>(), "sha123", It.IsAny<CancellationToken>()))
            .ReturnsAsync("sha123");
        gitHub.Setup(service => service.CommitFilesAsync(It.IsAny<string>(), "owner", "repo", It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<(string, string)>>(), It.IsAny<CancellationToken>()))
            .Callback((string _, string _, string _, string _, string _, IReadOnlyList<(string, string)> files, CancellationToken _) => committed = files)
            .ReturnsAsync("commit456");
        gitHub.Setup(service => service.GetRepositoryAsync(It.IsAny<string>(), "owner", "repo", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitHubRepo("owner/repo", "main", false));
        gitHub.Setup(service => service.CreatePullRequestAsync(It.IsAny<string>(), "owner", "repo", It.IsAny<string>(), It.IsAny<string>(), "main", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitHubPullRequestResponse(7, "https://github.com/owner/repo/pull/7"));

        var encryption = new Mock<IEncryptionService>();
        encryption.Setup(e => e.Decrypt(It.IsAny<byte[]>())).Returns("token");

        var service = new DeploymentSetupService(
            db, gitHub.Object, readiness.Object, SelectorReturning(generator.Object, DeploymentFileGeneratorSelector.TemplateMode),
            new Mock<IFrontendEnvironmentWiringService>().Object, encryption.Object, new Mock<IProjectBranchDeployService>().Object);

        var parts = new[]
        {
            new DeploymentPlanPart("website", "coolify", RootDirectory: "web", Framework: "angular", ComposeFileLocation: "docker-compose.coolify.yml"),
            new DeploymentPlanPart("server", "coolify", RootDirectory: "", Framework: "dotnet", ComposeFileLocation: "docker-compose.coolify.yml")
        };

        var result = await service.GenerateSetupBranchAsync(
            userId, "owner", "repo", new DeploymentSetupRequest("main", parts), null, CancellationToken.None);

        Assert.Equal(7, result.PullRequestNumber);
        var file = Assert.Single(committed!);
        Assert.Equal(("Dockerfile", "FROM mcr.microsoft.com/dotnet/sdk:10.0"), file);
    }

    private static IDeploymentFileGeneratorSelector SelectorReturning(
        IDeploymentFileGenerator generator,
        string mode = DeploymentFileGeneratorSelector.AiMode)
    {
        var selector = new Mock<IDeploymentFileGeneratorSelector>();
        selector
            .Setup(s => s.SelectAsync(
                It.IsAny<IReadOnlyList<DeploymentPlanPart>>(),
                It.IsAny<bool?>(),
                It.IsAny<Func<string, Task>?>()))
            .ReturnsAsync(new DeploymentFileGeneratorSelection(generator, mode));
        return selector.Object;
    }

    private static DeployAIDbContext CreateDb()
    {
        var options = new DbContextOptionsBuilder<DeployAIDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        return new DeployAIDbContext(options);
    }
}
