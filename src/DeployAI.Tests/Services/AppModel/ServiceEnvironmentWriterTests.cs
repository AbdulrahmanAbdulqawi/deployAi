using DeployAI.Api.Services;
using DeployAI.Api.Services.AppModel;
using DeployAI.Api.Services.Detection;
using DeployAI.Core.AppSpec;
using DeployAI.Core.Deployments;
using DeployAI.Core.Deployments.Graph;
using DeployAI.Core.Providers;
using DeployAI.Core.Security;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.GitHub;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace DeployAI.Tests.Services.AppModel;

/// <summary>
/// Plan item 3.9: every Coolify deploy writes the settings a service's references resolve to, in one
/// batched call for that service, instead of the guessed lists it used to write. The guessed server list
/// put <c>App__BaseUrl</c>, <c>App__FrontendUrl</c> and two CORS names onto every .NET server whatever it
/// read, and was still wrong for an API whose policy read a fifth name: its login failed on CORS while the
/// API logged nothing.
/// </summary>
public class ServiceEnvironmentWriterTests
{
    private const string Sha = "abc123";
    private const string WebApp = "app-web";
    private const string ApiApp = "app-api";
    private const string WorkerApp = "app-worker";
    private const string PostgresUuid = "db-pg";
    private const string InternalUrl = "postgres://postgres:secret@db-pg:5432/app";

    private static readonly string[] LegacyGuessedKeys =
        ["App__BaseUrl", "App__FrontendUrl", "Cors__AllowedOrigins__0", "DATABASE_URL", "ConnectionStrings__DefaultConnection", "POSTGRES_URL"];

    [Fact]
    public async Task ASplitOriginServerGetsOneBatchHoldingOnlyItsDetectedCorsKeyAndAKeywordConnectionString()
    {
        await using var fixture = await Fixture.CreateAsync();

        var result = await fixture.WriteAsync(fixture.ApiTarget);

        Assert.True(result.Wrote);
        var batch = Assert.Single(fixture.Management.Batches);
        Assert.Equal(ApiApp, batch.App);
        var keys = batch.Requests.Select(r => r.Key).Where(k => !SystemVariables.All.Contains(k)).OrderBy(k => k, StringComparer.Ordinal);
        Assert.Equal(["ConnectionStrings__Default", "Cors__Origins__0"], keys);
        Assert.Equal("https://web.example.com", batch.Requests.Single(r => r.Key == "Cors__Origins__0").Value);
        Assert.Equal(
            "Host=db-pg;Port=5432;Database=app;Username=postgres;Password=secret",
            batch.Requests.Single(r => r.Key == "ConnectionStrings__Default").Value);
        Assert.DoesNotContain(batch.Requests, r => LegacyGuessedKeys.Contains(r.Key));
        Assert.All(batch.Requests, r => Assert.DoesNotContain("preview", r.Targets));
        Assert.Equal(0, fixture.Management.SingleWrites);

        // The deploy log names the binding, never the connection string's password.
        var log = string.Join("\n", result.LogLines);
        Assert.Contains("ConnectionStrings__Default <- postgres (secret, value hidden)", log);
        Assert.DoesNotContain("secret@", log);
        Assert.DoesNotContain("Password=", log);
        Assert.Contains("Cors__Origins__0", log);
    }

    [Fact]
    public async Task AWebsiteGetsItsApiAddressAsABuildTimeSetting_AfterItsRuntimeOnlyRecordIsRemoved()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Management.Existing[WebApp] =
            [new ProviderEnvVar("env-old", "NEXT_PUBLIC_API_URL", "https://old.example.com", "plain", [], false, IsBuildTime: false)];

        var result = await fixture.WriteAsync(fixture.WebTarget);

        Assert.True(result.Wrote);
        var batch = Assert.Single(fixture.Management.Batches);
        Assert.Equal(WebApp, batch.App);
        var apiUrl = batch.Requests.Single(r => r.Key == "NEXT_PUBLIC_API_URL");
        Assert.Equal("https://api.example.com", apiUrl.Value);
        Assert.Equal(ProviderEnvVarTypes.BuildTime, apiUrl.Type);
        Assert.Equal(["env-old"], fixture.Management.Deleted);
        Assert.Contains(result.LogLines, l => l.Contains("NEXT_PUBLIC_API_URL <- api's public address (build-time)", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AWebsiteThatIsNotCreatedYetLeavesTheCorsKeyOut_AndTheLogSaysWhy()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.WebState = LiveReadState.NotFound;

        var result = await fixture.WriteAsync(fixture.ApiTarget);

        Assert.True(result.Wrote);
        var batch = Assert.Single(fixture.Management.Batches);
        Assert.DoesNotContain(batch.Requests, r => r.Key.StartsWith("Cors__", StringComparison.Ordinal));
        Assert.Contains(batch.Requests, r => r.Key == "ConnectionStrings__Default");
        Assert.Contains(result.LogLines, l => l.Contains("Cors__Origins__0", StringComparison.Ordinal)
            && l.Contains("has not been created yet", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AWebsiteThatCouldNotBeReadIsReportedAsCouldNotLook_NotAsAbsent()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.WebState = LiveReadState.CouldNotRead;

        var result = await fixture.WriteAsync(fixture.ApiTarget);

        Assert.True(result.Wrote);
        Assert.Contains(result.LogLines, l => l.Contains("Cors__Origins__0", StringComparison.Ordinal)
            && l.Contains("could not look", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task AKeyTheUserSetIsNotWritten()
    {
        await using var fixture = await Fixture.CreateAsync(userSetKeys: ["ConnectionStrings__Default"]);

        var result = await fixture.WriteAsync(fixture.ApiTarget);

        Assert.True(result.Wrote);
        var batch = Assert.Single(fixture.Management.Batches);
        Assert.DoesNotContain(batch.Requests, r => r.Key == "ConnectionStrings__Default");
        Assert.Contains(batch.Requests, r => r.Key == "Cors__Origins__0");
    }

    [Fact]
    public async Task TheBuiltBindingsAreStoredOnTheService()
    {
        await using var fixture = await Fixture.CreateAsync();

        await fixture.WriteAsync(fixture.ApiTarget);

        fixture.Db.ChangeTracker.Clear();
        var api = await fixture.Db.Services.SingleAsync(s => s.Name == "api");
        Assert.Contains("Cors__Origins__0", api.EnvBindingsJson, StringComparison.Ordinal);
        Assert.Contains("${{postgres.CONNECTION_STRING}}", api.EnvBindingsJson, StringComparison.Ordinal);
    }

    /// <summary>
    /// Plan item 3.30: a datastore's name comes from its row, chosen once, not from the target's age on
    /// this deploy. Named by age, deleting the older Postgres renamed this one and moved every reference.
    /// </summary>
    [Fact]
    public async Task ADatastoreIsNamedFromItsRow_NotByEngineOrder()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.Db.Datastores.Add(Row(fixture, "postgres-2", DatastoreEngineValues.Postgres, fixture.DatabaseTarget.Id));
        await fixture.Db.SaveChangesAsync();

        var result = await fixture.WriteAsync(fixture.ApiTarget);

        Assert.True(result.Wrote);
        Assert.Contains("ConnectionStrings__Default <- postgres-2 (secret, value hidden)", string.Join("\n", result.LogLines));
        fixture.Db.ChangeTracker.Clear();
        var api = await fixture.Db.Services.SingleAsync(s => s.Name == "api");
        Assert.Contains("${{postgres-2.CONNECTION_STRING}}", api.EnvBindingsJson, StringComparison.Ordinal);
        Assert.Equal(
            "Host=db-pg;Port=5432;Database=app;Username=postgres;Password=secret",
            fixture.Management.Batches.Single().Requests.Single(r => r.Key == "ConnectionStrings__Default").Value);
    }

    [Fact]
    public async Task ADeclaredDatastoreNothingProvisioned_IsSkipped_AndNamedOnlyWhenTheAppReadsItsKind()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.ApiReadsRedis = true;
        fixture.Db.Datastores.AddRange(
            Row(fixture, "cache", DatastoreEngineValues.Redis, null, "docker-compose.yml"),
            Row(fixture, "docs", DatastoreEngineValues.MongoDb, null, "docker-compose.yml"));
        await fixture.Db.SaveChangesAsync();

        var result = await fixture.WriteAsync(fixture.ApiTarget);

        Assert.True(result.Wrote);
        var log = string.Join("\n", result.LogLines);
        Assert.Contains("Not provisioned yet: cache (redis, declared in docker-compose.yml)", log);
        Assert.DoesNotContain("docs", log);
        Assert.DoesNotContain(fixture.Management.Batches.Single().Requests, r => r.Key == "REDIS_URL");
        // The provisioned Postgres, which has no row yet, still binds under the old engine name.
        Assert.Contains("ConnectionStrings__Default <- postgres (secret, value hidden)", log);
    }

    [Fact]
    public async Task ADeclaredMongoNothingProvisioned_IsNamed_WhenTheAppReadsAMongoKey()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.ApiReadsMongo = true;
        fixture.Db.Datastores.Add(Row(fixture, "docs", DatastoreEngineValues.MongoDb, null, "docker-compose.yml"));
        await fixture.Db.SaveChangesAsync();

        var result = await fixture.WriteAsync(fixture.ApiTarget);

        Assert.True(result.Wrote);
        Assert.Contains("Not provisioned yet: docs (mongodb, declared in docker-compose.yml)", string.Join("\n", result.LogLines));
        Assert.DoesNotContain(fixture.Management.Batches.Single().Requests, r => r.Key == "MONGODB_URI");
    }

    private static Datastore Row(Fixture fixture, string name, string engine, Guid? target, string? declaredIn = null) => new()
    {
        Id = Guid.NewGuid(), ProjectId = fixture.Project.Id, Name = name, Engine = engine, DeployTargetId = target,
        Origin = target is null ? DatastoreOriginValues.Declared : DatastoreOriginValues.Target, DeclaredIn = declaredIn,
        CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow
    };

    /// <summary>
    /// Bindings say what was written. Stored before a write that then failed, the runner's later save kept
    /// them, and the next deploy's "No longer set from references" compared against keys never written.
    /// </summary>
    [Fact]
    public async Task AWriteThatFailsStoresNoBindings_EvenWhenTheRunnerSavesAfterwards()
    {
        var failing = new Mock<IProviderManagement>();
        failing.SetupGet(m => m.ProviderName).Returns(ProviderNameValues.Coolify);
        failing.Setup(m => m.ListEnvVarsAsync(It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        failing.Setup(m => m.UpsertEnvVarsAsync(It.IsAny<ProviderCredentials>(), It.IsAny<string>(),
                It.IsAny<IReadOnlyList<UpsertProviderEnvVarRequest>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("bad gateway"));
        await using var fixture = await Fixture.CreateAsync(management: failing.Object);

        var result = await fixture.WriteAsync(fixture.ApiTarget);
        await fixture.Db.SaveChangesAsync();

        Assert.False(result.Wrote);
        fixture.Db.ChangeTracker.Clear();
        var api = await fixture.Db.Services.SingleAsync(s => s.Name == "api");
        Assert.DoesNotContain("Cors__Origins__0", api.EnvBindingsJson ?? "", StringComparison.Ordinal);
    }

    [Fact]
    public async Task PlacementIsRecordedOnce_AndASecondDeployPassesItAndRewritesNothing()
    {
        await using var fixture = await Fixture.CreateAsync();

        await fixture.WriteAsync(fixture.ApiTarget);

        fixture.Db.ChangeTracker.Clear();
        var stored = await fixture.Db.DeployTargets.SingleAsync(t => t.ProviderProjectId == ApiApp);
        Assert.Equal("proj-1", stored.CoolifyProjectUuid);
        Assert.Equal("env-1", stored.CoolifyEnvironmentUuid);
        Assert.Equal("server-1", stored.CoolifyServerUuid);
        Assert.Equal("dest-1", stored.CoolifyDestinationUuid);
        Assert.Null(fixture.Requests[0].Applications.Single(a => a.Id == ApiApp).Placement);

        fixture.Counter.Modified = 0;
        var again = await fixture.ReloadTarget(ApiApp);
        await fixture.WriteAsync(again);

        Assert.Equal(new KnownPlacement("proj-1", "env-1"), fixture.Requests[1].Applications.Single(a => a.Id == ApiApp).Placement);
        Assert.Equal(0, fixture.Counter.Modified);
    }

    /// <summary>
    /// Plan item 3.16: a worker DeployAt created from the server's code is scanned like the server from its
    /// unit, so it is given the same database reference; before, only a website or server got settings
    /// from references, and a worker started with no connection string at all.
    /// </summary>
    [Fact]
    public async Task AWorkerReceivesTheDatabaseReference_ScannedLikeAServerFromItsUnit()
    {
        await using var fixture = await Fixture.CreateAsync(worker: true);

        var result = await fixture.WriteAsync(fixture.WorkerTarget!);

        Assert.True(result.Wrote);
        var batch = Assert.Single(fixture.Management.Batches);
        Assert.Equal(WorkerApp, batch.App);
        Assert.Equal(
            "Host=db-pg;Port=5432;Database=app;Username=postgres;Password=secret",
            batch.Requests.Single(r => r.Key == "ConnectionStrings__Default").Value);
        Assert.DoesNotContain(batch.Requests, r => r.Key == "Cors__Origins__0");
    }

    [Fact]
    public async Task ATargetWithNoServiceIsLeftToThePreviousWiring()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.ApiTarget.ServiceId = null;

        var result = await fixture.WriteAsync(fixture.ApiTarget);

        Assert.False(result.Wrote);
        Assert.Empty(fixture.Management.Batches);
    }

    [Fact]
    public async Task AnAppWithAPartOffCoolifyKeepsThePreviousWiring_RatherThanLosingItsCorsOrigin()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.WebTarget.ProviderName = "vercel";
        await fixture.Db.SaveChangesAsync();

        var result = await fixture.WriteAsync(fixture.ApiTarget);

        Assert.False(result.Wrote);
        Assert.Empty(fixture.Management.Batches);
        Assert.Contains(result.LogLines, l => l.Contains("used the previous wiring", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ALiveReadThatThrowsWritesNothing_AndSaysThePreviousWiringWasUsed()
    {
        await using var fixture = await Fixture.CreateAsync();
        fixture.ReadThrows = new HttpRequestException("connection refused");

        var result = await fixture.WriteAsync(fixture.ApiTarget);

        Assert.False(result.Wrote);
        Assert.Empty(fixture.Management.Batches);
        Assert.Contains(result.LogLines, l => l.StartsWith("Could not set settings from references (", StringComparison.Ordinal)
            && l.EndsWith("used the previous wiring.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ARepositoryThatCannotBeReadFallsBackToTheUsualNames_AndSaysSo()
    {
        await using var fixture = await Fixture.CreateAsync(apiReadable: false);

        var result = await fixture.WriteAsync(fixture.ApiTarget);

        Assert.True(result.Wrote);
        Assert.Contains(result.LogLines, l => l.Contains("could not read the server's configuration", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheLogCarriesTheFirstTwelveCharactersOfTheSettingsHash()
    {
        await using var fixture = await Fixture.CreateAsync();

        var result = await fixture.WriteAsync(fixture.ApiTarget);

        Assert.Contains(result.LogLines, l => System.Text.RegularExpressions.Regex.IsMatch(l, "hash [0-9a-f]{12}\\b"));
    }

    // ---- Plan item 3.24: env keys DeployAt no longer binds are proposed, and removed once approved. ----

    private const string OldKey = "OLD_KEY";
    private const string OldKeyId = "env-old-key";
    private const string OldValue = "old-secret-value";

    private static async Task<Fixture> WithDroppedBindingAsync(IProviderManagement? management = null)
    {
        var fixture = await Fixture.CreateAsync(management: management);
        var api = await fixture.Db.Services.SingleAsync(s => s.Name == "api");
        api.EnvBindingsJson = StoredBindings.Serialize(
            [new EnvBinding(OldKey, ValueSource.Literal, "x", BuildTime: false, Secret: false, Why: "bound by an earlier deploy")]);
        await fixture.Db.SaveChangesAsync();
        fixture.Management.Existing[ApiApp] = [new ProviderEnvVar(OldKeyId, OldKey, OldValue, "plain", [], false)];
        return fixture;
    }

    private static async Task<RemovalProposal> RowAsync(Fixture fixture)
    {
        fixture.Db.ChangeTracker.Clear();
        return await fixture.Db.RemovalProposals.SingleAsync(r => r.Subject == OldKey);
    }

    private static void NoValueIn(ServiceEnvWriteResult result) =>
        Assert.All(result.LogLines, l => Assert.DoesNotContain(OldValue, l, StringComparison.Ordinal));

    [Fact]
    public async Task ABindingDroppedSinceTheLastDeploy_IsProposedForRemoval_AndNothingIsDeleted()
    {
        await using var fixture = await WithDroppedBindingAsync();

        var result = await fixture.WriteAsync(fixture.ApiTarget);

        Assert.True(result.Wrote);
        Assert.Empty(fixture.Management.Deleted);
        var row = await RowAsync(fixture);
        Assert.Equal(RemovalStatusValues.Proposed, row.Status);
        Assert.Equal(RemovalKindValues.EnvKey, row.Kind);
        Assert.Equal(fixture.ApiTarget.Id, row.DeployTargetId);
        Assert.Equal(fixture.Project.Id, row.ProjectId);
        Assert.Contains("Waiting for your go-ahead to remove: OLD_KEY (Settings, Removals).", result.LogLines);
        Assert.DoesNotContain(result.LogLines, l => l.StartsWith("No longer set from references", StringComparison.Ordinal));
        NoValueIn(result);
    }

    [Fact]
    public async Task AnApprovedRemoval_IsDeletedOnTheNextDeploy_ByItsId_AndRecordedApplied()
    {
        await using var fixture = await WithDroppedBindingAsync();
        await fixture.WriteAsync(fixture.ApiTarget);
        var proposed = await RowAsync(fixture);
        Assert.Equal(RemovalDecisionOutcome.Decided,
            (await fixture.Consent.ApproveAsync(fixture.Project.Id, proposed.Id, fixture.Project.UserId, CancellationToken.None)).Outcome);

        var result = await fixture.WriteAsync(await fixture.ReloadTarget(ApiApp));

        Assert.True(result.Wrote);
        Assert.Equal([OldKeyId], fixture.Management.Deleted);
        Assert.Equal(RemovalStatusValues.Applied, (await RowAsync(fixture)).Status);
        Assert.Contains("Removed setting OLD_KEY, as you approved.", result.LogLines);
        NoValueIn(result);
    }

    [Fact]
    public async Task AnApprovedKeyAlreadyGoneFromTheApp_IsWithdrawn_AndNothingIsDeleted()
    {
        await using var fixture = await WithDroppedBindingAsync();
        await fixture.WriteAsync(fixture.ApiTarget);
        var proposed = await RowAsync(fixture);
        await fixture.Consent.ApproveAsync(fixture.Project.Id, proposed.Id, fixture.Project.UserId, CancellationToken.None);
        fixture.Management.Existing[ApiApp] = [];

        var result = await fixture.WriteAsync(await fixture.ReloadTarget(ApiApp));

        Assert.True(result.Wrote);
        Assert.Empty(fixture.Management.Deleted);
        Assert.Equal(RemovalStatusValues.Withdrawn, (await RowAsync(fixture)).Status);
        Assert.DoesNotContain(result.LogLines, l => l.Contains(OldKey, StringComparison.Ordinal));
    }

    [Fact]
    public async Task AWriteThatFails_LeavesEveryRemovalAsItWas_AndDeletesNothing()
    {
        var failing = new Mock<IProviderManagement>();
        failing.SetupGet(m => m.ProviderName).Returns(ProviderNameValues.Coolify);
        failing.Setup(m => m.ListEnvVarsAsync(It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new ProviderEnvVar(OldKeyId, OldKey, OldValue, "plain", [], false)]);
        failing.Setup(m => m.UpsertEnvVarsAsync(It.IsAny<ProviderCredentials>(), It.IsAny<string>(),
                It.IsAny<IReadOnlyList<UpsertProviderEnvVarRequest>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("bad gateway"));
        await using var fixture = await WithDroppedBindingAsync(failing.Object);
        var row = (await fixture.Consent.SyncAsync(fixture.Project.Id, RemovalKind.EnvKey, fixture.ApiTarget.Id,
            [new RemovalCandidate(RemovalKind.EnvKey, fixture.ApiTarget.Id, null, OldKey, "earlier plan")], CancellationToken.None))[OldKey];
        await fixture.Consent.ApproveAsync(fixture.Project.Id, row.Id, fixture.Project.UserId, CancellationToken.None);

        var result = await fixture.WriteAsync(fixture.ApiTarget);

        Assert.False(result.Wrote);
        failing.Verify(m => m.DeleteEnvVarAsync(It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<CancellationToken>()), Times.Never);
        Assert.Equal(RemovalStatusValues.Approved, (await RowAsync(fixture)).Status);
    }

    [Fact]
    public async Task ADeleteThatThrows_RecordsTheRemovalFailed_AndTheWriteStillCounts()
    {
        await using var fixture = await WithDroppedBindingAsync();
        await fixture.WriteAsync(fixture.ApiTarget);
        var proposed = await RowAsync(fixture);
        await fixture.Consent.ApproveAsync(fixture.Project.Id, proposed.Id, fixture.Project.UserId, CancellationToken.None);
        fixture.Management.DeleteThrows.Add(OldKeyId);

        var result = await fixture.WriteAsync(await fixture.ReloadTarget(ApiApp));

        Assert.True(result.Wrote);
        var row = await RowAsync(fixture);
        Assert.Equal(RemovalStatusValues.Failed, row.Status);
        Assert.DoesNotContain(OldValue, row.Outcome ?? "", StringComparison.Ordinal);
        Assert.Contains(result.LogLines, l => l.StartsWith("Could not remove setting OLD_KEY (", StringComparison.Ordinal)
            && l.EndsWith("); it will be proposed again.", StringComparison.Ordinal));
        NoValueIn(result);
    }

    [Fact]
    public async Task AFailedRemoval_IsProposedAgainOnTheNextDeploy()
    {
        await using var fixture = await WithDroppedBindingAsync();
        await fixture.WriteAsync(fixture.ApiTarget);
        var proposed = await RowAsync(fixture);
        await fixture.Consent.ApproveAsync(fixture.Project.Id, proposed.Id, fixture.Project.UserId, CancellationToken.None);
        fixture.Management.DeleteThrows.Add(OldKeyId);
        await fixture.WriteAsync(await fixture.ReloadTarget(ApiApp));

        var result = await fixture.WriteAsync(await fixture.ReloadTarget(ApiApp));

        Assert.Equal(RemovalStatusValues.Proposed, (await RowAsync(fixture)).Status);
        Assert.Contains("Waiting for your go-ahead to remove: OLD_KEY (Settings, Removals).", result.LogLines);
    }

    [Fact]
    public async Task ADismissedRemoval_IsNeitherDeletedNorRepeatedInTheLog()
    {
        await using var fixture = await WithDroppedBindingAsync();
        await fixture.WriteAsync(fixture.ApiTarget);
        var proposed = await RowAsync(fixture);
        await fixture.Consent.DismissAsync(fixture.Project.Id, proposed.Id, fixture.Project.UserId, CancellationToken.None);

        var result = await fixture.WriteAsync(await fixture.ReloadTarget(ApiApp));

        Assert.Empty(fixture.Management.Deleted);
        Assert.Equal(RemovalStatusValues.Dismissed, (await RowAsync(fixture)).Status);
        Assert.DoesNotContain(result.LogLines, l => l.Contains(OldKey, StringComparison.Ordinal));
    }

    /// <summary>
    /// "Could not look" is not "nothing to remove": a sync against an empty live list would withdraw every
    /// approval the user gave, so an unreadable list leaves the removals alone and says so.
    /// </summary>
    [Fact]
    public async Task AnUnreadableSettingsList_LeavesRemovalsUntouched_AndSaysItCouldNotCheck()
    {
        var management = new Mock<IProviderManagement>();
        management.SetupGet(m => m.ProviderName).Returns(ProviderNameValues.Coolify);
        management.Setup(m => m.ListEnvVarsAsync(It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("timeout"));
        management.Setup(m => m.UpsertEnvVarsAsync(It.IsAny<ProviderCredentials>(), It.IsAny<string>(),
                It.IsAny<IReadOnlyList<UpsertProviderEnvVarRequest>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        await using var fixture = await WithDroppedBindingAsync(management.Object);
        var row = (await fixture.Consent.SyncAsync(fixture.Project.Id, RemovalKind.EnvKey, fixture.ApiTarget.Id,
            [new RemovalCandidate(RemovalKind.EnvKey, fixture.ApiTarget.Id, null, OldKey, "earlier plan")], CancellationToken.None))[OldKey];
        await fixture.Consent.ApproveAsync(fixture.Project.Id, row.Id, fixture.Project.UserId, CancellationToken.None);

        var result = await fixture.WriteAsync(fixture.ApiTarget);

        Assert.True(result.Wrote);
        Assert.Equal(RemovalStatusValues.Approved, (await RowAsync(fixture)).Status);
        Assert.Contains(result.LogLines, l => l.StartsWith("Could not check for settings to remove", StringComparison.Ordinal));
    }

    /// <summary>Counts deploy-target rows a save writes.</summary>
    internal sealed class SaveCounter : SaveChangesInterceptor
    {
        public int Modified { get; set; }

        public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
        {
            Count(eventData);
            return base.SavingChanges(eventData, result);
        }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Count(eventData);
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }

        private void Count(DbContextEventData eventData) =>
            Modified += eventData.Context!.ChangeTracker.Entries<DeployTarget>().Count(e => e.State == EntityState.Modified);
    }

    /// <summary>Records every env write the writer makes.</summary>
    internal sealed class RecordingManagement : IProviderManagement
    {
        public List<(string App, IReadOnlyList<UpsertProviderEnvVarRequest> Requests)> Batches { get; } = [];
        public List<string> Deleted { get; } = [];
        public Dictionary<string, IReadOnlyList<ProviderEnvVar>> Existing { get; } = new();
        public HashSet<string> DeleteThrows { get; } = [];
        public int SingleWrites { get; private set; }

        public string ProviderName => ProviderNameValues.Coolify;

        public Task<IReadOnlyList<ProviderEnvVar>> UpsertEnvVarsAsync(
            ProviderCredentials credentials, string providerProjectId,
            IReadOnlyList<UpsertProviderEnvVarRequest> requests, CancellationToken cancellationToken)
        {
            Batches.Add((providerProjectId, requests.ToList()));
            return Task.FromResult<IReadOnlyList<ProviderEnvVar>>(requests
                .Select(r => new ProviderEnvVar(r.Key, r.Key, null, r.Type, r.Targets, false)).ToList());
        }

        public Task<ProviderEnvVar> UpsertEnvVarAsync(
            ProviderCredentials credentials, string providerProjectId, UpsertProviderEnvVarRequest request, CancellationToken cancellationToken)
        {
            SingleWrites++;
            return Task.FromResult(new ProviderEnvVar(request.Key, request.Key, null, request.Type, request.Targets, false));
        }

        public Task<IReadOnlyList<ProviderEnvVar>> ListEnvVarsAsync(
            ProviderCredentials credentials, string providerProjectId, CancellationToken cancellationToken) =>
            Task.FromResult(Existing.TryGetValue(providerProjectId, out var existing) ? existing : (IReadOnlyList<ProviderEnvVar>)[]);

        public Task DeleteEnvVarAsync(
            ProviderCredentials credentials, string providerProjectId, string envVarId, CancellationToken cancellationToken)
        {
            if (DeleteThrows.Contains(envVarId))
            {
                throw new HttpRequestException("Coolify said no to old-secret-value");
            }

            Deleted.Add(envVarId);
            return Task.CompletedTask;
        }

        public Task<ProviderProject> CreateProjectAsync(
            ProviderCredentials credentials, CreateProviderProjectRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task DeleteProjectAsync(ProviderCredentials credentials, string providerProjectId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    internal sealed class Fixture : IAsyncDisposable
    {
        private Fixture(DeployAIDbContext db, SaveCounter counter)
        {
            Db = db;
            Counter = counter;
        }

        public DeployAIDbContext Db { get; }
        public SaveCounter Counter { get; }
        public Project Project { get; private set; } = null!;
        public DeployTarget WebTarget { get; private set; } = null!;
        public DeployTarget ApiTarget { get; private set; } = null!;
        public DeployTarget? WorkerTarget { get; private set; }
        public DeployTarget DatabaseTarget { get; private set; } = null!;

        /// <summary>Makes the API's scan also find <c>REDIS_URL</c>, a key only a Redis datastore can bind.</summary>
        public bool ApiReadsRedis { get; set; }

        /// <summary>Makes the API's scan also find <c>MONGODB_URI</c>, a key only a MongoDB datastore can bind.</summary>
        public bool ApiReadsMongo { get; set; }
        public Deployment Deployment { get; private set; } = null!;
        public RecordingManagement Management { get; } = new();
        public RemovalConsentService Consent => _consent ??= new RemovalConsentService(Db, TimeProvider.System);
        private RemovalConsentService? _consent;
        public List<LiveStateRequest> Requests { get; } = [];
        public LiveReadState WebState { get; set; } = LiveReadState.Found;
        public Exception? ReadThrows { get; set; }
        private ServiceEnvironmentWriter Writer { get; set; } = null!;

        /// <summary>The connection the writer is handed and the token service returns.</summary>
        public string Token { get; private set; } = "coolify-token";

        /// <param name="provider">The live-state reader; a recording fake unless a test supplies one.</param>
        /// <param name="management">The env writer; <see cref="Management"/> unless a test supplies one.</param>
        /// <param name="placement">Seeds the app targets' known Coolify placement.</param>
        public static async Task<Fixture> CreateAsync(
            IReadOnlyList<string>? userSetKeys = null,
            bool apiReadable = true,
            IDeploymentProvider? provider = null,
            IProviderManagement? management = null,
            string? token = null,
            bool placement = false,
            bool worker = false)
        {
            var counter = new SaveCounter();
            var db = new DeployAIDbContext(new DbContextOptionsBuilder<DeployAIDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .AddInterceptors(counter)
                .Options);
            var fixture = new Fixture(db, counter);
            fixture.Token = token ?? fixture.Token;
            await fixture.SeedAsync(userSetKeys, placement, worker);
            fixture.Writer = fixture.BuildWriter(apiReadable, provider, management);
            return fixture;
        }

        public Task<ServiceEnvWriteResult> WriteAsync(DeployTarget target) =>
            Writer.WriteAsync(Project, target, Deployment, new ProviderCredentials(Token), CancellationToken.None);

        public async Task<DeployTarget> ReloadTarget(string app)
        {
            Db.ChangeTracker.Clear();
            Project = await Db.Projects.Include(p => p.DeployTargets).ThenInclude(t => t.Credential).SingleAsync();
            Deployment = await Db.Deployments.SingleAsync();
            return Project.DeployTargets.Single(t => t.ProviderProjectId == app);
        }

        private async Task SeedAsync(IReadOnlyList<string>? userSetKeys, bool placement, bool worker)
        {
            var now = DateTimeOffset.UtcNow;
            var userId = Guid.NewGuid();
            var credentialId = Guid.NewGuid();
            var projectId = Guid.NewGuid();
            var web = new Service { Id = Guid.NewGuid(), ProjectId = projectId, Name = "web", Kind = "static", UnitPath = "client", CreatedAt = now, UpdatedAt = now };
            var api = new Service { Id = Guid.NewGuid(), ProjectId = projectId, Name = "api", Kind = "web", UnitPath = "server", CreatedAt = now, UpdatedAt = now };

            Db.Users.Add(new User { Id = userId, GitHubId = 1, GitHubLogin = "tester", GitHubTokenEncrypted = [1], CreatedAt = now });
            Db.ProviderCredentials.Add(new ProviderCredential
            {
                Id = credentialId, UserId = userId, ProviderName = ProviderNameValues.Coolify, TokenEncrypted = [1], CreatedAt = now
            });

            byte[]? stored = null;
            if (userSetKeys is { Count: > 0 })
            {
                var store = ProjectEnvironmentStore.Parse(null);
                foreach (var key in userSetKeys)
                {
                    store.Set(null, key, new StoredEnvVar("user-value", true));
                }

                stored = System.Text.Encoding.UTF8.GetBytes(store.Serialize());
            }

            Project = new Project
            {
                Id = projectId, UserId = userId, Name = "Demo", GitHubRepoFullName = "tester/demo", DefaultBranch = "main",
                CreatedAt = now, UpdatedAt = now, EnvironmentVariablesEncrypted = stored
            };
            Db.Projects.Add(Project);
            Db.Services.AddRange(web, api);

            WebTarget = new DeployTarget
            {
                Id = Guid.NewGuid(), ProjectId = projectId, ProviderName = ProviderNameValues.Coolify, CredentialId = credentialId,
                ProviderProjectId = WebApp, ServiceId = web.Id, CreatedAt = now,
                ConfigJson = new DeployTargetConfig { Role = DeploymentPartRoles.Website, Framework = "nextjs", RootDirectory = "client" }.ToJson()
            };
            ApiTarget = new DeployTarget
            {
                Id = Guid.NewGuid(), ProjectId = projectId, ProviderName = ProviderNameValues.Coolify, CredentialId = credentialId,
                ProviderProjectId = ApiApp, ServiceId = api.Id, CreatedAt = now.AddSeconds(1),
                ConfigJson = new DeployTargetConfig { Role = DeploymentPartRoles.Server, Framework = "dotnet", RootDirectory = "server" }.ToJson()
            };
            var database = new DeployTarget
            {
                Id = Guid.NewGuid(), ProjectId = projectId, ProviderName = ProviderNameValues.Coolify, CredentialId = credentialId,
                ProviderProjectId = $"{PostgresUuid}|env-1", CreatedAt = now.AddSeconds(2),
                ConfigJson = DeployTargetConfig.FromDatabaseService("postgres", "proj-1", "app-postgres").ToJson()
            };
            if (placement)
            {
                foreach (var app in new[] { WebTarget, ApiTarget })
                {
                    app.CoolifyProjectUuid = "proj-1";
                    app.CoolifyEnvironmentUuid = "env-1";
                }
            }

            DatabaseTarget = database;
            Db.DeployTargets.AddRange(WebTarget, ApiTarget, database);
            if (worker)
            {
                var workerService = new Service
                {
                    Id = Guid.NewGuid(), ProjectId = projectId, Name = "worker", Kind = "worker", UnitPath = "server",
                    Origin = Service.Origins.Declared, ProcessName = "worker", StartCommand = "dotnet Worker.dll",
                    ConfirmedAt = now, CreatedAt = now.AddSeconds(3), UpdatedAt = now
                };
                Db.Services.Add(workerService);
                WorkerTarget = new DeployTarget
                {
                    Id = Guid.NewGuid(), ProjectId = projectId, ProviderName = ProviderNameValues.Coolify, CredentialId = credentialId,
                    ProviderProjectId = WorkerApp, ServiceId = workerService.Id, CreatedAt = now.AddSeconds(3),
                    ConfigJson = new DeployTargetConfig
                    {
                        Role = DeploymentPartRoles.Worker, Framework = "dotnet", RootDirectory = "server", StartCommand = "dotnet Worker.dll"
                    }.ToJson()
                };
                Db.DeployTargets.Add(WorkerTarget);
            }

            Deployment = new Deployment { Id = Guid.NewGuid(), ProjectId = projectId, Branch = "main", GitCommitSha = Sha, CreatedAt = now };
            Db.Deployments.Add(Deployment);
            await Db.SaveChangesAsync();
        }

        private ServiceEnvironmentWriter BuildWriter(bool apiReadable, IDeploymentProvider? liveProvider, IProviderManagement? management)
        {
            var encryption = new Mock<IEncryptionService>();
            encryption.Setup(e => e.Decrypt(It.IsAny<byte[]>()))
                .Returns((byte[] bytes) => bytes.Length == 1 ? "gh-token" : System.Text.Encoding.UTF8.GetString(bytes));

            static RepositoryLayout Read(string dir) => new(dir, dir, null, [dir], [dir]);
            var layouts = new Mock<IBoundUnitLayoutSource>();
            layouts.Setup(l => l.ResolveAsync(It.IsAny<Project>(), It.IsAny<DeployTarget>(), Sha, "gh-token", It.IsAny<CancellationToken>()))
                .ReturnsAsync((Project _, DeployTarget t, string _, string _, CancellationToken _) =>
                    t.ProviderProjectId is ApiApp or WorkerApp
                        ? new BoundUnitLayout(apiReadable ? Read("server") : RepositoryLayout.Unread("server", "not read"),
                            apiReadable ? BoundLayoutSource.Detection : BoundLayoutSource.Unbound, null, apiReadable ? null : "not read")
                        : new BoundUnitLayout(Read("client"), BoundLayoutSource.Detection, null, null));

            var reader = new Mock<IRepositoryReader>();
            reader.Setup(r => r.FindAsync("gh-token", "tester", "demo", Sha, It.IsAny<RepositoryLayout>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((string _, string _, string _, string? _, RepositoryLayout layout, string file, CancellationToken _) =>
                    (layout.ProjectDirectory, file) switch
                    {
                        ("server", "appsettings.json") => new RepositoryFile("server/appsettings.json", "api-appsettings"),
                        ("client", ".env.example") => new RepositoryFile("client/.env.example", "web-dotenv"),
                        _ => null
                    });

            var detector = new Mock<IEnvVarDetector>();
            detector.Setup(d => d.Detect(It.IsAny<EnvScanInputs>())).Returns((EnvScanInputs inputs) =>
                inputs.AppsettingsContent == "api-appsettings"
                    ? new EnvScanResult(
                        [new DetectedEnvVar("Cors__Origins__0", false, Sources: ["appsettings"]),
                         new DetectedEnvVar("ConnectionStrings__Default", true, Sources: ["appsettings"]),
                         .. ApiReadsRedis ? [new DetectedEnvVar("REDIS_URL", true, Sources: ["appsettings"])] : Array.Empty<DetectedEnvVar>(),
                         .. ApiReadsMongo ? [new DetectedEnvVar("MONGODB_URI", true, Sources: ["appsettings"])] : Array.Empty<DetectedEnvVar>()],
                        ["appsettings"], [])
                    : inputs.DotEnvExampleContent == "web-dotenv"
                        ? new EnvScanResult([new DetectedEnvVar("NEXT_PUBLIC_API_URL", false, Sources: ["dotenv"])], ["dotenv"], [])
                        : new EnvScanResult([], [], ["appsettings", "dotenv", "compose"]));

            var provider = new Mock<IDeploymentProvider>();
            provider.As<IProviderAppReconciler>()
                .Setup(r => r.ReadLiveStateAsync(It.IsAny<ProviderCredentials>(), It.IsAny<LiveStateRequest>(), It.IsAny<CancellationToken>()))
                .Returns((ProviderCredentials _, LiveStateRequest request, CancellationToken _) =>
                {
                    Requests.Add(request);
                    if (ReadThrows is not null)
                    {
                        throw ReadThrows;
                    }

                    return Task.FromResult(new ProviderLiveState(
                        request.Applications.Select(a => a.Id == WebApp
                            ? new LiveApplication(a.Id, WebState, WebState == LiveReadState.Found ? null : "web was not read",
                                WebState == LiveReadState.Found ? ["https://web.example.com"] : [], 3000, a.Id,
                                "proj-1", "env-1", "server-1", "dest-1")
                            : new LiveApplication(a.Id, LiveReadState.Found, null, ["https://api.example.com"], 8080, a.Id,
                                "proj-1", "env-1", "server-1", "dest-1")).ToList(),
                        request.DatabaseIds.Select(id => new LiveDatabase(id, DatastoreEngine.Postgres, LiveReadState.Found, null, InternalUrl)).ToList()));
                });
            var providers = new Mock<IProviderFactory>();
            providers.Setup(p => p.GetProvider(ProviderNameValues.Coolify)).Returns(liveProvider ?? provider.Object);

            var managementFactory = new Mock<IProviderManagementFactory>();
            managementFactory.Setup(f => f.GetManagement(ProviderNameValues.Coolify)).Returns(management ?? Management);

            var tokens = new Mock<IProviderCredentialTokenService>();
            tokens.Setup(t => t.GetTokenAsync(It.IsAny<ProviderCredential>(), It.IsAny<CancellationToken>())).ReturnsAsync(() => Token);

            return new ServiceEnvironmentWriter(
                Db, providers.Object, managementFactory.Object, tokens.Object, layouts.Object, reader.Object,
                detector.Object, encryption.Object, Consent, NullLogger<ServiceEnvironmentWriter>.Instance);
        }

        public async ValueTask DisposeAsync() => await Db.DisposeAsync();
    }
}
