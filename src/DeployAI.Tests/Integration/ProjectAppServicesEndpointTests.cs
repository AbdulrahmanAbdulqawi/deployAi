using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using DeployAI.Core.AppSpec;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.Auth;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DeployAI.Tests.Integration;

/// <summary>
/// <c>/api/projects/{id}/app-services</c> through the real controller, binding, authentication and
/// database (plan item 3.12): a declared worker or cron job runs only once the user confirms it, and a
/// public server can be made private by the user.
/// </summary>
public sealed class ProjectAppServicesEndpointTests : IClassFixture<DeployAIWebApplicationFactory>
{
    private const string ServerConfig = """{"role":"server","rootDirectory":"api","detectionUnitPath":"api"}""";
    private const string WebsiteConfig = """{"role":"website","rootDirectory":"client","detectionUnitPath":"client","outputDirectory":"dist","framework":"hugo"}""";

    private readonly WebApplicationFactory<Program> _app;

    public ProjectAppServicesEndpointTests(DeployAIWebApplicationFactory factory) => _app = factory;

    [Fact]
    public async Task List_ReturnsEveryService_WithItsKindOriginAndConfirmation()
    {
        var seed = await SeedAsync();

        var response = await seed.Client.GetAsync($"/api/projects/{seed.ProjectId}/app-services");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var services = body.RootElement.GetProperty("services").EnumerateArray().ToList();
        Assert.Equal(4, services.Count);

        var api = services.Single(s => s.GetProperty("name").GetString() == "api");
        Assert.Equal(seed.ApiId.ToString(), api.GetProperty("id").GetString());
        Assert.Equal("web", api.GetProperty("kind").GetString());
        Assert.Equal("detected", api.GetProperty("kindSetBy").GetString());
        Assert.Equal("target", api.GetProperty("origin").GetString());
        Assert.Equal("api", api.GetProperty("unitPath").GetString());
        Assert.True(api.GetProperty("confirmed").GetBoolean());
        Assert.Equal(seed.ApiTargetId.ToString(), api.GetProperty("instanceTargetId").GetString());

        var worker = services.Single(s => s.GetProperty("name").GetString() == "worker");
        Assert.Equal("worker", worker.GetProperty("kind").GetString());
        Assert.Equal("declared", worker.GetProperty("origin").GetString());
        Assert.Equal("worker", worker.GetProperty("processName").GetString());
        Assert.Equal("node worker.js", worker.GetProperty("startCommand").GetString());
        Assert.False(worker.GetProperty("confirmed").GetBoolean());
        Assert.Equal(JsonValueKind.Null, worker.GetProperty("instanceTargetId").ValueKind);

        var cron = services.Single(s => s.GetProperty("name").GetString() == "nightly");
        Assert.Equal("cron", cron.GetProperty("kind").GetString());
        Assert.Equal("0 3 * * *", cron.GetProperty("cronSchedule").GetString());
    }

    [Fact]
    public async Task Confirm_ThenUnconfirm_SetsAndClearsIt_AndDeletesNothing()
    {
        var seed = await SeedAsync();

        var confirm = await seed.Client.PostAsync($"/api/projects/{seed.ProjectId}/app-services/{seed.WorkerId}/confirm", null);
        Assert.Equal(HttpStatusCode.OK, confirm.StatusCode);
        using (var body = JsonDocument.Parse(await confirm.Content.ReadAsStringAsync()))
        {
            Assert.Equal(seed.WorkerId.ToString(), body.RootElement.GetProperty("id").GetString());
            Assert.True(body.RootElement.GetProperty("confirmed").GetBoolean());
        }

        Assert.NotNull((await ReadServiceAsync(seed.WorkerId)).ConfirmedAt);

        var unconfirm = await seed.Client.PostAsync($"/api/projects/{seed.ProjectId}/app-services/{seed.WorkerId}/unconfirm", null);
        Assert.Equal(HttpStatusCode.OK, unconfirm.StatusCode);
        using (var body = JsonDocument.Parse(await unconfirm.Content.ReadAsStringAsync()))
        {
            Assert.False(body.RootElement.GetProperty("service").GetProperty("confirmed").GetBoolean());
            Assert.Contains("Nothing was deleted", body.RootElement.GetProperty("message").GetString());
        }

        var stored = await ReadServiceAsync(seed.WorkerId);
        Assert.Null(stored.ConfirmedAt);
        Assert.Equal("node worker.js", stored.StartCommand);
    }

    [Fact]
    public async Task PutKind_MakesAServerPrivate_AndBackToItsDetectedKindClearsTheChoice()
    {
        var seed = await SeedAsync();

        var makePrivate = await seed.Client.PutAsJsonAsync(
            $"/api/projects/{seed.ProjectId}/app-services/{seed.ApiId}/kind", new { kind = "private" });
        Assert.Equal(HttpStatusCode.OK, makePrivate.StatusCode);
        using (var body = JsonDocument.Parse(await makePrivate.Content.ReadAsStringAsync()))
        {
            Assert.Equal("private", body.RootElement.GetProperty("kind").GetString());
            Assert.Equal("user", body.RootElement.GetProperty("kindSetBy").GetString());
        }

        var stored = await ReadServiceAsync(seed.ApiId);
        Assert.Equal(ServiceKindValues.Private, stored.Kind);
        Assert.Equal(ServiceKindValues.Private, stored.UserKind);

        var back = await seed.Client.PutAsJsonAsync(
            $"/api/projects/{seed.ProjectId}/app-services/{seed.ApiId}/kind", new { kind = "web" });
        Assert.Equal(HttpStatusCode.OK, back.StatusCode);
        using (var body = JsonDocument.Parse(await back.Content.ReadAsStringAsync()))
            Assert.Equal("detected", body.RootElement.GetProperty("kindSetBy").GetString());

        stored = await ReadServiceAsync(seed.ApiId);
        Assert.Equal(ServiceKindValues.Web, stored.Kind);
        Assert.Null(stored.UserKind);
    }

    /// <summary>
    /// A notice that DeployAt changed the user's kind (D-F) answers a choice the user has now made again;
    /// left in place it would go on explaining a change the user has already responded to.
    /// </summary>
    [Fact]
    public async Task PutKind_ClearsTheNoticeThatDeployAtChangedTheUsersKind()
    {
        var seed = await SeedAsync();
        using (var scope = _app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
            var api = await db.Services.SingleAsync(s => s.Id == seed.ApiId);
            api.KindNotice = "api was private; DeployAt cleared it.";
            await db.SaveChangesAsync();
        }

        var put = await seed.Client.PutAsJsonAsync(
            $"/api/projects/{seed.ProjectId}/app-services/{seed.ApiId}/kind", new { kind = "private" });

        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        using (var body = JsonDocument.Parse(await put.Content.ReadAsStringAsync()))
            Assert.Equal(JsonValueKind.Null, body.RootElement.GetProperty("kindNotice").ValueKind);
        Assert.Null((await ReadServiceAsync(seed.ApiId)).KindNotice);
    }

    [Theory]
    [InlineData("worker", "web", "declaration")]
    [InlineData("api", "worker", "public or private")]
    [InlineData("api", "cron", "public or private")]
    [InlineData("web", "private", "website")]
    [InlineData("api", "banana", "public or private")]
    public async Task PutKind_RefusesEverythingButWebAndPrivateOnAServer(string serviceName, string kind, string messagePart)
    {
        var seed = await SeedAsync();
        var serviceId = seed.IdOf(serviceName);
        var before = await ReadServiceAsync(serviceId);

        var response = await seed.Client.PutAsJsonAsync(
            $"/api/projects/{seed.ProjectId}/app-services/{serviceId}/kind", new { kind });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Contains(messagePart, body.RootElement.GetProperty("error").GetProperty("message").GetString());
        var after = await ReadServiceAsync(serviceId);
        Assert.Equal(before.Kind, after.Kind);
        Assert.Equal(before.UserKind, after.UserKind);
    }

    [Fact]
    public async Task AnotherUsersProject_IsNotFound_ForEveryVerb()
    {
        var seed = await SeedAsync();
        var other = await SeedAsync();
        var root = $"/api/projects/{seed.ProjectId}/app-services";

        var responses = new[]
        {
            await other.Client.GetAsync(root),
            await other.Client.PostAsync($"{root}/{seed.WorkerId}/confirm", null),
            await other.Client.PostAsync($"{root}/{seed.WorkerId}/unconfirm", null),
            await other.Client.PutAsJsonAsync($"{root}/{seed.ApiId}/kind", new { kind = "private" })
        };

        Assert.All(responses, r => Assert.Equal(HttpStatusCode.NotFound, r.StatusCode));
        Assert.Null((await ReadServiceAsync(seed.WorkerId)).ConfirmedAt);
        Assert.Null((await ReadServiceAsync(seed.ApiId)).UserKind);
    }

    [Fact]
    public async Task AServiceOfAnotherProject_IsNotFound()
    {
        var seed = await SeedAsync();
        var other = await SeedAsync();

        var response = await seed.Client.PostAsync($"/api/projects/{seed.ProjectId}/app-services/{other.WorkerId}/confirm", null);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Null((await ReadServiceAsync(other.WorkerId)).ConfirmedAt);
    }

    private async Task<Service> ReadServiceAsync(Guid id)
    {
        using var scope = _app.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<DeployAIDbContext>()
            .Services.AsNoTracking().SingleAsync(s => s.Id == id);
    }

    private async Task<Seeded> SeedAsync()
    {
        var userId = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        Service NewService(string name, string kind, string origin, string unitPath) => new()
        {
            Id = Guid.NewGuid(), ProjectId = projectId, Name = name, Kind = kind, Origin = origin,
            UnitPath = unitPath, CreatedAt = now, UpdatedAt = now
        };

        var api = NewService("api", ServiceKindValues.Web, Service.Origins.Target, "api");
        api.ConfirmedAt = now;
        var web = NewService("web", ServiceKindValues.Static, Service.Origins.Target, "client");
        web.ConfirmedAt = now;
        var worker = NewService("worker", ServiceKindValues.Worker, Service.Origins.Declared, "api");
        worker.ProcessName = "worker";
        worker.StartCommand = "node worker.js";
        var cron = NewService("nightly", ServiceKindValues.Cron, Service.Origins.Declared, "api");
        cron.ProcessName = "nightly";
        cron.StartCommand = "node jobs/nightly.js";
        cron.CronSchedule = "0 3 * * *";
        var apiTargetId = Guid.NewGuid();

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
            db.Services.AddRange(api, web, worker, cron);
            db.DeployTargets.Add(Target(apiTargetId, projectId, ServerConfig, api.Id, now));
            db.DeployTargets.Add(Target(Guid.NewGuid(), projectId, WebsiteConfig, web.Id, now));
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
        return new Seeded(client, projectId, api.Id, web.Id, worker.Id, cron.Id, apiTargetId);
    }

    private static DeployTarget Target(Guid id, Guid projectId, string config, Guid serviceId, DateTimeOffset now) => new()
    {
        Id = id,
        ProjectId = projectId,
        ProviderName = "coolify",
        CredentialId = Guid.NewGuid(),
        ProviderProjectId = $"app-{Guid.NewGuid():N}",
        ConfigJson = config,
        ServiceId = serviceId,
        CreatedAt = now
    };

    private sealed record Seeded(HttpClient Client, Guid ProjectId, Guid ApiId, Guid WebId, Guid WorkerId, Guid CronId, Guid ApiTargetId)
    {
        public Guid IdOf(string name) => name switch
        {
            "api" => ApiId,
            "web" => WebId,
            "worker" => WorkerId,
            "nightly" => CronId,
            _ => throw new ArgumentOutOfRangeException(nameof(name))
        };
    }
}
