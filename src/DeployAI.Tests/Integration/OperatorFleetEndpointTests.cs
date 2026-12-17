using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using DeployAI.Core.Deployments;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.Auth;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace DeployAI.Tests.Integration;

/// <summary>
/// The operator's view of every user's apps through the real host. DeployAt had no way to answer "is
/// anything broken anywhere" without signing in as each user; this endpoint answers it with status only
/// — who owns the app, what failed and why — and never another user's logs, settings or secrets. To a
/// non-operator it does not exist (404, like the dedicated-server endpoints).
/// </summary>
public class OperatorFleetEndpointTests : IClassFixture<DeployAIWebApplicationFactory>
{
    private static readonly Guid OperatorId = Guid.NewGuid();

    private readonly DeployAIWebApplicationFactory _factory;

    public OperatorFleetEndpointTests(DeployAIWebApplicationFactory factory) => _factory = factory;

    private WebApplicationFactory<Program> Host() =>
        _factory.WithWebHostBuilder(b => b.UseSetting("Platform:OperatorUserIds", OperatorId.ToString()));

    [Fact]
    public async Task AnOperator_SeesEveryUsersApps_FailingFirst_WithOwnerAndFailingChecksOnly()
    {
        await using var app = Host();
        var alice = await SeedUserAsync(app, "alice");
        var bob = await SeedUserAsync(app, "bob");
        var healthy = await SeedProjectAsync(app, alice, "alice-blog", ProjectHealthStatus.Healthy,
            (VerificationCheckStatus.Passed, "app.exists"));
        var broken = await SeedProjectAsync(app, bob, "bob-shop", ProjectHealthStatus.Down,
            (VerificationCheckStatus.Passed, "app.exists"),
            (VerificationCheckStatus.Failed, "runtime.exceptions"),
            (VerificationCheckStatus.Inconclusive, "domain.tls"));

        using var response = await Client(app, OperatorId).GetAsync("/api/operator/fleet");
        var raw = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(raw);
        var projects = doc.RootElement.GetProperty("projects").EnumerateArray()
            .Where(p => p.GetProperty("projectId").GetGuid() == healthy || p.GetProperty("projectId").GetGuid() == broken)
            .ToList();
        Assert.Equal(2, projects.Count);

        var first = projects[0];
        Assert.Equal(broken, first.GetProperty("projectId").GetGuid());
        Assert.Equal("down", first.GetProperty("status").GetString());
        Assert.Equal(bob, first.GetProperty("owner").GetProperty("userId").GetGuid());
        Assert.Equal("bob", first.GetProperty("owner").GetProperty("gitHubLogin").GetString());
        Assert.Equal(1, first.GetProperty("failed").GetInt32());
        Assert.Equal(1, first.GetProperty("inconclusive").GetInt32());
        Assert.Equal(1, first.GetProperty("passed").GetInt32());
        var problems = first.GetProperty("problems").EnumerateArray().Select(c => c.GetProperty("checkId").GetString()).ToList();
        Assert.Equal(["runtime.exceptions", "domain.tls"], problems);

        Assert.Equal("alice", projects[1].GetProperty("owner").GetProperty("gitHubLogin").GetString());
        Assert.Empty(projects[1].GetProperty("problems").EnumerateArray());

        // Status only: nothing from the user's own account leaves through this view.
        Assert.DoesNotContain("gitHubTokenEncrypted", raw, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("email", raw, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("environment", raw, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ASignedInUserWhoIsNotAnOperator_GetsNotFound()
    {
        await using var app = Host();
        var user = await SeedUserAsync(app, "carol");
        await SeedProjectAsync(app, user, "carol-app", ProjectHealthStatus.Healthy);

        using var response = await Client(app, user).GetAsync("/api/operator/fleet");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task NobodySignedIn_IsTurnedAway()
    {
        await using var app = Host();

        using var response = await app.CreateClient().GetAsync("/api/operator/fleet");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    internal static HttpClient Client(WebApplicationFactory<Program> app, Guid userId)
    {
        string token;
        using (var scope = app.Services.CreateScope())
        {
            token = scope.ServiceProvider.GetRequiredService<IJwtTokenService>()
                .CreateTokenPair(userId, $"user-{userId:N}").AccessToken;
        }

        var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    internal static async Task<Guid> SeedUserAsync(WebApplicationFactory<Program> app, string login)
    {
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
        var id = Guid.NewGuid();
        db.Users.Add(new User
        {
            Id = id,
            GitHubId = Random.Shared.NextInt64(1, long.MaxValue),
            GitHubLogin = login,
            Email = $"{login}@example.test",
            GitHubTokenEncrypted = [1, 2, 3],
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();
        return id;
    }

    internal static async Task<Guid> SeedProjectAsync(
        WebApplicationFactory<Program> app,
        Guid userId,
        string name,
        ProjectHealthStatus status,
        params (VerificationCheckStatus Status, string CheckId)[] checks)
    {
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
        var now = DateTimeOffset.UtcNow;
        var project = new Project
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            Name = name,
            GitHubRepoFullName = $"acme/{name}",
            CreatedAt = now,
            UpdatedAt = now,
            HealthJson = JsonSerializer.Serialize(new ProjectHealthState
            {
                Status = status,
                LastCheckedAt = now,
                Summary = $"{name} is {status}",
            }),
        };
        db.Projects.Add(project);
        foreach (var (checkStatus, checkId) in checks)
        {
            db.ProjectCheckStates.Add(new ProjectCheckState
            {
                ProjectId = project.Id,
                CheckId = checkId,
                Target = "server",
                Label = checkId,
                Message = $"{checkId} {checkStatus}",
                Status = checkStatus,
                FirstObservedAt = now,
            });
        }

        await db.SaveChangesAsync();
        return project.Id;
    }
}
