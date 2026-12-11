using DeployAI.Api.Services.AppModel;
using DeployAI.Api.Services.Detection;
using DeployAI.Core.AppSpec;
using DeployAI.Core.Detection;
using DeployAI.Data;
using DeployAI.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;

namespace DeployAI.Tests.Services;

/// <summary>
/// Plan item 3.5: every project is moved onto the service/environment model on every deploy, not
/// only when it is created — a backfill that runs once never reaches a project made after it, and a
/// project made before it never gets one at all. Each sync must be idempotent: the second run with
/// nothing changed writes nothing.
/// </summary>
public class AppModelServiceTests
{
    private const string StaticWebsite =
        """{"role":"website","rootDirectory":"client","detectionUnitPath":"client","coolifyBuildPack":"static"}""";
    private const string Server =
        """{"role":"server","rootDirectory":"api","detectionUnitPath":"api","startCommand":"node server.js"}""";
    private const string Postgres = """{"role":"database","databaseEngine":"postgres"}""";

    private readonly string _dbName = Guid.NewGuid().ToString();
    private readonly Guid _projectId = Guid.NewGuid();
    private readonly FakeDetection _detection = new();

    [Fact]
    public async Task ALegacyProject_GetsProduction_AndAServicePerDeployableTarget()
    {
        await SeedAsync(StaticWebsite, Server, Postgres);

        await using var db = NewDb();
        var result = await NewService(db).EnsureAsync(await LoadAsync(db), "abc123", CancellationToken.None);

        var environment = Assert.Single(await db.Environments.Where(e => e.ProjectId == _projectId).ToListAsync());
        Assert.Equal("production", environment.Name);
        Assert.Equal(EnvironmentKindValues.Production, environment.Kind);
        Assert.Equal("active", environment.State);

        var services = await db.Services.Where(s => s.ProjectId == _projectId).ToListAsync();
        Assert.Equal(2, services.Count);
        var web = Assert.Single(services, s => s.Name == "web");
        Assert.Equal(ServiceKindValues.Static, web.Kind);
        Assert.Equal("client", web.UnitPath);
        Assert.Equal(Service.Origins.Target, web.Origin);
        var api = Assert.Single(services, s => s.Name == "api");
        Assert.Equal(ServiceKindValues.Web, api.Kind);
        Assert.Equal("api", api.UnitPath);

        var targets = await db.DeployTargets.Where(t => t.ProjectId == _projectId).ToListAsync();
        Assert.All(targets, t => Assert.Equal(environment.Id, t.EnvironmentId));
        Assert.Equal(web.Id, targets.Single(t => t.ConfigJson == StaticWebsite).ServiceId);
        Assert.Equal(api.Id, targets.Single(t => t.ConfigJson == Server).ServiceId);
        Assert.Null(targets.Single(t => t.ConfigJson == Postgres).ServiceId);

        Assert.Equal(new[] { "api", "web" }, result.CreatedServices.Order().ToArray());
        Assert.Equal(3, result.TargetsAttached);
    }

    [Theory]
    [InlineData("""{"role":"website","outputDirectory":"public","framework":"hugo"}""", ServiceKindValues.Static)]
    [InlineData("""{"role":"website","outputDirectory":"dist","framework":"next"}""", ServiceKindValues.Web)]
    [InlineData("""{"role":"website","outputDirectory":"dist","framework":"hugo","startCommand":"npm start"}""", ServiceKindValues.Web)]
    [InlineData("""{"role":"website","framework":"hugo"}""", ServiceKindValues.Web)]
    [InlineData("""{"role":"website","composeFileLocation":"/docker-compose.yml","outputDirectory":"dist"}""", ServiceKindValues.Web)]
    // Plan item 3.43: a client-side SPA inlines its environment at build time, which is not the same as
    // rendering on a server. Built files are built files.
    [InlineData("""{"role":"website","outputDirectory":"dist/browser","framework":"angular"}""", ServiceKindValues.Static)]
    [InlineData("""{"role":"website","outputDirectory":"dist","framework":"vite","startCommand":"npx serve -s dist"}""", ServiceKindValues.Static)]
    [InlineData("""{"role":"website","framework":"react","startCommand":"http-server ./build"}""", ServiceKindValues.Static)]
    [InlineData("""{"role":"website","outputDirectory":"dist","framework":"astro"}""", ServiceKindValues.Static)]
    [InlineData("""{"role":"website","outputDirectory":"dist","framework":"astro","startCommand":"node ./dist/server/entry.mjs"}""", ServiceKindValues.Web)]
    [InlineData("""{"role":"website","outputDirectory":"dist","framework":"vite","startCommand":"node server.js"}""", ServiceKindValues.Web)]
    [InlineData("""{"role":"website","outputDirectory":".output","framework":"nuxt"}""", ServiceKindValues.Web)]
    [InlineData("""{"role":"website","outputDirectory":".next","framework":"next"}""", ServiceKindValues.Web)]
    public async Task AWebsitesKind_FollowsItsBuild(string config, string expectedKind)
    {
        await SeedAsync(config);

        await using var db = NewDb();
        await NewService(db).EnsureAsync(await LoadAsync(db), "abc123", CancellationToken.None);

        Assert.Equal(expectedKind, (await db.Services.SingleAsync(s => s.ProjectId == _projectId)).Kind);
    }

    [Fact]
    public async Task AComposeTarget_IsNamedApp()
    {
        await SeedAsync("""{"role":"website","composeFileLocation":"/docker-compose.yml"}""");

        await using var db = NewDb();
        await NewService(db).EnsureAsync(await LoadAsync(db), "abc123", CancellationToken.None);

        Assert.Equal("app", (await db.Services.SingleAsync(s => s.ProjectId == _projectId)).Name);
    }

    [Fact]
    public async Task ASecondRun_WithNothingChanged_WritesNothing()
    {
        await SeedAsync(StaticWebsite, Server, Postgres);
        _detection.Processes = [Worker("api", "worker", "node worker.js", "api/Procfile")];
        await using (var first = NewDb())
            await NewService(first).EnsureAsync(await LoadAsync(first), "abc123", CancellationToken.None);

        Dictionary<Guid, DateTimeOffset> updatedAt;
        await using (var snapshot = NewDb())
            updatedAt = await snapshot.Services.ToDictionaryAsync(s => s.Id, s => s.UpdatedAt);

        await using var db = NewDb();
        var saves = new SaveCounter();
        await using var counted = NewDb(saves);
        var result = await NewService(counted).EnsureAsync(await LoadAsync(counted), "abc123", CancellationToken.None);

        Assert.Empty(result.CreatedServices);
        Assert.Equal(0, result.TargetsAttached);
        Assert.Equal(0, saves.ChangedRows);
        Assert.Single(await db.Environments.ToListAsync());
        var services = await db.Services.ToListAsync();
        Assert.Equal(3, services.Count);
        Assert.All(services, s => Assert.Equal(updatedAt[s.Id], s.UpdatedAt));
    }

    [Fact]
    public async Task ANameAlreadyTaken_UsesTheUnitsLastSegment()
    {
        await SeedAsync("""{"role":"server","detectionUnitPath":"services/Billing_API"}""");
        await using (var seed = NewDb())
        {
            seed.Services.Add(new Service
            {
                Id = Guid.NewGuid(), ProjectId = _projectId, Name = "api", Kind = ServiceKindValues.Worker,
                Origin = Service.Origins.Declared, ProcessName = "api", UnitPath = "other",
                CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
            });
            await seed.SaveChangesAsync();
        }

        await using var db = NewDb();
        await NewService(db).EnsureAsync(await LoadAsync(db), "abc123", CancellationToken.None);

        var target = await db.DeployTargets.SingleAsync(t => t.ProjectId == _projectId);
        Assert.Equal("billing-api", (await db.Services.SingleAsync(s => s.Id == target.ServiceId)).Name);
    }

    [Fact]
    public async Task AProcfileWorker_BesideTheWebProcess_BecomesADeclaredWorkerService()
    {
        await SeedAsync(Server);
        _detection.Processes = [Worker("api", "worker", "node worker.js", "api/Procfile")];

        await using var db = NewDb();
        var result = await NewService(db).EnsureAsync(await LoadAsync(db), "abc123", CancellationToken.None);

        var worker = await db.Services.SingleAsync(s => s.ProjectId == _projectId && s.Origin == Service.Origins.Declared);
        Assert.Equal("worker", worker.Name);
        Assert.Equal(ServiceKindValues.Worker, worker.Kind);
        Assert.Equal("api", worker.UnitPath);
        Assert.Equal("worker", worker.ProcessName);
        Assert.Equal("node worker.js", worker.StartCommand);
        Assert.Null(worker.CronSchedule);
        Assert.Empty(await db.DeployTargets.Where(t => t.ServiceId == worker.Id).ToListAsync());
        Assert.Contains("worker", result.CreatedServices);
        Assert.Contains(result.Notes, n =>
            n.Contains("api/Procfile declares a worker 'worker' (node worker.js)") &&
            n.Contains("DeployAt has recorded it. Confirm it in Settings → Services to run it."));
    }

    /// <summary>
    /// Plan item 3.12: a Procfile line is not consent to start a process on someone's server, so a
    /// declared worker or cron job is recorded unconfirmed and the note says where to confirm it.
    /// </summary>
    [Fact]
    public async Task ADeclaredWorkerAndCron_AreRecordedUnconfirmed_AndTheNotesSayWhereToConfirmThem()
    {
        await SeedAsync(Server);
        _detection.Processes =
        [
            Worker("api", "worker", "node worker.js", "api/Procfile"),
            Job("api", "nightly", "node jobs/nightly.js", "render.yaml", "0 3 * * *")
        ];

        await using var db = NewDb();
        var result = await NewService(db).EnsureAsync(await LoadAsync(db), "abc123", CancellationToken.None);

        var declared = await db.Services.Where(s => s.Origin == Service.Origins.Declared).ToListAsync();
        Assert.Equal(2, declared.Count);
        Assert.All(declared, s => Assert.Null(s.ConfirmedAt));
        Assert.Contains(result.Notes, n => n.Contains("'worker'") && n.EndsWith("Confirm it in Settings → Services to run it."));
        Assert.Contains(result.Notes, n => n.Contains("'nightly'") && n.EndsWith("Confirm it in Settings → Services to schedule it."));
    }

    [Fact]
    public async Task AConfirmedDeclaredService_StaysConfirmed_WhenItsCommandAndScheduleChange()
    {
        await SeedAsync(Server);
        _detection.Processes =
        [
            Worker("api", "worker", "node worker.js", "api/Procfile"),
            Job("api", "nightly", "node jobs/nightly.js", "render.yaml", "0 3 * * *")
        ];
        await using (var first = NewDb())
            await NewService(first).EnsureAsync(await LoadAsync(first), "abc123", CancellationToken.None);
        var confirmedAt = new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
        await using (var confirm = NewDb())
        {
            foreach (var service in await confirm.Services.Where(s => s.Origin == Service.Origins.Declared).ToListAsync())
                service.ConfirmedAt = confirmedAt;
            await confirm.SaveChangesAsync();
        }

        _detection.Processes =
        [
            Worker("api", "worker", "node worker.js --queue=high", "api/Procfile"),
            Job("api", "nightly", "node jobs/nightly.js", "render.yaml", "0 4 * * *")
        ];
        await using var db = NewDb();
        var result = await NewService(db).EnsureAsync(await LoadAsync(db), "def456", CancellationToken.None);

        var declared = await db.Services.Where(s => s.Origin == Service.Origins.Declared).ToListAsync();
        Assert.All(declared, s => Assert.Equal(confirmedAt, s.ConfirmedAt));
        Assert.Equal("node worker.js --queue=high", declared.Single(s => s.ProcessName == "worker").StartCommand);
        Assert.Equal("0 4 * * *", declared.Single(s => s.ProcessName == "nightly").CronSchedule);
        Assert.Contains(result.Notes, n => n.Contains("will run as worker 'worker'"));
        Assert.Contains(result.Notes, n => n.Contains("is scheduled as 'nightly'"));
        Assert.DoesNotContain(result.Notes, n => n.Contains("Confirm it in Settings"));
    }

    /// <summary>
    /// Plan item 3.26: a process the user confirmed in the wizard is stored by <c>from-plan</c> with no
    /// command or schedule — the client is never trusted for either. The first sync must match it by
    /// unit and process name (a root unit stored as null), fill both from the repository, keep the
    /// confirmation, and not record a second, unconfirmed copy beside it.
    /// </summary>
    [Fact]
    public async Task AProcessConfirmedAtCreation_IsMatchedAtTheFirstSync_FilledFromTheRepository_AndStaysConfirmed()
    {
        await SeedAsync(Server);
        var confirmedAt = new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
        await using (var seed = NewDb())
        {
            seed.Services.AddRange(
                new Service
                {
                    Id = Guid.NewGuid(), ProjectId = _projectId, Name = "worker", Kind = ServiceKindValues.Worker,
                    Origin = Service.Origins.Declared, ProcessName = "worker", UnitPath = "api",
                    ConfirmedAt = confirmedAt, CreatedAt = confirmedAt, UpdatedAt = confirmedAt
                },
                new Service
                {
                    Id = Guid.NewGuid(), ProjectId = _projectId, Name = "nightly", Kind = ServiceKindValues.Cron,
                    Origin = Service.Origins.Declared, ProcessName = "nightly", UnitPath = null,
                    ConfirmedAt = confirmedAt, CreatedAt = confirmedAt, UpdatedAt = confirmedAt
                });
            await seed.SaveChangesAsync();
        }

        _detection.Processes =
        [
            Worker("api", "worker", "node worker.js", "api/Procfile"),
            Job("", "nightly", "node jobs/nightly.js", "render.yaml", "0 3 * * *")
        ];
        await using var db = NewDb();
        var result = await NewService(db).EnsureAsync(await LoadAsync(db), "abc123", CancellationToken.None);

        var declared = await db.Services.Where(s => s.Origin == Service.Origins.Declared).ToListAsync();
        Assert.Equal(2, declared.Count);
        Assert.All(declared, s => Assert.Equal(confirmedAt, s.ConfirmedAt));
        Assert.Equal("node worker.js", declared.Single(s => s.ProcessName == "worker").StartCommand);
        var nightly = declared.Single(s => s.ProcessName == "nightly");
        Assert.Equal("node jobs/nightly.js", nightly.StartCommand);
        Assert.Equal("0 3 * * *", nightly.CronSchedule);
        Assert.DoesNotContain("worker", result.CreatedServices);
        Assert.DoesNotContain("nightly", result.CreatedServices);
        Assert.DoesNotContain(result.Notes, n => n.Contains("Confirm it in Settings"));
    }

    /// <summary>
    /// A service made from a deploy target is the app the user already chose to deploy, so it is
    /// confirmed — including one stored before confirmation existed, on its project's next sync, since
    /// the migration carries no backfill (the fix has to reach the resources that already exist).
    /// </summary>
    [Fact]
    public async Task TargetServices_AreConfirmed_IncludingOnesStoredBeforeConfirmationExisted()
    {
        await SeedAsync(StaticWebsite, Server);
        await using (var first = NewDb())
            await NewService(first).EnsureAsync(await LoadAsync(first), "abc123", CancellationToken.None);
        await using (var check = NewDb())
            Assert.All(await check.Services.ToListAsync(), s => Assert.NotNull(s.ConfirmedAt));

        await using (var legacy = NewDb())
        {
            foreach (var service in await legacy.Services.ToListAsync())
                service.ConfirmedAt = null;
            await legacy.SaveChangesAsync();
        }

        await using var db = NewDb();
        await NewService(db).EnsureAsync(await LoadAsync(db), "abc123", CancellationToken.None);

        Assert.All(await db.Services.ToListAsync(), s => Assert.NotNull(s.ConfirmedAt));
    }

    [Fact]
    public async Task AUserSetKind_WinsOverDetection_AndSurvivesAResync()
    {
        await SeedAsync(Server);
        await using (var first = NewDb())
            await NewService(first).EnsureAsync(await LoadAsync(first), "abc123", CancellationToken.None);
        await using (var choose = NewDb())
        {
            var api = await choose.Services.SingleAsync();
            api.UserKind = ServiceKindValues.Private;
            await choose.SaveChangesAsync();
        }

        await using (var second = NewDb())
            await NewService(second).EnsureAsync(await LoadAsync(second), "abc123", CancellationToken.None);
        await using var db = NewDb();
        await NewService(db).EnsureAsync(await LoadAsync(db), "abc123", CancellationToken.None);

        var service = await db.Services.SingleAsync();
        Assert.Equal(ServiceKindValues.Private, service.UserKind);
        Assert.Equal(ServiceKindValues.Private, service.Kind);
    }

    [Fact]
    public async Task ARenderCronWithASchedule_BecomesACronService()
    {
        await SeedAsync(Server);
        _detection.Processes = [Job("api", "nightly", "node jobs/nightly.js", "render.yaml", "0 3 * * *")];

        await using var db = NewDb();
        await NewService(db).EnsureAsync(await LoadAsync(db), "abc123", CancellationToken.None);

        var cron = await db.Services.SingleAsync(s => s.ProjectId == _projectId && s.Origin == Service.Origins.Declared);
        Assert.Equal(ServiceKindValues.Cron, cron.Kind);
        Assert.Equal("nightly", cron.Name);
        Assert.Equal("0 3 * * *", cron.CronSchedule);
        Assert.Equal("node jobs/nightly.js", cron.StartCommand);
    }

    [Fact]
    public async Task AJobWithNoSchedule_CreatesNothing_AndSaysWhichFileDeclaredIt()
    {
        await SeedAsync(Server);
        _detection.Processes = [Job("api", "cleanup", "node cleanup.js", "render.yaml", schedule: null)];

        await using var db = NewDb();
        var result = await NewService(db).EnsureAsync(await LoadAsync(db), "abc123", CancellationToken.None);

        Assert.Empty(await db.Services.Where(s => s.Origin == Service.Origins.Declared).ToListAsync());
        Assert.Contains(result.Notes, n => n.Contains("render.yaml") && n.Contains("cleanup"));
    }

    [Fact]
    public async Task AnInferredProcess_IsNotAdopted()
    {
        await SeedAsync(Server);
        _detection.Processes =
        [
            new DeclaredProcess("api", "migrate", UnitRole.Worker, "go run ./cmd/migrate",
                [new Evidence("api/cmd/migrate/main.go", "package main", "go", EvidenceTiers.ConfigFileOnly)],
                DetectedValue<string>.NotApplicable("a worker runs continuously"))
        ];

        await using var db = NewDb();
        var result = await NewService(db).EnsureAsync(await LoadAsync(db), "abc123", CancellationToken.None);

        Assert.Empty(await db.Services.Where(s => s.Origin == Service.Origins.Declared).ToListAsync());
        Assert.DoesNotContain("migrate", result.CreatedServices);
    }

    [Fact]
    public async Task AnUnreadableRepository_SaysItCouldNotLook_AndStillBuildsTheTargetServices()
    {
        await SeedAsync(StaticWebsite, Server);
        _detection.FailureReason = "GitHub answered 404 for this repository.";

        await using var db = NewDb();
        var result = await NewService(db).EnsureAsync(await LoadAsync(db), "abc123", CancellationToken.None);

        Assert.Contains(result.Notes, n =>
            n.Contains("could not read the repository, so declared workers and cron jobs were not checked"));
        Assert.Equal(2, await db.Services.CountAsync(s => s.ProjectId == _projectId));
        Assert.All(await db.DeployTargets.ToListAsync(), t => Assert.NotNull(t.ServiceId));
    }

    [Fact]
    public async Task DetectionThrowing_IsAdvisory_AndReportedAsCouldNotLook()
    {
        await SeedAsync(Server);
        _detection.Throw = true;

        await using var db = NewDb();
        var result = await NewService(db).EnsureAsync(await LoadAsync(db), "abc123", CancellationToken.None);

        Assert.Contains(result.Notes, n => n.Contains("could not read the repository"));
        Assert.Single(await db.Services.Where(s => s.ProjectId == _projectId).ToListAsync());
    }

    [Fact]
    public async Task ARepositoryThatDeclaresNothing_SaysNothingAboutCouldNotLook()
    {
        await SeedAsync(Server);
        _detection.Processes = [];

        await using var db = NewDb();
        var result = await NewService(db).EnsureAsync(await LoadAsync(db), "abc123", CancellationToken.None);

        Assert.DoesNotContain(result.Notes, n => n.Contains("could not"));
    }

    [Fact]
    public async Task ADeclarationRemoved_KeepsTheService_AndSaysItIsNoLongerDeclared()
    {
        await SeedAsync(Server);
        _detection.Processes = [Worker("api", "worker", "node worker.js", "api/Procfile")];
        await using (var first = NewDb())
            await NewService(first).EnsureAsync(await LoadAsync(first), "abc123", CancellationToken.None);

        _detection.Processes = [];
        await using var db = NewDb();
        var result = await NewService(db).EnsureAsync(await LoadAsync(db), "def456", CancellationToken.None);

        Assert.Single(await db.Services.Where(s => s.Origin == Service.Origins.Declared).ToListAsync());
        Assert.Contains(result.Notes, n => n.Contains("'worker'") && n.Contains("no longer declared"));
        Assert.True(result.DeclarationsRead);
        Assert.Equal(["worker"], result.NoLongerDeclared);
    }

    [Fact]
    public async Task APartlyUnreadableRepository_DoesNotCallAMissingDeclarationRemoved()
    {
        await SeedAsync(Server);
        _detection.Processes = [Worker("api", "worker", "node worker.js", "api/Procfile")];
        await using (var first = NewDb())
            await NewService(first).EnsureAsync(await LoadAsync(first), "abc123", CancellationToken.None);

        _detection.Processes = [];
        _detection.Inconclusive = true;
        await using var db = NewDb();
        var result = await NewService(db).EnsureAsync(await LoadAsync(db), "def456", CancellationToken.None);

        Assert.DoesNotContain(result.Notes, n => n.Contains("no longer declared"));
        Assert.Contains(result.Notes, n => n.Contains("could not read all of the repository"));
        // Plan item 3.23: the reconcile reads this to tell "nothing removed" from "could not look".
        Assert.False(result.DeclarationsRead);
    }

    [Fact]
    public async Task ALostUniqueIndexRace_IsRetriedOnce_AndLeavesOneEnvironment()
    {
        await SeedAsync(StaticWebsite, Server);
        var failOnce = new FailFirstSave();

        await using var db = NewDb(failOnce);
        var result = await NewService(db).EnsureAsync(await LoadAsync(db), "abc123", CancellationToken.None);

        Assert.True(failOnce.Failed);
        await using var check = NewDb();
        Assert.Single(await check.Environments.ToListAsync());
        Assert.Equal(2, await check.Services.CountAsync());
        Assert.All(await check.DeployTargets.ToListAsync(), t => Assert.NotNull(t.EnvironmentId));
        Assert.Equal(2, result.CreatedServices.Count);
    }

    // Plan item 3.30: a datastore's name is chosen once, when its row is inserted. Before, the writer
    // named database targets by engine and age on every deploy, so deleting the older Postgres renamed
    // the other one and every ${{postgres-2.*}} reference moved with it.
    [Fact]
    public async Task TwoPostgresTargets_GetPostgresAndPostgres2_ByAge()
    {
        await SeedAsync(Server, Postgres, Postgres);

        await using var db = NewDb();
        await NewService(db).EnsureAsync(await LoadAsync(db), "abc123", CancellationToken.None);

        var databases = await db.DeployTargets.Where(t => t.ConfigJson == Postgres).OrderBy(t => t.CreatedAt).ToListAsync();
        var rows = await db.Datastores.Where(d => d.ProjectId == _projectId).ToListAsync();
        Assert.Equal(2, rows.Count);
        var first = Assert.Single(rows, r => r.DeployTargetId == databases[0].Id);
        var second = Assert.Single(rows, r => r.DeployTargetId == databases[1].Id);
        Assert.Equal(("postgres", DatastoreEngineValues.Postgres, DatastoreOriginValues.Target), (first.Name, first.Engine, first.Origin));
        Assert.Equal(("postgres-2", DatastoreEngineValues.Postgres, DatastoreOriginValues.Target), (second.Name, second.Engine, second.Origin));
        Assert.All(rows, r => Assert.Equal(databases[0].EnvironmentId, r.EnvironmentId));
        Assert.All(rows, r => Assert.Null(r.DeclaredIn));
    }

    [Fact]
    public async Task DeletingTheOlderPostgres_KeepsTheOtherNamedPostgres2()
    {
        await SeedAsync(Server, Postgres, Postgres);
        await using (var first = NewDb())
            await NewService(first).EnsureAsync(await LoadAsync(first), "abc123", CancellationToken.None);

        Guid survivor;
        await using (var delete = NewDb())
        {
            var databases = await delete.DeployTargets.Where(t => t.ConfigJson == Postgres).OrderBy(t => t.CreatedAt).ToListAsync();
            survivor = databases[1].Id;
            delete.DeployTargets.Remove(databases[0]);
            await delete.SaveChangesAsync();
        }

        await using var db = NewDb();
        await NewService(db).EnsureAsync(await LoadAsync(db), "abc123", CancellationToken.None);

        Assert.Equal("postgres-2", (await db.Datastores.SingleAsync(d => d.DeployTargetId == survivor)).Name);
    }

    /// <summary>
    /// A deleted target's row keeps its name on purpose (references must not move), so a Postgres created
    /// afterwards is named past it. Bindings are made by engine, not name, so nothing breaks; pinned so the
    /// choice is not made by accident.
    /// </summary>
    [Fact]
    public async Task ARecreatedPostgres_IsNamedPastTheDeletedOnesRetainedName()
    {
        await SeedAsync(Server, Postgres);
        await using (var first = NewDb())
            await NewService(first).EnsureAsync(await LoadAsync(first), "abc123", CancellationToken.None);

        await using (var delete = NewDb())
        {
            delete.DeployTargets.Remove(await delete.DeployTargets.SingleAsync(t => t.ConfigJson == Postgres));
            await delete.SaveChangesAsync();
        }

        await using var db = NewDb();
        db.DeployTargets.Add(new DeployTarget
        {
            Id = Guid.NewGuid(),
            ProjectId = _projectId,
            ProviderName = "coolify",
            CredentialId = Guid.NewGuid(),
            ProviderProjectId = $"app-{Guid.NewGuid():N}",
            ConfigJson = Postgres,
            CreatedAt = DateTimeOffset.UtcNow.AddMinutes(1)
        });
        await db.SaveChangesAsync();
        await NewService(db).EnsureAsync(await LoadAsync(db), "abc123", CancellationToken.None);

        var newTarget = await db.DeployTargets.OrderByDescending(t => t.CreatedAt).FirstAsync();
        Assert.Equal("postgres-2", (await db.Datastores.SingleAsync(d => d.DeployTargetId == newTarget.Id)).Name);
        Assert.Contains(await db.Datastores.ToListAsync(), d => d.Name == "postgres");
    }

    [Fact]
    public async Task AComposePostgres16Declaration_IsRecordedAsADeclaredDatastore_WithItsVersion()
    {
        await SeedAsync(Server);
        _detection.Datastores = [Declared("db", DeclaredDatastoreEngines.Postgres, "16", "docker-compose.yml")];

        await using var db = NewDb();
        await NewService(db).EnsureAsync(await LoadAsync(db), "abc123", CancellationToken.None);

        var row = await db.Datastores.SingleAsync(d => d.ProjectId == _projectId);
        Assert.Equal(
            ("db", DatastoreEngineValues.Postgres, "16", DatastoreOriginValues.Declared, "docker-compose.yml"),
            (row.Name, row.Engine, row.Version, row.Origin, row.DeclaredIn));
        Assert.Null(row.DeployTargetId);
    }

    [Fact]
    public async Task ADeclarationWhoseNameIsTaken_IsMadeUnique_AndMatchedAgainOnTheNextSync()
    {
        await SeedAsync(Server, Postgres);
        _detection.Datastores = [Declared("postgres", DeclaredDatastoreEngines.Postgres, "16", "compose.yaml")];
        await using (var first = NewDb())
            await NewService(first).EnsureAsync(await LoadAsync(first), "abc123", CancellationToken.None);

        await using (var second = NewDb())
            await NewService(second).EnsureAsync(await LoadAsync(second), "abc123", CancellationToken.None);

        await using var db = NewDb();
        var rows = await db.Datastores.OrderBy(d => d.Name).ToListAsync();
        Assert.Equal(["postgres", "postgres-2"], rows.Select(r => r.Name));
        Assert.Equal(DatastoreOriginValues.Target, rows[0].Origin);
        Assert.Equal(DatastoreOriginValues.Declared, rows[1].Origin);
    }

    [Fact]
    public async Task ASecondSync_WithDatastoresUnchanged_WritesNothing()
    {
        await SeedAsync(Server, Postgres, Postgres);
        _detection.Datastores =
        [
            Declared("db", DeclaredDatastoreEngines.Postgres, "16", "docker-compose.yml"),
            Declared("cache", DeclaredDatastoreEngines.Redis, null, "docker-compose.yml")
        ];
        await using (var first = NewDb())
            await NewService(first).EnsureAsync(await LoadAsync(first), "abc123", CancellationToken.None);

        var saves = new SaveCounter();
        await using (var counted = NewDb(saves))
            await NewService(counted).EnsureAsync(await LoadAsync(counted), "abc123", CancellationToken.None);

        Assert.Equal(0, saves.ChangedRows);
        await using var db = NewDb();
        Assert.Equal(["cache", "db", "postgres", "postgres-2"], (await db.Datastores.ToListAsync()).Select(d => d.Name).Order());
    }

    [Fact]
    public async Task ADatastoreDeclarationRemoved_KeepsTheRow_AndSaysSo_OnlyAfterAFullRead()
    {
        await SeedAsync(Server);
        _detection.Datastores = [Declared("db", DeclaredDatastoreEngines.Postgres, "16", "docker-compose.yml")];
        await using (var first = NewDb())
            await NewService(first).EnsureAsync(await LoadAsync(first), "abc123", CancellationToken.None);

        _detection.Datastores = [];
        _detection.Inconclusive = true;
        AppModelSyncResult partial;
        await using (var second = NewDb())
            partial = await NewService(second).EnsureAsync(await LoadAsync(second), "abc123", CancellationToken.None);

        _detection.Inconclusive = false;
        await using var db = NewDb();
        var full = await NewService(db).EnsureAsync(await LoadAsync(db), "abc123", CancellationToken.None);

        Assert.DoesNotContain(partial.Notes, n => n.Contains("database 'db'"));
        Assert.Contains(full.Notes, n => n.Contains("database 'db'") && n.Contains("no longer declared") && n.Contains("docker-compose.yml"));
        Assert.Single(await db.Datastores.ToListAsync());
    }

    [Fact]
    public async Task ALostUniqueIndexRace_LeavesOneDatastorePerDatabaseTarget()
    {
        await SeedAsync(Server, Postgres);
        var failOnce = new FailFirstSave();

        await using var db = NewDb(failOnce);
        await NewService(db).EnsureAsync(await LoadAsync(db), "abc123", CancellationToken.None);

        Assert.True(failOnce.Failed);
        await using var check = NewDb();
        Assert.Equal("postgres", (await check.Datastores.SingleAsync()).Name);
    }

    [Theory]
    [InlineData("next", null, true)]
    [InlineData("nextjs", null, true)]
    [InlineData("Nuxt", null, true)]
    [InlineData("sveltekit", null, true)]
    [InlineData("remix", null, true)]
    [InlineData("astro", null, false)]
    [InlineData("astro", "node ./dist/server/entry.mjs", true)]
    [InlineData("angular", null, false)]
    [InlineData("vite", null, false)]
    [InlineData("react", "npm start", false)]
    [InlineData(null, null, false)]
    public void RendersOnServer_IsTrueOnlyForFrameworksThatRenderOnAServer(string? framework, string? startCommand, bool expected)
    {
        Assert.Equal(expected, DeployAI.Core.Deployments.SsrFrontendFrameworks.RendersOnServer(framework, startCommand));
    }

    [Fact]
    public async Task AStoredWebSpaService_IsCorrectedToStatic_OnTheNextSync()
    {
        await SeedAsync("""{"role":"website","outputDirectory":"dist","framework":"angular","detectionUnitPath":"client"}""");
        await using (var first = NewDb())
            await NewService(first).EnsureAsync(await LoadAsync(first), "abc123", CancellationToken.None);
        await using (var before = NewDb())
        {
            // What every project made before plan item 3.43 holds: the kind was set once, at creation.
            var web = await before.Services.SingleAsync();
            web.Kind = ServiceKindValues.Web;
            await before.SaveChangesAsync();
        }

        await using (var second = NewDb())
            await NewService(second).EnsureAsync(await LoadAsync(second), "abc123", CancellationToken.None);

        await using var db = NewDb();
        Assert.Equal(ServiceKindValues.Static, (await db.Services.SingleAsync()).Kind);
    }

    [Fact]
    public async Task AUserChosenKind_OnASpa_IsNotCorrected()
    {
        await SeedAsync("""{"role":"website","outputDirectory":"dist","framework":"angular","detectionUnitPath":"client"}""");
        await using (var first = NewDb())
            await NewService(first).EnsureAsync(await LoadAsync(first), "abc123", CancellationToken.None);
        await using (var choose = NewDb())
        {
            var web = await choose.Services.SingleAsync();
            web.Kind = ServiceKindValues.Web;
            web.UserKind = ServiceKindValues.Web;
            await choose.SaveChangesAsync();
        }

        await using (var second = NewDb())
            await NewService(second).EnsureAsync(await LoadAsync(second), "abc123", CancellationToken.None);

        await using var db = NewDb();
        Assert.Equal(ServiceKindValues.Web, (await db.Services.SingleAsync()).Kind);
    }

    [Fact]
    public async Task ADeclaredVolume_BecomesAConfirmedRow_BoundToTheServerService_AndTheNoteCarriesTheWarning()
    {
        await SeedAsync(StaticWebsite, Server);
        _detection.Processes = [Worker("api", "worker", "node worker.js", "api/Procfile")];
        _detection.Volumes = [Vol("api", "api", "data", "/app/data", "docker-compose.yml")];

        await using var db = NewDb();
        var result = await NewService(db).EnsureAsync(await LoadAsync(db), "abc123", CancellationToken.None);

        var api = await db.Services.SingleAsync(s => s.Name == "api");
        var row = await db.Volumes.SingleAsync(v => v.ProjectId == _projectId);
        Assert.Equal(
            ((Guid?)api.Id, "data", "/app/data", VolumeOriginValues.Declared, "docker-compose.yml"),
            (row.ServiceId, row.Name, row.MountPath, row.Origin, row.DeclaredIn));
        // D-A: a declared volume is created, not held for confirmation.
        Assert.NotNull(row.ConfirmedAt);
        Assert.Null(row.RemovedAt);
        Assert.Null(row.ProviderStorageId);
        Assert.Contains(
            "Your docker-compose.yml declares a volume 'data' at /app/data for api. DeployAt creates it on this deploy.",
            result.Notes);
        Assert.Single(result.Notes, n => n == VolumeWarnings.ZeroDowntime);
        Assert.DoesNotContain(result.Notes, n => n.Contains("once you confirm it", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ADeclaredRowLeftUnconfirmedByAnOlderBuild_IsConfirmedOnTheNextSync()
    {
        await SeedAsync(Server);
        _detection.Volumes = [Vol("api", "api", "data", "/app/data", "docker-compose.yml")];
        await using (var first = NewDb())
            await NewService(first).EnsureAsync(await LoadAsync(first), "abc123", CancellationToken.None);
        await using (var older = NewDb())
        {
            // What a sync before D-A left behind: the row recorded and waiting for a confirmation.
            (await older.Volumes.SingleAsync()).ConfirmedAt = null;
            await older.SaveChangesAsync();
        }

        AppModelSyncResult result;
        await using (var second = NewDb())
            result = await NewService(second).EnsureAsync(await LoadAsync(second), "abc123", CancellationToken.None);

        await using var db = NewDb();
        var row = await db.Volumes.SingleAsync();
        Assert.NotNull(row.ConfirmedAt);
        Assert.Null(row.RemovedAt);
        Assert.Contains(result.Notes, n => n == VolumeWarnings.ZeroDowntime);
    }

    [Fact]
    public async Task ADeclaredRowTheUserDeletedBeforeItWasCreated_IsRecordedAgain_WhileTheRepositoryStillDeclaresIt()
    {
        // Deliberate (D-A, plan 4.12): the repository's declaration is the go-ahead, and a row never created
        // has no data to protect, so Settings deletes it outright and keeps no tombstone. The way to stop it is
        // to remove the declaration from the repository; the sync's note names the file that declares it.
        await SeedAsync(Server);
        _detection.Volumes = [Vol("api", "api", "data", "/app/data", "docker-compose.yml")];
        await using (var first = NewDb())
            await NewService(first).EnsureAsync(await LoadAsync(first), "abc123", CancellationToken.None);
        await using (var remove = NewDb())
        {
            remove.Volumes.Remove(await remove.Volumes.SingleAsync());
            await remove.SaveChangesAsync();
        }

        AppModelSyncResult result;
        await using (var second = NewDb())
            result = await NewService(second).EnsureAsync(await LoadAsync(second), "abc123", CancellationToken.None);

        await using var db = NewDb();
        var row = await db.Volumes.SingleAsync();
        Assert.NotNull(row.ConfirmedAt);
        Assert.Contains(result.Notes, n => n.Contains("docker-compose.yml", StringComparison.Ordinal) && n.Contains("creates it on this deploy", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ARemovedDeclaredRow_IsNotRevived_WhenItsDeclarationReturns()
    {
        await SeedAsync(Server);
        _detection.Volumes = [Vol("api", "api", "data", "/app/data", "docker-compose.yml")];
        await using (var first = NewDb())
            await NewService(first).EnsureAsync(await LoadAsync(first), "abc123", CancellationToken.None);
        var removedAt = DateTimeOffset.UtcNow.AddDays(-1);
        await using (var remove = NewDb())
        {
            var seeded = await remove.Volumes.SingleAsync();
            seeded.ConfirmedAt = null;
            seeded.RemovedAt = removedAt;
            await remove.SaveChangesAsync();
        }

        AppModelSyncResult result;
        await using (var second = NewDb())
            result = await NewService(second).EnsureAsync(await LoadAsync(second), "abc123", CancellationToken.None);

        await using var db = NewDb();
        var row = await db.Volumes.SingleAsync();
        Assert.Null(row.ConfirmedAt);
        Assert.Equal(removedAt, row.RemovedAt);
        Assert.DoesNotContain(result.Notes, n => n == VolumeWarnings.ZeroDowntime);
    }

    [Fact]
    public async Task AVolumeDeclaredInAWorkersOnlyUnit_IsBoundToTheWorker()
    {
        await SeedAsync(Server);
        _detection.Processes = [Worker("jobs", "worker", "node worker.js", "jobs/Procfile")];
        _detection.Volumes = [Vol("jobs", "jobs", "spool", "/var/spool", "docker-compose.yml")];

        await using var db = NewDb();
        await NewService(db).EnsureAsync(await LoadAsync(db), "abc123", CancellationToken.None);

        var worker = await db.Services.SingleAsync(s => s.Name == "worker");
        Assert.Equal(worker.Id, (await db.Volumes.SingleAsync()).ServiceId);
    }

    [Fact]
    public async Task ASecondSync_WithVolumesUnchanged_WritesNothing()
    {
        await SeedAsync(Server);
        _detection.Volumes = [Vol("api", "api", "data", "/app/data", "docker-compose.yml")];
        await using (var first = NewDb())
            await NewService(first).EnsureAsync(await LoadAsync(first), "abc123", CancellationToken.None);

        var saves = new SaveCounter();
        await using (var counted = NewDb(saves))
            await NewService(counted).EnsureAsync(await LoadAsync(counted), "abc123", CancellationToken.None);

        Assert.Equal(0, saves.ChangedRows);
        await using var db = NewDb();
        Assert.Single(await db.Volumes.ToListAsync());
    }

    [Fact]
    public async Task AVolumeDeclarationRemoved_MarksTheRowRemoved_KeepsItsConfirmation_AndSaysSo()
    {
        await SeedAsync(Server);
        _detection.Volumes = [Vol("api", "api", "data", "/app/data", "docker-compose.yml")];
        await using (var first = NewDb())
            await NewService(first).EnsureAsync(await LoadAsync(first), "abc123", CancellationToken.None);
        var confirmedAt = DateTimeOffset.UtcNow.AddDays(-1);
        await using (var confirm = NewDb())
        {
            (await confirm.Volumes.SingleAsync()).ConfirmedAt = confirmedAt;
            await confirm.SaveChangesAsync();
        }

        _detection.Volumes = [];
        AppModelSyncResult result;
        await using (var second = NewDb())
            result = await NewService(second).EnsureAsync(await LoadAsync(second), "abc123", CancellationToken.None);

        Assert.Contains(result.Notes, n => n.Contains("docker-compose.yml no longer declares the volume at /app/data for api", StringComparison.Ordinal));
        DateTimeOffset removedAt;
        await using (var check = NewDb())
        {
            var row = await check.Volumes.SingleAsync();
            Assert.NotNull(row.RemovedAt);
            Assert.Equal(confirmedAt, row.ConfirmedAt);
            removedAt = row.RemovedAt!.Value;
        }

        var saves = new SaveCounter();
        await using (var third = NewDb(saves))
            await NewService(third).EnsureAsync(await LoadAsync(third), "abc123", CancellationToken.None);
        Assert.Equal(0, saves.ChangedRows);
        await using var db = NewDb();
        Assert.Equal(removedAt, (await db.Volumes.SingleAsync()).RemovedAt);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnUnreadRepository_LeavesVolumeRowsAlone_AndSaysItCouldNotLook(bool inconclusive)
    {
        await SeedAsync(Server);
        _detection.Volumes = [Vol("api", "api", "data", "/app/data", "docker-compose.yml")];
        await using (var first = NewDb())
            await NewService(first).EnsureAsync(await LoadAsync(first), "abc123", CancellationToken.None);

        // Inconclusive: part of the repository could not be read. Null: a stored result from a pipeline
        // that never looked for volumes. Neither is "the volume is gone".
        if (inconclusive)
        {
            _detection.Volumes = [Vol("api", "api", "other", "/app/other", "docker-compose.yml")];
            _detection.Inconclusive = true;
        }
        else
        {
            _detection.Volumes = null;
        }

        AppModelSyncResult result;
        var saves = new SaveCounter();
        await using (var second = NewDb(saves))
            result = await NewService(second).EnsureAsync(await LoadAsync(second), "abc123", CancellationToken.None);

        Assert.Equal(0, saves.ChangedRows);
        Assert.Contains(result.Notes, n => n.Contains("could not", StringComparison.OrdinalIgnoreCase) && n.Contains("volumes", StringComparison.Ordinal));
        await using var db = NewDb();
        var row = await db.Volumes.SingleAsync();
        Assert.Equal("/app/data", row.MountPath);
        Assert.Null(row.RemovedAt);
    }

    [Fact]
    public async Task AVolumeForAWebsiteOrAnUndeployedPart_IsANote_NotARow()
    {
        await SeedAsync(StaticWebsite);
        _detection.Volumes =
        [
            Vol("client", "web", "cache", "/app/cache", "docker-compose.yml"),
            Vol("tools", "tools", "scratch", "/scratch", "docker-compose.yml")
        ];

        await using var db = NewDb();
        var result = await NewService(db).EnsureAsync(await LoadAsync(db), "abc123", CancellationToken.None);

        Assert.Empty(await db.Volumes.ToListAsync());
        Assert.Equal(2, result.Notes.Count(n => n.Contains("declares a volume for a part DeployAt does not deploy", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task AComposePlansVolumes_AreNotRecorded()
    {
        await SeedAsync(Server);
        _detection.PlanShape = DeployAI.Core.Deployments.DeploymentPlanKind.CoolifyCompose;
        _detection.Volumes = [Vol("api", "api", "data", "/app/data", "docker-compose.yml")];

        await using var db = NewDb();
        await NewService(db).EnsureAsync(await LoadAsync(db), "abc123", CancellationToken.None);

        Assert.Empty(await db.Volumes.ToListAsync());
    }

    [Fact]
    public async Task AUserVolume_AtTheDeclaredPath_IsNeverTouched()
    {
        await SeedAsync(Server);
        await using (var first = NewDb())
            await NewService(first).EnsureAsync(await LoadAsync(first), "abc123", CancellationToken.None);
        var stamp = DateTimeOffset.UtcNow.AddDays(-2);
        await using (var seed = NewDb())
        {
            var api = await seed.Services.SingleAsync();
            seed.Volumes.Add(new Volume
            {
                Id = Guid.NewGuid(), ProjectId = _projectId, ServiceId = api.Id, Name = "mine", MountPath = "/app/data",
                Origin = VolumeOriginValues.User, ConfirmedAt = stamp, CreatedAt = stamp, UpdatedAt = stamp
            });
            await seed.SaveChangesAsync();
        }

        _detection.Volumes = [Vol("api", "api", "data", "/app/data", "docker-compose.yml")];
        await using (var second = NewDb())
            await NewService(second).EnsureAsync(await LoadAsync(second), "abc123", CancellationToken.None);
        _detection.Volumes = [];
        await using (var third = NewDb())
            await NewService(third).EnsureAsync(await LoadAsync(third), "abc123", CancellationToken.None);

        await using var db = NewDb();
        var row = await db.Volumes.SingleAsync();
        Assert.Equal(("mine", VolumeOriginValues.User, (string?)null, stamp, (DateTimeOffset?)null),
            (row.Name, row.Origin, row.DeclaredIn, row.UpdatedAt, row.RemovedAt));
    }

    [Fact]
    public async Task ADeclaredMountPath_IsNormalisedLikeAUsersOwn_SoATrailingSlashIsTheSameRow()
    {
        await SeedAsync(Server);
        await using (var first = NewDb())
            await NewService(first).EnsureAsync(await LoadAsync(first), "abc123", CancellationToken.None);
        var stamp = DateTimeOffset.UtcNow.AddDays(-2);
        await using (var seed = NewDb())
        {
            var api = await seed.Services.SingleAsync();
            seed.Volumes.Add(new Volume
            {
                Id = Guid.NewGuid(), ProjectId = _projectId, ServiceId = api.Id, Name = "mine", MountPath = "/app/data",
                Origin = VolumeOriginValues.User, ConfirmedAt = stamp, CreatedAt = stamp, UpdatedAt = stamp
            });
            await seed.SaveChangesAsync();
        }

        _detection.Volumes = [Vol("api", "api", "data", "/app/data/", "docker-compose.yml")];
        await using (var second = NewDb())
            await NewService(second).EnsureAsync(await LoadAsync(second), "abc123", CancellationToken.None);

        await using var db = NewDb();
        var row = await db.Volumes.SingleAsync();
        Assert.Equal(("mine", VolumeOriginValues.User), (row.Name, row.Origin));
    }

    [Theory]
    [InlineData("/proc/data")]
    [InlineData("/sys")]
    [InlineData("relative/path")]
    [InlineData("/app/../etc")]
    [InlineData("/host:/app")]
    public async Task ADeclaredMountPathDeployAtWouldRefuse_IsANote_NotARow(string mountPath)
    {
        await SeedAsync(Server);
        _detection.Volumes = [Vol("api", "api", "data", mountPath, "docker-compose.yml")];

        await using var db = NewDb();
        var result = await NewService(db).EnsureAsync(await LoadAsync(db), "abc123", CancellationToken.None);

        Assert.Empty(await db.Volumes.ToListAsync());
        Assert.Contains(result.Notes, n => n.Contains("not a path DeployAt will mount", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AVolumeWhoseBuildContextDidNotResolve_IsNotAttachedToTheRootServer()
    {
        await SeedAsync("""{"role":"server","startCommand":"node server.js"}""");
        _detection.Volumes = [Vol(null, "api", "data", "/app/data", "docker-compose.yml")];

        await using var db = NewDb();
        var result = await NewService(db).EnsureAsync(await LoadAsync(db), "abc123", CancellationToken.None);

        Assert.Empty(await db.Volumes.ToListAsync());
        Assert.Contains(result.Notes, n => n.Contains("declares a volume for a part DeployAt does not deploy", StringComparison.Ordinal));
    }

    /// <summary>
    /// Plan item 5.1: production is a first-class environment mapped to the Coolify environment its
    /// targets run in. An old project gets it on its next deploy, exactly once — the second deploy finds
    /// it and writes nothing.
    /// </summary>
    [Fact]
    public async Task ALegacyCoolifyProject_GetsProductionMappedToItsCoolifyEnvironment_ExactlyOnce()
    {
        await SeedAsync(StaticWebsite, Server);
        await SetCoolifyEnvironmentAsync("env-1", "env-1");

        await using (var first = NewDb())
        {
            var result = await NewService(first).EnsureAsync(await LoadAsync(first), "abc123", CancellationToken.None);
            var created = Assert.Single(await first.Environments.Where(e => e.ProjectId == _projectId).ToListAsync());
            Assert.Equal(created.Id, result.EnvironmentId);
        }

        var saves = new SaveCounter();
        await using (var second = NewDb(saves))
            await NewService(second).EnsureAsync(await LoadAsync(second), "abc123", CancellationToken.None);
        Assert.Equal(0, saves.ChangedRows);

        await using var db = NewDb();
        var production = Assert.Single(await db.Environments.Where(e => e.ProjectId == _projectId).ToListAsync());
        Assert.Equal(("production", EnvironmentKindValues.Production), (production.Name, production.Kind));
        Assert.Equal("production", production.CoolifyEnvironmentName);
        Assert.Equal("env-1", production.CoolifyEnvironmentUuid);
        Assert.NotEqual(default, production.UpdatedAt);
        Assert.Null(production.RemovedAt);
        Assert.Null(production.PullRequestNumber);
        Assert.Null(production.ExpiresAt);
    }

    /// <summary>
    /// The migration's data step leaves production without a Coolify mapping when the project's targets
    /// had recorded none at the time. Once they have, the next deploy fills it on that same row rather
    /// than adding another.
    /// </summary>
    [Fact]
    public async Task AProductionWithoutItsCoolifyMapping_IsCompletedOnTheNextDeploy_NotDuplicated()
    {
        await SeedAsync(Server);
        await SetCoolifyEnvironmentAsync("env-9");
        var existingId = Guid.NewGuid();
        await using (var seed = NewDb())
        {
            seed.Environments.Add(new DeployEnvironment
            {
                Id = existingId, ProjectId = _projectId, Name = "production", Kind = EnvironmentKindValues.Production,
                State = "active", CreatedAt = DateTimeOffset.UtcNow.AddDays(-1), UpdatedAt = DateTimeOffset.UtcNow.AddDays(-1)
            });
            await seed.SaveChangesAsync();
        }

        await using (var sync = NewDb())
        {
            var result = await NewService(sync).EnsureAsync(await LoadAsync(sync), "abc123", CancellationToken.None);
            Assert.Equal(existingId, result.EnvironmentId);
        }

        await using var db = NewDb();
        var production = Assert.Single(await db.Environments.Where(e => e.ProjectId == _projectId).ToListAsync());
        Assert.Equal(existingId, production.Id);
        Assert.Equal(("production", "env-9"), (production.CoolifyEnvironmentName, production.CoolifyEnvironmentUuid));
        Assert.True(production.UpdatedAt > production.CreatedAt);
    }

    /// <summary>
    /// Two targets placed in different Coolify environments give no single answer; recording either
    /// would be a guess. The name DeployAt reconciles into is still known.
    /// </summary>
    [Fact]
    public async Task TargetsInDifferentCoolifyEnvironments_LeaveTheUuidUnrecorded()
    {
        await SeedAsync(StaticWebsite, Server);
        await SetCoolifyEnvironmentAsync("env-1", "env-2");

        await using (var sync = NewDb())
            await NewService(sync).EnsureAsync(await LoadAsync(sync), "abc123", CancellationToken.None);

        await using var db = NewDb();
        var production = Assert.Single(await db.Environments.Where(e => e.ProjectId == _projectId).ToListAsync());
        Assert.Equal("production", production.CoolifyEnvironmentName);
        Assert.Null(production.CoolifyEnvironmentUuid);
    }

    /// <summary>Sets the seeded targets' recorded Coolify environment, in creation order.</summary>
    private async Task SetCoolifyEnvironmentAsync(params string?[] uuids)
    {
        await using var db = NewDb();
        var targets = await db.DeployTargets.Where(t => t.ProjectId == _projectId).OrderBy(t => t.CreatedAt).ToListAsync();
        for (var i = 0; i < uuids.Length && i < targets.Count; i++)
            targets[i].CoolifyEnvironmentUuid = uuids[i];
        await db.SaveChangesAsync();
    }

    private static DeclaredVolume Vol(string? unit, string serviceName, string name, string mountPath, string file) =>
        new(unit, serviceName, name, mountPath, file,
            [new Evidence(file, $"{name}:{mountPath}", "compose", EvidenceTiers.ExplicitConfig)]);

    private static DeclaredDatastore Declared(string name, string engine, string? version, string file) =>
        new(name, engine, version, file, [new Evidence(file, $"{name}: image", "compose", EvidenceTiers.ExplicitConfig)]);

    [Theory]
    [InlineData("web", "apps/Admin Panel", new[] { "web" }, "admin-panel")]
    [InlineData("web", "apps/admin", new[] { "web", "admin" }, "web-2")]
    [InlineData("web", null, new[] { "web" }, "web-2")]
    [InlineData("web", "", new[] { "web", "web-2" }, "web-3")]
    [InlineData("api", "api", new[] { "api" }, "api-2")]
    [InlineData("api", "server", new string[0], "api")]
    public void Suggest_TriesTheBaseThenTheUnitSegmentThenANumber(string baseName, string? unitPath, string[] taken, string expected)
    {
        Assert.Equal(expected, ServiceNaming.Suggest(baseName, unitPath, new HashSet<string>(taken)));
    }

    private static DeclaredProcess Worker(string unit, string name, string command, string file) =>
        new(unit, name, UnitRole.Worker, command,
            [new Evidence(file, $"{name}: {command}", "procfile", EvidenceTiers.ExplicitConfig)],
            DetectedValue<string>.NotApplicable("a worker runs continuously"));

    private static DeclaredProcess Job(string unit, string name, string command, string file, string? schedule)
    {
        var evidence = new Evidence(file, $"cron service {name}", "render", EvidenceTiers.ExplicitConfig);
        return new(unit, name, UnitRole.Job, command, [evidence],
            schedule is null
                ? DetectedValue<string>.Inconclusive($"{file} declares {name} with no schedule", evidence)
                : DetectedValue<string>.Detected(schedule, 0.95, evidence));
    }

    private AppModelService NewService(DeployAIDbContext db) =>
        new(db, _detection, NullLogger<AppModelService>.Instance);

    private DeployAIDbContext NewDb(params IInterceptor[] interceptors)
    {
        var builder = new DbContextOptionsBuilder<DeployAIDbContext>().UseInMemoryDatabase(_dbName);
        if (interceptors.Length > 0)
            builder.AddInterceptors(interceptors);
        return new DeployAIDbContext(builder.Options);
    }

    private async Task<Project> LoadAsync(DeployAIDbContext db) =>
        await db.Projects.Include(p => p.DeployTargets).SingleAsync(p => p.Id == _projectId);

    private async Task SeedAsync(params string[] configs)
    {
        await using var db = NewDb();
        var project = new Project
        {
            Id = _projectId,
            UserId = Guid.NewGuid(),
            Name = "Legacy app",
            GitHubRepoFullName = "acme/legacy",
            DefaultBranch = "main",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        var created = DateTimeOffset.UtcNow;
        foreach (var config in configs)
        {
            created = created.AddSeconds(1);
            project.DeployTargets.Add(new DeployTarget
            {
                Id = Guid.NewGuid(),
                ProjectId = _projectId,
                ProviderName = "coolify",
                CredentialId = Guid.NewGuid(),
                ProviderProjectId = $"app-{Guid.NewGuid():N}",
                ConfigJson = config,
                CreatedAt = created
            });
        }

        db.Projects.Add(project);
        await db.SaveChangesAsync();
    }

    private sealed class FakeDetection : IDetectionService
    {
        public IReadOnlyList<DeclaredProcess>? Processes { get; set; } = [];
        public IReadOnlyList<DeclaredDatastore>? Datastores { get; set; } = [];
        public IReadOnlyList<DeclaredVolume>? Volumes { get; set; } = [];
        public DeployAI.Core.Deployments.DeploymentPlanKind? PlanShape { get; set; }
        public string? FailureReason { get; set; }
        public bool Throw { get; set; }
        public bool Inconclusive { get; set; }

        public Task<ProjectDetection> DetectAsync(Project project, string gitRef, CancellationToken ct)
        {
            if (Throw)
                throw new InvalidOperationException("detection blew up");
            if (FailureReason is not null)
                return Task.FromResult(new ProjectDetection(null, null, FailureReason));

            var result = new DetectionResult(
                gitRef, 14, [], [], [], [], [], Inconclusive,
                Inconclusive ? ["a directory listing failed"] : [], PlanShape: PlanShape, Processes: Processes,
                Datastores: Datastores, Volumes: Volumes);
            return Task.FromResult(new ProjectDetection(null, result, null, result));
        }

        public Task<TargetDetection> DetectForTargetAsync(Project project, DeployTarget target, string gitRef, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<ProjectDetection> DetectRepositoryAsync(string githubToken, string owner, string repo, string gitRef, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    /// <summary>Counts the rows each save wrote, so "writes nothing" is asserted rather than assumed.</summary>
    private sealed class SaveCounter : SaveChangesInterceptor
    {
        public int ChangedRows { get; private set; }

        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            ChangedRows += result;
            return ValueTask.FromResult(result);
        }
    }

    /// <summary>
    /// Stands in for a second trigger that inserted the same rows first: InMemory enforces no unique
    /// index, so the refusal Postgres would give is raised here instead, once.
    /// </summary>
    private sealed class FailFirstSave : SaveChangesInterceptor
    {
        public bool Failed { get; private set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!Failed)
            {
                Failed = true;
                throw new DbUpdateException("duplicate key value violates unique constraint \"IX_environments_ProjectId_Name\"");
            }

            return ValueTask.FromResult(result);
        }
    }
}
