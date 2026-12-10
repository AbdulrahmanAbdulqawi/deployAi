using DeployAI.Core.Deployments.Generation;
using DeployAI.Core.Detection;
using DeployAI.Infrastructure.GitHub;

namespace DeployAI.Infrastructure.Detection.Explicit;

/// <summary>
/// A file named <c>Dockerfile</c> in the repository, read as evidence of how its author builds the app.
/// Every path is repo-relative in <see cref="RepositoryPath"/> form.
/// </summary>
/// <param name="Path">Where the Dockerfile is.</param>
/// <param name="Owner">
/// Who wrote it, from <see cref="GeneratedDockerfile.Classify"/>: a DeployAt-marked file is never read
/// as the user's. A file the snapshot could not read is <see cref="DockerfileOwnership.User"/>, because
/// "could not look" must never become "nobody wrote it, so it is free to replace".
/// </param>
/// <param name="BuildContext">The directory the Dockerfile must be built from: the deepest one holding every file it COPYs.</param>
/// <param name="AppRoot">The directory of the project the image runs, as a repository path, not a context-relative one (D8).</param>
/// <param name="EntryManifest">The <c>.csproj</c> or <c>package.json</c> the image runs.</param>
/// <param name="Port">The port the final stage EXPOSEs.</param>
public sealed record ExplicitDockerfile(
    string Path,
    DockerfileOwnership Owner,
    DetectedValue<string> BuildContext,
    DetectedValue<string> AppRoot,
    DetectedValue<string> EntryManifest,
    DetectedValue<int> Port);

/// <summary>One service of a compose file, with its paths resolved against the compose file's directory.</summary>
/// <param name="Name">The service's key under <c>services:</c>.</param>
/// <param name="BuildContext">
/// Where the service is built from, as a repository path. <see cref="DetectionStatus.NotApplicable"/>
/// for a service that only pulls an image.
/// </param>
/// <param name="DockerfilePath">
/// The Dockerfile the service builds with, as a repository path: its <c>dockerfile:</c> joined to the
/// resolved context, or the context's <c>Dockerfile</c> when none is named, as compose does. Null for a
/// pulled image or a context that could not be resolved.
/// </param>
/// <param name="Image">The image a service pulls (or tags its build as), when it names one.</param>
/// <param name="Ports">The container ports it declares, from <c>expose:</c> and the container side of <c>ports:</c>.</param>
/// <param name="DependsOn">The services it names under <c>depends_on</c>.</param>
/// <param name="Volumes">The named volumes it mounts, as <see cref="ComposeFileReader"/> parsed them (bind mounts and anonymous volumes excluded).</param>
public sealed record ExplicitComposeService(
    string Name,
    DetectedValue<string> BuildContext,
    string? DockerfilePath,
    string? Image,
    IReadOnlyList<int> Ports,
    IReadOnlyList<string> DependsOn,
    IReadOnlyList<ComposeVolume>? Volumes = null)
{
    /// <inheritdoc cref="ExplicitComposeService" path="/param[@name='Volumes']"/>
    public IReadOnlyList<ComposeVolume> Volumes { get; init; } = Volumes ?? [];
}

/// <summary>A compose file in the repository.</summary>
/// <param name="Path">Where the compose file is.</param>
/// <param name="GeneratedByDeployAt">
/// Whether this is the file DeployAt writes itself (<see cref="ComposeEvidenceReader.DeployAtComposeFileName"/>),
/// which is DeployAt's own output and not the user saying how to build.
/// </param>
/// <param name="IsInconclusive">The file could not be read or parsed. Never reported as a file declaring nothing.</param>
/// <param name="Reason">Why it is inconclusive, naming the file.</param>
/// <param name="Services">The services it declares; empty when inconclusive.</param>
public sealed record ExplicitCompose(
    string Path,
    bool GeneratedByDeployAt,
    bool IsInconclusive,
    string? Reason,
    IReadOnlyList<ExplicitComposeService> Services);

/// <summary>Every user Dockerfile and compose file the snapshot holds, read as explicit-config evidence.</summary>
/// <param name="Dockerfiles">Every file named exactly <c>Dockerfile</c>, in path order.</param>
/// <param name="ComposeFiles">Every <c>compose.y(a)ml</c> and <c>docker-compose*.y(a)ml</c>, in path order.</param>
/// <param name="InconclusiveReasons">
/// Every answer above that could not be reached, and every region of the repository the listing could
/// not see, where a Dockerfile or compose file might be that this result does not show.
/// </param>
public sealed record ExplicitConfigResult(
    IReadOnlyList<ExplicitDockerfile> Dockerfiles,
    IReadOnlyList<ExplicitCompose> ComposeFiles,
    IReadOnlyList<string> InconclusiveReasons,
    IReadOnlyList<ExplicitProcfile>? Procfiles = null,
    IReadOnlyList<ExplicitServiceDeclaration>? Services = null,
    IReadOnlyList<ExplicitPlatformConfig>? PlatformConfigs = null)
{
    /// <summary>
    /// Every <c>render.yaml</c>, <c>railway.json</c>/<c>railway.toml</c> and <c>deployat.json</c>, read, in
    /// path order: what they declare beyond services (a Blueprint's datastores) is read from here.
    /// </summary>
    public IReadOnlyList<ExplicitPlatformConfig> PlatformConfigs { get; init; } = PlatformConfigs ?? [];

    /// <summary>Every file named exactly <c>Procfile</c>, in path order.</summary>
    public IReadOnlyList<ExplicitProcfile> Procfiles { get; init; } = Procfiles ?? [];

    /// <summary>
    /// Every service a Procfile, <c>render.yaml</c>, <c>railway.json</c>/<c>railway.toml</c> or
    /// <c>deployat.json</c> declares, normalised to one shape, in path order.
    /// </summary>
    public IReadOnlyList<ExplicitServiceDeclaration> Services { get; init; } = Services ?? [];
}

/// <summary>
/// The explicit-config tier (doc 14, §2.3): files in which the repository says itself how it is built.
/// Pure: reads only the snapshot. Dockerfiles and compose files, plus (plan item 1.20) every
/// Procfile, <c>render.yaml</c>, <c>railway.json</c>/<c>railway.toml</c> and <c>deployat.json</c>,
/// normalised into <see cref="ExplicitConfigResult.Services"/>, which <see cref="DetectionPipeline"/> applies (plan item 1.23).
/// </summary>
/// <remarks>
/// Only files named exactly <c>Dockerfile</c> are read on their own. A <c>Dockerfile.prod</c> or an
/// <c>api.dockerfile</c> says nothing about where it is built from until something names it, and the
/// one thing that does is a compose service's <c>dockerfile:</c>.
/// </remarks>
public static class ExplicitConfig
{
    /// <summary>The detector name every piece of explicit-config evidence carries.</summary>
    public const string Detector = "explicit-config";

    /// <summary>The Dockerfiles, compose files, Procfiles and platform config files in <paramref name="snapshot"/>, read as evidence.</summary>
    public static ExplicitConfigResult Read(RepositorySnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var dockerfiles = snapshot.Tree.Files
            .Where(f => string.Equals(RepositoryPath.FileName(f.Path), "Dockerfile", StringComparison.Ordinal)
                        && ManifestSelector.IsManifest(f.Path))
            .Select(f => DockerfileEvidenceReader.Read(snapshot, f.Path))
            .ToList();

        var composeFiles = snapshot.Tree.Files
            .Where(f => IsComposeFileName(RepositoryPath.FileName(f.Path)) && ManifestSelector.IsManifest(f.Path))
            .Select(f => ComposeEvidenceReader.Read(snapshot, f.Path))
            .ToList();

        var reasons = new List<string>();
        foreach (var dockerfile in dockerfiles)
        {
            var values = new (DetectionStatus Status, string? Reason)[]
            {
                (dockerfile.BuildContext.Status, dockerfile.BuildContext.Reason),
                (dockerfile.AppRoot.Status, dockerfile.AppRoot.Reason),
                (dockerfile.EntryManifest.Status, dockerfile.EntryManifest.Reason),
                (dockerfile.Port.Status, dockerfile.Port.Reason),
            };
            reasons.AddRange(values
                .Where(v => v.Status == DetectionStatus.Inconclusive && v.Reason is not null)
                .Select(v => $"{dockerfile.Path}: {v.Reason}")
                .Distinct(StringComparer.Ordinal));
        }

        foreach (var compose in composeFiles)
        {
            if (compose.IsInconclusive && compose.Reason is not null)
                reasons.Add(compose.Reason);
            reasons.AddRange(compose.Services
                .Where(s => s.BuildContext.Status == DetectionStatus.Inconclusive)
                .Select(s => $"{compose.Path}, service '{s.Name}': {s.BuildContext.Reason}"));
        }

        // Procfile, render.yaml, railway.json/railway.toml and deployat.json: read, never written (doc 14
        // open question 5). Path order across all five, so a declaration's position does not depend on
        // which reader produced it.
        var procfiles = new List<ExplicitProcfile>();
        var services = new List<ExplicitServiceDeclaration>();
        var platformConfigs = new List<ExplicitPlatformConfig>();
        foreach (var file in snapshot.Tree.Files.Where(f => IsPlatformFile(f.Path)))
        {
            if (RepositoryPath.FileName(file.Path) == ProcfileReader.FileName)
            {
                var procfile = ProcfileReader.Read(snapshot, file.Path);
                procfiles.Add(procfile);
                if (procfile.Reason is not null)
                    reasons.Add(Prefixed(procfile.Path, procfile.Reason));
                services.AddRange(PlatformConfigReader.FromProcfile(procfile));
                continue;
            }

            var config = PlatformConfigReader.Read(snapshot, file.Path);
            platformConfigs.Add(config);
            reasons.AddRange(config.Reasons.Select(r => Prefixed(config.Path, r)));
            services.AddRange(config.Services);
        }

        // A Dockerfile under a region the listing could not see is not in either list above, and must
        // not read as "this repository has none".
        reasons.AddRange(snapshot.Unreadable
            .Where(u => u.Reason is UnreadableReason.TreeTruncated or UnreadableReason.Submodule)
            .Select(u => $"the repository listing could not see inside {Label(u.Path)}, so a Dockerfile, compose file or platform config file there is not read"));

        return new ExplicitConfigResult(dockerfiles, composeFiles, reasons, procfiles, services, platformConfigs);
    }

    /// <summary>
    /// A Procfile or platform config file, by exact name, outside excluded and hidden directories: a
    /// <c>.github/Procfile</c> or <c>.devcontainer/railway.json</c> is not how the app is deployed.
    /// </summary>
    private static bool IsPlatformFile(string path)
    {
        var fileName = RepositoryPath.FileName(path);
        if (fileName != ProcfileReader.FileName && !PlatformConfigReader.IsPlatformConfigFileName(fileName))
            return false;
        if (!ManifestSelector.IsManifest(path))
            return false;
        var segments = path.Split('/');
        return !segments.Take(segments.Length - 1).Any(s => s.StartsWith('.'));
    }

    /// <summary><paramref name="reason"/>, starting with the file it is about.</summary>
    private static string Prefixed(string path, string reason) =>
        reason.StartsWith(path, StringComparison.Ordinal) ? reason : $"{path}: {reason}";

    /// <summary>Whether <paramref name="fileName"/> is a compose file name compose itself looks for, or a <c>docker-compose.*</c> variant.</summary>
    internal static bool IsComposeFileName(string fileName) =>
        fileName.Equals("compose.yml", StringComparison.OrdinalIgnoreCase)
        || fileName.Equals("compose.yaml", StringComparison.OrdinalIgnoreCase)
        || (fileName.StartsWith("docker-compose", StringComparison.OrdinalIgnoreCase)
            && (fileName.EndsWith(".yml", StringComparison.OrdinalIgnoreCase)
                || fileName.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase)));

    /// <summary>A directory the way a user reads it.</summary>
    internal static string Label(string directory) =>
        string.IsNullOrEmpty(directory) ? "the repository root" : directory;

    /// <summary>Evidence at the explicit-config tier.</summary>
    internal static Evidence Evidence(string path, string fact) =>
        new(path, fact, Detector, EvidenceTiers.ExplicitConfig);

    /// <summary>
    /// <paramref name="relative"/> resolved below <paramref name="directory"/>, following <c>..</c>
    /// segments, or null when they climb above <paramref name="floor"/> (which must be
    /// <paramref name="directory"/> or above it). A leading <c>/</c> is still read below the directory,
    /// as Docker reads a COPY source.
    /// </summary>
    internal static string? Resolve(string directory, string relative, string floor)
    {
        var segments = directory.Length == 0 ? new List<string>() : directory.Split('/').ToList();
        var floorDepth = floor.Length == 0 ? 0 : floor.Split('/').Length;
        foreach (var segment in relative.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == ".")
                continue;
            if (segment == "..")
            {
                if (segments.Count <= floorDepth)
                    return null;
                segments.RemoveAt(segments.Count - 1);
                continue;
            }

            segments.Add(segment);
        }

        return string.Join('/', segments);
    }

    /// <summary>
    /// What the snapshot knows about whether <paramref name="path"/> exists. Anything the listing names
    /// exists, read or not; an unlisted path is missing only where the listing was complete.
    /// </summary>
    internal static PathPresence Presence(RepositorySnapshot snapshot, string path)
    {
        if (path.Length == 0 || snapshot.Tree.KindOf(path) is not null)
            return PathPresence.Exists;
        return snapshot.Lookup(path) == PathState.Absent ? PathPresence.Missing : PathPresence.CouldNotLook;
    }

    /// <summary>The region the listing could not see that covers <paramref name="path"/>, for a reason the user reads.</summary>
    internal static string UnseenRegion(RepositorySnapshot snapshot, string path)
    {
        var covering = snapshot.Unreadable
            .Where(u => RepositoryPath.IsUnder(path, u.Path))
            .OrderByDescending(u => u.Path.Length)
            .FirstOrDefault();
        if (covering is not null)
            return Label(covering.Path);

        for (var parent = RepositoryPath.Parent(path); !string.IsNullOrEmpty(parent); parent = RepositoryPath.Parent(parent))
        {
            if (snapshot.Tree.KindOf(parent) == PathEntryKind.Submodule)
                return parent;
        }

        return snapshot.Truncated ? "the repository listing, which was cut short" : path;
    }

    /// <summary>Why <paramref name="path"/>, a file that was listed, has no text in the snapshot.</summary>
    internal static string NotReadReason(RepositorySnapshot snapshot, string path)
    {
        var entry = snapshot.Unreadable.FirstOrDefault(u => string.Equals(u.Path, path, StringComparison.Ordinal));
        return entry is null
            ? $"{path} was not read"
            : $"{path} could not be read ({entry.Reason}{(entry.Detail is null ? "" : $": {entry.Detail}")})";
    }
}

/// <summary>Whether a path exists, as far as the snapshot can say.</summary>
internal enum PathPresence
{
    Exists,
    Missing,
    CouldNotLook,
}
