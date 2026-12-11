using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using DeployAI.Api.Services;
using DeployAI.Core.Deployments;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.Auth;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace DeployAI.Tests.Integration;

/// <summary>
/// <c>POST /api/projects/{id}/publish</c> (plan item 4.21) through the real routing, authentication and
/// serializer: the client decides between "deploying", "approve these files" and "fix this yourself" from
/// the status string and the file list, so the wire shape is what has to hold.
/// </summary>
public class PublishEndpointTests : IClassFixture<DeployAIWebApplicationFactory>
{
    private readonly DeployAIWebApplicationFactory _factory;

    public PublishEndpointTests(DeployAIWebApplicationFactory factory) => _factory = factory;

    [Fact]
    public void ThePublishServiceIsRegistered()
    {
        using var scope = _factory.Services.CreateScope();
        Assert.IsType<PublishService>(scope.ServiceProvider.GetRequiredService<IPublishService>());
    }

    [Fact]
    public async Task NeedsApproval_IsSentWithTheFilesToAdd_AndTheApprovalIsPassedOn()
    {
        var (userId, projectId) = await SeedAsync();
        var publish = new Mock<IPublishService>();
        publish
            .Setup(p => p.PublishAsync(projectId, userId, true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PublishResult(PublishStatus.NeedsApproval, null, ["docker-compose.coolify.yml"], []));
        using var app = _factory.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
            services.AddScoped(_ => publish.Object)));
        var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token(userId));

        var response = await client.PostAsJsonAsync($"/api/projects/{projectId}/publish", new { approveSetupFiles = true });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("NeedsApproval", body.RootElement.GetProperty("status").GetString());
        Assert.Equal("docker-compose.coolify.yml", body.RootElement.GetProperty("filesToAdd")[0].GetString());
    }

    [Fact]
    public void TheBranchDivergenceCheckIsRegistered_AndReachesTheOrchestrator()
    {
        using var scope = _factory.Services.CreateScope();
        Assert.IsType<BranchDivergenceCheck>(scope.ServiceProvider.GetRequiredService<IBranchDivergenceCheck>());
        var orchestrator = scope.ServiceProvider.GetRequiredService<IDeploymentOrchestrator>();
        var field = typeof(DeploymentOrchestrator).GetField("_divergence", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        Assert.NotNull(field?.GetValue(orchestrator));
    }

    /// <summary>Plan item 5.2: the confirm step asks before Publish, and reads the kind and the sentence off the wire.</summary>
    [Fact]
    public async Task BranchCheck_SendsTheKindAsAString_AndTheSentence()
    {
        var (userId, projectId) = await SeedAsync();
        var publish = new Mock<IPublishService>();
        publish
            .Setup(p => p.CheckBranchAsync(projectId, userId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(BranchDivergence.CouldNotCompare("feature-x", "main", "GitHub could not be reached"));
        using var app = _factory.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
            services.AddScoped(_ => publish.Object)));
        var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token(userId));

        var response = await client.GetAsync($"/api/projects/{projectId}/publish/branch-check");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("CouldNotCompare", body.RootElement.GetProperty("kind").GetString());
        Assert.Equal(
            "DeployAt could not compare feature-x with main: GitHub could not be reached.",
            body.RootElement.GetProperty("warning").GetString());
    }

    [Fact]
    public async Task APublishThatStarted_SendsTheBranchWarning()
    {
        var (userId, projectId) = await SeedAsync();
        var publish = new Mock<IPublishService>();
        publish
            .Setup(p => p.PublishAsync(projectId, userId, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PublishResult(PublishStatus.Started, Guid.NewGuid(), [], [], BranchWarning: "feature-x is behind main."));
        using var app = _factory.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
            services.AddScoped(_ => publish.Object)));
        var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token(userId));

        var response = await client.PostAsJsonAsync($"/api/projects/{projectId}/publish", new { approveSetupFiles = false });

        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("feature-x is behind main.", body.RootElement.GetProperty("branchWarning").GetString());
    }

    private string Token(Guid userId)
    {
        using var scope = _factory.Services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<IJwtTokenService>().CreateTokenPair(userId, $"user-{userId:N}").AccessToken;
    }

    private async Task<(Guid UserId, Guid ProjectId)> SeedAsync()
    {
        var userId = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
        db.Users.Add(new User
        {
            Id = userId, GitHubId = Random.Shared.NextInt64(1, long.MaxValue), GitHubLogin = $"user-{userId:N}",
            GitHubTokenEncrypted = [1, 2, 3], CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
        });
        db.Projects.Add(new Project
        {
            Id = projectId, UserId = userId, Name = "app", GitHubRepoFullName = "tester/app", DefaultBranch = "main",
            CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();
        return (userId, projectId);
    }
}
