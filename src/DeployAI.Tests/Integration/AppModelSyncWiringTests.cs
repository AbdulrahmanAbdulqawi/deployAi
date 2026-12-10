using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using DeployAI.Api.Services.Detection;
using DeployAI.Core.AppSpec;
using DeployAI.Core.Deployments;
using DeployAI.Core.Detection;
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
/// Plan item 3.5 through the real controllers, orchestrator and database: a deploy of a project made
/// before the app model existed leaves it with a production environment and a service per deployable
/// target, and creating a project builds them straight away. Only the repository reads are faked.
/// </summary>
/// <remarks>
/// The sync is wiring: the unit tests prove what it writes, these prove anything calls it. A sync run
/// only at project creation would leave every existing project without services forever.
/// </remarks>
public sealed class AppModelSyncWiringTests : IClassFixture<DeployAIWebApplicationFactory>
{
    private readonly WebApplicationFactory<Program> _app;

    public AppModelSyncWiringTests(DeployAIWebApplicationFactory factory)
    {
        var readiness = new Mock<IDeploymentReadinessService>();
        readiness
            .Setup(r => r.ScanProjectAsync(It.IsAny<Guid>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeploymentReadinessResult(true, "abc123", false, [], []));
        var gitHub = new Mock<IGitHubService>();

        _app = factory.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.RemoveAll<IDetectionService>();
            services.AddScoped<IDetectionService, WorkerDeclaringDetection>();
            services.RemoveAll<IDeploymentReadinessService>();
            services.AddSingleton(readiness.Object);
            services.RemoveAll<IGitHubService>();
            services.AddSingleton(gitHub.Object);
        }));
    }

    [Fact]
    public async Task DeployingALegacyProject_BuildsItsEnvironmentAndServices_AndLogsTheNotes()
    {
        var (client, userId) = await SeedUserAsync();
        var projectId = Guid.NewGuid();
        using (var scope = _app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
            db.Projects.Add(new Project
            {
                Id = projectId,
                UserId = userId,
                Name = "Legacy app",
                GitHubRepoFullName = "acme/legacy",
                DefaultBranch = "main",
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
                DeployTargets =
                [
                    Target(projectId, """{"role":"website","detectionUnitPath":"client","coolifyBuildPack":"static"}"""),
                    Target(projectId, """{"role":"server","detectionUnitPath":"api"}"""),
                    Target(projectId, """{"role":"database","databaseEngine":"postgres"}""")
                ]
            });
            await db.SaveChangesAsync();
        }

        var response = await client.PostAsJsonAsync($"/api/projects/{projectId}/deployments", new { branch = "main" });

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        using var check = _app.Services.CreateScope();
        var store = check.ServiceProvider.GetRequiredService<DeployAIDbContext>();
        var environment = Assert.Single(await store.Environments.AsNoTracking().Where(e => e.ProjectId == projectId).ToListAsync());
        var services = await store.Services.AsNoTracking().Where(s => s.ProjectId == projectId).ToListAsync();
        Assert.Equal(new[] { "api", "web", "worker" }, services.Select(s => s.Name).Order().ToArray());
        Assert.Equal(ServiceKindValues.Static, services.Single(s => s.Name == "web").Kind);

        var targets = await store.DeployTargets.AsNoTracking().Where(t => t.ProjectId == projectId).ToListAsync();
        Assert.All(targets, t => Assert.Equal(environment.Id, t.EnvironmentId));
        Assert.Equal(2, targets.Count(t => t.ServiceId is not null));

        var deployment = await store.Deployments.AsNoTracking().Include(d => d.Targets)
            .SingleAsync(d => d.ProjectId == projectId);
        var logs = await store.DeploymentLogs.AsNoTracking()
            .Where(l => deployment.Targets.Select(t => t.Id).Contains(l.DeploymentTargetId))
            .ToListAsync();
        var note = Assert.Single(logs, l => l.Line.Contains("declares a worker 'worker'"));
        Assert.Equal(0, note.Sequence);
    }

    [Fact]
    public async Task CreatingAProject_BuildsItsEnvironmentAndServices()
    {
        var (client, userId) = await SeedUserAsync();
        var credentialId = Guid.NewGuid();
        using (var scope = _app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
            db.ProviderCredentials.Add(new ProviderCredential
            {
                Id = credentialId, UserId = userId, ProviderName = "coolify", TokenEncrypted = [1], IsValid = true
            });
            await db.SaveChangesAsync();
        }

        var response = await client.PostAsJsonAsync("/api/projects", new
        {
            name = "New app",
            gitHubRepoFullName = $"acme/new-{Guid.NewGuid():N}",
            defaultBranch = "main",
            targets = new[]
            {
                new { providerName = "coolify", credentialId, providerProjectId = "app-1", config = """{"role":"website","detectionUnitPath":"client"}""" }
            }
        });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        using var check = _app.Services.CreateScope();
        var store = check.ServiceProvider.GetRequiredService<DeployAIDbContext>();
        var project = await store.Projects.AsNoTracking().Include(p => p.DeployTargets)
            .SingleAsync(p => p.UserId == userId);
        Assert.Single(await store.Environments.AsNoTracking().Where(e => e.ProjectId == project.Id).ToListAsync());
        var target = Assert.Single(project.DeployTargets);
        Assert.NotNull(target.EnvironmentId);
        Assert.NotNull(target.ServiceId);
    }

    private static DeployTarget Target(Guid projectId, string config) => new()
    {
        Id = Guid.NewGuid(),
        ProjectId = projectId,
        ProviderName = "coolify",
        CredentialId = Guid.NewGuid(),
        ProviderProjectId = $"app-{Guid.NewGuid():N}",
        ConfigJson = config,
        CreatedAt = DateTimeOffset.UtcNow
    };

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

    /// <summary>A repository whose Procfile declares a worker beside the server in <c>api</c>.</summary>
    private sealed class WorkerDeclaringDetection : IDetectionService
    {
        public Task<ProjectDetection> DetectAsync(Project project, string gitRef, CancellationToken ct)
        {
            var result = new DetectionResult(
                gitRef, 14, [], [], [], [], [], false, [],
                Processes:
                [
                    new DeclaredProcess("api", "worker", UnitRole.Worker, "node worker.js",
                        [new Evidence("api/Procfile", "worker: node worker.js", "procfile", EvidenceTiers.ExplicitConfig)],
                        DetectedValue<string>.NotApplicable("a worker runs continuously"))
                ]);
            return Task.FromResult(new ProjectDetection(null, result, null, result));
        }

        public Task<TargetDetection> DetectForTargetAsync(Project project, DeployTarget target, string gitRef, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<ProjectDetection> DetectRepositoryAsync(string githubToken, string owner, string repo, string gitRef, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}
