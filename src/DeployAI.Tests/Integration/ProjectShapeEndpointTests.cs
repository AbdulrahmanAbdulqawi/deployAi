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
/// <c>POST /api/projects/{id}/shape</c> (plan item 4.17) through the real routing, authentication and
/// serializer: Settings shows what changed and what is left for the user from this answer, so its wire
/// shape is what has to hold.
/// </summary>
public class ProjectShapeEndpointTests : IClassFixture<DeployAIWebApplicationFactory>
{
    private readonly DeployAIWebApplicationFactory _factory;

    public ProjectShapeEndpointTests(DeployAIWebApplicationFactory factory) => _factory = factory;

    [Fact]
    public void TheShapeServiceIsRegistered()
    {
        using var scope = _factory.Services.CreateScope();
        Assert.IsType<ProjectShapeService>(scope.ServiceProvider.GetRequiredService<IProjectShapeService>());
    }

    [Fact]
    public async Task ASwitch_PassesTheAskedShapeOn_AndAnswersWithWhatChangedAndWhatIsLeft()
    {
        var (userId, projectId) = await SeedAsync();
        var shapes = new Mock<IProjectShapeService>();
        shapes
            .Setup(s => s.ChangeAsync(projectId, userId, DeploymentPlanKindValues.CoolifyFullStack, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ShapeChangeResult(
                ShapeChangeOutcome.Changed,
                DeploymentPlanKindValues.CoolifyFullStack,
                ["Your site and API are now two apps."],
                ["Publish asks once before adding the files two apps need."]));
        var client = ClientFor(userId, shapes.Object);

        var response = await client.PostAsJsonAsync($"/api/projects/{projectId}/shape", new { planKind = "coolify-fullstack" });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("coolify-fullstack", body.RootElement.GetProperty("planKind").GetString());
        Assert.True(body.RootElement.GetProperty("changed").GetBoolean());
        Assert.Equal("Your site and API are now two apps.", body.RootElement.GetProperty("changes")[0].GetString());
        Assert.Equal("Publish asks once before adding the files two apps need.", body.RootElement.GetProperty("stillNeedsYou")[0].GetString());
    }

    [Fact]
    public async Task AnotherUsersProject_IsNotFound_AndNothingIsChanged()
    {
        var (_, projectId) = await SeedAsync();
        var (otherUser, _) = await SeedAsync();
        var shapes = new Mock<IProjectShapeService>(MockBehavior.Strict);
        var client = ClientFor(otherUser, shapes.Object);

        var response = await client.PostAsJsonAsync($"/api/projects/{projectId}/shape", new { planKind = "coolify-compose" });

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    private HttpClient ClientFor(Guid userId, IProjectShapeService shapes)
    {
        var app = _factory.WithWebHostBuilder(b => b.ConfigureTestServices(services => services.AddScoped(_ => shapes)));
        var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token(userId));
        return client;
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
