using DeployAI.Core.Deployments.Adapters;
using DeployAI.Core.Detection;
using DeployAI.Infrastructure.Detection.Dotnet;

namespace DeployAI.Api.Services.Detection;

/// <summary>
/// The adapters' evidence for one build context, and every file the snapshot could not give it from.
/// </summary>
/// <param name="Signals">What the adapters read. A field is <c>null</c> when the file is not there <em>or</em>
/// could not be read; <paramref name="Unreadable"/> is what tells the two apart.</param>
/// <param name="Unreadable">Repo-relative paths the snapshot <em>lists</em> as files and could not read.</param>
public sealed record SnapshotSignalsResult(RepositorySignals Signals, IReadOnlyList<string> Unreadable)
{
    /// <summary>
    /// Paths the signals looked for under a listing that was cut short (a truncated subtree, a
    /// submodule), so the snapshot cannot say whether they exist at all. Not a read failure: the
    /// repository may simply not have them. A caller that needs certainty asks a reader that can look.
    /// </summary>
    /// <remarks>
    /// Kept apart from <see cref="Unreadable"/> because the two call for opposite answers. A frontend
    /// with <c>node_modules</c> committed truncates its listing, and setup refused it naming five
    /// files the repository never had — "check the file is not too large" about a file that does not
    /// exist — where the listing reader would have generated the deployment.
    /// </remarks>
    public IReadOnlyList<string> Unlisted { get; init; } = [];

    /// <summary>
    /// The repository's own Dockerfile that detection found for the unit and that these signals do not
    /// carry, because it does not sit in the build context as <c>Dockerfile</c>; <c>null</c> when none.
    /// The caller says so: a generated Dockerfile silently standing in for the user's own is a surprise.
    /// </summary>
    public string? DockerfileNotUsed { get; init; }
}

/// <summary>
/// Builds the <see cref="RepositorySignals"/> a framework adapter reads for a detected unit, from the
/// repository snapshot detection already took (plan item 1.32). No GitHub call: the snapshot is the
/// repository at the pinned commit, and asking GitHub again is how two answers to "what is here" arise.
/// </summary>
/// <remarks>
/// <para>
/// D14 is why. The listing-based signals reader listed the plan's server directory and read what it found
/// there. YemenHub's <c>backend/src</c> holds only project directories and no solution, so the listing
/// found no file, called the directory unreadable, and setup refused a repository that deploys fine as
/// two apps. Detection had already found the API at <c>backend/src/YemenHub.Api</c> and its build
/// context at <c>backend/src</c>; this reads the unit's own files from where detection found them, and
/// says where the project sits inside the context.
/// </para>
/// <para>
/// A file the snapshot lists but could not read is reported, never handed over as <c>null</c>: to an
/// adapter a missing <c>package.json</c> and an unread one are the same silence for opposite reasons.
/// </para>
/// </remarks>
public static class SnapshotSignals
{
    private static readonly string[] ViteConfigNames =
        ["vite.config.ts", "vite.config.js", "vite.config.mjs", "vite.config.mts", "vite.config.cjs", "vite.config.cts"];

    private static readonly string[] ProjectFileExtensions = [".csproj", ".fsproj"];

    /// <summary>
    /// The signals for <paramref name="unit"/> built from <paramref name="contextDirectory"/>. The unit's
    /// manifests are read from its app root; the Dockerfile from detection's path, else the context's.
    /// </summary>
    public static SnapshotSignalsResult For(RepositorySnapshot snapshot, DeployableUnit unit, string contextDirectory)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(unit);

        var appRoot = RepositoryPath.Normalize(unit.AppRoot) ?? RepositoryPath.Root;
        var context = RepositoryPath.Normalize(contextDirectory) ?? appRoot;
        var unreadable = new List<string>();

        var unlisted = new List<string>();

        string? Read(string? path)
        {
            if (path is null)
                return null;
            switch (Classify(snapshot, path))
            {
                case Seen.Read:
                    return snapshot.TryReadText(path, out var text) ? text : null;
                case Seen.ListedNotRead:
                    unreadable.Add(path);
                    return null;
                case Seen.Unknown:
                    unlisted.Add(path);
                    return null;
                default:
                    return null;
            }
        }

        string? InAppRoot(string fileName) => Read(RepositoryPath.Combine(appRoot, fileName));

        // The first spelling the snapshot lists; a config with several accepted extensions is one file.
        // When none is listed but the listing there was cut short, any of them may exist: one is enough
        // to say the snapshot cannot answer.
        var viteCandidates = ViteConfigNames
            .Select(name => RepositoryPath.Combine(appRoot, name))
            .OfType<string>()
            .ToList();
        var vite = viteCandidates.FirstOrDefault(path => Classify(snapshot, path) is Seen.Read or Seen.ListedNotRead)
                   ?? viteCandidates.FirstOrDefault(path => Classify(snapshot, path) == Seen.Unknown);

        var (csprojContent, csprojFileName, projectFilePath) = ProjectFile(unit, appRoot, context, Read);
        var (hasDockerfile, dockerfileContent, dockerfileNotUsed) = Dockerfile(snapshot, unit, context, Read);

        // The same versions the per-deploy generator uses, so the setup PR's image and the first deploy's
        // agree. Applyat's setup PR built a net10.0 API on .NET 8 because only the csproj was read.
        var dotnetVersions = csprojContent is not null
                             && DotnetImageVersions.Resolve(snapshot, unit.ManifestPath, context) is { Known: true } resolved
            ? resolved
            : null;

        var signals = new RepositorySignals(
            context,
            PackageJson: InAppRoot("package.json"),
            AngularJson: InAppRoot("angular.json"),
            CsprojContent: csprojContent,
            CsprojFileName: csprojFileName,
            HasDockerfile: hasDockerfile,
            DockerfileContent: dockerfileContent,
            RequirementsTxt: InAppRoot("requirements.txt"),
            PyprojectToml: InAppRoot("pyproject.toml"),
            GoMod: InAppRoot("go.mod"),
            CargoToml: InAppRoot("Cargo.toml"),
            AppsettingsJson: InAppRoot("appsettings.json"),
            ViteConfig: Read(vite),
            ProjectFilePath: projectFilePath,
            DotnetSdkMajor: dotnetVersions?.SdkMajor,
            DotnetRuntimeMajor: dotnetVersions?.RuntimeMajor,
            OutputDirectory: OutputFromContext(unit, context));

        return new SnapshotSignalsResult(signals, unreadable.Distinct(StringComparer.Ordinal).ToList())
        {
            Unlisted = unlisted.Distinct(StringComparer.Ordinal).ToList(),
            DockerfileNotUsed = dockerfileNotUsed,
        };
    }

    /// <summary>
    /// The signals for a compose service's build context, <paramref name="contextDirectory"/>, when the
    /// caller knows only the directory (plan item 1.34: readiness's graph scan). The deployable detection
    /// builds from that directory supplies the manifests; where none does, the directory is read as its
    /// own app root, which is what the listing reader did.
    /// </summary>
    /// <returns>The signals, and every file they could not be built from: read failures and paths under
    /// a listing cut short alike, because either way the adapters were handed less than is there.</returns>
    public static (RepositorySignals Signals, IReadOnlyList<string> Unreadable) ForContext(
        RepositorySnapshot snapshot, DetectionResult result, string contextDirectory)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(result);

        var context = RepositoryPath.Normalize(contextDirectory) ?? RepositoryPath.Root;
        var unit = UnitBuildingFrom(result, context) ?? DirectoryAsUnit(snapshot, context);
        var read = For(snapshot, unit, context);
        return (read.Signals, read.Unreadable.Concat(read.Unlisted).Distinct(StringComparer.Ordinal).ToList());
    }

    /// <summary>
    /// The deployable whose app root is <paramref name="context"/>, else the one detection builds from it
    /// (a .NET API whose context is the folder holding its sibling projects).
    /// </summary>
    private static DeployableUnit? UnitBuildingFrom(DetectionResult result, string context) =>
        result.Deployables.FirstOrDefault(d =>
            string.Equals(RepositoryPath.Normalize(d.AppRoot), context, StringComparison.Ordinal))
        ?? result.Deployables
            .Where(d => d.Build.BuildContext is { Status: DetectionStatus.Detected or DetectionStatus.UserSet or DetectionStatus.Defaulted, Value: { } built }
                        && string.Equals(RepositoryPath.Normalize(built), context, StringComparison.Ordinal))
            .OrderByDescending(d => d.Confidence)
            .FirstOrDefault();

    /// <summary>
    /// <paramref name="context"/> standing in for a unit detection did not deploy from it: its own
    /// manifests, and the project file directly inside it when there is exactly one.
    /// </summary>
    private static DeployableUnit DirectoryAsUnit(RepositorySnapshot snapshot, string context)
    {
        var projects = snapshot.Tree.Children(context)
            .Where(e => e.Kind == PathEntryKind.File
                        && ProjectFileExtensions.Any(ext => e.Path.EndsWith(ext, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        const string reason = "no detected unit builds from this directory";
        return new DeployableUnit(
            context,
            UnitRole.Server,
            DetectedValue<string>.NotApplicable(reason),
            DetectedValue<string>.NotApplicable(reason),
            new DetectedBuild(
                DetectedValue<Builder>.NotApplicable(reason),
                DetectedValue<string>.NotApplicable(reason),
                DetectedValue<string>.NotApplicable(reason),
                DetectedValue<string>.NotApplicable(reason),
                DetectedValue<string>.NotApplicable(reason),
                DetectedValue<string>.NotApplicable(reason),
                DetectedValue<string>.NotApplicable(reason)),
            new DetectedRun(
                DetectedValue<string>.NotApplicable(reason),
                DetectedValue<int>.NotApplicable(reason),
                DetectedValue<string>.NotApplicable(reason)),
            Confidence: 0,
            ManifestPath: projects.Count == 1 ? projects[0].Path : null);
    }

    /// <summary>
    /// The project file the unit is built from, and its path from the context when the context is above
    /// the app root — the "through solution" shape the adapter builds with the root-context image.
    /// </summary>
    /// <summary>
    /// The unit's build output relative to <paramref name="context"/>, when detection settled one inside it.
    /// Applyat's setup PR (2026-12-10) copied <c>dist/web</c> from an Angular build that wrote
    /// <c>dist/web/browser</c>: the adapter re-read angular.json with its own, older fallback.
    /// </summary>
    private static string? OutputFromContext(DeployableUnit unit, string context)
    {
        var output = unit.Build.OutputDirectory;
        if (output.Status is DetectionStatus.Inconclusive or DetectionStatus.NotApplicable
            || string.IsNullOrWhiteSpace(output.Value)
            || RepositoryPath.Normalize(output.Value) is not { } path)
        {
            return null;
        }

        return RepositoryPath.RelativeTo(path, context) is { Length: > 0 } relative ? relative : null;
    }

    private static (string? Content, string? FileName, string? PathFromContext) ProjectFile(
        DeployableUnit unit, string appRoot, string context, Func<string?, string?> read)
    {
        var manifest = RepositoryPath.Normalize(unit.ManifestPath);
        if (string.IsNullOrEmpty(manifest)
            || !ProjectFileExtensions.Any(ext => manifest.EndsWith(ext, StringComparison.OrdinalIgnoreCase)))
            return (null, null, null);

        var content = read(manifest);
        var pathFromContext = string.Equals(context, appRoot, StringComparison.Ordinal)
            ? null
            : RepositoryPath.RelativeTo(manifest, context);
        return (content, RepositoryPath.FileName(manifest), pathFromContext);
    }

    /// <summary>
    /// The repository's own Dockerfile for this context. Adapters point a node at <c>Dockerfile</c> in the
    /// context, so only a Dockerfile that sits there is carried; one elsewhere would be named at a path it
    /// is not at.
    /// </summary>
    private static (bool Has, string? Content, string? NotUsed) Dockerfile(
        RepositorySnapshot snapshot, DeployableUnit unit, string context, Func<string?, string?> read)
    {
        var detected = unit.Build.DockerfilePath is { Status: DetectionStatus.Detected or DetectionStatus.UserSet, Value: { Length: > 0 } value }
            ? RepositoryPath.Normalize(value)
            : null;
        var path = detected ?? RepositoryPath.Combine(context, "Dockerfile");
        if (path is null || !string.Equals(RepositoryPath.Parent(path) ?? RepositoryPath.Root, context, StringComparison.Ordinal)
            || !string.Equals(RepositoryPath.FileName(path), "Dockerfile", StringComparison.Ordinal))
            return (false, null, detected);

        // Only a Dockerfile the tree lists is the repository's own. One that might exist under a
        // truncated listing is reported through read() as unlisted, and is not claimed: HasDockerfile
        // with no content would tell the adapter to build from a file nobody has seen.
        if (Classify(snapshot, path) is Seen.Absent or Seen.Directory)
            return (false, null, null);

        var content = read(path);
        return content is null && Classify(snapshot, path) == Seen.Unknown
            ? (false, null, null)
            : (true, content, null);
    }

    private enum Seen { Absent, Directory, Read, ListedNotRead, Unknown }

    /// <summary>
    /// What the snapshot knows of <paramref name="path"/>, splitting <see cref="PathState.Unreadable"/>
    /// in two: a file the tree lists (or an entry naming exactly this path) that could not be read, and
    /// a path a cut-short listing cannot vouch for either way.
    /// </summary>
    private static Seen Classify(RepositorySnapshot snapshot, string path)
    {
        var normalized = RepositoryPath.Normalize(path);
        if (normalized is null)
            return Seen.Absent;

        switch (snapshot.Lookup(normalized))
        {
            case PathState.FileRead:
                return Seen.Read;
            case PathState.FileNotRead:
                return Seen.ListedNotRead;
            case PathState.Directory:
                return Seen.Directory;
            case PathState.Absent:
                return Seen.Absent;
        }

        if (snapshot.Tree.KindOf(normalized) == PathEntryKind.File)
            return Seen.ListedNotRead;

        var namedExactly = snapshot.Unreadable.Any(u =>
            u.Reason is not (UnreadableReason.TreeTruncated or UnreadableReason.Submodule)
            && string.Equals(RepositoryPath.Normalize(u.Path), normalized, StringComparison.Ordinal));
        return namedExactly ? Seen.ListedNotRead : Seen.Unknown;
    }
}
