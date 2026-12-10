using DeployAI.Api.Services.Detection;
using DeployAI.Core.Detection;
using DeployAI.Core.Exceptions;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Tests.Detection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Moq;

namespace DeployAI.Tests.Services;

/// <summary>
/// Storing a user's choice for one field of one unit, with the evidence fingerprint of the moment
/// they chose (doc 14 DD-5, plan item 1.24).
/// </summary>
/// <remarks>
/// <para>
/// The fingerprint is what later lets DeployAI say "your repository changed since you chose this"
/// instead of silently trusting a stale choice or silently dropping it. A fingerprint computed from
/// nothing — detection could not read the repository — would read as "changed" on the very next deploy
/// that could, so the write is refused rather than stored.
/// </para>
/// <para>
/// The detection service is faked the way <see cref="DetectionService"/> behaves: a fixed raw result
/// with the overrides stored in the database applied on the way out.
/// </para>
/// </remarks>
public sealed class SpecOverrideServiceTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 8, 15, 30, 0, TimeSpan.Zero);

    private readonly SqliteConnection _connection;
    private readonly DeployAIDbContext _db;
    private readonly Project _project;
    private readonly Mock<IDetectionService> _detection = new();
    private DetectionResult? _raw;
    private string? _failure;

    public SpecOverrideServiceTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        _db = new DeployAIDbContext(new DbContextOptionsBuilder<DeployAIDbContext>().UseSqlite(_connection).Options);
        _db.Database.EnsureCreated();

        var user = new User { Id = Guid.NewGuid(), GitHubId = 1, GitHubLogin = "tester", GitHubTokenEncrypted = [1], CreatedAt = Now };
        _project = new Project
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            User = user,
            Name = "Shop",
            GitHubRepoFullName = "acme/shop",
            DefaultBranch = "main",
            CreatedAt = Now,
            UpdatedAt = Now,
        };
        _db.Users.Add(user);
        _db.Projects.Add(_project);
        _db.SaveChanges();

        _raw = Raw();
        _detection
            .Setup(d => d.DetectAsync(It.IsAny<Project>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((Project p, string gitRef, CancellationToken _) => Task.FromResult(Detect(p)));
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    private SpecOverrideService Service() => new(_db, _detection.Object, new FixedTime(Now));

    private ProjectDetection Detect(Project project)
    {
        if (_raw is null)
            return new ProjectDetection(null, null, _failure ?? "Could not read the repository at main: GitHub is down.");

        var overrides = _db.SpecOverrides.AsNoTracking()
            .Where(o => o.ProjectId == project.Id)
            .AsEnumerable()
            .Select(o => new SpecOverride(o.UnitPath, o.Field, o.Value, o.EvidenceFingerprint, o.SetBy, o.SetAt))
            .ToList();
        return new ProjectDetection(null, DetectionOverrides.Apply(_raw, overrides), null, _raw);
    }

    // ---- fixtures ---------------------------------------------------------------------------

    private static Evidence Ev(string path, string fact) => new(path, fact, "test", EvidenceTiers.OwnManifest);

    private static DeployableUnit Api(string listen = "listen(3000)") => new(
        "api",
        UnitRole.Server,
        DetectedValue<string>.Detected("express", 0.9, Ev("api/package.json", "depends on express@4")),
        DetectedValue<string>.Defaulted("20", "no engines field"),
        new DetectedBuild(
            DetectedValue<Builder>.Detected(Builder.Static, 0.9, Ev("api/package.json", "node")),
            DetectedValue<string>.Detected("api", 0.8, Ev("api/package.json", "app root")),
            DetectedValue<string>.Detected("api", 0.8, Ev("api/package.json", "app root")),
            DetectedValue<string>.Detected("npm ci", 0.8, Ev("api/package-lock.json", "npm lockfile")),
            DetectedValue<string>.Detected("npm run build", 0.8, Ev("api/package.json", "scripts.build")),
            DetectedValue<string>.NotApplicable("a server has no static output"),
            DetectedValue<string>.NotApplicable("no Dockerfile")),
        new DetectedRun(
            DetectedValue<string>.Detected("node server.js", 0.8, Ev("api/package.json", "scripts.start")),
            DetectedValue<int>.Detected(3000, 0.8, Ev("api/server.js", listen)),
            DetectedValue<string>.Defaulted("/", "no health route found")),
        0.9);

    private static Unit UnitAt(string appRoot) =>
        new(appRoot, appRoot, Ecosystem.Node, appRoot + "/package.json", null,
            UnitKind.Application, [], InExampleDirectory: false, ManifestReadable: true);

    /// <summary><c>api</c> deploys; <c>tools</c> is a unit that does not.</summary>
    private static DetectionResult Raw(string listen = "listen(3000)") => new(
        SnapshotFixture.DefaultSha,
        PipelineVersion: 1,
        Workspaces: [],
        Units: [UnitAt("api"), UnitAt("tools")],
        Deployables: [Api(listen)],
        Ambiguities: [],
        OverridesApplied: [],
        IsInconclusive: false,
        InconclusiveReasons: []);

    private static string PortFingerprint(string listen = "listen(3000)") =>
        EvidenceFingerprint.Compute([Ev("api/server.js", listen)]);

    // ---- role change and a user-set private kind (owner decision D-F) -------------------------

    private DeployAI.Data.Entities.Service AddService(string name, string unitPath, string kind, string? userKind)
    {
        var service = new DeployAI.Data.Entities.Service
        {
            Id = Guid.NewGuid(),
            ProjectId = _project.Id,
            Name = name,
            Kind = kind,
            UserKind = userKind,
            UnitPath = unitPath,
            Origin = DeployAI.Data.Entities.Service.Origins.Target,
            ConfirmedAt = Now,
            CreatedAt = Now,
            UpdatedAt = Now
        };
        _db.Services.Add(service);
        _db.SaveChanges();
        return service;
    }

    /// <summary>
    /// A website is always public, so a private choice made while the unit was a server cannot carry
    /// over: kept, it would hide the site the user just said faces the browser, and nothing would say why.
    /// </summary>
    [Fact]
    public async Task SettingTheRoleToWebsite_ClearsAUserSetPrivateKind_AndSaysSo()
    {
        var service = AddService("api", "api", "private", userKind: "private");

        await Service().SetAsync(_project, "api", SpecOverrideFields.Role, "website", "user-1", null, CancellationToken.None);

        var stored = await _db.Services.AsNoTracking().SingleAsync(s => s.Id == service.Id);
        Assert.Null(stored.UserKind);
        Assert.Equal("web", stored.Kind);
        Assert.NotNull(stored.KindNotice);
        Assert.Contains("api", stored.KindNotice);
        Assert.Contains("private", stored.KindNotice);
        Assert.Contains("website", stored.KindNotice);
    }

    [Theory]
    [InlineData("server")]
    [InlineData("worker")]
    public async Task SettingAnyOtherRole_KeepsAUserSetPrivateKind(string role)
    {
        var service = AddService("api", "api", "private", userKind: "private");

        await Service().SetAsync(_project, "api", SpecOverrideFields.Role, role, "user-1", null, CancellationToken.None);

        var stored = await _db.Services.AsNoTracking().SingleAsync(s => s.Id == service.Id);
        Assert.Equal("private", stored.UserKind);
        Assert.Equal("private", stored.Kind);
        Assert.Null(stored.KindNotice);
    }

    [Fact]
    public async Task SettingTheRoleToWebsite_LeavesAServiceOfAnotherUnit_AndADetectedKind_Alone()
    {
        var other = AddService("tools", "tools", "private", userKind: "private");
        var detected = AddService("api", "api", "web", userKind: null);

        await Service().SetAsync(_project, "api", SpecOverrideFields.Role, "website", "user-1", null, CancellationToken.None);

        Assert.Equal("private", (await _db.Services.AsNoTracking().SingleAsync(s => s.Id == other.Id)).UserKind);
        var stored = await _db.Services.AsNoTracking().SingleAsync(s => s.Id == detected.Id);
        Assert.Null(stored.UserKind);
        Assert.Null(stored.KindNotice);
    }

    // ---- set --------------------------------------------------------------------------------

    [Fact]
    public async Task Set_StoresTheFingerprintOfTheEvidenceDetectionHasNow()
    {
        var item = await Service().SetAsync(_project, "api", SpecOverrideFields.Port, "8080", "user-1", null, CancellationToken.None);

        var row = await _db.SpecOverrides.AsNoTracking().SingleAsync();
        Assert.Equal(_project.Id, row.ProjectId);
        Assert.Equal("api", row.UnitPath);
        Assert.Equal(SpecOverrideFields.Port, row.Field);
        Assert.Equal("8080", row.Value);
        Assert.Equal("user-1", row.SetBy);
        Assert.Equal(Now, row.SetAt);
        Assert.Equal(PortFingerprint(), row.EvidenceFingerprint);

        Assert.Equal("api", item.UnitPath);
        Assert.Equal("8080", item.Value);
        Assert.False(item.RepositoryChangedSinceChosen);
        Assert.Equal(["api/server.js"], item.Evidence.Select(e => e.Path));
        _detection.Verify(d => d.DetectAsync(_project, "main", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Set_DetectsAtTheRefAskedFor()
    {
        await Service().SetAsync(_project, "api", SpecOverrideFields.Port, "8080", "user-1", "feature/x", CancellationToken.None);

        _detection.Verify(d => d.DetectAsync(_project, "feature/x", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task SetTwice_UpdatesTheOneRow_AndNoOtherField()
    {
        await Service().SetAsync(_project, "api", SpecOverrideFields.StartCommand, "node main.js", "user-1", null, CancellationToken.None);
        await Service().SetAsync(_project, "api", SpecOverrideFields.Port, "8080", "user-1", null, CancellationToken.None);
        await Service().SetAsync(_project, "./api/", SpecOverrideFields.Port, "9090", "user-2", null, CancellationToken.None);

        var rows = await _db.SpecOverrides.AsNoTracking().OrderBy(o => o.Field).ToListAsync();
        Assert.Equal(2, rows.Count);
        var port = Assert.Single(rows, r => r.Field == SpecOverrideFields.Port);
        Assert.Equal("api", port.UnitPath);
        Assert.Equal("9090", port.Value);
        Assert.Equal("user-2", port.SetBy);
        Assert.Equal("node main.js", Assert.Single(rows, r => r.Field == SpecOverrideFields.StartCommand).Value);
    }

    /// <summary>
    /// Two first saves of the same field: both looked, both found nothing, both inserted, and the
    /// loser hit the unique index and answered 500 (plan item 1.30, the open finding of 1.24). The
    /// competing row is committed through another context between this save's look and its insert.
    /// </summary>
    [Fact]
    public async Task AFirstSaveThatLosesTheRaceToInsert_BecomesAnUpdate_AndTheLastWriterWins()
    {
        var race = new CompetingInsert(_connection, _project.Id, "api", SpecOverrideFields.Port, "9090", "user-1");
        await using var racingDb = new DeployAIDbContext(new DbContextOptionsBuilder<DeployAIDbContext>()
            .UseSqlite(_connection).AddInterceptors(race).Options);

        var item = await new SpecOverrideService(racingDb, _detection.Object, new FixedTime(Now))
            .SetAsync(_project, "api", SpecOverrideFields.Port, "8080", "user-2", null, CancellationToken.None);

        Assert.True(race.Fired);
        var row = Assert.Single(await _db.SpecOverrides.AsNoTracking().ToListAsync());
        Assert.Equal("8080", row.Value);
        Assert.Equal("user-2", row.SetBy);
        Assert.Equal(PortFingerprint(), row.EvidenceFingerprint);
        Assert.Equal("8080", item.Value);
    }

    [Fact]
    public async Task AFailedInsert_ThatNoCompetingRowExplains_IsRethrown()
    {
        await using var failingDb = new DeployAIDbContext(new DbContextOptionsBuilder<DeployAIDbContext>()
            .UseSqlite(_connection).AddInterceptors(new FailingInsert()).Options);

        await Assert.ThrowsAsync<DbUpdateException>(() =>
            new SpecOverrideService(failingDb, _detection.Object, new FixedTime(Now))
                .SetAsync(_project, "api", SpecOverrideFields.Port, "8080", "user-2", null, CancellationToken.None));

        Assert.Empty(await _db.SpecOverrides.AsNoTracking().ToListAsync());
    }

    [Theory]
    [InlineData(SpecOverrideFields.Port, "0")]
    [InlineData(SpecOverrideFields.Port, "70000")]
    [InlineData(SpecOverrideFields.Port, "eighty")]
    [InlineData(SpecOverrideFields.Role, "database")]
    [InlineData(SpecOverrideFields.Deploy, "maybe")]
    [InlineData("colour", "blue")]
    [InlineData(SpecOverrideFields.StartCommand, "   ")]
    public async Task AnInvalidChoice_IsRefused_AndNothingIsStored(string field, string value)
    {
        var ex = await Assert.ThrowsAsync<DeployAIException>(() =>
            Service().SetAsync(_project, "api", field, value, "user-1", null, CancellationToken.None));

        Assert.Equal("invalid_override", ex.ErrorCode);
        Assert.Empty(await _db.SpecOverrides.ToListAsync());
    }

    [Fact]
    public async Task APathThatClimbsOutOfTheRepository_IsRefused()
    {
        var ex = await Assert.ThrowsAsync<DeployAIException>(() =>
            Service().SetAsync(_project, "api/../../etc", SpecOverrideFields.Port, "8080", "user-1", null, CancellationToken.None));

        Assert.Equal("invalid_override", ex.ErrorCode);
        Assert.Empty(await _db.SpecOverrides.ToListAsync());
    }

    [Fact]
    public async Task AUnitDetectionDoesNotKnow_IsNotFound_ByName()
    {
        var ex = await Assert.ThrowsAsync<DeployAIException>(() =>
            Service().SetAsync(_project, "worker", SpecOverrideFields.Port, "8080", "user-1", null, CancellationToken.None));

        Assert.Equal("unit_not_found", ex.ErrorCode);
        Assert.Contains("worker", ex.Message);
        Assert.Empty(await _db.SpecOverrides.ToListAsync());
    }

    [Fact]
    public async Task AUnitThatDoesNotDeploy_IsStored_AgainstNoEvidence()
    {
        await Service().SetAsync(_project, "tools", SpecOverrideFields.Deploy, "true", "user-1", null, CancellationToken.None);

        var row = await _db.SpecOverrides.AsNoTracking().SingleAsync();
        Assert.Equal("tools", row.UnitPath);
        Assert.Equal(EvidenceFingerprint.Compute([]), row.EvidenceFingerprint);
    }

    [Fact]
    public async Task WhenDetectionCannotReadTheRepository_TheChoiceIsRefused_AndNothingIsStored()
    {
        _raw = null;

        var ex = await Assert.ThrowsAsync<DeployAIException>(() =>
            Service().SetAsync(_project, "api", SpecOverrideFields.Port, "8080", "user-1", null, CancellationToken.None));

        Assert.Equal("detection_unavailable", ex.ErrorCode);
        Assert.Contains("GitHub is down", ex.Message);
        Assert.Empty(await _db.SpecOverrides.ToListAsync());
    }

    [Fact]
    public async Task AnInconclusiveRunThatDidNotSeeTheUnit_IsUnavailable_NotUnitNotFound()
    {
        // "Could not look" is not "found nothing": a run that could not read the repository's manifests
        // has no business telling the user their unit does not exist.
        _raw = Raw() with { Units = [], Deployables = [], IsInconclusive = true, InconclusiveReasons = ["the tree was truncated"] };

        var ex = await Assert.ThrowsAsync<DeployAIException>(() =>
            Service().SetAsync(_project, "api", SpecOverrideFields.Port, "8080", "user-1", null, CancellationToken.None));

        Assert.Equal("detection_unavailable", ex.ErrorCode);
        Assert.Empty(await _db.SpecOverrides.ToListAsync());
    }

    [Fact]
    public async Task AChoiceForAUnitSetNotToDeploy_IsFingerprintedAgainstWhatTheRepositorySays()
    {
        // The applied result has no deployable for a unit the user chose not to deploy, so a port chosen
        // for it used to be fingerprinted against nothing — and read "repository changed" the moment the
        // unit deployed again, though nothing in the repository had moved.
        await Service().SetAsync(_project, "api", SpecOverrideFields.Deploy, "false", "user-1", null, CancellationToken.None);
        _db.ChangeTracker.Clear();

        await Service().SetAsync(_project, "api", SpecOverrideFields.Port, "8080", "user-1", null, CancellationToken.None);

        var row = await _db.SpecOverrides.AsNoTracking().SingleAsync(o => o.Field == SpecOverrideFields.Port);
        Assert.Equal(PortFingerprint(), row.EvidenceFingerprint);

        await Service().DeleteAsync(_project, "api", SpecOverrideFields.Deploy, CancellationToken.None);
        _db.ChangeTracker.Clear();
        var item = Assert.Single(await Service().ListAsync(_project, null, CancellationToken.None));
        Assert.True(item.StillApplies);
        Assert.False(item.RepositoryChangedSinceChosen);
    }

    // ---- list -------------------------------------------------------------------------------

    private async Task StoreAsync(string unit, string field, string value, string fingerprint)
    {
        _db.SpecOverrides.Add(new ProjectSpecOverride
        {
            Id = Guid.NewGuid(),
            ProjectId = _project.Id,
            UnitPath = unit,
            Field = field,
            Value = value,
            EvidenceFingerprint = fingerprint,
            SetBy = "user-1",
            SetAt = Now.AddDays(-1),
        });
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
    }

    [Fact]
    public async Task List_SaysUnchanged_WhenTheEvidenceIsWhatTheUserChoseAgainst()
    {
        await StoreAsync("api", SpecOverrideFields.Port, "8080", PortFingerprint());

        var item = Assert.Single(await Service().ListAsync(_project, null, CancellationToken.None));

        Assert.Equal("api", item.UnitPath);
        Assert.Equal(SpecOverrideFields.Port, item.Field);
        Assert.Equal("8080", item.Value);
        Assert.Equal("user-1", item.SetBy);
        Assert.Equal(Now.AddDays(-1), item.SetAt);
        Assert.False(item.RepositoryChangedSinceChosen);
        Assert.True(item.StillApplies);
        Assert.Equal(DetectionStatus.UserSet, item.Status);
        Assert.Equal(["listen(3000)"], item.Evidence.Select(e => e.Fact));
        Assert.Null(item.NotAppliedReason);
        Assert.Null(item.DetectionUnavailableReason);
    }

    [Fact]
    public async Task List_SaysTheRepositoryChanged_WhenTheEvidenceMoved()
    {
        await StoreAsync("api", SpecOverrideFields.Port, "8080", PortFingerprint("listen(3000)"));
        _raw = Raw(listen: "listen(process.env.PORT ?? 4000)");

        var item = Assert.Single(await Service().ListAsync(_project, null, CancellationToken.None));

        Assert.True(item.RepositoryChangedSinceChosen);
        Assert.True(item.StillApplies);
        Assert.Equal(["listen(process.env.PORT ?? 4000)"], item.Evidence.Select(e => e.Fact));
    }

    [Fact]
    public async Task List_AfterSet_ReadsUnchanged_ForEveryKindOfField()
    {
        // Set fingerprints the raw detection; list reads the applied one. Role and deploy carry no
        // evidence of their own, and must not read "changed" the moment they are stored either.
        await Service().SetAsync(_project, "api", SpecOverrideFields.Role, "worker", "user-1", null, CancellationToken.None);
        await Service().SetAsync(_project, "api", SpecOverrideFields.Deploy, "true", "user-1", null, CancellationToken.None);
        await Service().SetAsync(_project, "api", SpecOverrideFields.Framework, "fastify", "user-1", null, CancellationToken.None);
        _db.ChangeTracker.Clear();

        var items = await Service().ListAsync(_project, null, CancellationToken.None);

        Assert.Equal(3, items.Count);
        Assert.All(items, i =>
        {
            Assert.False(i.RepositoryChangedSinceChosen);
            Assert.True(i.StillApplies);
            Assert.Equal(DetectionStatus.UserSet, i.Status);
        });
    }

    [Fact]
    public async Task List_SaysAChoiceForAUnitThatIsGone_NoLongerApplies_AndWhy()
    {
        await StoreAsync("web", SpecOverrideFields.Port, "8080", PortFingerprint());

        var item = Assert.Single(await Service().ListAsync(_project, null, CancellationToken.None));

        Assert.False(item.StillApplies);
        Assert.Contains("no longer in the repository", item.NotAppliedReason);
        Assert.Null(item.Status);
    }

    [Fact]
    public async Task List_WhenDetectionCannotRead_DoesNotClaimUnchanged()
    {
        await StoreAsync("api", SpecOverrideFields.Port, "8080", PortFingerprint());
        _raw = null;

        var item = Assert.Single(await Service().ListAsync(_project, null, CancellationToken.None));

        Assert.Equal("8080", item.Value);
        Assert.Null(item.RepositoryChangedSinceChosen);
        Assert.Null(item.StillApplies);
        Assert.Contains("GitHub is down", item.DetectionUnavailableReason);
    }

    [Fact]
    public async Task List_WhenAnInconclusiveRunDidNotSeeTheUnit_SaysItCouldNotLook_NotThatTheUnitIsGone()
    {
        // Set refuses this case as detection_unavailable; list used to tell the user their app was
        // "no longer in the repository" when DeployAI simply could not see it.
        await StoreAsync("api", SpecOverrideFields.Port, "8080", PortFingerprint());
        _raw = Raw() with { Units = [], Deployables = [], IsInconclusive = true, InconclusiveReasons = ["the tree was truncated"] };

        var item = Assert.Single(await Service().ListAsync(_project, null, CancellationToken.None));

        Assert.Null(item.StillApplies);
        Assert.Null(item.RepositoryChangedSinceChosen);
        Assert.Null(item.NotAppliedReason);
        Assert.Contains("the tree was truncated", item.DetectionUnavailableReason);
    }

    [Fact]
    public async Task List_WhenAnInconclusiveRunSawTheUnit_ButNotThatItDeploys_SaysItCouldNotLook()
    {
        await StoreAsync("tools", SpecOverrideFields.Port, "8080", PortFingerprint());
        _raw = Raw() with { IsInconclusive = true, InconclusiveReasons = ["tools/package.json could not be read"] };

        var item = Assert.Single(await Service().ListAsync(_project, null, CancellationToken.None));

        Assert.Null(item.StillApplies);
        Assert.Null(item.RepositoryChangedSinceChosen);
        Assert.Contains("could not be read", item.DetectionUnavailableReason);
    }

    [Fact]
    public async Task List_ANotToDeployChoice_OnAUnitThatDoesNotDeployAnyway_StillApplies()
    {
        // Apply accepts this silently because the result already agrees; it is not a choice that
        // "did not take effect".
        await StoreAsync("tools", SpecOverrideFields.Deploy, "false", EvidenceFingerprint.Compute([]));

        var item = Assert.Single(await Service().ListAsync(_project, null, CancellationToken.None));

        Assert.True(item.StillApplies);
        Assert.False(item.RepositoryChangedSinceChosen);
        Assert.Null(item.NotAppliedReason);
        Assert.Null(item.DetectionUnavailableReason);
    }

    [Fact]
    public async Task List_WithNothingStored_DoesNotDetect()
    {
        Assert.Empty(await Service().ListAsync(_project, null, CancellationToken.None));
        _detection.Verify(d => d.DetectAsync(It.IsAny<Project>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ---- delete -----------------------------------------------------------------------------

    [Fact]
    public async Task Delete_RemovesTheOneRow()
    {
        await StoreAsync("api", SpecOverrideFields.Port, "8080", PortFingerprint());
        await StoreAsync("api", SpecOverrideFields.StartCommand, "node main.js", PortFingerprint());

        await Service().DeleteAsync(_project, "./api", SpecOverrideFields.Port, CancellationToken.None);

        var left = Assert.Single(await _db.SpecOverrides.AsNoTracking().ToListAsync());
        Assert.Equal(SpecOverrideFields.StartCommand, left.Field);
    }

    [Fact]
    public async Task Delete_OfAChoiceThatIsNotStored_IsNotFound()
    {
        var ex = await Assert.ThrowsAsync<DeployAIException>(() =>
            Service().DeleteAsync(_project, "api", SpecOverrideFields.Port, CancellationToken.None));

        Assert.Equal("override_not_found", ex.ErrorCode);
    }

    // ---- questions answered through their alternatives (plan item 1.42) ---------------------

    private static Evidence NgEv(string fact) => new("web/angular.json", fact, "test", EvidenceTiers.ExplicitConfig);

    private static readonly Ambiguity AngularQuestion = new(
        SpecOverrideFields.AngularProject, "web", ["admin", "shop"], "two Angular applications",
        new Dictionary<string, IReadOnlyList<CandidateValue>>
        {
            ["admin"] =
            [
                new("web", SpecOverrideFields.OutputDirectory, "web/dist/admin/browser", NgEv("project 'admin' builds to dist/admin")),
                new("web", SpecOverrideFields.BuildCommand, "ng build admin", NgEv("project 'admin' is an application")),
            ],
            ["shop"] =
            [
                new("web", SpecOverrideFields.OutputDirectory, "web/dist/shop/browser", NgEv("project 'shop' builds to dist/shop")),
                new("web", SpecOverrideFields.BuildCommand, "ng build shop", NgEv("project 'shop' is an application")),
            ],
        });

    private static readonly Ambiguity SolutionQuestion = new(
        SpecOverrideFields.Solution, "", ["a/A.sln", "b/B.sln"], "both list shared/Domain",
        new Dictionary<string, IReadOnlyList<CandidateValue>>
        {
            ["a/A.sln"] = [new("tools", CandidateValue.WorkspaceRootField, "a", NgEv("a"))],
            ["b/B.sln"] = [new("tools", CandidateValue.WorkspaceRootField, "b", NgEv("b"))],
        });

    /// <summary>The chosen candidate's evidence alone: an edit to another candidate is not a change to this choice.</summary>
    private static string QuestionFingerprint(Ambiguity question, string chosen) =>
        EvidenceFingerprint.Compute(question.Alternatives![chosen].Select(v => v.Evidence));

    private static DetectionResult WithQuestions() => Raw() with
    {
        Units = [UnitAt("api"), UnitAt("tools"), UnitAt("web")],
        Deployables = [Api(), Api() with { AppRoot = "web", Role = UnitRole.Website }],
        Ambiguities = [AngularQuestion, SolutionQuestion],
    };

    [Fact]
    public async Task AnAngularProjectChoice_IsStored_AgainstTheQuestionsEvidence()
    {
        _raw = WithQuestions();

        var item = await Service().SetAsync(_project, "web", SpecOverrideFields.AngularProject, "admin", "user-1", null, CancellationToken.None);

        var row = await _db.SpecOverrides.AsNoTracking().SingleAsync();
        Assert.Equal((SpecOverrideFields.AngularProject, "web", "admin"), (row.Field, row.UnitPath, row.Value));
        Assert.Equal(QuestionFingerprint(AngularQuestion, "admin"), row.EvidenceFingerprint);
        Assert.Contains(item.Evidence, e => e.Fact == "project 'admin' builds to dist/admin");
        Assert.DoesNotContain(item.Evidence, e => e.Fact.Contains("shop", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnAngularProjectChoice_ThatIsNotOneOfTheQuestionsCandidates_IsRefused()
    {
        _raw = WithQuestions();

        var ex = await Assert.ThrowsAsync<DeployAIException>(() =>
            Service().SetAsync(_project, "web", SpecOverrideFields.AngularProject, "storefront", "user-1", null, CancellationToken.None));

        Assert.Equal("invalid_override", ex.ErrorCode);
        Assert.Contains("admin", ex.Message);
        Assert.Contains("shop", ex.Message);
        Assert.Empty(await _db.SpecOverrides.ToListAsync());
    }

    [Fact]
    public async Task ASolutionChoice_IsStoredOnTheQuestionsPath_EvenWhereThereIsNoUnit()
    {
        // The overlapping-solution question sits on the folder the solutions share, which need not be a
        // unit of its own: the repository root here.
        _raw = WithQuestions();

        await Service().SetAsync(_project, "", SpecOverrideFields.Solution, "b/B.sln", "user-1", null, CancellationToken.None);

        var row = await _db.SpecOverrides.AsNoTracking().SingleAsync();
        Assert.Equal(("", "b/B.sln"), (row.UnitPath, row.Value));
        Assert.Equal(QuestionFingerprint(SolutionQuestion, "b/B.sln"), row.EvidenceFingerprint);
    }

    [Fact]
    public async Task List_AfterAngularProjectAndSolutionChoices_ReadsBothApplied_AndUnchanged()
    {
        _raw = WithQuestions();
        await Service().SetAsync(_project, "web", SpecOverrideFields.AngularProject, "shop", "user-1", null, CancellationToken.None);
        await Service().SetAsync(_project, "", SpecOverrideFields.Solution, "a/A.sln", "user-1", null, CancellationToken.None);
        _db.ChangeTracker.Clear();

        var items = await Service().ListAsync(_project, null, CancellationToken.None);

        Assert.Equal(2, items.Count);
        Assert.All(items, i =>
        {
            Assert.True(i.StillApplies, i.NotAppliedReason);
            Assert.False(i.RepositoryChangedSinceChosen);
            Assert.Equal(DetectionStatus.UserSet, i.Status);
            Assert.NotEmpty(i.Evidence);
        });
    }

    [Fact]
    public async Task List_AfterAnEditToAnApplicationNotChosen_ReadsTheChoiceUnchanged()
    {
        _raw = WithQuestions();
        await Service().SetAsync(_project, "web", SpecOverrideFields.AngularProject, "admin", "user-1", null, CancellationToken.None);
        _db.ChangeTracker.Clear();
        var shopEdited = AngularQuestion with
        {
            Alternatives = new Dictionary<string, IReadOnlyList<CandidateValue>>(AngularQuestion.Alternatives!)
            {
                ["shop"] = [new("web", SpecOverrideFields.OutputDirectory, "web/build/shop", NgEv("project 'shop' builds to build/shop"))],
            },
        };
        _raw = WithQuestions() with { Ambiguities = [shopEdited, SolutionQuestion] };

        var item = Assert.Single(await Service().ListAsync(_project, null, CancellationToken.None));

        Assert.True(item.StillApplies, item.NotAppliedReason);
        Assert.False(item.RepositoryChangedSinceChosen);
    }

    /// <summary>Commits the competing writer's row the first time this context is about to insert one.</summary>
    private sealed class CompetingInsert(
        SqliteConnection connection, Guid projectId, string unit, string field, string value, string setBy)
        : SaveChangesInterceptor
    {
        public bool Fired { get; private set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!Fired && eventData.Context!.ChangeTracker.Entries<ProjectSpecOverride>().Any(e => e.State == EntityState.Added))
            {
                Fired = true;
                await using var other = new DeployAIDbContext(
                    new DbContextOptionsBuilder<DeployAIDbContext>().UseSqlite(connection).Options);
                other.SpecOverrides.Add(new ProjectSpecOverride
                {
                    Id = Guid.NewGuid(),
                    ProjectId = projectId,
                    UnitPath = unit,
                    Field = field,
                    Value = value,
                    EvidenceFingerprint = "other",
                    SetBy = setBy,
                    SetAt = Now,
                });
                await other.SaveChangesAsync(cancellationToken);
            }

            return result;
        }
    }

    /// <summary>Fails every save the way a database would, with no competing row to explain it.</summary>
    private sealed class FailingInsert : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
            throw new DbUpdateException("constraint failed");
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
