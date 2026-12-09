using System.Text.RegularExpressions;
using DeployAI.Core.Detection;

namespace DeployAI.Infrastructure.Detection.Java;

/// <summary>A module of a multi-module JVM build: its directory and the build file that makes it a unit.</summary>
internal sealed record JvmMember(string Directory, string Manifest);

/// <summary>
/// A multi-module JVM build, read from its root: a Maven aggregator (<c>&lt;packaging&gt;pom&lt;/packaging&gt;</c>
/// with <c>&lt;modules&gt;</c>) or a Gradle <c>settings.gradle(.kts)</c> that includes subprojects.
/// </summary>
/// <param name="Root">The directory the whole build runs from.</param>
/// <param name="Manifest">The root <c>pom.xml</c>, or the settings file for Gradle.</param>
/// <param name="Manager"><see cref="PackageManagerNames.Maven"/> or <see cref="PackageManagerNames.Gradle"/>.</param>
/// <param name="Declared">The module entries as the root writes them (Maven), or the included project paths with ':' as '/' (Gradle).</param>
/// <param name="Members">Every module with a build file, nested aggregators' modules included.</param>
/// <param name="RootBuildFile">The root's own build file: the aggregator pom, or the root <c>build.gradle(.kts)</c> when there is one.</param>
/// <param name="Missing">
/// One sentence per declared module whose directory or build file is not there, or could not be seen.
/// Maven refuses to build any module of a reactor that lists one it cannot find, so a non-empty list means
/// no member deploys.
/// </param>
internal sealed record JvmWorkspace(
    string Root,
    string Manifest,
    string Manager,
    IReadOnlyList<string> Declared,
    IReadOnlyList<JvmMember> Members,
    string? RootBuildFile,
    IReadOnlyList<string> Missing);

/// <summary>
/// Multi-module Maven and Gradle builds (plan item 2.27; doc 14 DD-3): the root is a
/// <see cref="WorkspaceRoot"/> and every module with a build file is a unit whose workspace root is it.
/// </summary>
/// <remarks>
/// <para>
/// Before this, plan item 2.13 called the root Tooling and left every module undecided — a two-module Spring
/// Boot repository deployed nothing. A module cannot build from its own directory: Maven resolves its sibling
/// modules through the reactor at the root, and Gradle finds its project graph in the root's settings file.
/// So the build context and working directory of every member are the root, and the Java detector builds the
/// module from there (<c>mvn -pl &lt;module&gt; -am</c>, <c>gradle :a:b:bootJar</c>).
/// </para>
/// <para>
/// A root build file that cannot be read is left to <see cref="ManifestFallback"/>, which keeps it as an
/// unread unit; the Java detector then says the module position is unknown rather than guessing.
/// </para>
/// </remarks>
internal sealed class JvmWorkspaceMapper : IWorkspaceMapper
{
    private static readonly string[] GradleSettingsFiles = ["settings.gradle", "settings.gradle.kts"];

    private static readonly string[] GradleBuildFiles = ["build.gradle", "build.gradle.kts"];

    /// <summary>Every JVM build file a directory can hold; all of them belong to that directory's one unit.</summary>
    private static readonly string[] JvmBuildFiles = ["pom.xml", .. GradleBuildFiles];

    // include 'api', ':core' — include(":api", ":web") — never includeBuild, which composes a separate build.
    private static readonly Regex GradleInclude = new(
        """\binclude\b\s*\(?((?:\s*["'][^"']+["']\s*,?)+)""", RegexOptions.CultureInvariant);

    private static readonly Regex Quoted = new("""["']([^"']+)["']""", RegexOptions.CultureInvariant);

    private static readonly Regex BlockComment = new(@"/\*.*?\*/", RegexOptions.Singleline | RegexOptions.CultureInvariant);

    private static readonly Regex LineComment = new(@"(?<!:)//[^\n]*", RegexOptions.CultureInvariant);

    /// <inheritdoc />
    public WorkspaceMapperOutput Map(RepositorySnapshot snapshot, ISet<string> claimedManifests)
    {
        var known = SnapshotManifests.KnownFiles(snapshot);
        var workspaces = new List<WorkspaceRoot>();
        var units = new List<Unit>();
        var reasons = new List<string>();

        var candidateRoots = known
            .Where(f => RepositoryPath.FileName(f) == "pom.xml" || GradleSettingsFiles.Contains(RepositoryPath.FileName(f)))
            .Select(f => RepositoryPath.Parent(f)!)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(d => d.Count(c => c == '/'))
            .ThenBy(d => d, StringComparer.Ordinal);

        foreach (var root in candidateRoots)
        {
            // A nested aggregator listed by an outer one is a member of the outer build, not a build of its own.
            if (JvmBuildFiles.Any(b => claimedManifests.Contains(RepositoryPath.Combine(root, b)!)))
                continue;
            if (Read(snapshot, root) is not { } workspace)
                continue;

            workspaces.Add(new WorkspaceRoot(
                root,
                Ecosystem.Java,
                DetectedValue<string>.Detected(workspace.Manager, 1.0, new Evidence(workspace.Manifest,
                    workspace.Manager == PackageManagerNames.Maven
                        ? $"the aggregator pom lists modules {string.Join(", ", workspace.Declared)}"
                        : $"the settings include {string.Join(", ", workspace.Declared)}",
                    SnapshotManifests.Detector, EvidenceTiers.ExplicitConfig)),
                workspace.Manifest,
                null,
                workspace.Declared,
                []));
            reasons.AddRange(workspace.Missing);

            var manifests = new List<string>();
            if (workspace.RootBuildFile is { } rootBuild)
                manifests.Add(rootBuild);
            manifests.AddRange(workspace.Members.Select(m => m.Manifest));

            foreach (var manifest in manifests.Where(m => !claimedManifests.Contains(m)))
            {
                var appRoot = RepositoryPath.Parent(manifest)!;
                var readable = snapshot.TryReadText(manifest, out var text);
                if (!readable)
                    reasons.Add(SnapshotManifests.UnreadReason(snapshot, manifest)!);
                units.Add(new Unit(
                    appRoot,
                    readable && RepositoryPath.FileName(manifest) == "pom.xml" ? PomFile.Parse(text)?.ArtifactId : null,
                    Ecosystem.Java,
                    manifest,
                    root,
                    UnitKind.Unknown,
                    [],
                    SnapshotManifests.IsInExampleDirectory(appRoot),
                    readable));

                // The directory's other build files belong to the same unit, as in the fallback.
                foreach (var file in JvmBuildFiles.Select(b => RepositoryPath.Combine(appRoot, b)!))
                {
                    if (SnapshotManifests.FileExists(snapshot, file))
                        claimedManifests.Add(file);
                }
            }

            claimedManifests.Add(workspace.Manifest);
        }

        return new WorkspaceMapperOutput(workspaces, units, [], reasons);
    }

    /// <summary>
    /// The multi-module build rooted at <paramref name="root"/>, or <c>null</c> when there is none there —
    /// or when its root file could not be read or parsed, which <see cref="ManifestFallback"/> reports.
    /// Pure: the mapper and the Java detector both read a build through this, so they cannot disagree on
    /// which modules it has.
    /// </summary>
    internal static JvmWorkspace? Read(RepositorySnapshot snapshot, string root) =>
        ReadMaven(snapshot, root) ?? ReadGradle(snapshot, root);

    /// <summary>The project paths a Gradle settings file includes, ':' written as '/'.</summary>
    internal static IReadOnlyList<string> GradleIncludes(string settings) =>
        GradleInclude.Matches(StripComments(settings))
            .SelectMany(m => Quoted.Matches(m.Groups[1].Value))
            .Select(q => q.Groups[1].Value.Trim().TrimStart(':').Replace(':', '/'))
            .Where(p => p.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToList();

    /// <summary>Whether <paramref name="pom"/> aggregates modules: pom packaging with a module list.</summary>
    internal static bool IsAggregator(PomFile pom) =>
        string.Equals(pom.Packaging, "pom", StringComparison.Ordinal) && pom.Modules.Count > 0;

    // ---- Maven ------------------------------------------------------------------------------------

    private static JvmWorkspace? ReadMaven(RepositorySnapshot snapshot, string root)
    {
        var manifest = RepositoryPath.Combine(root, "pom.xml")!;
        if (!snapshot.TryReadText(manifest, out var text) || PomFile.Parse(text) is not { } pom || !IsAggregator(pom))
            return null;

        var members = new List<JvmMember>();
        var missing = new List<string>();
        var visited = new HashSet<string>(StringComparer.Ordinal) { manifest };
        CollectModules(snapshot, root, manifest, pom, members, missing, visited);
        return new JvmWorkspace(root, manifest, PackageManagerNames.Maven, pom.Modules, members, manifest, missing);
    }

    /// <summary>The modules of the aggregator at <paramref name="manifest"/>, and of every aggregator among them.</summary>
    private static void CollectModules(
        RepositorySnapshot snapshot, string root, string manifest, PomFile pom, List<JvmMember> members, List<string> missing, HashSet<string> visited)
    {
        var directory = RepositoryPath.Parent(manifest)!;
        foreach (var module in pom.Modules)
        {
            // <module> names a directory holding a pom.xml, or, less often, a pom file itself.
            var resolved = SnapshotManifests.ResolveLocalDirectory(directory, module);
            var modulePom = resolved is null
                ? null
                : module.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) ? resolved : RepositoryPath.Combine(resolved, "pom.xml");
            if (modulePom is null)
            {
                missing.Add($"The Maven build at '{manifest}' lists module '{module}', which is outside the repository, "
                            + "so the build cannot run as committed and none of its modules is deployed.");
                continue;
            }

            // Every member is built from the root (DD-3): a module that leaves the root's directory
            // (<module>../api</module>) is not inside the build context Coolify is given, so a build
            // command that names it would fail on the first deploy while the scan called it settled.
            if (!RepositoryPath.IsUnder(RepositoryPath.Parent(modulePom), root))
            {
                missing.Add($"The Maven build at '{manifest}' lists module '{module}', which lies outside {RootLabel(root)}, "
                            + "where the whole build runs from, so it cannot be built from that root and none of its modules is deployed.");
                continue;
            }

            if (!SnapshotManifests.FileExists(snapshot, modulePom))
            {
                missing.Add(SnapshotManifests.CouldNotLook(snapshot, modulePom)
                    ? $"The Maven build at '{manifest}' lists module '{module}', but '{modulePom}' lies where the listing could not see, "
                      + "so whether the build can run is unknown and none of its modules is deployed."
                    : $"The Maven build at '{manifest}' lists module '{module}', but '{modulePom}' is not in the repository, "
                      + "so Maven cannot build any of its modules and none is deployed.");
                continue;
            }

            if (!visited.Add(modulePom))
                continue;
            members.Add(new JvmMember(RepositoryPath.Parent(modulePom)!, modulePom));

            if (snapshot.TryReadText(modulePom, out var moduleText) && PomFile.Parse(moduleText) is { } modulePomFile && IsAggregator(modulePomFile))
                CollectModules(snapshot, root, modulePom, modulePomFile, members, missing, visited);
        }
    }

    // ---- Gradle -----------------------------------------------------------------------------------

    private static JvmWorkspace? ReadGradle(RepositorySnapshot snapshot, string root)
    {
        var settings = GradleSettingsFiles.Select(f => RepositoryPath.Combine(root, f)!).FirstOrDefault(p => SnapshotManifests.FileExists(snapshot, p));
        if (settings is null || !snapshot.TryReadText(settings, out var text))
            return null;
        var includes = GradleIncludes(text);
        if (includes.Count == 0)
            return null;

        var members = new List<JvmMember>();
        var missing = new List<string>();
        foreach (var include in includes)
        {
            // ':' separates project names, so an include cannot leave the root; one written with '..'
            // names no directory Gradle would build here.
            if (RepositoryPath.Combine(root, include) is not { } directory)
            {
                missing.Add($"The Gradle build at '{settings}' includes '{include}', which does not name a directory inside {RootLabel(root)}, "
                            + "so it cannot be built from that root and none of its subprojects is deployed.");
                continue;
            }

            if (GradleBuildFiles.Select(f => RepositoryPath.Combine(directory, f)!).FirstOrDefault(p => SnapshotManifests.FileExists(snapshot, p)) is { } build)
            {
                members.Add(new JvmMember(directory, build));
                continue;
            }

            // A project directory with no build script is a valid, empty Gradle project; one that is not
            // there at all is not.
            switch (snapshot.Lookup(directory))
            {
                case PathState.Directory:
                    break;
                case PathState.Unreadable:
                    missing.Add($"The Gradle build at '{settings}' includes '{include}', which lies where the listing could not see, "
                                + "so whether the build can run is unknown and none of its subprojects is deployed.");
                    break;
                default:
                    missing.Add($"The Gradle build at '{settings}' includes '{include}', but '{directory}' is not in the repository, "
                                + "so Gradle cannot configure the build and none of its subprojects is deployed.");
                    break;
            }
        }

        var rootBuild = GradleBuildFiles.Select(f => RepositoryPath.Combine(root, f)!).FirstOrDefault(p => SnapshotManifests.FileExists(snapshot, p));
        return new JvmWorkspace(root, settings, PackageManagerNames.Gradle, includes, members, rootBuild, missing);
    }

    private static string RootLabel(string root) => string.IsNullOrEmpty(root) ? "the repository root" : $"'{root}'";

    private static string StripComments(string text) =>
        LineComment.Replace(BlockComment.Replace(text.Replace("\r", "", StringComparison.Ordinal), " "), "");
}
