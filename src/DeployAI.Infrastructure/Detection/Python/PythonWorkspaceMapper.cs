using DeployAI.Core.Detection;

namespace DeployAI.Infrastructure.Detection.Python;

/// <summary>
/// uv workspaces (plan item 1.37; research §4, the Python row): a <c>pyproject.toml</c> declaring
/// <c>[tool.uv.workspace] members = [...]</c> is a <see cref="WorkspaceRoot"/> whose members install
/// together from it, with uv's lockfile at the root.
/// </summary>
/// <remarks>
/// <para>
/// Without this mapper each member fell to <see cref="ManifestFallback"/> as a workspace of its own
/// directory, so a member's build context stopped at its own folder: the root's <c>uv.lock</c> and the
/// libraries it installs from the workspace (<c>core = { workspace = true }</c>) were outside it, and
/// <c>uv sync --frozen</c> could not run.
/// </para>
/// <para>
/// The root is <see cref="UnitKind.Tooling"/> when it has no <c>[project]</c> table of its own — it only
/// gathers members, as a Turborepo root does (D4) — and an ordinary unit when it is also a package.
/// Every Python manifest in the root's and each member's directory is claimed, so the fallback never
/// makes a second unit of a member's <c>requirements.txt</c>.
/// </para>
/// </remarks>
internal sealed class PythonWorkspaceMapper : IWorkspaceMapper
{
    private const string Pyproject = "pyproject.toml";
    private const string UvLock = "uv.lock";

    /// <summary>The manifests a Python unit's directory may hold, read together (as <see cref="ManifestFallback"/> does).</summary>
    private static readonly string[] PythonManifests = [Pyproject, "Pipfile", "requirements.txt"];

    /// <inheritdoc />
    public WorkspaceMapperOutput Map(RepositorySnapshot snapshot, ISet<string> claimedManifests)
    {
        var known = SnapshotManifests.KnownFiles(snapshot);
        var pyprojects = known.Where(f => RepositoryPath.FileName(f) == Pyproject).ToList();
        var pyprojectDirs = pyprojects.Select(f => RepositoryPath.Parent(f)!).ToList();

        var workspaces = new List<WorkspaceRoot>();
        var units = new List<Unit>();
        var reasons = new List<string>();

        // Shallowest first: a nested workspace inside a member is that member's business, and it is claimed.
        foreach (var manifest in pyprojects.OrderBy(p => p.Count(c => c == '/')).ThenBy(p => p, StringComparer.Ordinal))
        {
            if (claimedManifests.Contains(manifest))
                continue;
            var root = RepositoryPath.Parent(manifest)!;

            if (!snapshot.TryReadText(manifest, out var text) || TomlLite.Parse(text) is not { } document)
            {
                // "Could not look" must not read as "not a workspace": the packages below it are still
                // mapped, each on its own, and this says why they are not grouped.
                if (pyprojectDirs.Any(d => d != root && RepositoryPath.IsUnder(d, root)))
                    reasons.Add($"'{manifest}' could not be {(snapshot.TryReadText(manifest, out _) ? "parsed" : "read")}, so whether it "
                                + "declares a uv workspace is unknown. The Python packages below it are mapped as separate units.");
                continue;
            }

            if (document.Table("tool.uv.workspace") is not { } declaration
                || declaration.StringArray("members") is not { Count: > 0 } globs)
                continue;

            var patterns = globs.Concat((declaration.StringArray("exclude") ?? []).Select(e => "!" + e)).ToList();
            var members = WorkspaceGlob.Expand(root, patterns, pyprojectDirs)
                .Where(dir => !claimedManifests.Contains(RepositoryPath.Combine(dir, Pyproject)!))
                .ToList();

            var lockfile = RepositoryPath.Combine(root, UvLock)!;
            var hasLock = SnapshotManifests.FileExists(snapshot, lockfile);
            var evidence = new List<Evidence>
            {
                new(manifest, $"[tool.uv.workspace] declares members {string.Join(", ", globs)}", SnapshotManifests.Detector, EvidenceTiers.ExplicitConfig),
            };
            if (hasLock)
                evidence.Add(new Evidence(lockfile, $"{UvLock} is committed", SnapshotManifests.Detector, EvidenceTiers.OwnManifest));

            workspaces.Add(new WorkspaceRoot(
                root,
                Ecosystem.Python,
                DetectedValue<string>.Detected(PackageManagerNames.Uv, 1.0, evidence.ToArray()),
                manifest,
                hasLock ? lockfile : null,
                globs.ToList(),
                []));

            var parsed = new List<(string Manifest, TomlTable? Document, UnitKind Kind)>
            {
                (manifest, document, document.Table("project") is null ? UnitKind.Tooling : UnitKind.Unknown),
            };
            foreach (var member in members)
            {
                var memberManifest = RepositoryPath.Combine(member, Pyproject)!;
                var memberDocument = snapshot.TryReadText(memberManifest, out var memberText) ? TomlLite.Parse(memberText) : null;
                if (memberDocument is null)
                    reasons.Add(SnapshotManifests.UnreadReason(snapshot, memberManifest)
                                ?? $"'{memberManifest}' could not be parsed as TOML. The unit there is kept, but nothing in that file was used.");
                parsed.Add((memberManifest, memberDocument, UnitKind.Unknown));
            }

            units.AddRange(BuildUnits(root, document, parsed));

            foreach (var directory in parsed.Select(p => RepositoryPath.Parent(p.Manifest)!))
            {
                foreach (var file in PythonManifests.Select(m => RepositoryPath.Combine(directory, m)!))
                {
                    if (SnapshotManifests.FileExists(snapshot, file))
                        claimedManifests.Add(file);
                }
            }
        }

        return new WorkspaceMapperOutput(workspaces, units, [], reasons);
    }

    /// <summary>
    /// One unit per manifest, with an edge wherever a member's <c>[project].dependencies</c> names a
    /// package that <c>[tool.uv.sources]</c> (the root's or its own) takes from the workspace.
    /// </summary>
    private static IEnumerable<Unit> BuildUnits(
        string root, TomlTable rootDocument, IReadOnlyList<(string Manifest, TomlTable? Document, UnitKind Kind)> parsed)
    {
        var rootsByName = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (manifest, document, _) in parsed)
        {
            if (PackageName(document) is { } name)
                rootsByName.TryAdd(PythonDependencies.Normalize(name), RepositoryPath.Parent(manifest)!);
        }

        var workspaceSources = WorkspaceSources(rootDocument);
        foreach (var (manifest, document, kind) in parsed)
        {
            var appRoot = RepositoryPath.Parent(manifest)!;
            var sources = new HashSet<string>(workspaceSources.Concat(document is null ? [] : WorkspaceSources(document)), StringComparer.Ordinal);
            var dependsOn = (document?.Table("project")?.StringArray("dependencies") ?? [])
                .Select(PythonDependencies.NameOf)
                .Where(n => n is not null && sources.Contains(n))
                .Select(n => rootsByName.GetValueOrDefault(n!))
                .Where(r => r is not null && r != appRoot)
                .Select(r => r!)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(r => r, StringComparer.Ordinal)
                .ToList();

            yield return new Unit(
                appRoot,
                PackageName(document),
                Ecosystem.Python,
                manifest,
                root,
                kind,
                dependsOn,
                SnapshotManifests.IsInExampleDirectory(appRoot),
                document is not null);
        }
    }

    private static string? PackageName(TomlTable? document) =>
        document?.Table("project")?.String("name") ?? document?.Table("tool.poetry")?.String("name");

    /// <summary>The (normalised) package names <c>[tool.uv.sources]</c> marks <c>{ workspace = true }</c>.</summary>
    private static IEnumerable<string> WorkspaceSources(TomlTable document)
    {
        if (document.Table("tool.uv.sources") is not { } sources)
            yield break;
        foreach (var key in sources.Keys)
        {
            if (sources.Get(key) is TomlTable source && source.Bool("workspace") == true)
                yield return PythonDependencies.Normalize(key);
        }
    }
}
