using System.Net;
using System.Text.Json;
using DeployAI.Api.Controllers;
using DeployAI.Api.Services;
using DeployAI.Core.Providers;
using DeployAI.Core.Security;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Providers.Coolify;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using RichardSzalay.MockHttp;

namespace DeployAI.Tests.Integration;

/// <summary>
/// Plan item 3.48 (a). Saving an app's settings before its first deploy pushed them onto Coolify
/// one PATCH per key, so a failure on the fourth of six left three written on Coolify and none
/// recorded in DeployAI's own copy. Wired through the real <see cref="CoolifyProvider"/> against a
/// faked Coolify API, because "one write" is a property of the request the provider sends, not of
/// the controller's call alone.
/// </summary>
public class ComposeEnvironmentEndpointTests
{
    private const string InstanceUrl = "https://coolify.example.com";
    private const string BulkUrl = $"{InstanceUrl}/api/v1/applications/api-uuid/envs/bulk";
    private static readonly Guid UserId = Guid.NewGuid();

    [Fact]
    public async Task SavingSettings_WritesThemInOneBulkPatch_KeepingEachOnesSecrecy()
    {
        var coolify = new MockHttpMessageHandler();
        var bodies = new List<JsonElement>();
        var bulk = coolify.When(new HttpMethod("PATCH"), BulkUrl).Respond(request =>
        {
            bodies.Add(JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult()).RootElement.Clone());
            return new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent("[]") };
        });
        var (controller, projectId, db, stored) = Build(coolify);

        var result = await controller.SetComposeEnvironment(
            projectId,
            new ProjectEnvironmentController.SetComposeEnvironmentRequest(
            [
                new("API_URL", "https://api.example.com", false),
                new("JWT_SECRET", "s3cret", true),
                new("   ", "ignored", false),
                new("EMPTY", "", false),
                new("LOG_LEVEL", "info", false)
            ]),
            CancellationToken.None);

        Assert.IsType<OkObjectResult>(result);
        Assert.Equal(1, coolify.GetMatchCount(bulk));
        var data = bodies.Single().GetProperty("data").EnumerateArray().ToList();
        Assert.Equal(["API_URL", "JWT_SECRET", "LOG_LEVEL"], data.Select(d => d.GetProperty("key").GetString()));
        Assert.True(data.Single(d => d.GetProperty("key").GetString() == "JWT_SECRET").GetProperty("is_shown_once").GetBoolean());
        Assert.False(data.Single(d => d.GetProperty("key").GetString() == "API_URL").GetProperty("is_shown_once").GetBoolean());
        Assert.Contains("JWT_SECRET", stored.Single());
    }

    [Fact]
    public async Task AKeyRepeatedInOneSave_IsWrittenOnce_WithItsLastValue()
    {
        // The loop wrote both and the last one landed; Coolify's bulk write refuses a key twice in
        // one batch, so the batch keeps the loop's answer rather than failing the save.
        var coolify = new MockHttpMessageHandler();
        var bodies = new List<JsonElement>();
        var bulk = coolify.When(new HttpMethod("PATCH"), BulkUrl).Respond(request =>
        {
            bodies.Add(JsonDocument.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult()).RootElement.Clone());
            return new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent("[]") };
        });
        var (controller, projectId, _, _) = Build(coolify);

        await controller.SetComposeEnvironment(
            projectId,
            new ProjectEnvironmentController.SetComposeEnvironmentRequest(
            [
                new("API_URL", "https://old.example.com", false),
                new(" API_URL ", "https://new.example.com", false)
            ]),
            CancellationToken.None);

        Assert.Equal(1, coolify.GetMatchCount(bulk));
        var entry = Assert.Single(bodies.Single().GetProperty("data").EnumerateArray());
        Assert.Equal("https://new.example.com", entry.GetProperty("value").GetString());
    }

    [Fact]
    public async Task AFailedWrite_RecordsNothingAsApplied()
    {
        var coolify = new MockHttpMessageHandler();
        coolify.When(new HttpMethod("PATCH"), BulkUrl)
            .Respond(HttpStatusCode.InternalServerError, "application/json", """{ "message": "boom" }""");
        var (controller, projectId, db, stored) = Build(coolify);

        await Assert.ThrowsAnyAsync<Exception>(() => controller.SetComposeEnvironment(
            projectId,
            new ProjectEnvironmentController.SetComposeEnvironmentRequest(
                [new("API_URL", "https://api.example.com", false), new("JWT_SECRET", "s3cret", true)]),
            CancellationToken.None));

        Assert.Empty(stored);
        Assert.Null((await db.Projects.SingleAsync(p => p.Id == projectId)).EnvironmentVariablesEncrypted);
    }

    private static (ProjectEnvironmentController Controller, Guid ProjectId, DeployAIDbContext Db, List<string> Stored)
        Build(MockHttpMessageHandler coolify)
    {
        var db = new DeployAIDbContext(new DbContextOptionsBuilder<DeployAIDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);

        var projectId = Guid.NewGuid();
        var credentialId = Guid.NewGuid();
        db.ProviderCredentials.Add(new ProviderCredential
        {
            Id = credentialId,
            UserId = UserId,
            ProviderName = "coolify",
            TokenEncrypted = [1],
            CreatedAt = DateTimeOffset.UtcNow
        });
        db.Projects.Add(new Project
        {
            Id = projectId,
            UserId = UserId,
            Name = "api",
            GitHubRepoFullName = "tester/api",
            DefaultBranch = "main",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            DeployTargets =
            [
                new DeployTarget
                {
                    Id = Guid.NewGuid(),
                    ProjectId = projectId,
                    ProviderName = "coolify",
                    CredentialId = credentialId,
                    ProviderProjectId = "api-uuid",
                    ConfigJson = """{"role":"server"}""",
                    CreatedAt = DateTimeOffset.UtcNow
                }
            ]
        });
        db.SaveChanges();
        db.ChangeTracker.Clear();

        var stored = new List<string>();
        var encryption = new Mock<IEncryptionService>();
        encryption.Setup(e => e.Decrypt(It.IsAny<byte[]>()))
            .Returns(CoolifyCredentialStorage.Serialize(InstanceUrl, "coolify-token"));
        encryption.Setup(e => e.Encrypt(It.IsAny<string>()))
            .Callback((string plain) => stored.Add(plain))
            .Returns([2]);

        var factory = new Mock<IProviderManagementFactory>();
        factory.Setup(f => f.GetManagement("coolify")).Returns(new CoolifyProvider(coolify.ToHttpClient()));

        var currentUser = new Mock<ICurrentUserService>();
        currentUser.SetupGet(c => c.UserId).Returns(UserId);

        var controller = new ProjectEnvironmentController(
            db,
            currentUser.Object,
            Mock.Of<IFrontendEnvironmentWiringService>(),
            factory.Object,
            encryption.Object,
            Mock.Of<IProviderRuntimeLogsFactory>(),
            new DeployAI.Tests.Services.DecryptingCredentialTokens(encryption.Object),
            new MissingConfigurationDetector(),
            NullLogger<ProjectEnvironmentController>.Instance);

        return (controller, projectId, db, stored);
    }
}
