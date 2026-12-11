using DeployAI.Api.Services;
using DeployAI.Api.Services.AppModel;
using DeployAI.Core.AppSpec;
using DeployAI.Core.Deployments;
using DeployAI.Core.Exceptions;
using DeployAI.Core.Providers;
using DeployAI.Data;
using DeployAI.Data.Entities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace DeployAI.Tests.Services.AppModel;

/// <summary>
/// <see cref="DatastoreProvisioningService"/> (plan item 3.36): a datastore the user asked for is
/// ensured beside the app's Coolify server on every deploy, linked to one database target of its own,
/// and never created twice — not on the second deploy, and not as a second Postgres beside the one
/// the legacy IncludePostgres path already made. One row's failure never stops the next.
/// </summary>
public class DatastoreProvisioningServiceTests
{
    [Fact]
    public async Task ARequestedMySqlRow_CreatesOneDatabaseTarget_AndLinksIt()
    {
        await using var f = await Fixture.CreateAsync();
        var row = await f.AddRowAsync("mysql", DatastoreEngineValues.MySql, version: "8.4", requested: true);
        f.Returns("mysql", new ProvisionedDatabaseService("db-mysql", "mysql", "proj-1", "env-1"));

        var lines = await f.EnsureAsync();

        Assert.Equal(["Created the MySQL database 'mysql' (version 8.4) on Coolify."], lines);
        f.Provisioning.Verify(p => p.EnsureDatastoreAsync(
            It.Is<ProviderCredentials>(c => c.Token == "coolify-token"), "app-api", DatastoreEngine.MySql, "mysql", "8.4", It.IsAny<CancellationToken>()), Times.Once);

        await using var check = f.NewDb();
        var target = Assert.Single(await check.DeployTargets.Where(t => t.Id != f.ServerId).ToListAsync());
        Assert.Equal(ProviderNameValues.Coolify, target.ProviderName);
        Assert.Equal(f.CredentialId, target.CredentialId);
        Assert.Equal("db-mysql|env-1", target.ProviderProjectId);
        var config = DeployTargetConfig.Parse(target.ConfigJson);
        Assert.True(config.IsDatabaseTarget);
        Assert.Equal(DatastoreEngineValues.MySql, config.DatabaseEngine);
        Assert.Equal("mysql", config.LinkedServiceName);
        Assert.Equal(target.Id, (await check.Datastores.SingleAsync(d => d.Id == row.Id)).DeployTargetId);
    }

    [Fact]
    public async Task ADatabaseCreatedOnDeployAtsServers_SaysWhatItMayUse()
    {
        // Plan item 6.3 (D-T): the provider created it with the limits; the user reads them here.
        var platformToken = CoolifyCredentialStorage.Serialize(
            "https://coolify.deployat.test", "operator-token", shared: true, new ContainerLimits("1", "1g"));
        await using var f = await Fixture.CreateAsync(token: platformToken);
        await f.AddRowAsync("mysql", DatastoreEngineValues.MySql, requested: true);
        f.Returns("mysql", new ProvisionedDatabaseService("db-mysql", "mysql", "proj-1", "env-1"));

        var lines = await f.EnsureAsync();

        Assert.Equal(
            ["Created the MySQL database 'mysql' on Coolify. On DeployAt's servers it may use at most 1 CPU and 1 GB of memory."],
            lines);
    }

    [Fact]
    public async Task ASecondRun_MakesNoSecondTarget_AndWritesNoLine()
    {
        await using var f = await Fixture.CreateAsync();
        await f.AddRowAsync("mysql", DatastoreEngineValues.MySql, requested: true);
        f.Returns("mysql", new ProvisionedDatabaseService("db-mysql", "mysql", "proj-1", "env-1"));

        await f.EnsureAsync();
        var second = await f.EnsureAsync();

        Assert.Empty(second);
        await using var check = f.NewDb();
        Assert.Single(await check.DeployTargets.Where(t => t.Id != f.ServerId).ToListAsync());
    }

    [Fact]
    public async Task ALinkedTargetPointingAtAnotherResource_IsReCreated_InPlace()
    {
        await using var f = await Fixture.CreateAsync();
        await f.AddRowAsync("mysql", DatastoreEngineValues.MySql, requested: true);
        f.Returns("mysql", new ProvisionedDatabaseService("db-mysql", "mysql", "proj-1", "env-1"));
        await f.EnsureAsync();

        // Deleted by hand in Coolify: the provider made a new one under the same name.
        f.Returns("mysql", new ProvisionedDatabaseService("db-mysql-new", "mysql", "proj-1", "env-1"));
        var lines = await f.EnsureAsync();

        Assert.Equal(["Re-created the MySQL database 'mysql' on Coolify; the one DeployAt had recorded was no longer there."], lines);
        await using var check = f.NewDb();
        var target = Assert.Single(await check.DeployTargets.Where(t => t.Id != f.ServerId).ToListAsync());
        Assert.Equal("db-mysql-new|env-1", target.ProviderProjectId);
    }

    [Fact]
    public async Task AnUnrequestedDeclaredRow_IsUntouched_AndTheProviderIsNotCalled()
    {
        await using var f = await Fixture.CreateAsync();
        var row = await f.AddRowAsync("mysql", DatastoreEngineValues.MySql, requested: false, origin: DatastoreOriginValues.Declared);

        var lines = await f.EnsureAsync();

        Assert.Empty(lines);
        f.Provisioning.VerifyNoOtherCalls();
        await using var check = f.NewDb();
        Assert.Null((await check.Datastores.SingleAsync(d => d.Id == row.Id)).DeployTargetId);
        Assert.Empty(await check.DeployTargets.Where(t => t.Id != f.ServerId).ToListAsync());
    }

    [Fact]
    public async Task NoCoolifyServer_GivesTheNamedLine()
    {
        await using var f = await Fixture.CreateAsync(serverProvider: ProviderNameValues.Railway);
        await f.AddRowAsync("mysql", DatastoreEngineValues.MySql, requested: true);

        var lines = await f.EnsureAsync();

        Assert.Equal(["The database 'mysql' (mysql) was not created: this app has no server on Coolify to place it beside."], lines);
        f.Provisioning.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ANullResult_GivesTheCouldNotLine_AndNoTarget()
    {
        await using var f = await Fixture.CreateAsync();
        var row = await f.AddRowAsync("mysql", DatastoreEngineValues.MySql, requested: true);
        f.Returns("mysql", null);

        var lines = await f.EnsureAsync();

        Assert.Equal(["Could not tell where the server lives on Coolify, so the database 'mysql' was not created; DeployAt will try again on the next deploy."], lines);
        await using var check = f.NewDb();
        Assert.Empty(await check.DeployTargets.Where(t => t.Id != f.ServerId).ToListAsync());
        Assert.Null((await check.Datastores.SingleAsync(d => d.Id == row.Id)).DeployTargetId);
    }

    [Fact]
    public async Task ARequestedPostgresRow_WithALegacyPostgresTarget_LinksIt_WithoutCalling()
    {
        await using var f = await Fixture.CreateAsync();
        var legacy = await f.AddDatabaseTargetAsync(DatastoreEngineValues.Postgres, "db-pg|env-1", "demo-postgres");
        var row = await f.AddRowAsync("postgres", DatastoreEngineValues.Postgres, requested: true, origin: DatastoreOriginValues.User);

        var lines = await f.EnsureAsync();

        Assert.Empty(lines);
        f.Provisioning.VerifyNoOtherCalls();

        // Once adopted, the row is ensured like any other, under the name Coolify knows it by, so the
        // same resource answers and nothing is created or written.
        f.Returns("demo-postgres", new ProvisionedDatabaseService("db-pg", "demo-postgres", "proj-1", "env-1"));
        var again = await f.EnsureAsync();

        Assert.Empty(again);
        f.Provisioning.Verify(p => p.EnsureDatastoreAsync(
            It.IsAny<ProviderCredentials>(), "app-api", DatastoreEngine.Postgres, "demo-postgres", It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Once);
        await using var check = f.NewDb();
        Assert.Equal(legacy, (await check.Datastores.SingleAsync(d => d.Id == row.Id)).DeployTargetId);
        Assert.Single(await check.DeployTargets.Where(t => t.Id != f.ServerId).ToListAsync());
    }

    // Review of 3.36: a linked Postgres or Redis returned before reaching the provider, so a database the
    // user asked for, created here and then deleted by hand in Coolify, was never made again and the
    // app's references pointed at nothing.
    [Theory]
    [InlineData(DatastoreEngineValues.Postgres, "PostgreSQL")]
    [InlineData(DatastoreEngineValues.Redis, "Redis")]
    public async Task AUserPostgresOrRedis_DeletedByHandInCoolify_IsReCreated(string engine, string display)
    {
        await using var f = await Fixture.CreateAsync();
        await f.AddRowAsync(engine, engine, requested: true);
        f.Returns(engine, new ProvisionedDatabaseService($"db-{engine}", engine, "proj-1", "env-1"));
        Assert.Equal([$"Created the {display} database '{engine}' on Coolify."], await f.EnsureAsync());

        f.Returns(engine, new ProvisionedDatabaseService($"db-{engine}-new", engine, "proj-1", "env-1"));
        var lines = await f.EnsureAsync();

        Assert.Equal([$"Re-created the {display} database '{engine}' on Coolify; the one DeployAt had recorded was no longer there."], lines);
        await using var check = f.NewDb();
        var target = Assert.Single(await check.DeployTargets.Where(t => t.Id != f.ServerId).ToListAsync());
        Assert.Equal($"db-{engine}-new|env-1", target.ProviderProjectId);
    }

    [Fact]
    public async Task ALinkedRow_IsEnsuredUnderTheNameCoolifyReported_NotARenamedRowName()
    {
        await using var f = await Fixture.CreateAsync();
        var row = await f.AddRowAsync("mysql", DatastoreEngineValues.MySql, requested: true);
        f.Returns("mysql", new ProvisionedDatabaseService("db-mysql", "mysql", "proj-1", "env-1"));
        await f.EnsureAsync();

        await using (var db = f.NewDb())
        {
            (await db.Datastores.SingleAsync(d => d.Id == row.Id)).Name = "orders";
            await db.SaveChangesAsync();
        }

        var lines = await f.EnsureAsync();

        Assert.Empty(lines);
        f.Provisioning.Verify(p => p.EnsureDatastoreAsync(
            It.IsAny<ProviderCredentials>(), It.IsAny<string>(), DatastoreEngine.MySql, "mysql", It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
        f.Provisioning.Verify(p => p.EnsureDatastoreAsync(
            It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<DatastoreEngine>(), "orders", It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ALegacyTargetAnotherRowHolds_IsNotLinkedTwice()
    {
        await using var f = await Fixture.CreateAsync();
        var legacy = await f.AddDatabaseTargetAsync(DatastoreEngineValues.Postgres, "db-pg|env-1", "demo-postgres");
        await f.AddRowAsync("postgres", DatastoreEngineValues.Postgres, requested: false, origin: DatastoreOriginValues.Target, deployTargetId: legacy);
        var row = await f.AddRowAsync("postgres-2", DatastoreEngineValues.Postgres, requested: true, origin: DatastoreOriginValues.User);
        f.Returns("postgres-2", new ProvisionedDatabaseService("db-pg-2", "postgres-2", "proj-1", "env-1"));

        var lines = await f.EnsureAsync();

        Assert.Equal(["Created the PostgreSQL database 'postgres-2' on Coolify."], lines);
        await using var check = f.NewDb();
        var linked = (await check.Datastores.SingleAsync(d => d.Id == row.Id)).DeployTargetId;
        Assert.NotNull(linked);
        Assert.NotEqual(legacy, linked);
    }

    [Fact]
    public async Task TwoMySqlRows_GiveTwoTargets()
    {
        await using var f = await Fixture.CreateAsync();
        await f.AddRowAsync("mysql", DatastoreEngineValues.MySql, requested: true);
        await f.AddRowAsync("orders", DatastoreEngineValues.MySql, requested: true);
        f.Returns("mysql", new ProvisionedDatabaseService("db-1", "mysql", "proj-1", "env-1"));
        f.Returns("orders", new ProvisionedDatabaseService("db-2", "orders", "proj-1", "env-1"));

        var lines = await f.EnsureAsync();
        var again = await f.EnsureAsync();

        Assert.Equal(2, lines.Count);
        Assert.Empty(again);
        await using var check = f.NewDb();
        var targets = await check.DeployTargets.Where(t => t.Id != f.ServerId).ToListAsync();
        Assert.Equal(["db-1|env-1", "db-2|env-1"], targets.Select(t => t.ProviderProjectId).Order());
        var rows = await check.Datastores.ToListAsync();
        Assert.Equal(2, rows.Select(r => r.DeployTargetId).Distinct().Count());
    }

    [Fact]
    public async Task AProviderThrowOnOneRow_StillEnsuresTheNext()
    {
        await using var f = await Fixture.CreateAsync();
        await f.AddRowAsync("mysql", DatastoreEngineValues.MySql, requested: true, createdAt: DateTimeOffset.UtcNow.AddMinutes(-2));
        await f.AddRowAsync("mongo", DatastoreEngineValues.MongoDb, requested: true, createdAt: DateTimeOffset.UtcNow.AddMinutes(-1));
        f.Throws("mysql", new DeployAIException("coolify_api_error", "Coolify said 500"));
        f.Returns("mongo", new ProvisionedDatabaseService("db-mongo", "mongo", "proj-1", "env-1"));

        var lines = await f.EnsureAsync();

        Assert.Equal(
            [
                "Could not create the MySQL database 'mysql' on Coolify: Coolify said 500. DeployAt will try again on the next deploy.",
                "Created the MongoDB database 'mongo' on Coolify."
            ],
            lines);
        await using var check = f.NewDb();
        Assert.Equal("db-mongo|env-1", Assert.Single(await check.DeployTargets.Where(t => t.Id != f.ServerId).ToListAsync()).ProviderProjectId);
    }

    [Fact]
    public async Task TheDeploysCancellation_IsNotSwallowed()
    {
        await using var f = await Fixture.CreateAsync();
        await f.AddRowAsync("mysql", DatastoreEngineValues.MySql, requested: true);
        using var cts = new CancellationTokenSource();
        f.Provisioning
            .Setup(p => p.EnsureDatastoreAsync(It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<DatastoreEngine>(), "mysql", It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                cts.Cancel();
                return Task.FromException<ProvisionedDatabaseService?>(new OperationCanceledException(cts.Token));
            });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => f.EnsureAsync(cts.Token));
    }

    [Fact]
    public async Task AnHttpTimeout_IsACouldNotLine_NotACancelledDeploy()
    {
        await using var f = await Fixture.CreateAsync();
        await f.AddRowAsync("mysql", DatastoreEngineValues.MySql, requested: true);
        f.Throws("mysql", new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout"));

        var lines = await f.EnsureAsync();

        Assert.Equal(["Could not create the MySQL database 'mysql' on Coolify: something went wrong talking to Coolify. DeployAt will try again on the next deploy."], lines);
    }

    [Fact]
    public async Task AnUnreadablePlacement_SaysItCouldNotLook_NotThatCreatingFailed()
    {
        // Plan item 3.48: Coolify could not list one of the user's projects, so it never looked
        // for the database, let alone tried to create one. The line says which absence it is.
        await using var f = await Fixture.CreateAsync();
        await f.AddRowAsync("mysql", DatastoreEngineValues.MySql, requested: true);
        f.Throws("mysql", new DeployAIException(
            DatabaseProvisioningErrorCodes.PlacementUnreadable,
            "DeployAt could not read 1 of your Coolify projects, so it could not find where this app lives to add its database next to it."));

        var lines = await f.EnsureAsync();

        Assert.Equal(
            ["Could not look for or create the MySQL database 'mysql': DeployAt could not read 1 of your Coolify projects, so it could not find where this app lives to add its database next to it. Nothing was created; the next deploy tries again."],
            lines);
    }

    [Fact]
    public async Task Add_InsertsARequestedUserRow_NamedInTheSharedNamespace_WithItsVersionTruncated()
    {
        await using var f = await Fixture.CreateAsync();
        await f.AddRowAsync("mysql", DatastoreEngineValues.MySql, requested: false, origin: DatastoreOriginValues.Declared);
        await f.AddServiceAsync("mysql-2");

        await using var db = f.NewDb();
        var row = await f.Service(db).AddAsync(await f.LoadProjectAsync(db), DatastoreEngine.MySql, new string('9', 80), null, CancellationToken.None);

        await using var check = f.NewDb();
        var stored = await check.Datastores.SingleAsync(d => d.Id == row.Id);
        Assert.Equal(DatastoreOriginValues.User, stored.Origin);
        Assert.NotNull(stored.RequestedAt);
        Assert.Equal(DatastoreEngineValues.MySql, stored.Engine);
        Assert.Equal(64, stored.Version!.Length);
        Assert.Equal("mysql-3", stored.Name);
        Assert.Null(stored.DeployTargetId);
    }

    [Fact]
    public async Task Add_UsesTheNameGiven_WhenItIsFree()
    {
        await using var f = await Fixture.CreateAsync();

        await using var db = f.NewDb();
        var row = await f.Service(db).AddAsync(await f.LoadProjectAsync(db), DatastoreEngine.MariaDb, "11", "Shop DB", CancellationToken.None);

        Assert.Equal("shop-db", row.Name);
        Assert.Equal("11", row.Version);
    }

    [Fact]
    public async Task Request_SetsRequestedAtOnce()
    {
        await using var f = await Fixture.CreateAsync();
        var row = await f.AddRowAsync("mysql", DatastoreEngineValues.MySql, requested: false, origin: DatastoreOriginValues.Declared);

        await using (var db = f.NewDb())
            await f.Service(db).RequestAsync(await f.LoadProjectAsync(db), row.Id, CancellationToken.None);
        DateTimeOffset? first;
        await using (var check = f.NewDb())
            first = (await check.Datastores.SingleAsync(d => d.Id == row.Id)).RequestedAt;

        await using (var db = f.NewDb())
            await f.Service(db).RequestAsync(await f.LoadProjectAsync(db), row.Id, CancellationToken.None);

        Assert.NotNull(first);
        await using var after = f.NewDb();
        Assert.Equal(first, (await after.Datastores.SingleAsync(d => d.Id == row.Id)).RequestedAt);
    }

    /// <summary>A sqlite project with one Coolify server target on <c>app-api</c>.</summary>
    internal sealed class Fixture : IAsyncDisposable
    {
        private readonly SqliteConnection _connection;
        private readonly IDeploymentProvider? _realProvider;

        private Fixture(SqliteConnection connection, IDeploymentProvider? realProvider)
        {
            _connection = connection;
            _realProvider = realProvider;
            var provider = new Mock<IDeploymentProvider>();
            Provisioning = provider.As<IProviderDatastoreProvisioning>();
            MockProvider = provider;
        }

        public Guid ProjectId { get; } = Guid.NewGuid();
        public Guid ServerId { get; } = Guid.NewGuid();
        public Guid CredentialId { get; } = Guid.NewGuid();
        public Mock<IDeploymentProvider> MockProvider { get; }
        public Mock<IProviderDatastoreProvisioning> Provisioning { get; }
        public string Token { get; set; } = "coolify-token";

        public static async Task<Fixture> CreateAsync(
            string serverProvider = ProviderNameValues.Coolify,
            IDeploymentProvider? provider = null,
            string token = "coolify-token")
        {
            var connection = new SqliteConnection("DataSource=:memory:");
            connection.Open();
            var f = new Fixture(connection, provider) { Token = token };
            await using var db = f.NewDb();
            await db.Database.EnsureCreatedAsync();
            var userId = Guid.NewGuid();
            var now = DateTimeOffset.UtcNow;
            db.Users.Add(new User { Id = userId, GitHubId = 1, GitHubLogin = "tester", CreatedAt = now });
            db.ProviderCredentials.Add(new ProviderCredential
            {
                Id = f.CredentialId, UserId = userId, ProviderName = serverProvider, TokenEncrypted = [1], CreatedAt = now
            });
            db.Projects.Add(new Project
            {
                Id = f.ProjectId, UserId = userId, Name = "Demo", GitHubRepoFullName = "tester/demo",
                DefaultBranch = "main", CreatedAt = now, UpdatedAt = now
            });
            db.DeployTargets.Add(new DeployTarget
            {
                Id = f.ServerId, ProjectId = f.ProjectId, ProviderName = serverProvider, CredentialId = f.CredentialId,
                ProviderProjectId = "app-api", ConfigJson = """{"role":"server"}""", CreatedAt = now.AddDays(-1)
            });
            await db.SaveChangesAsync();
            return f;
        }

        public DeployAIDbContext NewDb() =>
            new(new DbContextOptionsBuilder<DeployAIDbContext>().UseSqlite(_connection).Options);

        public async Task<Datastore> AddRowAsync(
            string name,
            string engine,
            string? version = null,
            bool requested = true,
            string origin = DatastoreOriginValues.User,
            Guid? deployTargetId = null,
            DateTimeOffset? createdAt = null)
        {
            var now = createdAt ?? DateTimeOffset.UtcNow;
            var row = new Datastore
            {
                Id = Guid.NewGuid(), ProjectId = ProjectId, Name = name, Engine = engine, Version = version,
                Origin = origin, DeployTargetId = deployTargetId, RequestedAt = requested ? now : null,
                CreatedAt = now, UpdatedAt = now
            };
            await using var db = NewDb();
            db.Datastores.Add(row);
            await db.SaveChangesAsync();
            return row;
        }

        public async Task<Guid> AddDatabaseTargetAsync(string engine, string providerProjectId, string linkedName)
        {
            var id = Guid.NewGuid();
            await using var db = NewDb();
            db.DeployTargets.Add(new DeployTarget
            {
                Id = id, ProjectId = ProjectId, ProviderName = ProviderNameValues.Coolify, CredentialId = CredentialId,
                ProviderProjectId = providerProjectId,
                ConfigJson = DeployTargetConfig.FromDatabaseService(engine, "proj-1", linkedName).ToJson(),
                CreatedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
            return id;
        }

        public async Task AddServiceAsync(string name)
        {
            await using var db = NewDb();
            db.Services.Add(new Service
            {
                Id = Guid.NewGuid(), ProjectId = ProjectId, Name = name, Kind = ServiceKindValues.Web,
                CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }

        public void Returns(string name, ProvisionedDatabaseService? result) =>
            Provisioning
                .Setup(p => p.EnsureDatastoreAsync(It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<DatastoreEngine>(), name, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(result);

        public void Throws(string name, Exception exception) =>
            Provisioning
                .Setup(p => p.EnsureDatastoreAsync(It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<DatastoreEngine>(), name, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(exception);

        public Task<Project> LoadProjectAsync(DeployAIDbContext db) =>
            db.Projects.Include(p => p.DeployTargets).ThenInclude(t => t.Credential).SingleAsync(p => p.Id == ProjectId);

        public DatastoreProvisioningService Service(DeployAIDbContext db)
        {
            var providers = new Mock<IProviderFactory>();
            providers.Setup(p => p.GetProvider(ProviderNameValues.Coolify)).Returns(_realProvider ?? MockProvider.Object);
            var tokens = new Mock<IProviderCredentialTokenService>();
            tokens.Setup(t => t.GetTokenAsync(It.IsAny<ProviderCredential>(), It.IsAny<CancellationToken>())).ReturnsAsync(Token);
            return new DatastoreProvisioningService(db, providers.Object, tokens.Object, NullLogger<DatastoreProvisioningService>.Instance);
        }

        /// <summary>One deploy's ensure, on a fresh context as a deploy job would have.</summary>
        public async Task<IReadOnlyList<string>> EnsureAsync(CancellationToken ct = default)
        {
            await using var db = NewDb();
            return await Service(db).EnsureRequestedAsync(await LoadProjectAsync(db), ct);
        }

        public async ValueTask DisposeAsync() => await _connection.DisposeAsync();
    }
}
