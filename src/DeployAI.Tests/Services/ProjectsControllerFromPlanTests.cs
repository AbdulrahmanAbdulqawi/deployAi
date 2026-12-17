using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using DeployAI.Api.Services;
using DeployAI.Core.Deployments;
using DeployAI.Core.Providers;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.Auth;
using DeployAI.Tests.Integration;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;

namespace DeployAI.Tests.Services;

/// <summary>
/// <c>POST /api/projects/from-plan</c> stores the detected unit each part was planned from (plan item
/// 1.33), through the real controller, binding and authentication.
/// </summary>
/// <remarks>
/// A wizard-created project used to be born unbound, and its first deploy guessed a binding from the
/// stored folders. The guess runs the 1.14 fallback rules, which can settle on a different unit from
/// the one the plan — and the Coolify app's creation — were built from, and once bound that guess
/// outranks a later exact match. The wizard already knows the answer; it is sent on the part and kept.
/// </remarks>
public sealed class ProjectsControllerFromPlanTests : IClassFixture<DeployAIWebApplicationFactory>
{
    private readonly WebApplicationFactory<Program> _app;

    public ProjectsControllerFromPlanTests(DeployAIWebApplicationFactory factory)
    {
        // A Coolify server target makes creation detect the repo's databases, which would read GitHub.
        var provisioning = new Mock<IRailwayDatabaseProvisioningService>();
        _app = factory.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.RemoveAll<IRailwayDatabaseProvisioningService>();
            services.AddSingleton(provisioning.Object);
        }));
    }

    [Fact]
    public async Task ADetectionUnitPathOnTheServerPart_IsStoredOnTheServerTarget()
    {
        var configs = await CreateFromPlanAsync(serverUnitPath: "backend/src/Api", websiteUnitPath: "web");

        Assert.Equal("backend/src/Api", configs["server"].DetectionUnitPath);
        Assert.Equal("web", configs["website"].DetectionUnitPath);
    }

    [Fact]
    public async Task ADetectionUnitPath_IsStoredInDetectionsPathForm()
    {
        var configs = await CreateFromPlanAsync(serverUnitPath: "./backend\\src/Api/", websiteUnitPath: "");

        Assert.Equal("backend/src/Api", configs["server"].DetectionUnitPath);
        // The empty string is the repository root, a real binding — not "unbound".
        Assert.Equal("", configs["website"].DetectionUnitPath);
    }

    [Theory]
    [InlineData("../x")]
    [InlineData("backend/../../etc")]
    [InlineData("backend\0/Api")]
    public async Task ADetectionUnitPathThatLeavesTheRepositoryOrIsNotAPath_IsStoredAsNull(string unitPath)
    {
        var configs = await CreateFromPlanAsync(serverUnitPath: unitPath, websiteUnitPath: null);

        Assert.Null(configs["server"].DetectionUnitPath);
    }

    [Fact]
    public async Task NoDetectionUnitPath_LeavesTheTargetsUnbound_AsBefore()
    {
        var configs = await CreateFromPlanAsync(serverUnitPath: null, websiteUnitPath: null);

        Assert.Null(configs["server"].DetectionUnitPath);
        Assert.Null(configs["website"].DetectionUnitPath);
        Assert.Equal("backend", configs["server"].RootDirectory);
        Assert.Equal("web", configs["website"].RootDirectory);
    }

    /// <summary>
    /// Applyat (2026-12-10): the wizard asked for an API app on a compose plan, the only answer was the
    /// compose app itself, and the project was created with a second, compose-less target deploying the
    /// same application — which the server steps then treated as a Dockerfile app. Refused, not dropped:
    /// a client sending it has a plan the user did not see.
    /// </summary>
    [Fact]
    public async Task AnotherPartOnTheComposeApp_IsRefused_AndNothingIsCreated()
    {
        var (response, userId) = await PostFromPlanAsync(null, null, (website, server) =>
        {
            website["composeFileLocation"] = "/docker-compose.yml";
            server["providerProjectId"] = website["providerProjectId"];
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("compose_app_shared", await response.Content.ReadAsStringAsync());
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
        Assert.False(await db.Projects.AnyAsync(p => p.UserId == userId));
    }

    [Fact]
    public async Task AComposeAppAndASeparateServerApp_AreBothCreated()
    {
        var (response, _) = await PostFromPlanAsync(null, null, (website, _) =>
            website["composeFileLocation"] = "/docker-compose.yml");

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    private async Task<Dictionary<string, DeployTargetConfig>> CreateFromPlanAsync(
        string? serverUnitPath,
        string? websiteUnitPath)
    {
        var (response, userId) = await PostFromPlanAsync(serverUnitPath, websiteUnitPath, null);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        using (var scope = _app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
            var targets = await db.DeployTargets.AsNoTracking()
                .Where(t => t.Project.UserId == userId)
                .ToListAsync();
            return targets
                .Select(t => DeployTargetConfig.Parse(t.ConfigJson))
                .ToDictionary(c => c.Role!, c => c);
        }
    }

    private async Task<(HttpResponseMessage Response, Guid UserId)> PostFromPlanAsync(
        string? serverUnitPath,
        string? websiteUnitPath,
        Action<Dictionary<string, object?>, Dictionary<string, object?>>? shape)
    {
        var userId = Guid.NewGuid();
        var credentialId = Guid.NewGuid();
        using (var scope = _app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
            db.Users.Add(new User
            {
                Id = userId,
                GitHubId = Random.Shared.NextInt64(1, long.MaxValue),
                GitHubLogin = $"user-{userId:N}",
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            });
            db.ProviderCredentials.Add(new ProviderCredential
            {
                Id = credentialId,
                UserId = userId,
                ProviderName = ProviderNameValues.Coolify,
                Label = "Default",
                TokenEncrypted = [1, 2, 3],
                CreatedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }

        string accessToken;
        using (var scope = _app.Services.CreateScope())
        {
            accessToken = scope.ServiceProvider.GetRequiredService<IJwtTokenService>()
                .CreateTokenPair(userId, $"user-{userId:N}").AccessToken;
        }

        var client = _app.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        // Exactly the wizard's shape: a field it does not send is absent, not null.
        var website = new Dictionary<string, object?>
        {
            ["role"] = "website",
            ["providerName"] = ProviderNameValues.Coolify,
            ["credentialId"] = credentialId,
            ["providerProjectId"] = $"web-{Guid.NewGuid():N}",
            ["rootDirectory"] = "web",
            ["framework"] = "vite",
        };
        var server = new Dictionary<string, object?>
        {
            ["role"] = "server",
            ["providerName"] = ProviderNameValues.Coolify,
            ["credentialId"] = credentialId,
            ["providerProjectId"] = $"api-{Guid.NewGuid():N}",
            ["rootDirectory"] = "backend",
            ["serviceDirectory"] = "backend/src/Api",
            ["framework"] = "dotnet",
        };
        if (websiteUnitPath is not null)
            website["detectionUnitPath"] = websiteUnitPath;
        if (serverUnitPath is not null)
            server["detectionUnitPath"] = serverUnitPath;
        shape?.Invoke(website, server);

        var response = await client.PostAsJsonAsync("/api/projects/from-plan", new
        {
            name = "Bound app",
            githubRepoFullName = $"tester/bound-{Guid.NewGuid():N}",
            defaultBranch = "main",
            parts = new[] { website, server }
        });

        return (response, userId);
    }
}
