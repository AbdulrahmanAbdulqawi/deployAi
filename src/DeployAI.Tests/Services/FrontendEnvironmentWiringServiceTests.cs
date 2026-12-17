using DeployAI.Api.Services;
using DeployAI.Core.Deployments;
using DeployAI.Core.Providers;
using DeployAI.Core.Security;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.GitHub;
using DeployAI.Providers.Coolify;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace DeployAI.Tests.Services;

public class FrontendEnvironmentWiringServiceTests
{
    [Fact]
    public async Task WireWebsiteTargetBeforeDeployAsync_UpsertsCoolifyApiEnvVars()
    {
        await using var db = CreateDb();
        var deploymentId = await SeedCoolifyDualTargetDeploymentAsync(db);
        var websiteTarget = await db.DeploymentTargets
            .Include(t => t.DeployTarget)
            .FirstAsync(t => t.ProviderName == "coolify" && t.DeployTarget!.ProviderProjectId == "app_web");

        var coolifyManagement = new Mock<IProviderManagement>();
        coolifyManagement.SetupGet(m => m.ProviderName).Returns("coolify");
        // The wiring reads the existing variables before writing build-time ones; a provider
        // always answers with a list, so the mock must too.
        coolifyManagement.Setup(m => m.ListEnvVarsAsync(
                It.IsAny<ProviderCredentials>(), "app_web", It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var factory = new Mock<IProviderManagementFactory>();
        factory.Setup(f => f.GetManagement("coolify")).Returns(coolifyManagement.Object);

        var serviceOperationsFactory = new Mock<IProviderServiceOperationsFactory>();
        var tokens = new Mock<IProviderCredentialTokenService>();
        tokens.Setup(t => t.GetTokenAsync(It.IsAny<ProviderCredential>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("token");

        var service = CreateService(db, factory, serviceOperationsFactory, tokens);

        await service.WireWebsiteTargetBeforeDeployAsync(deploymentId, websiteTarget, CancellationToken.None);

        coolifyManagement.Verify(m => m.UpsertEnvVarsAsync(
            It.IsAny<ProviderCredentials>(),
            "app_web",
            It.Is<IReadOnlyList<UpsertProviderEnvVarRequest>>(rs => rs.Any(r => r.Key == "API_URL" && r.Value == "https://api.example.com")),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task WireWebsiteTargetBeforeDeployAsync_UpsertsSplitOriginEnvVars()
    {
        await using var db = CreateDb();
        var deploymentId = await SeedDualTargetDeploymentAsync(db);
        var websiteTarget = await db.DeploymentTargets
            .FirstAsync(t => t.ProviderName == "vercel");

        var vercelManagement = new Mock<IProviderManagement>();
        vercelManagement.SetupGet(m => m.ProviderName).Returns("vercel");
        var proxy = vercelManagement.As<IWebsiteApiProxySupport>();
        proxy.Setup(p => p.EnsureApiProxyRoutesAsync(
                It.IsAny<ProviderCredentials>(),
                "prj_web",
                "https://api.example.com",
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var railwayManagement = new Mock<IProviderManagement>();
        railwayManagement.SetupGet(m => m.ProviderName).Returns("railway");

        var factory = new Mock<IProviderManagementFactory>();
        factory.Setup(f => f.GetManagement("vercel")).Returns(vercelManagement.Object);
        factory.Setup(f => f.GetManagement("railway")).Returns(railwayManagement.Object);

        var serviceOperationsFactory = new Mock<IProviderServiceOperationsFactory>();

        var tokens = new Mock<IProviderCredentialTokenService>();
        tokens.Setup(t => t.GetTokenAsync(It.IsAny<ProviderCredential>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("token");

        var service = CreateService(db, factory, serviceOperationsFactory, tokens);

        await service.WireWebsiteTargetBeforeDeployAsync(deploymentId, websiteTarget, CancellationToken.None);

        vercelManagement.Verify(m => m.UpsertEnvVarsAsync(
            It.IsAny<ProviderCredentials>(),
            "prj_web",
            It.Is<IReadOnlyList<UpsertProviderEnvVarRequest>>(rs => rs.Any(r => r.Key == "DEPLOYAI_API_URL" && r.Value == "https://api.example.com")),
            It.IsAny<CancellationToken>()), Times.Once);
        vercelManagement.Verify(m => m.UpsertEnvVarsAsync(
            It.IsAny<ProviderCredentials>(),
            "prj_web",
            It.Is<IReadOnlyList<UpsertProviderEnvVarRequest>>(rs => rs.Any(r => r.Key == "API_BASE_URL" && r.Value == "https://api.example.com")),
            It.IsAny<CancellationToken>()), Times.Once);
        vercelManagement.Verify(m => m.UpsertEnvVarsAsync(
            It.IsAny<ProviderCredentials>(),
            "prj_web",
            It.Is<IReadOnlyList<UpsertProviderEnvVarRequest>>(rs => rs.Any(r => r.Key == "NG_APP_API_URL" && r.Value == "https://api.example.com")),
            It.IsAny<CancellationToken>()), Times.Once);
        proxy.Verify(p => p.EnsureApiProxyRoutesAsync(
            It.IsAny<ProviderCredentials>(),
            It.IsAny<string>(),
            It.IsAny<string>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task WireServerTargetAfterWebsiteDeployAsync_UpsertsRailwayCorsVars()
    {
        await using var db = CreateDb();
        var deploymentId = await SeedDualTargetDeploymentAsync(db);
        var websiteTarget = await db.DeploymentTargets.FirstAsync(t => t.ProviderName == "vercel");
        websiteTarget.Status = DeploymentStatuses.Success;
        websiteTarget.DeployUrl = "https://deployai-mu.vercel.app";
        await db.SaveChangesAsync();

        var vercelManagement = new Mock<IProviderManagement>();
        vercelManagement.SetupGet(m => m.ProviderName).Returns("vercel");
        vercelManagement.Setup(m => m.ListEnvVarsAsync(
                It.IsAny<ProviderCredentials>(),
                "prj_web",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        vercelManagement.As<IWebsiteApiProxySupport>()
            .Setup(p => p.ResolvePublicWebsiteUrlAsync(
                It.IsAny<ProviderCredentials>(),
                "prj_web",
                "https://deployai-mu.vercel.app",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync("https://deployai-mu.vercel.app");

        var railwayManagement = new Mock<IProviderManagement>();
        railwayManagement.SetupGet(m => m.ProviderName).Returns("railway");
        railwayManagement.Setup(m => m.ListEnvVarsAsync(
                It.IsAny<ProviderCredentials>(),
                "svc_api|env_1",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var railwayOperations = new Mock<IProviderServiceOperations>();
        railwayOperations.SetupGet(o => o.ProviderName).Returns("railway");
        railwayOperations.Setup(o => o.GetServiceStatusAsync(
                It.IsAny<ProviderCredentials>(),
                "svc_api|env_1",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProviderServiceStatus("running", "https://api.example.com", null));
        railwayOperations.Setup(o => o.RedeployServiceAsync(
                It.IsAny<ProviderCredentials>(),
                "svc_api|env_1",
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var factory = new Mock<IProviderManagementFactory>();
        factory.Setup(f => f.GetManagement("vercel")).Returns(vercelManagement.Object);
        factory.Setup(f => f.GetManagement("railway")).Returns(railwayManagement.Object);

        var serviceOperationsFactory = new Mock<IProviderServiceOperationsFactory>();
        serviceOperationsFactory.Setup(f => f.GetServiceOperations("railway")).Returns(railwayOperations.Object);

        var tokens = new Mock<IProviderCredentialTokenService>();
        tokens.Setup(t => t.GetTokenAsync(It.IsAny<ProviderCredential>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("token");

        var service = CreateService(db, factory, serviceOperationsFactory, tokens);

        await service.WireServerTargetAfterWebsiteDeployAsync(deploymentId, websiteTarget, CancellationToken.None);

        railwayManagement.Verify(m => m.UpsertEnvVarsAsync(
            It.IsAny<ProviderCredentials>(),
            "svc_api|env_1",
            It.Is<IReadOnlyList<UpsertProviderEnvVarRequest>>(rs => rs.Any(r => r.Key == "App__FrontendUrl" && r.Value == "https://deployai-mu.vercel.app")),
            It.IsAny<CancellationToken>()), Times.Once);
        railwayManagement.Verify(m => m.UpsertEnvVarsAsync(
            It.IsAny<ProviderCredentials>(),
            "svc_api|env_1",
            It.Is<IReadOnlyList<UpsertProviderEnvVarRequest>>(rs => rs.Any(r => r.Key == "AllowedOrigins__0" && r.Value == "https://deployai-mu.vercel.app")),
            It.IsAny<CancellationToken>()), Times.Once);
        railwayManagement.Verify(m => m.UpsertEnvVarsAsync(
            It.IsAny<ProviderCredentials>(),
            "svc_api|env_1",
            It.Is<IReadOnlyList<UpsertProviderEnvVarRequest>>(rs => rs.Any(r => r.Key == "App__BaseUrl" && r.Value == "https://deployai-mu.vercel.app")),
            It.IsAny<CancellationToken>()), Times.Once);
        railwayOperations.Verify(o => o.RedeployServiceAsync(
            It.IsAny<ProviderCredentials>(),
            "svc_api|env_1",
            It.IsAny<CancellationToken>()), Times.Once);
        vercelManagement.As<IWebsiteApiProxySupport>().Verify(p => p.EnsureApiProxyRoutesAsync(
            It.IsAny<ProviderCredentials>(),
            It.IsAny<string>(),
            It.IsAny<string>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task WireWebsiteTargetBeforeDeployAsync_UsesLiveRailwayUrl_WhenCurrentDeploymentHasNoApiUrl()
    {
        await using var db = CreateDb();
        var deploymentId = await SeedDualTargetDeploymentAsync(db);
        var deployment = await db.Deployments.Include(d => d.Targets).FirstAsync(d => d.Id == deploymentId);
        var railwayTarget = deployment.Targets.First(t => t.ProviderName == "railway");
        railwayTarget.DeployUrl = null;
        railwayTarget.Status = DeploymentStatuses.InProgress;
        await db.SaveChangesAsync();

        var websiteTarget = deployment.Targets.First(t => t.ProviderName == "vercel");

        var vercelManagement = new Mock<IProviderManagement>();
        vercelManagement.SetupGet(m => m.ProviderName).Returns("vercel");
        var proxy = vercelManagement.As<IWebsiteApiProxySupport>();
        proxy.Setup(p => p.EnsureApiProxyRoutesAsync(
                It.IsAny<ProviderCredentials>(),
                "prj_web",
                "https://live-api.example.com",
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var railwayManagement = new Mock<IProviderManagement>();
        railwayManagement.SetupGet(m => m.ProviderName).Returns("railway");

        var railwayOperations = new Mock<IProviderServiceOperations>();
        railwayOperations.SetupGet(o => o.ProviderName).Returns("railway");
        railwayOperations.Setup(o => o.GetServiceStatusAsync(
                It.IsAny<ProviderCredentials>(),
                "svc_api|env_1",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProviderServiceStatus("running", "https://live-api.example.com", null));

        var factory = new Mock<IProviderManagementFactory>();
        factory.Setup(f => f.GetManagement("vercel")).Returns(vercelManagement.Object);
        factory.Setup(f => f.GetManagement("railway")).Returns(railwayManagement.Object);

        var serviceOperationsFactory = new Mock<IProviderServiceOperationsFactory>();
        serviceOperationsFactory.Setup(f => f.GetServiceOperations("railway")).Returns(railwayOperations.Object);

        var tokens = new Mock<IProviderCredentialTokenService>();
        tokens.Setup(t => t.GetTokenAsync(It.IsAny<ProviderCredential>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("token");

        var service = CreateService(db, factory, serviceOperationsFactory, tokens);

        await service.WireWebsiteTargetBeforeDeployAsync(deploymentId, websiteTarget, CancellationToken.None);

        vercelManagement.Verify(m => m.UpsertEnvVarsAsync(
            It.IsAny<ProviderCredentials>(),
            "prj_web",
            It.Is<IReadOnlyList<UpsertProviderEnvVarRequest>>(rs => rs.Any(r => r.Key == "NG_APP_API_URL" && r.Value == "https://live-api.example.com")),
            It.IsAny<CancellationToken>()), Times.Once);
        proxy.Verify(p => p.EnsureApiProxyRoutesAsync(
            It.IsAny<ProviderCredentials>(),
            It.IsAny<string>(),
            It.IsAny<string>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task WireServerTargetBeforeRailwayDeployAsync_UpsertsCorsFromLastWebsiteUrl()
    {
        await using var db = CreateDb();
        var deploymentId = await SeedDualTargetDeploymentAsync(db);
        var project = await db.Projects.Include(p => p.DeployTargets).FirstAsync();
        var vercelDeployTargetId = project.DeployTargets.First(t => t.ProviderName == "vercel").Id;

        db.Deployments.Add(new Deployment
        {
            Id = Guid.NewGuid(),
            ProjectId = project.Id,
            Branch = "main",
            TriggeredBy = "user",
            Status = DeploymentStatuses.Success,
            CreatedAt = DateTimeOffset.UtcNow.AddDays(-1),
            CompletedAt = DateTimeOffset.UtcNow.AddDays(-1),
            Targets =
            [
                new DeploymentTarget
                {
                    Id = Guid.NewGuid(),
                    DeploymentId = Guid.Empty,
                    DeployTargetId = vercelDeployTargetId,
                    ProviderName = "vercel",
                    Status = DeploymentStatuses.Success,
                    DeployUrl = "https://idaara-livid.vercel.app",
                    CompletedAt = DateTimeOffset.UtcNow.AddDays(-1)
                }
            ]
        });
        var priorDeployment = db.ChangeTracker.Entries<Deployment>().Last().Entity;
        priorDeployment.Targets.First().DeploymentId = priorDeployment.Id;
        await db.SaveChangesAsync();

        var railwayTarget = await db.DeploymentTargets.FirstAsync(t => t.ProviderName == "railway");

        var vercelManagement = new Mock<IProviderManagement>();
        vercelManagement.SetupGet(m => m.ProviderName).Returns("vercel");
        vercelManagement.Setup(m => m.ListEnvVarsAsync(
                It.IsAny<ProviderCredentials>(),
                "prj_web",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        vercelManagement.As<IWebsiteApiProxySupport>()
            .Setup(p => p.ResolvePublicWebsiteUrlAsync(
                It.IsAny<ProviderCredentials>(),
                "prj_web",
                "https://idaara-livid.vercel.app",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync("https://idaara-livid.vercel.app");

        var railwayManagement = new Mock<IProviderManagement>();
        railwayManagement.SetupGet(m => m.ProviderName).Returns("railway");
        railwayManagement.Setup(m => m.ListEnvVarsAsync(
                It.IsAny<ProviderCredentials>(),
                "svc_api|env_1",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var railwayOperations = new Mock<IProviderServiceOperations>();
        railwayOperations.SetupGet(o => o.ProviderName).Returns("railway");
        railwayOperations.Setup(o => o.GetServiceStatusAsync(
                It.IsAny<ProviderCredentials>(),
                "svc_api|env_1",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProviderServiceStatus("running", "https://api.example.com", null));

        var factory = new Mock<IProviderManagementFactory>();
        factory.Setup(f => f.GetManagement("vercel")).Returns(vercelManagement.Object);
        factory.Setup(f => f.GetManagement("railway")).Returns(railwayManagement.Object);

        var serviceOperationsFactory = new Mock<IProviderServiceOperationsFactory>();
        serviceOperationsFactory.Setup(f => f.GetServiceOperations("railway")).Returns(railwayOperations.Object);

        var tokens = new Mock<IProviderCredentialTokenService>();
        tokens.Setup(t => t.GetTokenAsync(It.IsAny<ProviderCredential>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("token");

        var service = CreateService(db, factory, serviceOperationsFactory, tokens);

        await service.WireServerTargetBeforeRailwayDeployAsync(deploymentId, railwayTarget, CancellationToken.None);

        railwayManagement.Verify(m => m.UpsertEnvVarsAsync(
            It.IsAny<ProviderCredentials>(),
            "svc_api|env_1",
            It.Is<IReadOnlyList<UpsertProviderEnvVarRequest>>(rs => rs.Any(r => r.Key == "AllowedOrigins__0" && r.Value == "https://idaara-livid.vercel.app")),
            It.IsAny<CancellationToken>()), Times.Once);
        railwayManagement.Verify(m => m.UpsertEnvVarsAsync(
            It.IsAny<ProviderCredentials>(),
            "svc_api|env_1",
            It.Is<IReadOnlyList<UpsertProviderEnvVarRequest>>(rs => rs.Any(r => r.Key == "App__BaseUrl" && r.Value == "https://idaara-livid.vercel.app")),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task SyncCrossProviderEnvironmentAsync_AppliesRailwayAndVercelEnvVars()
    {
        await using var db = CreateDb();
        var projectId = await SeedDualTargetProjectAsync(db);

        var vercelManagement = new Mock<IProviderManagement>();
        vercelManagement.SetupGet(m => m.ProviderName).Returns("vercel");
        vercelManagement.Setup(m => m.ListEnvVarsAsync(
                It.IsAny<ProviderCredentials>(),
                "prj_web",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        vercelManagement.As<IWebsiteApiProxySupport>()
            .Setup(p => p.ResolvePublicWebsiteUrlAsync(
                It.IsAny<ProviderCredentials>(),
                "prj_web",
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync("https://idaara-livid.vercel.app");
        vercelManagement.As<IWebsiteApiProxySupport>()
            .Setup(p => p.ListProductionWebsiteOriginsAsync(
                It.IsAny<ProviderCredentials>(),
                "prj_web",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                "https://idaara-livid.vercel.app",
                "https://idaara-git-master-user.vercel.app"
            ]);
        vercelManagement.As<IWebsiteApiProxySupport>()
            .Setup(p => p.EnsureApiProxyRoutesAsync(
                It.IsAny<ProviderCredentials>(),
                "prj_web",
                "https://api.example.com",
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        vercelManagement.As<IWebsiteApiProxySupport>()
            .Setup(p => p.AssignProductionDomainsToDeploymentAsync(
                It.IsAny<ProviderCredentials>(),
                "prj_web",
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var deploymentProvider = new Mock<IDeploymentProvider>();
        deploymentProvider.SetupGet(p => p.ProviderName).Returns("vercel");
        deploymentProvider.Setup(p => p.TriggerDeploymentAsync(
                It.IsAny<ProviderCredentials>(),
                "prj_web",
                It.IsAny<string>(),
                It.IsAny<IReadOnlyDictionary<string, string>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeploymentResponse("dpl_test", "https://idaara-livid.vercel.app"));

        var providerFactory = new Mock<IProviderFactory>();
        providerFactory.Setup(f => f.GetProvider("vercel")).Returns(deploymentProvider.Object);

        var railwayManagement = new Mock<IProviderManagement>();
        railwayManagement.SetupGet(m => m.ProviderName).Returns("railway");
        railwayManagement.Setup(m => m.ListEnvVarsAsync(
                It.IsAny<ProviderCredentials>(),
                "svc_api|env_1",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var railwayOperations = new Mock<IProviderServiceOperations>();
        railwayOperations.SetupGet(o => o.ProviderName).Returns("railway");
        railwayOperations.Setup(o => o.GetServiceStatusAsync(
                It.IsAny<ProviderCredentials>(),
                "svc_api|env_1",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProviderServiceStatus("running", "https://api.example.com", null));

        var factory = new Mock<IProviderManagementFactory>();
        factory.Setup(f => f.GetManagement("vercel")).Returns(vercelManagement.Object);
        factory.Setup(f => f.GetManagement("railway")).Returns(railwayManagement.Object);

        var serviceOperationsFactory = new Mock<IProviderServiceOperationsFactory>();
        serviceOperationsFactory.Setup(f => f.GetServiceOperations("railway")).Returns(railwayOperations.Object);

        var tokens = new Mock<IProviderCredentialTokenService>();
        tokens.Setup(t => t.GetTokenAsync(It.IsAny<ProviderCredential>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("token");

        var service = CreateService(db, factory, serviceOperationsFactory, tokens, providerFactory);

        var result = await service.SyncCrossProviderEnvironmentAsync(
            projectId,
            new EnvironmentSyncOptions(
                RedeployRailwayAfterUpdate: false,
                RunVerification: false,
                Source: "manual"),
            CancellationToken.None);

        Assert.False(result.Skipped);
        Assert.Equal("https://idaara-livid.vercel.app", result.ResolvedWebsiteUrl);
        Assert.Equal("https://api.example.com", result.ResolvedApiUrl);
        Assert.Contains("DEPLOYAI_API_URL", result.VercelKeysApplied);
        Assert.Contains("API_BASE_URL", result.VercelKeysApplied);
        Assert.Contains("NG_APP_API_URL", result.VercelKeysApplied);
        Assert.Contains("App__FrontendUrl", result.RailwayKeysApplied);
        vercelManagement.Verify(m => m.UpsertEnvVarsAsync(
            It.IsAny<ProviderCredentials>(),
            "prj_web",
            It.Is<IReadOnlyList<UpsertProviderEnvVarRequest>>(rs => rs.Any(r => r.Key == "API_URL" && r.Value == "https://api.example.com")),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task SyncCrossProviderEnvironmentAsync_DetectsDriftBeforeApply()
    {
        await using var db = CreateDb();
        var projectId = await SeedDualTargetProjectAsync(db);

        var vercelManagement = new Mock<IProviderManagement>();
        vercelManagement.SetupGet(m => m.ProviderName).Returns("vercel");
        vercelManagement.Setup(m => m.ListEnvVarsAsync(
                It.IsAny<ProviderCredentials>(),
                "prj_web",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new ProviderEnvVar("env_1", "API_URL", "https://wrong.example.com", "encrypted", [], false)
            ]);
        vercelManagement.As<IWebsiteApiProxySupport>()
            .Setup(p => p.ResolvePublicWebsiteUrlAsync(
                It.IsAny<ProviderCredentials>(),
                "prj_web",
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync("https://idaara-livid.vercel.app");

        var railwayManagement = new Mock<IProviderManagement>();
        railwayManagement.SetupGet(m => m.ProviderName).Returns("railway");
        railwayManagement.Setup(m => m.ListEnvVarsAsync(
                It.IsAny<ProviderCredentials>(),
                "svc_api|env_1",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new ProviderEnvVar("env_1", "App__FrontendUrl", "https://idaara.vercel.app", "plain", [], false)
            ]);

        var railwayOperations = new Mock<IProviderServiceOperations>();
        railwayOperations.SetupGet(o => o.ProviderName).Returns("railway");
        railwayOperations.Setup(o => o.GetServiceStatusAsync(
                It.IsAny<ProviderCredentials>(),
                "svc_api|env_1",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProviderServiceStatus("running", "https://api.example.com", null));

        var factory = new Mock<IProviderManagementFactory>();
        factory.Setup(f => f.GetManagement("vercel")).Returns(vercelManagement.Object);
        factory.Setup(f => f.GetManagement("railway")).Returns(railwayManagement.Object);

        var serviceOperationsFactory = new Mock<IProviderServiceOperationsFactory>();
        serviceOperationsFactory.Setup(f => f.GetServiceOperations("railway")).Returns(railwayOperations.Object);

        var tokens = new Mock<IProviderCredentialTokenService>();
        tokens.Setup(t => t.GetTokenAsync(It.IsAny<ProviderCredential>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("token");

        var service = CreateService(db, factory, serviceOperationsFactory, tokens);

        var result = await service.SyncCrossProviderEnvironmentAsync(
            projectId,
            new EnvironmentSyncOptions(
                DetectDriftOnly: true,
                RunVerification: false,
                Source: "scheduled"),
            CancellationToken.None);

        Assert.True(result.DriftDetected);
        Assert.Contains(result.DriftDetails, detail => detail.Contains("Railway App__FrontendUrl mismatch", StringComparison.Ordinal));
        Assert.Contains(result.DriftDetails, detail => detail.Contains("Vercel API_URL mismatch", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SyncCrossProviderEnvironmentAsync_RedeploysVercel_WhenDeployedSpaMissingApiUrl()
    {
        await using var db = CreateDb();
        var projectId = await SeedDualTargetProjectAsync(db);
        var mocks = CreateSplitOriginSyncMocks(bundleContent: "console.log('no api url baked in');");
        mocks.Readiness.Setup(r => r.ScanProjectAsync(projectId, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeploymentReadinessResult(true, "sha", true, [], []));

        var service = CreateSplitOriginService(db, mocks);

        var result = await service.SyncCrossProviderEnvironmentAsync(
            projectId,
            new EnvironmentSyncOptions(
                RedeployRailwayAfterUpdate: false,
                RunVerification: true,
                Source: "manual"),
            CancellationToken.None);

        mocks.DeploymentProvider.Verify(p => p.TriggerDeploymentAsync(
            It.IsAny<ProviderCredentials>(),
            "prj_web",
            "main",
            It.IsAny<IReadOnlyDictionary<string, string>>(),
            It.IsAny<CancellationToken>()), Times.Once);
        Assert.False(result.Success);
        Assert.Contains(result.VerificationMessages, message =>
            message.Contains("redeploy triggered", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task SyncCrossProviderEnvironmentAsync_ReportsBlockingFindings_WhenWiringFilesMissing()
    {
        await using var db = CreateDb();
        var projectId = await SeedDualTargetProjectAsync(db);
        var mocks = CreateSplitOriginSyncMocks(bundleContent: "console.log('no api url baked in');");
        mocks.Readiness.Setup(r => r.ScanProjectAsync(projectId, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeploymentReadinessResult(
                false,
                "sha",
                true,
                [new MissingDeploymentFile(
                    "scripts/write-api-env.mjs",
                    "Required to bake the API URL into the production build.",
                    DeploymentFileSeverity.Blocking)],
                []));

        var service = CreateSplitOriginService(db, mocks);

        var result = await service.SyncCrossProviderEnvironmentAsync(
            projectId,
            new EnvironmentSyncOptions(
                RedeployRailwayAfterUpdate: false,
                RunVerification: true,
                Source: "manual"),
            CancellationToken.None);

        mocks.DeploymentProvider.Verify(p => p.TriggerDeploymentAsync(
            It.IsAny<ProviderCredentials>(),
            It.IsAny<string>(),
            It.IsAny<string>(),
            It.IsAny<IReadOnlyDictionary<string, string>>(),
            It.IsAny<CancellationToken>()), Times.Never);
        Assert.False(result.Success);
        Assert.Contains(result.VerificationMessages, message =>
            message.Contains("Missing split-origin setup files", StringComparison.Ordinal) &&
            message.Contains("scripts/write-api-env.mjs", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SyncCrossProviderEnvironmentAsync_DoesNotRedeploy_WhenDeployedSpaIsWired()
    {
        await using var db = CreateDb();
        var projectId = await SeedDualTargetProjectAsync(db);
        var mocks = CreateSplitOriginSyncMocks(bundleContent: "console.log('entry bundle');");
        // The env-baked API URL often lands in a chunk referenced via modulepreload, not <script src>.
        mocks.Http.SetResponse(
            "https://idaara-livid.vercel.app/",
            """<html><head><link rel="modulepreload" href="chunk-def456.js"><script src="main-abc123.js" type="module"></script></head><body></body></html>""",
            "text/html");
        mocks.Http.SetResponse(
            "https://idaara-livid.vercel.app/chunk-def456.js",
            "withInterceptors([apiBaseInterceptor]);apiBaseUrl:'https://api.example.com';",
            "application/javascript");

        var service = CreateSplitOriginService(db, mocks);

        var result = await service.SyncCrossProviderEnvironmentAsync(
            projectId,
            new EnvironmentSyncOptions(
                RedeployRailwayAfterUpdate: false,
                RunVerification: false,
                Source: "manual"),
            CancellationToken.None);

        Assert.False(result.Skipped);
        mocks.DeploymentProvider.Verify(p => p.TriggerDeploymentAsync(
            It.IsAny<ProviderCredentials>(),
            It.IsAny<string>(),
            It.IsAny<string>(),
            It.IsAny<IReadOnlyDictionary<string, string>>(),
            It.IsAny<CancellationToken>()), Times.Never);
        mocks.Readiness.Verify(r => r.ScanProjectAsync(
            It.IsAny<Guid>(),
            It.IsAny<string?>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task SyncCrossProviderEnvironmentAsync_DriftOnly_ReportsStaleSplitOriginBuild()
    {
        await using var db = CreateDb();
        var projectId = await SeedDualTargetProjectAsync(db);
        var mocks = CreateSplitOriginSyncMocks(bundleContent: "console.log('no api url baked in');");
        mocks.Readiness.Setup(r => r.ScanProjectAsync(projectId, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeploymentReadinessResult(true, "sha", true, [], []));

        var service = CreateSplitOriginService(db, mocks);

        var result = await service.SyncCrossProviderEnvironmentAsync(
            projectId,
            new EnvironmentSyncOptions(
                DetectDriftOnly: true,
                RunVerification: false,
                Source: "scheduled"),
            CancellationToken.None);

        Assert.True(result.DriftDetected);
        Assert.Contains(result.DriftDetails, detail =>
            detail.Contains("missing split-origin bundle wiring", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task SyncCrossProviderEnvironmentAsync_AppliesCoolifyEnvVars_AndRedeploysWebsiteWhenStaleSpa()
    {
        await using var db = CreateDb();
        var projectId = await SeedCoolifyDualTargetProjectAsync(db);

        var coolifyManagement = new Mock<IProviderManagement>();
        coolifyManagement.SetupGet(m => m.ProviderName).Returns("coolify");
        coolifyManagement.Setup(m => m.ListEnvVarsAsync(
                It.IsAny<ProviderCredentials>(),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new ProviderEnvVar("env_1", "API_URL", "https://api.example.com", "plain", [], false)
            ]);

        var coolifyOperations = new Mock<IProviderServiceOperations>();
        coolifyOperations.SetupGet(o => o.ProviderName).Returns("coolify");
        coolifyOperations.Setup(o => o.RedeployServiceAsync(
                It.IsAny<ProviderCredentials>(),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var urlResolver = new Mock<IProviderApplicationUrlResolver>();
        urlResolver.SetupGet(r => r.ProviderName).Returns("coolify");
        urlResolver.Setup(r => r.ResolveApplicationUrlAsync(
                It.IsAny<ProviderCredentials>(),
                "app_api",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync("https://api.example.com");
        urlResolver.Setup(r => r.ResolveApplicationUrlAsync(
                It.IsAny<ProviderCredentials>(),
                "app_web",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync("https://web.example.com");

        var resolverFactory = new Mock<IProviderApplicationUrlResolverFactory>();
        resolverFactory.Setup(f => f.GetResolver("coolify")).Returns(urlResolver.Object);

        var factory = new Mock<IProviderManagementFactory>();
        factory.Setup(f => f.GetManagement("coolify")).Returns(coolifyManagement.Object);

        var serviceOperationsFactory = new Mock<IProviderServiceOperationsFactory>();
        serviceOperationsFactory.Setup(f => f.GetServiceOperations("coolify")).Returns(coolifyOperations.Object);

        var readiness = new Mock<IDeploymentReadinessService>();
        readiness.Setup(r => r.ScanProjectAsync(projectId, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeploymentReadinessResult(true, "sha", true, [], []));

        var http = new StubHttpMessageHandler();
        http.SetResponse(
            "https://web.example.com/",
            """<html><head><script src="main-abc123.js" type="module"></script></head><body></body></html>""",
            "text/html");
        http.SetResponse(
            "https://web.example.com/main-abc123.js",
            "console.log('no api url baked in');",
            "application/javascript");

        var tokens = new Mock<IProviderCredentialTokenService>();
        tokens.Setup(t => t.GetTokenAsync(It.IsAny<ProviderCredential>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("token");

        var service = CreateService(
            db,
            factory,
            serviceOperationsFactory,
            tokens,
            applicationUrlResolverFactory: resolverFactory,
            deploymentReadiness: readiness,
            httpClientFactory: new StubHttpClientFactory(http));

        var result = await service.SyncCrossProviderEnvironmentAsync(
            projectId,
            new EnvironmentSyncOptions(
                RedeployRailwayAfterUpdate: false,
                RunVerification: true,
                Source: "manual"),
            CancellationToken.None);

        coolifyOperations.Verify(o => o.RedeployServiceAsync(
            It.IsAny<ProviderCredentials>(),
            "app_web",
            It.IsAny<CancellationToken>()), Times.Once);
        Assert.Equal("https://web.example.com", result.ResolvedWebsiteUrl);
        Assert.Equal("https://api.example.com", result.ResolvedApiUrl);
        Assert.Contains(result.VerificationMessages, message =>
            message.Contains("Coolify website redeploy triggered", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// The notes test app, created again on 2026-12-15: the API finished first, the wiring after it saw the
    /// site's API address missing -- the site had not deployed yet -- and asked Coolify to rebuild the site.
    /// The site's own deploy then built it again, so every new app built its site twice, and the first build
    /// appeared nowhere in DeployAt.
    /// </summary>
    [Fact]
    public async Task WireAfterDeploy_DoesNotRebuildASiteWhoseOwnDeployInThisRunHasNotFinished()
    {
        await using var db = CreateDb();
        var projectId = await SeedCoolifyDualTargetProjectAsync(db);
        var deployment = await db.Deployments.Include(d => d.Targets).ThenInclude(t => t.DeployTarget).SingleAsync();
        var site = deployment.Targets.Single(t => t.DeployTarget!.ProviderProjectId == "app_web");
        site.Status = DeploymentStatuses.Pending;
        site.DeployUrl = null;
        await db.SaveChangesAsync();
        var api = deployment.Targets.Single(t => t.DeployTarget!.ProviderProjectId == "app_api");

        var coolifyManagement = new Mock<IProviderManagement>();
        coolifyManagement.SetupGet(m => m.ProviderName).Returns("coolify");
        coolifyManagement.Setup(m => m.ListEnvVarsAsync(
                It.IsAny<ProviderCredentials>(),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new ProviderEnvVar("env_1", "API_URL", "https://api.example.com", "plain", [], false)
            ]);

        var coolifyOperations = new Mock<IProviderServiceOperations>();
        coolifyOperations.SetupGet(o => o.ProviderName).Returns("coolify");
        coolifyOperations.Setup(o => o.RedeployServiceAsync(
                It.IsAny<ProviderCredentials>(),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var urlResolver = new Mock<IProviderApplicationUrlResolver>();
        urlResolver.SetupGet(r => r.ProviderName).Returns("coolify");
        urlResolver.Setup(r => r.ResolveApplicationUrlAsync(
                It.IsAny<ProviderCredentials>(),
                "app_api",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync("https://api.example.com");
        urlResolver.Setup(r => r.ResolveApplicationUrlAsync(
                It.IsAny<ProviderCredentials>(),
                "app_web",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync("https://web.example.com");

        var resolverFactory = new Mock<IProviderApplicationUrlResolverFactory>();
        resolverFactory.Setup(f => f.GetResolver("coolify")).Returns(urlResolver.Object);

        var factory = new Mock<IProviderManagementFactory>();
        factory.Setup(f => f.GetManagement("coolify")).Returns(coolifyManagement.Object);

        var serviceOperationsFactory = new Mock<IProviderServiceOperationsFactory>();
        serviceOperationsFactory.Setup(f => f.GetServiceOperations("coolify")).Returns(coolifyOperations.Object);

        var readiness = new Mock<IDeploymentReadinessService>();
        readiness.Setup(r => r.ScanProjectAsync(projectId, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeploymentReadinessResult(true, "sha", true, [], []));

        var http = new StubHttpMessageHandler();
        http.SetResponse(
            "https://web.example.com/",
            """<html><head><script src="main-abc123.js" type="module"></script></head><body></body></html>""",
            "text/html");
        http.SetResponse(
            "https://web.example.com/main-abc123.js",
            "console.log('no api url baked in');",
            "application/javascript");

        var tokens = new Mock<IProviderCredentialTokenService>();
        tokens.Setup(t => t.GetTokenAsync(It.IsAny<ProviderCredential>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("token");

        var service = CreateService(
            db,
            factory,
            serviceOperationsFactory,
            tokens,
            applicationUrlResolverFactory: resolverFactory,
            deploymentReadiness: readiness,
            httpClientFactory: new StubHttpClientFactory(http));

        await service.WireServerTargetAfterWebsiteDeployAsync(deployment.Id, api, CancellationToken.None);

        coolifyOperations.Verify(o => o.RedeployServiceAsync(
            It.IsAny<ProviderCredentials>(),
            "app_web",
            It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>
    /// The same app's live recheck: the rebuild that actually fired came from the wiring that runs before the
    /// API deploys, which ran the same sync and asked Coolify to rebuild the site whose own deploy was queued.
    /// </summary>
    [Fact]
    public async Task WireBeforeServerDeploy_DoesNotRebuildASiteWhoseOwnDeployInThisRunHasNotFinished()
    {
        await using var db = CreateDb();
        var projectId = await SeedCoolifyDualTargetProjectAsync(db);
        var deployment = await db.Deployments.Include(d => d.Targets).ThenInclude(t => t.DeployTarget).SingleAsync();
        var site = deployment.Targets.Single(t => t.DeployTarget!.ProviderProjectId == "app_web");
        site.Status = DeploymentStatuses.Pending;
        site.DeployUrl = null;
        await db.SaveChangesAsync();
        var api = deployment.Targets.Single(t => t.DeployTarget!.ProviderProjectId == "app_api");

        var coolifyManagement = new Mock<IProviderManagement>();
        coolifyManagement.SetupGet(m => m.ProviderName).Returns("coolify");
        coolifyManagement.Setup(m => m.ListEnvVarsAsync(
                It.IsAny<ProviderCredentials>(),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new ProviderEnvVar("env_1", "API_URL", "https://api.example.com", "plain", [], false)
            ]);

        var coolifyOperations = new Mock<IProviderServiceOperations>();
        coolifyOperations.SetupGet(o => o.ProviderName).Returns("coolify");
        coolifyOperations.Setup(o => o.RedeployServiceAsync(
                It.IsAny<ProviderCredentials>(),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var urlResolver = new Mock<IProviderApplicationUrlResolver>();
        urlResolver.SetupGet(r => r.ProviderName).Returns("coolify");
        urlResolver.Setup(r => r.ResolveApplicationUrlAsync(
                It.IsAny<ProviderCredentials>(),
                "app_api",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync("https://api.example.com");
        urlResolver.Setup(r => r.ResolveApplicationUrlAsync(
                It.IsAny<ProviderCredentials>(),
                "app_web",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync("https://web.example.com");

        var resolverFactory = new Mock<IProviderApplicationUrlResolverFactory>();
        resolverFactory.Setup(f => f.GetResolver("coolify")).Returns(urlResolver.Object);

        var factory = new Mock<IProviderManagementFactory>();
        factory.Setup(f => f.GetManagement("coolify")).Returns(coolifyManagement.Object);

        var serviceOperationsFactory = new Mock<IProviderServiceOperationsFactory>();
        serviceOperationsFactory.Setup(f => f.GetServiceOperations("coolify")).Returns(coolifyOperations.Object);

        var readiness = new Mock<IDeploymentReadinessService>();
        readiness.Setup(r => r.ScanProjectAsync(projectId, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeploymentReadinessResult(true, "sha", true, [], []));

        var http = new StubHttpMessageHandler();
        http.SetResponse(
            "https://web.example.com/",
            """<html><head><script src="main-abc123.js" type="module"></script></head><body></body></html>""",
            "text/html");
        http.SetResponse(
            "https://web.example.com/main-abc123.js",
            "console.log('no api url baked in');",
            "application/javascript");

        var tokens = new Mock<IProviderCredentialTokenService>();
        tokens.Setup(t => t.GetTokenAsync(It.IsAny<ProviderCredential>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("token");

        var service = CreateService(
            db,
            factory,
            serviceOperationsFactory,
            tokens,
            applicationUrlResolverFactory: resolverFactory,
            deploymentReadiness: readiness,
            httpClientFactory: new StubHttpClientFactory(http));

        await service.WireServerTargetBeforeRailwayDeployAsync(deployment.Id, api, CancellationToken.None);

        coolifyOperations.Verify(o => o.RedeployServiceAsync(
            It.IsAny<ProviderCredentials>(),
            "app_web",
            It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>
    /// The notes test app's third creation (2026-12-15): after the site deployed, the wiring rebuilt the API,
    /// though references own the API's settings and the sync wrote nothing to it. Every site deploy cost an
    /// API rebuild for nothing.
    /// </summary>
    [Fact]
    public async Task ASyncThatWroteNothingToACoolifyServer_DoesNotRebuildIt()
    {
        await using var db = CreateDb();
        var projectId = await SeedCoolifyDualTargetProjectAsync(db);
        var serverId = (await db.DeployTargets.SingleAsync(t => t.ProviderProjectId == "app_api")).Id;

        var coolifyManagement = new Mock<IProviderManagement>();
        coolifyManagement.SetupGet(m => m.ProviderName).Returns("coolify");
        coolifyManagement.Setup(m => m.ListEnvVarsAsync(
                It.IsAny<ProviderCredentials>(),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new ProviderEnvVar("env_1", "API_URL", "https://api.example.com", "plain", [], false)
            ]);

        var coolifyOperations = new Mock<IProviderServiceOperations>();
        coolifyOperations.SetupGet(o => o.ProviderName).Returns("coolify");
        coolifyOperations.Setup(o => o.RedeployServiceAsync(
                It.IsAny<ProviderCredentials>(),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var urlResolver = new Mock<IProviderApplicationUrlResolver>();
        urlResolver.SetupGet(r => r.ProviderName).Returns("coolify");
        urlResolver.Setup(r => r.ResolveApplicationUrlAsync(
                It.IsAny<ProviderCredentials>(),
                "app_api",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync("https://api.example.com");
        urlResolver.Setup(r => r.ResolveApplicationUrlAsync(
                It.IsAny<ProviderCredentials>(),
                "app_web",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync("https://web.example.com");

        var resolverFactory = new Mock<IProviderApplicationUrlResolverFactory>();
        resolverFactory.Setup(f => f.GetResolver("coolify")).Returns(urlResolver.Object);

        var factory = new Mock<IProviderManagementFactory>();
        factory.Setup(f => f.GetManagement("coolify")).Returns(coolifyManagement.Object);

        var serviceOperationsFactory = new Mock<IProviderServiceOperationsFactory>();
        serviceOperationsFactory.Setup(f => f.GetServiceOperations("coolify")).Returns(coolifyOperations.Object);

        var readiness = new Mock<IDeploymentReadinessService>();
        readiness.Setup(r => r.ScanProjectAsync(projectId, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeploymentReadinessResult(true, "sha", true, [], []));

        var http = new StubHttpMessageHandler();
        http.SetResponse(
            "https://web.example.com/",
            """<html><head><script src="main-abc123.js" type="module"></script></head><body></body></html>""",
            "text/html");
        http.SetResponse(
            "https://web.example.com/main-abc123.js",
            "console.log('no api url baked in');",
            "application/javascript");

        var tokens = new Mock<IProviderCredentialTokenService>();
        tokens.Setup(t => t.GetTokenAsync(It.IsAny<ProviderCredential>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("token");

        var service = CreateService(
            db,
            factory,
            serviceOperationsFactory,
            tokens,
            applicationUrlResolverFactory: resolverFactory,
            deploymentReadiness: readiness,
            httpClientFactory: new StubHttpClientFactory(http));

        await service.SyncCrossProviderEnvironmentAsync(
            projectId,
            new EnvironmentSyncOptions(
                RedeployRailwayAfterUpdate: true,
                RunVerification: false,
                Source: "deploy",
                SkipCoolifyServerEnvWritesForTargetId: serverId),
            CancellationToken.None);

        coolifyOperations.Verify(o => o.RedeployServiceAsync(
            It.IsAny<ProviderCredentials>(),
            "app_api",
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task SyncCrossProviderEnvironmentAsync_DetectsCoolifyDriftBeforeApply()
    {
        await using var db = CreateDb();
        var projectId = await SeedCoolifyDualTargetProjectAsync(db);

        var coolifyManagement = new Mock<IProviderManagement>();
        coolifyManagement.SetupGet(m => m.ProviderName).Returns("coolify");
        coolifyManagement.Setup(m => m.ListEnvVarsAsync(
                It.IsAny<ProviderCredentials>(),
                "app_web",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new ProviderEnvVar("env_1", "API_URL", "https://wrong.example.com", "plain", [], false)
            ]);
        coolifyManagement.Setup(m => m.ListEnvVarsAsync(
                It.IsAny<ProviderCredentials>(),
                "app_api",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new ProviderEnvVar("env_2", "App__FrontendUrl", "https://wrong-web.example.com", "plain", [], false)
            ]);

        var coolifyOperations = new Mock<IProviderServiceOperations>();
        coolifyOperations.SetupGet(o => o.ProviderName).Returns("coolify");
        coolifyOperations.Setup(o => o.RedeployServiceAsync(
                It.IsAny<ProviderCredentials>(),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var urlResolver = new Mock<IProviderApplicationUrlResolver>();
        urlResolver.SetupGet(r => r.ProviderName).Returns("coolify");
        urlResolver.Setup(r => r.ResolveApplicationUrlAsync(
                It.IsAny<ProviderCredentials>(),
                "app_api",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync("https://api.example.com");
        urlResolver.Setup(r => r.ResolveApplicationUrlAsync(
                It.IsAny<ProviderCredentials>(),
                "app_web",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync("https://web.example.com");

        var resolverFactory = new Mock<IProviderApplicationUrlResolverFactory>();
        resolverFactory.Setup(f => f.GetResolver("coolify")).Returns(urlResolver.Object);

        var factory = new Mock<IProviderManagementFactory>();
        factory.Setup(f => f.GetManagement("coolify")).Returns(coolifyManagement.Object);

        var serviceOperationsFactory = new Mock<IProviderServiceOperationsFactory>();
        serviceOperationsFactory.Setup(f => f.GetServiceOperations("coolify")).Returns(coolifyOperations.Object);

        var tokens = new Mock<IProviderCredentialTokenService>();
        tokens.Setup(t => t.GetTokenAsync(It.IsAny<ProviderCredential>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("token");

        var service = CreateService(
            db,
            factory,
            serviceOperationsFactory,
            tokens,
            applicationUrlResolverFactory: resolverFactory);

        var result = await service.SyncCrossProviderEnvironmentAsync(
            projectId,
            new EnvironmentSyncOptions(
                DetectDriftOnly: true,
                RunVerification: false,
                Source: "scheduled"),
            CancellationToken.None);

        Assert.True(result.DriftDetected);
        Assert.Contains(result.DriftDetails, detail => detail.Contains("Coolify API_URL mismatch", StringComparison.Ordinal));
        Assert.Contains(result.DriftDetails, detail => detail.Contains("Coolify App__FrontendUrl mismatch", StringComparison.Ordinal));
    }

    private sealed record SplitOriginSyncMocks(
        Mock<IProviderManagementFactory> Factory,
        Mock<IProviderServiceOperationsFactory> ServiceOperationsFactory,
        Mock<IProviderCredentialTokenService> Tokens,
        Mock<IProviderFactory> ProviderFactory,
        Mock<IDeploymentProvider> DeploymentProvider,
        Mock<IGitHubService> GitHubService,
        Mock<IDeploymentReadinessService> Readiness,
        StubHttpMessageHandler Http);

    /// <summary>
    /// Mocks a healthy split-origin project: Vercel env vars already correct (hidden values),
    /// repo vercel.json already SPA-only, so the sync reaches the deployed-SPA probe instead
    /// of redeploying for env drift or vercel.json changes.
    /// </summary>
    private static SplitOriginSyncMocks CreateSplitOriginSyncMocks(string bundleContent)
    {
        var vercelManagement = new Mock<IProviderManagement>();
        vercelManagement.SetupGet(m => m.ProviderName).Returns("vercel");
        vercelManagement.Setup(m => m.ListEnvVarsAsync(
                It.IsAny<ProviderCredentials>(),
                "prj_web",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new ProviderEnvVar("env_0", "DEPLOYAI_API_URL", string.Empty, "encrypted", [], true),
                new ProviderEnvVar("env_1", "API_BASE_URL", string.Empty, "encrypted", [], true),
                new ProviderEnvVar("env_2", "IDAARA_API_URL", string.Empty, "encrypted", [], true),
                new ProviderEnvVar("env_3", "NG_APP_API_URL", string.Empty, "encrypted", [], true),
                new ProviderEnvVar("env_4", "API_URL", string.Empty, "encrypted", [], true)
            ]);
        var proxySupport = vercelManagement.As<IWebsiteApiProxySupport>();
        proxySupport.Setup(p => p.ResolvePublicWebsiteUrlAsync(
                It.IsAny<ProviderCredentials>(),
                "prj_web",
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync("https://idaara-livid.vercel.app");
        proxySupport.Setup(p => p.ListProductionWebsiteOriginsAsync(
                It.IsAny<ProviderCredentials>(),
                "prj_web",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(["https://idaara-livid.vercel.app"]);
        proxySupport.Setup(p => p.GetLatestProductionDeploymentIdAsync(
                It.IsAny<ProviderCredentials>(),
                "prj_web",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync("dpl_current");
        proxySupport.Setup(p => p.AssignProductionDomainsToDeploymentAsync(
                It.IsAny<ProviderCredentials>(),
                "prj_web",
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var railwayManagement = new Mock<IProviderManagement>();
        railwayManagement.SetupGet(m => m.ProviderName).Returns("railway");
        railwayManagement.Setup(m => m.ListEnvVarsAsync(
                It.IsAny<ProviderCredentials>(),
                "svc_api|env_1",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var railwayOperations = new Mock<IProviderServiceOperations>();
        railwayOperations.SetupGet(o => o.ProviderName).Returns("railway");
        railwayOperations.Setup(o => o.GetServiceStatusAsync(
                It.IsAny<ProviderCredentials>(),
                "svc_api|env_1",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProviderServiceStatus("running", "https://api.example.com", null));

        var factory = new Mock<IProviderManagementFactory>();
        factory.Setup(f => f.GetManagement("vercel")).Returns(vercelManagement.Object);
        factory.Setup(f => f.GetManagement("railway")).Returns(railwayManagement.Object);

        var serviceOperationsFactory = new Mock<IProviderServiceOperationsFactory>();
        serviceOperationsFactory.Setup(f => f.GetServiceOperations("railway")).Returns(railwayOperations.Object);

        var tokens = new Mock<IProviderCredentialTokenService>();
        tokens.Setup(t => t.GetTokenAsync(It.IsAny<ProviderCredential>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("token");

        var deploymentProvider = new Mock<IDeploymentProvider>();
        deploymentProvider.SetupGet(p => p.ProviderName).Returns("vercel");
        deploymentProvider.Setup(p => p.TriggerDeploymentAsync(
                It.IsAny<ProviderCredentials>(),
                "prj_web",
                It.IsAny<string>(),
                It.IsAny<IReadOnlyDictionary<string, string>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeploymentResponse("dpl_new", "https://idaara-livid.vercel.app"));

        var providerFactory = new Mock<IProviderFactory>();
        providerFactory.Setup(f => f.GetProvider("vercel")).Returns(deploymentProvider.Object);

        // vercel.json in the repo is already the canonical SPA-only content, so
        // EnsureSplitOriginVercelJsonAsync makes no commit and no redeploy is queued for it.
        var websiteConfig = DeployTargetConfig.Parse("""{"role":"website","framework":"angular"}""");
        VercelJsonRewrites.TryBuildSpaOnlyContent(null, websiteConfig, out var spaOnlyVercelJson);
        var gitHubService = new Mock<IGitHubService>();
        gitHubService.Setup(g => g.GetFileMetadataAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitHubFileMetadata(spaOnlyVercelJson, "sha-existing"));

        var readiness = new Mock<IDeploymentReadinessService>();

        var http = new StubHttpMessageHandler();
        http.SetResponse(
            "https://idaara-livid.vercel.app/",
            """<html><head><script src="main-abc123.js" type="module"></script></head><body></body></html>""",
            "text/html");
        http.SetResponse("https://idaara-livid.vercel.app/main-abc123.js", bundleContent, "application/javascript");

        return new SplitOriginSyncMocks(
            factory,
            serviceOperationsFactory,
            tokens,
            providerFactory,
            deploymentProvider,
            gitHubService,
            readiness,
            http);
    }

    private static FrontendEnvironmentWiringService CreateSplitOriginService(
        DeployAIDbContext db,
        SplitOriginSyncMocks mocks) =>
        CreateService(
            db,
            mocks.Factory,
            mocks.ServiceOperationsFactory,
            mocks.Tokens,
            mocks.ProviderFactory,
            mocks.GitHubService,
            deploymentReadiness: mocks.Readiness,
            httpClientFactory: new StubHttpClientFactory(mocks.Http));

    private static async Task<Guid> SeedDualTargetProjectAsync(DeployAIDbContext db)
    {
        var userId = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        var vercelCredentialId = Guid.NewGuid();
        var railwayCredentialId = Guid.NewGuid();
        var vercelTargetId = Guid.NewGuid();
        var railwayTargetId = Guid.NewGuid();

        db.Users.Add(new User
        {
            Id = userId,
            GitHubId = 2,
            GitHubLogin = "sync-tester",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        });
        db.ProviderCredentials.AddRange(
            new ProviderCredential
            {
                Id = vercelCredentialId,
                UserId = userId,
                ProviderName = "vercel",
                Label = "Vercel",
                TokenEncrypted = [1],
                CreatedAt = DateTimeOffset.UtcNow
            },
            new ProviderCredential
            {
                Id = railwayCredentialId,
                UserId = userId,
                ProviderName = "railway",
                Label = "Railway",
                TokenEncrypted = [2],
                CreatedAt = DateTimeOffset.UtcNow
            });
        db.Projects.Add(new Project
        {
            Id = projectId,
            UserId = userId,
            Name = "iDaara",
            GitHubRepoFullName = "tester/idaara",
            DefaultBranch = "main",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            DeployTargets =
            [
                new DeployTarget
                {
                    Id = vercelTargetId,
                    ProjectId = projectId,
                    ProviderName = "vercel",
                    CredentialId = vercelCredentialId,
                    ProviderProjectId = "prj_web",
                    ConfigJson = """{"role":"website","framework":"angular"}""",
                    CreatedAt = DateTimeOffset.UtcNow
                },
                new DeployTarget
                {
                    Id = railwayTargetId,
                    ProjectId = projectId,
                    ProviderName = "railway",
                    CredentialId = railwayCredentialId,
                    ProviderProjectId = "svc_api|env_1",
                    ConfigJson = """{"role":"server","framework":"dotnet"}""",
                    CreatedAt = DateTimeOffset.UtcNow
                }
            ]
        });
        await db.SaveChangesAsync();
        return projectId;
    }

    internal static async Task<Guid> SeedCoolifyDualTargetProjectAsync(DeployAIDbContext db)
    {
        var userId = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        var coolifyCredentialId = Guid.NewGuid();
        var websiteTargetId = Guid.NewGuid();
        var serverTargetId = Guid.NewGuid();
        var deploymentId = Guid.NewGuid();

        db.Users.Add(new User
        {
            Id = userId,
            GitHubId = 1,
            GitHubLogin = "tester",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        });
        db.ProviderCredentials.Add(new ProviderCredential
        {
            Id = coolifyCredentialId,
            UserId = userId,
            ProviderName = "coolify",
            Label = "Coolify",
            TokenEncrypted = [1, 2, 3],
            CreatedAt = DateTimeOffset.UtcNow
        });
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
                    CredentialId = coolifyCredentialId,
                    ProviderProjectId = "app_web",
                    ConfigJson = """{"role":"website","framework":"angular"}""",
                    CreatedAt = DateTimeOffset.UtcNow
                },
                new DeployTarget
                {
                    Id = serverTargetId,
                    ProjectId = projectId,
                    ProviderName = "coolify",
                    CredentialId = coolifyCredentialId,
                    ProviderProjectId = "app_api",
                    ConfigJson = """{"role":"server","framework":"dotnet"}""",
                    CreatedAt = DateTimeOffset.UtcNow
                }
            ]
        });
        db.Deployments.Add(new Deployment
        {
            Id = deploymentId,
            ProjectId = projectId,
            Branch = "main",
            TriggeredBy = "user",
            Status = DeploymentStatuses.Success,
            CreatedAt = DateTimeOffset.UtcNow,
            Targets =
            [
                new DeploymentTarget
                {
                    Id = Guid.NewGuid(),
                    DeploymentId = deploymentId,
                    DeployTargetId = serverTargetId,
                    ProviderName = "coolify",
                    Status = DeploymentStatuses.Success,
                    DeployUrl = "https://api.example.com",
                    CompletedAt = DateTimeOffset.UtcNow
                },
                new DeploymentTarget
                {
                    Id = Guid.NewGuid(),
                    DeploymentId = deploymentId,
                    DeployTargetId = websiteTargetId,
                    ProviderName = "coolify",
                    Status = DeploymentStatuses.Success,
                    DeployUrl = "https://web.example.com",
                    CompletedAt = DateTimeOffset.UtcNow
                }
            ]
        });
        await db.SaveChangesAsync();
        return projectId;
    }

    [Fact]
    public async Task SyncCrossProviderEnvironmentAsync_SkipsSingleTargetComposeProject()
    {
        // Regression: a single-origin compose project has ONE coolify target wearing both
        // hats. The provider-name fallbacks resolved it as website AND server, and the sync
        // then ran Railway-shaped work against a Coolify uuid — throwing
        // "This Railway connection is missing setup details" after a successful deploy and
        // flipping the whole deployment to failed (live deployment 33e4a6ec, 2026-07-24).
        await using var db = CreateDb();
        var userId = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        var credentialId = Guid.NewGuid();
        db.Users.Add(new User
        {
            Id = userId,
            GitHubId = 1,
            GitHubLogin = "tester",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        });
        db.ProviderCredentials.Add(new ProviderCredential
        {
            Id = credentialId,
            UserId = userId,
            ProviderName = "coolify",
            Label = "Coolify",
            TokenEncrypted = [1],
            CreatedAt = DateTimeOffset.UtcNow
        });
        db.Projects.Add(new Project
        {
            Id = projectId,
            UserId = userId,
            Name = "Compose app",
            GitHubRepoFullName = "tester/compose-app",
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
                    ProviderProjectId = "poffi7lmosoe9xb9kscx3ibj",
                    ConfigJson = """{"role":"website","framework":"angular"}""",
                    CreatedAt = DateTimeOffset.UtcNow
                }
            ]
        });
        await db.SaveChangesAsync();

        var managementFactory = new Mock<IProviderManagementFactory>();
        var service = CreateService(
            db,
            managementFactory,
            new Mock<IProviderServiceOperationsFactory>(),
            new Mock<IProviderCredentialTokenService>());

        var result = await service.SyncCrossProviderEnvironmentAsync(
            projectId,
            new EnvironmentSyncOptions(Source: "deploy"),
            CancellationToken.None);

        Assert.True(result.Skipped);
        Assert.Contains("Single-target", result.SkipReason);
        managementFactory.Verify(f => f.GetManagement(It.IsAny<string>()), Times.Never);
    }

    internal static DeployAIDbContext CreateDb()
    {
        var options = new DbContextOptionsBuilder<DeployAIDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        return new DeployAIDbContext(options);
    }

    private static async Task<Guid> SeedDualTargetDeploymentAsync(DeployAIDbContext db)
    {
        var userId = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        var vercelCredentialId = Guid.NewGuid();
        var railwayCredentialId = Guid.NewGuid();
        var vercelTargetId = Guid.NewGuid();
        var railwayTargetId = Guid.NewGuid();
        var deploymentId = Guid.NewGuid();

        db.Users.Add(new User
        {
            Id = userId,
            GitHubId = 1,
            GitHubLogin = "tester",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        });
        db.ProviderCredentials.AddRange(
            new ProviderCredential
            {
                Id = vercelCredentialId,
                UserId = userId,
                ProviderName = "vercel",
                Label = "Vercel",
                TokenEncrypted = [1],
                CreatedAt = DateTimeOffset.UtcNow
            },
            new ProviderCredential
            {
                Id = railwayCredentialId,
                UserId = userId,
                ProviderName = "railway",
                Label = "Railway",
                TokenEncrypted = [2],
                CreatedAt = DateTimeOffset.UtcNow
            });
        db.Projects.Add(new Project
        {
            Id = projectId,
            UserId = userId,
            Name = "Demo",
            GitHubRepoFullName = "tester/demo",
            DefaultBranch = "main",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            DeployTargets =
            [
                new DeployTarget
                {
                    Id = vercelTargetId,
                    ProjectId = projectId,
                    ProviderName = "vercel",
                    CredentialId = vercelCredentialId,
                    ProviderProjectId = "prj_web",
                    ConfigJson = """{"role":"website","framework":"angular"}""",
                    CreatedAt = DateTimeOffset.UtcNow
                },
                new DeployTarget
                {
                    Id = railwayTargetId,
                    ProjectId = projectId,
                    ProviderName = "railway",
                    CredentialId = railwayCredentialId,
                    ProviderProjectId = "svc_api|env_1",
                    ConfigJson = """{"role":"server","framework":"dotnet"}""",
                    CreatedAt = DateTimeOffset.UtcNow
                }
            ]
        });
        db.Deployments.Add(new Deployment
        {
            Id = deploymentId,
            ProjectId = projectId,
            Branch = "main",
            TriggeredBy = "user",
            Status = DeploymentStatuses.InProgress,
            CreatedAt = DateTimeOffset.UtcNow,
            Targets =
            [
                new DeploymentTarget
                {
                    Id = Guid.NewGuid(),
                    DeploymentId = deploymentId,
                    DeployTargetId = railwayTargetId,
                    ProviderName = "railway",
                    Status = DeploymentStatuses.Success,
                    DeployUrl = "https://api.example.com"
                },
                new DeploymentTarget
                {
                    Id = Guid.NewGuid(),
                    DeploymentId = deploymentId,
                    DeployTargetId = vercelTargetId,
                    ProviderName = "vercel",
                    Status = DeploymentStatuses.InProgress
                }
            ]
        });
        await db.SaveChangesAsync();
        return deploymentId;
    }

    /// <summary>
    /// A single-origin compose project: one DeployTarget standing for both halves, which is why
    /// the dual-target load finds no server and every website in this shape came out of the
    /// pre-deploy wiring untouched.
    /// </summary>
    private static async Task<Guid> SeedComposeDeploymentAsync(DeployAIDbContext db, string websiteFramework)
    {
        var userId = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        var credentialId = Guid.NewGuid();
        var composeTargetId = Guid.NewGuid();
        var deploymentId = Guid.NewGuid();

        db.Users.Add(new User
        {
            Id = userId,
            GitHubId = 7,
            GitHubLogin = "compose-tester",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        });
        db.ProviderCredentials.Add(new ProviderCredential
        {
            Id = credentialId,
            UserId = userId,
            ProviderName = "coolify",
            Label = "Coolify",
            TokenEncrypted = [1, 2, 3],
            CreatedAt = DateTimeOffset.UtcNow
        });
        db.Projects.Add(new Project
        {
            Id = projectId,
            UserId = userId,
            Name = "Compose stack",
            GitHubRepoFullName = "tester/compose",
            DefaultBranch = "main",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            DeployTargets =
            [
                new DeployTarget
                {
                    Id = composeTargetId,
                    ProjectId = projectId,
                    ProviderName = "coolify",
                    CredentialId = credentialId,
                    ProviderProjectId = "app_compose",
                    ConfigJson = $$"""
                        {
                          "role": "website",
                          "framework": "{{websiteFramework}}",
                          "composeFileLocation": "docker-compose.coolify.yml",
                          "composeServerDirectory": "server",
                          "composeServerFramework": "dotnet"
                        }
                        """,
                    CreatedAt = DateTimeOffset.UtcNow
                }
            ]
        });
        db.Deployments.Add(new Deployment
        {
            Id = deploymentId,
            ProjectId = projectId,
            Branch = "main",
            TriggeredBy = "user",
            Status = DeploymentStatuses.InProgress,
            CreatedAt = DateTimeOffset.UtcNow,
            Targets =
            [
                new DeploymentTarget
                {
                    Id = Guid.NewGuid(),
                    DeploymentId = deploymentId,
                    DeployTargetId = composeTargetId,
                    ProviderName = "coolify",
                    Status = DeploymentStatuses.InProgress
                }
            ]
        });
        await db.SaveChangesAsync();
        return deploymentId;
    }

    internal static async Task<Guid> SeedCoolifyDualTargetDeploymentAsync(DeployAIDbContext db)
    {
        var userId = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        var coolifyCredentialId = Guid.NewGuid();
        var websiteTargetId = Guid.NewGuid();
        var serverTargetId = Guid.NewGuid();
        var deploymentId = Guid.NewGuid();

        db.Users.Add(new User
        {
            Id = userId,
            GitHubId = 1,
            GitHubLogin = "tester",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        });
        db.ProviderCredentials.Add(new ProviderCredential
        {
            Id = coolifyCredentialId,
            UserId = userId,
            ProviderName = "coolify",
            Label = "Coolify",
            TokenEncrypted = [1, 2, 3],
            CreatedAt = DateTimeOffset.UtcNow
        });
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
                    CredentialId = coolifyCredentialId,
                    ProviderProjectId = "app_web",
                    ConfigJson = """{"role":"website","framework":"angular"}""",
                    CreatedAt = DateTimeOffset.UtcNow
                },
                new DeployTarget
                {
                    Id = serverTargetId,
                    ProjectId = projectId,
                    ProviderName = "coolify",
                    CredentialId = coolifyCredentialId,
                    ProviderProjectId = "app_api",
                    ConfigJson = """{"role":"server","framework":"dotnet"}""",
                    CreatedAt = DateTimeOffset.UtcNow
                }
            ]
        });
        db.Deployments.Add(new Deployment
        {
            Id = deploymentId,
            ProjectId = projectId,
            Branch = "main",
            TriggeredBy = "user",
            Status = DeploymentStatuses.InProgress,
            CreatedAt = DateTimeOffset.UtcNow,
            Targets =
            [
                new DeploymentTarget
                {
                    Id = Guid.NewGuid(),
                    DeploymentId = deploymentId,
                    DeployTargetId = serverTargetId,
                    ProviderName = "coolify",
                    Status = DeploymentStatuses.Success,
                    DeployUrl = "https://api.example.com"
                },
                new DeploymentTarget
                {
                    Id = Guid.NewGuid(),
                    DeploymentId = deploymentId,
                    DeployTargetId = websiteTargetId,
                    ProviderName = "coolify",
                    Status = DeploymentStatuses.InProgress
                }
            ]
        });
        await db.SaveChangesAsync();
        return deploymentId;
    }

    internal static FrontendEnvironmentWiringService CreateService(
        DeployAIDbContext db,
        Mock<IProviderManagementFactory> managementFactory,
        Mock<IProviderServiceOperationsFactory> serviceOperationsFactory,
        Mock<IProviderCredentialTokenService> tokens,
        Mock<IProviderFactory>? providerFactory = null,
        Mock<IGitHubService>? gitHubService = null,
        Mock<IEncryptionService>? encryption = null,
        Mock<IDeploymentReadinessService>? deploymentReadiness = null,
        IHttpClientFactory? httpClientFactory = null,
        Mock<IProviderApplicationUrlResolverFactory>? applicationUrlResolverFactory = null)
    {
        gitHubService ??= new Mock<IGitHubService>();
        gitHubService.Setup(g => g.GetFileMetadataAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitHubFileMetadata(
                """
                {
                  "rewrites": [
                    { "source": "/api/:path*", "destination": "https://api.example.com/api/:path*" },
                    { "source": "/hubs/:path*", "destination": "https://api.example.com/hubs/:path*" },
                    { "source": "/(.*)", "destination": "/index.html" }
                  ]
                }
                """,
                "sha-existing"));

        var deploymentVerification = new Mock<IDeploymentVerificationService>();
        deploymentVerification
            .Setup(v => v.VerifyAsync(It.IsAny<Guid>(), DeploymentVerificationScope.Both, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeploymentVerificationResult(true, "both", [], DateTimeOffset.UtcNow));

        return new FrontendEnvironmentWiringService(
            db,
            managementFactory.Object,
            serviceOperationsFactory.Object,
            (providerFactory ?? new Mock<IProviderFactory>()).Object,
            (applicationUrlResolverFactory ?? new Mock<IProviderApplicationUrlResolverFactory>()).Object,
            tokens.Object,
            gitHubService.Object,
            (encryption ?? CreateEncryptionMock()).Object,
            httpClientFactory ?? new StubHttpClientFactory(new StubHttpMessageHandler()),
            (deploymentReadiness ?? new Mock<IDeploymentReadinessService>()).Object,
            deploymentVerification.Object);
    }

    private static Mock<IEncryptionService> CreateEncryptionMock()
    {
        var encryption = new Mock<IEncryptionService>();
        encryption.Setup(e => e.Decrypt(It.IsAny<byte[]>())).Returns("gh-token");
        return encryption;
    }

    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly Dictionary<string, Func<HttpResponseMessage>> _responses =
            new(StringComparer.OrdinalIgnoreCase);

        public void SetResponse(string url, string content, string mediaType)
        {
            _responses[url] = () => new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(content, System.Text.Encoding.UTF8, mediaType)
            };
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromResult(_responses.TryGetValue(request.RequestUri!.ToString(), out var factory)
                ? factory()
                : new HttpResponseMessage(System.Net.HttpStatusCode.NotFound)
                {
                    Content = new StringContent(string.Empty)
                });
    }

    [Fact]
    public async Task SyncCrossProviderEnvironmentAsync_SyncsBothPairs_WhenProjectHasVercelRailwayAndCoolifyPairs()
    {
        // Regression test for the bug where a project with two complete provider pairs (Vercel+Railway
        // and Coolify+Coolify) only ever had one pair synced - whichever FindWebsiteDeployTarget/
        // FindServerDeployTarget matched first - silently starving the other pair of CORS/env wiring
        // and drift detection forever. Both pairs must be evaluated now.
        await using var db = CreateDb();
        var projectId = await SeedMixedDualPairProjectAsync(db);

        var vercelManagement = new Mock<IProviderManagement>();
        vercelManagement.SetupGet(m => m.ProviderName).Returns("vercel");
        vercelManagement.Setup(m => m.ListEnvVarsAsync(
                It.IsAny<ProviderCredentials>(),
                "prj_web",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new ProviderEnvVar("env_1", "API_URL", "https://wrong.example.com", "encrypted", [], false)
            ]);
        vercelManagement.As<IWebsiteApiProxySupport>()
            .Setup(p => p.ResolvePublicWebsiteUrlAsync(
                It.IsAny<ProviderCredentials>(),
                "prj_web",
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync("https://idaara-livid.vercel.app");

        var railwayManagement = new Mock<IProviderManagement>();
        railwayManagement.SetupGet(m => m.ProviderName).Returns("railway");
        railwayManagement.Setup(m => m.ListEnvVarsAsync(
                It.IsAny<ProviderCredentials>(),
                "svc_api|env_1",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new ProviderEnvVar("env_1", "App__FrontendUrl", "https://idaara.vercel.app", "plain", [], false)
            ]);

        var coolifyManagement = new Mock<IProviderManagement>();
        coolifyManagement.SetupGet(m => m.ProviderName).Returns("coolify");
        coolifyManagement.Setup(m => m.ListEnvVarsAsync(
                It.IsAny<ProviderCredentials>(),
                "app_web",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new ProviderEnvVar("env_1", "API_URL", "https://wrong.example.com", "plain", [], false)
            ]);
        coolifyManagement.Setup(m => m.ListEnvVarsAsync(
                It.IsAny<ProviderCredentials>(),
                "app_api",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                new ProviderEnvVar("env_2", "App__FrontendUrl", "https://wrong-web.example.com", "plain", [], false)
            ]);

        var railwayOperations = new Mock<IProviderServiceOperations>();
        railwayOperations.SetupGet(o => o.ProviderName).Returns("railway");
        railwayOperations.Setup(o => o.GetServiceStatusAsync(
                It.IsAny<ProviderCredentials>(),
                "svc_api|env_1",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProviderServiceStatus("running", "https://api.example.com", null));

        var urlResolver = new Mock<IProviderApplicationUrlResolver>();
        urlResolver.SetupGet(r => r.ProviderName).Returns("coolify");
        urlResolver.Setup(r => r.ResolveApplicationUrlAsync(
                It.IsAny<ProviderCredentials>(),
                "app_api",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync("https://coolify-api.example.com");
        urlResolver.Setup(r => r.ResolveApplicationUrlAsync(
                It.IsAny<ProviderCredentials>(),
                "app_web",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync("https://coolify-web.example.com");

        var resolverFactory = new Mock<IProviderApplicationUrlResolverFactory>();
        resolverFactory.Setup(f => f.GetResolver("coolify")).Returns(urlResolver.Object);

        var factory = new Mock<IProviderManagementFactory>();
        factory.Setup(f => f.GetManagement("vercel")).Returns(vercelManagement.Object);
        factory.Setup(f => f.GetManagement("railway")).Returns(railwayManagement.Object);
        factory.Setup(f => f.GetManagement("coolify")).Returns(coolifyManagement.Object);

        var serviceOperationsFactory = new Mock<IProviderServiceOperationsFactory>();
        serviceOperationsFactory.Setup(f => f.GetServiceOperations("railway")).Returns(railwayOperations.Object);

        var tokens = new Mock<IProviderCredentialTokenService>();
        tokens.Setup(t => t.GetTokenAsync(It.IsAny<ProviderCredential>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("token");

        var service = CreateService(
            db,
            factory,
            serviceOperationsFactory,
            tokens,
            applicationUrlResolverFactory: resolverFactory);

        var result = await service.SyncCrossProviderEnvironmentAsync(
            projectId,
            new EnvironmentSyncOptions(
                DetectDriftOnly: true,
                RunVerification: false,
                Source: "scheduled"),
            CancellationToken.None);

        Assert.True(result.DriftDetected);
        Assert.Contains(result.DriftDetails, detail => detail.Contains("Vercel API_URL mismatch", StringComparison.Ordinal));
        Assert.Contains(result.DriftDetails, detail => detail.Contains("Railway App__FrontendUrl mismatch", StringComparison.Ordinal));
        Assert.Contains(result.DriftDetails, detail => detail.Contains("Coolify API_URL mismatch", StringComparison.Ordinal));
        Assert.Contains(result.DriftDetails, detail => detail.Contains("Coolify App__FrontendUrl mismatch", StringComparison.Ordinal));
    }


    /// <summary>
    /// A single project with two complete provider pairs at once: Vercel (website) + Railway
    /// (server), and Coolify (website) + Coolify (server) full-stack - the scenario that used to
    /// leave one pair permanently un-synced because resolution picked only the first match.
    /// </summary>
    private static async Task<Guid> SeedMixedDualPairProjectAsync(DeployAIDbContext db)
    {
        var userId = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        var vercelCredentialId = Guid.NewGuid();
        var railwayCredentialId = Guid.NewGuid();
        var coolifyCredentialId = Guid.NewGuid();

        db.Users.Add(new User
        {
            Id = userId,
            GitHubId = 3,
            GitHubLogin = "mixed-tester",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        });
        db.ProviderCredentials.AddRange(
            new ProviderCredential
            {
                Id = vercelCredentialId,
                UserId = userId,
                ProviderName = "vercel",
                Label = "Vercel",
                TokenEncrypted = [1],
                CreatedAt = DateTimeOffset.UtcNow
            },
            new ProviderCredential
            {
                Id = railwayCredentialId,
                UserId = userId,
                ProviderName = "railway",
                Label = "Railway",
                TokenEncrypted = [2],
                CreatedAt = DateTimeOffset.UtcNow
            },
            new ProviderCredential
            {
                Id = coolifyCredentialId,
                UserId = userId,
                ProviderName = "coolify",
                Label = "Coolify",
                TokenEncrypted = [3],
                CreatedAt = DateTimeOffset.UtcNow
            });
        db.Projects.Add(new Project
        {
            Id = projectId,
            UserId = userId,
            Name = "Mixed stack",
            GitHubRepoFullName = "tester/mixed",
            DefaultBranch = "main",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            DeployTargets =
            [
                new DeployTarget
                {
                    Id = Guid.NewGuid(),
                    ProjectId = projectId,
                    ProviderName = "vercel",
                    CredentialId = vercelCredentialId,
                    ProviderProjectId = "prj_web",
                    ConfigJson = """{"role":"website","framework":"angular"}""",
                    CreatedAt = DateTimeOffset.UtcNow
                },
                new DeployTarget
                {
                    Id = Guid.NewGuid(),
                    ProjectId = projectId,
                    ProviderName = "railway",
                    CredentialId = railwayCredentialId,
                    ProviderProjectId = "svc_api|env_1",
                    ConfigJson = """{"role":"server","framework":"dotnet"}""",
                    CreatedAt = DateTimeOffset.UtcNow
                },
                new DeployTarget
                {
                    Id = Guid.NewGuid(),
                    ProjectId = projectId,
                    ProviderName = "coolify",
                    CredentialId = coolifyCredentialId,
                    ProviderProjectId = "app_web",
                    ConfigJson = """{"role":"website","framework":"angular"}""",
                    CreatedAt = DateTimeOffset.UtcNow
                },
                new DeployTarget
                {
                    Id = Guid.NewGuid(),
                    ProjectId = projectId,
                    ProviderName = "coolify",
                    CredentialId = coolifyCredentialId,
                    ProviderProjectId = "app_api",
                    ConfigJson = """{"role":"server","framework":"dotnet"}""",
                    CreatedAt = DateTimeOffset.UtcNow
                }
            ]
        });
        await db.SaveChangesAsync();
        return projectId;
    }

    // ---- Build-time API URL on Coolify websites --------------------------------------------
    //
    // A static bundle bakes the API URL in at build time, so the variable has to reach the image
    // build. It used to be written as a plain runtime variable and only became a build-arg because
    // Coolify defaults is_buildtime to true on create -- never on update. Type it explicitly, and
    // when a runtime-only record already exists, recreate it: Coolify's update path guards
    // is_buildtime with has(), so an upsert cannot promote the existing record.

    [Fact]
    public async Task WireWebsiteTargetBeforeDeployAsync_WritesApiUrlAsBuildTime_WhenTheFrameworkInlinesIt()
    {
        await using var db = CreateDb();
        var deploymentId = await SeedCoolifyDualTargetDeploymentAsync(db);
        var websiteTarget = await db.DeploymentTargets
            .Include(t => t.DeployTarget)
            .FirstAsync(t => t.ProviderName == "coolify" && t.DeployTarget!.ProviderProjectId == "app_web");

        var coolifyManagement = new Mock<IProviderManagement>();
        coolifyManagement.SetupGet(m => m.ProviderName).Returns("coolify");
        coolifyManagement.Setup(m => m.ListEnvVarsAsync(
                It.IsAny<ProviderCredentials>(), "app_web", It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var factory = new Mock<IProviderManagementFactory>();
        factory.Setup(f => f.GetManagement("coolify")).Returns(coolifyManagement.Object);
        var tokens = new Mock<IProviderCredentialTokenService>();
        tokens.Setup(t => t.GetTokenAsync(It.IsAny<ProviderCredential>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("token");

        var service = CreateService(db, factory, new Mock<IProviderServiceOperationsFactory>(), tokens);
        await service.WireWebsiteTargetBeforeDeployAsync(deploymentId, websiteTarget, CancellationToken.None);

        coolifyManagement.Verify(m => m.UpsertEnvVarsAsync(
            It.IsAny<ProviderCredentials>(),
            "app_web",
            It.Is<IReadOnlyList<UpsertProviderEnvVarRequest>>(rs => rs.Any(r => r.Key == "API_URL" && r.Type == ProviderEnvVarTypes.BuildTime)),
            It.IsAny<CancellationToken>()), Times.Once);
        coolifyManagement.Verify(m => m.DeleteEnvVarAsync(
            It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task WireWebsiteTargetBeforeDeployAsync_RecreatesARuntimeOnlyRecord_SoTheBuildCanSeeIt()
    {
        await using var db = CreateDb();
        var deploymentId = await SeedCoolifyDualTargetDeploymentAsync(db);
        var websiteTarget = await db.DeploymentTargets
            .Include(t => t.DeployTarget)
            .FirstAsync(t => t.ProviderName == "coolify" && t.DeployTarget!.ProviderProjectId == "app_web");

        var coolifyManagement = new Mock<IProviderManagement>();
        coolifyManagement.SetupGet(m => m.ProviderName).Returns("coolify");
        coolifyManagement.Setup(m => m.ListEnvVarsAsync(
                It.IsAny<ProviderCredentials>(), "app_web", It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new ProviderEnvVar("env_runtime", "API_URL", "https://old.example.com", "plain", [], false, IsBuildTime: false),
                new ProviderEnvVar("env_build", "DEPLOYAI_API_URL", "https://old.example.com", "plain", [], false, IsBuildTime: true)
            ]);

        var factory = new Mock<IProviderManagementFactory>();
        factory.Setup(f => f.GetManagement("coolify")).Returns(coolifyManagement.Object);
        var tokens = new Mock<IProviderCredentialTokenService>();
        tokens.Setup(t => t.GetTokenAsync(It.IsAny<ProviderCredential>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("token");

        var service = CreateService(db, factory, new Mock<IProviderServiceOperationsFactory>(), tokens);
        await service.WireWebsiteTargetBeforeDeployAsync(deploymentId, websiteTarget, CancellationToken.None);

        // The runtime-only record is removed and rewritten as build-time...
        coolifyManagement.Verify(m => m.DeleteEnvVarAsync(
            It.IsAny<ProviderCredentials>(), "app_web", "env_runtime", It.IsAny<CancellationToken>()), Times.Once);
        coolifyManagement.Verify(m => m.UpsertEnvVarsAsync(
            It.IsAny<ProviderCredentials>(),
            "app_web",
            It.Is<IReadOnlyList<UpsertProviderEnvVarRequest>>(rs => rs.Any(r => r.Key == "API_URL" && r.Type == ProviderEnvVarTypes.BuildTime)),
            It.IsAny<CancellationToken>()), Times.Once);
        // ...while one that is already build-time is only updated.
        coolifyManagement.Verify(m => m.DeleteEnvVarAsync(
            It.IsAny<ProviderCredentials>(), "app_web", "env_build", It.IsAny<CancellationToken>()), Times.Never);
    }

    // ---- The API base of a single-origin compose deployment ---------------------------------
    //
    // There is no server URL to inject here: the API is on the same origin, behind the proxy the
    // deployment generates, at /api. Angular asks for exactly that by calling relative paths, so
    // the shape worked with no wiring at all — which is why nothing noticed that a frontend
    // baking its API base in at build time would get nothing and ship a localhost default.

    private static (Mock<IProviderManagement> Management, Mock<IProviderManagementFactory> Factory,
        Mock<IProviderCredentialTokenService> Tokens) ComposeProviderMocks()
    {
        var management = new Mock<IProviderManagement>();
        management.SetupGet(m => m.ProviderName).Returns("coolify");
        management.Setup(m => m.ListEnvVarsAsync(
                It.IsAny<ProviderCredentials>(), "app_compose", It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var factory = new Mock<IProviderManagementFactory>();
        factory.Setup(f => f.GetManagement("coolify")).Returns(management.Object);

        var tokens = new Mock<IProviderCredentialTokenService>();
        tokens.Setup(t => t.GetTokenAsync(It.IsAny<ProviderCredential>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("token");

        return (management, factory, tokens);
    }

    [Fact]
    public async Task WireWebsiteTargetBeforeDeployAsync_GivesAComposeFrontendTheProxyPath_WhenItBakesItsApiBaseIn()
    {
        await using var db = CreateDb();
        var deploymentId = await SeedComposeDeploymentAsync(db, "vite");
        var target = await db.DeploymentTargets.Include(t => t.DeployTarget).FirstAsync();
        var (management, factory, tokens) = ComposeProviderMocks();

        var service = CreateService(db, factory, new Mock<IProviderServiceOperationsFactory>(), tokens);
        await service.WireWebsiteTargetBeforeDeployAsync(deploymentId, target, CancellationToken.None);

        // The key Vite actually reads, the path the generated nginx actually serves, and present
        // at build time — a runtime-only variable reaches a bundle that was already compiled.
        management.Verify(m => m.UpsertEnvVarsAsync(
            It.IsAny<ProviderCredentials>(),
            "app_compose",
            It.Is<IReadOnlyList<UpsertProviderEnvVarRequest>>(rs => rs.Any(r =>
                r.Key == "VITE_API_URL" &&
                r.Value == "/api" &&
                r.Type == ProviderEnvVarTypes.BuildTime)),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>
    /// Plan item 3.47: once references wrote the compose app's settings this deploy, the guessed list must not
    /// be written on top of them — onto keys the compose file may never pass to a container. The test above
    /// is the other half: without the flag (the reference write did not go through) the legacy write runs.
    /// </summary>
    [Fact]
    public async Task WireWebsiteTargetBeforeDeployAsync_SkipsTheComposeProxyPathWrite_WhenReferencesWroteTheSettings()
    {
        await using var db = CreateDb();
        var deploymentId = await SeedComposeDeploymentAsync(db, "vite");
        var target = await db.DeploymentTargets.Include(t => t.DeployTarget).FirstAsync();
        var (management, factory, tokens) = ComposeProviderMocks();

        var service = CreateService(db, factory, new Mock<IProviderServiceOperationsFactory>(), tokens);
        await service.WireWebsiteTargetBeforeDeployAsync(deploymentId, target, CancellationToken.None, skipCoolifyEnvWrites: true);

        management.Verify(m => m.UpsertEnvVarsAsync(
            It.IsAny<ProviderCredentials>(),
            It.IsAny<string>(),
            It.IsAny<IReadOnlyList<UpsertProviderEnvVarRequest>>(),
            It.IsAny<CancellationToken>()), Times.Never);
        management.Verify(m => m.UpsertEnvVarAsync(
            It.IsAny<ProviderCredentials>(),
            It.IsAny<string>(),
            It.IsAny<UpsertProviderEnvVarRequest>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>
    /// The origin normalizer would turn <c>/api</c> into <c>https:///api</c>, which is not a URL
    /// any browser resolves — and the app would have built against it without complaint.
    /// </summary>
    [Fact]
    public async Task WireWebsiteTargetBeforeDeployAsync_DoesNotTreatTheProxyPathAsAnOrigin()
    {
        await using var db = CreateDb();
        var deploymentId = await SeedComposeDeploymentAsync(db, "react");
        var target = await db.DeploymentTargets.Include(t => t.DeployTarget).FirstAsync();
        var (management, factory, tokens) = ComposeProviderMocks();

        var service = CreateService(db, factory, new Mock<IProviderServiceOperationsFactory>(), tokens);
        await service.WireWebsiteTargetBeforeDeployAsync(deploymentId, target, CancellationToken.None);

        management.Verify(m => m.UpsertEnvVarsAsync(
            It.IsAny<ProviderCredentials>(),
            It.IsAny<string>(),
            It.Is<IReadOnlyList<UpsertProviderEnvVarRequest>>(rs => rs.Any(r => r.Value!.Contains("http"))),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>
    /// Angular calls relative paths, so it needs no API base and must not be given one. Writing
    /// variables an app does not read is how a deployment accumulates settings nobody can explain.
    /// </summary>
    [Fact]
    public async Task WireWebsiteTargetBeforeDeployAsync_WritesNothing_WhenTheComposeFrontendCallsRelativePaths()
    {
        await using var db = CreateDb();
        var deploymentId = await SeedComposeDeploymentAsync(db, "angular");
        var target = await db.DeploymentTargets.Include(t => t.DeployTarget).FirstAsync();
        var (management, factory, tokens) = ComposeProviderMocks();

        var service = CreateService(db, factory, new Mock<IProviderServiceOperationsFactory>(), tokens);
        await service.WireWebsiteTargetBeforeDeployAsync(deploymentId, target, CancellationToken.None);

        management.Verify(m => m.UpsertEnvVarsAsync(
            It.IsAny<ProviderCredentials>(),
            It.IsAny<string>(),
            It.IsAny<IReadOnlyList<UpsertProviderEnvVarRequest>>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }
}
