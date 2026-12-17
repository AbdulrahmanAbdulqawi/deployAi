using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using DeployAI.Api.Services;
using DeployAI.Core.AppSpec;
using DeployAI.Core.Providers;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.Auth;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;

namespace DeployAI.Tests.Integration;

/// <summary>
/// <c>/api/projects/{id}/datastores</c> through the real controller, DI registration, authentication and
/// database (plan item 3.37): the user sees the databases the repository declares and the ones they added,
/// adds one, and asks for one to run, which is created on Coolify at once rather than at the next deploy.
/// </summary>
/// <remarks>
/// The provider is a fake implementing <see cref="IProviderDatastoreProvisioning"/>: CI cannot call a real
/// Coolify, and the request it would send is pinned by <c>DatastoreProvisioningCoolifyBoundaryTests</c>.
/// </remarks>
public sealed class ProjectDatastoresEndpointTests : IClassFixture<DeployAIWebApplicationFactory>
{
    private readonly WebApplicationFactory<Program> _app;
    private readonly List<(DatastoreEngine Engine, string? Name, string? Version)> _ensured = [];

    public ProjectDatastoresEndpointTests(DeployAIWebApplicationFactory factory)
    {
        var provider = new Mock<IDeploymentProvider>();
        provider.As<IProviderDatastoreProvisioning>()
            .Setup(p => p.EnsureDatastoreAsync(It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<DatastoreEngine>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProviderCredentials _, string _, DatastoreEngine engine, string? name, string? version, CancellationToken _) =>
            {
                lock (_ensured)
                    _ensured.Add((engine, name, version));
                return new ProvisionedDatabaseService($"db-{name}", name ?? "db", "proj-1", "env-1");
            });
        var factoryMock = new Mock<IProviderFactory>();
        factoryMock.Setup(f => f.GetProvider(It.IsAny<string>())).Returns(provider.Object);
        var tokens = new Mock<IProviderCredentialTokenService>();
        tokens.Setup(t => t.GetTokenAsync(It.IsAny<ProviderCredential>(), It.IsAny<CancellationToken>())).ReturnsAsync("coolify-token");

        _app = factory.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.RemoveAll<IProviderFactory>();
            services.AddSingleton(factoryMock.Object);
            services.RemoveAll<IProviderCredentialTokenService>();
            services.AddSingleton(tokens.Object);
        }));
    }

    [Fact]
    public async Task Get_ListsADeclaredRowAndAUserRow_WithCanProvision()
    {
        var seed = await SeedAsync(coolify: true);

        var response = await seed.Client.GetAsync($"/api/projects/{seed.ProjectId}/datastores");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = body.RootElement;
        Assert.True(root.GetProperty("canProvision").GetBoolean());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("reason").ValueKind);
        var rows = root.GetProperty("datastores").EnumerateArray().ToList();
        Assert.Equal(2, rows.Count);
        var declared = rows.Single(r => r.GetProperty("name").GetString() == "db");
        Assert.Equal(seed.DeclaredId.ToString(), declared.GetProperty("id").GetString());
        Assert.Equal("mysql", declared.GetProperty("engine").GetString());
        Assert.Equal("8.4", declared.GetProperty("version").GetString());
        Assert.Equal("declared", declared.GetProperty("origin").GetString());
        Assert.Equal("docker-compose.yml", declared.GetProperty("declaredIn").GetString());
        Assert.False(declared.GetProperty("requested").GetBoolean());
        Assert.False(declared.GetProperty("provisioned").GetBoolean());
        Assert.Equal(JsonValueKind.Null, declared.GetProperty("deployTargetId").ValueKind);
        var user = rows.Single(r => r.GetProperty("name").GetString() == "cache");
        Assert.Equal("user", user.GetProperty("origin").GetString());
        Assert.True(user.GetProperty("requested").GetBoolean());
    }

    [Fact]
    public async Task Post_MySql_CreatesARequestedUserRow()
    {
        var seed = await SeedAsync(coolify: true);

        var response = await seed.Client.PostAsJsonAsync($"/api/projects/{seed.ProjectId}/datastores",
            new { engine = "mysql", version = "8.4", name = "Orders" });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var id = Guid.Parse(body.RootElement.GetProperty("id").GetString()!);
        Assert.Equal("orders", body.RootElement.GetProperty("name").GetString());
        Assert.Equal("mysql", body.RootElement.GetProperty("engine").GetString());
        Assert.Equal("user", body.RootElement.GetProperty("origin").GetString());
        Assert.True(body.RootElement.GetProperty("requested").GetBoolean());
        Assert.False(body.RootElement.GetProperty("provisioned").GetBoolean());
        var stored = await ReadAsync(id);
        Assert.Equal(DatastoreEngineValues.MySql, stored.Engine);
        Assert.NotNull(stored.RequestedAt);
        // Adding records the request; the database is made by the next deploy or a request, never here.
        Assert.Empty(_ensured);
    }

    [Fact]
    public async Task Post_AnUnknownEngine_Is400_AndRecordsNothing()
    {
        var seed = await SeedAsync(coolify: true);

        var response = await seed.Client.PostAsJsonAsync($"/api/projects/{seed.ProjectId}/datastores", new { engine = "oracle" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("invalid_datastore", await response.Content.ReadAsStringAsync());
        Assert.Equal(2, await CountAsync(seed.ProjectId));
    }

    [Fact]
    public async Task AProjectWithoutCoolify_CannotProvision_AndPostIs409()
    {
        var seed = await SeedAsync(coolify: false);

        using (var body = JsonDocument.Parse(await seed.Client.GetStringAsync($"/api/projects/{seed.ProjectId}/datastores")))
        {
            Assert.False(body.RootElement.GetProperty("canProvision").GetBoolean());
            Assert.Equal("This app has no server on Coolify.", body.RootElement.GetProperty("reason").GetString());
        }

        var response = await seed.Client.PostAsJsonAsync($"/api/projects/{seed.ProjectId}/datastores", new { engine = "mysql" });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("datastores_need_coolify", await response.Content.ReadAsStringAsync());
        Assert.Equal(2, await CountAsync(seed.ProjectId));

        // Requesting one is refused the same way: a row left requested with no server to run it would lie.
        var request = await seed.Client.PostAsync($"/api/projects/{seed.ProjectId}/datastores/{seed.DeclaredId}/request", null);

        Assert.Equal(HttpStatusCode.Conflict, request.StatusCode);
        Assert.Contains("datastores_need_coolify", await request.Content.ReadAsStringAsync());
        using var after = JsonDocument.Parse(await seed.Client.GetStringAsync($"/api/projects/{seed.ProjectId}/datastores"));
        var declared = after.RootElement.GetProperty("datastores").EnumerateArray()
            .Single(d => d.GetProperty("id").GetString() == seed.DeclaredId.ToString());
        Assert.False(declared.GetProperty("requested").GetBoolean());
    }

    [Fact]
    public async Task Request_ProvisionsAtOnce_ReturnsTheCreatedLine_AndSetsProvisioned()
    {
        var seed = await SeedAsync(coolify: true);

        var response = await seed.Client.PostAsync($"/api/projects/{seed.ProjectId}/datastores/{seed.DeclaredId}/request", null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var datastore = body.RootElement.GetProperty("datastore");
        Assert.Equal(seed.DeclaredId.ToString(), datastore.GetProperty("id").GetString());
        Assert.True(datastore.GetProperty("requested").GetBoolean());
        Assert.True(datastore.GetProperty("provisioned").GetBoolean());
        Assert.NotEqual(JsonValueKind.Null, datastore.GetProperty("deployTargetId").ValueKind);
        var lines = body.RootElement.GetProperty("lines").EnumerateArray().Select(l => l.GetString()).ToList();
        Assert.Contains("Created the MySQL database 'db' (version 8.4) on Coolify.", lines);
        Assert.Contains((DatastoreEngine.MySql, "db", "8.4"), _ensured);
        var stored = await ReadAsync(seed.DeclaredId);
        Assert.NotNull(stored.RequestedAt);
        Assert.NotNull(stored.DeployTargetId);
    }

    [Fact]
    public async Task AnotherUsersProject_IsNotFound_ForEveryEndpoint()
    {
        var owner = await SeedAsync(coolify: true);
        var other = await SeedAsync(coolify: true);

        Assert.Equal(HttpStatusCode.NotFound, (await other.Client.GetAsync($"/api/projects/{owner.ProjectId}/datastores")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await other.Client.PostAsJsonAsync($"/api/projects/{owner.ProjectId}/datastores", new { engine = "mysql" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await other.Client.PostAsync($"/api/projects/{owner.ProjectId}/datastores/{owner.DeclaredId}/request", null)).StatusCode);
        // The other user's own project with this row's id: still not theirs.
        Assert.Equal(HttpStatusCode.NotFound,
            (await other.Client.PostAsync($"/api/projects/{other.ProjectId}/datastores/{owner.DeclaredId}/request", null)).StatusCode);
        Assert.Null((await ReadAsync(owner.DeclaredId)).RequestedAt);
        Assert.Equal(2, await CountAsync(owner.ProjectId));
        Assert.Empty(_ensured);
    }

    private async Task<Datastore> ReadAsync(Guid id)
    {
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
        return await db.Datastores.AsNoTracking().SingleAsync(d => d.Id == id);
    }

    private async Task<int> CountAsync(Guid projectId)
    {
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
        return await db.Datastores.CountAsync(d => d.ProjectId == projectId);
    }

    private async Task<Seeded> SeedAsync(bool coolify)
    {
        var userId = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        var credentialId = Guid.NewGuid();
        var declaredId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var provider = coolify ? ProviderNameValues.Coolify : ProviderNameValues.Railway;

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
            db.ProviderCredentials.Add(new ProviderCredential
            {
                Id = credentialId,
                UserId = userId,
                ProviderName = provider,
                Label = "Default",
                TokenEncrypted = [1, 2, 3],
                CreatedAt = now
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
                Id = Guid.NewGuid(),
                ProjectId = projectId,
                ProviderName = provider,
                CredentialId = credentialId,
                ProviderProjectId = $"app-{Guid.NewGuid():N}",
                ConfigJson = """{"role":"server"}""",
                CreatedAt = now
            });
            db.Datastores.Add(new Datastore
            {
                Id = declaredId,
                ProjectId = projectId,
                Name = "db",
                Engine = DatastoreEngineValues.MySql,
                Version = "8.4",
                Origin = DatastoreOriginValues.Declared,
                DeclaredIn = "docker-compose.yml",
                CreatedAt = now,
                UpdatedAt = now
            });
            db.Datastores.Add(new Datastore
            {
                Id = Guid.NewGuid(),
                ProjectId = projectId,
                Name = "cache",
                Engine = DatastoreEngineValues.Redis,
                Origin = DatastoreOriginValues.User,
                RequestedAt = now,
                CreatedAt = now.AddSeconds(1),
                UpdatedAt = now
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
        return new Seeded(client, projectId, declaredId);
    }

    private sealed record Seeded(HttpClient Client, Guid ProjectId, Guid DeclaredId);
}
