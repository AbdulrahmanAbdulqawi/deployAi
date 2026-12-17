using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using DeployAI.Core.Deployments;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.Auth;
using Microsoft.Extensions.DependencyInjection;

namespace DeployAI.Tests.Integration;

/// <summary>
/// The health counts the overview banner and the app list read, through the real controller and
/// database. On 2026-12-11 the banner said "3 of 4 checks passed; 1 could not be checked" and,
/// on the next line, "3 of 5 checks passed": the summary counts the checks that apply to the app,
/// and the total the API sent also counted the one that was skipped because it did not apply.
/// </summary>
public sealed class ProjectHealthCountsEndpointTests : IClassFixture<DeployAIWebApplicationFactory>
{
    private readonly DeployAIWebApplicationFactory _app;

    public ProjectHealthCountsEndpointTests(DeployAIWebApplicationFactory app) => _app = app;

    [Theory]
    [InlineData("health")]
    [InlineData("")]
    public async Task TheTotal_CountsOnlyChecksThatApply_LikeTheSummary(string path)
    {
        var (client, projectId) = await SeedAsync(new ProjectHealthState
        {
            LastCheckedAt = DateTimeOffset.UtcNow,
            Status = ProjectHealthStatus.Healthy,
            PassedChecks = 3,
            InconclusiveChecks = 1,
            SkippedChecks = 1,
            TotalChecks = 5,
            Summary = "3 of 4 checks passed; 1 could not be checked.",
        });

        var response = await client.GetAsync($"/api/projects/{projectId}/{path}".TrimEnd('/'));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var health = path == "health" ? body.RootElement : body.RootElement.GetProperty("health");
        Assert.Equal(3, health.GetProperty("passedChecks").GetInt32());
        Assert.Equal(4, health.GetProperty("totalChecks").GetInt32());
    }

    private async Task<(HttpClient Client, Guid ProjectId)> SeedAsync(ProjectHealthState health)
    {
        var userId = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        using (var scope = _app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
            db.Users.Add(new User
            {
                Id = userId, GitHubId = Random.Shared.NextInt64(1, long.MaxValue), GitHubLogin = $"user-{userId:N}",
                GitHubTokenEncrypted = [1, 2, 3], CreatedAt = now, UpdatedAt = now
            });
            db.Projects.Add(new Project
            {
                Id = projectId, UserId = userId, Name = "Shop", GitHubRepoFullName = "acme/shop",
                DefaultBranch = "main", CreatedAt = now, UpdatedAt = now, HealthJson = health.ToJson()
            });
            await db.SaveChangesAsync();
        }

        string accessToken;
        using (var scope = _app.Services.CreateScope())
        {
            accessToken = scope.ServiceProvider.GetRequiredService<IJwtTokenService>()
                .CreateTokenPair(userId, $"user-{userId:N}").AccessToken;
        }

        var client = _app.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return (client, projectId);
    }
}
