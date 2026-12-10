using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using DeployAI.Api.Services.Detection;
using DeployAI.Core.AppSpec;
using DeployAI.Core.Deployments;
using DeployAI.Core.Detection;
using DeployAI.Core.Providers;
using DeployAI.Core.Security;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.Auth;
using DeployAI.Infrastructure.GitHub;
using DeployAI.Providers.Coolify;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;
using RichardSzalay.MockHttp;

namespace DeployAI.Tests.Integration;

/// <summary>
/// Plan item 3.23 through the real controllers, orchestrator, consent store and Coolify provider: a
/// Procfile worker removed from the repository is proposed for removal on a deploy and nothing is
/// deleted; once the user approves it under <c>/api/projects/{id}/removals</c>, the next deploy sends
/// exactly one DELETE for its application, keeping its volumes, and the removal reads as applied. Only
/// the repository reads and Coolify's HTTP API are faked.
/// </summary>
public sealed class AppReconcileRemovalWiringTests : IClassFixture<DeployAIWebApplicationFactory>
{
    private const string CoolifyApi = "https://coolify.example.com/api/v1";

    private readonly DeployAIWebApplicationFactory _factory;

    public AppReconcileRemovalWiringTests(DeployAIWebApplicationFactory factory) => _factory = factory;

    [Fact]
    public async Task AnApprovedRemovalOfAWorkerTheRepositoryNoLongerDeclares_IsDeletedOnTheNextDeploy_AndReadsApplied()
    {
        var coolify = new MockHttpMessageHandler();
        var deletes = new List<Uri>();
        coolify.When(HttpMethod.Get, $"{CoolifyApi}/applications/app-api").Respond("application/json", """
            { "uuid": "app-api", "name": "shop-api", "fqdn": "https://api.shop.example.com",
              "git_repository": "acme/shop", "git_branch": "main", "build_pack": "nixpacks", "base_directory": "/api",
              "ports_exposes": "3000", "start_command": "node server.js", "environment_id": 7, "source_id": 0,
              "destination": { "id": 1, "uuid": "dest-1", "server": { "id": 0, "uuid": "srv-1" } } }
            """);
        coolify.When(HttpMethod.Get, $"{CoolifyApi}/applications/app-worker").Respond("application/json", """
            { "uuid": "app-worker", "name": "shop-api-worker", "fqdn": null,
              "git_repository": "acme/shop", "git_branch": "main", "build_pack": "nixpacks", "base_directory": "/api",
              "ports_exposes": "3000", "start_command": "node worker.js", "environment_id": 7, "source_id": 0,
              "destination": { "id": 1, "uuid": "dest-1", "server": { "id": 0, "uuid": "srv-1" } } }
            """);
        coolify.When(HttpMethod.Get, $"{CoolifyApi}/projects").Respond("application/json", """[{ "uuid": "proj-1", "name": "Shop" }]""");
        coolify.When(HttpMethod.Get, $"{CoolifyApi}/projects/proj-1/environments")
            .Respond("application/json", """[{ "id": 7, "uuid": "env-1", "name": "production" }]""");
        coolify.When(HttpMethod.Delete, $"{CoolifyApi}/applications/*").Respond(request =>
        {
            deletes.Add(request.RequestUri!);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{ "message": "Application deletion request queued." }""") };
        });
        coolify.Fallback.Respond(_ => new HttpResponseMessage(HttpStatusCode.NotImplemented));
        var providers = new Mock<IProviderFactory>();
        providers.Setup(p => p.GetProvider(ProviderNameValues.Coolify)).Returns(new CoolifyProvider(coolify.ToHttpClient()));
        var readiness = new Mock<IDeploymentReadinessService>();
        readiness
            .Setup(r => r.ScanProjectAsync(It.IsAny<Guid>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeploymentReadinessResult(true, "abc123", false, [], []));

        using var app = _factory.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.RemoveAll<IDetectionService>();
            services.AddScoped<IDetectionService, NoWorkerDetection>();
            services.RemoveAll<IDeploymentReadinessService>();
            services.AddSingleton(readiness.Object);
            services.RemoveAll<IGitHubService>();
            services.AddSingleton(new Mock<IGitHubService>().Object);
            services.RemoveAll<IProviderFactory>();
            services.AddSingleton(providers.Object);
        }));

        var (client, userId) = await SeedUserAsync(app);
        var projectId = Guid.NewGuid();
        var serverId = Guid.NewGuid();
        var workerTargetId = Guid.NewGuid();
        var workerServiceId = Guid.NewGuid();
        using (var scope = app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
            var encryption = scope.ServiceProvider.GetRequiredService<IEncryptionService>();
            var credentialId = Guid.NewGuid();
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
            // The worker an earlier Procfile declared, confirmed, and given its own application by 3.16.
            db.Services.Add(new Service
            {
                Id = workerServiceId, ProjectId = projectId, Name = "worker", Kind = ServiceKindValues.Worker, UnitPath = "api",
                Origin = Service.Origins.Declared, ProcessName = "worker", StartCommand = "node worker.js",
                ConfirmedAt = DateTimeOffset.UtcNow, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
            });
            db.DeployTargets.AddRange(
                new DeployTarget
                {
                    Id = serverId, ProjectId = projectId, ProviderName = ProviderNameValues.Coolify, CredentialId = credentialId,
                    ProviderProjectId = "app-api", CreatedAt = DateTimeOffset.UtcNow,
                    CoolifyProjectUuid = "proj-1", CoolifyEnvironmentUuid = "env-1", CoolifyServerUuid = "srv-1", CoolifyDestinationUuid = "dest-1",
                    ConfigJson = """{"role":"server","framework":"node","rootDirectory":"api","detectionUnitPath":"api","customDomain":"api.shop.example.com"}"""
                },
                new DeployTarget
                {
                    Id = workerTargetId, ProjectId = projectId, ProviderName = ProviderNameValues.Coolify, CredentialId = credentialId,
                    ProviderProjectId = "app-worker", ServiceId = workerServiceId, CreatedAt = DateTimeOffset.UtcNow.AddSeconds(1),
                    CoolifyProjectUuid = "proj-1", CoolifyEnvironmentUuid = "env-1", CoolifyServerUuid = "srv-1", CoolifyDestinationUuid = "dest-1",
                    ConfigJson = """{"role":"worker","rootDirectory":"api","startCommand":"node worker.js"}"""
                });
            await db.SaveChangesAsync();
        }

        // First deploy: the worker is proposed for removal, and nothing is deleted without consent.
        var first = await client.PostAsJsonAsync($"/api/projects/{projectId}/deployments", new { branch = "main" });
        Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
        Assert.Empty(deletes);

        var removalId = await SingleRemovalAsync(client, projectId, "proposed");
        var approved = await client.PostAsync($"/api/projects/{projectId}/removals/{removalId}/approve", null);
        Assert.Equal(HttpStatusCode.OK, approved.StatusCode);
        Assert.Empty(deletes);

        // Second deploy: the approved removal is carried to Coolify, once, keeping the worker's volumes.
        var second = await client.PostAsJsonAsync($"/api/projects/{projectId}/deployments", new { branch = "main" });
        Assert.Equal(HttpStatusCode.Accepted, second.StatusCode);

        var delete = Assert.Single(deletes);
        Assert.Equal("/api/v1/applications/app-worker", delete.AbsolutePath);
        Assert.Contains("delete_volumes=false", delete.Query, StringComparison.Ordinal);
        Assert.Equal(removalId, await SingleRemovalAsync(client, projectId, "applied"));

        using var check = app.Services.CreateScope();
        var store = check.ServiceProvider.GetRequiredService<DeployAIDbContext>();
        var targets = await store.DeployTargets.AsNoTracking().Where(t => t.ProjectId == projectId).ToListAsync();
        Assert.DoesNotContain(targets, t => t.Id == workerTargetId);
        Assert.Contains(targets, t => t.Id == serverId);
        Assert.False(await store.Services.AnyAsync(s => s.Id == workerServiceId));

        // A third deploy finds nothing left to remove and sends nothing.
        var third = await client.PostAsJsonAsync($"/api/projects/{projectId}/deployments", new { branch = "main" });
        Assert.Equal(HttpStatusCode.Accepted, third.StatusCode);
        Assert.Single(deletes);
    }

    private static async Task<string> SingleRemovalAsync(HttpClient client, Guid projectId, string status)
    {
        var listed = await client.GetAsync($"/api/projects/{projectId}/removals");
        Assert.Equal(HttpStatusCode.OK, listed.StatusCode);
        using var body = JsonDocument.Parse(await listed.Content.ReadAsStringAsync());
        var removal = Assert.Single(body.RootElement.GetProperty("removals").EnumerateArray());
        Assert.Equal("application", removal.GetProperty("kind").GetString());
        Assert.Equal("app-worker", removal.GetProperty("subject").GetString());
        Assert.Equal(status, removal.GetProperty("status").GetString());
        return removal.GetProperty("id").GetString()!;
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

    /// <summary>A repository read in full whose Procfile no longer declares the worker.</summary>
    private sealed class NoWorkerDetection : IDetectionService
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
