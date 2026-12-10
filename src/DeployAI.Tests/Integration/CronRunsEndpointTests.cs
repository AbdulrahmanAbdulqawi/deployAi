using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using DeployAI.Api.Services;
using DeployAI.Core.AppSpec;
using DeployAI.Core.Providers;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.Auth;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;

namespace DeployAI.Tests.Integration;

/// <summary>
/// <c>GET /api/projects/{id}/app-services/{serviceId}/runs</c> through the real controller,
/// authentication and database (plan item 3.15), with the provider faked at its boundary: a cron job's
/// recent runs are read from the app that runs its code, and "never scheduled" and "could not ask" are
/// different answers.
/// </summary>
public sealed class CronRunsEndpointTests : IClassFixture<DeployAIWebApplicationFactory>
{
    private const string ServerConfig = """{"role":"server","rootDirectory":"api","detectionUnitPath":"api"}""";

    private readonly WebApplicationFactory<Program> _app;
    private readonly Mock<IProviderScheduledTasks> _tasks;

    public CronRunsEndpointTests(DeployAIWebApplicationFactory factory)
    {
        var provider = new Mock<IDeploymentProvider>();
        _tasks = provider.As<IProviderScheduledTasks>();
        var providers = new Mock<IProviderFactory>();
        providers.Setup(p => p.GetProvider(It.IsAny<string>())).Returns(provider.Object);
        var tokens = new Mock<IProviderCredentialTokenService>();
        tokens.Setup(t => t.GetTokenAsync(It.IsAny<ProviderCredential>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("coolify-token");

        _app = factory.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.RemoveAll<IProviderFactory>();
            services.AddSingleton(providers.Object);
            services.RemoveAll<IProviderCredentialTokenService>();
            services.AddSingleton(tokens.Object);
        }));
    }

    [Fact]
    public async Task Found_ReturnsTheRuns_FromTheOwnersApp_WithTakeClampedAndMessagesTruncated()
    {
        var seed = await SeedAsync();
        _tasks.Setup(t => t.ReadRunsAsync(It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ScheduledTaskRunsRead(LiveReadState.Found, null,
            [
                new ScheduledTaskRun(DateTimeOffset.Parse("2026-12-10T03:00:00Z"), DateTimeOffset.Parse("2026-12-10T03:00:05Z"),
                    "success", new string('x', 5000)),
                new ScheduledTaskRun(DateTimeOffset.Parse("2026-12-09T03:00:00Z"), null, "failed", null)
            ]));

        var response = await seed.Client.GetAsync($"/api/projects/{seed.ProjectId}/app-services/{seed.CronId}/runs?take=500");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("found", body.RootElement.GetProperty("state").GetString());
        var runs = body.RootElement.GetProperty("runs").EnumerateArray().ToList();
        Assert.Equal(2, runs.Count);
        Assert.Equal("success", runs[0].GetProperty("status").GetString());
        Assert.Equal(2000, runs[0].GetProperty("message").GetString()!.Length);
        Assert.Equal(JsonValueKind.Null, runs[1].GetProperty("finishedAt").ValueKind);
        _tasks.Verify(t => t.ReadRunsAsync(
            It.Is<ProviderCredentials>(c => c.Token == "coolify-token"), seed.AppUuid, "deployat-nightly", 50,
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ACronWithNoAppToRunIt_IsNotScheduled_WithTheReason()
    {
        var seed = await SeedAsync();

        var response = await seed.Client.GetAsync($"/api/projects/{seed.ProjectId}/app-services/{seed.OrphanCronId}/runs");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("not_scheduled", body.RootElement.GetProperty("state").GetString());
        Assert.False(string.IsNullOrWhiteSpace(body.RootElement.GetProperty("reason").GetString()));
        Assert.Empty(body.RootElement.GetProperty("runs").EnumerateArray());
    }

    [Fact]
    public async Task ATaskTheProviderDoesNotHave_IsNotScheduled()
    {
        var seed = await SeedAsync();
        _tasks.Setup(t => t.ReadRunsAsync(It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ScheduledTaskRunsRead(LiveReadState.NotFound, "no such task", []));

        var response = await seed.Client.GetAsync($"/api/projects/{seed.ProjectId}/app-services/{seed.CronId}/runs");

        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("not_scheduled", body.RootElement.GetProperty("state").GetString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CouldNotRead_IsItsOwnAnswer_WhetherReportedOrThrown(bool throws)
    {
        var seed = await SeedAsync();
        var setup = _tasks.Setup(t => t.ReadRunsAsync(It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<int>(), It.IsAny<CancellationToken>()));
        if (throws)
            setup.ThrowsAsync(new HttpRequestException("token coolify-token rejected"));
        else
            setup.ReturnsAsync(new ScheduledTaskRunsRead(LiveReadState.CouldNotRead, "Coolify answered 500", []));

        var response = await seed.Client.GetAsync($"/api/projects/{seed.ProjectId}/app-services/{seed.CronId}/runs?take=0");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("coolify-token", text);
        using var body = JsonDocument.Parse(text);
        Assert.Equal("could_not_read", body.RootElement.GetProperty("state").GetString());
        Assert.False(string.IsNullOrWhiteSpace(body.RootElement.GetProperty("reason").GetString()));
        _tasks.Verify(t => t.ReadRunsAsync(It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<string>(), 1,
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AWorker_IsABadRequest()
    {
        var seed = await SeedAsync();

        var response = await seed.Client.GetAsync($"/api/projects/{seed.ProjectId}/app-services/{seed.WorkerId}/runs");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task AnotherUsersProject_IsNotFound()
    {
        var seed = await SeedAsync();
        var other = await SeedAsync();

        var response = await other.Client.GetAsync($"/api/projects/{seed.ProjectId}/app-services/{seed.CronId}/runs");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    private async Task<Seeded> SeedAsync()
    {
        var userId = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        var credentialId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var appUuid = $"app-{Guid.NewGuid():N}";
        Service NewService(string name, string kind, string origin, string unitPath) => new()
        {
            Id = Guid.NewGuid(), ProjectId = projectId, Name = name, Kind = kind, Origin = origin,
            UnitPath = unitPath, ConfirmedAt = now, CreatedAt = now, UpdatedAt = now
        };

        var api = NewService("api", ServiceKindValues.Web, Service.Origins.Target, "api");
        var worker = NewService("worker", ServiceKindValues.Worker, Service.Origins.Declared, "api");
        worker.StartCommand = "node worker.js";
        var cron = NewService("nightly", ServiceKindValues.Cron, Service.Origins.Declared, "api");
        cron.StartCommand = "node jobs/nightly.js";
        cron.CronSchedule = "0 3 * * *";
        var orphan = NewService("reports", ServiceKindValues.Cron, Service.Origins.Declared, "jobs");
        orphan.StartCommand = "node reports.js";
        orphan.CronSchedule = "0 4 * * *";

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
                Id = credentialId, UserId = userId, ProviderName = "coolify", TokenEncrypted = [1], IsValid = true
            });
            db.Projects.Add(new Project
            {
                Id = projectId, UserId = userId, Name = "Shop", GitHubRepoFullName = "acme/shop",
                DefaultBranch = "main", CreatedAt = now, UpdatedAt = now
            });
            db.Services.AddRange(api, worker, cron, orphan);
            db.DeployTargets.Add(new DeployTarget
            {
                Id = Guid.NewGuid(), ProjectId = projectId, ProviderName = "coolify", CredentialId = credentialId,
                ProviderProjectId = appUuid, ConfigJson = ServerConfig, ServiceId = api.Id, CreatedAt = now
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
        return new Seeded(client, projectId, cron.Id, orphan.Id, worker.Id, appUuid);
    }

    private sealed record Seeded(HttpClient Client, Guid ProjectId, Guid CronId, Guid OrphanCronId, Guid WorkerId, string AppUuid);
}
