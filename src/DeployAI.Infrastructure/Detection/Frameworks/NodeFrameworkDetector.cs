using System.Text.Json;
using DeployAI.Core.Detection;

namespace DeployAI.Infrastructure.Detection.Frameworks;

/// <summary>What the Node framework table concluded about one unit.</summary>
/// <param name="Role">What the unit does once deployed; <c>null</c> when nothing matched or the matches disagree.</param>
/// <param name="Framework">The framework slug.</param>
/// <param name="OutputDirectory">The build output, as a path from the repository root.</param>
/// <param name="InstallCommand">The dependency install, run at the workspace root.</param>
/// <param name="BuildCommand">The build command.</param>
/// <param name="StartCommand">The start command; not applicable to a static bundle.</param>
/// <param name="Port">The framework's default port: evidence for the port DeployAI sets, never a requirement.</param>
/// <param name="PublicEnvPrefix">The prefix of variables the framework inlines into the browser bundle.</param>
/// <param name="Ambiguities">Questions this unit raised that detection cannot answer alone.</param>
/// <param name="NotDeployedKind">What the unit is when it was read and deliberately not deployed.</param>
/// <param name="NotDeployedReason">Why it is not deployed, in words a user can read.</param>
public sealed record NodeUnitDetection(
    UnitRole? Role,
    DetectedValue<string> Framework,
    DetectedValue<string> OutputDirectory,
    DetectedValue<string> InstallCommand,
    DetectedValue<string> BuildCommand,
    DetectedValue<string> StartCommand,
    DetectedValue<int> Port,
    string? PublicEnvPrefix,
    IReadOnlyList<Ambiguity> Ambiguities,
    UnitKind? NotDeployedKind = null,
    string? NotDeployedReason = null);

/// <summary>
/// Evaluates <see cref="NodeFrameworkRecords"/> against one unit (doc 14 §2.3; research §6.1 step 7).
/// Pure: reads only the snapshot, and every value it returns names the file that produced it.
/// </summary>
/// <remarks>
/// <para>
/// Matching follows Vercel's table: a record matches when all its <see cref="FrameworkRecord.Every"/>
/// rules and at least one <see cref="FrameworkRecord.Some"/> rule hold; matches another match
/// supersedes are dropped; a <see cref="FrameworkRecord.Fallback"/> record is considered only when no
/// other record matched. Survivors of two different roles are not settled by table order — that is
/// how the old detectors disagreed silently (D5) — they become an <see cref="Ambiguity"/> on
/// <see cref="SpecOverrideFields.Role"/>.
/// </para>
/// <para>
/// A <c>package.json</c> that could not be read makes every field <see cref="DetectionStatus.Inconclusive"/>
/// naming the path: an unread manifest says nothing, and treating it as an empty one would turn
/// "could not look" into "is not a website".
/// </para>
/// </remarks>
public static class NodeFrameworkDetector
{
    /// <summary>The detector name on every <see cref="Evidence"/> this writes.</summary>
    public const string DetectorName = "node-frameworks";

    /// <summary>
    /// The <see cref="Ambiguity.Field"/> for an Angular workspace with more than one application:
    /// <see cref="SpecOverrideFields.AngularProject"/>, answered through the question's alternatives.
    /// </summary>
    public const string AngularProjectField = SpecOverrideFields.AngularProject;

    private const string PackageJson = "package.json";

    /// <summary>Detects the framework, role, commands and output of <paramref name="unit"/>.</summary>
    /// <param name="unit">A unit from <see cref="WorkspaceMap"/>.</param>
    /// <param name="workspace">The workspace root the unit installs from (<see cref="Unit.WorkspaceRootPath"/>).</param>
    /// <param name="snapshot">The snapshot the unit was mapped from.</param>
    public static NodeUnitDetection Detect(Unit unit, WorkspaceRoot workspace, RepositorySnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(unit);
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(snapshot);

        if (unit.Ecosystem is not (Ecosystem.Node or Ecosystem.Static))
            return AllNotApplicable($"'{unit.AppRoot}' is a {unit.Ecosystem} unit, not a JavaScript or static one");

        JsonElement? package = null;
        if (unit.Ecosystem == Ecosystem.Node)
        {
            if (!unit.ManifestReadable
                || !snapshot.TryReadText(unit.ManifestPath, out var text)
                || SnapshotManifests.ParseJsonObject(text) is not { } parsed)
                return AllInconclusive(
                    $"'{unit.ManifestPath}' could not be read, so nothing about this unit is known");
            package = parsed;
        }

        var context = new UnitContext(unit, workspace, snapshot, package);
        var install = InstallCommand(workspace);

        var matches = NodeFrameworkRecords.All
            .Select(record => (Record: record, Evidence: Match(record, context)))
            .Where(m => m.Evidence is not null)
            .Select(m => (m.Record, Evidence: m.Evidence!))
            .ToList();
        var superseded = matches.SelectMany(m => m.Record.Supersedes).ToHashSet(StringComparer.Ordinal);
        var survivors = matches.Where(m => !superseded.Contains(m.Record.Slug)).ToList();
        var pool = survivors.Any(m => !m.Record.Fallback)
            ? survivors.Where(m => !m.Record.Fallback).ToList()
            : survivors;

        if (pool.Count == 0)
        {
            // A rule that needed an absence the listing could not vouch for is "could not look", and
            // must not come back as "found nothing".
            if (context.CouldNotLook.Count > 0)
            {
                var unseen = string.Join(", ", context.CouldNotLook.Distinct(StringComparer.Ordinal).Select(p => $"'{p}'"));
                return AllInconclusive(
                    $"the repository listing could not show whether {unseen} exists, so what '{unit.AppRoot}' is cannot be told");
            }

            var none = $"nothing in '{unit.ManifestPath}' matches a website or server framework DeployAI knows";
            return new NodeUnitDetection(
                null,
                DetectedValue<string>.NotApplicable(none),
                DetectedValue<string>.NotApplicable(none),
                install,
                DetectedValue<string>.NotApplicable(none),
                DetectedValue<string>.NotApplicable(none),
                DetectedValue<int>.NotApplicable(none),
                null,
                []);
        }

        // Read and deliberately not deployed (plan item 2.25): a Hono app with Wrangler's config is a
        // Cloudflare Worker. Deployed as a server it would be started with nothing to listen on.
        foreach (var (record, _) in pool)
        {
            if (record.NotDeployedWhen is not { Count: > 0 } withheld || record.NotDeployedReason is not { } why)
                continue;
            if (withheld.Select(rule => Evaluate(rule, context)).FirstOrDefault(e => e is not null) is { } marker)
                return AllNotApplicable(
                        $"'{unit.ManifestPath}' is {why} ({marker.Path}: {marker.Fact})")
                    with { NotDeployedKind = UnitKind.Application, NotDeployedReason = why };
        }

        var roles = pool.Select(m => m.Record.Role).Distinct().ToList();
        if (roles.Count > 1)
            return Ambiguous(context, workspace, install, pool);

        var (chosen, evidence) = pool[0];
        var frameworkEvidence = pool.Count == 1
            ? evidence
            : pool.SelectMany(m => m.Evidence).Distinct().ToArray();
        var confidence = chosen.Fallback ? 0.5
            : evidence.Any(e => e.Tier >= EvidenceTiers.OwnManifest) ? 0.9
            : 0.75;
        if (pool.Count > 1)
            confidence = Math.Min(confidence, 0.6);

        var ambiguities = new List<Ambiguity>();
        return new NodeUnitDetection(
            chosen.Role,
            DetectedValue<string>.Detected(chosen.Slug, confidence, frameworkEvidence),
            OutputDirectory(context, chosen, evidence, ambiguities),
            install,
            BuildCommand(context, workspace, chosen, evidence),
            StartCommand(context, chosen, evidence),
            Port(chosen, evidence),
            chosen.PublicEnvPrefix,
            ambiguities);
    }

    /// <summary>Where Prisma looks for its schema when <c>package.json</c> names none.</summary>
    private const string DefaultPrismaSchema = "prisma/schema.prisma";

    /// <summary>
    /// The release command a Node server's Prisma migrations need (plan item 2.4; doc 14 Phase 2's
    /// migrate-then-start): <c>prisma migrate deploy</c>, run through the workspace's package manager,
    /// when the unit depends on <c>prisma</c> or <c>@prisma/client</c> and commits at least one
    /// <c>&lt;migration&gt;/migration.sql</c> beside its schema. Tree lookup only: no file is read
    /// beyond the <c>package.json</c> the unit was detected from.
    /// </summary>
    /// <returns>
    /// <c>null</c> when the unit does not use Prisma, so nothing is inferred and a declaration or the
    /// pipeline's "nothing declares one" stands. A Prisma app with no migrations directory is
    /// <see cref="DetectionStatus.NotApplicable"/> — it uses <c>db push</c>, which DeployAI does not run
    /// on its own — and one whose migrations directory the listing could not see is
    /// <see cref="DetectionStatus.Inconclusive"/>, never "nothing to apply".
    /// </returns>
    internal static DetectedValue<string>? ReleaseCommand(Unit unit, WorkspaceRoot workspace, RepositorySnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(unit);
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentNullException.ThrowIfNull(snapshot);

        if (unit.Ecosystem != Ecosystem.Node
            || !snapshot.TryReadText(unit.ManifestPath, out var text)
            || SnapshotManifests.ParseJsonObject(text) is not { } package)
            return null;

        var dependency = new[] { "prisma", "@prisma/client" }
            .Select(name => DependencyEvidence(FrameworkRule.Dependency(name), package, unit.ManifestPath))
            .FirstOrDefault(e => e is not null);
        if (dependency is null)
            return null;

        var evidence = new List<Evidence> { dependency };
        var schema = DefaultPrismaSchema;
        if (package.TryGetProperty("prisma", out var prisma) && prisma.ValueKind == JsonValueKind.Object
            && SnapshotManifests.StringProperty(prisma, "schema") is { Length: > 0 } declared)
        {
            schema = declared.Trim().Replace('\\', '/');
            if (schema.StartsWith("./", StringComparison.Ordinal))
                schema = schema[2..];
            evidence.Add(new Evidence(unit.ManifestPath, $"prisma.schema is '{declared}'", DetectorName, EvidenceTiers.OwnManifest));
        }

        var schemaPath = AppRootPath.Resolve(unit.AppRoot, schema);
        if (schemaPath is null)
            return DetectedValue<string>.Inconclusive(
                $"prisma.schema in '{unit.ManifestPath}' ('{schema}') leaves the repository, so where its migrations are is unknown",
                evidence.ToArray());

        var migrations = RepositoryPath.Combine(RepositoryPath.Parent(schemaPath) ?? RepositoryPath.Root, "migrations")!;
        var applied = SnapshotManifests.KnownFiles(snapshot)
            .Where(f => RepositoryPath.FileName(f) == "migration.sql"
                        && RepositoryPath.Parent(f) is { } dir
                        && RepositoryPath.Parent(dir) == migrations)
            .ToList();

        if (applied.Count == 0)
        {
            // A probe below the directory: a truncated listing at or above it cannot vouch that no
            // migration is committed there, and "could not look" must not read as "uses db push".
            var probe = RepositoryPath.Combine(migrations, "migration/migration.sql")!;
            if (snapshot.Lookup(probe) == PathState.Unreadable)
                return DetectedValue<string>.Inconclusive(
                    $"the repository listing could not show what '{migrations}' holds, so whether Prisma has migrations to apply is unknown",
                    evidence.ToArray());
            return DetectedValue<string>.NotApplicable(
                "Prisma has no migrations directory, so there is nothing to apply (db push is not run automatically)");
        }

        evidence.Add(new Evidence(migrations,
            $"{migrations} holds {applied.Count} migration{(applied.Count == 1 ? "" : "s")} ({RepositoryPath.Parent(applied[0])} first)",
            DetectorName, EvidenceTiers.ConfigFileOnly));

        var exec = RunnerFor(workspace) switch
        {
            "pnpm" => "pnpm exec prisma",
            "yarn" => "yarn prisma",
            "bun" => "bunx prisma",
            _ => "npx prisma",
        };
        var command = $"{exec} migrate deploy";
        if (schema != DefaultPrismaSchema)
            command += $" --schema {schema}";
        return DetectedValue<string>.Detected(command, 0.9, evidence.ToArray());
    }

    // ---- Matching -----------------------------------------------------------------------------------

    /// <summary>The evidence for <paramref name="record"/> matching, or <c>null</c> when it does not.</summary>
    private static Evidence[]? Match(FrameworkRecord record, UnitContext context)
    {
        if (record.Every.Count == 0 && record.Some.Count == 0)
            return null;

        var evidence = new List<Evidence>();
        foreach (var rule in record.Every)
        {
            if (Evaluate(rule, context) is not { } e)
                return null;
            evidence.Add(e);
        }

        if (record.Some.Count > 0)
        {
            var some = record.Some.Select(rule => Evaluate(rule, context)).Where(e => e is not null).Select(e => e!).ToList();
            if (some.Count == 0)
                return null;
            evidence.AddRange(some);
        }

        return evidence.Distinct().ToArray();
    }

    private static Evidence? Evaluate(FrameworkRule rule, UnitContext context) => rule.Kind switch
    {
        FrameworkRuleKind.Dependency => DependencyEvidence(rule, context),
        FrameworkRuleKind.File => FileEvidence(rule, context),
        FrameworkRuleKind.NoFile => NoFileEvidence(rule, context),
        FrameworkRuleKind.Script => ScriptEvidence(rule, context),
        FrameworkRuleKind.NoScript => NoScriptEvidence(rule, context),
        FrameworkRuleKind.PackageManager => LockfileEvidence(rule.Value, context),
        FrameworkRuleKind.EntryFile => EntryFileEvidence(context),
        _ => null,
    };

    /// <summary>
    /// The committed lockfile that settles <paramref name="manager"/> as the workspace's, or <c>null</c>.
    /// The manager alone is not enough: a <c>packageManager: bun@…</c> field with no <c>bun.lock(b)</c>
    /// leaves Nixpacks installing with npm, and there is then no <c>bun</c> binary in the image.
    /// </summary>
    private static Evidence? LockfileEvidence(string manager, UnitContext context) =>
        context.Workspace.Manager.Value == manager
        && context.Workspace.LockfilePath is { } lockfile
        && LockfileBelongsTo(manager, RepositoryPath.FileName(lockfile))
            ? new Evidence(lockfile, $"{RepositoryPath.FileName(lockfile)} is committed", DetectorName, EvidenceTiers.OwnManifest)
            : null;

    private static Evidence? EntryFileEvidence(UnitContext context)
    {
        var entry = context.Entry;
        if (entry.Evidence is null && entry.Unseen is { } unseen)
            context.CouldNotLook.Add(unseen);
        return entry.Evidence;
    }

    /// <summary>
    /// The file <c>package.json</c>'s <c>module</c>, else <c>main</c>, names, when it is committed. Only a
    /// plain relative path is taken: the value is put into a start command, and a field holding shell
    /// syntax is not a file Bun could be pointed at.
    /// </summary>
    private static EntryRead ReadEntry(Unit unit, RepositorySnapshot snapshot, JsonElement? package)
    {
        if (package is not { } pkg)
            return new EntryRead(null, null, null);

        string? unseen = null;
        foreach (var field in new[] { "module", "main" })
        {
            if (SnapshotManifests.StringProperty(pkg, field)?.Trim() is not { Length: > 0 } value
                || !SafeEntryPath.IsMatch(value)
                || AppRootPath.Resolve(unit.AppRoot, value) is not { Length: > 0 } path)
                continue;
            if (SnapshotManifests.FileExists(snapshot, path))
                return new EntryRead(value,
                    new Evidence(unit.ManifestPath, $"package.json {field} is '{value}'", DetectorName, EvidenceTiers.OwnManifest),
                    null);
            if (snapshot.Lookup(path) != PathState.Absent)
                unseen ??= path;
        }

        return new EntryRead(null, null, unseen);
    }

    private static readonly System.Text.RegularExpressions.Regex SafeEntryPath =
        new(@"^[A-Za-z0-9_@][A-Za-z0-9_@./-]*$|^\./[A-Za-z0-9_@./-]+$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>What <see cref="ReadEntry"/> found: the entry and its evidence, or the path the listing could not show.</summary>
    private sealed record EntryRead(string? Entry, Evidence? Evidence, string? Unseen);

    private static Evidence? DependencyEvidence(FrameworkRule rule, UnitContext context) =>
        context.Package is { } pkg ? DependencyEvidence(rule, pkg, context.Unit.ManifestPath) : null;

    private static Evidence? DependencyEvidence(FrameworkRule rule, JsonElement pkg, string manifestPath)
    {
        var sections = rule.IncludeDev ? new[] { "dependencies", "devDependencies" } : ["dependencies"];
        foreach (var section in sections)
        {
            if (pkg.TryGetProperty(section, out var deps) && deps.ValueKind == JsonValueKind.Object
                && deps.TryGetProperty(rule.Value, out var version))
            {
                var spec = version.ValueKind == JsonValueKind.String ? $"@{version.GetString()}" : "";
                var where = section == "dependencies" ? "depends on" : "has a devDependency on";
                return new Evidence(manifestPath, $"{where} {rule.Value}{spec}", DetectorName, EvidenceTiers.OwnManifest);
            }
        }

        return null;
    }

    private static Evidence? FileEvidence(FrameworkRule rule, UnitContext context)
    {
        var match = context.FilesInAppRoot.FirstOrDefault(f => WorkspaceGlob.IsMatch(rule.Value, f.Relative));
        return match.Path is null
            ? null
            : new Evidence(match.Path, $"{match.Relative} is committed", DetectorName, EvidenceTiers.ConfigFileOnly);
    }

    /// <summary>
    /// Holds only when the listing vouches for the absence: a truncated region that might hide the
    /// file is "could not look", and a static site must not be inferred from it.
    /// </summary>
    private static Evidence? NoFileEvidence(FrameworkRule rule, UnitContext context)
    {
        var path = RepositoryPath.Combine(context.Unit.AppRoot, rule.Value);
        if (path is null || SnapshotManifests.FileExists(context.Snapshot, path))
            return null;
        if (context.Snapshot.Lookup(path) != PathState.Absent)
        {
            context.CouldNotLook.Add(path);
            return null;
        }

        return new Evidence(path, $"no {rule.Value} is committed", DetectorName, EvidenceTiers.ConfigFileOnly);
    }

    private static Evidence? ScriptEvidence(FrameworkRule rule, UnitContext context)
    {
        foreach (var (name, body) in context.Scripts)
        {
            if (rule.ScriptName is not null && name != rule.ScriptName)
                continue;
            if (string.IsNullOrWhiteSpace(body))
                continue;
            if (rule.Value.Length == 0 || body.Contains(rule.Value, StringComparison.Ordinal))
                return new Evidence(context.Unit.ManifestPath, $"scripts.{name} is '{body}'", DetectorName, EvidenceTiers.OwnManifest);
        }

        return null;
    }

    /// <summary>
    /// Holds when no script in scope contains the fragment. The evidence is the script it read — the
    /// same fact a <see cref="FrameworkRuleKind.Script"/> rule on it writes, so the two collapse into
    /// one line — or the manifest's lack of one.
    /// </summary>
    private static Evidence? NoScriptEvidence(FrameworkRule rule, UnitContext context)
    {
        var inScope = context.Scripts
            .Where(s => rule.ScriptName is null || s.Name == rule.ScriptName)
            .Where(s => !string.IsNullOrWhiteSpace(s.Body))
            .ToList();
        if (inScope.Any(s => s.Body.Contains(rule.Value, StringComparison.OrdinalIgnoreCase)))
            return null;

        if (rule.Value.Length == 0)
            return new Evidence(context.Unit.ManifestPath,
                $"declares no {(rule.ScriptName is null ? "scripts" : $"scripts.{rule.ScriptName}")}",
                DetectorName, EvidenceTiers.OwnManifest);

        return rule.ScriptName is not null && inScope.Count == 1
            ? new Evidence(context.Unit.ManifestPath, $"scripts.{inScope[0].Name} is '{inScope[0].Body}'", DetectorName, EvidenceTiers.OwnManifest)
            : new Evidence(context.Unit.ManifestPath,
                $"no {(rule.ScriptName is null ? "script" : $"scripts.{rule.ScriptName}")} runs '{rule.Value}'",
                DetectorName, EvidenceTiers.OwnManifest);
    }

    // ---- Fields -------------------------------------------------------------------------------------

    /// <summary>
    /// The install command for the workspace's package manager, frozen to the lockfile when one is
    /// committed for that manager. Without one, a frozen install refuses to run at all (pnpm
    /// <c>--frozen-lockfile</c> and Yarn Berry's <c>--immutable</c> both fail when they would have to
    /// write a lockfile — fixture 25 commits none), so the plain install is the only one that works.
    /// </summary>
    internal static DetectedValue<string> InstallCommand(WorkspaceRoot workspace)
    {
        var manager = workspace.Manager;
        switch (manager.Status)
        {
            case DetectionStatus.NotApplicable:
                return DetectedValue<string>.NotApplicable(manager.Reason ?? "there are no packages to install");
            case DetectionStatus.Inconclusive:
                return DetectedValue<string>.Inconclusive(
                    $"the package manager is unknown: {manager.Reason}", manager.Evidence.ToArray());
        }

        var name = manager.Value ?? PackageManagerNames.Npm;
        var lockfile = workspace.LockfilePath is { } path && LockfileBelongsTo(name, RepositoryPath.FileName(path)) ? path : null;
        var command = (name, lockfile is not null) switch
        {
            (PackageManagerNames.Npm, true) => "npm ci",
            (PackageManagerNames.Pnpm, true) => "pnpm install --frozen-lockfile",
            (PackageManagerNames.Pnpm, false) => "pnpm install",
            (PackageManagerNames.Yarn, true) => "yarn install --frozen-lockfile",
            (PackageManagerNames.YarnBerry, true) => "yarn install --immutable",
            (PackageManagerNames.Yarn or PackageManagerNames.YarnBerry, false) => "yarn install",
            (PackageManagerNames.Bun, _) => "bun install",
            _ => "npm install",
        };

        var evidence = manager.Evidence.ToList();
        if (lockfile is not null && evidence.All(e => e.Path != lockfile))
            evidence.Add(new Evidence(lockfile, $"{RepositoryPath.FileName(lockfile)} is committed", DetectorName, EvidenceTiers.OwnManifest));

        return manager.Status == DetectionStatus.Defaulted || evidence.Count == 0
            ? DetectedValue<string>.Defaulted(command, manager.Reason ?? "the package manager was not detected", evidence.ToArray())
            : DetectedValue<string>.Detected(command, manager.Status == DetectionStatus.UserSet ? 1.0 : manager.Confidence, evidence.ToArray());
    }

    // One answer for detection and the generated image (plan item 2.24): the two disagreeing is how a
    // pnpm repository with only package-lock.json got a frozen pnpm install.
    private static bool LockfileBelongsTo(string manager, string lockfile) =>
        Adapters.SsrFrontendDockerfile.LockfileBelongsTo(manager, lockfile);

    /// <summary>
    /// The build: through the workspace's orchestrator when the unit is a member of one (D4 — the
    /// root's own <c>turbo build</c> is not this unit's), else the package's own build script, else the
    /// framework's default.
    /// </summary>
    private static DetectedValue<string> BuildCommand(UnitContext context, WorkspaceRoot workspace, FrameworkRecord? record, Evidence[] frameworkEvidence)
    {
        if (OrchestratedBuild(context, workspace) is { } orchestrated)
            return orchestrated;

        if (context.Package is null)
            return DetectedValue<string>.NotApplicable("there is no package.json, so the site is served as it is");

        if (context.Script("build") is { } build)
            return DetectedValue<string>.Detected($"{context.Runner} run build", 0.9,
                new Evidence(context.Unit.ManifestPath, $"scripts.build is '{build}'", DetectorName, EvidenceTiers.OwnManifest));

        if (record is null)
            return DetectedValue<string>.Inconclusive(
                $"'{context.Unit.ManifestPath}' declares no build script, and how to build depends on which role this unit has");

        if (record.Defaults.BuildScript is { } fallback)
            return DetectedValue<string>.Defaulted(fallback,
                $"'{context.Unit.ManifestPath}' declares no build script, so {record.Slug}'s own build command is used",
                frameworkEvidence);

        return record.Role == UnitRole.Website
            ? DetectedValue<string>.Inconclusive(
                $"'{context.Unit.ManifestPath}' declares no build script, and {record.Slug} has no standard build command", frameworkEvidence)
            : DetectedValue<string>.NotApplicable(
                $"'{context.Unit.ManifestPath}' declares no build script, and a {record.Slug} server needs none");
    }

    private static DetectedValue<string>? OrchestratedBuild(UnitContext context, WorkspaceRoot workspace)
    {
        var unit = context.Unit;
        var isMember = unit.WorkspaceRootPath == workspace.Path && unit.AppRoot != workspace.Path;
        if (!isMember)
            return null;

        if (workspace.Orchestrators.Contains(OrchestratorNames.Turbo) && !string.IsNullOrEmpty(unit.Name))
        {
            var turbo = RepositoryPath.Combine(workspace.Path, "turbo.json")!;
            return DetectedValue<string>.Detected($"turbo run build --filter={unit.Name}", 0.9,
                new Evidence(turbo, "the workspace builds its members through Turborepo", DetectorName, EvidenceTiers.ConfigFileOnly));
        }

        if (workspace.Orchestrators.Contains(OrchestratorNames.Nx) && NxProjectName(context) is { } project)
        {
            var nx = RepositoryPath.Combine(workspace.Path, "nx.json")!;
            var target = NxBuildTarget(context, nx);
            if (target.Unknown is { } unknown)
                return DetectedValue<string>.Inconclusive(unknown, target.Evidence);
            if (target.Evidence.Length > 0)
                return DetectedValue<string>.Detected($"nx build {project}", 0.85,
                    [new Evidence(nx, "the workspace builds its members through Nx", DetectorName, EvidenceTiers.ConfigFileOnly), .. target.Evidence]);
        }

        return null;
    }

    /// <summary>
    /// The Nx plugins that infer a <c>build</c> target, each for a project holding one of its config
    /// files (<c>@nx/vite/plugin</c> needs a <c>vite.config.*</c>).
    /// </summary>
    private static readonly (string Plugin, string[] ConfigGlobs)[] NxInferringPlugins =
    [
        ("@nx/vite/plugin", ["vite.config.*"]),
        ("@nx/next/plugin", ["next.config.*"]),
        ("@nx/webpack/plugin", ["webpack.config.*"]),
        ("@nx/rollup/plugin", ["rollup.config.*"]),
        ("@nx/rspack/plugin", ["rspack.config.*"]),
        ("@nx/nuxt/plugin", ["nuxt.config.*"]),
        ("@nx/remix/plugin", ["remix.config.*", "vite.config.*"]),
    ];

    /// <summary>
    /// Whether Nx has a <c>build</c> target for the unit: a <c>build</c> script, a <c>targets.build</c>
    /// in <c>project.json</c> or the package's <c>nx</c> field, or a plugin in <c>nx.json</c> that
    /// infers one from a config file the unit has (fixture 5). Turbo skips a package without the task;
    /// Nx fails the whole command ("cannot find configuration for task api:build"), so <c>nx build</c>
    /// is only an answer when one of these says the target exists.
    /// </summary>
    /// <returns>
    /// Evidence for the target (empty when there is none), or <c>Unknown</c> when a file that could
    /// declare it was not read.
    /// </returns>
    private static (Evidence[] Evidence, string? Unknown) NxBuildTarget(UnitContext context, string nxJson)
    {
        var unit = context.Unit;
        if (context.Script("build") is { } script)
            return ([new Evidence(unit.ManifestPath, $"scripts.build is '{script}'", DetectorName, EvidenceTiers.OwnManifest)], null);

        if (context.Package is { } pkg && pkg.TryGetProperty("nx", out var nxField) && HasBuildTarget(nxField))
            return ([new Evidence(unit.ManifestPath, "its nx field declares a build target", DetectorName, EvidenceTiers.OwnManifest)], null);

        var projectJson = RepositoryPath.Combine(unit.AppRoot, "project.json")!;
        if (SnapshotManifests.FileExists(context.Snapshot, projectJson))
        {
            if (!context.Snapshot.TryReadText(projectJson, out var text) || SnapshotManifests.ParseJsonObject(text) is not { } project)
                return ([], $"'{projectJson}' could not be read, and it may declare the build target Nx would run");
            if (HasBuildTarget(project))
                return ([new Evidence(projectJson, "targets.build is declared", DetectorName, EvidenceTiers.ExplicitConfig)], null);
        }
        else if (SnapshotManifests.CouldNotLook(context.Snapshot, projectJson))
        {
            return ([], $"the repository listing could not show whether '{projectJson}' exists, and it may declare the build target Nx would run");
        }

        if (!context.Snapshot.TryReadText(nxJson, out var nxText) || SnapshotManifests.ParseJsonObject(nxText) is not { } nx)
            return ([], $"'{nxJson}' could not be read, so whether an Nx plugin infers a build target for '{unit.AppRoot}' is unknown");

        if (!nx.TryGetProperty("plugins", out var plugins) || plugins.ValueKind != JsonValueKind.Array)
            return ([], null);

        foreach (var entry in plugins.EnumerateArray())
        {
            var (name, buildTargetName) = entry.ValueKind switch
            {
                JsonValueKind.String => (entry.GetString(), null),
                JsonValueKind.Object => (SnapshotManifests.StringProperty(entry, "plugin"),
                    entry.TryGetProperty("options", out var options) && options.ValueKind == JsonValueKind.Object
                        ? SnapshotManifests.StringProperty(options, "buildTargetName")
                        : null),
                _ => (null, null),
            };
            // A plugin told to name its target something else infers no "build" for nx build to run.
            if (name is null || (buildTargetName is not null && buildTargetName != "build"))
                continue;

            var configGlobs = NxInferringPlugins.FirstOrDefault(p => p.Plugin == name).ConfigGlobs;
            if (configGlobs is null)
                continue;

            var config = context.FilesInAppRoot.FirstOrDefault(f =>
                !f.Relative.Contains('/') && configGlobs.Any(g => WorkspaceGlob.IsMatch(g, f.Relative)));
            if (config.Path is not null)
                return ([
                    new Evidence(nxJson, $"plugin {name} infers a build target", DetectorName, EvidenceTiers.ExplicitConfig),
                    new Evidence(config.Path, $"{config.Relative} is committed", DetectorName, EvidenceTiers.ConfigFileOnly),
                ], null);
        }

        return ([], null);
    }

    private static bool HasBuildTarget(JsonElement element) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty("targets", out var targets)
        && targets.ValueKind == JsonValueKind.Object
        && targets.TryGetProperty("build", out _);

    /// <summary>Nx names a project from its <c>project.json</c>, else its package name.</summary>
    private static string? NxProjectName(UnitContext context)
    {
        var projectJson = RepositoryPath.Combine(context.Unit.AppRoot, "project.json")!;
        if (context.Snapshot.TryReadText(projectJson, out var text)
            && SnapshotManifests.ParseJsonObject(text) is { } project
            && SnapshotManifests.StringProperty(project, "name") is { Length: > 0 } name)
            return name;
        return string.IsNullOrEmpty(context.Unit.Name) ? null : context.Unit.Name;
    }

    /// <summary>
    /// A static bundle has no start command; its <c>start</c> script is a dev server (<c>ng serve</c>,
    /// <c>vite</c>), which is what the legacy server detector's front-end SPA check recognised.
    /// </summary>
    private static DetectedValue<string> StartCommand(UnitContext context, FrameworkRecord record, Evidence[] frameworkEvidence)
    {
        var start = context.Script("start");
        if (record.Role == UnitRole.Website && record.Defaults.StartCommand is null)
            return DetectedValue<string>.NotApplicable(start is null
                ? $"{record.Slug} builds files that are served as they are; nothing is started"
                : $"{record.Slug} builds files that are served as they are; scripts.start ('{start}') is a development server");

        if (start is not null)
            return DetectedValue<string>.Detected($"{context.Runner} run start", 0.9,
                new Evidence(context.Unit.ManifestPath, $"scripts.start is '{start}'", DetectorName, EvidenceTiers.OwnManifest));

        if (record.Defaults.StartsEntryWithBun)
            return BunEntryStart(context, frameworkEvidence);

        if (record.Defaults.StartCommand is { } fallback)
            return DetectedValue<string>.Defaulted(fallback,
                $"'{context.Unit.ManifestPath}' declares no start script, so {record.Slug}'s own start command is used",
                frameworkEvidence);

        return DetectedValue<string>.Inconclusive(
            $"'{context.Unit.ManifestPath}' declares no start script, and {record.Slug} has no standard one", frameworkEvidence);
    }

    /// <summary>
    /// A Bun server with no start script is started as Bun starts it: <c>bun run &lt;module&gt;</c> (plan item
    /// 2.25). Settled only when a Bun lockfile is committed — that is what makes Nixpacks install Bun; with
    /// only <c>@types/bun</c> it installs with npm, and a <c>bun run</c> start fails with no binary to run.
    /// </summary>
    private static DetectedValue<string> BunEntryStart(UnitContext context, Evidence[] frameworkEvidence)
    {
        var manifest = context.Unit.ManifestPath;
        var entry = context.Entry;
        if (LockfileEvidence(PackageManagerNames.Bun, context) is not { } lockfile)
            return DetectedValue<string>.Inconclusive(
                $"'{manifest}' declares no start script, and no bun.lock or bun.lockb is committed: Nixpacks would install "
                + $"with npm and have no bun to run {(entry.Entry is { } e ? $"'{e}'" : "the app")} with",
                frameworkEvidence);

        if (entry.Evidence is { } named)
            return DetectedValue<string>.Detected($"bun run {entry.Entry}", 0.9, named, lockfile);

        return DetectedValue<string>.Inconclusive(entry.Unseen is { } unseen
                ? $"'{manifest}' declares no start script, and the repository listing could not show whether '{unseen}', the file it names for bun to run, exists"
                : $"'{manifest}' declares no start script, and no module or main field names a committed file for bun to run",
            frameworkEvidence);
    }

    private static DetectedValue<int> Port(FrameworkRecord record, Evidence[] frameworkEvidence) =>
        record.Defaults.Port is { } port
            ? DetectedValue<int>.Defaulted(port,
                $"{record.Slug} listens on {port} by default; DeployAI sets the port itself, so this is evidence for that value",
                frameworkEvidence)
            : DetectedValue<int>.NotApplicable($"{record.Slug} builds files that are served as they are; it listens on no port of its own");

    private static DetectedValue<string> OutputDirectory(
        UnitContext context,
        FrameworkRecord record,
        Evidence[] frameworkEvidence,
        List<Ambiguity> ambiguities)
    {
        var appRoot = context.Unit.AppRoot;
        switch (record.Slug)
        {
            case "angular":
                return AngularOutput(context, frameworkEvidence, ambiguities);
            case "vite":
                return ViteConfigReader.OutputDirectory(context.Snapshot, appRoot, frameworkEvidence);
        }

        if (record.Defaults.OutputDirectory is not { } output)
            return DetectedValue<string>.NotApplicable($"a {record.Slug} server is run, not published as files");

        return DetectedValue<string>.Defaulted(AppRootPath.Resolve(appRoot, output)!,
            output == "." ? "a static site is published from the directory it is in" : $"{record.Slug}'s default output directory",
            frameworkEvidence);
    }

    private static DetectedValue<string> AngularOutput(UnitContext context, Evidence[] frameworkEvidence, List<Ambiguity> ambiguities)
    {
        var appRoot = context.Unit.AppRoot;
        var workspace = AngularWorkspaceReader.Read(context.Snapshot, appRoot);
        if (workspace is null)
            return DetectedValue<string>.Inconclusive(
                $"there is no angular.json in {(appRoot.Length == 0 ? "the repository root" : $"'{appRoot}'")} to read the output path from",
                frameworkEvidence);

        if (workspace.UnreadReason is { } unread)
            return DetectedValue<string>.Inconclusive($"{unread}, so where the application builds to is unknown",
                new Evidence(workspace.Path, "angular.json is committed but was not read", DetectorName, EvidenceTiers.ConfigFileOnly));

        var applications = workspace.Applications;
        if (applications.Count == 0)
            return DetectedValue<string>.Inconclusive($"'{workspace.Path}' lists no application project",
                new Evidence(workspace.Path, "angular.json lists no application project", DetectorName, EvidenceTiers.ExplicitConfig));

        var evidence = applications
            .Select(a => new Evidence(workspace.Path, a.Fact, DetectorName, EvidenceTiers.ExplicitConfig))
            .ToArray();
        if (applications.Count > 1)
        {
            var names = applications.Select(a => a.Name).ToList();
            var reason = $"'{workspace.Path}' has {names.Count} applications ({string.Join(", ", names)}); "
                         + "which one deploys decides the output directory";
            // Choosing one of these still leaves the output unknown, and this reason is what the field
            // keeps once the question is answered: it has to say why, not ask a question that is gone.
            var outside = applications.Where(a => a.OutputDirectory is null).Select(a => $"'{a.Name}'").ToList();
            if (outside.Count > 0)
                reason += $"; {string.Join(" and ", outside)} {(outside.Count == 1 ? "builds" : "build")} outside the repository, "
                          + "so choosing it leaves the output directory unknown";
            ambiguities.Add(new Ambiguity(AngularProjectField, appRoot, names, reason, AngularAlternatives(context, workspace)));
            return DetectedValue<string>.Inconclusive(reason, evidence);
        }

        var app = applications[0];
        if (app.OutputDirectory is null)
            return DetectedValue<string>.Inconclusive(
                $"project '{app.Name}' in '{workspace.Path}' builds outside the repository", evidence);

        return app.IsDefault
            ? DetectedValue<string>.Defaulted(app.OutputDirectory,
                $"project '{app.Name}' sets no outputPath, so Angular's default is used", evidence)
            : DetectedValue<string>.Detected(app.OutputDirectory, 0.95, evidence);
    }

    /// <summary>
    /// What choosing each application sets: its output directory and a build command that names it
    /// (plan item 1.42). The answer is applied after detection, which cannot read angular.json again, so
    /// the question carries both. A bare <c>ng build</c> builds the workspace's default project, which is
    /// how a workspace with a library listed first came to publish the library (D17).
    /// </summary>
    private static IReadOnlyDictionary<string, IReadOnlyList<CandidateValue>> AngularAlternatives(UnitContext context, AngularWorkspaceRead workspace)
    {
        var appRoot = context.Unit.AppRoot;
        var names = workspace.Applications.Select(a => a.Name).ToHashSet(StringComparer.Ordinal);
        var alternatives = new Dictionary<string, IReadOnlyList<CandidateValue>>(StringComparer.Ordinal);
        foreach (var app in workspace.Applications.OrderBy(a => a.Name, StringComparer.Ordinal))
        {
            var values = new List<CandidateValue>();
            // An application that builds outside the repository sets no output: the field stays the
            // question it is, and is asked as one.
            if (app.OutputDirectory is { } output)
                values.Add(new CandidateValue(appRoot, SpecOverrideFields.OutputDirectory, output,
                    new Evidence(workspace.Path, app.Fact, DetectorName, EvidenceTiers.ExplicitConfig)));
            var (command, fact, source) = AngularBuildCommand(context, app.Name, names, workspace.Path);
            values.Add(new CandidateValue(appRoot, SpecOverrideFields.BuildCommand, command,
                new Evidence(source, fact, DetectorName, EvidenceTiers.ExplicitConfig)));
            alternatives[app.Name] = values;
        }

        return alternatives;
    }

    /// <summary>
    /// The command that builds application <paramref name="name"/> in the image DeployAI generates. A
    /// bare <c>ng build admin</c> cannot run there: the image installs with <c>npm ci</c> and never puts
    /// <c>node_modules/.bin</c> on <c>PATH</c>, so it fails with "ng: not found"; and the website
    /// provisioner keeps only a command that starts with <c>npm </c>, so it was dropped for
    /// <c>npm run build</c>, which built the default project while the output directory named the chosen
    /// one. A <c>scripts.build</c> that ends in <c>ng build</c> takes the name as its argument
    /// (<c>npm run build -- admin</c>), keeping whatever runs before it; otherwise the package manager
    /// runs the workspace's own <c>ng</c> (<c>npm exec -- ng build admin</c>).
    /// </summary>
    private static (string Command, string Fact, string Source) AngularBuildCommand(
        UnitContext context, string name, IReadOnlySet<string> applications, string workspacePath)
    {
        if (context.Script("build") is { } script && EndsInBareNgBuild(script, applications))
            return ($"{context.Runner} run build -- {name}",
                $"scripts.build is '{script}', and project '{name}' is an application",
                context.Unit.ManifestPath);

        var exec = context.Runner switch
        {
            "pnpm" => "pnpm exec ng",
            "yarn" => "yarn ng",
            "bun" => "bunx ng",
            _ => "npm exec -- ng",
        };
        return ($"{exec} build {name}", $"project '{name}' is an application", workspacePath);
    }

    /// <summary>
    /// Whether <paramref name="script"/>'s last command is <c>ng build</c> naming no project, so an
    /// argument appended by <c>run build -- name</c> reaches it. One that already names a project, or
    /// runs something after the build, would receive the name somewhere it means something else.
    /// </summary>
    private static bool EndsInBareNgBuild(string script, IReadOnlySet<string> applications)
    {
        var last = script.Split(["&&", "||", ";", "|"], StringSplitOptions.None)[^1].Trim();
        var tokens = last.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var start = tokens.Length > 0 && tokens[0] == "npx" ? 1 : 0;
        return tokens.Length >= start + 2
               && tokens[start] == "ng"
               && tokens[start + 1] == "build"
               && !tokens.Skip(start + 2).Any(applications.Contains);
    }

    // ---- Whole-unit answers -------------------------------------------------------------------------

    /// <summary>
    /// Matches of more than one role. The table does not pick: a Next app started by an Express
    /// custom server is a real question, and table order is not an answer to it. What does not depend
    /// on the role (install, an explicit build or start script) is still answered.
    /// </summary>
    private static NodeUnitDetection Ambiguous(
        UnitContext context,
        WorkspaceRoot workspace,
        DetectedValue<string> install,
        IReadOnlyList<(FrameworkRecord Record, Evidence[] Evidence)> pool)
    {
        var candidates = pool
            .Select(m => UnitRoles.ToDeploymentPartRole(m.Record.Role) ?? m.Record.Role.ToString().ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var described = string.Join(" and ", pool.Select(m => $"{m.Record.Slug} ({m.Record.Role.ToString().ToLowerInvariant()})"));
        var reason = $"'{context.Unit.ManifestPath}' matches {described}, so whether this unit is a "
                     + $"{string.Join(" or ", candidates)} is the user's choice";
        var evidence = pool.SelectMany(m => m.Evidence).Distinct().ToArray();

        var start = context.Script("start") is { } script
            ? DetectedValue<string>.Detected($"{context.Runner} run start", 0.9,
                new Evidence(context.Unit.ManifestPath, $"scripts.start is '{script}'", DetectorName, EvidenceTiers.OwnManifest))
            : DetectedValue<string>.Inconclusive(reason, evidence);

        return new NodeUnitDetection(
            null,
            DetectedValue<string>.Inconclusive(reason, evidence),
            DetectedValue<string>.Inconclusive(reason, evidence),
            install,
            BuildCommand(context, workspace, null, evidence),
            start,
            DetectedValue<int>.Inconclusive(reason, evidence),
            null,
            [new Ambiguity(SpecOverrideFields.Role, context.Unit.AppRoot, candidates, reason)]);
    }

    private static NodeUnitDetection AllInconclusive(string reason) => new(
        null,
        DetectedValue<string>.Inconclusive(reason),
        DetectedValue<string>.Inconclusive(reason),
        DetectedValue<string>.Inconclusive(reason),
        DetectedValue<string>.Inconclusive(reason),
        DetectedValue<string>.Inconclusive(reason),
        DetectedValue<int>.Inconclusive(reason),
        null,
        []);

    private static NodeUnitDetection AllNotApplicable(string reason) => new(
        null,
        DetectedValue<string>.NotApplicable(reason),
        DetectedValue<string>.NotApplicable(reason),
        DetectedValue<string>.NotApplicable(reason),
        DetectedValue<string>.NotApplicable(reason),
        DetectedValue<string>.NotApplicable(reason),
        DetectedValue<int>.NotApplicable(reason),
        null,
        []);

    /// <summary>The command that runs a package script under <paramref name="workspace"/>'s package manager.</summary>
    internal static string RunnerFor(WorkspaceRoot workspace) => workspace.Manager.Value switch
    {
        PackageManagerNames.Pnpm => "pnpm",
        PackageManagerNames.Yarn or PackageManagerNames.YarnBerry => "yarn",
        PackageManagerNames.Bun => "bun",
        _ => "npm",
    };

    /// <summary>One unit's manifest and files, read once.</summary>
    private sealed class UnitContext
    {
        public UnitContext(Unit unit, WorkspaceRoot workspace, RepositorySnapshot snapshot, JsonElement? package)
        {
            Unit = unit;
            Snapshot = snapshot;
            Package = package;
            Workspace = workspace;
            Runner = RunnerFor(workspace);
            _entry = new Lazy<EntryRead>(() => ReadEntry(unit, snapshot, package));
            Scripts = package is { } pkg && pkg.TryGetProperty("scripts", out var scripts) && scripts.ValueKind == JsonValueKind.Object
                ? scripts.EnumerateObject()
                    .Where(s => s.Value.ValueKind == JsonValueKind.String)
                    .Select(s => (s.Name, s.Value.GetString() ?? ""))
                    .ToList()
                : [];
            FilesInAppRoot = SnapshotManifests.KnownFiles(snapshot)
                .Where(f => f != unit.AppRoot && RepositoryPath.IsUnder(f, unit.AppRoot))
                .Select(f => (Path: f, Relative: unit.AppRoot.Length == 0 ? f : f[(unit.AppRoot.Length + 1)..]))
                .ToList();
        }

        private readonly Lazy<EntryRead> _entry;

        public Unit Unit { get; }
        public WorkspaceRoot Workspace { get; }
        public RepositorySnapshot Snapshot { get; }

        /// <summary>The <c>module</c> / <c>main</c> file, read once on first use.</summary>
        public EntryRead Entry => _entry.Value;
        public JsonElement? Package { get; }
        public IReadOnlyList<(string Name, string Body)> Scripts { get; }
        public IReadOnlyList<(string Path, string Relative)> FilesInAppRoot { get; }

        /// <summary>Paths a rule needed to be absent that the listing could not vouch for.</summary>
        public List<string> CouldNotLook { get; } = [];

        /// <summary>The non-blank body of script <paramref name="name"/>, or <c>null</c>.</summary>
        public string? Script(string name) =>
            Scripts.FirstOrDefault(s => s.Name == name) is { Name: not null } s && !string.IsNullOrWhiteSpace(s.Body) ? s.Body : null;

        /// <summary>The command that runs a package script under the workspace's package manager.</summary>
        public string Runner { get; }
    }
}

/// <summary>Turns a path written relative to an app root into a path from the repository root.</summary>
internal static class AppRootPath
{
    /// <summary>
    /// <paramref name="relative"/> resolved against <paramref name="appRoot"/>, following <c>..</c>
    /// (<c>web</c> + <c>../server/wwwroot</c> is <c>server/wwwroot</c>). <c>null</c> when it is
    /// absolute or climbs out of the repository.
    /// </summary>
    internal static string? Resolve(string appRoot, string relative)
    {
        var trimmed = relative.Trim().Replace('\\', '/');
        if (trimmed.StartsWith('/') || (trimmed.Length > 1 && trimmed[1] == ':'))
            return null;

        var segments = (RepositoryPath.Normalize(appRoot) ?? "").Split('/', StringSplitOptions.RemoveEmptyEntries).ToList();
        foreach (var segment in trimmed.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == ".")
                continue;
            if (segment == "..")
            {
                if (segments.Count == 0)
                    return null;
                segments.RemoveAt(segments.Count - 1);
                continue;
            }

            segments.Add(segment);
        }

        return string.Join('/', segments);
    }
}
