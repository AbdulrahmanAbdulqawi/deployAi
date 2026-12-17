using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using DeployAI.Api.Services;
using DeployAI.Core.Deployments;
using DeployAI.Core.Providers;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.Auth;
using Hangfire;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;

namespace DeployAI.Tests.Integration;

/// <summary>
/// Plan item 4.7 through the real controllers, authentication, serializer and database: list a service's
/// releases, go back to one, see the project held, resume — and never reach another user's release.
/// Only the provider is faked; the unit tests prove what going back sends it.
/// </summary>
public sealed class ReleaseRollbackEndpointTests : IClassFixture<DeployAIWebApplicationFactory>
{
    private const string OldSha = "aaaaaaa1111111111111111111111111111111111";

    private readonly WebApplicationFactory<Program> _app;

    public ReleaseRollbackEndpointTests(DeployAIWebApplicationFactory factory)
    {
        var provider = new Mock<IDeploymentProvider>();
        provider.As<IProviderCommitPinning>();
        provider
            .Setup(p => p.TriggerDeploymentAsync(It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeploymentResponse("dep-build", null));
        var rollback = provider.As<IProviderReleaseRollback>();
        rollback
            .Setup(r => r.ListRetainedImagesAsync(It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RetainedReleaseImages(RetainedImagesStatus.Read, "4.0.0", [new RetainedReleaseImage(OldSha, null, false, "local")], null));
        rollback
            .Setup(r => r.RollbackToCommitAsync(It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ReleaseRollbackResult(ReleaseRollbackStatus.Queued, "dep-rollback", null));
        var providers = new Mock<IProviderFactory>();
        providers.Setup(f => f.GetProvider(It.IsAny<string>())).Returns(provider.Object);
        var management = new Mock<IProviderManagement>();
        var managementFactory = new Mock<IProviderManagementFactory>();
        managementFactory.Setup(f => f.GetManagement(It.IsAny<string>())).Returns(management.Object);
        var tokens = new Mock<IProviderCredentialTokenService>();
        tokens.Setup(t => t.GetTokenAsync(It.IsAny<ProviderCredential>(), It.IsAny<CancellationToken>())).ReturnsAsync("token");

        _app = factory.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.RemoveAll<IProviderFactory>();
            services.AddSingleton(providers.Object);
            services.RemoveAll<IProviderManagementFactory>();
            services.AddSingleton(managementFactory.Object);
            services.RemoveAll<IProviderCredentialTokenService>();
            services.AddSingleton(tokens.Object);
            services.RemoveAll<IBackgroundJobClient>();
            services.AddSingleton(new Mock<IBackgroundJobClient>().Object);
        }));
    }

    [Fact]
    public async Task ListRollbackResume_RoundTrips()
    {
        var seeded = await SeedAsync();
        var client = Client(seeded.UserId);

        var list = await client.GetAsync($"/api/projects/{seeded.ProjectId}/releases");
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        using (var document = JsonDocument.Parse(await list.Content.ReadAsStringAsync()))
        {
            var releases = document.RootElement.GetProperty("services")[0].GetProperty("releases").EnumerateArray().ToList();
            Assert.Equal(2, releases.Count);
            var old = releases.Single(r => r.GetProperty("deploymentTargetId").GetGuid() == seeded.OldRelease);
            Assert.Equal("instant", old.GetProperty("restoreKind").GetString());
            Assert.False(old.GetProperty("isCurrent").GetBoolean());
            Assert.True(old.GetProperty("hasEnvSnapshot").GetBoolean());
            Assert.DoesNotContain("envSnapshotEncrypted", document.RootElement.GetRawText(), StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(Convert.ToBase64String([9, 9, 9]), document.RootElement.GetRawText(), StringComparison.Ordinal);
        }

        var rolledBack = await client.PostAsync($"/api/releases/{seeded.OldRelease}/rollback", null);
        Assert.Equal(HttpStatusCode.OK, rolledBack.StatusCode);
        using (var document = JsonDocument.Parse(await rolledBack.Content.ReadAsStringAsync()))
        {
            Assert.NotEqual(Guid.Empty, document.RootElement.GetProperty("deploymentId").GetGuid());
            Assert.Equal("instant", document.RootElement.GetProperty("restoreKind").GetString());
        }

        using (var project = JsonDocument.Parse(await client.GetStringAsync($"/api/projects/{seeded.ProjectId}")))
        {
            Assert.True(project.RootElement.GetProperty("autoDeployPausedByRollback").GetBoolean());
            Assert.NotEqual(JsonValueKind.Null, project.RootElement.GetProperty("autoDeployPausedAt").ValueKind);
        }

        var resumed = await client.PostAsync($"/api/projects/{seeded.ProjectId}/auto-deploy/resume", null);
        Assert.Equal(HttpStatusCode.OK, resumed.StatusCode);
        using (var project = JsonDocument.Parse(await client.GetStringAsync($"/api/projects/{seeded.ProjectId}")))
        {
            Assert.False(project.RootElement.GetProperty("autoDeployPausedByRollback").GetBoolean());
        }
    }

    [Fact]
    public async Task AnotherUsersRelease_IsNotFound()
    {
        var owner = await SeedAsync();
        var stranger = await SeedAsync();
        var client = Client(stranger.UserId);

        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync($"/api/releases/{owner.OldRelease}/rollback", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/projects/{owner.ProjectId}/releases")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync($"/api/projects/{owner.ProjectId}/auto-deploy/resume", null)).StatusCode);

        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
        Assert.False(await db.Deployments.AnyAsync(d => d.ProjectId == owner.ProjectId && d.TriggeredBy == DeploymentTriggeredByValues.Rollback));
    }

    // Plan item 4.39 through the real restore endpoint: a failed Coolify deploy after a recorded release goes
    // back through the release rollback — a rollback deployment is written and pushes are held — rather than
    // the pinned redeploy, which did neither. The release it goes back to is the one still recorded current.
    [Fact]
    public async Task RestoringAFailedCoolifyDeployment_GoesBackThroughTheReleaseRollback()
    {
        var seeded = await SeedAsync();
        Guid failedId;
        using (var scope = _app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
            var targetId = (await db.DeployTargets.SingleAsync(t => t.ProjectId == seeded.ProjectId)).Id;
            var failed = new Deployment
            {
                Id = Guid.NewGuid(), ProjectId = seeded.ProjectId, Branch = "main", Status = DeploymentStatuses.Failed,
                CreatedAt = DateTimeOffset.UtcNow, GitCommitSha = "ccccccc"
            };
            failed.Targets.Add(new DeploymentTarget
            {
                Id = Guid.NewGuid(), DeploymentId = failed.Id, DeployTargetId = targetId, ProviderName = "coolify",
                Status = DeploymentStatuses.Failed, Stage = ServiceReleaseStageValues.Failed, ProviderDeploymentId = "dep-failed"
            });
            db.Deployments.Add(failed);
            await db.SaveChangesAsync();
            failedId = failed.Id;
        }

        var response = await Client(seeded.UserId).PostAsync($"/api/deployments/{failedId}/restore", null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using (var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync()))
        {
            var target = Assert.Single(document.RootElement.GetProperty("targets").EnumerateArray());
            Assert.Equal("going_back", target.GetProperty("status").GetString());
        }

        using var read = _app.Services.CreateScope();
        var readDb = read.ServiceProvider.GetRequiredService<DeployAIDbContext>();
        Assert.True(await readDb.Deployments.AnyAsync(d => d.ProjectId == seeded.ProjectId && d.TriggeredBy == DeploymentTriggeredByValues.Rollback));
        Assert.True((await readDb.Projects.SingleAsync(p => p.Id == seeded.ProjectId)).AutoDeployPausedByRollback);
    }

    private sealed record Seeded(Guid UserId, Guid ProjectId, Guid OldRelease);

    private async Task<Seeded> SeedAsync()
    {
        var userId = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        var credentialId = Guid.NewGuid();
        var targetId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var oldRelease = Guid.NewGuid();
        var currentRelease = Guid.NewGuid();

        using (var scope = _app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
            db.Users.Add(new User
            {
                Id = userId, GitHubId = Random.Shared.NextInt64(1, long.MaxValue), GitHubLogin = $"user-{userId:N}",
                GitHubTokenEncrypted = [1, 2, 3], CreatedAt = now, UpdatedAt = now
            });
            db.ProviderCredentials.Add(new ProviderCredential
            {
                Id = credentialId, UserId = userId, ProviderName = "coolify", TokenEncrypted = [1], CreatedAt = now
            });
            db.Projects.Add(new Project
            {
                Id = projectId, UserId = userId, Name = "Rollback app", GitHubRepoFullName = "tester/rollback-app",
                DefaultBranch = "main", AutoDeployEnabled = true, CreatedAt = now, UpdatedAt = now,
                DeployTargets =
                [
                    new DeployTarget
                    {
                        Id = targetId, ProjectId = projectId, ProviderName = "coolify", CredentialId = credentialId,
                        ProviderProjectId = $"app-{Guid.NewGuid():N}", ConfigJson = """{"role":"server"}""", CreatedAt = now
                    }
                ]
            });
            db.Deployments.Add(Release(projectId, targetId, oldRelease, OldSha, now.AddDays(-2), ServiceReleaseStageValues.Replaced));
            db.Deployments.Add(Release(projectId, targetId, currentRelease, "bbbbbbb", now.AddDays(-1), ServiceReleaseStageValues.Live));
            await db.SaveChangesAsync();
            (await db.DeployTargets.SingleAsync(t => t.Id == targetId)).CurrentReleaseId = currentRelease;
            await db.SaveChangesAsync();
        }

        return new Seeded(userId, projectId, oldRelease);
    }

    private static Deployment Release(Guid projectId, Guid targetId, Guid releaseId, string sha, DateTimeOffset createdAt, string stage)
    {
        var deployment = new Deployment
        {
            Id = Guid.NewGuid(), ProjectId = projectId, Branch = "main", Status = DeploymentStatuses.Success,
            CreatedAt = createdAt, GitCommitSha = sha, GitCommitMessage = "a change"
        };
        deployment.Targets.Add(new DeploymentTarget
        {
            Id = releaseId, DeploymentId = deployment.Id, DeployTargetId = targetId, ProviderName = "coolify",
            Status = DeploymentStatuses.Success, Stage = stage, ProviderDeploymentId = $"dep-{sha[..7]}",
            EnvSnapshotEncrypted = [9, 9, 9]
        });
        return deployment;
    }

    private HttpClient Client(Guid userId)
    {
        string accessToken;
        using (var scope = _app.Services.CreateScope())
        {
            accessToken = scope.ServiceProvider.GetRequiredService<IJwtTokenService>()
                .CreateTokenPair(userId, $"user-{userId:N}").AccessToken;
        }

        var client = _app.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return client;
    }
}
