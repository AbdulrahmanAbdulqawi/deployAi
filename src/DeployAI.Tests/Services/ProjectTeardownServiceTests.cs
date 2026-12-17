using DeployAI.Api.Services;
using DeployAI.Core.Exceptions;
using DeployAI.Core.Providers;
using DeployAI.Data;
using DeployAI.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace DeployAI.Tests.Services;

public class ProjectTeardownServiceTests
{
    [Fact]
    public async Task TeardownAsync_CancelsInFlightDeployments_AndRemovesProject()
    {
        var options = new DbContextOptionsBuilder<DeployAIDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;

        await using var db = new DeployAIDbContext(options);
        var userId = Guid.NewGuid();
        var credentialId = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        var deploymentId = Guid.NewGuid();
        var deploymentTargetId = Guid.NewGuid();
        var deployTargetId = Guid.NewGuid();

        db.Users.Add(new User
        {
            Id = userId,
            GitHubId = 1,
            GitHubLogin = "tester",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        });

        var credential = new ProviderCredential
        {
            Id = credentialId,
            UserId = userId,
            ProviderName = "vercel",
            Label = "Default",
            TokenEncrypted = [1, 2, 3],
            CreatedAt = DateTimeOffset.UtcNow
        };
        db.ProviderCredentials.Add(credential);

        var deployTarget = new DeployTarget
        {
            Id = deployTargetId,
            ProjectId = projectId,
            ProviderName = "vercel",
            CredentialId = credentialId,
            ProviderProjectId = "prj_vercel",
            CreatedAt = DateTimeOffset.UtcNow,
            Credential = credential
        };

        db.Projects.Add(new Project
        {
            Id = projectId,
            UserId = userId,
            Name = "Demo",
            GitHubRepoFullName = "tester/demo",
            DefaultBranch = "main",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            DeployTargets = [deployTarget],
            Deployments =
            [
                new Deployment
                {
                    Id = deploymentId,
                    ProjectId = projectId,
                    Branch = "main",
                    Status = DeploymentStatuses.InProgress,
                    CreatedAt = DateTimeOffset.UtcNow,
                    Targets =
                    [
                        new DeploymentTarget
                        {
                            Id = deploymentTargetId,
                            DeploymentId = deploymentId,
                            DeployTargetId = deployTargetId,
                            ProviderName = "vercel",
                            Status = DeploymentStatuses.InProgress,
                            DeployTarget = deployTarget
                        }
                    ]
                }
            ]
        });

        await db.SaveChangesAsync();

        var railwayProvisioning = new Mock<IRailwayDatabaseProvisioningService>();
        var management = new Mock<IProviderManagement>();
        management
            .Setup(m => m.DeleteProjectAsync(
                It.IsAny<ProviderCredentials>(),
                "prj_vercel",
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var managementFactory = new Mock<IProviderManagementFactory>();
        managementFactory.Setup(f => f.GetManagement("vercel")).Returns(management.Object);

        var serviceOperationsFactory = new Mock<IProviderServiceOperationsFactory>();
        var tokens = new Mock<IProviderCredentialTokenService>();
        tokens
            .Setup(t => t.GetTokenAsync(credential, It.IsAny<CancellationToken>()))
            .ReturnsAsync("vercel-token");

        var service = new ProjectTeardownService(
            db,
            railwayProvisioning.Object,
            managementFactory.Object,
            serviceOperationsFactory.Object,
            tokens.Object,
            NullLogger<ProjectTeardownService>.Instance);

        await service.TeardownAsync(projectId, userId, force: false, CancellationToken.None);

        Assert.False(await db.Projects.AnyAsync(p => p.Id == projectId));
        Assert.False(await db.Deployments.AnyAsync(d => d.Id == deploymentId));

        management.Verify(
            m => m.DeleteProjectAsync(
                It.IsAny<ProviderCredentials>(),
                "prj_vercel",
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task TeardownAsync_ThrowsNotFound_WhenProjectMissing()
    {
        var options = new DbContextOptionsBuilder<DeployAIDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;

        await using var db = new DeployAIDbContext(options);
        var service = new ProjectTeardownService(
            db,
            Mock.Of<IRailwayDatabaseProvisioningService>(),
            Mock.Of<IProviderManagementFactory>(),
            Mock.Of<IProviderServiceOperationsFactory>(),
            Mock.Of<IProviderCredentialTokenService>(),
            NullLogger<ProjectTeardownService>.Instance);

        await Assert.ThrowsAsync<DeployAIException>(() =>
            service.TeardownAsync(Guid.NewGuid(), Guid.NewGuid(), force: false, CancellationToken.None));
    }

    [Fact]
    public async Task TeardownAsync_DeletesCoolifyApplicationsAndDatabases()
    {
        var options = new DbContextOptionsBuilder<DeployAIDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;

        await using var db = new DeployAIDbContext(options);
        var userId = Guid.NewGuid();
        var credentialId = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        var websiteTargetId = Guid.NewGuid();
        var serverTargetId = Guid.NewGuid();
        var postgresTargetId = Guid.NewGuid();

        db.Users.Add(new User
        {
            Id = userId,
            GitHubId = 1,
            GitHubLogin = "tester",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        });

        var credential = new ProviderCredential
        {
            Id = credentialId,
            UserId = userId,
            ProviderName = "coolify",
            Label = "Coolify",
            TokenEncrypted = [1, 2, 3],
            CreatedAt = DateTimeOffset.UtcNow
        };
        db.ProviderCredentials.Add(credential);

        db.Projects.Add(new Project
        {
            Id = projectId,
            UserId = userId,
            Name = "Coolify stack",
            GitHubRepoFullName = "tester/stack",
            DefaultBranch = "main",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            DeployTargets =
            [
                new DeployTarget
                {
                    Id = websiteTargetId,
                    ProjectId = projectId,
                    ProviderName = "coolify",
                    CredentialId = credentialId,
                    ProviderProjectId = "app_web",
                    ConfigJson = """{"role":"website","framework":"angular"}""",
                    CreatedAt = DateTimeOffset.UtcNow,
                    Credential = credential
                },
                new DeployTarget
                {
                    Id = serverTargetId,
                    ProjectId = projectId,
                    ProviderName = "coolify",
                    CredentialId = credentialId,
                    ProviderProjectId = "app_api",
                    ConfigJson = """{"role":"server","framework":"dotnet"}""",
                    CreatedAt = DateTimeOffset.UtcNow,
                    Credential = credential
                },
                new DeployTarget
                {
                    Id = postgresTargetId,
                    ProjectId = projectId,
                    ProviderName = "coolify",
                    CredentialId = credentialId,
                    ProviderProjectId = "db_pg|env_1",
                    ConfigJson = """{"role":"database","databaseEngine":"postgres"}""",
                    CreatedAt = DateTimeOffset.UtcNow,
                    Credential = credential
                }
            ]
        });

        await db.SaveChangesAsync();

        var railwayProvisioning = new Mock<IRailwayDatabaseProvisioningService>();
        railwayProvisioning
            .Setup(p => p.TeardownDatabaseServiceOnProviderAsync(
                It.IsAny<Project>(),
                It.IsAny<DeployTarget>(),
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var coolifyOperations = new Mock<IProviderServiceOperations>();
        coolifyOperations
            .Setup(o => o.DeleteServiceAsync(
                It.IsAny<ProviderCredentials>(),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var serviceOperationsFactory = new Mock<IProviderServiceOperationsFactory>();
        serviceOperationsFactory.Setup(f => f.GetServiceOperations("coolify")).Returns(coolifyOperations.Object);

        var tokens = new Mock<IProviderCredentialTokenService>();
        tokens
            .Setup(t => t.GetTokenAsync(credential, It.IsAny<CancellationToken>()))
            .ReturnsAsync("coolify-token");

        var service = new ProjectTeardownService(
            db,
            railwayProvisioning.Object,
            Mock.Of<IProviderManagementFactory>(),
            serviceOperationsFactory.Object,
            tokens.Object,
            NullLogger<ProjectTeardownService>.Instance);

        await service.TeardownAsync(projectId, userId, force: false, CancellationToken.None);

        Assert.False(await db.Projects.AnyAsync(p => p.Id == projectId));
        railwayProvisioning.Verify(
            p => p.TeardownDatabaseServiceOnProviderAsync(
                It.IsAny<Project>(),
                It.Is<DeployTarget>(t => t.ProviderProjectId == "db_pg|env_1"),
                It.IsAny<CancellationToken>()),
            Times.Once);
        coolifyOperations.Verify(
            o => o.DeleteServiceAsync(It.IsAny<ProviderCredentials>(), "app_web", It.IsAny<CancellationToken>()),
            Times.Once);
        coolifyOperations.Verify(
            o => o.DeleteServiceAsync(It.IsAny<ProviderCredentials>(), "app_api", It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    // Deleting DeployAI's record while the Coolify applications are still running is how orphans
    // accumulate: nothing points at them any more, but they keep running and taking disk. Keep the
    // app so the delete can be retried, and name what survived.
    public async Task TeardownAsync_KeepsTheProject_WhenAProviderResourceCouldNotBeDeleted()
    {
        var (db, projectId, userId, credential) = await CreateCoolifyProjectAsync();

        var coolifyOperations = new Mock<IProviderServiceOperations>();
        coolifyOperations
            .Setup(o => o.DeleteServiceAsync(It.IsAny<ProviderCredentials>(), "app_web", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new DeployAIException("coolify_api_error", "Could not delete Coolify application (500)."));
        coolifyOperations
            .Setup(o => o.DeleteServiceAsync(It.IsAny<ProviderCredentials>(), "app_api", It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var service = CreateService(db, credential, coolifyOperations, out var railwayProvisioning);

        var exception = await Assert.ThrowsAsync<DeployAIException>(() =>
            service.TeardownAsync(projectId, userId, force: false, CancellationToken.None));

        Assert.Equal("teardown_incomplete", exception.ErrorCode);
        Assert.Contains("app_web", exception.Message, StringComparison.Ordinal);
        Assert.True(await db.Projects.AnyAsync(p => p.Id == projectId), "the app must survive so the delete can be retried");

        // The other resources are still attempted — stopping at the first failure would strand them.
        coolifyOperations.Verify(
            o => o.DeleteServiceAsync(It.IsAny<ProviderCredentials>(), "app_api", It.IsAny<CancellationToken>()),
            Times.Once);
        railwayProvisioning.Verify(
            p => p.TeardownDatabaseServiceOnProviderAsync(
                It.IsAny<Project>(),
                It.IsAny<DeployTarget>(),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    // The escape hatch: when the resources are known to be gone by other means, the record has to
    // be removable rather than permanently undeletable.
    public async Task TeardownAsync_RemovesTheProjectAnyway_WhenForced()
    {
        var (db, projectId, userId, credential) = await CreateCoolifyProjectAsync();

        var coolifyOperations = new Mock<IProviderServiceOperations>();
        coolifyOperations
            .Setup(o => o.DeleteServiceAsync(It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new DeployAIException("coolify_api_error", "boom"));

        var service = CreateService(db, credential, coolifyOperations, out _);

        await service.TeardownAsync(projectId, userId, force: true, CancellationToken.None);

        Assert.False(await db.Projects.AnyAsync(p => p.Id == projectId));
    }

    // The notes test app (2026-12-15): deleting it would have left its Coolify project behind, empty. On
    // DeployAt's own servers every project is DeployAt's, so an empty one goes with the app. Coolify queues
    // its deletes, so a project still listing the app a moment later is asked again.
    [Fact]
    public async Task TeardownAsync_OnDeployAtsServers_RemovesTheEmptyCoolifyProjectTheAppLivedIn()
    {
        var (db, projectId, userId, credential) = await CreateCoolifyProjectAsync(isPlatform: true, coolifyProjectUuid: "proj_1");
        var removal = new Mock<IProviderProjectRemoval>();
        removal.SetupSequence(r => r.RemoveProjectIfEmptyAsync(It.IsAny<ProviderCredentials>(), "proj_1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(ProviderProjectRemovalOutcome.NotEmpty)
            .ReturnsAsync(ProviderProjectRemovalOutcome.Removed);
        var coolifyOperations = new Mock<IProviderServiceOperations>();
        coolifyOperations.As<IProviderProjectRemoval>()
            .Setup(r => r.RemoveProjectIfEmptyAsync(It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((ProviderCredentials c, string p, CancellationToken t) => removal.Object.RemoveProjectIfEmptyAsync(c, p, t));

        var service = CreateService(db, credential, coolifyOperations, out _);
        await service.TeardownAsync(projectId, userId, force: false, CancellationToken.None);

        removal.Verify(r => r.RemoveProjectIfEmptyAsync(It.IsAny<ProviderCredentials>(), "proj_1", It.IsAny<CancellationToken>()), Times.Exactly(2));
        Assert.False(await db.Projects.AnyAsync(p => p.Id == projectId));
    }

    // On a Coolify the user brought, DeployAt cannot tell a project it made from one the user picked, so
    // it never removes one there, empty or not.
    [Fact]
    public async Task TeardownAsync_OnTheUsersOwnCoolify_NeverRemovesACoolifyProject()
    {
        var (db, projectId, userId, credential) = await CreateCoolifyProjectAsync(isPlatform: false, coolifyProjectUuid: "proj_1");
        var coolifyOperations = new Mock<IProviderServiceOperations>();
        var removal = coolifyOperations.As<IProviderProjectRemoval>();

        var service = CreateService(db, credential, coolifyOperations, out _);
        await service.TeardownAsync(projectId, userId, force: false, CancellationToken.None);

        removal.Verify(r => r.RemoveProjectIfEmptyAsync(It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private static ProjectTeardownService CreateService(
        DeployAIDbContext db,
        ProviderCredential credential,
        Mock<IProviderServiceOperations> coolifyOperations,
        out Mock<IRailwayDatabaseProvisioningService> railwayProvisioning)
    {
        railwayProvisioning = new Mock<IRailwayDatabaseProvisioningService>();
        railwayProvisioning
            .Setup(p => p.TeardownDatabaseServiceOnProviderAsync(
                It.IsAny<Project>(), It.IsAny<DeployTarget>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var serviceOperationsFactory = new Mock<IProviderServiceOperationsFactory>();
        serviceOperationsFactory.Setup(f => f.GetServiceOperations("coolify")).Returns(coolifyOperations.Object);

        var tokens = new Mock<IProviderCredentialTokenService>();
        tokens.Setup(t => t.GetTokenAsync(It.IsAny<ProviderCredential>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("coolify-token");

        return new ProjectTeardownService(
            db,
            railwayProvisioning.Object,
            Mock.Of<IProviderManagementFactory>(),
            serviceOperationsFactory.Object,
            tokens.Object,
            NullLogger<ProjectTeardownService>.Instance,
            emptyProjectWait: TimeSpan.Zero);
    }

    private static async Task<(DeployAIDbContext Db, Guid ProjectId, Guid UserId, ProviderCredential Credential)>
        CreateCoolifyProjectAsync(bool isPlatform = false, string? coolifyProjectUuid = null)
    {
        var options = new DbContextOptionsBuilder<DeployAIDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;

        var db = new DeployAIDbContext(options);
        var userId = Guid.NewGuid();
        var credentialId = Guid.NewGuid();
        var projectId = Guid.NewGuid();

        db.Users.Add(new User
        {
            Id = userId,
            GitHubId = 1,
            GitHubLogin = "tester",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        });

        var credential = new ProviderCredential
        {
            Id = credentialId,
            UserId = userId,
            ProviderName = "coolify",
            Label = "Coolify",
            TokenEncrypted = [1, 2, 3],
            CreatedAt = DateTimeOffset.UtcNow,
            IsPlatform = isPlatform
        };
        db.ProviderCredentials.Add(credential);

        db.Projects.Add(new Project
        {
            Id = projectId,
            UserId = userId,
            Name = "Coolify stack",
            GitHubRepoFullName = "tester/stack",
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
                    ProviderProjectId = "app_web",
                    CoolifyProjectUuid = coolifyProjectUuid,
                    ConfigJson = """{"role":"website","framework":"angular"}""",
                    CreatedAt = DateTimeOffset.UtcNow,
                    Credential = credential
                },
                new DeployTarget
                {
                    Id = Guid.NewGuid(),
                    ProjectId = projectId,
                    ProviderName = "coolify",
                    CredentialId = credentialId,
                    ProviderProjectId = "app_api",
                    CoolifyProjectUuid = coolifyProjectUuid,
                    ConfigJson = """{"role":"server","framework":"dotnet"}""",
                    CreatedAt = DateTimeOffset.UtcNow,
                    Credential = credential
                },
                new DeployTarget
                {
                    Id = Guid.NewGuid(),
                    ProjectId = projectId,
                    ProviderName = "coolify",
                    CredentialId = credentialId,
                    ProviderProjectId = "db_pg|env_1",
                    ConfigJson = """{"role":"database","databaseEngine":"postgres"}""",
                    CreatedAt = DateTimeOffset.UtcNow,
                    Credential = credential
                }
            ]
        });

        await db.SaveChangesAsync();
        return (db, projectId, userId, credential);
    }

    // Plan item 6.6: an app's <app>.deployat.com record goes with the app. Every live and removed target's
    // record is released, and a release that fails never keeps the user's delete from happening -- the
    // record's row outlives the project and the hourly sweep deletes it then.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TeardownAsync_ReleasesThePlatformAddressOfEveryTarget_WithoutBeingBlockedByIt(bool releaseFails)
    {
        await using var db = new DeployAIDbContext(new DbContextOptionsBuilder<DeployAIDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);
        var userId = Guid.NewGuid();
        var credential = new ProviderCredential
        {
            Id = Guid.NewGuid(), UserId = userId, ProviderName = "coolify", TokenEncrypted = [], IsPlatform = true
        };
        var project = new Project { Id = Guid.NewGuid(), UserId = userId, Name = "Shop", GitHubRepoFullName = "o/shop" };
        var live = new DeployTarget
        {
            Id = Guid.NewGuid(), ProjectId = project.Id, ProviderName = "coolify", CredentialId = credential.Id,
            ConfigJson = """{"role":"website"}"""
        };
        var removed = new DeployTarget
        {
            Id = Guid.NewGuid(), ProjectId = project.Id, ProviderName = "coolify", CredentialId = credential.Id,
            ConfigJson = """{"role":"server"}""", RemovedAt = DateTimeOffset.UtcNow
        };
        db.ProviderCredentials.Add(credential);
        db.Projects.Add(project);
        db.DeployTargets.AddRange(live, removed);
        await db.SaveChangesAsync();

        IReadOnlyCollection<Guid>? released = null;
        var platform = new Mock<DeployAI.Api.Services.Platform.IPlatformDomainService>();
        var release = platform.Setup(p => p.ReleaseAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .Callback((IReadOnlyCollection<Guid> ids, CancellationToken _) => released = ids);
        if (releaseFails)
        {
            release.ThrowsAsync(new HttpRequestException("dns down"));
        }
        else
        {
            release.Returns(Task.CompletedTask);
        }

        var service = new ProjectTeardownService(
            db,
            Mock.Of<IRailwayDatabaseProvisioningService>(),
            Mock.Of<IProviderManagementFactory>(),
            Mock.Of<IProviderServiceOperationsFactory>(),
            Mock.Of<IProviderCredentialTokenService>(),
            NullLogger<ProjectTeardownService>.Instance,
            platform.Object);

        await service.TeardownAsync(project.Id, userId, force: false, CancellationToken.None);

        Assert.NotNull(released);
        Assert.Equal(new[] { live.Id, removed.Id }.OrderBy(id => id), released!.OrderBy(id => id));
        Assert.False(await db.Projects.AnyAsync(p => p.Id == project.Id));
    }
}
