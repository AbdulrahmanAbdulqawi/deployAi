using System.Net;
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

namespace DeployAI.Tests.Services;

/// <summary>
/// Removing a variable from the environment screen lists the app's variables, picks the one with
/// that name, and deletes it by id. On Coolify every production variable has a preview twin of the
/// same name, and the list used to return both — so when the twin came back first, "delete
/// DATABASE_URL" deleted the preview copy and the production container kept the value the user had
/// just removed. Wired through the real <see cref="CoolifyProvider"/> against a faked Coolify API,
/// because the defect is in what the provider's list hands the controller, not in either alone.
/// </summary>
public class EnvironmentDeleteKeepsPreviewTwinTests
{
    private const string InstanceUrl = "https://coolify.example.com";
    private static readonly Guid UserId = Guid.NewGuid();

    [Fact]
    public async Task DeletingAVariable_DeletesTheProductionRow_AndLeavesItsPreviewTwin()
    {
        var coolify = new MockHttpMessageHandler();
        coolify.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/applications/api-uuid/envs")
            .Respond("application/json", """
            [
              { "uuid": "prev-db", "key": "DATABASE_URL", "value": "postgres://u:p@db:5432/app", "is_preview": true },
              { "uuid": "prod-db", "key": "DATABASE_URL", "value": "postgres://u:p@db:5432/app", "is_preview": false }
            ]
            """);
        // Only the production row has a DELETE handler. A delete aimed at the twin goes unmatched,
        // MockHttp answers 404, and the provider throws.
        var deleteProduction = coolify
            .When(HttpMethod.Delete, $"{InstanceUrl}/api/v1/applications/api-uuid/envs/prod-db")
            .Respond(HttpStatusCode.OK, "application/json", "{}");

        var (controller, projectId) = Build(new CoolifyProvider(coolify.ToHttpClient()));

        var result = await controller.DeleteEnvironmentVariable(projectId, "DATABASE_URL", CancellationToken.None);

        Assert.IsType<OkObjectResult>(result);
        Assert.Equal(1, coolify.GetMatchCount(deleteProduction));
    }

    private static (ProjectEnvironmentController Controller, Guid ProjectId) Build(IProviderManagement coolify)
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

        var encryption = new Mock<IEncryptionService>();
        encryption.Setup(e => e.Decrypt(It.IsAny<byte[]>()))
            .Returns(CoolifyCredentialStorage.Serialize(InstanceUrl, "coolify-token"));
        encryption.Setup(e => e.Encrypt(It.IsAny<string>())).Returns([2]);

        var factory = new Mock<IProviderManagementFactory>();
        factory.Setup(f => f.GetManagement("coolify")).Returns(coolify);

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

        return (controller, projectId);
    }
}
