using DeployAI.Api.Services.Releases;
using DeployAI.Core.Security;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.GitHub;
using DeployAI.Infrastructure.Options;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace DeployAI.Tests.Services.Previews;

/// <summary>
/// Plan item 5.8: a preview tells the pull request where it can be seen. The release status reporter, reused,
/// records a preview deployment as a transient GitHub environment named after the pull request, never as
/// production, and puts the preview's address on the head commit under its own <c>deployat/preview</c> context,
/// so it never overwrites what production's status says.
/// </summary>
public sealed class PreviewGitHubStatusTests : IAsyncLifetime
{
    private const string Sha = "0123456789abcdef0123456789abcdef01234567";
    private const string PreviewUrl = "http://pr-12-web.203.0.113.7.sslip.io";

    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly Mock<IGitHubService> _gitHub = new(MockBehavior.Strict);
    private readonly Guid _deploymentId = Guid.NewGuid();
    private DeployAIDbContext _db = null!;

    public async Task InitializeAsync()
    {
        await _connection.OpenAsync();
        _db = new DeployAIDbContext(new DbContextOptionsBuilder<DeployAIDbContext>()
            .UseSqlite(_connection)
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options);
        await _db.Database.EnsureCreatedAsync();
        await SeedAsync();
    }

    public async Task DisposeAsync()
    {
        await _db.DisposeAsync();
        await _connection.DisposeAsync();
    }

    [Fact]
    public async Task APreviewStarts_AsATransientEnvironmentNamedAfterThePullRequest()
    {
        _gitHub.Setup(g => g.CreatePreviewDeploymentAsync("gh-token", "acme", "shop", Sha, "pr-12", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(55);

        var id = await Reporter().ReportStartedAsync(_deploymentId, CancellationToken.None);

        Assert.Equal(55, id);
        _gitHub.Verify(g => g.CreateDeploymentAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task APreviewThatWentLive_PutsItsAddressOnThePullRequest()
    {
        await MarkAsync("success");
        _gitHub.Setup(g => g.CreateDeploymentStatusAsync("gh-token", "acme", "shop", 55, "success", PreviewUrl, It.IsAny<string?>(),
                $"Preview live at {PreviewUrl}", It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _gitHub.Setup(g => g.CreateCommitStatusAsync("gh-token", "acme", "shop", Sha, "success", PreviewUrl,
                $"Preview live at {PreviewUrl}", "deployat/preview", It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        await Reporter().ReportFinishedAsync(_deploymentId, 55, CancellationToken.None);

        _gitHub.VerifyAll();
    }

    [Fact]
    public async Task AFailedPreview_SaysSoUnderThePreviewContext_NotProductions()
    {
        await MarkAsync("failed");
        _gitHub.Setup(g => g.CreateCommitStatusAsync("gh-token", "acme", "shop", Sha, "failure", It.IsAny<string?>(),
                It.IsAny<string>(), "deployat/preview", It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        await Reporter().ReportFinishedAsync(_deploymentId, null, CancellationToken.None);

        _gitHub.VerifyAll();
    }

    private GitHubReleaseStatusReporter Reporter()
    {
        var encryption = new Mock<IEncryptionService>();
        encryption.Setup(e => e.Decrypt(It.IsAny<byte[]>())).Returns("gh-token");
        return new GitHubReleaseStatusReporter(
            _db, _gitHub.Object, encryption.Object,
            Microsoft.Extensions.Options.Options.Create(new AppOptions { FrontendUrl = "https://app.deployat.dev" }),
            NullLogger<GitHubReleaseStatusReporter>.Instance);
    }

    private async Task MarkAsync(string status)
    {
        var deployment = await _db.Deployments.IgnoreQueryFilters().Include(d => d.Targets).SingleAsync(d => d.Id == _deploymentId);
        deployment.Status = status;
        foreach (var target in deployment.Targets)
        {
            target.Status = status;
        }

        await _db.SaveChangesAsync();
    }

    private async Task SeedAsync()
    {
        var userId = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        var credentialId = Guid.NewGuid();
        var environmentId = Guid.NewGuid();
        _db.Users.Add(new User { Id = userId, GitHubId = 1, GitHubLogin = "acme", GitHubTokenEncrypted = [1], CreatedAt = DateTimeOffset.UtcNow });
        _db.ProviderCredentials.Add(new ProviderCredential
        {
            Id = credentialId, UserId = userId, ProviderName = "coolify", TokenEncrypted = [1], CreatedAt = DateTimeOffset.UtcNow
        });
        _db.Projects.Add(new Project
        {
            Id = projectId, UserId = userId, Name = "shop", GitHubRepoFullName = "acme/shop", DefaultBranch = "main",
            CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
        });
        _db.Environments.Add(new DeployEnvironment
        {
            Id = environmentId, ProjectId = projectId, Name = "pr-12", Kind = "preview", PullRequestNumber = 12,
            HeadBranch = "feature/login", HeadSha = Sha, PreviewUrl = PreviewUrl, ExpiresAt = DateTimeOffset.UtcNow.AddDays(7),
            CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
        });
        var target = new DeployTarget
        {
            Id = Guid.NewGuid(), ProjectId = projectId, ProviderName = "coolify", CredentialId = credentialId, ProviderProjectId = "copy-web",
            ConfigJson = """{"role":"website"}""", EnvironmentId = environmentId, CreatedAt = DateTimeOffset.UtcNow
        };
        _db.DeployTargets.Add(target);
        var deployment = new Deployment
        {
            Id = _deploymentId, ProjectId = projectId, Branch = "feature/login", Status = "in_progress", GitCommitSha = Sha,
            EnvironmentId = environmentId, CreatedAt = DateTimeOffset.UtcNow
        };
        deployment.Targets.Add(new DeploymentTarget
        {
            Id = Guid.NewGuid(), DeployTargetId = target.Id, ProviderName = "coolify", Status = "in_progress", DeployUrl = PreviewUrl
        });
        _db.Deployments.Add(deployment);
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
    }
}
