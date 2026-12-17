using DeployAI.Api.Services;
using DeployAI.Api.Services.DeploymentTemplates;
using DeployAI.Core.Deployments;
using DeployAI.Core.Exceptions;
using DeployAI.Data;
using DeployAI.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace DeployAI.Tests.Services;

/// <summary>
/// Publish takes one approval (plan item 4.21). Before it, a first deploy was "required fixes, 33%",
/// "Fix setup", a pull request to merge on GitHub, then Publish again: four steps for files DeployAt
/// writes itself. Now Publish names the files, the user approves once, and DeployAt opens its setup PR,
/// merges it (owner decision D-K; still a PR, never a push to the default branch) and deploys.
/// </summary>
public class PublishServiceTests
{
    private const string ComposeFile = "docker-compose.coolify.yml";

    private readonly Mock<IDeploymentOrchestrator> _orchestrator = new();
    private readonly Mock<IDeploymentReadinessService> _readiness = new();
    private readonly Mock<IDeploymentSetupService> _setup = new();
    private readonly Mock<IBranchDivergenceCheck> _divergence = new();
    private Guid _userId;
    private Guid _projectId;

    [Fact]
    public async Task AReadyProject_StartsDeploying_WithNoQuestion()
    {
        await using var db = await SeedAsync();
        _orchestrator.Setup(Trigger()).ReturnsAsync(Started());

        var result = await Service(db).PublishAsync(_projectId, _userId, approveSetupFiles: false, CancellationToken.None);

        Assert.Equal(PublishStatus.Started, result.Status);
        _setup.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task MissingFilesDeployAtWrites_AskOnce_AndNameTheFiles()
    {
        await using var db = await SeedAsync();
        _orchestrator.Setup(Trigger()).ThrowsAsync(NotReady());
        _readiness.Setup(r => r.ScanProjectAsync(_projectId, "main", It.IsAny<CancellationToken>()))
            .ReturnsAsync(NotReadyResult(new MissingDeploymentFile(ComposeFile, "missing", DeploymentFileSeverity.Blocking)));

        var result = await Service(db).PublishAsync(_projectId, _userId, approveSetupFiles: false, CancellationToken.None);

        Assert.Equal(PublishStatus.NeedsApproval, result.Status);
        Assert.Equal([ComposeFile], result.FilesToAdd);
        Assert.Empty(result.FilesToFix);
        _setup.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task OnApproval_OpensTheSetupPr_MergesIt_AndDeploys()
    {
        await using var db = await SeedAsync();
        _orchestrator.SetupSequence(Trigger()).ThrowsAsync(NotReady()).ReturnsAsync(Started());
        _readiness.Setup(r => r.ScanProjectAsync(_projectId, "main", It.IsAny<CancellationToken>()))
            .ReturnsAsync(NotReadyResult(new MissingDeploymentFile(ComposeFile, "missing", DeploymentFileSeverity.Blocking)));
        _setup.Setup(s => s.FindPendingSetupAsync(_userId, "owner", "app", "main", It.IsAny<CancellationToken>()))
            .ReturnsAsync((PendingDeploymentSetup?)null);
        _setup.Setup(s => s.GenerateSetupBranchAsync(_userId, "owner", "app", It.IsAny<DeploymentSetupRequest>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeploymentSetupResult("deployai/setup-1", 7, "https://github.com/owner/app/pull/7", [ComposeFile]));
        _setup.Setup(s => s.MergeSetupPullRequestAsync(_userId, "owner", "app", 7, _projectId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeploymentSetupMergeResult(true, "completed", null, [], []));

        var result = await Service(db).PublishAsync(_projectId, _userId, approveSetupFiles: true, CancellationToken.None);

        Assert.Equal(PublishStatus.Started, result.Status);
        Assert.Equal("https://github.com/owner/app/pull/7", result.PullRequestUrl);
        _setup.Verify(s => s.MergeSetupPullRequestAsync(_userId, "owner", "app", 7, _projectId, It.IsAny<CancellationToken>()), Times.Once);
        _orchestrator.Verify(Trigger(), Times.Exactly(2));
    }

    [Fact]
    public async Task ASetupPrAlreadyOpen_IsMerged_NotOpenedAgain()
    {
        await using var db = await SeedAsync();
        _orchestrator.SetupSequence(Trigger()).ThrowsAsync(NotReady()).ReturnsAsync(Started());
        _readiness.Setup(r => r.ScanProjectAsync(_projectId, "main", It.IsAny<CancellationToken>()))
            .ReturnsAsync(NotReadyResult(new MissingDeploymentFile(ComposeFile, "missing", DeploymentFileSeverity.Blocking)));
        _setup.Setup(s => s.FindPendingSetupAsync(_userId, "owner", "app", "main", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PendingDeploymentSetup("deployai/setup-1", 5, "https://github.com/owner/app/pull/5"));
        _setup.Setup(s => s.MergeSetupPullRequestAsync(_userId, "owner", "app", 5, _projectId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeploymentSetupMergeResult(true, "completed", null, [], []));

        var result = await Service(db).PublishAsync(_projectId, _userId, approveSetupFiles: true, CancellationToken.None);

        Assert.Equal(PublishStatus.Started, result.Status);
        _setup.Verify(s => s.GenerateSetupBranchAsync(
            It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DeploymentSetupRequest>(),
            It.IsAny<Func<string, Task>?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AFileDeployAtCannotWrite_BlocksWithoutAsking_AndIsTheOnlyThingListed()
    {
        await using var db = await SeedAsync();
        _orchestrator.Setup(Trigger()).ThrowsAsync(NotReady());
        var userFile = new MissingDeploymentFile("src/Api/appsettings.Production.json", "Needs your database name.", DeploymentFileSeverity.Blocking);
        _readiness.Setup(r => r.ScanProjectAsync(_projectId, "main", It.IsAny<CancellationToken>()))
            .ReturnsAsync(NotReadyResult(new MissingDeploymentFile(ComposeFile, "missing", DeploymentFileSeverity.Blocking), userFile));

        var result = await Service(db).PublishAsync(_projectId, _userId, approveSetupFiles: true, CancellationToken.None);

        Assert.Equal(PublishStatus.Blocked, result.Status);
        Assert.Equal([userFile], result.FilesToFix);
        _setup.VerifyNoOtherCalls();
    }

    /// <summary>
    /// Applyat's live run (2026-12-10): a Dockerfile DeployAt generated on .NET 8 has no template to answer
    /// for it, but readiness carries its correction, so it is DeployAt's to fix in the same approval rather
    /// than the user's. The same dialog had listed web/Dockerfile twice for its two findings.
    /// </summary>
    [Fact]
    public async Task ACorrectedFile_IsAddedInTheSameApproval_AndEachPathIsNamedOnce()
    {
        await using var db = await SeedAsync();
        _orchestrator.Setup(Trigger()).ThrowsAsync(NotReady());
        _readiness.Setup(r => r.ScanProjectAsync(_projectId, "main", It.IsAny<CancellationToken>()))
            .ReturnsAsync(NotReadyResult(
                new MissingDeploymentFile("Dockerfile", "older .NET", DeploymentFileSeverity.Blocking, "FROM mcr.microsoft.com/dotnet/sdk:10.0"),
                new MissingDeploymentFile(ComposeFile, "missing", DeploymentFileSeverity.Blocking),
                new MissingDeploymentFile(ComposeFile, "also wrong", DeploymentFileSeverity.Blocking)));

        var result = await Service(db).PublishAsync(_projectId, _userId, approveSetupFiles: false, CancellationToken.None);

        Assert.Equal(PublishStatus.NeedsApproval, result.Status);
        Assert.Equal(["Dockerfile", ComposeFile], result.FilesToAdd);
        Assert.Empty(result.FilesToFix);
    }

    private const string Warning =
        "The branch you're deploying, feature-x, is 5 commits ahead and 22 commits behind main, your repository's default branch.";

    /// <summary>
    /// Plan item 5.2: a deploy of a branch that has drifted from the default branch says so. The orchestrator
    /// compares as it writes the deploy log; Publish passes that same sentence back rather than asking GitHub twice.
    /// </summary>
    [Fact]
    public async Task AStartedPublish_CarriesTheBranchWarning_TheDeployLogOpensWith()
    {
        await using var db = await SeedAsync();
        _orchestrator.Setup(Trigger()).ReturnsAsync(new TriggerDeploymentResult(Guid.NewGuid(), "pending", [], Warning));

        var result = await Service(db).PublishAsync(_projectId, _userId, approveSetupFiles: false, CancellationToken.None);

        Assert.Equal(PublishStatus.Started, result.Status);
        Assert.Equal(Warning, result.BranchWarning);
        _divergence.Verify(d => d.CheckProjectAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task APublishWaitingForApproval_CarriesTheBranchWarning_SoTheApprovalShowsIt()
    {
        await using var db = await SeedAsync();
        _orchestrator.Setup(Trigger()).ThrowsAsync(NotReady());
        _readiness.Setup(r => r.ScanProjectAsync(_projectId, "main", It.IsAny<CancellationToken>()))
            .ReturnsAsync(NotReadyResult(new MissingDeploymentFile(ComposeFile, "missing", DeploymentFileSeverity.Blocking)));
        _divergence.Setup(d => d.CheckProjectAsync(_projectId, _userId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BranchDivergence(BranchDivergenceKind.Diverged, Warning, 5, 22));

        var result = await Service(db).PublishAsync(_projectId, _userId, approveSetupFiles: false, CancellationToken.None);

        Assert.Equal(PublishStatus.NeedsApproval, result.Status);
        Assert.Equal(Warning, result.BranchWarning);
    }

    [Fact]
    public async Task CheckBranch_AnswersTheComparison_AndDeploysNothing()
    {
        await using var db = await SeedAsync();
        var couldNot = BranchDivergence.CouldNotCompare("feature-x", "main", "GitHub could not be reached");
        _divergence.Setup(d => d.CheckProjectAsync(_projectId, _userId, It.IsAny<CancellationToken>())).ReturnsAsync(couldNot);

        var result = await Service(db).CheckBranchAsync(_projectId, _userId, CancellationToken.None);

        Assert.Equal(couldNot, result);
        _orchestrator.VerifyNoOtherCalls();
    }

    private PublishService Service(DeployAIDbContext db) =>
        new(db, _orchestrator.Object, _readiness.Object, _setup.Object, new DeploymentTemplateResolver(new DeploymentTemplateCatalog()),
            _divergence.Object);

    private System.Linq.Expressions.Expression<Func<IDeploymentOrchestrator, Task<TriggerDeploymentResult>>> Trigger() =>
        o => o.TriggerAsync(_projectId, _userId, "main", It.IsAny<CancellationToken>(), It.IsAny<DeploymentTriggeredBy>());

    private static TriggerDeploymentResult Started() => new(Guid.NewGuid(), "pending", []);

    private static DeployAIException NotReady() => new("deployment_not_ready", "Deployment files are missing.");

    private static DeploymentReadinessResult NotReadyResult(params MissingDeploymentFile[] missing) =>
        new(false, "abc123", false, missing, [], UsesSingleOriginCompose: true);

    private async Task<DeployAIDbContext> SeedAsync()
    {
        var db = new DeployAIDbContext(new DbContextOptionsBuilder<DeployAIDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        _userId = Guid.NewGuid();
        _projectId = Guid.NewGuid();
        var credentialId = Guid.NewGuid();
        db.Users.Add(new User { Id = _userId, GitHubId = 1, GitHubLogin = "owner", CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow });
        db.ProviderCredentials.Add(new ProviderCredential
        {
            Id = credentialId, UserId = _userId, ProviderName = "coolify", Label = "Default", TokenEncrypted = [1], CreatedAt = DateTimeOffset.UtcNow
        });
        db.Projects.Add(new Project
        {
            Id = _projectId, UserId = _userId, Name = "app", GitHubRepoFullName = "owner/app", DefaultBranch = "main",
            CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
            DeployTargets =
            [
                new DeployTarget
                {
                    Id = Guid.NewGuid(), ProjectId = _projectId, ProviderName = "coolify", CredentialId = credentialId,
                    ProviderProjectId = "app-uuid", CreatedAt = DateTimeOffset.UtcNow,
                    ConfigJson = $$"""{"role":"website","framework":"angular","rootDirectory":"web","composeFileLocation":"{{ComposeFile}}","composeServerDirectory":"src/Api","composeServerRootDirectory":"src/Api","composeServerFramework":"dotnet"}"""
                }
            ]
        });
        await db.SaveChangesAsync();
        return db;
    }
}
