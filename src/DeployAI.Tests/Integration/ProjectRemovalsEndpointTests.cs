using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using DeployAI.Api.Services.AppModel;
using DeployAI.Core.AppSpec;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.Auth;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DeployAI.Tests.Integration;

/// <summary>
/// <c>/api/projects/{id}/removals</c> through the real controller, DI registration, authentication and
/// database (plan item 3.21): the user sees what DeployAt proposes to remove and approves or dismisses
/// it; nothing here deletes anything, and one user can never decide for another's project.
/// </summary>
public sealed class ProjectRemovalsEndpointTests : IClassFixture<DeployAIWebApplicationFactory>
{
    private readonly WebApplicationFactory<Program> _app;

    public ProjectRemovalsEndpointTests(DeployAIWebApplicationFactory factory) => _app = factory;

    [Fact]
    public async Task List_ReturnsTheProposals_WithKindAndStatusAsWireValues()
    {
        var seed = await SeedAsync();

        var response = await seed.Client.GetAsync($"/api/projects/{seed.ProjectId}/removals");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var removals = body.RootElement.GetProperty("removals").EnumerateArray().ToList();
        Assert.Equal(2, removals.Count);
        var key = removals.Single(r => r.GetProperty("subject").GetString() == "OLD_KEY");
        Assert.Equal(seed.KeyProposalId.ToString(), key.GetProperty("id").GetString());
        Assert.Equal("env-key", key.GetProperty("kind").GetString());
        Assert.Equal("proposed", key.GetProperty("status").GetString());
        Assert.Equal("DeployAt no longer binds this key.", key.GetProperty("reason").GetString());
        var app = removals.Single(r => r.GetProperty("subject").GetString() == "app-uuid-9");
        Assert.Equal("application", app.GetProperty("kind").GetString());
    }

    [Fact]
    public async Task Approve_RecordsConsent_AndDeletesNothing()
    {
        var seed = await SeedAsync();

        var response = await seed.Client.PostAsync($"/api/projects/{seed.ProjectId}/removals/{seed.KeyProposalId}/approve", null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using (var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()))
        {
            Assert.Equal("approved", body.RootElement.GetProperty("status").GetString());
            Assert.NotEqual(JsonValueKind.Null, body.RootElement.GetProperty("decidedAt").ValueKind);
        }

        var stored = await ReadAsync(seed.KeyProposalId);
        Assert.Equal(RemovalStatusValues.Approved, stored.Status);
        Assert.Equal(seed.UserId, stored.DecidedByUserId);
        Assert.Null(stored.AppliedAt);
    }

    [Fact]
    public async Task Dismiss_RecordsTheNo()
    {
        var seed = await SeedAsync();

        var response = await seed.Client.PostAsync($"/api/projects/{seed.ProjectId}/removals/{seed.AppProposalId}/dismiss", null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("dismissed", body.RootElement.GetProperty("status").GetString());
        Assert.Equal(RemovalStatusValues.Dismissed, (await ReadAsync(seed.AppProposalId)).Status);
    }

    [Fact]
    public async Task ApproveTwice_IsAConflict()
    {
        var seed = await SeedAsync();
        var url = $"/api/projects/{seed.ProjectId}/removals/{seed.KeyProposalId}/approve";

        Assert.Equal(HttpStatusCode.OK, (await seed.Client.PostAsync(url, null)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await seed.Client.PostAsync(url, null)).StatusCode);
    }

    [Fact]
    public async Task AnotherUsersProject_IsNotFound_ForListAndDecisions()
    {
        var owner = await SeedAsync();
        var other = await SeedAsync();

        Assert.Equal(HttpStatusCode.NotFound, (await other.Client.GetAsync($"/api/projects/{owner.ProjectId}/removals")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await other.Client.PostAsync($"/api/projects/{owner.ProjectId}/removals/{owner.KeyProposalId}/approve", null)).StatusCode);
        // The other user's own project with this proposal's id: still not theirs.
        Assert.Equal(HttpStatusCode.NotFound,
            (await other.Client.PostAsync($"/api/projects/{other.ProjectId}/removals/{owner.KeyProposalId}/dismiss", null)).StatusCode);
        Assert.Equal(RemovalStatusValues.Proposed, (await ReadAsync(owner.KeyProposalId)).Status);
    }

    [Fact]
    public async Task UnknownProposal_IsNotFound()
    {
        var seed = await SeedAsync();

        var response = await seed.Client.PostAsync($"/api/projects/{seed.ProjectId}/removals/{Guid.NewGuid()}/approve", null);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    private async Task<RemovalProposal> ReadAsync(Guid id)
    {
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
        return await db.RemovalProposals.AsNoTracking().SingleAsync(r => r.Id == id);
    }

    private async Task<Seeded> SeedAsync()
    {
        var userId = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        var targetId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        Guid keyId, appId;

        using (var scope = _app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
            db.Users.Add(new User
            {
                Id = userId,
                GitHubId = Random.Shared.NextInt64(1, long.MaxValue),
                GitHubLogin = $"user-{userId:N}",
                GitHubTokenEncrypted = [1, 2, 3],
                CreatedAt = now,
                UpdatedAt = now
            });
            db.Projects.Add(new Project
            {
                Id = projectId,
                UserId = userId,
                Name = "Shop",
                GitHubRepoFullName = "acme/shop",
                DefaultBranch = "main",
                CreatedAt = now,
                UpdatedAt = now
            });
            db.DeployTargets.Add(new DeployTarget
            {
                Id = targetId,
                ProjectId = projectId,
                ProviderName = "coolify",
                CredentialId = Guid.NewGuid(),
                ProviderProjectId = $"app-{Guid.NewGuid():N}",
                ConfigJson = """{"role":"server"}""",
                CreatedAt = now
            });
            await db.SaveChangesAsync();

            // Proposals go in through the registered service, as a deploy will put them.
            var consent = scope.ServiceProvider.GetRequiredService<IRemovalConsentService>();
            keyId = (await consent.SyncAsync(projectId, RemovalKind.EnvKey, targetId,
                [new RemovalCandidate(RemovalKind.EnvKey, targetId, null, "OLD_KEY", "DeployAt no longer binds this key.")],
                CancellationToken.None))["OLD_KEY"].Id;
            appId = (await consent.SyncAsync(projectId, RemovalKind.Application, null,
                [new RemovalCandidate(RemovalKind.Application, null, null, "app-uuid-9", "No service runs here any more.")],
                CancellationToken.None))["app-uuid-9"].Id;
        }

        string accessToken;
        using (var scope = _app.Services.CreateScope())
        {
            accessToken = scope.ServiceProvider.GetRequiredService<IJwtTokenService>()
                .CreateTokenPair(userId, $"user-{userId:N}").AccessToken;
        }

        var client = _app.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return new Seeded(client, userId, projectId, keyId, appId);
    }

    private sealed record Seeded(HttpClient Client, Guid UserId, Guid ProjectId, Guid KeyProposalId, Guid AppProposalId);
}
