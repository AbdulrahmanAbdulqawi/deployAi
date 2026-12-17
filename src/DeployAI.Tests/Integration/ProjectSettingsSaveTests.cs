using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using DeployAI.Core.Deployments;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.Auth;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DeployAI.Tests.Integration;

/// <summary>
/// Saving the app settings page goes through <c>PUT /api/projects/{id}</c>, and what it sends is
/// only what that page knows how to edit.
/// </summary>
/// <remarks>
/// The endpoint used to replace a target's stored config wholesale with whatever the page sent.
/// The page never knew about the compose fields, the custom domain or the exposed port, so one
/// click of "Save changes" on a compose app's settings turned it back into a plain website: the
/// next deploy built the client alone and the domain the user typed was gone
/// (docs/research/deployat-current-detection.md D19). Exercised through the real controller,
/// binding and authentication, because the request shape is the part that was wrong.
/// </remarks>
public class ProjectSettingsSaveTests : IClassFixture<DeployAIWebApplicationFactory>
{
    private const string ComposeWebsiteConfig = """
        {
          "role": "website",
          "rootDirectory": "client",
          "framework": "angular",
          "composeFileLocation": "/docker-compose.yml",
          "domainServiceName": "web",
          "customDomain": "app.example.com",
          "composeServerDirectory": "server/Api",
          "composeServerRootDirectory": ".",
          "composeServerFramework": "dotnet",
          "ExposedPort": "8080",
          "dockerUsesRepositoryRoot": true
        }
        """;

    private readonly DeployAIWebApplicationFactory _factory;

    public ProjectSettingsSaveTests(DeployAIWebApplicationFactory factory) => _factory = factory;

    [Fact]
    public async Task SavingAComposeTargetFromTheSettingsPage_KeepsItsComposeDomainAndPortFields()
    {
        var (client, projectId, target) = await SeedProjectAsync(ComposeWebsiteConfig);

        // Exactly what the settings page sends: the fields it can edit, nothing else.
        var response = await client.PutAsJsonAsync($"/api/projects/{projectId}", new
        {
            name = "Compose app",
            defaultBranch = "main",
            targets = new[]
            {
                new
                {
                    id = target.Id,
                    providerName = "coolify",
                    credentialId = target.CredentialId,
                    providerProjectId = target.ProviderProjectId,
                    config = """{"role":"website","rootDirectory":"web"}"""
                }
            }
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var saved = await LoadSingleTargetConfigAsync(projectId);

        Assert.Equal("web", saved.RootDirectory);
        Assert.Equal("website", saved.Role);
        Assert.Equal("angular", saved.Framework);
        Assert.Equal("/docker-compose.yml", saved.ComposeFileLocation);
        Assert.True(saved.IsComposeTarget);
        Assert.Equal("web", saved.DomainServiceName);
        Assert.Equal("app.example.com", saved.CustomDomain);
        Assert.Equal("server/Api", saved.ComposeServerDirectory);
        Assert.Equal(".", saved.ComposeServerRootDirectory);
        Assert.Equal("dotnet", saved.ComposeServerFramework);
        Assert.Equal("8080", saved.ExposedPort);
        Assert.True(saved.DockerUsesRepositoryRoot);
    }

    [Fact]
    public async Task AnExplicitNullOrEmptyValue_ClearsThatField_AndLeavesTheRestAlone()
    {
        var (client, projectId, target) = await SeedProjectAsync(ComposeWebsiteConfig);

        var response = await client.PutAsJsonAsync($"/api/projects/{projectId}", new
        {
            targets = new[]
            {
                new
                {
                    id = target.Id,
                    providerName = "coolify",
                    credentialId = target.CredentialId,
                    providerProjectId = target.ProviderProjectId,
                    config = """{"role":"website","customDomain":null,"framework":""}"""
                }
            }
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var saved = await LoadSingleTargetConfigAsync(projectId);

        Assert.Null(saved.CustomDomain);
        Assert.Null(saved.Framework);
        Assert.Equal("client", saved.RootDirectory);
        Assert.Equal("/docker-compose.yml", saved.ComposeFileLocation);
        Assert.Equal("8080", saved.ExposedPort);
    }

    [Fact]
    public async Task ARoleInTheUpdate_DoesNotChangeTheTargetsRole()
    {
        var (client, projectId, target) = await SeedProjectAsync(ComposeWebsiteConfig);

        var response = await client.PutAsJsonAsync($"/api/projects/{projectId}", new
        {
            targets = new[]
            {
                new
                {
                    id = target.Id,
                    providerName = "coolify",
                    credentialId = target.CredentialId,
                    providerProjectId = target.ProviderProjectId,
                    config = """{"role":"server","rootDirectory":"web"}"""
                }
            }
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
        var stored = await db.DeployTargets.AsNoTracking().SingleAsync(t => t.ProjectId == projectId);
        var saved = DeployTargetConfig.Parse(stored.ConfigJson);

        Assert.Equal(target.Id, stored.Id);
        Assert.Equal("website", saved.Role);
        Assert.Equal("web", saved.RootDirectory);
        Assert.Equal("app.example.com", saved.CustomDomain);
    }

    // Plan item 5.3: "Wait for my GitHub checks to pass before deploying" is a saved, per-project choice,
    // off until the user turns it on, and left alone by a save that does not mention it.
    [Fact]
    public async Task WaitingForGitHubChecks_IsOffByDefault_SavedWhenSent_AndKeptWhenNotSent()
    {
        var (client, projectId, _) = await SeedProjectAsync(ComposeWebsiteConfig);

        using (var before = await client.GetFromJsonAsync<System.Text.Json.JsonDocument>($"/api/projects/{projectId}"))
        {
            Assert.False(before!.RootElement.GetProperty("waitForChecksBeforeDeploy").GetBoolean());
        }

        var on = await client.PutAsJsonAsync($"/api/projects/{projectId}", new { waitForChecksBeforeDeploy = true });
        Assert.Equal(HttpStatusCode.OK, on.StatusCode);
        using (var saved = await on.Content.ReadFromJsonAsync<System.Text.Json.JsonDocument>())
        {
            Assert.True(saved!.RootElement.GetProperty("waitForChecksBeforeDeploy").GetBoolean());
        }

        var rename = await client.PutAsJsonAsync($"/api/projects/{projectId}", new { name = "Renamed" });
        Assert.Equal(HttpStatusCode.OK, rename.StatusCode);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
        Assert.True((await db.Projects.AsNoTracking().SingleAsync(p => p.Id == projectId)).WaitForChecksBeforeDeploy);
    }

    private async Task<(HttpClient Client, Guid ProjectId, DeployTarget Target)> SeedProjectAsync(string configJson)
    {
        var userId = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        var target = new DeployTarget
        {
            Id = Guid.NewGuid(),
            ProjectId = projectId,
            ProviderName = "coolify",
            CredentialId = Guid.NewGuid(),
            ProviderProjectId = $"app-{Guid.NewGuid():N}",
            ConfigJson = configJson,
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
                Name = "Compose app",
                GitHubRepoFullName = "tester/compose-app",
                DefaultBranch = "main",
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
                DeployTargets = [target]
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
        return (client, projectId, target);
    }

    private async Task<DeployTargetConfig> LoadSingleTargetConfigAsync(Guid projectId)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
        var stored = await db.DeployTargets.AsNoTracking().SingleAsync(t => t.ProjectId == projectId);
        return DeployTargetConfig.Parse(stored.ConfigJson);
    }
}
