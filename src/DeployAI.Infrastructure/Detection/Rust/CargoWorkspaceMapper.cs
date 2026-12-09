using DeployAI.Core.Detection;

namespace DeployAI.Infrastructure.Detection.Rust;

/// <summary>
/// Cargo workspaces (plan item 1.40; research §4, the Rust row): a <c>Cargo.toml</c> with
/// <c>[workspace] members = [...]</c> is a <see cref="WorkspaceRoot"/>; its member globs, minus
/// <c>exclude</c>, are units, and a dependency written <c>{ path = "../x" }</c> is an edge.
/// </summary>
/// <remarks>
/// <para>
/// A workspace builds from its root: <c>Cargo.lock</c> and <c>target/</c> are there, and a member's path
/// dependencies are usually beside it. Mapped by the fallback, each member was a workspace of its own
/// directory and its build context could reach neither.
/// </para>
/// <para>
/// The root is <see cref="UnitKind.Tooling"/> when it is a virtual manifest (no <c>[package]</c>) — it
/// only gathers members, as a Turborepo root does (D4) — and an ordinary unit when it is also a crate.
/// </para>
/// </remarks>
internal sealed class CargoWorkspaceMapper : IWorkspaceMapper
{
    private const string CargoToml = "Cargo.toml";
    private const string CargoLock = "Cargo.lock";

    /// <summary>The tables whose entries are dependencies a build needs.</summary>
    private static readonly string[] DependencyTables = ["dependencies", "build-dependencies"];

    /// <inheritdoc />
    public WorkspaceMapperOutput Map(RepositorySnapshot snapshot, ISet<string> claimedManifests)
    {
        var known = SnapshotManifests.KnownFiles(snapshot);
        var manifests = known.Where(f => RepositoryPath.FileName(f) == CargoToml).ToList();
        var crateDirs = manifests.Select(f => RepositoryPath.Parent(f)!).ToList();

        var workspaces = new List<WorkspaceRoot>();
        var units = new List<Unit>();
        var reasons = new List<string>();

        foreach (var manifest in manifests.OrderBy(p => p.Count(c => c == '/')).ThenBy(p => p, StringComparer.Ordinal))
        {
            if (claimedManifests.Contains(manifest))
                continue;
            var root = RepositoryPath.Parent(manifest)!;

            if (!snapshot.TryReadText(manifest, out var text) || TomlLite.Parse(text) is not { } document)
            {
                if (crateDirs.Any(d => d != root && RepositoryPath.IsUnder(d, root)))
                    reasons.Add($"'{manifest}' could not be {(snapshot.TryReadText(manifest, out _) ? "parsed" : "read")}, so whether it "
                                + "declares a Cargo workspace is unknown. The Rust crates below it are mapped as separate units.");
                continue;
            }

            if (document.Table("workspace") is not { } declaration
                || declaration.StringArray("members") is not { Count: > 0 } globs)
                continue;

            var patterns = globs.Concat((declaration.StringArray("exclude") ?? []).Select(e => "!" + e)).ToList();
            var members = WorkspaceGlob.Expand(root, patterns, crateDirs)
                .Where(dir => !claimedManifests.Contains(RepositoryPath.Combine(dir, CargoToml)!))
                .ToList();

            var lockfile = RepositoryPath.Combine(root, CargoLock)!;
            var hasLock = SnapshotManifests.FileExists(snapshot, lockfile);
            var evidence = new List<Evidence>
            {
                new(manifest, $"[workspace] declares members {string.Join(", ", globs)}", SnapshotManifests.Detector, EvidenceTiers.ExplicitConfig),
            };
            if (hasLock)
                evidence.Add(new Evidence(lockfile, $"{CargoLock} is committed", SnapshotManifests.Detector, EvidenceTiers.OwnManifest));

            workspaces.Add(new WorkspaceRoot(
                root,
                Ecosystem.Rust,
                DetectedValue<string>.Detected(PackageManagerNames.Cargo, 1.0, evidence.ToArray()),
                manifest,
                hasLock ? lockfile : null,
                globs.ToList(),
                []));

            var parsed = new List<(string Manifest, TomlTable? Document, UnitKind Kind)>
            {
                (manifest, document, document.Table("package") is null ? UnitKind.Tooling : UnitKind.Unknown),
            };
            foreach (var member in members)
            {
                var memberManifest = RepositoryPath.Combine(member, CargoToml)!;
                var memberDocument = snapshot.TryReadText(memberManifest, out var memberText) ? TomlLite.Parse(memberText) : null;
                if (memberDocument is null)
                    reasons.Add(SnapshotManifests.UnreadReason(snapshot, memberManifest)
                                ?? $"'{memberManifest}' could not be parsed as TOML. The unit there is kept, but nothing in that file was used.");
                parsed.Add((memberManifest, memberDocument, UnitKind.Unknown));
            }

            var workspaceDependencies = declaration.Table("dependencies");
            foreach (var (memberManifest, memberDocument, kind) in parsed)
            {
                var appRoot = RepositoryPath.Parent(memberManifest)!;
                units.Add(new Unit(
                    appRoot,
                    memberDocument?.Table("package")?.String("name"),
                    Ecosystem.Rust,
                    memberManifest,
                    root,
                    kind,
                    PathDependencies(memberDocument, appRoot, root, workspaceDependencies, crateDirs),
                    SnapshotManifests.IsInExampleDirectory(appRoot),
                    memberDocument is not null));
                claimedManifests.Add(memberManifest);
            }
        }

        return new WorkspaceMapperOutput(workspaces, units, [], reasons);
    }

    /// <summary>
    /// The crate directories <paramref name="document"/> depends on by path: <c>{ path = "../x" }</c>,
    /// resolved from the crate, and <c>{ workspace = true }</c> where the workspace's own entry has a
    /// path, resolved from the root.
    /// </summary>
    private static IReadOnlyList<string> PathDependencies(
        TomlTable? document, string appRoot, string root, TomlTable? workspaceDependencies, IReadOnlyList<string> crateDirs)
    {
        if (document is null)
            return [];

        var found = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var table in DependencyTables.Select(document.Table).Where(t => t is not null))
        {
            foreach (var key in table!.Keys)
            {
                if (table.Get(key) is not TomlTable spec)
                    continue;
                string? directory = null;
                if (spec.String("path") is { } path)
                    directory = SnapshotManifests.ResolveLocalDirectory(appRoot, path);
                else if (spec.Bool("workspace") == true && workspaceDependencies?.Get(key) is TomlTable shared
                                                         && shared.String("path") is { } sharedPath)
                    directory = SnapshotManifests.ResolveLocalDirectory(root, sharedPath);

                if (directory is not null && directory != appRoot && crateDirs.Contains(directory))
                    found.Add(directory);
            }
        }

        return found.ToList();
    }
}
