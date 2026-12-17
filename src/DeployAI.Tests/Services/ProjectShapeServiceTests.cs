using DeployAI.Api.Services;
using DeployAI.Api.Services.AppModel;
using DeployAI.Core.AppSpec;
using DeployAI.Core.Deployments;
using DeployAI.Core.Deployments.Generation;
using DeployAI.Core.Exceptions;
using DeployAI.Core.Providers;
using DeployAI.Data;
using DeployAI.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Moq;

namespace DeployAI.Tests.Services;

/// <summary>
/// Plan item 4.17 (D-M): detection picks whether a site and its API run as one Coolify compose app or as
/// two apps, and Settings' "Change how this deploys" is the only way to change it. The switch writes the
/// shape where every reader looks for it (the compose marker on the targets), creates the API's
/// application beside the site's, never deletes an application itself, and must survive the shape repair
/// that runs on every deploy (plan item 4.19).
/// </summary>
public class ProjectShapeServiceTests
{
    private const string ComposeApp = "compose-app";
    private const string SiteApp = "site-app";
    private const string ApiApp = "api-app";

    [Fact]
    public async Task ACompose_App_BecomesTwoApps_TheApiOnANewApplicationBesideTheSite()
    {
        await using var f = await Fixture.CreateAsync();
        var site = f.AddComposeTarget();
        await f.Db.SaveChangesAsync();

        var result = await f.Service.ChangeAsync(f.Project.Id, f.Project.UserId, DeploymentPlanKindValues.CoolifyFullStack, CancellationToken.None);

        Assert.Equal(ShapeChangeOutcome.Changed, result.Outcome);
        Assert.Equal(DeploymentPlanKindValues.CoolifyFullStack, result.PlanKind);
        f.Beside.Verify(b => b.CreateBesideAsync(
            It.IsAny<ProviderCredentials>(),
            ComposeApp,
            It.Is<BesideApplicationRequest>(r => r.ServiceName == "api" && r.Framework == "dotnet" && r.RootDirectory == ""),
            It.IsAny<CancellationToken>()), Times.Once);

        var live = await f.LiveTargetsAsync();
        Assert.Equal(2, live.Count);
        var siteConfig = DeployTargetConfig.Parse(site.ConfigJson);
        Assert.Equal(ComposeApp, site.ProviderProjectId);
        Assert.False(siteConfig.IsComposeTarget);
        Assert.Null(siteConfig.DomainServiceName);
        Assert.Null(siteConfig.ComposeServerDirectory);
        Assert.Null(siteConfig.ComposeServerFramework);
        Assert.False(siteConfig.AdditionalProperties?.ContainsKey("coolifyBuildPack") ?? false);
        Assert.Equal("applyat.example.com", siteConfig.CustomDomain);

        var api = live.Single(t => t.Id != site.Id);
        var apiConfig = DeployTargetConfig.Parse(api.ConfigJson);
        Assert.Equal(ApiApp, api.ProviderProjectId);
        Assert.Equal(site.CredentialId, api.CredentialId);
        Assert.Equal("coolify", api.ProviderName);
        Assert.Equal(DeploymentPartRoles.Server, apiConfig.Role);
        Assert.Equal("src/Applyat.Api", apiConfig.ServiceDirectory);
        Assert.Equal("", apiConfig.RootDirectory);
        Assert.Equal("dotnet", apiConfig.Framework);
        Assert.False(apiConfig.IsComposeTarget);
        Assert.Equal("proj-1", api.CoolifyProjectUuid);
        Assert.Equal("env-1", api.CoolifyEnvironmentUuid);
        Assert.Equal("server-1", api.CoolifyServerUuid);

        // The plan every reader rebuilds from the targets now says two apps.
        var parts = DeployTargetPlanParts.FromTargets(live);
        Assert.False(SplitOriginDetection.PlanUsesSingleOriginCompose(parts));

        // Nothing deleted, nothing proposed: the compose application is the site's application now.
        f.Applier.Verify(a => a.ApplyAsync(It.IsAny<ProviderCredentials>(), It.IsAny<ReconcilePlan>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Empty(await f.Db.RemovalProposals.ToListAsync());
        Assert.Contains(result.Changes, line => line.Contains("two apps", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(result.StillNeedsYou, line => line.Contains("Publish", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TwoAppsTheUserChose_AreNotFoldedBackIntoCompose_ByTheRepairEveryDeployRuns()
    {
        await using var f = await Fixture.CreateAsync();
        f.AddComposeTarget();
        await f.Db.SaveChangesAsync();
        await f.Service.ChangeAsync(f.Project.Id, f.Project.UserId, DeploymentPlanKindValues.CoolifyFullStack, CancellationToken.None);
        var live = await f.LiveTargetsAsync();
        var before = live.Select(t => t.ConfigJson).ToList();

        var lines = ProjectShapeRepair.Repair(live, DateTimeOffset.UtcNow);

        Assert.Empty(lines);
        Assert.All(live, t => Assert.Null(t.RemovedAt));
        Assert.Equal(before, live.Select(t => t.ConfigJson).ToList());
    }

    [Fact]
    public async Task TwoApps_BecomeOneComposeApp_TheApiTargetSoftRemoved_AndItsApplicationOnlyProposedForRemoval()
    {
        await using var f = await Fixture.CreateAsync();
        var (site, api) = f.AddTwoAppTargets();
        await f.Db.SaveChangesAsync();

        var result = await f.Service.ChangeAsync(f.Project.Id, f.Project.UserId, DeploymentPlanKindValues.CoolifyCompose, CancellationToken.None);

        Assert.Equal(ShapeChangeOutcome.Changed, result.Outcome);
        Assert.Equal(DeploymentPlanKindValues.CoolifyCompose, result.PlanKind);
        var siteConfig = DeployTargetConfig.Parse(site.ConfigJson);
        Assert.Equal(ComposeGenerator.ComposeFileName, siteConfig.ComposeFileLocation);
        Assert.Equal("web", siteConfig.DomainServiceName);
        Assert.Equal("src/Applyat.Api", siteConfig.ComposeServerDirectory);
        Assert.Equal("dotnet", siteConfig.ComposeServerFramework);
        Assert.Null(site.RemovedAt);

        // Soft-removed, its runs kept (D-G); the row is still there.
        Assert.NotNull(api.RemovedAt);
        Assert.NotNull(await f.Db.DeployTargets.IgnoreQueryFilters().SingleOrDefaultAsync(t => t.Id == api.Id));
        Assert.True(SplitOriginDetection.PlanUsesSingleOriginCompose(DeployTargetPlanParts.FromTargets(await f.LiveTargetsAsync())));

        var proposal = Assert.Single(await f.Db.RemovalProposals.ToListAsync());
        Assert.Equal(RemovalKindValues.Application, proposal.Kind);
        Assert.Equal(ApiApp, proposal.Subject);
        Assert.Equal(RemovalStatusValues.Proposed, proposal.Status);
        Assert.Equal(api.Id, proposal.DeployTargetId);

        f.Applier.Verify(a => a.ApplyAsync(It.IsAny<ProviderCredentials>(), It.IsAny<ReconcilePlan>(), It.IsAny<CancellationToken>()), Times.Never);
        f.Beside.Verify(b => b.CreateBesideAsync(It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<BesideApplicationRequest>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Contains(result.Changes, line => line.Contains("one app", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(result.StillNeedsYou, line => line.Contains("Removals", StringComparison.Ordinal));
        Assert.Contains(result.StillNeedsYou, line => line.Contains("Publish", StringComparison.Ordinal));

        Assert.Empty(ProjectShapeRepair.Repair(await f.LiveTargetsAsync(), DateTimeOffset.UtcNow));
    }

    [Fact]
    public async Task GoingBackToTwoApps_OnTheApplicationProposedForRemoval_WithdrawsThatProposal()
    {
        await using var f = await Fixture.CreateAsync();
        f.AddTwoAppTargets();
        await f.Db.SaveChangesAsync();
        await f.Service.ChangeAsync(f.Project.Id, f.Project.UserId, DeploymentPlanKindValues.CoolifyCompose, CancellationToken.None);
        f.BesideResult = f.BesideResult with { Reused = true };

        await f.Service.ChangeAsync(f.Project.Id, f.Project.UserId, DeploymentPlanKindValues.CoolifyFullStack, CancellationToken.None);

        var proposal = Assert.Single(await f.Db.RemovalProposals.ToListAsync());
        Assert.Equal(RemovalStatusValues.Withdrawn, proposal.Status);
        Assert.Contains(await f.LiveTargetsAsync(), t => t.ProviderProjectId == ApiApp);
    }

    [Fact]
    public async Task AskingForTheShapeTheProjectAlreadyHas_ChangesNothing()
    {
        await using var f = await Fixture.CreateAsync();
        var site = f.AddComposeTarget();
        await f.Db.SaveChangesAsync();
        var json = site.ConfigJson;

        var result = await f.Service.ChangeAsync(f.Project.Id, f.Project.UserId, DeploymentPlanKindValues.CoolifyCompose, CancellationToken.None);

        Assert.Equal(ShapeChangeOutcome.Unchanged, result.Outcome);
        Assert.Equal(json, site.ConfigJson);
        Assert.Single(await f.LiveTargetsAsync());
        f.Beside.Verify(b => b.CreateBesideAsync(It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<BesideApplicationRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AComposeAppWithNoRecordedApiFolder_IsRefusedBeforeAnythingIsCreated()
    {
        await using var f = await Fixture.CreateAsync();
        var site = f.AddComposeTarget("""{"role":"website","framework":"angular","rootDirectory":"web","composeFileLocation":"docker-compose.coolify.yml","domainServiceName":"web"}""");
        await f.Db.SaveChangesAsync();
        var json = site.ConfigJson;

        var ex = await Assert.ThrowsAsync<DeployAIException>(() =>
            f.Service.ChangeAsync(f.Project.Id, f.Project.UserId, DeploymentPlanKindValues.CoolifyFullStack, CancellationToken.None));

        Assert.Contains("API", ex.Message, StringComparison.Ordinal);
        Assert.Equal(json, site.ConfigJson);
        f.Beside.Verify(b => b.CreateBesideAsync(It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<BesideApplicationRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AShapeThatIsNotOneOfTheTwo_IsRefused()
    {
        await using var f = await Fixture.CreateAsync();
        f.AddComposeTarget();
        await f.Db.SaveChangesAsync();

        await Assert.ThrowsAsync<DeployAIException>(() =>
            f.Service.ChangeAsync(f.Project.Id, f.Project.UserId, DeploymentPlanKindValues.CoolifySingle, CancellationToken.None));
    }

    [Fact]
    public async Task AnApprovedRemoval_IsCarriedOutOnTheNextDeploy_AndRecorded()
    {
        await using var f = await Fixture.CreateAsync();
        f.AddTwoAppTargets();
        await f.Db.SaveChangesAsync();
        await f.Service.ChangeAsync(f.Project.Id, f.Project.UserId, DeploymentPlanKindValues.CoolifyCompose, CancellationToken.None);
        var proposal = await f.Db.RemovalProposals.SingleAsync();

        // Not approved yet: the deploy deletes nothing.
        Assert.Empty(await f.Service.ApplyApprovedRemovalsAsync(f.Project, CancellationToken.None));
        f.Applier.Verify(a => a.ApplyAsync(It.IsAny<ProviderCredentials>(), It.IsAny<ReconcilePlan>(), It.IsAny<CancellationToken>()), Times.Never);

        await f.Consent.ApproveAsync(f.Project.Id, proposal.Id, f.Project.UserId, CancellationToken.None);
        var lines = await f.Service.ApplyApprovedRemovalsAsync(f.Project, CancellationToken.None);

        f.Applier.Verify(a => a.ApplyAsync(
            It.IsAny<ProviderCredentials>(),
            It.Is<ReconcilePlan>(p => p.Actions.Count == 1
                && p.Actions[0] is ReconcileAction.DeleteApplication
                && ((ReconcileAction.DeleteApplication)p.Actions[0]).ApplicationId == ApiApp
                && !((ReconcileAction.DeleteApplication)p.Actions[0]).RequiresConsent),
            It.IsAny<CancellationToken>()), Times.Once);
        Assert.Single(lines);
        Assert.Equal(RemovalStatusValues.Applied, (await f.Db.RemovalProposals.SingleAsync()).Status);
    }

    [Fact]
    public async Task AnApprovedRemoval_OfAnApplicationALiveTargetUsesAgain_IsWithdrawnNotCarriedOut()
    {
        await using var f = await Fixture.CreateAsync();
        var (site, _) = f.AddTwoAppTargets();
        await f.Db.SaveChangesAsync();
        await f.Service.ChangeAsync(f.Project.Id, f.Project.UserId, DeploymentPlanKindValues.CoolifyCompose, CancellationToken.None);
        var proposal = await f.Db.RemovalProposals.SingleAsync();
        await f.Consent.ApproveAsync(f.Project.Id, proposal.Id, f.Project.UserId, CancellationToken.None);
        site.ProviderProjectId = ApiApp;
        await f.Db.SaveChangesAsync();

        var lines = await f.Service.ApplyApprovedRemovalsAsync(f.Project, CancellationToken.None);

        Assert.Empty(lines);
        f.Applier.Verify(a => a.ApplyAsync(It.IsAny<ProviderCredentials>(), It.IsAny<ReconcilePlan>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Equal(RemovalStatusValues.Withdrawn, (await f.Db.RemovalProposals.SingleAsync()).Status);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private Fixture(DeployAIDbContext db) => Db = db;

        public DeployAIDbContext Db { get; }
        public Project Project { get; private set; } = null!;
        public ProviderCredential Credential { get; private set; } = null!;
        public Mock<IProviderApplicationBeside> Beside { get; private set; } = null!;
        public Mock<IProviderReconcileApply> Applier { get; private set; } = null!;
        public IRemovalConsentService Consent { get; private set; } = null!;
        public ProjectShapeService Service { get; private set; } = null!;
        public BesideApplication BesideResult { get; set; } = new(ApiApp, false, "proj-1", "env-1", "server-1", "dest-1");

        public static async Task<Fixture> CreateAsync()
        {
            var db = new DeployAIDbContext(new DbContextOptionsBuilder<DeployAIDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
                .Options);
            var f = new Fixture(db);
            var now = DateTimeOffset.UtcNow;
            f.Project = new Project
            {
                Id = Guid.NewGuid(), UserId = Guid.NewGuid(), Name = "Applyat", GitHubRepoFullName = "acme/applyat",
                DefaultBranch = "main", CreatedAt = now, UpdatedAt = now
            };
            f.Credential = new ProviderCredential
            {
                Id = Guid.NewGuid(), UserId = f.Project.UserId, ProviderName = "coolify", TokenEncrypted = [1], IsValid = true
            };
            db.Projects.Add(f.Project);
            db.ProviderCredentials.Add(f.Credential);
            await db.SaveChangesAsync();

            var provider = new Mock<IDeploymentProvider>();
            f.Beside = provider.As<IProviderApplicationBeside>();
            f.Beside
                .Setup(b => b.CreateBesideAsync(It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<BesideApplicationRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => f.BesideResult);
            f.Applier = provider.As<IProviderReconcileApply>();
            f.Applier
                .Setup(a => a.ApplyAsync(It.IsAny<ProviderCredentials>(), It.IsAny<ReconcilePlan>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((ProviderCredentials _, ReconcilePlan plan, CancellationToken _) =>
                    new ReconcileApplyResult(plan.Actions.Select(a => new ActionOutcome(a, ReconcileActionStatus.Applied)).ToList()));
            var factory = new Mock<IProviderFactory>();
            factory.Setup(p => p.GetProvider("coolify")).Returns(provider.Object);
            var tokens = new Mock<IProviderCredentialTokenService>();
            tokens.Setup(t => t.GetTokenAsync(It.IsAny<ProviderCredential>(), It.IsAny<CancellationToken>())).ReturnsAsync("token");

            f.Consent = new RemovalConsentService(db, TimeProvider.System);
            f.Service = new ProjectShapeService(db, factory.Object, tokens.Object, f.Consent, TimeProvider.System);
            return f;
        }

        public DeployTarget AddComposeTarget(string? configJson = null)
        {
            var target = NewTarget(ComposeApp, configJson ??
                """{"role":"website","framework":"angular","rootDirectory":"web","outputDirectory":"dist/web/browser","composeFileLocation":"docker-compose.coolify.yml","domainServiceName":"web","composeServerDirectory":"src/Applyat.Api","composeServerRootDirectory":"","composeServerFramework":"dotnet","coolifyBuildPack":"dockercompose","customDomain":"applyat.example.com"}""");
            Db.DeployTargets.Add(target);
            return target;
        }

        public (DeployTarget Site, DeployTarget Api) AddTwoAppTargets()
        {
            var site = NewTarget(SiteApp, """{"role":"website","framework":"angular","rootDirectory":"web","outputDirectory":"dist/web/browser"}""");
            var api = NewTarget(ApiApp, """{"role":"server","framework":"dotnet","rootDirectory":"","serviceDirectory":"src/Applyat.Api"}""");
            Db.DeployTargets.AddRange(site, api);
            return (site, api);
        }

        public Task<List<DeployTarget>> LiveTargetsAsync() =>
            Db.DeployTargets.Where(t => t.ProjectId == Project.Id && t.RemovedAt == null).ToListAsync();

        private DeployTarget NewTarget(string app, string configJson) => new()
        {
            Id = Guid.NewGuid(),
            ProjectId = Project.Id,
            ProviderName = "coolify",
            CredentialId = Credential.Id,
            ProviderProjectId = app,
            ConfigJson = configJson,
            CoolifyProjectUuid = "proj-1",
            CoolifyEnvironmentUuid = "env-1",
            CoolifyServerUuid = "server-1",
            CreatedAt = DateTimeOffset.UtcNow
        };

        public ValueTask DisposeAsync() => Db.DisposeAsync();
    }
}
