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
/// <c>GET /api/deployments/{id}</c> carries each failed target's release failure reason next to its
/// category (plan item 2.1), as the same snake_case string that is stored -- and an analysis stored
/// before reasons existed still renders, with a null reason. Exercised through the real controller,
/// serializer and authentication, because the wire shape is what the client reads.
/// </summary>
public class DeploymentsControllerFailureReasonTests : IClassFixture<DeployAIWebApplicationFactory>
{
    private readonly DeployAIWebApplicationFactory _factory;

    public DeploymentsControllerFailureReasonTests(DeployAIWebApplicationFactory factory) => _factory = factory;

    [Fact]
    public async Task AStoredReason_IsSerialisedNextToTheCategory()
    {
        var stored = DeploymentFailureAnalysisJson.ToJson(new DeploymentFailureAnalysis(
            DeploymentFailureCategory.Unknown,
            "The new version did not start: its database migrations failed.",
            null,
            [],
            false,
            0,
            ReleaseFailureReason.MigrationFailed));

        var analysis = await GetFailureAnalysisAsync(stored);

        Assert.Equal("unknown", analysis.GetProperty("category").GetString());
        Assert.Equal("migration_failed", analysis.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task AnAnalysisStoredBeforeReasons_StillRenders_WithANullReason()
    {
        const string legacy = """
            {"Category":"code_build","Summary":"Build failed (error TS).","ErrorExcerpt":"x","ReferencedFiles":["src/a.ts"],"CanRequestClaudeFix":true,"ErrorCount":1}
            """;

        var analysis = await GetFailureAnalysisAsync(legacy);

        Assert.Equal("code_build", analysis.GetProperty("category").GetString());
        Assert.True(analysis.GetProperty("canRequestClaudeFix").GetBoolean());
        Assert.True(analysis.TryGetProperty("reason", out var reason));
        Assert.Equal(JsonValueKind.Null, reason.ValueKind);
    }

    private async Task<JsonElement> GetFailureAnalysisAsync(string failureAnalysisJson)
    {
        var userId = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        var deploymentId = Guid.NewGuid();
        var deployTarget = new DeployTarget
        {
            Id = Guid.NewGuid(),
            ProjectId = projectId,
            ProviderName = "coolify",
            CredentialId = Guid.NewGuid(),
            ProviderProjectId = $"app-{Guid.NewGuid():N}",
            ConfigJson = """{"role":"server"}""",
            CreatedAt = DateTimeOffset.UtcNow
        };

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
                Name = "Failed app",
                GitHubRepoFullName = "tester/failed-app",
                DefaultBranch = "main",
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
                DeployTargets = [deployTarget]
            });
            db.Deployments.Add(new Deployment
            {
                Id = deploymentId,
                ProjectId = projectId,
                Branch = "main",
                Status = DeploymentStatuses.Failed,
                CreatedAt = DateTimeOffset.UtcNow,
                Targets =
                [
                    new DeploymentTarget
                    {
                        Id = Guid.NewGuid(),
                        DeploymentId = deploymentId,
                        DeployTargetId = deployTarget.Id,
                        ProviderName = "coolify",
                        Status = DeploymentStatuses.Failed,
                        FailureAnalysisJson = failureAnalysisJson
                    }
                ]
            });
            await db.SaveChangesAsync();
        }

        string accessToken;
        using (var scope = _factory.Services.CreateScope())
        {
            accessToken = scope.ServiceProvider.GetRequiredService<IJwtTokenService>()
                .CreateTokenPair(userId, $"user-{userId:N}").AccessToken;
        }

        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        var response = await client.GetAsync($"/api/deployments/{deploymentId}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.GetProperty("targets")[0].GetProperty("failureAnalysis").Clone();
    }
}
