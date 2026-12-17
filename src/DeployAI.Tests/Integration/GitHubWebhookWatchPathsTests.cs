using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using DeployAI.Infrastructure.Auth;
using System.Text;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.Options;
using DeployAI.Tests.Services;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DeployAI.Tests.Integration;

/// <summary>
/// Plan item 3.46 through the real endpoint, handler, orchestrator and database: a signed push that touched
/// only documentation is recorded as a skipped deployment whose log says why, and nothing is built.
/// </summary>
public sealed class GitHubWebhookWatchPathsTests : IClassFixture<DeployAIWebApplicationFactory>
{
    private const string Secret = "webhook-secret";
    private readonly WebApplicationFactory<Program> _app;

    public GitHubWebhookWatchPathsTests(DeployAIWebApplicationFactory factory)
    {
        _app = factory.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
            services.PostConfigure<GitHubOptions>(o => o.WebhookSecret = Secret)));
    }

    [Fact]
    public async Task ADocsOnlyPush_IsRecordedAsASkippedDeployment_WithTheReasonInItsLog()
    {
        var (projectId, serverTargetId, userId) = await SeedAsync();
        var payload = GitHubWebhookHandlerTests.Push(
            commits: [GitHubWebhookHandlerTests.Commit(modified: ["docs/setup.md"])]);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/webhooks/github")
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };
        request.Headers.Add("X-GitHub-Event", "push");
        request.Headers.Add("X-Hub-Signature-256", GitHubWebhookHandlerTests.Sign(payload, Secret));

        var response = await _app.CreateClient().SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
        var deployment = await db.Deployments.Include(d => d.Targets)
            .SingleAsync(d => d.ProjectId == projectId && d.Status != DeploymentStatuses.Success);
        Assert.Equal(DeploymentStatuses.Skipped, deployment.Status);
        Assert.Equal("after-sha", deployment.GitCommitSha);
        var serverRow = deployment.Targets.Single(t => t.DeployTargetId == serverTargetId);
        Assert.Equal(DeploymentStatuses.Skipped, serverRow.Status);
        var lines = await db.DeploymentLogs.Where(l => l.DeploymentTargetId == serverRow.Id).Select(l => l.Line).ToListAsync();
        Assert.Equal(["Skipped: nothing under api/ changed"], lines);

        // The project list keeps reporting what is running — the earlier successful deploy — not the skip.
        var client = _app.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", AccessToken(userId));
        using var list = JsonDocument.Parse(await client.GetStringAsync("/api/projects"));
        var project = list.RootElement.GetProperty("projects").EnumerateArray()
            .Single(p => p.GetProperty("id").GetGuid() == projectId);
        Assert.Equal(DeploymentStatuses.Success, project.GetProperty("latestDeployment").GetProperty("status").GetString());
    }

    private string AccessToken(Guid userId)
    {
        using var scope = _app.Services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<IJwtTokenService>().CreateTokenPair(userId, $"user-{userId:N}").AccessToken;
    }

    private async Task<(Guid ProjectId, Guid ServerTargetId, Guid UserId)> SeedAsync()
    {
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
        var now = DateTimeOffset.UtcNow;
        var userId = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        var serverTargetId = Guid.NewGuid();
        var websiteTargetId = Guid.NewGuid();
        var api = new Service { Id = Guid.NewGuid(), ProjectId = projectId, Name = "api", Kind = "web", UnitPath = "api", CreatedAt = now, UpdatedAt = now };
        var web = new Service { Id = Guid.NewGuid(), ProjectId = projectId, Name = "web", Kind = "static", UnitPath = "client", CreatedAt = now, UpdatedAt = now };
        db.Users.Add(new User { Id = userId, GitHubId = 77, GitHubLogin = $"user-{userId:N}", CreatedAt = now, UpdatedAt = now });
        db.Services.AddRange(api, web);
        db.Projects.Add(new Project
        {
            Id = projectId, UserId = userId, Name = "Demo", GitHubRepoFullName = "tester/demo", DefaultBranch = "main",
            AutoDeployEnabled = true, CreatedAt = now, UpdatedAt = now,
            DeployTargets =
            [
                new DeployTarget { Id = serverTargetId, ProjectId = projectId, ServiceId = api.Id, ProviderName = "coolify", CredentialId = Guid.NewGuid(), ProviderProjectId = "api", ConfigJson = """{"role":"server"}""", CreatedAt = now },
                new DeployTarget { Id = websiteTargetId, ProjectId = projectId, ServiceId = web.Id, ProviderName = "coolify", CredentialId = Guid.NewGuid(), ProviderProjectId = "web", ConfigJson = """{"role":"website"}""", CreatedAt = now }
            ]
        });
        var earlier = new Deployment { Id = Guid.NewGuid(), ProjectId = projectId, Branch = "main", Status = DeploymentStatuses.Success, CreatedAt = now.AddDays(-1) };
        earlier.Targets.Add(new DeploymentTarget { Id = Guid.NewGuid(), DeploymentId = earlier.Id, DeployTargetId = serverTargetId, ProviderName = "coolify", Status = DeploymentStatuses.Success });
        earlier.Targets.Add(new DeploymentTarget { Id = Guid.NewGuid(), DeploymentId = earlier.Id, DeployTargetId = websiteTargetId, ProviderName = "coolify", Status = DeploymentStatuses.Success });
        db.Deployments.Add(earlier);
        await db.SaveChangesAsync();
        return (projectId, serverTargetId, userId);
    }
}
