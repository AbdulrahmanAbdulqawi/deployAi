using DeployAI.Api.Services;
using DeployAI.Core.Deployments;
using DeployAI.Data.Entities;

namespace DeployAI.Tests.Services;

public class ProjectServiceMapperTests
{
    [Fact]
    public void MapProjectServices_GroupsApplicationAndDataServices()
    {
        var projectId = Guid.NewGuid();
        var serverId = Guid.NewGuid();
        var postgresId = Guid.NewGuid();
        var vercelId = Guid.NewGuid();

        var project = new Project
        {
            Id = projectId,
            UserId = Guid.NewGuid(),
            Name = "iDaara",
            GitHubRepoFullName = "owner/repo",
            DefaultBranch = "main",
            DeployTargets =
            [
                new DeployTarget
                {
                    Id = vercelId,
                    ProjectId = projectId,
                    ProviderName = "vercel",
                    CredentialId = Guid.NewGuid(),
                    ProviderProjectId = "vercel_1",
                    ConfigJson = """{"role":"website","rootDirectory":"client"}""",
                    CreatedAt = DateTimeOffset.UtcNow
                },
                new DeployTarget
                {
                    Id = serverId,
                    ProjectId = projectId,
                    ProviderName = "railway",
                    CredentialId = Guid.NewGuid(),
                    ProviderProjectId = "svc_app|env_1",
                    ConfigJson = """{"role":"server","serviceDirectory":"server","includePostgres":true,"includeRedis":false}""",
                    CreatedAt = DateTimeOffset.UtcNow
                },
                new DeployTarget
                {
                    Id = postgresId,
                    ProjectId = projectId,
                    ProviderName = "railway",
                    CredentialId = Guid.NewGuid(),
                    ProviderProjectId = "svc_pg|env_1",
                    ConfigJson = """{"role":"database","databaseEngine":"postgres","linkedServiceName":"Postgres","railwayProjectId":"proj_1"}""",
                    CreatedAt = DateTimeOffset.UtcNow
                }
            ]
        };

        var result = ProjectServiceMapper.MapProjectServices(project);

        Assert.Single(result.ApplicationServices, service => service.Id == vercelId);
        Assert.Single(result.ApplicationServices, service => service.Id == serverId);
        Assert.Single(result.DataServices, service => service.Id == postgresId);
        Assert.True(result.HasManagedServer);
        Assert.True(result.IncludePostgres);
        Assert.False(result.IncludeRedis);
        Assert.Equal("Postgres", result.DataServices[0].DisplayName);
        Assert.Contains("ConnectionStrings__DefaultConnection", result.DataServices[0].LinkedConnectionKeys);
        Assert.Contains("ConnectionStrings__Default", result.DataServices[0].LinkedConnectionKeys);
    }

    /// <summary>
    /// Settings listed the settings an app needs only on a server, so the Next.js test app, a website that
    /// renders on a server, stopped for SESSION_SECRET with nowhere to type it (2026-12-15).
    /// </summary>
    [Theory]
    [InlineData("""{"role":"website","framework":"next"}""", true)]
    [InlineData("""{"role":"website","framework":"vite"}""", false)]
    public void MapProjectServices_SaysWhichServiceOwnsTheAppsData(string websiteConfig, bool siteOwnsData)
    {
        var siteId = Guid.NewGuid();
        var project = new Project
        {
            Id = Guid.NewGuid(), UserId = Guid.NewGuid(), Name = "next", GitHubRepoFullName = "o/r", DefaultBranch = "main",
            DeployTargets =
            [
                new DeployTarget
                {
                    Id = siteId, ProviderName = "coolify", CredentialId = Guid.NewGuid(), ProviderProjectId = "app",
                    ConfigJson = websiteConfig, CreatedAt = DateTimeOffset.UtcNow
                },
            ]
        };

        var site = Assert.Single(ProjectServiceMapper.MapProjectServices(project).ApplicationServices);

        Assert.Equal(siteOwnsData, site.OwnsData);
    }

    [Fact]
    public void MapProjectServices_AServerBesideAServerRenderedSite_OwnsTheData()
    {
        var serverId = Guid.NewGuid();
        var project = new Project
        {
            Id = Guid.NewGuid(), UserId = Guid.NewGuid(), Name = "pair", GitHubRepoFullName = "o/r", DefaultBranch = "main",
            DeployTargets =
            [
                new DeployTarget { Id = Guid.NewGuid(), ProviderName = "coolify", CredentialId = Guid.NewGuid(), ProviderProjectId = "web",
                    ConfigJson = """{"role":"website","framework":"next"}""", CreatedAt = DateTimeOffset.UtcNow },
                new DeployTarget { Id = serverId, ProviderName = "coolify", CredentialId = Guid.NewGuid(), ProviderProjectId = "api",
                    ConfigJson = """{"role":"server"}""", CreatedAt = DateTimeOffset.UtcNow },
            ]
        };

        var owners = ProjectServiceMapper.MapProjectServices(project).ApplicationServices.Where(s => s.OwnsData).ToList();

        Assert.Equal(serverId, Assert.Single(owners).Id);
    }

    /// <summary>
    /// The services endpoint copied each field by hand and dropped ownsData, so Settings never learned the
    /// Next.js test app's website owned its data (2026-12-15). What the endpoint sends is asserted here.
    /// </summary>
    [Fact]
    public void TheServicesEndpoint_SendsWhichServiceOwnsTheData()
    {
        var project = new Project
        {
            Id = Guid.NewGuid(), UserId = Guid.NewGuid(), Name = "next", GitHubRepoFullName = "o/r", DefaultBranch = "main",
            DeployTargets =
            [
                new DeployTarget { Id = Guid.NewGuid(), ProviderName = "coolify", CredentialId = Guid.NewGuid(), ProviderProjectId = "app",
                    ConfigJson = """{"role":"website","framework":"next"}""", CreatedAt = DateTimeOffset.UtcNow },
            ]
        };

        var json = System.Text.Json.JsonSerializer.Serialize(
            DeployAI.Api.Controllers.ProjectServicesController.MapServicesResponse(project),
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));

        using var document = System.Text.Json.JsonDocument.Parse(json);
        var site = document.RootElement.GetProperty("applicationServices")[0];
        Assert.True(site.GetProperty("ownsData").GetBoolean());
        Assert.Equal("website", site.GetProperty("role").GetString());
        Assert.True(document.RootElement.TryGetProperty("hasManagedServer", out _));
    }
}
