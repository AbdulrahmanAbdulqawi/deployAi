using DeployAI.Api.Services;
using DeployAI.Core.Providers;
using DeployAI.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace DeployAI.Tests.Services;

/// <summary>
/// The cross-origin wiring writes each service's variables as one batch through
/// <see cref="IProviderManagement.UpsertEnvVarsAsync"/>. It used to loop the single-key upsert,
/// one provider round trip per variable on every deploy.
/// </summary>
public class FrontendEnvironmentWiringBatchTests
{
    /// <summary>A management double that records both write paths, so a regression to the loop is visible.</summary>
    private sealed class RecordingManagement(string providerName) : IProviderManagement
    {
        public List<(string ProviderProjectId, IReadOnlyList<UpsertProviderEnvVarRequest> Requests)> BatchCalls { get; } = [];
        public List<UpsertProviderEnvVarRequest> SingleCalls { get; } = [];

        public string ProviderName => providerName;

        public Task<IReadOnlyList<ProviderEnvVar>> UpsertEnvVarsAsync(
            ProviderCredentials credentials,
            string providerProjectId,
            IReadOnlyList<UpsertProviderEnvVarRequest> requests,
            CancellationToken cancellationToken)
        {
            BatchCalls.Add((providerProjectId, requests.ToList()));
            return Task.FromResult<IReadOnlyList<ProviderEnvVar>>(requests
                .Select(r => new ProviderEnvVar(r.Key, r.Key, null, r.Type, r.Targets, false))
                .ToList());
        }

        public Task<ProviderEnvVar> UpsertEnvVarAsync(
            ProviderCredentials credentials,
            string providerProjectId,
            UpsertProviderEnvVarRequest request,
            CancellationToken cancellationToken)
        {
            SingleCalls.Add(request);
            return Task.FromResult(new ProviderEnvVar(request.Key, request.Key, null, request.Type, request.Targets, false));
        }

        public Task<IReadOnlyList<ProviderEnvVar>> ListEnvVarsAsync(
            ProviderCredentials credentials,
            string providerProjectId,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ProviderEnvVar>>([]);

        public Task<ProviderProject> CreateProjectAsync(
            ProviderCredentials credentials,
            CreateProviderProjectRequest request,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task DeleteEnvVarAsync(
            ProviderCredentials credentials,
            string providerProjectId,
            string envVarId,
            CancellationToken cancellationToken) => Task.CompletedTask;

        public Task DeleteProjectAsync(
            ProviderCredentials credentials,
            string providerProjectId,
            CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private static Mock<IProviderCredentialTokenService> Tokens()
    {
        var tokens = new Mock<IProviderCredentialTokenService>();
        tokens.Setup(t => t.GetTokenAsync(It.IsAny<ProviderCredential>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("token");
        return tokens;
    }

    [Fact]
    public async Task CoolifyServerWiring_WritesEveryAssignmentInOneBatch()
    {
        await using var db = FrontendEnvironmentWiringServiceTests.CreateDb();
        var projectId = await FrontendEnvironmentWiringServiceTests.SeedCoolifyDualTargetProjectAsync(db);

        var coolify = new RecordingManagement("coolify");
        var factory = new Mock<IProviderManagementFactory>();
        factory.Setup(f => f.GetManagement("coolify")).Returns(coolify);

        var urlResolver = new Mock<IProviderApplicationUrlResolver>();
        urlResolver.SetupGet(r => r.ProviderName).Returns("coolify");
        urlResolver.Setup(r => r.ResolveApplicationUrlAsync(It.IsAny<ProviderCredentials>(), "app_api", It.IsAny<CancellationToken>()))
            .ReturnsAsync("https://api.example.com");
        urlResolver.Setup(r => r.ResolveApplicationUrlAsync(It.IsAny<ProviderCredentials>(), "app_web", It.IsAny<CancellationToken>()))
            .ReturnsAsync("https://web.example.com");
        var resolverFactory = new Mock<IProviderApplicationUrlResolverFactory>();
        resolverFactory.Setup(f => f.GetResolver("coolify")).Returns(urlResolver.Object);

        var service = FrontendEnvironmentWiringServiceTests.CreateService(
            db,
            factory,
            new Mock<IProviderServiceOperationsFactory>(),
            Tokens(),
            applicationUrlResolverFactory: resolverFactory);

        var result = await service.SyncCrossProviderEnvironmentAsync(
            projectId,
            new EnvironmentSyncOptions(
                RedeployRailwayAfterUpdate: false,
                EnsureWebsiteWiring: false,
                ApplyVercelEnv: false,
                ApplyRailwayEnv: true,
                RunVerification: false,
                Source: "deploy"),
            CancellationToken.None);

        Assert.Empty(coolify.SingleCalls);
        var serverBatches = coolify.BatchCalls.Where(call => call.ProviderProjectId == "app_api").ToList();
        var batch = Assert.Single(serverBatches);

        var expected = CrossProviderUrlWiring.BuildServerRuntimeEnvAssignments(
            "dotnet",
            "angular",
            "https://web.example.com",
            ["https://web.example.com"],
            "https://api.example.com");
        Assert.NotEmpty(expected);
        Assert.Equal(
            expected.Select(a => (a.Key, a.Value)).OrderBy(a => a.Key, StringComparer.Ordinal),
            batch.Requests.Select(r => (r.Key, r.Value)).OrderBy(a => a.Key, StringComparer.Ordinal));
        // The applied-key list callers report is unchanged by batching.
        Assert.Equal(
            expected.Select(a => a.Key).OrderBy(k => k, StringComparer.Ordinal),
            result.RailwayKeysApplied.OrderBy(k => k, StringComparer.Ordinal));
    }

    [Fact]
    public async Task CoolifyWebsiteApiBase_WritesEveryKeyInOneBatch()
    {
        await using var db = FrontendEnvironmentWiringServiceTests.CreateDb();
        var deploymentId = await FrontendEnvironmentWiringServiceTests.SeedCoolifyDualTargetDeploymentAsync(db);
        var websiteTarget = await db.DeploymentTargets
            .Include(t => t.DeployTarget)
            .FirstAsync(t => t.DeployTarget!.ProviderProjectId == "app_web");

        var coolify = new RecordingManagement("coolify");
        var factory = new Mock<IProviderManagementFactory>();
        factory.Setup(f => f.GetManagement("coolify")).Returns(coolify);

        var service = FrontendEnvironmentWiringServiceTests.CreateService(
            db,
            factory,
            new Mock<IProviderServiceOperationsFactory>(),
            Tokens());

        await service.WireWebsiteTargetBeforeDeployAsync(deploymentId, websiteTarget, CancellationToken.None);

        Assert.Empty(coolify.SingleCalls);
        var batch = Assert.Single(coolify.BatchCalls);
        Assert.Equal("app_web", batch.ProviderProjectId);
        Assert.Equal(CrossProviderUrlWiring.ResolveApiEnvKeys("angular"), batch.Requests.Select(r => r.Key));
        Assert.All(batch.Requests, r => Assert.Equal("https://api.example.com", r.Value));
    }
}
