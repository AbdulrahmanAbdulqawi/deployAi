using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using DeployAI.Api.Services.Detection;
using DeployAI.Core.Deployments;
using DeployAI.Core.Detection;
using DeployAI.Core.Providers;
using DeployAI.Core.Security;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.Auth;
using DeployAI.Infrastructure.GitHub;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;

namespace DeployAI.Tests.Integration;

/// <summary>
/// Plan item 5.1 through the real controllers, orchestrator and database: deploying a project made
/// before environments were first-class gives it a production environment mapped to its Coolify
/// environment, the deployment records that environment, and the project detail lists it read-only.
/// </summary>
public sealed class ProjectEnvironmentsEndpointTests : IClassFixture<DeployAIWebApplicationFactory>
{
    private readonly WebApplicationFactory<Program> _app;

    public ProjectEnvironmentsEndpointTests(DeployAIWebApplicationFactory factory)
    {
        var readiness = new Mock<IDeploymentReadinessService>();
        readiness
            .Setup(r => r.ScanProjectAsync(It.IsAny<Guid>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeploymentReadinessResult(true, "abc123", false, [], []));

        _app = factory.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.RemoveAll<IDetectionService>();
            services.AddScoped<IDetectionService, NothingDeclared>();
            services.RemoveAll<IDeploymentReadinessService>();
            services.AddSingleton(readiness.Object);
            services.RemoveAll<IGitHubService>();
            services.AddSingleton(new Mock<IGitHubService>().Object);
        }));
    }

    [Fact]
    public async Task DeployingALegacyProject_RecordsTheDeploymentsEnvironment_AndTheDetailListsIt()
    {
        var (client, userId) = await SeedUserAsync();
        var projectId = Guid.NewGuid();
        using (var scope = _app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
            db.Projects.Add(new Project
            {
                Id = projectId, UserId = userId, Name = "Legacy app", GitHubRepoFullName = "acme/legacy", DefaultBranch = "main",
                CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
                DeployTargets =
                [
                    new DeployTarget
                    {
                        Id = Guid.NewGuid(), ProjectId = projectId, ProviderName = ProviderNameValues.Coolify, CredentialId = Guid.NewGuid(),
                        ProviderProjectId = "app-api", CreatedAt = DateTimeOffset.UtcNow, CoolifyEnvironmentUuid = "env-1",
                        ConfigJson = """{"role":"server","detectionUnitPath":"api"}"""
                    }
                ]
            });
            await db.SaveChangesAsync();
        }

        var deploy = await client.PostAsJsonAsync($"/api/projects/{projectId}/deployments", new { branch = "main" });
        Assert.Equal(HttpStatusCode.Accepted, deploy.StatusCode);

        Guid productionId;
        using (var check = _app.Services.CreateScope())
        {
            var store = check.ServiceProvider.GetRequiredService<DeployAIDbContext>();
            var production = Assert.Single(await store.Environments.AsNoTracking().Where(e => e.ProjectId == projectId).ToListAsync());
            productionId = production.Id;
            var deployment = await store.Deployments.AsNoTracking().SingleAsync(d => d.ProjectId == projectId);
            Assert.Equal(productionId, deployment.EnvironmentId);
        }

        using var detail = JsonDocument.Parse(await client.GetStringAsync($"/api/projects/{projectId}"));
        var environment = Assert.Single(detail.RootElement.GetProperty("environments").EnumerateArray());
        Assert.Equal(productionId, environment.GetProperty("id").GetGuid());
        Assert.Equal("production", environment.GetProperty("name").GetString());
        Assert.Equal("production", environment.GetProperty("kind").GetString());
        Assert.Equal("production", environment.GetProperty("coolifyEnvironmentName").GetString());
        Assert.Equal("env-1", environment.GetProperty("coolifyEnvironmentUuid").GetString());
        Assert.Equal(JsonValueKind.Null, environment.GetProperty("pullRequestNumber").ValueKind);
    }

    [Fact]
    public async Task TheDetail_LeavesOutARemovedEnvironment()
    {
        var (client, userId) = await SeedUserAsync();
        var projectId = Guid.NewGuid();
        using (var scope = _app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
            db.Projects.Add(new Project
            {
                Id = projectId, UserId = userId, Name = "App", GitHubRepoFullName = "acme/app", DefaultBranch = "main",
                CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
            });
            db.Environments.Add(new DeployEnvironment
            {
                Id = Guid.NewGuid(), ProjectId = projectId, Name = "production", Kind = "production", State = "active",
                CoolifyEnvironmentName = "production", CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
            });
            db.Environments.Add(new DeployEnvironment
            {
                Id = Guid.NewGuid(), ProjectId = projectId, Name = "pr-7", Kind = "preview", State = "gone", PullRequestNumber = 7,
                CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow, RemovedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }

        using var detail = JsonDocument.Parse(await client.GetStringAsync($"/api/projects/{projectId}"));
        var environment = Assert.Single(detail.RootElement.GetProperty("environments").EnumerateArray());
        Assert.Equal("production", environment.GetProperty("name").GetString());
    }

    private async Task<(HttpClient Client, Guid UserId)> SeedUserAsync()
    {
        var userId = Guid.NewGuid();
        string accessToken;
        using (var scope = _app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
            db.Users.Add(new User
            {
                Id = userId,
                GitHubId = Random.Shared.NextInt64(1, long.MaxValue),
                GitHubLogin = $"user-{userId:N}",
                GitHubTokenEncrypted = scope.ServiceProvider.GetRequiredService<IEncryptionService>().Encrypt("gh-token"),
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
            accessToken = scope.ServiceProvider.GetRequiredService<IJwtTokenService>()
                .CreateTokenPair(userId, $"user-{userId:N}").AccessToken;
        }

        var client = _app.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return (client, userId);
    }

    private sealed class NothingDeclared : IDetectionService
    {
        public Task<ProjectDetection> DetectAsync(Project project, string gitRef, CancellationToken ct)
        {
            var result = new DetectionResult(gitRef, 14, [], [], [], [], [], false, []);
            return Task.FromResult(new ProjectDetection(null, result, null, result));
        }

        public Task<TargetDetection> DetectForTargetAsync(Project project, DeployTarget target, string gitRef, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<ProjectDetection> DetectRepositoryAsync(string githubToken, string owner, string repo, string gitRef, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}
