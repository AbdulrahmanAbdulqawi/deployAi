using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using DeployAI.Api.Services.Checks;
using DeployAI.Api.Services.Detection;
using DeployAI.Core.Domains;
using DeployAI.Core.Deployments;
using DeployAI.Core.Detection;
using DeployAI.Core.Providers;
using DeployAI.Core.Security;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.Auth;
using DeployAI.Infrastructure.GitHub;
using DeployAI.Infrastructure.Options;
using DeployAI.Providers.Coolify;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Moq;
using RichardSzalay.MockHttp;

namespace DeployAI.Tests.Integration;

/// <summary>
/// Owner decision D-G (plan 4.10) through the real controllers: a target the settings save leaves out
/// is removed from every later deploy, but its runs stay in the project's history and say the target
/// is gone. Before, the save deleted the target and the cascade took its runs and logs, so the
/// Activity list lost every update that had ever deployed it.
/// </summary>
public sealed class TargetRemovalKeepsHistoryTests : IClassFixture<DeployAIWebApplicationFactory>
{
    private const string CoolifyApi = "https://coolify.example.com/api/v1";

    private readonly DeployAIWebApplicationFactory _factory;

    public TargetRemovalKeepsHistoryTests(DeployAIWebApplicationFactory factory) => _factory = factory;

    [Fact]
    public async Task ATargetRemovedInSettings_KeepsItsRunsInHistory_AndIsNeverDeployedAgain()
    {
        using var app = Host();
        var (client, userId) = await SeedUserAsync(app);
        var seeded = await SeedProjectAsync(app, userId);

        // The settings page sends the targets it keeps; the website is left out.
        var saved = await client.PutAsJsonAsync($"/api/projects/{seeded.ProjectId}", new
        {
            targets = new[]
            {
                new
                {
                    id = seeded.ServerId,
                    providerName = ProviderNameValues.Coolify,
                    credentialId = seeded.CredentialId,
                    providerProjectId = "app-api",
                    config = """{"role":"server"}"""
                }
            }
        });
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        using (var body = JsonDocument.Parse(await saved.Content.ReadAsStringAsync()))
        {
            var target = Assert.Single(body.RootElement.GetProperty("targets").EnumerateArray());
            Assert.Equal(seeded.ServerId, target.GetProperty("id").GetGuid());
        }

        // History: both earlier updates still list the website's run, marked removed.
        var history = await client.GetAsync($"/api/projects/{seeded.ProjectId}/deployments");
        Assert.Equal(HttpStatusCode.OK, history.StatusCode);
        using (var body = JsonDocument.Parse(await history.Content.ReadAsStringAsync()))
        {
            var deployments = body.RootElement.GetProperty("deployments").EnumerateArray().ToList();
            Assert.Equal(2, deployments.Count);
            foreach (var deployment in deployments)
            {
                var targets = deployment.GetProperty("targets").EnumerateArray().ToList();
                Assert.Equal(2, targets.Count);
                var website = Assert.Single(targets, t => t.GetProperty("role").GetString() == DeploymentPartRoles.Website);
                Assert.True(website.GetProperty("removed").GetBoolean());
                var server = Assert.Single(targets, t => t.GetProperty("role").GetString() == DeploymentPartRoles.Server);
                Assert.False(server.GetProperty("removed").GetBoolean());
            }
        }

        // One update's detail and its logs still carry the removed target's run.
        var detail = await client.GetAsync($"/api/deployments/{seeded.FirstDeploymentId}");
        Assert.Equal(HttpStatusCode.OK, detail.StatusCode);
        using (var body = JsonDocument.Parse(await detail.Content.ReadAsStringAsync()))
        {
            var website = Assert.Single(body.RootElement.GetProperty("targets").EnumerateArray(),
                t => t.GetProperty("deployTargetId").GetGuid() == seeded.WebsiteId);
            Assert.True(website.GetProperty("removed").GetBoolean());
        }

        var logs = await client.GetAsync($"/api/deployments/{seeded.FirstDeploymentId}/logs");
        Assert.Equal(HttpStatusCode.OK, logs.StatusCode);
        using (var body = JsonDocument.Parse(await logs.Content.ReadAsStringAsync()))
        {
            var line = Assert.Single(body.RootElement.GetProperty("logs").EnumerateArray(),
                l => l.GetProperty("line").GetString()!.Contains("website built", StringComparison.Ordinal));
            // Which run wrote it: two services on one Coolify share the provider name.
            Assert.NotEqual(Guid.Empty, line.GetProperty("targetId").GetGuid());
        }

        // The project list no longer shows the removed target's provider.
        var listed = await client.GetAsync("/api/projects");
        using (var body = JsonDocument.Parse(await listed.Content.ReadAsStringAsync()))
        {
            var project = Assert.Single(body.RootElement.GetProperty("projects").EnumerateArray(),
                p => p.GetProperty("id").GetGuid() == seeded.ProjectId);
            var provider = Assert.Single(project.GetProperty("targets").EnumerateArray());
            Assert.Equal(ProviderNameValues.Coolify, provider.GetProperty("providerName").GetString());
        }

        // A later deploy runs the server alone.
        var triggered = await client.PostAsJsonAsync($"/api/projects/{seeded.ProjectId}/deployments", new { branch = "main" });
        Assert.Equal(HttpStatusCode.Accepted, triggered.StatusCode);
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
        var newest = await db.Deployments.AsNoTracking()
            .Where(d => d.ProjectId == seeded.ProjectId && d.Id != seeded.FirstDeploymentId && d.Id != seeded.SecondDeploymentId)
            .SingleAsync();
        var runs = await db.DeploymentTargets.IgnoreQueryFilters().AsNoTracking().Where(t => t.DeploymentId == newest.Id).ToListAsync();
        var run = Assert.Single(runs);
        Assert.Equal(seeded.ServerId, run.DeployTargetId);
    }

    [Fact]
    public async Task DeletingAProject_WithARemovedTarget_RemovesEverything()
    {
        using var app = Host();
        var (client, userId) = await SeedUserAsync(app);
        var seeded = await SeedProjectAsync(app, userId);
        var saved = await client.PutAsJsonAsync($"/api/projects/{seeded.ProjectId}", new
        {
            targets = new[]
            {
                new
                {
                    id = seeded.ServerId, providerName = ProviderNameValues.Coolify, credentialId = seeded.CredentialId,
                    providerProjectId = "app-api", config = """{"role":"server"}"""
                }
            }
        });
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);

        var deleted = await client.DeleteAsync($"/api/projects/{seeded.ProjectId}?force=true");

        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
        Assert.False(await db.Projects.AnyAsync(p => p.Id == seeded.ProjectId));
        Assert.False(await db.DeployTargets.IgnoreQueryFilters().AnyAsync(t => t.ProjectId == seeded.ProjectId));
        Assert.False(await db.Deployments.AnyAsync(d => d.ProjectId == seeded.ProjectId));
        // The removed target was already let go of: tearing down the project does not reach for its provider project.
        _management.Verify(m => m.DeleteProjectAsync(It.IsAny<ProviderCredentials>(), "prj_web", It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>
    /// Before D-G the target's delete cascaded its domain rows away. Soft removal keeps the target row, so
    /// its domains outlived it: still listed on the project, and still probed every hour for a certificate
    /// and DNS record of an app the user had removed, which warned them about it once those probes failed.
    /// </summary>
    [Fact]
    public async Task ATargetRemovedInSettings_TakesItsDomainsWithIt_SoTheyAreNeitherListedNorChecked()
    {
        using var app = Host();
        var (client, userId) = await SeedUserAsync(app);
        var seeded = await SeedProjectAsync(app, userId);
        using (var scope = app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
            foreach (var (targetId, hostname) in new[] { (seeded.ServerId, "api.kept.example"), (seeded.WebsiteId, "www.removed.example") })
            {
                db.ProjectDomains.Add(new ProjectDomain
                {
                    Id = Guid.NewGuid(), ProjectId = seeded.ProjectId, DeployTargetId = targetId, Hostname = hostname,
                    DisplayHostname = hostname, Status = DomainStatus.Active, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
                });
            }

            await db.SaveChangesAsync();
        }

        var saved = await client.PutAsJsonAsync($"/api/projects/{seeded.ProjectId}", new
        {
            targets = new[]
            {
                new
                {
                    id = seeded.ServerId, providerName = ProviderNameValues.Coolify, credentialId = seeded.CredentialId,
                    providerProjectId = "app-api", config = """{"role":"server"}"""
                }
            }
        });
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);

        var listed = await client.GetAsync($"/api/projects/{seeded.ProjectId}/domains");
        Assert.Equal(HttpStatusCode.OK, listed.StatusCode);
        var listing = await listed.Content.ReadAsStringAsync();
        Assert.Contains("api.kept.example", listing, StringComparison.Ordinal);
        Assert.DoesNotContain("www.removed.example", listing, StringComparison.Ordinal);

        var inspected = new List<string>();
        var certificates = new Mock<ICertificateInspector>();
        certificates
            .Setup(c => c.InspectAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string host, CancellationToken _) =>
            {
                inspected.Add(host);
                return new CertificateInspection(host, CertificateOutcome.Unreachable, null, null, null, null, [], ["unreachable"]);
            });
        using (var scope = app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
            var project = await db.Projects.Include(p => p.DeployTargets).SingleAsync(p => p.Id == seeded.ProjectId);
            var check = new DomainHealthCheck(
                db, certificates.Object, new Mock<IDnsResolver>().Object, Options.Create(new FleetVerificationOptions()));

            var checks = await check.ContributeAsync(
                new ProjectCheckContext(project, project.DeployTargets.ToList(), null), CancellationToken.None);

            Assert.Equal(["api.kept.example"], inspected);
            Assert.DoesNotContain(checks, c => c.CheckId.Contains("www.removed.example", StringComparison.Ordinal));
        }
    }

    private readonly Mock<IProviderManagement> _management = new();

    private WebApplicationFactory<Program> Host()
    {
        var managementFactory = new Mock<IProviderManagementFactory>();
        managementFactory.Setup(f => f.GetManagement(It.IsAny<string>())).Returns(_management.Object);
        var operationsFactory = new Mock<IProviderServiceOperationsFactory>();
        var coolify = new MockHttpMessageHandler();
        coolify.When(HttpMethod.Get, $"{CoolifyApi}/applications/app-api").Respond("application/json", """
            { "uuid": "app-api", "name": "shop-api", "fqdn": "https://api.shop.example.com",
              "git_repository": "acme/shop", "git_branch": "main", "build_pack": "nixpacks", "base_directory": "/api",
              "ports_exposes": "3000", "start_command": "node server.js", "environment_id": 7, "source_id": 0,
              "destination": { "id": 1, "uuid": "dest-1", "server": { "id": 0, "uuid": "srv-1" } } }
            """);
        coolify.When(HttpMethod.Get, $"{CoolifyApi}/projects").Respond("application/json", """[{ "uuid": "proj-1", "name": "Shop" }]""");
        coolify.When(HttpMethod.Get, $"{CoolifyApi}/projects/proj-1/environments")
            .Respond("application/json", """[{ "id": 7, "uuid": "env-1", "name": "production" }]""");
        coolify.Fallback.Respond(_ => new HttpResponseMessage(HttpStatusCode.NotImplemented));
        var providers = new Mock<IProviderFactory>();
        providers.Setup(p => p.GetProvider(ProviderNameValues.Coolify)).Returns(new CoolifyProvider(coolify.ToHttpClient()));
        var readiness = new Mock<IDeploymentReadinessService>();
        readiness
            .Setup(r => r.ScanProjectAsync(It.IsAny<Guid>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeploymentReadinessResult(true, "abc123", false, [], []));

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
            services.RemoveAll<IProviderManagementFactory>();
            services.AddSingleton(managementFactory.Object);
            services.RemoveAll<IProviderServiceOperationsFactory>();
            services.AddSingleton(operationsFactory.Object);
        }));
    }

    private sealed record Seeded(
        Guid ProjectId, Guid CredentialId, Guid ServerId, Guid WebsiteId, Guid FirstDeploymentId, Guid SecondDeploymentId);

    /// <summary>A Coolify server and a Vercel website, deployed together twice.</summary>
    private static async Task<Seeded> SeedProjectAsync(WebApplicationFactory<Program> app, Guid userId)
    {
        var seeded = new Seeded(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
        var encryption = scope.ServiceProvider.GetRequiredService<IEncryptionService>();
        var vercelCredentialId = Guid.NewGuid();
        db.ProviderCredentials.AddRange(
            new ProviderCredential
            {
                Id = seeded.CredentialId, UserId = userId, ProviderName = ProviderNameValues.Coolify, IsValid = true,
                TokenEncrypted = encryption.Encrypt(CoolifyCredentialStorage.Serialize("https://coolify.example.com", "coolify-token"))
            },
            new ProviderCredential
            {
                Id = vercelCredentialId, UserId = userId, ProviderName = ProviderNameValues.Vercel, IsValid = true,
                TokenEncrypted = encryption.Encrypt("vercel-token")
            });
        db.Projects.Add(new Project
        {
            Id = seeded.ProjectId, UserId = userId, Name = "Shop", GitHubRepoFullName = "acme/shop", DefaultBranch = "main",
            CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
        });
        db.DeployTargets.AddRange(
            new DeployTarget
            {
                Id = seeded.ServerId, ProjectId = seeded.ProjectId, ProviderName = ProviderNameValues.Coolify, CredentialId = seeded.CredentialId,
                ProviderProjectId = "app-api", CreatedAt = DateTimeOffset.UtcNow,
                CoolifyProjectUuid = "proj-1", CoolifyEnvironmentUuid = "env-1", CoolifyServerUuid = "srv-1", CoolifyDestinationUuid = "dest-1",
                ConfigJson = """{"role":"server","framework":"node","rootDirectory":"api","detectionUnitPath":"api"}"""
            },
            new DeployTarget
            {
                Id = seeded.WebsiteId, ProjectId = seeded.ProjectId, ProviderName = ProviderNameValues.Vercel, CredentialId = vercelCredentialId,
                ProviderProjectId = "prj_web", CreatedAt = DateTimeOffset.UtcNow,
                ConfigJson = """{"role":"website","framework":"angular","rootDirectory":"web"}"""
            });

        foreach (var (deploymentId, age) in new[] { (seeded.FirstDeploymentId, 2), (seeded.SecondDeploymentId, 1) })
        {
            var at = DateTimeOffset.UtcNow.AddHours(-age);
            db.Deployments.Add(new Deployment
            {
                Id = deploymentId, ProjectId = seeded.ProjectId, Branch = "main", Status = DeploymentStatuses.Success,
                CreatedAt = at, StartedAt = at, CompletedAt = at.AddMinutes(3),
                Targets =
                [
                    new DeploymentTarget
                    {
                        Id = Guid.NewGuid(), DeployTargetId = seeded.ServerId, ProviderName = ProviderNameValues.Coolify,
                        Status = DeploymentStatuses.Success, StartedAt = at, CompletedAt = at.AddMinutes(3)
                    },
                    new DeploymentTarget
                    {
                        Id = Guid.NewGuid(), DeployTargetId = seeded.WebsiteId, ProviderName = ProviderNameValues.Vercel,
                        Status = DeploymentStatuses.Success, StartedAt = at, CompletedAt = at.AddMinutes(2),
                        Logs = [new DeploymentLog { Sequence = 1, Line = "website built", LoggedAt = at }]
                    }
                ]
            });
        }

        await db.SaveChangesAsync();
        return seeded;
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
