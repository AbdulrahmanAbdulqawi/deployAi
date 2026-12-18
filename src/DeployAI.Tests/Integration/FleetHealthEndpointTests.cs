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
/// What the Health page reads, through the real controller and database. A check that a later run no
/// longer makes keeps its row for a week, and was listed beside the fresh answers as if it were one: an
/// app that had gone online was still "not online yet", and one slow run read as "could not check" for
/// seven days.
/// </summary>
public sealed class FleetHealthEndpointTests : IClassFixture<DeployAIWebApplicationFactory>
{
    private readonly DeployAIWebApplicationFactory _app;

    public FleetHealthEndpointTests(DeployAIWebApplicationFactory app) => _app = app;

    [Fact]
    public async Task OnlyTheLatestRunsAnswers_AreListedAndCounted()
    {
        var latest = DateTimeOffset.UtcNow;
        var project = await ReadOnlyProjectAsync(latest,
            Check("website.reachable", VerificationCheckStatus.Passed, latest),
            Check("deployment.never_succeeded", VerificationCheckStatus.Inconclusive, latest.AddHours(-2)),
            Check("project.sweep", VerificationCheckStatus.Inconclusive, latest.AddDays(-3)));

        var check = Assert.Single(project.GetProperty("checks").EnumerateArray());
        Assert.Equal("website.reachable", check.GetProperty("checkId").GetString());
        Assert.Equal(1, project.GetProperty("passed").GetInt32());
        Assert.Equal(0, project.GetProperty("inconclusive").GetInt32());
    }

    /// <summary>PostgreSQL keeps microseconds and the saved health keeps ticks, so one run's two times differ.</summary>
    [Fact]
    public async Task AnAnswerRoundedByTheDatabase_StillBelongsToTheLatestRun()
    {
        var latest = DateTimeOffset.UtcNow;
        var project = await ReadOnlyProjectAsync(latest,
            Check("website.reachable", VerificationCheckStatus.Failed, latest.AddTicks(-9)));

        Assert.Equal(1, project.GetProperty("failed").GetInt32());
    }

    private static ProjectCheckState Check(string id, VerificationCheckStatus status, DateTimeOffset observedAt) => new()
    {
        CheckId = id, Label = id, Target = VerificationCheckTargets.Website, Status = status, Message = "m",
        FirstObservedAt = observedAt, LastObservedAt = observedAt, StatusChangedAt = observedAt
    };

    private async Task<JsonElement> ReadOnlyProjectAsync(DateTimeOffset lastCheckedAt, params ProjectCheckState[] checks)
    {
        var userId = Guid.NewGuid();
        var projectId = Guid.NewGuid();

        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
        db.Users.Add(new User
        {
            Id = userId, GitHubId = Random.Shared.NextInt64(1, long.MaxValue), GitHubLogin = $"user-{userId:N}",
            GitHubTokenEncrypted = [1, 2, 3], CreatedAt = lastCheckedAt, UpdatedAt = lastCheckedAt
        });
        db.Projects.Add(new Project
        {
            Id = projectId, UserId = userId, Name = "Shop", GitHubRepoFullName = "acme/shop",
            DefaultBranch = "main", CreatedAt = lastCheckedAt, UpdatedAt = lastCheckedAt,
            HealthJson = new ProjectHealthState { LastCheckedAt = lastCheckedAt, Status = ProjectHealthStatus.Healthy }.ToJson()
        });
        foreach (var check in checks)
        {
            check.ProjectId = projectId;
            db.ProjectCheckStates.Add(check);
        }

        await db.SaveChangesAsync();

        var token = scope.ServiceProvider.GetRequiredService<IJwtTokenService>()
            .CreateTokenPair(userId, $"user-{userId:N}").AccessToken;
        var client = _app.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var response = await client.GetAsync("/api/fleet/health");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return Assert.Single(body.RootElement.GetProperty("projects").EnumerateArray()).Clone();
    }
}
