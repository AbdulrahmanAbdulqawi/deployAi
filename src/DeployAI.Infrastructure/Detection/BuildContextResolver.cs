using DeployAI.Core.Detection;
using DeployAI.Infrastructure.Detection.Dotnet;

namespace DeployAI.Infrastructure.Detection;

/// <summary>A unit's build context and the directory its build commands run in.</summary>
/// <param name="BuildContext">The directory the build sees (<see cref="DetectedBuild.BuildContext"/>).</param>
/// <param name="WorkingDirectory">Where build commands run (<see cref="DetectedBuild.WorkingDirectory"/>).</param>
public sealed record ResolvedBuildContext(DetectedValue<string> BuildContext, DetectedValue<string> WorkingDirectory);

/// <summary>
/// DD-3: the build context is derived from the reference closure — the lowest directory holding the
/// unit and every unit it depends on — extended to where install or restore must run. Pure: reads only
/// the snapshot and the workspace map.
/// </summary>
/// <remarks>
/// <para>
/// D7 in <c>docs/research/deployat-current-detection.md</c> is the failure this replaces: an API
/// referencing <c>../../shared/Lib/Lib.csproj</c> was given its own parent as the build root, so the
/// generated Dockerfile's <c>COPY . .</c> never saw <c>shared/</c> and restore failed. Each reference
/// and file that widened the context is recorded as evidence, so the user can see why the context is
/// not the project's own folder.
/// </para>
/// <para>
/// .NET: the closure is walked through <c>ProjectReference</c>s, then widened to the highest directory
/// above it holding <c>Directory.Build.props</c>, <c>Directory.Packages.props</c>,
/// <c>global.json</c> or <c>nuget.config</c> — restore imports them from above the project, and a
/// context that cuts them off restores with different settings or not at all. The working directory
/// is the build context.
/// </para>
/// <para>
/// Node: a workspace member installs from its workspace root, so that is its context; its commands run
/// there when Turbo or Nx orchestrates the build, otherwise in the app's own directory. An isolated
/// package is the lowest directory holding it and what it depends on (fixture 23: <c>client</c> and
/// <c>server</c> each their own).
/// </para>
/// <para>
/// Python, Go, Rust and Java: a member of a declared workspace (uv, <c>go.work</c>, Cargo, a Maven
/// aggregator or Gradle settings) builds from the workspace root; anything else from its own directory, as
/// a default.
/// </para>
/// </remarks>
public static class BuildContextResolver
{
    private const string Detector = "build-context";

    /// <summary>Files restore reads from the directories above a project, matched case-insensitively.</summary>
    private static readonly string[] RestoreFiles =
        ["Directory.Build.props", "Directory.Packages.props", "global.json", "nuget.config"];

    private static readonly (string Orchestrator, string File)[] OrchestratorFiles =
    [
        (OrchestratorNames.Turbo, "turbo.json"),
        (OrchestratorNames.Nx, "nx.json"),
    ];

    /// <summary>The build context and working directory of <paramref name="unit"/>.</summary>
    public static ResolvedBuildContext Resolve(Unit unit, WorkspaceMapResult map, RepositorySnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(unit);
        ArgumentNullException.ThrowIfNull(map);
        ArgumentNullException.ThrowIfNull(snapshot);

        switch (unit.Ecosystem)
        {
            case Ecosystem.DotNet:
                var context = ResolveDotnet(unit, snapshot);
                return new ResolvedBuildContext(context, context);
            case Ecosystem.Node:
                return ResolveNode(unit, map);
            case Ecosystem.Python when PythonWorkspaceOf(unit, map) is { } workspace:
                // A uv workspace member installs from the root that holds uv.lock (plan item 1.37); built
                // from its own folder, `uv sync --frozen` finds no lockfile and the workspace libraries it
                // imports are outside the context.
                var evidence = new Evidence(workspace.ManifestPath ?? workspace.Path,
                    $"'{unit.AppRoot}' is a member of the uv workspace at {Label(workspace.Path)}, which installs its members together",
                    Detector, EvidenceTiers.ExplicitConfig);
                return new ResolvedBuildContext(
                    DetectedValue<string>.Detected(workspace.Path, 0.9, evidence),
                    DetectedValue<string>.Detected(unit.AppRoot, 0.9, evidence));
            case Ecosystem.Go or Ecosystem.Rust or Ecosystem.Java when MemberWorkspaceOf(unit, map) is { } workspace:
                // A go.work module or Cargo workspace member builds from the workspace root (plan item 1.40):
                // go.work and Cargo.lock are there, and so are the sibling modules and crates it resolves
                // imports to. Built from its own folder, neither exists and the build fails. A Maven or Gradle
                // module likewise needs the reactor or the settings at the root (plan item 2.27).
                var kind = unit.Ecosystem switch
                {
                    Ecosystem.Go => "go.work workspace",
                    Ecosystem.Rust => "Cargo workspace",
                    _ => "multi-module JVM build",
                };
                var memberEvidence = new Evidence(workspace.ManifestPath ?? workspace.Path,
                    $"'{unit.AppRoot}' is a member of the {kind} at {Label(workspace.Path)}, which builds its members together",
                    Detector, EvidenceTiers.ExplicitConfig);
                var root = DetectedValue<string>.Detected(workspace.Path, 0.9, memberEvidence);
                return new ResolvedBuildContext(root, root);
            default:
                var reason = $"DeployAI does not derive a build context for {unit.Ecosystem} units yet, so the app's own directory is used.";
                return new ResolvedBuildContext(
                    DetectedValue<string>.Defaulted(unit.AppRoot, reason),
                    DetectedValue<string>.Defaulted(unit.AppRoot, reason));
        }
    }

    // ---- .NET ------------------------------------------------------------------------------------

    private static DetectedValue<string> ResolveDotnet(Unit unit, RepositorySnapshot snapshot)
    {
        var evidence = new List<Evidence>
        {
            new(unit.ManifestPath, $"'{unit.ManifestPath}' is the project being built", Detector, EvidenceTiers.ExplicitConfig),
        };
        var incomplete = false;

        // Walk the closure by project file, not directory: App.Tests.csproj beside App.csproj (D6) must
        // not lend App its references.
        var closure = new SortedSet<string>(StringComparer.Ordinal) { unit.ManifestPath };
        var queue = new Queue<string>([unit.ManifestPath]);
        while (queue.Count > 0)
        {
            var project = queue.Dequeue();
            var facts = snapshot.TryReadText(project, out var text) ? CsprojFacts.Parse(project, text) : null;
            if (facts is null)
            {
                incomplete = true;
                evidence.Add(new Evidence(project,
                    $"'{project}' could not be read, so any projects it references are missing from the build context",
                    Detector, EvidenceTiers.ExplicitConfig));
                continue;
            }

            foreach (var reference in facts.ProjectReferences)
            {
                if (reference.Path is null || !SnapshotManifests.FileExists(snapshot, reference.Path))
                {
                    // One DeployAI could not resolve or could not see may need a wider context. One to a
                    // file the repository does not have fails the build whatever the context is — and
                    // once fixed (usually its letter case) it may widen the context too — so it is named
                    // rather than dropped in silence.
                    incomplete = true;
                    evidence.Add(new Evidence(project,
                        reference.Path is null || SnapshotManifests.CouldNotLook(snapshot, reference.Path)
                            ? $"references '{reference.Include}', which DeployAI could not follow, so the build context may be too narrow"
                            : DotnetWorkspaceMapper.DanglingReference(snapshot, reference),
                        Detector, EvidenceTiers.ExplicitConfig));
                    continue;
                }

                if (!RepositoryPath.IsUnder(reference.Path, unit.AppRoot))
                    evidence.Add(new Evidence(project,
                        $"references '{reference.Include}' ({reference.Path})", Detector, EvidenceTiers.ExplicitConfig));
                if (closure.Add(reference.Path))
                    queue.Enqueue(reference.Path);
            }
        }

        var lowest = DotnetWorkspaceMapper.CommonDirectory(closure.Select(p => RepositoryPath.Parent(p)!));

        // Widen to the highest directory above the closure that restore reads a file from.
        var context = lowest;
        var restoreFiles = SnapshotManifests.KnownFiles(snapshot)
            .Where(f => RestoreFiles.Contains(RepositoryPath.FileName(f), StringComparer.OrdinalIgnoreCase))
            .ToList();
        for (var directory = RepositoryPath.Parent(lowest); directory is not null; directory = RepositoryPath.Parent(directory))
        {
            var here = restoreFiles.Where(f => RepositoryPath.Parent(f) == directory).ToList();
            if (here.Count == 0)
                continue;
            context = directory;
            evidence.AddRange(here.Select(f => new Evidence(f,
                $"restore reads {RepositoryPath.FileName(f)} from above the projects, so the build context includes {Label(directory)}",
                Detector, EvidenceTiers.ExplicitConfig)));
        }

        // Above the context, a directory the listing could not see may hold a restore file that was
        // simply not listed — a root Directory.Packages.props cut from a truncated tree gives a context
        // that cannot restore, D7 again. "Could not look" must not read as "nothing there".
        for (var directory = RepositoryPath.Parent(context); directory is not null; directory = RepositoryPath.Parent(directory))
        {
            var unseen = RestoreFiles
                .Select(f => RepositoryPath.Combine(directory, f)!)
                .FirstOrDefault(f => SnapshotManifests.CouldNotLook(snapshot, f));
            if (unseen is null)
                continue;
            incomplete = true;
            evidence.Add(new Evidence(unseen,
                $"the repository listing could not see {Label(directory)}, so a restore file there "
                + $"({string.Join(", ", RestoreFiles)}) may widen the build context",
                Detector, EvidenceTiers.ExplicitConfig));
        }

        return DetectedValue<string>.Detected(context, incomplete ? 0.5 : 0.9, evidence.ToArray());
    }

    // ---- Node ------------------------------------------------------------------------------------

    /// <summary>The uv workspace <paramref name="unit"/> is a member of (not its root), or null.</summary>
    private static WorkspaceRoot? PythonWorkspaceOf(Unit unit, WorkspaceMapResult map) => MemberWorkspaceOf(unit, map);

    /// <summary>The declared workspace of <paramref name="unit"/>'s ecosystem it is a member of (not its root), or null.</summary>
    private static WorkspaceRoot? MemberWorkspaceOf(Unit unit, WorkspaceMapResult map) =>
        unit.WorkspaceRootPath is { } path && path != unit.AppRoot
            ? map.Workspaces.FirstOrDefault(w => w.Ecosystem == unit.Ecosystem && w.Path == path && w.MemberGlobs.Count > 0)
            : null;

    private static ResolvedBuildContext ResolveNode(Unit unit, WorkspaceMapResult map)
    {
        var workspace = map.Workspaces.FirstOrDefault(w =>
            w.Ecosystem == Ecosystem.Node && unit.WorkspaceRootPath is not null && w.Path == unit.WorkspaceRootPath);

        if (workspace is not null && workspace.Path != unit.AppRoot)
        {
            // A member installs from its workspace root: the lockfile and the hoisted packages live there.
            var context = workspace.LockfilePath is { } lockfile
                ? DetectedValue<string>.Detected(workspace.Path, 0.9,
                    new Evidence(lockfile, $"the workspace's lockfile is at {Label(workspace.Path)}, so install runs there", Detector, EvidenceTiers.OwnManifest),
                    new Evidence(workspace.ManifestPath ?? lockfile, $"'{unit.AppRoot}' is a member of this workspace", Detector, EvidenceTiers.ExplicitConfig))
                : DetectedValue<string>.Detected(workspace.Path, 0.7,
                    new Evidence(workspace.ManifestPath ?? unit.ManifestPath,
                        $"'{unit.AppRoot}' is a member of the workspace at {Label(workspace.Path)}, which installs its members together; no lockfile is committed",
                        Detector, EvidenceTiers.ExplicitConfig));

            var orchestrator = OrchestratorFiles.FirstOrDefault(o => workspace.Orchestrators.Contains(o.Orchestrator));
            var working = orchestrator.File is not null
                ? DetectedValue<string>.Detected(workspace.Path, 0.9,
                    new Evidence(RepositoryPath.Combine(workspace.Path, orchestrator.File)!,
                        $"{orchestrator.Orchestrator} builds the workspace's members from {Label(workspace.Path)}", Detector, EvidenceTiers.ExplicitConfig))
                : DetectedValue<string>.Detected(unit.AppRoot, 0.8,
                    new Evidence(unit.ManifestPath, "no Turbo or Nx orchestrates the workspace, so the package builds in its own directory",
                        Detector, EvidenceTiers.OwnManifest));
            return new ResolvedBuildContext(context, working);
        }

        // An isolated package: itself and whatever it depends on.
        var closure = Closure(unit, map);
        var evidence = new List<Evidence>
        {
            new(unit.ManifestPath, $"'{unit.ManifestPath}' is the package being built, and installs on its own", Detector, EvidenceTiers.OwnManifest),
        };
        evidence.AddRange(closure
            .Where(d => !RepositoryPath.IsUnder(d, unit.AppRoot))
            .Select(d => new Evidence(unit.ManifestPath, $"depends on the package at '{d}'", Detector, EvidenceTiers.OwnManifest)));
        var lowest = DotnetWorkspaceMapper.CommonDirectory(closure);
        return new ResolvedBuildContext(
            DetectedValue<string>.Detected(lowest, 0.8, evidence.ToArray()),
            DetectedValue<string>.Detected(unit.AppRoot, 0.8,
                new Evidence(unit.ManifestPath, "the package's scripts run in its own directory", Detector, EvidenceTiers.OwnManifest)));
    }

    /// <summary>The app roots of <paramref name="unit"/> and every unit it depends on, transitively.</summary>
    private static SortedSet<string> Closure(Unit unit, WorkspaceMapResult map)
    {
        var closure = new SortedSet<string>(StringComparer.Ordinal) { unit.AppRoot };
        var queue = new Queue<string>(unit.DependsOn);
        while (queue.Count > 0)
        {
            var root = queue.Dequeue();
            if (!closure.Add(root))
                continue;
            foreach (var next in map.Units.Where(u => u.AppRoot == root && u.Ecosystem == unit.Ecosystem).SelectMany(u => u.DependsOn))
                queue.Enqueue(next);
        }

        return closure;
    }

    private static string Label(string directory) => directory.Length == 0 ? "the repository root" : $"'{directory}'";
}
