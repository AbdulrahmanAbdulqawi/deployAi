using System.Text.Json;
using DeployAI.Core.Detection;
using YamlDotNet.RepresentationModel;

namespace DeployAI.Infrastructure.Detection;

/// <summary>
/// JavaScript workspaces: npm, Yarn and Bun (<c>package.json#workspaces</c>), pnpm
/// (<c>pnpm-workspace.yaml</c>), Lerna (<c>lerna.json</c>) and Rush (<c>rush.json</c>), with Turbo and
/// Nx recorded as orchestrators (research §4.1).
/// </summary>
/// <remarks>
/// <para>
/// A workspace's members are installed together from its root, so each member unit carries the
/// root's path. The root's own <c>package.json</c> becomes a <see cref="UnitKind.Tooling"/> unit: it
/// is where <c>turbo build</c> lives, not an application. D4 in
/// <c>docs/research/deployat-current-detection.md</c> is the cost of not knowing that — a Turborepo
/// root was deployed as a Node server started with <c>npm run dev</c>.
/// </para>
/// <para>
/// The package manager is never a silent npm: research §6.1 step 7. A <c>packageManager</c> field is
/// explicit configuration; a lockfile is the next best thing; <c>.yarnrc.yml</c> alone still says
/// Yarn Berry (fixture 25, which a lockfile-only rule calls npm); and when nothing points anywhere
/// the result is a <see cref="DetectionStatus.Defaulted"/> npm that says why.
/// </para>
/// </remarks>
internal sealed class NodeWorkspaceMapper : IWorkspaceMapper
{
    private const string PackageJson = "package.json";
    private const string PnpmWorkspace = "pnpm-workspace.yaml";
    private const string LernaJson = "lerna.json";
    private const string RushJson = "rush.json";

    /// <summary>Lockfiles in the order they decide the manager.</summary>
    private static readonly (string File, string Manager)[] Lockfiles =
    [
        ("pnpm-lock.yaml", PackageManagerNames.Pnpm),
        ("bun.lock", PackageManagerNames.Bun),
        ("bun.lockb", PackageManagerNames.Bun),
        ("yarn.lock", PackageManagerNames.Yarn),
        ("package-lock.json", PackageManagerNames.Npm),
    ];

    /// <summary>The managers a <c>packageManager</c> field may name and be believed.</summary>
    private static readonly HashSet<string> NodeManagers = new(StringComparer.Ordinal)
    {
        PackageManagerNames.Npm, PackageManagerNames.Pnpm, PackageManagerNames.Yarn,
        PackageManagerNames.YarnBerry, PackageManagerNames.Bun,
    };

    private static readonly (string File, string Orchestrator)[] OrchestratorFiles =
    [
        ("turbo.json", OrchestratorNames.Turbo),
        ("nx.json", OrchestratorNames.Nx),
        (LernaJson, OrchestratorNames.Lerna),
        (RushJson, OrchestratorNames.Rush),
    ];

    /// <inheritdoc />
    public WorkspaceMapperOutput Map(RepositorySnapshot snapshot, ISet<string> claimedManifests)
    {
        var known = SnapshotManifests.KnownFiles(snapshot);
        var packageDirs = known
            .Where(f => RepositoryPath.FileName(f) == PackageJson)
            .Select(f => RepositoryPath.Parent(f)!)
            .ToList();

        var workspaces = new List<WorkspaceRoot>();
        var units = new List<Unit>();
        var reasons = new List<string>();

        foreach (var root in CandidateRoots(snapshot, known))
        {
            var rootManifest = RepositoryPath.Combine(root, PackageJson)!;
            if (claimedManifests.Contains(rootManifest))
                continue; // already a member of an enclosing workspace

            var declaration = ReadDeclaration(snapshot, root, reasons);
            if (declaration is null)
                continue;

            var members = WorkspaceGlob.Expand(root, declaration.Globs, packageDirs)
                .Where(dir => !claimedManifests.Contains(RepositoryPath.Combine(dir, PackageJson)!))
                .ToList();

            var (manager, lockfile) = DetectManager(snapshot, root);
            workspaces.Add(new WorkspaceRoot(
                root,
                Ecosystem.Node,
                manager,
                declaration.ManifestPath,
                lockfile,
                declaration.Globs,
                Orchestrators(snapshot, root)));

            // The root is tooling only when it gathers other packages and is not one of them. pnpm 10
            // keeps settings such as onlyBuiltDependencies in pnpm-workspace.yaml (and
            // `pnpm approve-builds` writes them there), so a single-app repository routinely carries a
            // workspace marker that declares no members; `"workspaces": []` is the npm equivalent.
            // Calling that root Tooling is D4 in reverse: the repository's only application would be
            // non-deployable. A root listed among its own members ('.') is likewise a real package.
            var rootKind = members.Count > 0 && !WorkspaceGlob.IncludesRoot(declaration.Globs)
                ? UnitKind.Tooling
                : UnitKind.Unknown;

            var manifests = new List<(string Path, UnitKind Kind)>();
            if (SnapshotManifests.FileExists(snapshot, rootManifest))
                manifests.Add((rootManifest, rootKind));
            manifests.AddRange(members.Select(m => (RepositoryPath.Combine(m, PackageJson)!, UnitKind.Unknown)));

            units.AddRange(BuildUnits(snapshot, root, manifests, reasons));
            foreach (var (path, _) in manifests)
                claimedManifests.Add(path);
        }

        return new WorkspaceMapperOutput(workspaces, units, [], reasons);
    }

    /// <summary>
    /// One unit per manifest, sharing <paramref name="workspaceRoot"/>, with edges to the sibling
    /// units whose package names appear in its dependencies — any version spec, <c>workspace:*</c>
    /// included.
    /// </summary>
    internal static IReadOnlyList<Unit> BuildUnits(
        RepositorySnapshot snapshot,
        string workspaceRoot,
        IReadOnlyList<(string Path, UnitKind Kind)> manifests,
        List<string> reasons)
    {
        var parsed = manifests
            .Select(m => (m.Path, m.Kind, Json: ReadPackageJson(snapshot, m.Path, reasons)))
            .ToList();

        var rootsByName = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (path, _, json) in parsed)
        {
            var name = json is { } j ? SnapshotManifests.StringProperty(j, "name") : null;
            if (!string.IsNullOrEmpty(name))
                rootsByName.TryAdd(name, RepositoryPath.Parent(path)!);
        }

        return parsed.Select(p =>
        {
            var appRoot = RepositoryPath.Parent(p.Path)!;
            var dependsOn = p.Json is { } json
                ? DependencyNames(json)
                    .Select(n => rootsByName.GetValueOrDefault(n))
                    .Where(r => r is not null && r != appRoot)
                    .Select(r => r!)
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(r => r, StringComparer.Ordinal)
                    .ToList()
                : [];
            return new Unit(
                appRoot,
                p.Json is { } named ? SnapshotManifests.StringProperty(named, "name") : null,
                Ecosystem.Node,
                p.Path,
                workspaceRoot,
                p.Kind,
                dependsOn,
                SnapshotManifests.IsInExampleDirectory(appRoot),
                p.Json is not null);
        }).ToList();
    }

    /// <summary>
    /// The package manager for installs run in <paramref name="directory"/>, and its lockfile when one
    /// is committed. Shared with <see cref="ManifestFallback"/>, so an isolated <c>client/</c> and
    /// <c>server/</c> each get their own answer (fixture 23).
    /// </summary>
    internal static (DetectedValue<string> Manager, string? Lockfile) DetectManager(RepositorySnapshot snapshot, string directory)
    {
        var lockfiles = Lockfiles
            .Select(l => (Path: RepositoryPath.Combine(directory, l.File)!, l.Manager))
            .Where(l => SnapshotManifests.FileExists(snapshot, l.Path))
            .ToList();
        var lockfile = lockfiles.Count > 0 ? lockfiles[0].Path : null;
        var yarnrc = RepositoryPath.Combine(directory, ".yarnrc.yml")!;
        var hasYarnrc = SnapshotManifests.FileExists(snapshot, yarnrc);

        // Tier 5: the repository names its manager.
        var packageJsonPath = RepositoryPath.Combine(directory, PackageJson)!;
        var packageJsonUnread = false;
        string? unrecognisedField = null;
        if (SnapshotManifests.FileExists(snapshot, packageJsonPath))
        {
            if (snapshot.TryReadText(packageJsonPath, out var text) && SnapshotManifests.ParseJsonObject(text) is { } pkg)
            {
                var field = SnapshotManifests.StringProperty(pkg, "packageManager");
                var named = ParsePackageManagerField(field);
                if (named is not null && NodeManagers.Contains(named))
                    return (DetectedValue<string>.Detected(named, 1.0,
                        new Evidence(packageJsonPath, $"packageManager is {field}", SnapshotManifests.Detector, EvidenceTiers.ExplicitConfig)), lockfile);
                // A name outside the Node managers above (deno, cnpm, …) is not put on the wire as a
                // package.json's manager: PackageManagerNames.Deno names a deno.json unit's tooling (plan
                // item 2.23), never this. Weaker evidence may still answer, and if none does the field is
                // reported.
                if (named is not null)
                    unrecognisedField = field;
            }
            else
            {
                packageJsonUnread = true;
            }
        }

        var rushPath = RepositoryPath.Combine(directory, RushJson)!;
        if (snapshot.TryReadText(rushPath, out var rushText) && SnapshotManifests.ParseJsonObject(rushText) is { } rush)
        {
            foreach (var (property, manager) in new[]
                     {
                         ("pnpmVersion", PackageManagerNames.Pnpm),
                         ("yarnVersion", PackageManagerNames.Yarn),
                         ("npmVersion", PackageManagerNames.Npm),
                     })
            {
                if (SnapshotManifests.StringProperty(rush, property) is { } version)
                    return (DetectedValue<string>.Detected(manager, 1.0,
                        new Evidence(rushPath, $"{property} is {version}", SnapshotManifests.Detector, EvidenceTiers.ExplicitConfig)), lockfile);
            }
        }

        // Tier 4: a committed lockfile.
        if (lockfiles.Count > 0)
        {
            var (path, manager) = lockfiles[0];
            if (manager == PackageManagerNames.Yarn && hasYarnrc)
                manager = PackageManagerNames.YarnBerry;
            var evidence = lockfiles
                .Select(l => new Evidence(l.Path, $"{RepositoryPath.FileName(l.Path)} is committed", SnapshotManifests.Detector, EvidenceTiers.OwnManifest))
                .ToArray();
            // Two managers' lockfiles side by side: the first still wins, but with less certainty.
            var confidence = lockfiles.Select(l => l.Manager).Distinct().Count() > 1 ? 0.6 : 0.9;
            return (DetectedValue<string>.Detected(manager, confidence, evidence), path);
        }

        // Tier 3: Yarn Berry's config with no lockfile committed (fixture 25).
        if (hasYarnrc)
            return (DetectedValue<string>.Detected(PackageManagerNames.YarnBerry, 0.7,
                new Evidence(yarnrc, ".yarnrc.yml configures Yarn Berry; no lockfile is committed", SnapshotManifests.Detector, EvidenceTiers.ConfigFileOnly)), null);

        if (unrecognisedField is not null)
            return (DetectedValue<string>.Inconclusive(
                $"packageManager is '{unrecognisedField}', which is not a package manager DeployAI recognises",
                new Evidence(packageJsonPath, $"packageManager is {unrecognisedField}", SnapshotManifests.Detector, EvidenceTiers.ExplicitConfig)), null);
        if (packageJsonUnread)
            return (DetectedValue<string>.Inconclusive(
                $"'{packageJsonPath}' could not be read, and it may name the package manager"), null);
        if (Lockfiles.Any(l => SnapshotManifests.CouldNotLook(snapshot, RepositoryPath.Combine(directory, l.File)!)))
            return (DetectedValue<string>.Inconclusive(
                $"the listing could not show whether '{(directory.Length == 0 ? "the repository root" : directory)}' has a lockfile"), null);

        return (DetectedValue<string>.Defaulted(PackageManagerNames.Npm, "no lockfile or packageManager field"), null);
    }

    /// <summary>
    /// <see cref="DetectManager"/> for a package no workspace claimed, falling back to the nearest
    /// enclosing directory whose lockfile or <c>packageManager</c> field answers when its own directory
    /// says nothing. A package left out of a workspace's globs (fixture 24's negated
    /// <c>packages/legacy</c>, a nested <c>e2e/package.json</c>) otherwise reads as "no lockfile" in a
    /// repository that commits one, which is a false statement, not a default. The borrowed answer is
    /// weaker evidence than the package's own, and says where it came from.
    /// </summary>
    internal static (DetectedValue<string> Manager, string? Lockfile) DetectManagerForPackage(RepositorySnapshot snapshot, string directory)
    {
        var own = DetectManager(snapshot, directory);
        if (own.Manager.Status != DetectionStatus.Defaulted)
            return own;

        for (var ancestor = RepositoryPath.Parent(directory); ancestor is not null; ancestor = RepositoryPath.Parent(ancestor))
        {
            var (enclosing, _) = DetectManager(snapshot, ancestor);
            if (enclosing.Status != DetectionStatus.Detected)
                continue;

            var label = ancestor.Length == 0 ? "the repository root" : $"'{ancestor}'";
            var evidence = enclosing.Evidence
                .Select(e => new Evidence(e.Path,
                    $"{e.Fact} in the enclosing {label}; '{directory}' names no manager of its own",
                    SnapshotManifests.Detector, EvidenceTiers.HoistedDependency))
                .ToArray();
            return (DetectedValue<string>.Detected(enclosing.Value!, Math.Min(enclosing.Confidence, 0.5), evidence), null);
        }

        return own;
    }

    /// <summary>Monorepo tools configured in <paramref name="directory"/>.</summary>
    internal static IReadOnlyList<string> Orchestrators(RepositorySnapshot snapshot, string directory) =>
        OrchestratorFiles
            .Where(o => SnapshotManifests.FileExists(snapshot, RepositoryPath.Combine(directory, o.File)!))
            .Select(o => o.Orchestrator)
            .ToList();

    /// <summary><c>pnpm@9.1.0+sha…</c> → pnpm; <c>yarn@1.x</c> → yarn; <c>yarn@2+</c> → yarn-berry.</summary>
    private static string? ParsePackageManagerField(string? field)
    {
        if (string.IsNullOrWhiteSpace(field))
            return null;
        var at = field.IndexOf('@', 1);
        var name = (at < 0 ? field : field[..at]).Trim();
        if (name.Length == 0)
            return null;
        if (name != PackageManagerNames.Yarn)
            return name;

        var version = at < 0 ? "" : field[(at + 1)..];
        var dot = version.IndexOfAny(['.', '+', '-']);
        return int.TryParse(dot < 0 ? version : version[..dot], out var major) && major >= 2
            ? PackageManagerNames.YarnBerry
            : PackageManagerNames.Yarn;
    }

    private sealed record Declaration(string ManifestPath, IReadOnlyList<string> Globs);

    /// <summary>
    /// Directories that hold a workspace marker, shallowest first so an enclosing workspace claims its
    /// members before a nested root is considered.
    /// </summary>
    private static IEnumerable<string> CandidateRoots(RepositorySnapshot snapshot, IReadOnlyList<string> known)
    {
        var roots = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var file in known)
        {
            var name = RepositoryPath.FileName(file);
            var dir = RepositoryPath.Parent(file)!;
            if (name is PnpmWorkspace or LernaJson or RushJson)
                roots.Add(dir);
            else if (name == PackageJson
                     && snapshot.TryReadText(file, out var text)
                     && SnapshotManifests.ParseJsonObject(text) is { } pkg
                     && pkg.TryGetProperty("workspaces", out _))
                roots.Add(dir);
        }

        return roots.OrderBy(r => r.Length == 0 ? 0 : r.Count(c => c == '/') + 1).ThenBy(r => r, StringComparer.Ordinal);
    }

    /// <summary>
    /// Where the members are declared, in precedence order: pnpm, then <c>package.json#workspaces</c>,
    /// then Rush, then Lerna (modern Lerna defers to the package manager's workspaces).
    /// </summary>
    private static Declaration? ReadDeclaration(RepositorySnapshot snapshot, string root, List<string> reasons)
    {
        var pnpm = RepositoryPath.Combine(root, PnpmWorkspace)!;
        if (SnapshotManifests.FileExists(snapshot, pnpm))
            return new Declaration(pnpm, ReadPnpmPackages(snapshot, pnpm, reasons));

        var packageJson = RepositoryPath.Combine(root, PackageJson)!;
        if (snapshot.TryReadText(packageJson, out var pkgText)
            && SnapshotManifests.ParseJsonObject(pkgText) is { } pkg
            && pkg.TryGetProperty("workspaces", out var workspaces))
        {
            var globs = workspaces.ValueKind switch
            {
                JsonValueKind.Array => Strings(workspaces),
                JsonValueKind.Object when workspaces.TryGetProperty("packages", out var p) => Strings(p),
                _ => [],
            };
            return new Declaration(packageJson, globs);
        }

        var rush = RepositoryPath.Combine(root, RushJson)!;
        if (SnapshotManifests.FileExists(snapshot, rush))
        {
            if (!snapshot.TryReadText(rush, out var rushText) || SnapshotManifests.ParseJsonObject(rushText) is not { } rushJson)
            {
                reasons.Add(SnapshotManifests.UnreadReason(snapshot, rush)
                            ?? $"Could not parse '{rush}', so the Rush projects it lists are unknown.");
                return new Declaration(rush, []);
            }

            var folders = rushJson.TryGetProperty("projects", out var projects) && projects.ValueKind == JsonValueKind.Array
                ? projects.EnumerateArray()
                    .Where(p => p.ValueKind == JsonValueKind.Object)
                    .Select(p => SnapshotManifests.StringProperty(p, "projectFolder"))
                    .Where(f => !string.IsNullOrWhiteSpace(f))
                    .Select(f => RepositoryPath.Normalize(f))
                    .Where(f => !string.IsNullOrEmpty(f))
                    .Select(f => f!)
                    .ToList()
                : [];
            return new Declaration(rush, folders);
        }

        var lerna = RepositoryPath.Combine(root, LernaJson)!;
        if (SnapshotManifests.FileExists(snapshot, lerna))
        {
            if (!snapshot.TryReadText(lerna, out var lernaText) || SnapshotManifests.ParseJsonObject(lernaText) is not { } lernaJson)
            {
                reasons.Add(SnapshotManifests.UnreadReason(snapshot, lerna)
                            ?? $"Could not parse '{lerna}', so the packages it lists are unknown.");
                return new Declaration(lerna, []);
            }

            // Lerna's documented default when "packages" is absent.
            var globs = lernaJson.TryGetProperty("packages", out var packages) && packages.ValueKind == JsonValueKind.Array
                ? Strings(packages)
                : ["packages/*"];
            return new Declaration(lerna, globs);
        }

        return null;
    }

    private static IReadOnlyList<string> ReadPnpmPackages(RepositorySnapshot snapshot, string path, List<string> reasons)
    {
        if (!snapshot.TryReadText(path, out var text))
        {
            reasons.Add(SnapshotManifests.UnreadReason(snapshot, path)!);
            return [];
        }

        try
        {
            var stream = new YamlStream();
            using (var reader = new StringReader(text))
                stream.Load(reader);
            if (stream.Documents.Count == 0 || stream.Documents[0].RootNode is not YamlMappingNode map)
                return [];
            foreach (var (key, value) in map.Children)
            {
                if (key is YamlScalarNode { Value: "packages" } && value is YamlSequenceNode seq)
                    return seq.Children.OfType<YamlScalarNode>()
                        .Select(s => s.Value)
                        .Where(v => !string.IsNullOrWhiteSpace(v))
                        .Select(v => v!)
                        .ToList();
            }

            return [];
        }
        catch (YamlDotNet.Core.YamlException)
        {
            reasons.Add($"Could not parse '{path}' as YAML, so the pnpm workspace's members are unknown.");
            return [];
        }
    }

    private static JsonElement? ReadPackageJson(RepositorySnapshot snapshot, string path, List<string> reasons)
    {
        if (!snapshot.TryReadText(path, out var text))
        {
            reasons.Add(SnapshotManifests.UnreadReason(snapshot, path)!);
            return null;
        }

        var json = SnapshotManifests.ParseJsonObject(text);
        if (json is null)
            reasons.Add($"Could not parse '{path}' as JSON. The unit there is kept, but nothing in that file was used.");
        return json;
    }

    private static IEnumerable<string> DependencyNames(JsonElement pkg)
    {
        foreach (var section in new[] { "dependencies", "devDependencies", "peerDependencies" })
        {
            if (pkg.TryGetProperty(section, out var deps) && deps.ValueKind == JsonValueKind.Object)
            {
                foreach (var dep in deps.EnumerateObject())
                    yield return dep.Name;
            }
        }
    }

    private static List<string> Strings(JsonElement array) =>
        array.ValueKind != JsonValueKind.Array
            ? []
            : array.EnumerateArray()
                .Where(e => e.ValueKind == JsonValueKind.String)
                .Select(e => e.GetString()!)
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .ToList();
}
