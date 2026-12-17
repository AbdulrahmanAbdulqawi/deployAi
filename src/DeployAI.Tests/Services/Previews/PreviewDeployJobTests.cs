using System.Runtime.CompilerServices;
using DeployAI.Api.Services;
using DeployAI.Api.Services.AppModel;
using DeployAI.Api.Services.Previews;
using DeployAI.Api.Services.Releases;
using DeployAI.Core.AppSpec;
using DeployAI.Core.Deployments.Generation;
using DeployAI.Core.Exceptions;
using DeployAI.Core.Providers;
using DeployAI.Core.Security;
using DeployAI.Data;
using DeployAI.Data.Entities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace DeployAI.Tests.Services.Previews;

/// <summary>
/// Plan items 5.4, 5.6 and 5.8: the preview deploy copies each production service into the pull request's
/// Coolify environment, gives each its own <c>pr-12-&lt;app&gt;</c> address, writes production's ordinary
/// settings with references resolved against the preview's hosts and none of production's secrets or
/// database connections, deploys the copies pinned to the head commit, and records it all as one deployment
/// of the preview environment. The provider is mocked at its Core interfaces (the Coolify requests themselves
/// are asserted in <c>CoolifyEnvironmentsTests</c>); the database is real SQLite, so the deployment, the
/// preview's targets and the query filters that keep them out of production's reads are what a host would see.
/// </summary>
public class PreviewDeployJobTests
{
    private const string Sha = "head-sha-1";
    private const string ProductionWeb = "http://prod-web.203.0.113.7.sslip.io";
    private const string ProductionApi = "http://prod-api.203.0.113.7.sslip.io";
    private const string PreviewWeb = "http://pr-12-web.203.0.113.7.sslip.io";
    private const string PreviewApi = "http://pr-12-api.203.0.113.7.sslip.io";
    private const string ProductionDatabasePassword = "prod-db-secret";
    private static readonly DateTimeOffset Now = new(2026, 12, 11, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task EachServiceIsCopiedIntoThePreview_AddressedAsItsOwn_AndDeployedAtTheHeadCommit()
    {
        await using var fixture = await Fixture.CreateAsync();

        await fixture.RunAsync();

        foreach (var (production, copy, address) in new[] { ("prod-web", "copy-web", PreviewWeb), ("prod-api", "copy-api", PreviewApi) })
        {
            fixture.Environments.Verify(e => e.EnsureApplicationCopyAsync(
                It.IsAny<ProviderCredentials>(), production,
                It.Is<EnvironmentApplicationCopyRequest>(r => r.EnvironmentName == "pr-12" && r.GitBranch == "feature/login"),
                It.IsAny<CancellationToken>()), Times.Once);
            fixture.Domains.Verify(d => d.AssignApplicationDomainAsync(
                It.IsAny<ProviderCredentials>(), copy, address, null, false, It.IsAny<CancellationToken>()), Times.Once);
            fixture.Pinning.Verify(p => p.PinCommitAsync(
                It.IsAny<ProviderCredentials>(), copy, "feature/login", Sha, It.IsAny<CancellationToken>()), Times.Once);
            fixture.Provider.Verify(p => p.TriggerDeploymentAsync(
                It.IsAny<ProviderCredentials>(), copy, "feature/login", It.IsAny<IReadOnlyDictionary<string, string>>(),
                It.IsAny<CancellationToken>()), Times.Once);
        }

        // Production's applications are read, never deployed, pinned or given an address.
        fixture.Provider.Verify(p => p.TriggerDeploymentAsync(
            It.IsAny<ProviderCredentials>(), It.Is<string>(id => id.StartsWith("prod-")), It.IsAny<string>(),
            It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()), Times.Never);
        fixture.Pinning.Verify(p => p.PinCommitAsync(
            It.IsAny<ProviderCredentials>(), It.Is<string>(id => id.StartsWith("prod-")), It.IsAny<string>(),
            It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task TheRunIsRecordedAsADeploymentOfThePreview_AgainstThePreviewsOwnTargets()
    {
        await using var fixture = await Fixture.CreateAsync();

        await fixture.RunAsync();

        await using var db = fixture.NewContext();
        var deployment = await db.Deployments.IgnoreQueryFilters().Include(d => d.Targets).ThenInclude(t => t.DeployTarget)
            .SingleAsync(d => d.EnvironmentId == fixture.PreviewEnvironmentId);
        Assert.Equal("success", deployment.Status);
        Assert.Equal(Sha, deployment.GitCommitSha);
        Assert.Equal("feature/login", deployment.Branch);
        Assert.Equal(2, deployment.Targets.Count);
        Assert.All(deployment.Targets, t =>
        {
            Assert.Equal("success", t.Status);
            Assert.Equal(fixture.PreviewEnvironmentId, t.DeployTarget.EnvironmentId);
            Assert.StartsWith("copy-", t.DeployTarget.ProviderProjectId);
        });
        Assert.Equal(
            [fixture.ApiServiceId, fixture.WebServiceId],
            deployment.Targets.Select(t => t.DeployTarget.ServiceId!.Value).OrderBy(id => id == fixture.WebServiceId));

        var environment = await db.Environments.SingleAsync(e => e.Id == fixture.PreviewEnvironmentId);
        Assert.Equal(PreviewWeb, environment.PreviewUrl);
        Assert.Equal("env-pr-12", environment.CoolifyEnvironmentUuid);

        fixture.Reporter.Verify(r => r.ReportStartedAsync(deployment.Id, It.IsAny<CancellationToken>()), Times.Once);
        fixture.Reporter.Verify(r => r.ReportFinishedAsync(deployment.Id, It.IsAny<long?>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task APreviewNeverShowsUpAsProduction_InTheProjectsOrdinaryReads()
    {
        await using var fixture = await Fixture.CreateAsync();

        await fixture.RunAsync();

        await using var db = fixture.NewContext();
        Assert.Equal([fixture.ProductionDeploymentId], await db.Deployments.Where(d => d.ProjectId == fixture.ProjectId).Select(d => d.Id).ToListAsync());
        Assert.All(await db.DeploymentTargets.ToListAsync(), t => Assert.Equal(fixture.ProductionDeploymentId, t.DeploymentId));
        Assert.Equal(
            ["prod-api", "prod-db", "prod-web"],
            (await db.DeployTargets.Where(t => t.ProjectId == fixture.ProjectId).Select(t => t.ProviderProjectId).ToListAsync()).Order());
        var project = await db.Projects.Include(p => p.DeployTargets).Include(p => p.Deployments).SingleAsync(p => p.Id == fixture.ProjectId);
        Assert.Equal(3, project.DeployTargets.Count);
        Assert.Equal([fixture.ProductionDeploymentId], project.Deployments.Select(d => d.Id));
    }

    [Fact]
    public async Task ThePreviewsSettings_ResolveAgainstThePreviewsHosts_AndCarryNoProductionSecret()
    {
        await using var fixture = await Fixture.CreateAsync();

        await fixture.RunAsync();

        var api = fixture.WritesTo("copy-api");
        Assert.Equal(PreviewWeb, api["Cors__Origins__0"]);
        Assert.Equal("info", api["LOG_LEVEL"]);
        Assert.False(api.ContainsKey("STRIPE_KEY"));
        Assert.Equal(PreviewApi, fixture.WritesTo("copy-web")["VITE_API_URL"]);
        Assert.DoesNotContain(fixture.AllWrites, w => w.Value.Contains("prod-") || w.Value.Contains("sk_live") || w.Value.Contains(ProductionDatabasePassword));
        Assert.Empty(fixture.WritesTo("prod-api"));
        Assert.Empty(fixture.WritesTo("prod-web"));
    }

    [Fact]
    public async Task TheDeployLogNamesWhatWasLeftOut_NeverItsValue()
    {
        await using var fixture = await Fixture.CreateAsync();

        await fixture.RunAsync();

        var lines = await fixture.LogLinesAsync("copy-api");
        var leftOut = Assert.Single(lines, l => l.Contains("STRIPE_KEY"));
        Assert.DoesNotContain("ConnectionStrings__Default", leftOut);
        Assert.DoesNotContain(lines, l => l.Contains("sk_live") || l.Contains("Password=") || l.Contains(ProductionDatabasePassword));
        Assert.Contains("building", await fixture.LogLinesAsync("copy-web"));
    }

    [Fact]
    public async Task ASecondPush_ReusesThePreviewsTargets_AndAddsAnotherDeployment()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.RunAsync();

        await fixture.MoveHeadAsync("head-sha-2");
        await fixture.RunAsync("head-sha-2");

        await using var db = fixture.NewContext();
        // Two application copies and the preview's own database.
        Assert.Equal(3, await db.DeployTargets.IgnoreQueryFilters().CountAsync(t => t.EnvironmentId == fixture.PreviewEnvironmentId));
        Assert.Equal(2, await db.Deployments.IgnoreQueryFilters().CountAsync(d => d.EnvironmentId == fixture.PreviewEnvironmentId));
    }

    [Fact]
    public async Task AJobForAnOlderPush_OrAClosedPullRequest_DoesNothing()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.MoveHeadAsync("head-sha-2");

        await fixture.RunAsync(Sha);
        await fixture.CloseAsync();
        await fixture.RunAsync("head-sha-2");

        await using var db = fixture.NewContext();
        Assert.False(await db.Deployments.IgnoreQueryFilters().AnyAsync(d => d.EnvironmentId == fixture.PreviewEnvironmentId));
        fixture.Environments.Verify(e => e.EnsureApplicationCopyAsync(
            It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<EnvironmentApplicationCopyRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AFailedBuild_FailsThatServiceAndThePreviewDeploymentSaysPartial()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Provider.Setup(p => p.GetStatusAsync(It.IsAny<ProviderCredentials>(), "dep-copy-api", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeploymentStatus(DeploymentStatusKind.Failed, null, "Build failed"));

        await fixture.RunAsync();

        await using var db = fixture.NewContext();
        var deployment = await db.Deployments.IgnoreQueryFilters().Include(d => d.Targets).SingleAsync(d => d.EnvironmentId == fixture.PreviewEnvironmentId);
        Assert.Equal("partial", deployment.Status);
        Assert.Contains("Build failed", await fixture.LogLinesAsync("copy-api"));
    }

    [Fact]
    public async Task APreviewGetsAFreshPostgresInItsOwnEnvironment_WiredUnderTheKeysProductionsAppReads()
    {
        await using var fixture = await Fixture.CreateAsync();

        await fixture.RunAsync();

        // Created beside a copy in pr-12, under a name production's database can never answer to.
        var ensure = Assert.Single(fixture.EnsureCalls);
        Assert.StartsWith("copy-", ensure.App);
        Assert.Equal(DatastoreEngine.Postgres, ensure.Engine);
        Assert.StartsWith("pr-12-", ensure.Name);
        var resource = Assert.Single(fixture.Created);
        var url = Fixture.PreviewDatabaseUrl(fixture.CoolifyDatabases[resource], resource);

        // The same keys production's app reads: the reference-bound one in its .NET shape, the directly
        // linked one as a URL.
        var api = fixture.WritesTo("copy-api");
        Assert.Equal(ConnectionStringFormats.ToDotnet(url), api["ConnectionStrings__Default"]);
        Assert.Equal(url, api["DATABASE_URL"]);

        // Production's database is never read, written to, copied or pointed at.
        Assert.DoesNotContain("prod-db", fixture.DatabaseReads);
        Assert.DoesNotContain(fixture.AllWrites, w => w.Value.Contains("prod-db-host") || w.Value.Contains(ProductionDatabasePassword));
        fixture.Datastores.Verify(d => d.EnsureDatastoreAsync(It.IsAny<ProviderCredentials>(), It.Is<string>(id => id.StartsWith("prod-")),
            It.IsAny<DatastoreEngine>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);

        // Every write is the copy's own production scope: is_preview stated false, never a "preview" target.
        Assert.NotEmpty(fixture.WriteRequests);
        Assert.All(fixture.WriteRequests, w => Assert.DoesNotContain("preview", w.Request.Targets));

        // Recorded as the preview's, where teardown and Settings can find it, and hidden from production's reads.
        await using var db = fixture.NewContext();
        var row = await db.Datastores.IgnoreQueryFilters().SingleAsync(d => d.EnvironmentId == fixture.PreviewEnvironmentId);
        Assert.Equal("postgres", row.Engine);
        var target = await db.DeployTargets.IgnoreQueryFilters().SingleAsync(t => t.Id == row.DeployTargetId);
        Assert.Equal(fixture.PreviewEnvironmentId, target.EnvironmentId);
        Assert.StartsWith(fixture.CoolifyDatabases[resource] + "|", target.ProviderProjectId);
        Assert.False(await db.Datastores.AnyAsync(d => d.ProjectId == fixture.ProjectId && d.EnvironmentId == fixture.PreviewEnvironmentId));
    }

    [Fact]
    public async Task ASecondPush_KeepsThePreviewsDatabase_AndCreatesNoOther()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.RunAsync();

        await fixture.MoveHeadAsync("head-sha-2");
        await fixture.RunAsync("head-sha-2");

        Assert.Single(fixture.Created);
        Assert.Equal(2, fixture.EnsureCalls.Count);
        Assert.Equal(fixture.EnsureCalls[0].Name, fixture.EnsureCalls[1].Name);

        await using var db = fixture.NewContext();
        Assert.Equal(1, await db.Datastores.IgnoreQueryFilters().CountAsync(d => d.EnvironmentId == fixture.PreviewEnvironmentId));
        var lines = await fixture.LogLinesAsync("copy-api");
        Assert.Contains(lines, l => l.Contains("keeps its own PostgreSQL database") && l.Contains(fixture.Created[0]));
    }

    [Fact]
    public async Task TheDeployLogSaysWhichDatabaseThePreviewHas_AndThatItsMigrationsRunOnStart()
    {
        await using var fixture = await Fixture.CreateAsync();

        await fixture.RunAsync();

        var lines = await fixture.LogLinesAsync("copy-api");
        Assert.Contains($"This preview has its own empty PostgreSQL database, {fixture.Created[0]}; production's data is never copied.", lines);
        Assert.Contains(lines, l => l.Contains("migrations run when it starts"));
        Assert.DoesNotContain(lines, l => l.Contains("no database yet"));
    }

    [Fact]
    public async Task AnAppWhoseMigrationsDoNotRunOnStart_IsToldItsPreviewDatabaseStaysEmpty()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.StartCommands
            .Setup(s => s.GetStartCommandAsync(It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProviderStartCommandRead(true, "node server.js", null));

        await fixture.RunAsync();

        var lines = await fixture.LogLinesAsync("copy-api");
        Assert.Contains(lines, l => l.Contains("no migration step") && l.Contains("empty"));
    }

    [Fact]
    public async Task ADatastoreDeployAtCannotCreate_IsNamedWithWhy_AndThePreviewStillDeploys()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.AddProductionTargetAsync("prod-cockroach", """{"role":"database","databaseEngine":"cockroachdb"}""");
        fixture.Datastores
            .Setup(d => d.EnsureDatastoreAsync(It.IsAny<ProviderCredentials>(), It.IsAny<string>(), DatastoreEngine.Postgres,
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new DeployAIException("coolify_api_error", "The server has no room for another database."));

        await fixture.RunAsync();

        await using var db = fixture.NewContext();
        var deployment = await db.Deployments.IgnoreQueryFilters().SingleAsync(d => d.EnvironmentId == fixture.PreviewEnvironmentId);
        Assert.Equal("success", deployment.Status);
        var lines = await fixture.LogLinesAsync("copy-api");
        Assert.Contains(lines, l => l.Contains("no PostgreSQL database") && l.Contains("The server has no room for another database."));
        Assert.Contains(lines, l => l.Contains("cockroachdb") && l.Contains("cannot create"));
        Assert.False(fixture.WritesTo("copy-api").ContainsKey("ConnectionStrings__Default"));
        Assert.False(fixture.WritesTo("copy-api").ContainsKey("DATABASE_URL"));
    }

    [Fact]
    public async Task ObjectStorageIsNotCreatedForAPreview_AndTheLogSaysSo()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.AddProductionTargetAsync("prod-bucket", """{"role":"storage"}""");

        await fixture.RunAsync();

        var lines = await fixture.LogLinesAsync("copy-api");
        Assert.Contains(lines, l => l.Contains("object storage", StringComparison.OrdinalIgnoreCase) && l.Contains("not"));
        Assert.Single(fixture.Created);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly SqliteConnection _connection;

        private Fixture(SqliteConnection connection) => _connection = connection;

        public Guid ProjectId { get; } = Guid.NewGuid();
        public Guid UserId { get; } = Guid.NewGuid();
        public Guid CredentialId { get; } = Guid.NewGuid();
        public Guid PreviewEnvironmentId { get; } = Guid.NewGuid();
        public Guid WebServiceId { get; } = Guid.NewGuid();
        public Guid ApiServiceId { get; } = Guid.NewGuid();
        public Guid ProductionDeploymentId { get; private set; }

        public Mock<IDeploymentProvider> Provider { get; } = new();
        public Mock<IProviderEnvironments> Environments { get; private set; } = null!;
        public Mock<IApplicationDomainAssignment> Domains { get; private set; } = null!;
        public Mock<IProviderCommitPinning> Pinning { get; private set; } = null!;
        public Mock<IProviderManagement> Management { get; } = new();
        public Mock<IGitHubReleaseStatusReporter> Reporter { get; } = new();
        public List<(string App, string Key, string Value)> AllWritesWithApp { get; } = [];
        public IEnumerable<UpsertProviderEnvVarRequest> AllWrites => AllWritesWithApp.Select(w => new UpsertProviderEnvVarRequest(w.Key, w.Value, ProviderEnvVarTypes.Plain, []));

        public Dictionary<string, string> WritesTo(string app) =>
            AllWritesWithApp.Where(w => w.App == app).ToDictionary(w => w.Key, w => w.Value);

        public static async Task<Fixture> CreateAsync()
        {
            var connection = new SqliteConnection("DataSource=:memory:");
            await connection.OpenAsync();
            var fixture = new Fixture(connection);
            await fixture.SeedAsync();
            fixture.SetUpProvider();
            return fixture;
        }

        private async Task SeedAsync()
        {
            await using var db = NewContext();
            await db.Database.EnsureCreatedAsync();
            db.Users.Add(new User { Id = UserId, GitHubId = 1, GitHubLogin = "tester", GitHubTokenEncrypted = [1], CreatedAt = Now, UpdatedAt = Now });
            db.ProviderCredentials.Add(new ProviderCredential
            {
                Id = CredentialId, UserId = UserId, ProviderName = "coolify", TokenEncrypted = [1], IsValid = true, CreatedAt = Now
            });
            var production = new DeployEnvironment
            {
                Id = Guid.NewGuid(), ProjectId = ProjectId, Name = "production", Kind = "production", CoolifyEnvironmentName = "production",
                CreatedAt = Now, UpdatedAt = Now
            };
            db.Projects.Add(new Project
            {
                Id = ProjectId, UserId = UserId, Name = "breeze", GitHubRepoFullName = "tester/breeze", DefaultBranch = "main",
                PreviewsEnabled = true, CreatedAt = Now, UpdatedAt = Now
            });
            db.Environments.Add(production);
            db.Environments.Add(new DeployEnvironment
            {
                Id = PreviewEnvironmentId, ProjectId = ProjectId, Name = "pr-12", Kind = "preview", CoolifyEnvironmentName = "pr-12",
                PullRequestNumber = 12, HeadBranch = "feature/login", HeadSha = Sha, ExpiresAt = Now.AddDays(7), CreatedAt = Now, UpdatedAt = Now
            });
            db.Services.Add(new Service
            {
                Id = WebServiceId, ProjectId = ProjectId, Name = "web", Kind = "static", CreatedAt = Now, UpdatedAt = Now,
                EnvBindingsJson = StoredBindings.Serialize([new EnvBinding("VITE_API_URL", ValueSource.Reference, "${{api.PUBLIC_URL}}", false, false, "test")])
            });
            db.Services.Add(new Service
            {
                Id = ApiServiceId, ProjectId = ProjectId, Name = "api", Kind = "web", CreatedAt = Now, UpdatedAt = Now,
                EnvBindingsJson = StoredBindings.Serialize(
                [
                    new EnvBinding("Cors__Origins__0", ValueSource.Reference, "${{web.PUBLIC_URL}}", false, false, "test"),
                    new EnvBinding("ConnectionStrings__Default", ValueSource.Reference, "${{postgres.CONNECTION_STRING}}", false, true, "test")
                ])
            });
            var web = Target("prod-web", """{"role":"website"}""", WebServiceId, production.Id);
            var api = Target("prod-api", """{"role":"server"}""", ApiServiceId, production.Id);
            db.DeployTargets.AddRange(web, api, Target("prod-db", """{"role":"database","databaseEngine":"postgres"}""", null, production.Id));

            // Production's last release: where its sites are reached today.
            var released = new Deployment
            {
                Id = Guid.NewGuid(), ProjectId = ProjectId, Branch = "main", Status = "success", CreatedAt = Now.AddDays(-1),
                EnvironmentId = production.Id
            };
            released.Targets.Add(new DeploymentTarget { Id = Guid.NewGuid(), DeployTargetId = web.Id, ProviderName = "coolify", Status = "success", DeployUrl = ProductionWeb });
            released.Targets.Add(new DeploymentTarget { Id = Guid.NewGuid(), DeployTargetId = api.Id, ProviderName = "coolify", Status = "success", DeployUrl = ProductionApi });
            db.Deployments.Add(released);
            await db.SaveChangesAsync();
            ProductionDeploymentId = released.Id;
        }

        private DeployTarget Target(string id, string config, Guid? serviceId, Guid environmentId) => new()
        {
            Id = Guid.NewGuid(), ProjectId = ProjectId, ProviderName = "coolify", CredentialId = CredentialId, ProviderProjectId = id,
            ConfigJson = config, ServiceId = serviceId, EnvironmentId = environmentId, CreatedAt = Now,
            CoolifyProjectUuid = "proj-1", CoolifyEnvironmentUuid = "env-prod", CoolifyServerUuid = "server-1", CoolifyDestinationUuid = "dest-1"
        };

        private void SetUpProvider()
        {
            Provider.SetupGet(p => p.ProviderName).Returns("coolify");
            Environments = Provider.As<IProviderEnvironments>();
            Domains = Provider.As<IApplicationDomainAssignment>();
            Pinning = Provider.As<IProviderCommitPinning>();
            Provider.As<IServerAddressProvider>()
                .Setup(a => a.TryGetServerAddressAsync(It.IsAny<ProviderCredentials>(), "server-1", It.IsAny<CancellationToken>()))
                .ReturnsAsync("203.0.113.7");

            foreach (var name in new[] { "web", "api" })
            {
                Environments
                    .Setup(e => e.EnsureApplicationCopyAsync(It.IsAny<ProviderCredentials>(), $"prod-{name}", It.IsAny<EnvironmentApplicationCopyRequest>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(new EnvironmentApplicationCopy($"copy-{name}", false, false, "proj-1", "env-pr-12", "server-1", "dest-1"));
                Provider.Setup(p => p.TriggerDeploymentAsync(It.IsAny<ProviderCredentials>(), $"copy-{name}", It.IsAny<string>(),
                        It.IsAny<IReadOnlyDictionary<string, string>>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(new DeploymentResponse($"dep-copy-{name}", null));
                Provider.Setup(p => p.StreamLogsAsync(It.IsAny<ProviderCredentials>(), $"dep-copy-{name}", It.IsAny<CancellationToken>()))
                    .Returns(Lines("building"));
                Provider.Setup(p => p.GetStatusAsync(It.IsAny<ProviderCredentials>(), $"dep-copy-{name}", It.IsAny<CancellationToken>()))
                    .ReturnsAsync(new DeploymentStatus(DeploymentStatusKind.Success, null, null));
            }

            Management.Setup(m => m.ListEnvVarsAsync(It.IsAny<ProviderCredentials>(), "prod-api", It.IsAny<CancellationToken>()))
                .ReturnsAsync(
                [
                    new ProviderEnvVar("1", "Cors__Origins__0", ProductionWeb, ProviderEnvVarTypes.Plain, [], false),
                    new ProviderEnvVar("2", "ConnectionStrings__Default", $"Host=prod-db-host;Password={ProductionDatabasePassword}", ProviderEnvVarTypes.Plain, [], false),
                    // Not bound by the app model: production's database link wrote it directly.
                    new ProviderEnvVar("6", "DATABASE_URL", $"postgres://prod:{ProductionDatabasePassword}@prod-db-host:5432/prod", ProviderEnvVarTypes.Plain, [], false),
                    new ProviderEnvVar("3", "STRIPE_KEY", "sk_live_1", ProviderEnvVarTypes.Secret, [], false),
                    new ProviderEnvVar("4", "LOG_LEVEL", "info", ProviderEnvVarTypes.Plain, [], false)
                ]);
            Management.Setup(m => m.ListEnvVarsAsync(It.IsAny<ProviderCredentials>(), "prod-web", It.IsAny<CancellationToken>()))
                .ReturnsAsync([new ProviderEnvVar("5", "VITE_API_URL", ProductionApi, ProviderEnvVarTypes.BuildTime, [], false, true)]);
            Management.Setup(m => m.UpsertEnvVarsAsync(It.IsAny<ProviderCredentials>(), It.IsAny<string>(),
                    It.IsAny<IReadOnlyList<UpsertProviderEnvVarRequest>>(), It.IsAny<CancellationToken>()))
                .Callback<ProviderCredentials, string, IReadOnlyList<UpsertProviderEnvVarRequest>, CancellationToken>((_, app, requests, _) =>
                {
                    AllWritesWithApp.AddRange(requests.Select(r => (app, r.Key, r.Value)));
                    WriteRequests.AddRange(requests.Select(r => (app, r)));
                })
                .ReturnsAsync([]);
            Reporter.Setup(r => r.ReportStartedAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(41L);

            // Coolify's datastores, as the ensure contract describes them: one per name and engine in an
            // environment, returned rather than created again when it is already there.
            Datastores = Provider.As<IProviderDatastoreProvisioning>();
            Datastores
                .Setup(d => d.EnsureDatastoreAsync(It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<DatastoreEngine>(),
                    It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((ProviderCredentials _, string app, DatastoreEngine engine, string? name, string? _, CancellationToken _) =>
                {
                    EnsureCalls.Add((app, engine, name));
                    var resource = name ?? $"{app}-{DatastoreEngineValues.ToValue(engine)}";
                    if (!CoolifyDatabases.TryGetValue(resource, out var uuid))
                    {
                        uuid = $"db-uuid-{CoolifyDatabases.Count + 1}";
                        CoolifyDatabases[resource] = uuid;
                        Created.Add(resource);
                    }

                    return new ProvisionedDatabaseService(uuid, resource, "proj-1", "env-pr-12");
                });
            Provider.As<IProviderAppReconciler>()
                .Setup(r => r.ReadLiveStateAsync(It.IsAny<ProviderCredentials>(), It.IsAny<LiveStateRequest>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((ProviderCredentials _, LiveStateRequest request, CancellationToken _) =>
                {
                    DatabaseReads.AddRange(request.DatabaseIds);
                    return new ProviderLiveState(
                        [],
                        request.DatabaseIds.Select(id => CoolifyDatabases.FirstOrDefault(d => d.Value == id) is { Key: { } resource }
                            ? new LiveDatabase(id, DatastoreEngine.Postgres, LiveReadState.Found, null, PreviewDatabaseUrl(id, resource))
                            : new LiveDatabase(id, null, LiveReadState.NotFound, "not there", null)).ToList());
                });
            StartCommands = Provider.As<IProviderApplicationStartCommand>();
            StartCommands
                .Setup(s => s.GetStartCommandAsync(It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ProviderStartCommandRead(true, ReleaseCommandWrapper.Wrap("npx prisma migrate deploy", "node server.js"), null));
        }

        public Mock<IProviderDatastoreProvisioning> Datastores { get; private set; } = null!;
        public Mock<IProviderApplicationStartCommand> StartCommands { get; private set; } = null!;
        public Dictionary<string, string> CoolifyDatabases { get; } = [];
        public List<string> Created { get; } = [];
        public List<(string App, DatastoreEngine Engine, string? Name)> EnsureCalls { get; } = [];
        public List<string> DatabaseReads { get; } = [];
        public List<(string App, UpsertProviderEnvVarRequest Request)> WriteRequests { get; } = [];

        public static string PreviewDatabaseUrl(string uuid, string resource) =>
            $"postgres://{resource.Replace('-', '_')}:preview-pw@{uuid}:5432/{resource.Replace('-', '_')}";

        public async Task AddProductionTargetAsync(string id, string config)
        {
            await using var db = NewContext();
            var production = await db.Environments.SingleAsync(e => e.ProjectId == ProjectId && e.Kind == "production");
            db.DeployTargets.Add(Target(id, config, null, production.Id));
            await db.SaveChangesAsync();
        }

        private static async IAsyncEnumerable<string> Lines(string line, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            yield return line;
        }

        public async Task MoveHeadAsync(string sha)
        {
            await using var db = NewContext();
            var environment = await db.Environments.SingleAsync(e => e.Id == PreviewEnvironmentId);
            environment.HeadSha = sha;
            await db.SaveChangesAsync();
        }

        public async Task CloseAsync()
        {
            await using var db = NewContext();
            var environment = await db.Environments.SingleAsync(e => e.Id == PreviewEnvironmentId);
            environment.ExpiresAt = Now.AddMinutes(-1);
            await db.SaveChangesAsync();
        }

        public async Task RunAsync(string sha = Sha)
        {
            await using var db = NewContext();
            var providers = new Mock<IProviderFactory>();
            providers.Setup(f => f.GetProvider("coolify")).Returns(Provider.Object);
            var management = new Mock<IProviderManagementFactory>();
            management.Setup(f => f.GetManagement("coolify")).Returns(Management.Object);
            var tokens = new Mock<IProviderCredentialTokenService>();
            tokens.Setup(t => t.GetTokenAsync(It.IsAny<ProviderCredential>(), It.IsAny<CancellationToken>())).ReturnsAsync("coolify-token");
            var job = new PreviewDeployJob(
                db, providers.Object, management.Object, tokens.Object, Reporter.Object, Mock.Of<IEncryptionService>(),
                new PullRequestPreviewHandlerTests.ManualTime(Now), NullLogger<PreviewDeployJob>.Instance);
            await job.RunAsync(PreviewEnvironmentId, sha, CancellationToken.None);
        }

        public async Task<List<string>> LogLinesAsync(string copyApplicationId)
        {
            await using var db = NewContext();
            return await db.DeploymentLogs
                .Where(l => l.DeploymentTarget.DeployTarget.ProviderProjectId == copyApplicationId)
                .IgnoreQueryFilters()
                .OrderBy(l => l.Sequence)
                .Select(l => l.Line)
                .ToListAsync();
        }

        public DeployAIDbContext NewContext() =>
            new(new DbContextOptionsBuilder<DeployAIDbContext>()
                .UseSqlite(_connection)
                .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
                .Options);

        public async ValueTask DisposeAsync() => await _connection.DisposeAsync();
    }
}
