using DeployAI.Api.Services.Detection;
using DeployAI.Core.Detection;
using DeployAI.Data;
using DeployAI.Data.Entities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Microsoft.Extensions.Logging.Abstractions;

namespace DeployAI.Tests.Detection;

/// <summary>
/// The (repo, sha) cache of repository snapshots (DD-1, DD-2), against a real relational database so
/// the unique index on the key is the one production has.
/// </summary>
/// <remarks>
/// A commit's tree never changes, so a stored snapshot is the answer for that commit forever. That
/// cuts both ways: a stored row that cannot be read back must be a miss (re-read, never "the
/// repository is empty"), and a detection result is only an answer for the pipeline version that
/// produced it.
/// </remarks>
public class EfRepositorySnapshotStoreTests : IAsyncLifetime
{
    private const string Sha = SnapshotFixture.DefaultSha;
    private static readonly DateTimeOffset Now = new(2026, 12, 8, 18, 0, 0, TimeSpan.Zero);

    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly FixedClock _clock = new(Now);

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    public async Task InitializeAsync()
    {
        await _connection.OpenAsync();
        await using var db = NewContext();
        await db.Database.EnsureCreatedAsync();
    }

    public async Task DisposeAsync() => await _connection.DisposeAsync();

    private DbContextOptions<DeployAIDbContext> Options(params IInterceptor[] interceptors) =>
        new DbContextOptionsBuilder<DeployAIDbContext>()
            .UseSqlite(_connection)
            .ReplaceService<IModelCustomizer, SqliteDateTimeOffsetCustomizer>()
            .AddInterceptors(interceptors)
            // Each ReplaceService/interceptor combination builds its own EF service provider; once the
            // whole suite has built twenty, EF throws this warning and every test here fails, though
            // each passes alone. The count grows with every sqlite-backed test added elsewhere.
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options;

    /// <summary>
    /// SQLite has no date type, and EF Core's SQLite provider refuses to translate a comparison or
    /// ORDER BY on <see cref="DateTimeOffset"/> stored as text, which retention's
    /// <c>LastUsedAt &lt; cutoff</c> needs. Stored as UTC ticks here it compares as a number; PostgreSQL
    /// compares <c>timestamptz</c> natively, so production needs no such converter.
    /// </summary>
    private sealed class SqliteDateTimeOffsetCustomizer(ModelCustomizerDependencies dependencies)
        : RelationalModelCustomizer(dependencies)
    {
        public override void Customize(ModelBuilder modelBuilder, DbContext context)
        {
            base.Customize(modelBuilder, context);
            foreach (var property in modelBuilder.Model.GetEntityTypes().SelectMany(t => t.GetProperties()))
            {
                if (property.ClrType == typeof(DateTimeOffset))
                    property.SetValueConverter(new ValueConverter<DateTimeOffset, long>(
                        v => v.UtcTicks, v => new DateTimeOffset(v, TimeSpan.Zero)));
                else if (property.ClrType == typeof(DateTimeOffset?))
                    property.SetValueConverter(new ValueConverter<DateTimeOffset?, long?>(
                        v => v.HasValue ? v.Value.UtcTicks : null,
                        v => v.HasValue ? new DateTimeOffset(v.Value, TimeSpan.Zero) : null));
            }
        }
    }

    private DeployAIDbContext NewContext() => new(Options());

    private EfRepositorySnapshotStore Store(params IInterceptor[] interceptors) =>
        new(Options(interceptors), NullLogger<EfRepositorySnapshotStore>.Instance, _clock);

    private static RepositorySnapshot Sample(string ownerAndRepo = "Acme/Shop") =>
        SnapshotFixture.Repo(ownerAndRepo)
            .At(Sha)
            .File("web/package.json", """{"name":"web","scripts":{"build":"vite build"}}""")
            .File("api/Api.csproj", "<Project Sdk=\"Microsoft.NET.Sdk.Web\" />")
            .Path("web/src/main.ts", 120)
            .Dir("docs")
            .Submodule("libs/shared")
            .Unreadable("web/logo.png", UnreadableReason.Binary, "not utf-8")
            .Unreadable("data/huge.json", UnreadableReason.TooLarge)
            .Truncated("vendor")
            .Requests(3)
            .Build();

    private static DetectionResult Result(int pipelineVersion, string reason = "tree truncated under vendor") =>
        new(Sha, pipelineVersion, [], [], [], [], [], IsInconclusive: true, InconclusiveReasons: [reason]);

    // ---- snapshots --------------------------------------------------------------------------

    [Fact]
    public async Task SavedSnapshot_IsFoundAgain_WithEveryPathFileAndUnreadableEntry()
    {
        var snapshot = Sample();

        await Store().SaveAsync(snapshot, CancellationToken.None);
        var found = await Store().FindAsync("Acme", "Shop", Sha, CancellationToken.None);

        Assert.NotNull(found);
        Assert.Equal(snapshot.CommitSha, found!.CommitSha);
        Assert.Equal(snapshot.Tree.Entries, found.Tree.Entries);
        Assert.Equal(snapshot.Unreadable, found.Unreadable);
        Assert.Equal(snapshot.Files.OrderBy(f => f.Key), found.Files.OrderBy(f => f.Key));
        Assert.True(found.Truncated);
        Assert.Equal(3, found.RequestsSpent);
        Assert.Equal(snapshot.TakenAt, found.TakenAt);
        Assert.Equal(DetectionJson.SerializeSnapshot(snapshot), DetectionJson.SerializeSnapshot(found));
        // What could not be seen stays unseeable: the cached copy must not harden into "absent".
        Assert.Equal(PathState.Unreadable, found.Lookup("libs/shared/package.json"));
        Assert.Equal(PathState.Unreadable, found.Lookup("vendor/x/package.json"));
    }

    [Fact]
    public async Task SavedSnapshot_IsOneRow_KeyedOnTheLowercasedRepoAndSha()
    {
        await Store().SaveAsync(Sample() with { CommitSha = Sha.ToUpperInvariant() }, CancellationToken.None);

        await using var db = NewContext();
        var row = await db.RepositorySnapshots.AsNoTracking().SingleAsync();
        Assert.Equal("acme/shop", row.RepoFullName);
        Assert.Equal(Sha, row.CommitSha);
        Assert.Equal("main", row.RequestedRef);
        Assert.True(row.Truncated);
        Assert.Equal(3, row.RequestsSpent);
        Assert.Equal(Now, row.CreatedAt);
    }

    [Theory]
    [InlineData("acme", "shop")]
    [InlineData("ACME", "SHOP")]
    [InlineData("Acme", "Shop")]
    public async Task RepoName_IsMatchedWhateverItsCase(string owner, string repo)
    {
        // GitHub resolves Acme/Shop and acme/shop to one repository; a cache keyed on the name as
        // typed would read the same commit twice.
        await Store().SaveAsync(Sample("Acme/Shop"), CancellationToken.None);

        Assert.NotNull(await Store().FindAsync(owner, repo, Sha, CancellationToken.None));
        Assert.NotNull(await Store().FindAsync(owner, repo, Sha.ToUpperInvariant(), CancellationToken.None));
    }

    [Fact]
    public async Task UnknownCommitOrRepo_IsAMiss()
    {
        await Store().SaveAsync(Sample(), CancellationToken.None);

        Assert.Null(await Store().FindAsync("acme", "shop", "ffffffffffffffffffffffffffffffffffffffff", CancellationToken.None));
        Assert.Null(await Store().FindAsync("acme", "other", Sha, CancellationToken.None));
    }

    [Fact]
    public async Task Find_BumpsLastUsedAt()
    {
        await Store().SaveAsync(Sample(), CancellationToken.None);
        _clock.Now = Now.AddHours(5);

        await Store().FindAsync("acme", "shop", Sha, CancellationToken.None);

        await using var db = NewContext();
        var row = await db.RepositorySnapshots.AsNoTracking().SingleAsync();
        Assert.Equal(Now, row.CreatedAt);
        Assert.Equal(Now.AddHours(5), row.LastUsedAt);
    }

    [Fact]
    public async Task SavingTheSameCommitTwice_DoesNotThrow_AndLeavesOneRow()
    {
        await Store().SaveAsync(Sample(), CancellationToken.None);
        await Store().SaveAsync(Sample(), CancellationToken.None);

        await using var db = NewContext();
        Assert.Equal(1, await db.RepositorySnapshots.CountAsync());
        Assert.NotNull(await Store().FindAsync("acme", "shop", Sha, CancellationToken.None));
    }

    [Fact]
    public async Task AConcurrentScanInsertingTheSameCommitFirst_IsNotAnError()
    {
        // Two scans of one commit both miss, both read GitHub, both save: the second insert hits the
        // unique index. The snapshot it carries is the same one already stored, so that is success.
        var race = new InsertsTheSameRowFirst(Options());

        await Store(race).SaveAsync(Sample(), CancellationToken.None);

        Assert.True(race.Fired);
        await using var db = NewContext();
        Assert.Equal(1, await db.RepositorySnapshots.CountAsync());
        Assert.NotNull(await Store().FindAsync("acme", "shop", Sha, CancellationToken.None));
    }

    [Fact]
    public async Task AFailedInsertThatWasNotARace_IsNotSwallowed()
    {
        // Only a concurrent scan storing the same commit first is success. Any other refused write — a
        // value too long for a Postgres column, a constraint added later — would otherwise be dropped
        // silently on every scan, and that repository would miss the cache forever with nothing logged.
        var refuse = new RefusesTheInsert();

        await Assert.ThrowsAsync<DbUpdateException>(() => Store(refuse).SaveAsync(Sample(), CancellationToken.None));

        await using var db = NewContext();
        Assert.Equal(0, await db.RepositorySnapshots.CountAsync());
    }

    [Theory]
    [InlineData("{not json")]
    [InlineData("{}")]
    [InlineData("""{"owner":"acme","repo":"shop","commitSha":"0123456789abcdef0123456789abcdef01234567"}""")]
    public async Task UnreadableStoredSnapshot_IsAMiss_AndTheNextSaveReplacesIt(string json)
    {
        await using (var db = NewContext())
        {
            db.RepositorySnapshots.Add(Row("acme/shop", Sha, json));
            await db.SaveChangesAsync();
        }

        Assert.Null(await Store().FindAsync("acme", "shop", Sha, CancellationToken.None));

        // Otherwise the unique index would keep the broken row forever and every scan of this
        // commit would go back to GitHub.
        await Store().SaveAsync(Sample(), CancellationToken.None);
        Assert.NotNull(await Store().FindAsync("acme", "shop", Sha, CancellationToken.None));
    }

    // ---- detection results ------------------------------------------------------------------

    [Fact]
    public async Task DetectionResult_IsReturnedOnlyForThePipelineVersionThatProducedIt()
    {
        await Store().SaveAsync(Sample(), CancellationToken.None);
        await Store().SaveDetectionAsync("Acme", "Shop", Sha, Result(2), CancellationToken.None);

        var current = await Store().FindDetectionAsync("acme", "shop", Sha, 2, CancellationToken.None);
        Assert.NotNull(current);
        Assert.Equal(2, current!.PipelineVersion);
        Assert.Equal(["tree truncated under vendor"], current.InconclusiveReasons);

        Assert.Null(await Store().FindDetectionAsync("acme", "shop", Sha, 1, CancellationToken.None));
        Assert.Null(await Store().FindDetectionAsync("acme", "shop", Sha, 3, CancellationToken.None));
    }

    [Fact]
    public async Task DetectionResult_FromANewerPipeline_ReplacesTheOlderOne()
    {
        await Store().SaveAsync(Sample(), CancellationToken.None);
        await Store().SaveDetectionAsync("acme", "shop", Sha, Result(1, "old"), CancellationToken.None);
        await Store().SaveDetectionAsync("acme", "shop", Sha, Result(2, "new"), CancellationToken.None);

        Assert.Null(await Store().FindDetectionAsync("acme", "shop", Sha, 1, CancellationToken.None));
        Assert.Equal(["new"], (await Store().FindDetectionAsync("acme", "shop", Sha, 2, CancellationToken.None))!.InconclusiveReasons);
    }

    [Fact]
    public async Task DetectionResult_ForACommitWithNoSnapshot_IsNotStored()
    {
        await Store().SaveDetectionAsync("acme", "shop", Sha, Result(1), CancellationToken.None);

        await using var db = NewContext();
        Assert.Equal(0, await db.RepositorySnapshots.CountAsync());
        Assert.Null(await Store().FindDetectionAsync("acme", "shop", Sha, 1, CancellationToken.None));
    }

    [Fact]
    public async Task DetectionResult_ShapedByOverrides_IsRefused_AndNothingIsStored()
    {
        // Overrides belong to one project; this cache is keyed by (repo, sha) and shared by every
        // project on that repository. A result carrying one project's choices, stored here, would be
        // served to another project as what the repository says.
        await Store().SaveAsync(Sample(), CancellationToken.None);
        var shaped = Result(1) with
        {
            OverridesApplied =
            [
                new SpecOverride("web", SpecOverrideFields.Port, "8080", "fp", "user-1", Now),
            ],
        };

        var ex = await Assert.ThrowsAsync<ArgumentException>(
            () => Store().SaveDetectionAsync("acme", "shop", Sha, shaped, CancellationToken.None));

        Assert.Equal("result", ex.ParamName);
        Assert.Null(await Store().FindDetectionAsync("acme", "shop", Sha, 1, CancellationToken.None));
        await using var db = NewContext();
        var row = await db.RepositorySnapshots.AsNoTracking().SingleAsync();
        Assert.Null(row.DetectionResultJson);
        Assert.Null(row.DetectionPipelineVersion);
    }

    [Fact]
    public async Task StoringASnapshot_WritesNoProjectOrDeployTargetRows()
    {
        await Store().SaveAsync(Sample(), CancellationToken.None);
        await Store().SaveDetectionAsync("acme", "shop", Sha, Result(1), CancellationToken.None);
        await Store().FindAsync("acme", "shop", Sha, CancellationToken.None);

        await using var db = NewContext();
        Assert.Equal(0, await db.Projects.CountAsync());
        Assert.Equal(0, await db.DeployTargets.CountAsync());
    }

    // ---- retention ----------------------------------------------------------------------------

    [Fact]
    public async Task Prune_DeletesRowsUnusedSinceTheCutoff_KeepsTheRest_AndCountsWhatWent()
    {
        await using (var db = NewContext())
        {
            db.RepositorySnapshots.AddRange(
                Aged("acme/stale-1", Now.AddDays(-31)),
                Aged("acme/stale-2", Now.AddDays(-45)),
                Aged("acme/recent", Now.AddDays(-29)),
                Aged("acme/today", Now));
            await db.SaveChangesAsync();
        }

        var pruned = await Store().PruneAsync(Now - RepositorySnapshotRetention.Unused, CancellationToken.None);

        Assert.Equal(2, pruned);
        await using var check = NewContext();
        var left = await check.RepositorySnapshots.AsNoTracking().Select(r => r.RepoFullName).ToListAsync();
        Assert.Equal(["acme/recent", "acme/today"], left.OrderBy(r => r, StringComparer.Ordinal));
    }

    [Fact]
    public async Task Prune_DeletesEveryStaleRow_AcrossMoreThanOneBatch()
    {
        // 1,201 rows is two full batches of 500 and a short one: a loop that stopped after one batch,
        // or on the first full one, would leave rows behind for the next sweep to find.
        await using (var db = NewContext())
        {
            for (var i = 0; i < 1201; i++)
                db.RepositorySnapshots.Add(Aged($"acme/stale-{i}", Now.AddDays(-31).AddMinutes(-i)));
            db.RepositorySnapshots.Add(Aged("acme/kept", Now.AddDays(-1)));
            await db.SaveChangesAsync();
        }

        var pruned = await Store().PruneAsync(Now - RepositorySnapshotRetention.Unused, CancellationToken.None);

        Assert.Equal(1201, pruned);
        await using var check = NewContext();
        Assert.Equal("acme/kept", (await check.RepositorySnapshots.AsNoTracking().SingleAsync()).RepoFullName);
    }

    [Fact]
    public async Task Prune_KeepsASnapshotThatWasReadSinceItWasSaved()
    {
        // Retention is by last use, not by age: a commit saved long ago and rolled back to yesterday
        // is exactly the one the cache is for.
        _clock.Now = Now.AddDays(-60);
        await Store().SaveAsync(Sample(), CancellationToken.None);
        _clock.Now = Now.AddDays(-1);
        Assert.NotNull(await Store().FindAsync("acme", "shop", Sha, CancellationToken.None));
        _clock.Now = Now;

        var pruned = await Store().PruneAsync(Now - RepositorySnapshotRetention.Unused, CancellationToken.None);

        Assert.Equal(0, pruned);
        Assert.NotNull(await Store().FindAsync("acme", "shop", Sha, CancellationToken.None));
    }

    [Fact]
    public void Retention_IsThirtyDays()
    {
        Assert.Equal(TimeSpan.FromDays(30), RepositorySnapshotRetention.Unused);
    }

    private RepositorySnapshotRecord Aged(string repo, DateTimeOffset lastUsedAt)
    {
        var row = Row(repo, Sha, "{}");
        row.CreatedAt = lastUsedAt;
        row.LastUsedAt = lastUsedAt;
        return row;
    }

    private RepositorySnapshotRecord Row(string repo, string sha, string json) => new()
    {
        Id = Guid.NewGuid(),
        RepoFullName = repo,
        CommitSha = sha,
        RequestedRef = "main",
        SnapshotJson = json,
        CreatedAt = Now,
        LastUsedAt = Now,
    };

    /// <summary>A database that refuses the insert for a reason of its own; nothing else stored the row.</summary>
    private sealed class RefusesTheInsert : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
            throw new DbUpdateException("value too long for type character varying(255)");
    }

    /// <summary>
    /// Stands in for the other scan: just before the store's insert reaches the database, a second
    /// context inserts the same (repo, sha). Fires once.
    /// </summary>
    private sealed class InsertsTheSameRowFirst(DbContextOptions<DeployAIDbContext> options) : SaveChangesInterceptor
    {
        public bool Fired { get; private set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var added = eventData.Context!.ChangeTracker.Entries<RepositorySnapshotRecord>()
                .FirstOrDefault(e => e.State == EntityState.Added);
            if (!Fired && added is not null)
            {
                Fired = true;
                await using var other = new DeployAIDbContext(options);
                other.RepositorySnapshots.Add(new RepositorySnapshotRecord
                {
                    Id = Guid.NewGuid(),
                    RepoFullName = added.Entity.RepoFullName,
                    CommitSha = added.Entity.CommitSha,
                    RequestedRef = added.Entity.RequestedRef,
                    SnapshotJson = added.Entity.SnapshotJson,
                    CreatedAt = added.Entity.CreatedAt,
                    LastUsedAt = added.Entity.LastUsedAt,
                });
                await other.SaveChangesAsync(cancellationToken);
            }

            return result;
        }
    }
}
