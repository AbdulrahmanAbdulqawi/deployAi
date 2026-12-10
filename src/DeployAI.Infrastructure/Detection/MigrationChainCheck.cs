using System.Text.Json;
using System.Text.RegularExpressions;
using DeployAI.Core.Deployments;
using DeployAI.Core.Detection;

namespace DeployAI.Infrastructure.Detection;

/// <summary>
/// The migration-chain preflight of doc 14 Phase 2 (plan item 2.9) and of the standing rule "validate
/// the migration chain before deploying, not during": before the provider builds, read the EF Core or
/// Prisma migrations the unit commits off the snapshot's tree listing at the pinned commit and say
/// which of them make the chain apply to no database. Pure: reads only the snapshot, and only its tree
/// — the migration ids are in the file and directory names, so this costs no request (DD-2).
/// </summary>
/// <remarks>
/// <para>
/// The incident it answers is recorded under CLAUDE.md's verification gaps: a developer database here
/// already collided with the committed chain, and <c>Program.cs</c> calls <c>Migrate()</c> with no
/// pre-check, so it failed part-way through, at container start, minutes after the build — when the
/// broken chain had been visible in the repository the whole time. A merge that brings two
/// <c>…_AddOrders</c> migrations, or one without its <c>.Designer.cs</c>, is the same shape and is
/// equally visible.
/// </para>
/// <para>
/// Owner decision D-I (plan item 4.33): two EF Core migrations with one id (EF's migrations assembly
/// throws on loading them, so every <c>Migrate()</c> fails) or one class name (the project does not
/// compile) are certain to fail and stop the deploy unless the user chose "Deploy anyway". The rest is
/// advisory: a migration with no <c>.Designer.cs</c> is skipped silently rather than failing, two model
/// snapshots may belong to two contexts, Prisma applies two migrations sharing a timestamp in name
/// order rather than refusing them, and a Prisma folder with no <c>migration.sql</c> fails only where
/// <c>prisma migrate deploy</c> actually runs, which this check cannot see.
/// </para>
/// <para>
/// Not checked, because the snapshot cannot answer it: ordering against what the target database has
/// already applied (a migration older than the newest applied one is skipped by Prisma and applied out
/// of order by EF) needs the previous release's migration list, which Phase 4's release records will
/// hold; and two migrations creating the same table needs the migration files' contents, which the
/// snapshot does not read.
/// </para>
/// <para>
/// A region the listing could not see in full yields one <see cref="PreflightOutcome.CouldNotCheck"/>
/// finding naming it, never an empty result: a truncated listing must not read as a clean chain.
/// </para>
/// </remarks>
public static class MigrationChainCheck
{
    private const string EfMigrationsDirectory = "Migrations";
    private const string DefaultPrismaSchema = "prisma/schema.prisma";
    private const string PrismaMigrationFile = "migration.sql";

    /// <summary>An EF Core migration's code file: a 14-digit timestamp id, an underscore, a C# name.</summary>
    private static readonly Regex EfMigrationFile = new(@"^(?<id>\d{14})_(?<name>[A-Za-z_]\w*)\.cs$", RegexOptions.CultureInvariant);

    /// <summary>A Prisma migration directory: a 14-digit timestamp, an underscore, anything.</summary>
    private static readonly Regex PrismaMigrationDirectory = new(@"^(?<id>\d{14})_", RegexOptions.CultureInvariant);

    /// <summary>
    /// What is wrong with <paramref name="unit"/>'s committed migration chain. Empty when it has no
    /// migrations, or when every one checked is sound.
    /// </summary>
    /// <param name="snapshot">The repository at the commit being built.</param>
    /// <param name="unit">The unit the target deploys.</param>
    /// <returns>
    /// For a .NET unit, the EF Core findings in every <c>Migrations</c> folder in the unit's settled build
    /// context (EF's DbContext often lives in a referenced project beside the app), else in its app root.
    /// For a Node unit that depends on <c>prisma</c> or <c>@prisma/client</c>, the findings in the
    /// <c>migrations</c> folder beside its schema. Nothing for any other unit.
    /// </returns>
    public static IReadOnlyList<PreflightFinding> Check(RepositorySnapshot snapshot, DeployableUnit unit)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(unit);

        var findings = new List<PreflightFinding>();
        if (IsDotnet(unit))
            CheckEf(snapshot, Region(unit), findings);
        else if (IsNode(unit))
            CheckPrisma(snapshot, unit, findings);
        return findings;
    }

    private static readonly string[] DotnetProjectExtensions = [".csproj", ".fsproj", ".vbproj"];

    private static bool IsDotnet(DeployableUnit unit) =>
        unit.ManifestPath is { } manifest
            ? DotnetProjectExtensions.Any(ext => manifest.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
            : string.Equals(unit.Framework.Value, DotnetUnitFramework, StringComparison.Ordinal);

    private static bool IsNode(DeployableUnit unit) =>
        unit.ManifestPath is { } manifest && RepositoryPath.FileName(manifest) == "package.json";

    /// <summary>The framework slug the .NET detector gives a web project.</summary>
    private const string DotnetUnitFramework = "dotnet";

    /// <summary>The settled build context, or the app root when detection did not settle one.</summary>
    internal static string Region(DeployableUnit unit)
    {
        var appRoot = RepositoryPath.Normalize(unit.AppRoot) ?? RepositoryPath.Root;
        return unit.Build.BuildContext is { Status: DetectionStatus.Detected or DetectionStatus.UserSet, Value: { } context }
               && RepositoryPath.Normalize(context) is { } normalized
            ? normalized
            : appRoot;
    }

    // ---- EF Core ------------------------------------------------------------------------------------

    private static void CheckEf(RepositorySnapshot snapshot, string region, List<PreflightFinding> findings)
    {
        var unseen = UnseenAreas(snapshot, region);
        findings.AddRange(unseen.Select(CouldNotList));

        var folders = snapshot.Tree.Directories
            .Where(d => RepositoryPath.FileName(d.Path) == EfMigrationsDirectory
                        && RepositoryPath.IsUnder(d.Path, region)
                        && !WorkspaceGlob.IsExcluded(d.Path)
                        && !unseen.Any(u => RepositoryPath.IsUnder(d.Path, u)))
            .Select(d => d.Path);

        foreach (var folder in folders)
            CheckEfFolder(snapshot, folder, findings);
    }

    private static void CheckEfFolder(RepositorySnapshot snapshot, string folder, List<PreflightFinding> findings)
    {
        var files = snapshot.Tree.Children(folder)
            .Where(e => e.Kind == PathEntryKind.File)
            .Select(e => e.Path)
            .ToList();
        var migrations = files
            .Select(path => (Path: path, Match: EfMigrationFile.Match(RepositoryPath.FileName(path))))
            .Where(m => m.Match.Success)
            .Select(m => (m.Path, Id: m.Match.Groups["id"].Value, Name: m.Match.Groups["name"].Value))
            .ToList();
        if (migrations.Count == 0)
            return;

        foreach (var group in migrations.GroupBy(m => m.Id).Where(g => g.Count() > 1))
        {
            var (a, b) = FirstTwo(group.Select(m => m.Path));
            findings.Add(new(PreflightOutcome.Missing, folder,
                $"two migrations share the id {group.Key} ({a}, {b}); the chain applies to no database — EF Core refuses to load a migrations assembly with a duplicated id.",
                PreflightSeverity.CertainFailure));
        }

        foreach (var group in migrations.GroupBy(m => m.Name, StringComparer.Ordinal).Where(g => g.Count() > 1))
        {
            var (a, b) = FirstTwo(group.Select(m => m.Path));
            findings.Add(new(PreflightOutcome.Missing, folder,
                $"two migrations are both named {group.Key} ({a}, {b}); the project will not compile.",
                PreflightSeverity.CertainFailure));
        }

        var present = files.ToHashSet(StringComparer.Ordinal);
        foreach (var migration in migrations)
        {
            var designer = migration.Path[..^".cs".Length] + ".Designer.cs";
            if (present.Contains(designer) || SnapshotManifests.FileExists(snapshot, designer))
                continue;
            findings.Add(new(PreflightOutcome.Missing, migration.Path,
                $"EF Core will not find {migration.Path}: its .Designer.cs (which carries the [Migration] attribute) is missing, so it is skipped silently."));
        }

        var snapshots = files
            .Where(f => RepositoryPath.FileName(f).EndsWith("ModelSnapshot.cs", StringComparison.Ordinal))
            .ToList();
        if (snapshots.Count > 1)
        {
            var (a, b) = FirstTwo(snapshots);
            findings.Add(new(PreflightOutcome.Missing, folder,
                $"two model snapshots in {folder} ({a}, {b}); if they belong to one DbContext, EF Core diffs the next migration against whichever it finds first."));
        }
    }

    // ---- Prisma -------------------------------------------------------------------------------------

    private static void CheckPrisma(RepositorySnapshot snapshot, DeployableUnit unit, List<PreflightFinding> findings)
    {
        var appRoot = RepositoryPath.Normalize(unit.AppRoot) ?? RepositoryPath.Root;
        var schema = DefaultPrismaSchema;
        var usesPrisma = false;
        if (unit.ManifestPath is { } manifest
            && snapshot.TryReadText(manifest, out var text)
            && SnapshotManifests.ParseJsonObject(text) is { } package)
        {
            usesPrisma = DependsOnPrisma(package);
            if (package.TryGetProperty("prisma", out var prisma) && prisma.ValueKind == JsonValueKind.Object
                && SnapshotManifests.StringProperty(prisma, "schema") is { Length: > 0 } declared)
                schema = declared;
        }

        if (RepositoryPath.Combine(appRoot, schema) is not { } schemaPath || !IsLocal(schema))
            return;
        var migrations = RepositoryPath.Combine(RepositoryPath.Parent(schemaPath) ?? RepositoryPath.Root, "migrations")!;

        // A package.json DeployAI could not read cannot say whether the app uses Prisma; a committed
        // migrations folder with Prisma's lock file can.
        if (!usesPrisma && !SnapshotManifests.FileExists(snapshot, RepositoryPath.Combine(migrations, "migration_lock.toml")!))
            return;

        var unseen = UnseenAreas(snapshot, migrations);
        if (unseen.Count > 0)
        {
            findings.AddRange(unseen.Select(CouldNotList));
            return;
        }

        var directories = snapshot.Tree.ChildDirectories(migrations)
            .Select(d => (Path: d.Path, Match: PrismaMigrationDirectory.Match(RepositoryPath.FileName(d.Path))))
            .Where(d => d.Match.Success)
            .Select(d => (d.Path, Id: d.Match.Groups["id"].Value))
            .ToList();

        foreach (var group in directories.GroupBy(d => d.Id).Where(g => g.Count() > 1))
        {
            var (a, b) = FirstTwo(group.Select(d => d.Path));
            findings.Add(new(PreflightOutcome.Missing, migrations,
                $"two migrations share the id {group.Key} ({a}, {b}); Prisma orders them by the rest of their names, so one of them runs against a schema it was not written for."));
        }

        foreach (var (dir, _) in directories)
        {
            var sql = RepositoryPath.Combine(dir, PrismaMigrationFile)!;
            if (SnapshotManifests.FileExists(snapshot, sql) || snapshot.Lookup(sql) != PathState.Absent)
                continue;
            findings.Add(new(PreflightOutcome.Missing, dir,
                $"prisma migrate deploy fails on {dir}: it has no {PrismaMigrationFile}."));
        }
    }

    private static bool DependsOnPrisma(JsonElement package)
    {
        foreach (var section in new[] { "dependencies", "devDependencies", "optionalDependencies" })
        {
            if (package.TryGetProperty(section, out var deps) && deps.ValueKind == JsonValueKind.Object
                && (deps.TryGetProperty("prisma", out _) || deps.TryGetProperty("@prisma/client", out _)))
                return true;
        }

        return false;
    }

    private static bool IsLocal(string relative)
    {
        var trimmed = relative.Trim().Replace('\\', '/');
        return !trimmed.StartsWith('/') && !(trimmed.Length > 1 && trimmed[1] == ':') && !trimmed.Split('/').Contains("..");
    }

    // ---- What the listing could not see -------------------------------------------------------------

    /// <summary>
    /// Where inside (or above) <paramref name="directory"/> the listing is incomplete: the directory
    /// itself when an incomplete listing covers it, else each truncated subtree or submodule inside it.
    /// </summary>
    private static IReadOnlyList<string> UnseenAreas(RepositorySnapshot snapshot, string directory)
    {
        var incomplete = snapshot.Unreadable
            .Where(u => u.Reason is UnreadableReason.TreeTruncated or UnreadableReason.Submodule)
            .Select(u => RepositoryPath.Normalize(u.Path))
            .OfType<string>()
            .ToList();
        incomplete.AddRange(snapshot.Tree.Entries.Where(e => e.Kind == PathEntryKind.Submodule).Select(e => e.Path));

        // Truncated with no location recorded: the listing cannot vouch for any path.
        var truncatedSomewhere = snapshot.Unreadable.Any(u => u.Reason == UnreadableReason.TreeTruncated);
        if ((snapshot.Truncated && !truncatedSomewhere)
            || incomplete.Any(area => RepositoryPath.IsUnder(directory, area))
            || snapshot.Lookup(directory) == PathState.Unreadable)
            return [directory];

        return incomplete
            .Where(area => RepositoryPath.IsUnder(area, directory))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(area => area, StringComparer.Ordinal)
            .ToList();
    }

    private static PreflightFinding CouldNotList(string directory) =>
        new(PreflightOutcome.CouldNotCheck, directory,
            $"the migrations in {Label(directory)} could not be listed in full, so the chain was not checked");

    private static string Label(string directory) =>
        directory.Length == 0 ? "the repository" : directory;

    private static (string A, string B) FirstTwo(IEnumerable<string> paths)
    {
        var ordered = paths.OrderBy(p => p, StringComparer.Ordinal).Take(2).ToList();
        return (ordered[0], ordered[1]);
    }
}
