using DeployAI.Api.Services.Releases;
using DeployAI.Core.Deployments;
using DeployAI.Core.Providers;
using DeployAI.Core.Security;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.GitHub;
using DeployAI.Infrastructure.Options;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using DeployAI.Tests.Integration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace DeployAI.Tests.Services.Releases;

/// <summary>
/// What DeployAt tells GitHub about a release (plan 4.6, doc 14 §3.2 last step): one GitHub
/// deployment per release, its final state, and a <c>deployat/production</c> commit status whose
/// description a non-technical user can read on the commit itself.
/// </summary>
public sealed class GitHubReleaseStatusReporterTests : IAsyncLifetime
{
    private const string Sha = "0123456789abcdef0123456789abcdef01234567";
    private const string Token = "gh-token";
    private const string FrontendUrl = "https://app.deployat.dev";

    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private DeployAIDbContext _db = null!;
    private readonly Mock<IGitHubService> _gitHub = new(MockBehavior.Strict);
    private readonly Guid _projectId = Guid.NewGuid();
    private readonly Guid _deploymentId = Guid.NewGuid();
    private readonly Guid _credentialId = Guid.NewGuid();

    public async Task InitializeAsync()
    {
        await _connection.OpenAsync();
        _db = new DeployAIDbContext(new DbContextOptionsBuilder<DeployAIDbContext>().UseSqlite(_connection).Options);
        await _db.Database.EnsureCreatedAsync();
    }

    public async Task DisposeAsync()
    {
        await _db.DisposeAsync();
        await _connection.DisposeAsync();
    }

    private GitHubReleaseStatusReporter CreateReporter()
    {
        var encryption = new Mock<IEncryptionService>();
        encryption.Setup(e => e.Decrypt(It.IsAny<byte[]>())).Returns(Token);
        return new GitHubReleaseStatusReporter(
            _db,
            _gitHub.Object,
            encryption.Object,
            Microsoft.Extensions.Options.Options.Create(new AppOptions { FrontendUrl = FrontendUrl }),
            NullLogger<GitHubReleaseStatusReporter>.Instance);
    }

    private string LogUrl => $"{FrontendUrl}/projects/{_projectId}/deploy/{_deploymentId}";

    private sealed record TargetSeed(string Role, string Status, string? DeployUrl, string? FailureReason = null);

    private async Task SeedAsync(string status, string? sha, string repoFullName, params TargetSeed[] targets)
    {
        var userId = Guid.NewGuid();
        _db.Users.Add(new User
        {
            Id = userId,
            GitHubId = 1,
            GitHubLogin = "acme",
            GitHubTokenEncrypted = [1],
            CreatedAt = DateTimeOffset.UtcNow
        });
        _db.ProviderCredentials.Add(new ProviderCredential
        {
            Id = _credentialId,
            UserId = userId,
            ProviderName = ProviderNameValues.Coolify,
            TokenEncrypted = [1],
            CreatedAt = DateTimeOffset.UtcNow
        });
        var project = new Project
        {
            Id = _projectId,
            UserId = userId,
            Name = "shop",
            GitHubRepoFullName = repoFullName,
            DefaultBranch = "main",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        _db.Projects.Add(project);
        var deployment = new Deployment
        {
            Id = _deploymentId,
            ProjectId = _projectId,
            Branch = "main",
            Status = status,
            GitCommitSha = sha,
            CreatedAt = DateTimeOffset.UtcNow
        };
        _db.Deployments.Add(deployment);

        var created = DateTimeOffset.UtcNow;
        foreach (var seed in targets)
        {
            created = created.AddSeconds(1);
            var deployTarget = new DeployTarget
            {
                Id = Guid.NewGuid(),
                ProjectId = _projectId,
                ProviderName = ProviderNameValues.Coolify,
                CredentialId = _credentialId,
                ProviderProjectId = seed.Role,
                ConfigJson = $$"""{"role":"{{seed.Role}}"}""",
                CreatedAt = created
            };
            _db.DeployTargets.Add(deployTarget);
            _db.DeploymentTargets.Add(new DeploymentTarget
            {
                Id = Guid.NewGuid(),
                DeploymentId = _deploymentId,
                DeployTargetId = deployTarget.Id,
                ProviderName = ProviderNameValues.Coolify,
                Status = seed.Status,
                DeployUrl = seed.DeployUrl,
                FailureReason = seed.FailureReason,
                StartedAt = created,
                CompletedAt = created
            });
        }

        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
    }

    private void ExpectFinish(string deploymentState, string commitState, string? environmentUrl, string description)
    {
        _gitHub
            .Setup(g => g.CreateDeploymentStatusAsync(
                Token, "acme", "shop", 77, deploymentState, environmentUrl, LogUrl, description, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true)
            .Verifiable();
        _gitHub
            .Setup(g => g.CreateCommitStatusAsync(
                Token, "acme", "shop", Sha, commitState, environmentUrl ?? LogUrl, description, "deployat/production",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(true)
            .Verifiable();
    }

    [Fact]
    public async Task Started_CreatesOneProductionDeploymentForTheCommit_AndReturnsItsId()
    {
        await SeedAsync(DeploymentStatuses.InProgress, Sha, "acme/shop",
            new TargetSeed(DeploymentPartRoles.Website, DeploymentStatuses.InProgress, null));
        _gitHub
            .Setup(g => g.CreateDeploymentAsync(Token, "acme", "shop", Sha, "production", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(77)
            .Verifiable();

        var id = await CreateReporter().ReportStartedAsync(_deploymentId, CancellationToken.None);

        Assert.Equal(77, id);
        _gitHub.Verify();
    }

    /// <summary>
    /// Plan item 4.30 (owner decision D-C): a release whose only service waits on the user's merge is not a
    /// failure, and was told nothing at all before (the reporter only knew how a release ended). Pending is
    /// GitHub's word for "not done, not broken".
    /// </summary>
    [Fact]
    public async Task WaitingForYou_ReportsPending_NotAFailure()
    {
        await SeedAsync(DeploymentStatuses.WaitingForYou, Sha, "acme/shop",
            new TargetSeed(DeploymentPartRoles.Server, DeploymentStatuses.WaitingForYou, null));
        ExpectFinish("pending", "pending", null, "Waiting for you: merge the pull request DeployAt opened, then redeploy");

        await CreateReporter().ReportFinishedAsync(_deploymentId, 77, CancellationToken.None);

        _gitHub.Verify();
    }

    [Fact]
    public async Task Success_ReportsSuccess_WithTheWebsiteUrl_EvenWhenTheServerIsListedFirst()
    {
        await SeedAsync(DeploymentStatuses.Success, Sha, "acme/shop",
            new TargetSeed(DeploymentPartRoles.Server, DeploymentStatuses.Success, "https://api.shop.example.com"),
            new TargetSeed(DeploymentPartRoles.Website, DeploymentStatuses.Success, "https://shop.example.com"));
        ExpectFinish("success", "success", "https://shop.example.com", "Live at https://shop.example.com");

        await CreateReporter().ReportFinishedAsync(_deploymentId, 77, CancellationToken.None);

        _gitHub.Verify();
    }

    [Fact]
    public async Task Failed_WhenNeverHealthy_SaysSoInPlainWords()
    {
        await SeedAsync(DeploymentStatuses.Failed, Sha, "acme/shop",
            new TargetSeed(DeploymentPartRoles.Server, DeploymentStatuses.Failed, null, ReleaseFailureReasonValues.NeverHealthy));
        ExpectFinish("failure", "failure", null,
            "The new version never became healthy; the old one is still serving");

        await CreateReporter().ReportFinishedAsync(_deploymentId, 77, CancellationToken.None);

        _gitHub.Verify();
    }

    [Fact]
    public async Task Partial_ReportsError_AndNamesTheLiveUrlThatDidGoLive()
    {
        await SeedAsync(DeploymentStatuses.Partial, Sha, "acme/shop",
            new TargetSeed(DeploymentPartRoles.Website, DeploymentStatuses.Failed, null, ReleaseFailureReasonValues.CodeBuild),
            new TargetSeed(DeploymentPartRoles.Server, DeploymentStatuses.Success, "https://api.shop.example.com"));
        ExpectFinish("error", "error", "https://api.shop.example.com", "Some services did not go live");

        await CreateReporter().ReportFinishedAsync(_deploymentId, 77, CancellationToken.None);

        _gitHub.Verify();
    }

    [Fact]
    public async Task Finished_WithoutAGitHubDeployment_StillSetsTheCommitStatus()
    {
        // GitHub refused the deployment at the start (a 409/422): the commit still deserves to say
        // where it went live.
        await SeedAsync(DeploymentStatuses.Success, Sha, "acme/shop",
            new TargetSeed(DeploymentPartRoles.Website, DeploymentStatuses.Success, "https://shop.example.com"));
        _gitHub
            .Setup(g => g.CreateCommitStatusAsync(
                Token, "acme", "shop", Sha, "success", "https://shop.example.com", "Live at https://shop.example.com",
                "deployat/production", It.IsAny<CancellationToken>()))
            .ReturnsAsync(true)
            .Verifiable();

        await CreateReporter().ReportFinishedAsync(_deploymentId, null, CancellationToken.None);

        _gitHub.Verify();
    }

    [Fact]
    public async Task Skipped_ReportsSuccess_WithTheUrlTheLastSuccessfulReleaseWentLiveAt()
    {
        // A skipped deployment's own rows carry no URL; GitHub's Environments panel should still get one.
        await SeedAsync(DeploymentStatuses.Skipped, Sha, "acme/shop",
            new TargetSeed(DeploymentPartRoles.Website, DeploymentStatuses.Skipped, null));
        var website = await _db.DeployTargets.AsNoTracking().SingleAsync();
        var earlier = new Deployment
        {
            Id = Guid.NewGuid(),
            ProjectId = _projectId,
            Branch = "main",
            Status = DeploymentStatuses.Success,
            CreatedAt = DateTimeOffset.UtcNow.AddDays(-1)
        };
        _db.Deployments.Add(earlier);
        _db.DeploymentTargets.Add(new DeploymentTarget
        {
            Id = Guid.NewGuid(),
            DeploymentId = earlier.Id,
            DeployTargetId = website.Id,
            ProviderName = ProviderNameValues.Coolify,
            Status = DeploymentStatuses.Success,
            DeployUrl = "https://shop.example.com",
            CompletedAt = DateTimeOffset.UtcNow.AddDays(-1)
        });
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        ExpectFinish("success", "success", "https://shop.example.com", "Nothing new to release; live at https://shop.example.com");

        await CreateReporter().ReportFinishedAsync(_deploymentId, 77, CancellationToken.None);

        _gitHub.Verify();
    }

    [Fact]
    public async Task Skipped_WithNoEarlierRelease_ReportsSuccessWithoutAUrl()
    {
        await SeedAsync(DeploymentStatuses.Skipped, Sha, "acme/shop",
            new TargetSeed(DeploymentPartRoles.Website, DeploymentStatuses.Skipped, null));
        ExpectFinish("success", "success", null, "Nothing in this change needed a new release; the live version already has it");

        await CreateReporter().ReportFinishedAsync(_deploymentId, 77, CancellationToken.None);

        _gitHub.Verify();
    }

    [Fact]
    public async Task Cancelled_ReportsError()
    {
        await SeedAsync(DeploymentStatuses.Cancelled, Sha, "acme/shop",
            new TargetSeed(DeploymentPartRoles.Website, DeploymentStatuses.Cancelled, null));
        ExpectFinish("error", "error", null, "The release was cancelled; the old version is still serving");

        await CreateReporter().ReportFinishedAsync(_deploymentId, 77, CancellationToken.None);

        _gitHub.Verify();
    }

    [Fact]
    public async Task StillRunning_SendsNothingAtTheEnd()
    {
        await SeedAsync(DeploymentStatuses.InProgress, Sha, "acme/shop",
            new TargetSeed(DeploymentPartRoles.Website, DeploymentStatuses.InProgress, null));

        await CreateReporter().ReportFinishedAsync(_deploymentId, 77, CancellationToken.None);

        _gitHub.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task NoGitHubToken_SendsNothing()
    {
        await SeedAsync(DeploymentStatuses.Success, Sha, "acme/shop",
            new TargetSeed(DeploymentPartRoles.Website, DeploymentStatuses.Success, "https://shop.example.com"));
        var user = await _db.Users.SingleAsync();
        user.GitHubTokenEncrypted = [];
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        var reporter = CreateReporter();

        var id = await reporter.ReportStartedAsync(_deploymentId, CancellationToken.None);
        await reporter.ReportFinishedAsync(_deploymentId, 77, CancellationToken.None);

        Assert.Null(id);
        _gitHub.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task UndecryptableGitHubToken_SendsNothing_AndDoesNotThrow()
    {
        await SeedAsync(DeploymentStatuses.Success, Sha, "acme/shop",
            new TargetSeed(DeploymentPartRoles.Website, DeploymentStatuses.Success, "https://shop.example.com"));
        var encryption = new Mock<IEncryptionService>();
        encryption.Setup(e => e.Decrypt(It.IsAny<byte[]>())).Throws(new System.Security.Cryptography.CryptographicException("bad key"));
        var reporter = new GitHubReleaseStatusReporter(
            _db,
            _gitHub.Object,
            encryption.Object,
            Microsoft.Extensions.Options.Options.Create(new AppOptions { FrontendUrl = FrontendUrl }),
            NullLogger<GitHubReleaseStatusReporter>.Instance);

        var id = await reporter.ReportStartedAsync(_deploymentId, CancellationToken.None);
        await reporter.ReportFinishedAsync(_deploymentId, 77, CancellationToken.None);

        Assert.Null(id);
        _gitHub.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task NoCommitSha_SendsNothing()
    {
        await SeedAsync(DeploymentStatuses.Success, null, "acme/shop",
            new TargetSeed(DeploymentPartRoles.Website, DeploymentStatuses.Success, "https://shop.example.com"));
        var reporter = CreateReporter();

        var id = await reporter.ReportStartedAsync(_deploymentId, CancellationToken.None);
        await reporter.ReportFinishedAsync(_deploymentId, 77, CancellationToken.None);

        Assert.Null(id);
        _gitHub.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task UnparsableRepositoryName_SendsNothing()
    {
        await SeedAsync(DeploymentStatuses.Success, Sha, "not-a-repo",
            new TargetSeed(DeploymentPartRoles.Website, DeploymentStatuses.Success, "https://shop.example.com"));
        var reporter = CreateReporter();

        var id = await reporter.ReportStartedAsync(_deploymentId, CancellationToken.None);
        await reporter.ReportFinishedAsync(_deploymentId, 77, CancellationToken.None);

        Assert.Null(id);
        _gitHub.VerifyNoOtherCalls();
    }
}

/// <summary>
/// Wiring: the reporter resolves from the real host, with the typed GitHub client behind it
/// (whose constructor now takes a logger). Unit tests above construct both by hand and would not
/// notice a missing registration.
/// </summary>
public sealed class GitHubReleaseStatusReporterWiringTests : IClassFixture<DeployAIWebApplicationFactory>
{
    private readonly DeployAIWebApplicationFactory _factory;

    public GitHubReleaseStatusReporterWiringTests(DeployAIWebApplicationFactory factory) =>
        _factory = factory;

    [Fact]
    public void Reporter_ResolvesFromTheApiHost()
    {
        using var scope = _factory.Services.CreateScope();
        var reporter = scope.ServiceProvider.GetService<IGitHubReleaseStatusReporter>();

        Assert.IsType<GitHubReleaseStatusReporter>(reporter);
    }
}
