using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using DeployAI.Api.Services.AppModel;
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
    private const string CoolifyApi = "https://coolify.example.com/api/v1";

    private readonly WebApplicationFactory<Program> _app;

    public AppModelSyncWiringTests(DeployAIWebApplicationFactory factory)
    {
        var readiness = new Mock<IDeploymentReadinessService>();
        readiness
            .Setup(r => r.ScanProjectAsync(It.IsAny<Guid>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeploymentReadinessResult(true, "abc123", false, [], []));
        var gitHub = new Mock<IGitHubService>();
        // Deploying the default branch with nothing live leaves the branch comparison (plan 5.2) nothing to
        // say, so the app-model note stays the deploy log's first line.
        gitHub.Setup(g => g.GetRepositoryAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, string owner, string repo, CancellationToken _) => new GitHubRepo($"{owner}/{repo}", "main", false));

        _app =factory.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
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

    /// <summary>
    /// Plan item 3.16 end to end: a trigger of a project whose repository declares a worker the user has
    /// confirmed reads the server from a (faked) Coolify, creates a domainless copy of it running the
    /// worker's command, and deploys that copy in the same run as a target of its own.
    /// </summary>
    [Fact]
    public async Task DeployingAConfirmedDeclaredWorker_CreatesItsCoolifyAppAndTarget_AndDeploysItInTheSameRun()
    {
        var coolify = new MockHttpMessageHandler();
        var posted = new List<string>();
        var unexpected = new List<string>();
        coolify.When(HttpMethod.Get, $"{CoolifyApi}/applications/app-api").Respond("application/json", """
            { "uuid": "app-api", "name": "shop-api", "fqdn": "https://api.shop.example.com",
              "git_repository": "acme/shop", "git_branch": "main", "build_pack": "nixpacks", "base_directory": "/api",
              "ports_exposes": "3000", "start_command": "node server.js", "environment_id": 7, "source_id": 0,
              "destination": { "id": 1, "uuid": "dest-1", "server": { "id": 0, "uuid": "srv-1" } } }
            """);
        coolify.When(HttpMethod.Get, $"{CoolifyApi}/projects").Respond("application/json", """[{ "uuid": "proj-1", "name": "Shop" }]""");
        coolify.When(HttpMethod.Get, $"{CoolifyApi}/projects/proj-1/environments")
            .Respond("application/json", """[{ "id": 7, "uuid": "env-1", "name": "production" }]""");
        coolify.When(HttpMethod.Get, $"{CoolifyApi}/applications").Respond("application/json", "[]");
        coolify.When(HttpMethod.Get, $"{CoolifyApi}/applications/app-worker")
            .Respond("application/json", """{ "uuid": "app-worker", "name": "shop-api-worker", "git_branch": "main" }""");
        coolify.When(HttpMethod.Post, $"{CoolifyApi}/applications/public").Respond(async request =>
        {
            posted.Add(await request.Content!.ReadAsStringAsync());
            return new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent("""{ "uuid": "app-worker" }""") };
        });
        coolify.Fallback.Respond(request =>
        {
            unexpected.Add($"{request.Method} {request.RequestUri}");
            return new HttpResponseMessage(HttpStatusCode.NotImplemented);
        });
        var providers = new Mock<IProviderFactory>();
        providers.Setup(p => p.GetProvider(ProviderNameValues.Coolify)).Returns(new CoolifyProvider(coolify.ToHttpClient()));
        var app = _app.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.RemoveAll<IProviderFactory>();
            services.AddSingleton(providers.Object);
        }));

        var (client, userId) = await SeedUserAsync(app);
        var projectId = Guid.NewGuid();
        var credentialId = Guid.NewGuid();
        var serverId = Guid.NewGuid();
        using (var scope = app.Services.CreateScope())
        {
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
                CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
                DeployTargets =
                [
                    new DeployTarget
                    {
                        Id = serverId, ProjectId = projectId, ProviderName = ProviderNameValues.Coolify, CredentialId = credentialId,
                        ProviderProjectId = "app-api", CreatedAt = DateTimeOffset.UtcNow,
                        CoolifyProjectUuid = "proj-1", CoolifyEnvironmentUuid = "env-1", CoolifyServerUuid = "srv-1", CoolifyDestinationUuid = "dest-1",
                        ConfigJson = """{"role":"server","framework":"node","rootDirectory":"api","detectionUnitPath":"api","customDomain":"api.shop.example.com"}"""
                    }
                ]
            });
            // The worker the Procfile declares, already confirmed by the user in Settings.
            db.Services.Add(new Service
            {
                Id = Guid.NewGuid(), ProjectId = projectId, Name = "worker", Kind = ServiceKindValues.Worker, UnitPath = "api",
                Origin = Service.Origins.Declared, ProcessName = "worker", StartCommand = "node worker.js",
                ConfirmedAt = DateTimeOffset.UtcNow, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }

        var response = await client.PostAsJsonAsync($"/api/projects/{projectId}/deployments", new { branch = "main" });

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var body = System.Text.Json.JsonDocument.Parse(Assert.Single(posted)).RootElement;
        Assert.Equal("node worker.js", body.GetProperty("start_command").GetString());
        Assert.False(body.TryGetProperty("domains", out _));

        using var check = app.Services.CreateScope();
        var store = check.ServiceProvider.GetRequiredService<DeployAIDbContext>();
        var targets = await store.DeployTargets.AsNoTracking().Where(t => t.ProjectId == projectId).ToListAsync();
        var worker = Assert.Single(targets, t => DeployTargetConfig.Parse(t.ConfigJson).Role == DeploymentPartRoles.Worker);
        Assert.Equal("app-worker", worker.ProviderProjectId);
        Assert.Equal(credentialId, worker.CredentialId);
        Assert.Equal("proj-1", worker.CoolifyProjectUuid);
        Assert.Null(DeployTargetConfig.Parse(worker.ConfigJson).CustomDomain);

        var deployment = await store.Deployments.AsNoTracking().Include(d => d.Targets).SingleAsync(d => d.ProjectId == projectId);
        Assert.Contains(deployment.Targets, t => t.DeployTargetId == worker.Id);
        Assert.Contains(deployment.Targets, t => t.DeployTargetId == serverId);
        var runIds = deployment.Targets.Select(t => t.Id).ToList();
        var logs = await store.DeploymentLogs.AsNoTracking().Where(l => runIds.Contains(l.DeploymentTargetId)).ToListAsync();
        Assert.Contains(logs, l => l.Line.StartsWith("Created 'worker' as a worker service", StringComparison.Ordinal));
    }

    /// <summary>
    /// Plan item 3.43 through the real container and DbContext: the volume the repository declares for the
    /// server is stored as a confirmed row bound to the server's service (D-A), and a second sync adds no other.
    /// </summary>
    [Fact]
    public async Task SyncingTheAppModel_PersistsADeclaredVolume_BoundToTheServer()
    {
        var (client, userId) = await SeedUserAsync();
        var projectId = Guid.NewGuid();
        using (var scope = _app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
            db.Projects.Add(new Project
            {
                Id = projectId, UserId = userId, Name = "Uploads app", GitHubRepoFullName = "acme/uploads", DefaultBranch = "main",
                CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
                DeployTargets = [Target(projectId, """{"role":"server","detectionUnitPath":"api"}""")]
            });
            await db.SaveChangesAsync();
        }

        for (var run = 0; run < 2; run++)
        {
            using var scope = _app.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
            var project = await db.Projects.SingleAsync(p => p.Id == projectId);
            await scope.ServiceProvider.GetRequiredService<IAppModelService>().EnsureAsync(project, "abc123", CancellationToken.None);
        }

        using var check = _app.Services.CreateScope();
        var store = check.ServiceProvider.GetRequiredService<DeployAIDbContext>();
        var api = await store.Services.AsNoTracking().SingleAsync(s => s.ProjectId == projectId && s.Name == "api");
        var volume = Assert.Single(await store.Volumes.AsNoTracking().Where(v => v.ProjectId == projectId).ToListAsync());
        Assert.Equal(((Guid?)api.Id, "uploads", "/app/uploads", VolumeOriginValues.Declared, "docker-compose.yml"),
            (volume.ServiceId, volume.Name, volume.MountPath, volume.Origin, volume.DeclaredIn));
        Assert.NotNull(volume.ConfirmedAt);

        // D-A: what Settings lists after the sync is a volume the next deploy creates, with no confirmation.
        using var listed = System.Text.Json.JsonDocument.Parse(await client.GetStringAsync($"/api/projects/{projectId}/volumes"));
        var row = Assert.Single(listed.RootElement.GetProperty("volumes").EnumerateArray());
        Assert.True(row.GetProperty("confirmed").GetBoolean());
        Assert.Equal(VolumeWarnings.ZeroDowntime, listed.RootElement.GetProperty("warning").GetString());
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

    private Task<(HttpClient Client, Guid UserId)> SeedUserAsync() => SeedUserAsync(_app);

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
                ],
                Volumes:
                [
                    new DeclaredVolume("api", "api", "uploads", "/app/uploads", "docker-compose.yml",
                        [new Evidence("docker-compose.yml", "uploads:/app/uploads", "compose", EvidenceTiers.ExplicitConfig)])
                ]);
            return Task.FromResult(new ProjectDetection(null, result, null, result));
        }

        public Task<TargetDetection> DetectForTargetAsync(Project project, DeployTarget target, string gitRef, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<ProjectDetection> DetectRepositoryAsync(string githubToken, string owner, string repo, string gitRef, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}
