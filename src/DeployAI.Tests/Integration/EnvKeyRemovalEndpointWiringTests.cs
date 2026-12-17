using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using DeployAI.Api.Services.AppModel;
using DeployAI.Core.AppSpec;
using DeployAI.Core.Deployments;
using DeployAI.Core.Providers;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.Auth;
using DeployAI.Tests.Services.AppModel;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;

namespace DeployAI.Tests.Integration;

/// <summary>
/// Plan item 3.24 through the real container: the env writer the application resolves carries the real
/// removal consent store, so a key a deploy stops binding shows up under
/// <c>/api/projects/{id}/removals</c> as an <c>env-key</c> the user can approve. Only Coolify is faked,
/// at the provider seams.
/// </summary>
public sealed class EnvKeyRemovalEndpointWiringTests : IClassFixture<DeployAIWebApplicationFactory>
{
    private const string App = "app-api";

    private readonly DeployAIWebApplicationFactory _factory;

    public EnvKeyRemovalEndpointWiringTests(DeployAIWebApplicationFactory factory) => _factory = factory;

    [Fact]
    public async Task AKeyTheWriterStopsBinding_IsListedAsAnEnvKeyRemoval_AndCanBeApproved()
    {
        var management = new ServiceEnvironmentWriterTests.RecordingManagement();
        management.Existing[App] = [new ProviderEnvVar("env-old", "OLD_KEY", "old-value", "plain", [], false)];

        var live = new Mock<IDeploymentProvider>();
        live.As<IProviderAppReconciler>()
            .Setup(r => r.ReadLiveStateAsync(It.IsAny<ProviderCredentials>(), It.IsAny<LiveStateRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProviderCredentials _, LiveStateRequest request, CancellationToken _) => new ProviderLiveState(
                request.Applications.Select(a => new LiveApplication(a.Id, LiveReadState.Found, null, ["https://api.example.com"], 8080,
                    a.Id, "proj-1", "env-1", "server-1", "dest-1")).ToList(),
                []));
        var providers = new Mock<IProviderFactory>();
        providers.Setup(p => p.GetProvider(ProviderNameValues.Coolify)).Returns(live.Object);
        var managementFactory = new Mock<IProviderManagementFactory>();
        managementFactory.Setup(f => f.GetManagement(ProviderNameValues.Coolify)).Returns(management);

        using var app = _factory.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.RemoveAll<IProviderFactory>();
            services.AddSingleton(providers.Object);
            services.RemoveAll<IProviderManagementFactory>();
            services.AddSingleton(managementFactory.Object);
        }));

        var seed = await SeedAsync(app.Services);

        ServiceEnvWriteResult result;
        using (var scope = app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
            var project = await db.Projects.FindAsync(seed.ProjectId);
            var target = await db.DeployTargets.FindAsync(seed.TargetId);
            var deployment = await db.Deployments.FindAsync(seed.DeploymentId);
            result = await scope.ServiceProvider.GetRequiredService<IServiceEnvironmentWriter>()
                .WriteAsync(project!, target!, deployment!, new ProviderCredentials("coolify-token"), CancellationToken.None);
        }

        Assert.True(result.Wrote, string.Join("\n", result.LogLines));
        Assert.Empty(management.Deleted);

        string accessToken;
        using (var scope = app.Services.CreateScope())
        {
            accessToken = scope.ServiceProvider.GetRequiredService<IJwtTokenService>()
                .CreateTokenPair(seed.UserId, $"user-{seed.UserId:N}").AccessToken;
        }

        var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        var listed = await client.GetAsync($"/api/projects/{seed.ProjectId}/removals");
        Assert.Equal(HttpStatusCode.OK, listed.StatusCode);
        string id;
        using (var body = JsonDocument.Parse(await listed.Content.ReadAsStringAsync()))
        {
            var removal = Assert.Single(body.RootElement.GetProperty("removals").EnumerateArray());
            Assert.Equal("OLD_KEY", removal.GetProperty("subject").GetString());
            Assert.Equal("env-key", removal.GetProperty("kind").GetString());
            Assert.Equal("proposed", removal.GetProperty("status").GetString());
            Assert.DoesNotContain("old-value", removal.GetRawText(), StringComparison.Ordinal);
            id = removal.GetProperty("id").GetString()!;
        }

        var approved = await client.PostAsync($"/api/projects/{seed.ProjectId}/removals/{id}/approve", null);
        Assert.Equal(HttpStatusCode.OK, approved.StatusCode);
        Assert.Empty(management.Deleted);
    }

    private static async Task<Seeded> SeedAsync(IServiceProvider services)
    {
        var now = DateTimeOffset.UtcNow;
        var userId = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        var serviceId = Guid.NewGuid();
        var targetId = Guid.NewGuid();
        var deploymentId = Guid.NewGuid();

        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
        db.Users.Add(new User
        {
            Id = userId,
            GitHubId = Random.Shared.NextInt64(1, long.MaxValue),
            GitHubLogin = $"user-{userId:N}",
            GitHubTokenEncrypted = [],
            CreatedAt = now,
            UpdatedAt = now
        });
        db.Projects.Add(new Project
        {
            Id = projectId, UserId = userId, Name = "Shop", GitHubRepoFullName = "acme/shop", DefaultBranch = "main",
            CreatedAt = now, UpdatedAt = now
        });
        db.Services.Add(new Service
        {
            Id = serviceId, ProjectId = projectId, Name = "api", Kind = "web", UnitPath = "server", CreatedAt = now, UpdatedAt = now,
            EnvBindingsJson = StoredBindings.Serialize(
                [new EnvBinding("OLD_KEY", ValueSource.Literal, "x", BuildTime: false, Secret: false, Why: "an earlier deploy bound it")])
        });
        db.DeployTargets.Add(new DeployTarget
        {
            Id = targetId, ProjectId = projectId, ProviderName = ProviderNameValues.Coolify, CredentialId = Guid.NewGuid(),
            ProviderProjectId = App, ServiceId = serviceId, CreatedAt = now,
            ConfigJson = new DeployTargetConfig { Role = DeploymentPartRoles.Server, Framework = "dotnet", RootDirectory = "server" }.ToJson()
        });
        db.Deployments.Add(new Deployment { Id = deploymentId, ProjectId = projectId, Branch = "main", GitCommitSha = "abc123", CreatedAt = now });
        await db.SaveChangesAsync();
        return new Seeded(userId, projectId, targetId, deploymentId);
    }

    private sealed record Seeded(Guid UserId, Guid ProjectId, Guid TargetId, Guid DeploymentId);
}
