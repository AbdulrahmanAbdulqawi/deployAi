using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using DeployAI.Api.Services.Detection;
using DeployAI.Core.Deployments;
using DeployAI.Core.Detection;
using DeployAI.Core.Providers;
using DeployAI.Core.Security;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.Auth;
using DeployAI.Infrastructure.GitHub;
using DeployAI.Providers.Coolify;
using Hangfire;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;

namespace DeployAI.Tests.Integration;

/// <summary>
/// Owner decision D-I (plan item 4.33) through the real controller and orchestrator: the "Deploy anyway"
/// the user chooses over a blocked deploy travels on <c>POST /api/projects/{id}/deployments</c> and is
/// kept on the deployment, which is what the job runner reads to build past a certain-failure finding
/// and to say in the log that the user chose to.
/// </summary>
public sealed class DeployAnywayEndpointTests : IClassFixture<DeployAIWebApplicationFactory>
{
    private readonly DeployAIWebApplicationFactory _factory;

    public DeployAnywayEndpointTests(DeployAIWebApplicationFactory factory) => _factory = factory;

    [Fact]
    public async Task DeployAnyway_IsKeptOnTheDeploymentItStarts()
    {
        using var app = Host();
        var (client, userId) = await SeedUserAsync(app);
        var projectId = await SeedProjectAsync(app, userId);

        var response = await client.PostAsJsonAsync($"/api/projects/{projectId}/deployments", new { branch = "main", deployAnyway = true });

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.True((await DeploymentAsync(app, projectId)).PreflightOverride);
    }

    [Fact]
    public async Task ADeployWithoutIt_IsNotOverridden()
    {
        using var app = Host();
        var (client, userId) = await SeedUserAsync(app);
        var projectId = await SeedProjectAsync(app, userId);

        var response = await client.PostAsJsonAsync($"/api/projects/{projectId}/deployments", new { branch = "main" });

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.False((await DeploymentAsync(app, projectId)).PreflightOverride);
    }

    private static async Task<Deployment> DeploymentAsync(WebApplicationFactory<Program> app, Guid projectId)
    {
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
        return await db.Deployments.AsNoTracking().SingleAsync(d => d.ProjectId == projectId);
    }

    private WebApplicationFactory<Program> Host()
    {
        var readiness = new Mock<IDeploymentReadinessService>();
        readiness
            .Setup(r => r.ScanProjectAsync(It.IsAny<Guid>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeploymentReadinessResult(true, "abc123", false, [], []));
        var providers = new Mock<IProviderFactory>();
        providers.Setup(p => p.GetProvider(It.IsAny<string>())).Returns(new Mock<IDeploymentProvider>().Object);

        return _factory.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.RemoveAll<IDetectionService>();
            services.AddScoped<IDetectionService, EmptyDetection>();
            services.RemoveAll<IDeploymentReadinessService>();
            services.AddSingleton(readiness.Object);
            services.RemoveAll<IGitHubService>();
            services.AddSingleton(new Mock<IGitHubService>().Object);
            services.RemoveAll<IProviderFactory>();
            services.AddSingleton(providers.Object);
            // Record the job rather than run it: this test is about what the trigger stores.
            services.RemoveAll<IBackgroundJobClient>();
            services.AddSingleton(new Mock<IBackgroundJobClient>().Object);
        }));
    }

    private static async Task<Guid> SeedProjectAsync(WebApplicationFactory<Program> app, Guid userId)
    {
        var projectId = Guid.NewGuid();
        var credentialId = Guid.NewGuid();
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
        var encryption = scope.ServiceProvider.GetRequiredService<IEncryptionService>();
        db.ProviderCredentials.Add(new ProviderCredential
        {
            Id = credentialId, UserId = userId, ProviderName = ProviderNameValues.Coolify, IsValid = true,
            TokenEncrypted = encryption.Encrypt(CoolifyCredentialStorage.Serialize("https://coolify.example.com", "coolify-token"))
        });
        db.Projects.Add(new Project
        {
            Id = projectId, UserId = userId, Name = "Shop", GitHubRepoFullName = "acme/shop", DefaultBranch = "main",
            CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
        });
        db.DeployTargets.Add(new DeployTarget
        {
            Id = Guid.NewGuid(), ProjectId = projectId, ProviderName = ProviderNameValues.Coolify, CredentialId = credentialId,
            ProviderProjectId = "app-api", CreatedAt = DateTimeOffset.UtcNow,
            ConfigJson = """{"role":"server","framework":"node","rootDirectory":"api"}"""
        });
        await db.SaveChangesAsync();
        return projectId;
    }

    private static async Task<(HttpClient Client, Guid UserId)> SeedUserAsync(WebApplicationFactory<Program> app)
    {
        var userId = Guid.NewGuid();
        string accessToken;
        using (var scope = app.Services.CreateScope())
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

        var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return (client, userId);
    }

    /// <summary>A repository read in full that declares nothing beyond the targets already recorded.</summary>
    private sealed class EmptyDetection : IDetectionService
    {
        public Task<ProjectDetection> DetectAsync(Project project, string gitRef, CancellationToken ct)
        {
            var result = new DetectionResult(gitRef, 14, [], [], [], [], [], false, [], Processes: []);
            return Task.FromResult(new ProjectDetection(null, result, null, result));
        }

        public Task<TargetDetection> DetectForTargetAsync(Project project, DeployTarget target, string gitRef, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<ProjectDetection> DetectRepositoryAsync(string githubToken, string owner, string repo, string gitRef, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}
