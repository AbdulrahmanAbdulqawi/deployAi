using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using DeployAI.Api.Services;
using DeployAI.Core.Deployments;
using DeployAI.Core.Security;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.Auth;
using DeployAI.Infrastructure.Options;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DeployAI.Tests.Integration;

/// <summary>
/// Owner decision D-L (plan 4.26) through the real host: who writes a setup's deployment files
/// follows the configured Anthropic key and nothing a user can set. The per-project switch the
/// Troubleshoot page wrote is gone from the API, and the selector takes no choice: an old client's
/// <c>useAi</c> is not a field of the request any more, so it is ignored.
/// </summary>
public sealed class DeploymentFileWriterWiringTests : IClassFixture<DeployAIWebApplicationFactory>
{
    private static readonly DeploymentPlanPart[] SplitOriginParts =
    [
        new("website", "vercel", RootDirectory: "client", Framework: "angular"),
        new("server", "railway", RootDirectory: "server", Framework: "dotnet")
    ];

    private readonly DeployAIWebApplicationFactory _factory;

    public DeploymentFileWriterWiringTests(DeployAIWebApplicationFactory factory) => _factory = factory;

    [Fact]
    public async Task AConfiguredKey_MeansClaudeWritesTheFiles()
    {
        using var app = Host(apiKey: "sk-test");
        using var scope = app.Services.CreateScope();
        var selector = scope.ServiceProvider.GetRequiredService<IDeploymentFileGeneratorSelector>();

        var selection = await selector.SelectAsync(SplitOriginParts, reportActivity: null);

        Assert.Equal(DeploymentFileGeneratorSelector.AiMode, selection.Mode);
    }

    [Fact]
    public async Task NoKey_MeansTheTemplatesWriteTheFiles()
    {
        using var app = Host(apiKey: "");
        using var scope = app.Services.CreateScope();
        var selector = scope.ServiceProvider.GetRequiredService<IDeploymentFileGeneratorSelector>();

        var selection = await selector.SelectAsync(SplitOriginParts, reportActivity: null);

        Assert.Equal(DeploymentFileGeneratorSelector.TemplateMode, selection.Mode);
    }

    [Fact]
    public async Task TheProjectAiSwitch_IsNoLongerServed_AndAnOldClientsWriteStoresNothing()
    {
        using var app = Host(apiKey: "sk-test");
        var (client, userId) = await SeedUserAsync(app);
        var projectId = await SeedProjectAsync(app, userId);

        var read = await client.GetAsync($"/api/projects/{projectId}/settings/ai-setup");
        var write = await client.PutAsJsonAsync($"/api/projects/{projectId}/settings/ai-setup", new { enabled = false });

        Assert.Equal(HttpStatusCode.NotFound, read.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, write.StatusCode);
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
        var project = await db.Projects.AsNoTracking().SingleAsync(p => p.Id == projectId);
        Assert.DoesNotContain("aiSetupEnabled", project.DeploymentSetupJson ?? string.Empty);
    }

    private WebApplicationFactory<Program> Host(string apiKey) =>
        _factory.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
            services.PostConfigure<AnthropicOptions>(options => options.ApiKey = apiKey)));

    private static async Task<Guid> SeedProjectAsync(WebApplicationFactory<Program> app, Guid userId)
    {
        var projectId = Guid.NewGuid();
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
        db.Projects.Add(new Project
        {
            Id = projectId, UserId = userId, Name = "Shop", GitHubRepoFullName = "acme/shop", DefaultBranch = "main",
            CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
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
}
