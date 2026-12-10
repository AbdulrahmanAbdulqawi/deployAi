using System.Text.RegularExpressions;
using DeployAI.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace DeployAI.Tests.Data;

/// <summary>
/// The standing "validate the migration chain before deploying" rule, applied to DeployAI's own
/// migrations.
/// </summary>
/// <remarks>
/// <para>
/// A developer database here already collides with the committed chain, and <c>Program.cs</c> calls
/// <c>Migrate()</c> at startup with no pre-check, so the collision is found partway through applying
/// it — the one moment a bad chain cannot be fixed by editing a file. Nothing in CI looked at the
/// chain at all: an entity change with no migration builds, tests green against SQLite's
/// <c>EnsureCreated</c>, and then fails in production the first time a query touches the missing
/// column.
/// </para>
/// <para>
/// These read the chain the way <c>Migrate()</c> will: through EF's own <see cref="IMigrationsAssembly"/>,
/// against the Npgsql provider the API runs on. No connection is opened — the connection string is
/// never used.
/// </para>
/// </remarks>
public class MigrationChainTests : IDisposable
{
    private static readonly Regex MigrationIdShape = new(@"^(\d{14})_[A-Za-z0-9]+$", RegexOptions.Compiled);

    private readonly DeployAIDbContext _db;

    public MigrationChainTests()
    {
        _db = new DeployAIDbContext(new DbContextOptionsBuilder<DeployAIDbContext>()
            .UseNpgsql("Host=unused")
            .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options);
    }

    public void Dispose() => _db.Dispose();

    private IMigrationsAssembly Migrations => _db.GetService<IMigrationsAssembly>();

    [Fact]
    public void MigrationIds_AreWellFormedUniqueAndStrictlyIncreasing()
    {
        var ids = Migrations.Migrations.Keys.ToList();

        Assert.NotEmpty(ids);
        foreach (var id in ids)
        {
            Assert.True(MigrationIdShape.IsMatch(id), $"Migration id '{id}' is not '<14-digit timestamp>_<Name>'.");
        }

        // Ordered by id is the order Migrate() applies them in; two migrations sharing a timestamp
        // would apply in whatever order their names happen to sort.
        var timestamps = ids.Select(id => MigrationIdShape.Match(id).Groups[1].Value).ToList();
        for (var i = 1; i < timestamps.Count; i++)
        {
            Assert.True(
                string.CompareOrdinal(timestamps[i - 1], timestamps[i]) < 0,
                $"Migration '{ids[i]}' does not sort strictly after '{ids[i - 1]}'.");
        }
    }

    [Fact]
    public void EveryMigrationClass_IsDiscoveredByTheChain()
    {
        // A migration whose Designer file was lost has no [Migration] attribute, and EF skips it
        // without a word — the schema change it carries never reaches any database.
        var discovered = Migrations.Migrations.Values.Select(t => t.AsType()).ToHashSet();
        var declared = typeof(DeployAIDbContext).Assembly.GetTypes()
            .Where(t => typeof(Migration).IsAssignableFrom(t) && !t.IsAbstract)
            .ToList();

        var undiscovered = declared.Where(t => !discovered.Contains(t)).Select(t => t.Name).ToList();
        Assert.True(undiscovered.Count == 0, "Migrations EF will never apply: " + string.Join(", ", undiscovered));
    }

    [Fact]
    public void NoTwoMigrations_CreateTheSameTable()
    {
        var provider = _db.Database.ProviderName!;
        var creators = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var collisions = new List<string>();

        foreach (var (id, type) in Migrations.Migrations)
        {
            var migration = Migrations.CreateMigration(type, provider);
            foreach (var create in migration.UpOperations.OfType<CreateTableOperation>())
            {
                var table = create.Schema is null ? create.Name : $"{create.Schema}.{create.Name}";
                if (creators.TryGetValue(table, out var first))
                {
                    collisions.Add($"'{table}' is created by both {first} and {id}");
                }
                else
                {
                    creators[table] = id;
                }
            }
        }

        Assert.True(collisions.Count == 0, string.Join("; ", collisions));
    }

    [Fact]
    public void CommittedModelSnapshot_MatchesTheCurrentModel()
    {
        // The failure this catches: an entity or configuration change committed without its
        // migration. Every SQLite-backed test passes — EnsureCreated builds from the model, not the
        // chain — and the first real database to see the code is production's.
        var snapshot = FinalizedSnapshotModel();
        var current = _db.GetService<IDesignTimeModel>().Model;

        var differ = _db.GetService<IMigrationsModelDiffer>();
        var differences = differ.GetDifferences(snapshot.GetRelationalModel(), current.GetRelationalModel());

        Assert.True(
            !differ.HasDifferences(snapshot.GetRelationalModel(), current.GetRelationalModel()),
            "The current model has changes no migration captures. Add a migration. Pending operations: "
            + string.Join(", ", differences.Select(Describe)));
    }

    [Fact]
    public void NewestMigration_IsTheOneTheSnapshotDescribes()
    {
        // A migration from a long-lived branch can land with a timestamp older than migrations already
        // on main. It then applies in the middle of the chain, and the snapshot — regenerated from
        // whichever migration was added last — describes a model the final migration does not.
        var (newestId, newestType) = Migrations.Migrations.Last();
        var newest = Migrations.CreateMigration(newestType, _db.Database.ProviderName!);
        Assert.NotNull(newest.TargetModel);

        var target = Initialize(newest.TargetModel!);
        var snapshot = FinalizedSnapshotModel();

        var differ = _db.GetService<IMigrationsModelDiffer>();
        Assert.True(
            !differ.HasDifferences(target.GetRelationalModel(), snapshot.GetRelationalModel()),
            $"The newest migration '{newestId}' does not describe the committed model snapshot; it was " +
            "probably added out of order. Pending operations: " +
            string.Join(", ", differ.GetDifferences(target.GetRelationalModel(), snapshot.GetRelationalModel()).Select(Describe)));
    }

    private IModel FinalizedSnapshotModel()
    {
        var snapshot = Migrations.ModelSnapshot;
        Assert.NotNull(snapshot);
        return Initialize(snapshot!.Model);
    }

    private IModel Initialize(IModel model)
    {
        if (model is IMutableModel mutable)
        {
            model = mutable.FinalizeModel();
        }

        return _db.GetService<IModelRuntimeInitializer>().Initialize(model, designTime: true, validationLogger: null);
    }

    private static string Describe(MigrationOperation operation) => operation switch
    {
        CreateTableOperation t => $"create table {t.Name}",
        DropTableOperation t => $"drop table {t.Name}",
        AddColumnOperation c => $"add column {c.Table}.{c.Name}",
        DropColumnOperation c => $"drop column {c.Table}.{c.Name}",
        AlterColumnOperation c => $"alter column {c.Table}.{c.Name}",
        CreateIndexOperation i => $"create index {i.Name} on {i.Table}",
        DropIndexOperation i => $"drop index {i.Name}",
        _ => operation.GetType().Name,
    };
}
