using DeployAI.Core.Detection;
using DeployAI.Infrastructure.GitHub;

namespace DeployAI.Infrastructure.Detection.Explicit;

/// <summary>
/// Reads a compose file as explicit-config evidence: which services it builds, from where, with which
/// Dockerfile, and which it only pulls. Pure: reads only the snapshot. Parsing is
/// <see cref="ComposeFileReader"/>'s; this resolves what it parsed against the repository.
/// </summary>
/// <remarks>
/// D13 in <c>docs/research/deployat-current-detection.md</c>: build contexts were read as if relative
/// to the repository root, so <c>backend/docker-compose.yml</c> with <c>build: .</c> built the whole
/// repository instead of <c>backend</c>, and <c>deploy/docker-compose.yml</c> with
/// <c>build: ../server</c> handed on <c>../server</c>, a directory no reader could open. Compose
/// resolves a context against the directory of the file that declares it, and so does this.
/// </remarks>
public static class ComposeEvidenceReader
{
    /// <summary>
    /// The compose file DeployAt writes itself. It is DeployAt's own output, not the user saying how to
    /// build; a test pins it to the name <c>SingleOriginComposeReadinessEvaluator</c> writes, which
    /// lives in the API and cannot be referenced from here.
    /// </summary>
    public const string DeployAtComposeFileName = "docker-compose.coolify.yml";

    /// <summary>The compose file at <paramref name="path"/>, read as evidence.</summary>
    public static ExplicitCompose Read(RepositorySnapshot snapshot, string path)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        path = RepositoryPath.Normalize(path)
               ?? throw new ArgumentException($"'{path}' leaves the repository.", nameof(path));
        var generated = string.Equals(RepositoryPath.FileName(path), DeployAtComposeFileName, StringComparison.Ordinal);

        if (!snapshot.TryReadText(path, out var text))
            return new ExplicitCompose(path, generated, true,
                $"{ExplicitConfig.NotReadReason(snapshot, path)}, so the services it declares are unknown", []);

        // A file that cannot be parsed declares something DeployAt cannot see, never nothing.
        var file = ComposeFileReader.Read(text);
        if (file.IsInconclusive)
            return new ExplicitCompose(path, generated, true, $"{path} could not be parsed: {file.ParseError}", []);

        var directory = RepositoryPath.Parent(path) ?? RepositoryPath.Root;
        var services = file.Services.Select(s => ReadService(snapshot, path, directory, s)).ToList();
        return new ExplicitCompose(path, generated, false, null, services);
    }

    /// <summary>
    /// The services <paramref name="compose"/> runs from a stock datastore image rather than building:
    /// <c>db: image: postgres:16</c> is a postgres 16. An image-only service whose image is not a
    /// datastore DeployAt recognises (nginx, mailhog) is not one, and a service that builds is the user's
    /// code whatever image it tags. Empty for a file that could not be read; that is its own reason.
    /// </summary>
    public static IReadOnlyList<DeclaredDatastore> Datastores(ExplicitCompose compose)
    {
        ArgumentNullException.ThrowIfNull(compose);
        var datastores = new List<DeclaredDatastore>();
        foreach (var service in compose.Services)
        {
            if (service.BuildContext.Status != DetectionStatus.NotApplicable || service.Image is not { } image)
                continue;
            if (ParseImage(image) is not { } parsed || !DatastoreImages.TryGetValue(parsed.Repository, out var engine))
                continue;

            datastores.Add(new DeclaredDatastore(service.Name, engine, parsed.Tag, compose.Path,
            [
                ExplicitConfig.Evidence(compose.Path,
                    $"{compose.Path}, service '{service.Name}': image: {image}, a {engine} image it pulls rather than builds"),
            ]));
        }

        return datastores;
    }

    /// <summary>
    /// The named volumes <paramref name="compose"/>'s built services mount (plan item 3.41), each against
    /// the directory its build context resolves to, or no unit when that context does not resolve. An
    /// image-only service's volumes are not an app's: a datastore's belong to the datastore the provider
    /// manages, and any other pulled image is not DeployAt's to run. Bind mounts and anonymous volumes were
    /// already left out by <see cref="ComposeFileReader"/>: a host path is what DeployAt must never send.
    /// Empty for a file that could not be read; that is its own reason.
    /// </summary>
    public static IReadOnlyList<DeclaredVolume> Volumes(ExplicitCompose compose)
    {
        ArgumentNullException.ThrowIfNull(compose);
        var volumes = new List<DeclaredVolume>();
        foreach (var service in compose.Services)
        {
            if (service.BuildContext.Status == DetectionStatus.NotApplicable)
                continue;
            var unitPath = service.BuildContext.Status == DetectionStatus.Detected ? service.BuildContext.Value : null;
            foreach (var volume in service.Volumes)
            {
                volumes.Add(new DeclaredVolume(unitPath, service.Name, volume.Name, volume.MountPath, compose.Path,
                [
                    ExplicitConfig.Evidence(compose.Path,
                        $"{compose.Path}, service '{service.Name}': the named volume '{volume.Name}' mounted at {volume.MountPath}"),
                ]));
            }
        }

        return volumes;
    }

    /// <summary>The stock images that are a datastore, by repository with Docker Hub's prefixes removed.</summary>
    private static readonly Dictionary<string, string> DatastoreImages = new(StringComparer.OrdinalIgnoreCase)
    {
        ["postgres"] = DeclaredDatastoreEngines.Postgres,
        ["postgis/postgis"] = DeclaredDatastoreEngines.Postgres,
        ["bitnami/postgresql"] = DeclaredDatastoreEngines.Postgres,
        ["timescale/timescaledb"] = DeclaredDatastoreEngines.Postgres,
        ["redis"] = DeclaredDatastoreEngines.Redis,
        ["valkey/valkey"] = DeclaredDatastoreEngines.Redis,
        ["bitnami/redis"] = DeclaredDatastoreEngines.Redis,
        ["mysql"] = DeclaredDatastoreEngines.MySql,
        ["bitnami/mysql"] = DeclaredDatastoreEngines.MySql,
        ["mariadb"] = DeclaredDatastoreEngines.MariaDb,
        ["bitnami/mariadb"] = DeclaredDatastoreEngines.MariaDb,
        ["mongo"] = DeclaredDatastoreEngines.MongoDb,
        ["bitnami/mongodb"] = DeclaredDatastoreEngines.MongoDb,
    };

    /// <summary>
    /// An image reference split into its repository and tag: <c>docker.io/bitnami/postgresql:16.2.0</c> is
    /// <c>bitnami/postgresql</c> and <c>16.2.0</c>. A digest is dropped, and a colon before the last slash is
    /// a registry's port, not a tag, and a tag set by a variable is no tag. Null for an empty reference.
    /// </summary>
    private static (string Repository, string? Tag)? ParseImage(string image)
    {
        var reference = image.Trim();
        var at = reference.IndexOf('@');
        if (at >= 0)
            reference = reference[..at];

        string? tag = null;
        // The first colon after the last slash: postgres:${PG_VERSION:-16} is postgres, tagged by a variable.
        var colon = reference.IndexOf(':', reference.LastIndexOf('/') + 1);
        if (colon >= 0)
        {
            tag = reference[(colon + 1)..];
            reference = reference[..colon];
        }

        foreach (var prefix in DockerHubPrefixes)
        {
            if (reference.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                reference = reference[prefix.Length..];
        }

        // A tag set by a compose variable (${PG_VERSION:-16}) is an expression DeployAt does not resolve, not a
        // version: a consumer reading Version as one would be handed the expression. No version is recorded;
        // the evidence keeps the reference as written.
        if (tag is not null && tag.Contains('$'))
            tag = null;

        return reference.Length == 0 ? null : (reference, string.IsNullOrEmpty(tag) ? null : tag);
    }

    // In this order: docker.io/library/postgres loses its registry, then its library namespace.
    private static readonly string[] DockerHubPrefixes = ["index.docker.io/", "docker.io/", "library/"];

    private static ExplicitComposeService ReadService(RepositorySnapshot snapshot, string path, string directory, ComposeService service)
    {
        var context = ResolveContext(snapshot, path, directory, service);
        var dockerfile = context is { Status: DetectionStatus.Detected, Value: { } root }
            ? ResolveDockerfile(root, service.DockerfilePath)
            : null;

        return new ExplicitComposeService(service.Name, context, dockerfile, service.Image, Ports(service), service.DependsOn, service.Volumes);
    }

    private static DetectedValue<string> ResolveContext(RepositorySnapshot snapshot, string path, string directory, ComposeService service)
    {
        if (service.BuildContext is not { } declared)
            return DetectedValue<string>.NotApplicable(service.Image is { } image
                ? $"the service pulls {image}; it is not built from the repository"
                : "the service declares no build");

        var (resolved, notInRepository) = ResolveBuildContext(path, declared);
        if (resolved is not { } context)
            return DetectedValue<string>.Inconclusive(notInRepository!);

        var evidence = ExplicitConfig.Evidence(path,
            $"build: {declared} in {path} is {ExplicitConfig.Label(context)}, resolved from {ExplicitConfig.Label(directory)}");
        return ExplicitConfig.Presence(snapshot, context) switch
        {
            PathPresence.Missing => DetectedValue<string>.Inconclusive(
                $"build: {declared} in {path} is {ExplicitConfig.Label(context)}, which does not exist", evidence),
            PathPresence.CouldNotLook => DetectedValue<string>.Inconclusive(
                $"build: {declared} in {path} is {ExplicitConfig.Label(context)}, and the repository listing could not see inside "
                + ExplicitConfig.UnseenRegion(snapshot, context), evidence),
            _ when snapshot.Tree.KindOf(context) == PathEntryKind.File => DetectedValue<string>.Inconclusive(
                $"build: {declared} in {path} is {context}, a file rather than a directory", evidence),
            _ => DetectedValue<string>.Detected(context, 1.0, evidence),
        };
    }

    /// <summary>
    /// The repository directory <c>build: <paramref name="declared"/></c> names, read the way compose
    /// reads it: against the directory of the compose file at <paramref name="composePath"/>. The one
    /// rule for this — readiness's graph scan (plan 1.34) and detection's evidence both use it, so a
    /// nested compose file cannot be read one way to detect and another way to judge (D13).
    /// </summary>
    /// <returns>
    /// The repo-relative context, or <c>null</c> with the reason when it is not in this repository: a
    /// remote build context, or one that climbs outside the repository. Never the root in its place.
    /// </returns>
    public static (string? Context, string? Reason) ResolveBuildContext(string composePath, string declared)
    {
        if (declared.Contains("://", StringComparison.Ordinal) || declared.StartsWith("git@", StringComparison.Ordinal))
            return (null, $"the service builds from {declared}, which is not in this repository");

        var path = RepositoryPath.Normalize(composePath) ?? composePath;
        var directory = RepositoryPath.Parent(path) ?? RepositoryPath.Root;
        return ExplicitConfig.Resolve(directory, declared, RepositoryPath.Root) is { } context
            ? (context, null)
            : (null, $"build: {declared} in {path} reaches outside the repository");
    }

    /// <summary>
    /// <c>dockerfile:</c> joined to the resolved context, or the context's <c>Dockerfile</c> when none is
    /// named, as compose builds. Null when it reaches above the repository or names a host path.
    /// </summary>
    private static string? ResolveDockerfile(string context, string? declared)
    {
        if (declared is null)
            return RepositoryPath.Combine(context, "Dockerfile");
        if (declared.StartsWith('/'))
            return null;
        return ExplicitConfig.Resolve(context, declared, RepositoryPath.Root);
    }

    /// <summary>
    /// The container ports: <c>expose:</c>, then the container side of each <c>ports:</c> entry
    /// (<c>8080:5000</c>, <c>127.0.0.1:8080:5000/tcp</c> and a bare <c>5000</c> all give 5000).
    /// </summary>
    private static IReadOnlyList<int> Ports(ComposeService service)
    {
        var ports = new List<int>(service.ExposedPorts);
        foreach (var mapping in service.HostPortMappings)
        {
            var container = mapping.Split('/')[0].Split(':')[^1];
            if (int.TryParse(container, out var port) && port > 0)
                ports.Add(port);
        }

        return ports.Distinct().ToList();
    }
}
