using DeployAI.Api.Services;
using DeployAI.Core.Exceptions;
using DeployAI.Core.Security;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.GitHub;
using DeployAI.Infrastructure.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Options;
using Moq;

namespace DeployAI.Tests.Services.Previews;

/// <summary>
/// Plan item 5.4: turning previews on makes the repository webhook deliver pull requests. A webhook DeployAt
/// made for auto-deploy before previews existed delivers pushes alone, and is widened in place rather than
/// left as it was (a fix has to reach the resources that already exist); with none, one is created. Turning
/// previews off removes the webhook only when auto-deploy does not need it either.
/// </summary>
public class PreviewWebhookRegistrationTests
{
    private readonly Mock<IGitHubService> _gitHub = new();

    [Fact]
    public async Task TurningPreviewsOn_WidensAnExistingPushOnlyWebhook()
    {
        await using var db = NewDb();
        var project = await SeedAsync(db, autoDeploy: true, hookId: 77);

        await Service(db).SetPreviewsAsync(project, true, CancellationToken.None);

        Assert.True(project.PreviewsEnabled);
        Assert.Equal(77, project.GitHubWebhookId);
        _gitHub.Verify(g => g.UpdateRepoWebhookEventsAsync(
            "gh-token", "tester", "breeze", 77,
            It.Is<IReadOnlyList<string>>(e => e.SequenceEqual(new[] { "push", "pull_request" })),
            It.IsAny<CancellationToken>()), Times.Once);
        _gitHub.Verify(g => g.CreateRepoWebhookAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task TurningPreviewsOn_WithNoWebhook_CreatesOne()
    {
        await using var db = NewDb();
        var project = await SeedAsync(db, autoDeploy: false, hookId: null);
        _gitHub.Setup(g => g.CreateRepoWebhookAsync("gh-token", "tester", "breeze",
                "https://api.example.com/api/webhooks/github", "s3cret", It.IsAny<CancellationToken>()))
            .ReturnsAsync(88);

        await Service(db).SetPreviewsAsync(project, true, CancellationToken.None);

        Assert.True(project.PreviewsEnabled);
        Assert.Equal(88, project.GitHubWebhookId);
        Assert.False(project.AutoDeployEnabled);
    }

    [Fact]
    public async Task TurningPreviewsOff_KeepsTheWebhookAutoDeployUses()
    {
        await using var db = NewDb();
        var project = await SeedAsync(db, autoDeploy: true, hookId: 77, previews: true);

        await Service(db).SetPreviewsAsync(project, false, CancellationToken.None);

        Assert.False(project.PreviewsEnabled);
        Assert.Equal(77, project.GitHubWebhookId);
        _gitHub.Verify(g => g.DeleteRepoWebhookAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task TurningPreviewsOff_RemovesAWebhookNothingElseNeeds()
    {
        await using var db = NewDb();
        var project = await SeedAsync(db, autoDeploy: false, hookId: 77, previews: true);

        await Service(db).SetPreviewsAsync(project, false, CancellationToken.None);

        Assert.False(project.PreviewsEnabled);
        Assert.Null(project.GitHubWebhookId);
        _gitHub.Verify(g => g.DeleteRepoWebhookAsync("gh-token", "tester", "breeze", 77, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task TurningAutoDeployOff_KeepsTheWebhookPreviewsUse()
    {
        await using var db = NewDb();
        var project = await SeedAsync(db, autoDeploy: true, hookId: 77, previews: true);

        await Service(db).SetAutoDeployAsync(project, false, CancellationToken.None);

        Assert.False(project.AutoDeployEnabled);
        Assert.Equal(77, project.GitHubWebhookId);
        _gitHub.Verify(g => g.DeleteRepoWebhookAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<long>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task WithNoWebhookSecret_PreviewsCannotBeTurnedOn_AndSaySo()
    {
        await using var db = NewDb();
        var project = await SeedAsync(db, autoDeploy: false, hookId: null);

        var refused = await Assert.ThrowsAsync<DeployAIException>(() =>
            Service(db, secret: "").SetPreviewsAsync(project, true, CancellationToken.None));

        Assert.Equal("webhook_not_configured", refused.ErrorCode);
        Assert.False(project.PreviewsEnabled);
    }

    private GitHubWebhookRegistrationService Service(DeployAIDbContext db, string secret = "s3cret")
    {
        var encryption = new Mock<IEncryptionService>();
        encryption.Setup(e => e.Decrypt(It.IsAny<byte[]>())).Returns("gh-token");
        return new GitHubWebhookRegistrationService(
            db,
            _gitHub.Object,
            encryption.Object,
            Options.Create(new AppOptions { ApiUrl = "https://api.example.com/" }),
            Options.Create(new GitHubOptions { WebhookSecret = secret }));
    }

    private static DeployAIDbContext NewDb() =>
        new(new DbContextOptionsBuilder<DeployAIDbContext>()
            .UseInMemoryDatabase($"previews-{Guid.NewGuid():N}")
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options);

    private static async Task<Project> SeedAsync(DeployAIDbContext db, bool autoDeploy, long? hookId, bool previews = false)
    {
        var userId = Guid.NewGuid();
        db.Users.Add(new User
        {
            Id = userId, GitHubId = 1, GitHubLogin = "tester", GitHubTokenEncrypted = [1],
            CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
        });
        var project = new Project
        {
            Id = Guid.NewGuid(), UserId = userId, Name = "breeze", GitHubRepoFullName = "tester/breeze", DefaultBranch = "main",
            AutoDeployEnabled = autoDeploy, GitHubWebhookId = hookId, PreviewsEnabled = previews,
            CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
        };
        db.Projects.Add(project);
        await db.SaveChangesAsync();
        return project;
    }
}
