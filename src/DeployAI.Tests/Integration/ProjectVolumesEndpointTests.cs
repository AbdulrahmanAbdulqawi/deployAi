using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using DeployAI.Core.AppSpec;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.Auth;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DeployAI.Tests.Integration;

/// <summary>
/// <c>/api/projects/{id}/volumes</c> through the real controller, authentication and database (plan item
/// 3.42): the user sees the volumes a project's services have, adds one to a server, confirms a declared
/// one, and removes one — which never deletes data on its own.
/// </summary>
/// <remarks>
/// Nothing here calls a provider: the API only records what the next deploy ensures. A volume the provider
/// already created (a stored provider storage id) is never deleted by this endpoint; its data goes only
/// through consent in Removals.
/// </remarks>
public sealed class ProjectVolumesEndpointTests(DeployAIWebApplicationFactory factory) : IClassFixture<DeployAIWebApplicationFactory>
{
    [Fact]
    public async Task Get_AProjectWithNoVolumes_ListsNone_AndCarriesTheWarning()
    {
        var seed = await SeedAsync(withVolumes: false);

        var response = await seed.Client.GetAsync($"/api/projects/{seed.ProjectId}/volumes");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Empty(body.RootElement.GetProperty("volumes").EnumerateArray());
        Assert.Equal(VolumeWarnings.ZeroDowntime, body.RootElement.GetProperty("warning").GetString());
    }

    [Fact]
    public async Task Get_ListsADeclaredAndACreatedVolume_WithTheirState()
    {
        var seed = await SeedAsync(withVolumes: true);

        using var body = JsonDocument.Parse(await seed.Client.GetStringAsync($"/api/projects/{seed.ProjectId}/volumes"));

        var rows = body.RootElement.GetProperty("volumes").EnumerateArray().ToList();
        Assert.Equal(2, rows.Count);
        var declared = rows.Single(r => r.GetProperty("id").GetString() == seed.DeclaredVolumeId.ToString());
        Assert.Equal(seed.ApiServiceId.ToString(), declared.GetProperty("serviceId").GetString());
        Assert.Equal("api", declared.GetProperty("serviceName").GetString());
        Assert.Equal("data", declared.GetProperty("name").GetString());
        Assert.Equal("/var/lib/app", declared.GetProperty("mountPath").GetString());
        Assert.Equal("declared", declared.GetProperty("origin").GetString());
        Assert.Equal("docker-compose.yml", declared.GetProperty("declaredIn").GetString());
        Assert.False(declared.GetProperty("confirmed").GetBoolean());
        Assert.False(declared.GetProperty("removed").GetBoolean());
        Assert.False(declared.GetProperty("created").GetBoolean());
        var created = rows.Single(r => r.GetProperty("id").GetString() == seed.CreatedVolumeId.ToString());
        Assert.True(created.GetProperty("confirmed").GetBoolean());
        Assert.True(created.GetProperty("created").GetBoolean());
    }

    [Fact]
    public async Task Post_OnAServer_CreatesAConfirmedUserVolume()
    {
        var seed = await SeedAsync(withVolumes: false);

        var response = await seed.Client.PostAsJsonAsync($"/api/projects/{seed.ProjectId}/volumes",
            new { serviceId = seed.ApiServiceId, name = "uploads", mountPath = "/app/uploads/" });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var id = Guid.Parse(body.RootElement.GetProperty("id").GetString()!);
        Assert.Equal("/app/uploads", body.RootElement.GetProperty("mountPath").GetString());
        Assert.Equal("user", body.RootElement.GetProperty("origin").GetString());
        Assert.True(body.RootElement.GetProperty("confirmed").GetBoolean());
        Assert.False(body.RootElement.GetProperty("created").GetBoolean());
        var stored = await ReadAsync(id);
        Assert.NotNull(stored);
        Assert.Equal(VolumeOriginValues.User, stored!.Origin);
        Assert.Equal(seed.ApiServiceId, stored.ServiceId);
        Assert.NotNull(stored.ConfirmedAt);
        Assert.Null(stored.ProviderStorageId);
    }

    [Fact]
    public async Task Post_OnAWorker_IsAccepted()
    {
        var seed = await SeedAsync(withVolumes: false);

        var response = await seed.Client.PostAsJsonAsync($"/api/projects/{seed.ProjectId}/volumes",
            new { serviceId = seed.WorkerServiceId, name = "cache", mountPath = "/cache" });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    [Fact]
    public async Task Post_OnAWebsite_Is400_AndRecordsNothing()
    {
        var seed = await SeedAsync(withVolumes: false);

        var response = await seed.Client.PostAsJsonAsync($"/api/projects/{seed.ProjectId}/volumes",
            new { serviceId = seed.SiteServiceId, name = "uploads", mountPath = "/app/uploads" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync();
        Assert.Contains("volume_needs_server", text);
        Assert.Contains("a website is rebuilt from your repository on every deploy", text);
        Assert.Equal(0, await CountAsync(seed.ProjectId));
    }

    [Theory]
    [InlineData("relative/path")]
    [InlineData("/")]
    [InlineData("/app/../etc")]
    [InlineData("/proc")]
    [InlineData("/sys/fs")]
    [InlineData("/dev/shm")]
    [InlineData("")]
    [InlineData("/host:/app")]
    public async Task Post_ABadMountPath_Is400_AndRecordsNothing(string mountPath)
    {
        var seed = await SeedAsync(withVolumes: false);

        var response = await seed.Client.PostAsJsonAsync($"/api/projects/{seed.ProjectId}/volumes",
            new { serviceId = seed.ApiServiceId, name = "data", mountPath });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("invalid_mount_path", await response.Content.ReadAsStringAsync());
        Assert.Equal(0, await CountAsync(seed.ProjectId));
    }

    [Fact]
    public async Task Post_ADeviceLookalikePath_IsAccepted()
    {
        // "/development" is not under /dev; a prefix test without the separator would refuse it.
        var seed = await SeedAsync(withVolumes: false);

        var response = await seed.Client.PostAsJsonAsync($"/api/projects/{seed.ProjectId}/volumes",
            new { serviceId = seed.ApiServiceId, name = "dev", mountPath = "/development" });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    [Fact]
    public async Task Post_TheSameMountPathTwice_Is409()
    {
        var seed = await SeedAsync(withVolumes: true);

        var response = await seed.Client.PostAsJsonAsync($"/api/projects/{seed.ProjectId}/volumes",
            new { serviceId = seed.ApiServiceId, name = "other", mountPath = "/var/lib/app/" });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("volume_exists", await response.Content.ReadAsStringAsync());
        Assert.Equal(2, await CountAsync(seed.ProjectId));
    }

    [Fact]
    public async Task Post_AHostPathField_IsNotStoredAnywhere()
    {
        var seed = await SeedAsync(withVolumes: false);

        var response = await seed.Client.PostAsJsonAsync($"/api/projects/{seed.ProjectId}/volumes",
            new { serviceId = seed.ApiServiceId, name = "data", mountPath = "/data", hostPath = "/etc" });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.DoesNotContain("/etc", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Confirm_ADeclaredVolume_SetsConfirmed()
    {
        var seed = await SeedAsync(withVolumes: true);

        var response = await seed.Client.PostAsync($"/api/projects/{seed.ProjectId}/volumes/{seed.DeclaredVolumeId}/confirm", null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.True(body.RootElement.GetProperty("confirmed").GetBoolean());
        Assert.NotNull((await ReadAsync(seed.DeclaredVolumeId))!.ConfirmedAt);
    }

    [Fact]
    public async Task Confirm_ARemovedVolume_Is409()
    {
        var seed = await SeedAsync(withVolumes: true);
        await seed.Client.DeleteAsync($"/api/projects/{seed.ProjectId}/volumes/{seed.CreatedVolumeId}");

        var response = await seed.Client.PostAsync($"/api/projects/{seed.ProjectId}/volumes/{seed.CreatedVolumeId}/confirm", null);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    [Fact]
    public async Task Delete_AVolumeTheProviderNeverCreated_RemovesTheRow()
    {
        var seed = await SeedAsync(withVolumes: true);

        var response = await seed.Client.DeleteAsync($"/api/projects/{seed.ProjectId}/volumes/{seed.DeclaredVolumeId}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.True(body.RootElement.GetProperty("deleted").GetBoolean());
        Assert.Null(await ReadAsync(seed.DeclaredVolumeId));
    }

    [Fact]
    public async Task Delete_ACreatedVolume_MarksItRemoved_AndKeepsTheRowAndItsStorageId()
    {
        var seed = await SeedAsync(withVolumes: true);

        var response = await seed.Client.DeleteAsync($"/api/projects/{seed.ProjectId}/volumes/{seed.CreatedVolumeId}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.False(body.RootElement.GetProperty("deleted").GetBoolean());
        Assert.True(body.RootElement.GetProperty("volume").GetProperty("removed").GetBoolean());
        Assert.Contains("Removals", body.RootElement.GetProperty("message").GetString());
        var stored = await ReadAsync(seed.CreatedVolumeId);
        Assert.NotNull(stored);
        Assert.NotNull(stored!.RemovedAt);
        Assert.Equal("storage-uuid-1", stored.ProviderStorageId);
    }

    [Fact]
    public async Task AnotherUsersProject_Is404_OnEveryEndpoint()
    {
        var owner = await SeedAsync(withVolumes: true);
        var stranger = await SeedAsync(withVolumes: false);
        var path = $"/api/projects/{owner.ProjectId}/volumes";

        Assert.Equal(HttpStatusCode.NotFound, (await stranger.Client.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.Client.PostAsJsonAsync(path,
            new { serviceId = owner.ApiServiceId, name = "x", mountPath = "/x" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.Client.PostAsync($"{path}/{owner.DeclaredVolumeId}/confirm", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.Client.DeleteAsync($"{path}/{owner.CreatedVolumeId}")).StatusCode);
        Assert.Equal(2, await CountAsync(owner.ProjectId));
    }

    [Fact]
    public async Task Post_AServiceOfAnotherProject_Is404()
    {
        var first = await SeedAsync(withVolumes: false);
        var second = await SeedAsync(withVolumes: false);

        var response = await first.Client.PostAsJsonAsync($"/api/projects/{first.ProjectId}/volumes",
            new { serviceId = second.ApiServiceId, name = "x", mountPath = "/x" });

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(0, await CountAsync(first.ProjectId));
        Assert.Equal(0, await CountAsync(second.ProjectId));
    }

    private async Task<Volume?> ReadAsync(Guid id)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
        return await db.Volumes.AsNoTracking().SingleOrDefaultAsync(v => v.Id == id);
    }

    private async Task<int> CountAsync(Guid projectId)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
        return await db.Volumes.CountAsync(v => v.ProjectId == projectId);
    }

    private async Task<Seeded> SeedAsync(bool withVolumes)
    {
        var userId = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        var apiId = Guid.NewGuid();
        var siteId = Guid.NewGuid();
        var workerId = Guid.NewGuid();
        var declaredId = Guid.NewGuid();
        var createdId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        using (var scope = factory.Services.CreateScope())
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
            db.Services.Add(NewService(apiId, projectId, "api", ServiceKindValues.Web, null, now));
            db.Services.Add(NewService(siteId, projectId, "site", ServiceKindValues.Static, null, now));
            // Detection said static; the user said worker. The user's kind is the one that counts.
            db.Services.Add(NewService(workerId, projectId, "jobs", ServiceKindValues.Static, ServiceKindValues.Worker, now));
            if (withVolumes)
            {
                db.Volumes.Add(new Volume
                {
                    Id = declaredId,
                    ProjectId = projectId,
                    ServiceId = apiId,
                    Name = "data",
                    MountPath = "/var/lib/app",
                    Origin = VolumeOriginValues.Declared,
                    DeclaredIn = "docker-compose.yml",
                    CreatedAt = now,
                    UpdatedAt = now
                });
                db.Volumes.Add(new Volume
                {
                    Id = createdId,
                    ProjectId = projectId,
                    ServiceId = apiId,
                    Name = "uploads",
                    MountPath = "/app/uploads",
                    Origin = VolumeOriginValues.User,
                    ConfirmedAt = now,
                    ProviderStorageId = "storage-uuid-1",
                    CreatedAt = now.AddSeconds(1),
                    UpdatedAt = now
                });
            }

            await db.SaveChangesAsync();
        }

        string accessToken;
        using (var scope = factory.Services.CreateScope())
        {
            accessToken = scope.ServiceProvider.GetRequiredService<IJwtTokenService>()
                .CreateTokenPair(userId, $"user-{userId:N}").AccessToken;
        }

        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return new Seeded(client, projectId, apiId, siteId, workerId, declaredId, createdId);
    }

    private static Service NewService(Guid id, Guid projectId, string name, string kind, string? userKind, DateTimeOffset now) => new()
    {
        Id = id,
        ProjectId = projectId,
        Name = name,
        Kind = kind,
        UserKind = userKind,
        ConfirmedAt = now,
        CreatedAt = now,
        UpdatedAt = now
    };

    private sealed record Seeded(
        HttpClient Client,
        Guid ProjectId,
        Guid ApiServiceId,
        Guid SiteServiceId,
        Guid WorkerServiceId,
        Guid DeclaredVolumeId,
        Guid CreatedVolumeId);
}
