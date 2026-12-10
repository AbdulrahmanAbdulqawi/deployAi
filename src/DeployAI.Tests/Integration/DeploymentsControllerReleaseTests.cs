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
/// Plan item 4.4: <c>GET /api/deployments/{id}</c> and the project's deployment list say, per target,
/// where its release got to, why it failed, which image it ran, and whether it is the release the
/// deploy target points at now. The environment snapshot is a secret and never leaves the server.
/// Exercised through the real controller, serializer and authentication.
/// </summary>
public class DeploymentsControllerReleaseTests : IClassFixture<DeployAIWebApplicationFactory>
{
    private readonly DeployAIWebApplicationFactory _factory;

    public DeploymentsControllerReleaseTests(DeployAIWebApplicationFactory factory) => _factory = factory;

    [Fact]
    public async Task TheDetail_CarriesStageFailureReasonImageAndWhetherItIsCurrent_ButNeverTheSnapshot()
    {
        var seeded = await SeedAsync();
        var client = Client(seeded.UserId);

        using var document = JsonDocument.Parse(await GetAsync(client, $"/api/deployments/{seeded.DeploymentId}"));
        var targets = document.RootElement.GetProperty("targets").EnumerateArray().ToList();
        var live = targets.Single(t => t.GetProperty("id").GetGuid() == seeded.LiveId);
        var failed = targets.Single(t => t.GetProperty("id").GetGuid() == seeded.FailedId);

        Assert.Equal("live", live.GetProperty("stage").GetString());
        Assert.True(live.GetProperty("isCurrent").GetBoolean());
        Assert.Equal("app-uuid:abc123", live.GetProperty("imageTag").GetString());
        Assert.Equal(JsonValueKind.Null, live.GetProperty("failureReason").ValueKind);

        Assert.Equal("failed", failed.GetProperty("stage").GetString());
        Assert.False(failed.GetProperty("isCurrent").GetBoolean());
        Assert.Equal("never_healthy", failed.GetProperty("failureReason").GetString());

        Assert.DoesNotContain("envSnapshot", document.RootElement.GetRawText(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task TheList_CarriesStageAndWhetherItIsCurrent()
    {
        var seeded = await SeedAsync();
        var client = Client(seeded.UserId);

        using var document = JsonDocument.Parse(await GetAsync(client, $"/api/projects/{seeded.ProjectId}/deployments"));
        var raw = document.RootElement.GetRawText();
        var deployment = document.RootElement.GetProperty("deployments")[0];
        var targets = deployment.GetProperty("targets").EnumerateArray().ToList();

        Assert.Contains(targets, t => t.GetProperty("stage").GetString() == "live" && t.GetProperty("isCurrent").GetBoolean());
        Assert.Contains(targets, t => t.GetProperty("stage").GetString() == "failed"
            && !t.GetProperty("isCurrent").GetBoolean()
            && t.GetProperty("failureReason").GetString() == "never_healthy");
        Assert.DoesNotContain("envSnapshot", raw, StringComparison.OrdinalIgnoreCase);
    }

    private sealed record Seeded(Guid UserId, Guid ProjectId, Guid DeploymentId, Guid LiveId, Guid FailedId);

    private async Task<Seeded> SeedAsync()
    {
        var userId = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        var deploymentId = Guid.NewGuid();
        var server = DeployTarget(projectId, """{"role":"server"}""");
        var website = DeployTarget(projectId, """{"role":"website"}""");
        var liveId = Guid.NewGuid();
        var failedId = Guid.NewGuid();

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
            db.Users.Add(new User
            {
                Id = userId,
                GitHubId = Random.Shared.NextInt64(1, long.MaxValue),
                GitHubLogin = $"user-{userId:N}",
                GitHubTokenEncrypted = [1, 2, 3],
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            });
            db.Projects.Add(new Project
            {
                Id = projectId,
                UserId = userId,
                Name = "Release app",
                GitHubRepoFullName = "tester/release-app",
                DefaultBranch = "main",
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
                DeployTargets = [server, website]
            });
            db.Deployments.Add(new Deployment
            {
                Id = deploymentId,
                ProjectId = projectId,
                Branch = "main",
                Status = DeploymentStatuses.Partial,
                CreatedAt = DateTimeOffset.UtcNow,
                Targets =
                [
                    new DeploymentTarget
                    {
                        Id = liveId,
                        DeploymentId = deploymentId,
                        DeployTargetId = server.Id,
                        ProviderName = "coolify",
                        Status = DeploymentStatuses.Success,
                        Stage = ServiceReleaseStageValues.Live,
                        ImageTag = "app-uuid:abc123",
                        EnvSnapshotEncrypted = [9, 9, 9]
                    },
                    new DeploymentTarget
                    {
                        Id = failedId,
                        DeploymentId = deploymentId,
                        DeployTargetId = website.Id,
                        ProviderName = "coolify",
                        Status = DeploymentStatuses.Failed,
                        Stage = ServiceReleaseStageValues.Failed,
                        FailureReason = ReleaseFailureReasonValues.NeverHealthy
                    }
                ]
            });
            await db.SaveChangesAsync();
            server.CurrentReleaseId = liveId;
            await db.SaveChangesAsync();
        }

        return new Seeded(userId, projectId, deploymentId, liveId, failedId);
    }

    private static DeployTarget DeployTarget(Guid projectId, string configJson) => new()
    {
        Id = Guid.NewGuid(),
        ProjectId = projectId,
        ProviderName = "coolify",
        CredentialId = Guid.NewGuid(),
        ProviderProjectId = $"app-{Guid.NewGuid():N}",
        ConfigJson = configJson,
        CreatedAt = DateTimeOffset.UtcNow
    };

    private HttpClient Client(Guid userId)
    {
        string accessToken;
        using (var scope = _factory.Services.CreateScope())
        {
            accessToken = scope.ServiceProvider.GetRequiredService<IJwtTokenService>()
                .CreateTokenPair(userId, $"user-{userId:N}").AccessToken;
        }

        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return client;
    }

    private static async Task<string> GetAsync(HttpClient client, string url)
    {
        var response = await client.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync();
    }
}
