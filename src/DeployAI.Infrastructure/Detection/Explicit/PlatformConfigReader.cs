using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DeployAI.Core.Detection;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace DeployAI.Infrastructure.Detection.Explicit;

/// <summary>Which kind of file an <see cref="ExplicitServiceDeclaration"/> was read from.</summary>
public enum ExplicitSource
{
    /// <summary>A Heroku-style <c>Procfile</c>.</summary>
    Procfile,

    /// <summary>A Render Blueprint, <c>render.yaml</c>.</summary>
    RenderYaml,

    /// <summary>Railway config-as-code, <c>railway.json</c> or <c>railway.toml</c>.</summary>
    RailwayConfig,

    /// <summary>DeployAt's own <c>deployat.json</c>.</summary>
    DeployAtJson,
}

/// <summary>
/// One service a platform config file declares, normalised to one shape whichever file said it. Every
/// path is a repository path (<see cref="RepositoryPath"/> form), already resolved against whatever
/// directory the source file says it is relative to. A field the file does not set is null; a field
/// whose path climbs out of the repository is null too, with a reason on the file's result.
/// </summary>
/// <param name="SourcePath">The file it was read from.</param>
/// <param name="Source">The kind of file.</param>
/// <param name="Name">The service's name, where the file gives one (Railway's files do not).</param>
/// <param name="AppRoot">The directory the service builds and runs in.</param>
/// <param name="Role">What the file says the service is; null where the format does not say (Railway).</param>
/// <param name="BuildCommand">The build command.</param>
/// <param name="InstallCommand">The dependency install command (only <c>deployat.json</c> separates it).</param>
/// <param name="StartCommand">The command the service runs.</param>
/// <param name="ReleaseCommand">The command run once per deploy before the new version starts (migrations).</param>
/// <param name="DockerfilePath">The Dockerfile it builds with.</param>
/// <param name="DockerContext">The Docker build context.</param>
/// <param name="HealthPath">The HTTP path the platform health-checks.</param>
/// <param name="Port">The port it listens on, 1–65535.</param>
/// <param name="OutputDirectory">Where a static build's output is.</param>
/// <param name="CronSchedule">The cron expression for a scheduled job.</param>
/// <param name="Evidence">One entry per value read, at the explicit-config tier.</param>
public sealed record ExplicitServiceDeclaration(
    string SourcePath,
    ExplicitSource Source,
    string? Name,
    string AppRoot,
    UnitRole? Role,
    string? BuildCommand,
    string? InstallCommand,
    string? StartCommand,
    string? ReleaseCommand,
    string? DockerfilePath,
    string? DockerContext,
    string? HealthPath,
    int? Port,
    string? OutputDirectory,
    string? CronSchedule,
    IReadOnlyList<Evidence> Evidence);

/// <summary>One platform config file, read.</summary>
/// <param name="Path">Where the file is.</param>
/// <param name="Source">Which format it is.</param>
/// <param name="IsInconclusive">
/// The file could not be read, parsed, or understood as a whole. Never reported as a file declaring
/// no services.
/// </param>
/// <param name="Reasons">
/// Why it is inconclusive, and every value that was set aside (a path climbing out of the repository,
/// a port out of range, a construct the reader does not parse). Each names the file.
/// </param>
/// <param name="Services">The services it declares; empty when inconclusive.</param>
public sealed record ExplicitPlatformConfig(
    string Path,
    ExplicitSource Source,
    bool IsInconclusive,
    IReadOnlyList<string> Reasons,
    IReadOnlyList<ExplicitServiceDeclaration> Services)
{
    /// <summary>
    /// The datastores a <c>render.yaml</c> declares (<c>databases[]</c>, and <c>keyvalue</c>/<c>redis</c>
    /// services); empty for every other format and for a file that could not be read. Read through
    /// <see cref="PlatformConfigReader.RenderDatastores"/>.
    /// </summary>
    public IReadOnlyList<DeclaredDatastore> Datastores { get; init; } = [];

    /// <summary>
    /// The disks a <c>render.yaml</c>'s services mount (plan item 3.41); empty for every other format and
    /// for a file that could not be read. Read through <see cref="PlatformConfigReader.RenderVolumes"/>.
    /// </summary>
    public IReadOnlyList<DeclaredVolume> Volumes { get; init; } = [];
}

/// <summary>
/// Reads the files in which a repository tells another platform how to build and run it —
/// <c>render.yaml</c>, <c>railway.json</c>/<c>railway.toml</c> — and DeployAt's own
/// <c>deployat.json</c>, as explicit-config evidence (doc 14 §2.3, plan item 1.20). Pure: reads only
/// the snapshot. These files are read, never written (doc 14 open question 5). A malformed file never
/// throws; it is an inconclusive result with a reason.
/// </summary>
/// <remarks>
/// <para><b>render.yaml</b>: <c>services[]</c> as services; <c>databases[]</c> and <c>keyvalue</c>/<c>redis</c>
/// services as <see cref="ExplicitPlatformConfig.Datastores"/> (plan item 3.29); env groups are not read.
/// <c>type</c> maps web/pserv → server, worker → worker, cron → job, static (or web with
/// <c>runtime: static</c>) → website. <c>rootDir</c> is relative to the file's directory and
/// defaults to it; <c>dockerfilePath</c>, <c>dockerContext</c> and <c>staticPublishPath</c> are relative
/// to <c>rootDir</c>, as Render resolves them (docs/research/render.md). A <c>rootDir</c> that climbs
/// out of the repository drops the service, because every other path in it hangs off that root.</para>
///
/// <para><b>railway.json / railway.toml</b>: <c>build{builder, buildCommand, dockerfilePath}</c> and
/// <c>deploy{startCommand, preDeployCommand, healthcheckPath, cronSchedule}</c>. The file's directory is
/// the service's root — Railway configures one service per file (fixture 31: one in <c>api/</c>, one in
/// <c>web/</c>). Railway does not say what a service is, so the role is null. No TOML library is
/// referenced: the TOML reader takes <c>[build]</c>/<c>[deploy]</c> tables (or <c>build.x</c> dotted
/// keys) with basic and literal strings, integers, booleans and single-line string arrays; anything
/// else leaves that key unread with a reason naming the file and line.</para>
///
/// <para><b>deployat.json</b>, DeployAt's own schema, version 1:</para>
/// <code>
/// {
///   "version": 1,
///   "services": [
///     {
///       "name": "api",
///       "path": "server",                       // app root, relative to this file's directory; default "."
///       "role": "website|server|worker|job",
///       "build": {
///         "dockerfile": "Dockerfile",           // relative to path
///         "context": ".",                       // relative to path
///         "install": "npm ci",
///         "command": "npm run build",
///         "output": "dist"                      // relative to path
///       },
///       "start": "node dist/main.js",
///       "release": "npm run migrate",          // once per deploy, before start
///       "port": 8080,                           // 1-65535
///       "healthPath": "/api/health",
///       "schedule": "0 3 * * *"                 // cron, for a job
///     }
///   ]
/// }
/// </code>
/// <para>Any <c>version</c> other than 1 (or none) makes the whole file inconclusive: a later schema
/// may mean something this one does not. Unknown keys are ignored. A port outside 1–65535 is dropped
/// with a reason.</para>
/// </remarks>
public static class PlatformConfigReader
{
    /// <summary>Render's Blueprint file name.</summary>
    public const string RenderYamlFileName = "render.yaml";

    /// <summary>Railway's JSON config-as-code file name.</summary>
    public const string RailwayJsonFileName = "railway.json";

    /// <summary>Railway's TOML config-as-code file name.</summary>
    public const string RailwayTomlFileName = "railway.toml";

    /// <summary>DeployAt's own config file name.</summary>
    public const string DeployAtJsonFileName = "deployat.json";

    private static readonly JsonDocumentOptions JsonOptions = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip,
    };

    /// <summary>Whether <paramref name="fileName"/> is one of the four platform config file names, exactly.</summary>
    public static bool IsPlatformConfigFileName(string fileName) => SourceOf(fileName) is not null;

    /// <summary>The platform config file at <paramref name="path"/>, read by the reader its file name selects.</summary>
    /// <exception cref="ArgumentException">The file name is not one of the four this reads.</exception>
    public static ExplicitPlatformConfig Read(RepositorySnapshot snapshot, string path)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        path = RepositoryPath.Normalize(path)
               ?? throw new ArgumentException($"'{path}' leaves the repository.", nameof(path));
        var fileName = RepositoryPath.FileName(path);
        var source = SourceOf(fileName)
                     ?? throw new ArgumentException($"'{path}' is not a platform config file.", nameof(path));

        if (!snapshot.TryReadText(path, out var text))
            return Inconclusive(path, source,
                $"{ExplicitConfig.NotReadReason(snapshot, path)}, so the services it declares are unknown");

        var directory = RepositoryPath.Parent(path) ?? RepositoryPath.Root;
        var context = new FileContext(path, directory, source);
        return fileName switch
        {
            RenderYamlFileName => ReadRenderYaml(context, text),
            RailwayJsonFileName => ReadRailwayJson(context, text),
            RailwayTomlFileName => ReadRailwayToml(context, text),
            _ => ReadDeployAtJson(context, text),
        };
    }

    /// <summary>
    /// The datastores <paramref name="config"/> declares, when it is a <c>render.yaml</c>: each
    /// <c>databases[]</c> entry is a postgres (Render offers no other database), at its
    /// <c>postgresMajorVersion</c> when that is a plain integer; each <c>keyvalue</c> service (or the
    /// deprecated <c>redis</c>) is a redis with no version. Read, never written (DD-6). Empty for every
    /// other format and for a file that could not be read, which is its own reason; an entry with no
    /// name is skipped with a reason in <see cref="ExplicitPlatformConfig.Reasons"/>, not silently.
    /// </summary>
    public static IReadOnlyList<DeclaredDatastore> RenderDatastores(ExplicitPlatformConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return config.Source == ExplicitSource.RenderYaml ? config.Datastores : [];
    }

    /// <summary>
    /// The disks <paramref name="config"/> declares, when it is a <c>render.yaml</c>: each service's
    /// <c>disk: {name, mountPath}</c>, against the service's <c>rootDir</c> (plan item 3.41). Read, never
    /// written; <c>sizeGB</c> is not carried, because Coolify has no per-volume size. Empty for every other
    /// format and for a file that could not be read; a disk missing its name or mount path is skipped with
    /// a reason in <see cref="ExplicitPlatformConfig.Reasons"/>, not silently.
    /// </summary>
    public static IReadOnlyList<DeclaredVolume> RenderVolumes(ExplicitPlatformConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return config.Source == ExplicitSource.RenderYaml ? config.Volumes : [];
    }

    /// <summary>
    /// A Procfile's processes as declarations: <c>web</c> is a server with its start command;
    /// <c>release</c> is the web declaration's release command (fixture 35), and is not a service of its
    /// own; every other process is a worker named after it. Heroku runs <c>release</c> once per app
    /// release, not per process, so it goes on the one process that serves the app; with no
    /// <c>web</c> it is left on the Procfile's process list only.
    /// </summary>
    public static IReadOnlyList<ExplicitServiceDeclaration> FromProcfile(ExplicitProcfile procfile)
    {
        ArgumentNullException.ThrowIfNull(procfile);
        if (procfile.IsInconclusive)
            return [];

        var release = procfile.Processes.FirstOrDefault(p => p.Name == "release");
        var declarations = new List<ExplicitServiceDeclaration>();
        foreach (var process in procfile.Processes.Where(p => p.Name != "release"))
        {
            var isWeb = process.Name == "web";
            var evidence = new List<Evidence> { process.Evidence };
            if (isWeb && release is not null)
                evidence.Add(release.Evidence);

            declarations.Add(new ExplicitServiceDeclaration(
                procfile.Path, ExplicitSource.Procfile, process.Name, procfile.Directory,
                isWeb ? UnitRole.Server : UnitRole.Worker,
                BuildCommand: null, InstallCommand: null, StartCommand: process.Command,
                ReleaseCommand: isWeb ? release?.Command : null,
                DockerfilePath: null, DockerContext: null, HealthPath: null, Port: null,
                OutputDirectory: null, CronSchedule: null, evidence));
        }

        return declarations;
    }

    private static ExplicitSource? SourceOf(string fileName) => fileName switch
    {
        RenderYamlFileName => ExplicitSource.RenderYaml,
        RailwayJsonFileName or RailwayTomlFileName => ExplicitSource.RailwayConfig,
        DeployAtJsonFileName => ExplicitSource.DeployAtJson,
        _ => null,
    };

    private static ExplicitPlatformConfig Inconclusive(string path, ExplicitSource source, string reason) =>
        new(path, source, true, [reason], []);

    // ---- render.yaml ---------------------------------------------------------------------------

    private static ExplicitPlatformConfig ReadRenderYaml(FileContext file, string text)
    {
        YamlNode? root;
        try
        {
            var stream = new YamlStream();
            stream.Load(new StringReader(text));
            root = stream.Documents.Count == 0 ? null : stream.Documents[0].RootNode;
        }
        catch (YamlException ex)
        {
            return Inconclusive(file.Path, file.Source, $"{file.Path} could not be parsed: {ex.Message}");
        }

        if (root is not YamlMappingNode map)
            return Inconclusive(file.Path, file.Source, $"{file.Path} is not a Blueprint (its top level is not a mapping)");

        if (!map.Children.TryGetValue(new YamlScalarNode("services"), out var servicesNode))
            servicesNode = null;
        else if (servicesNode is not YamlSequenceNode)
            return Inconclusive(file.Path, file.Source, $"{file.Path}: services is not a list");

        var declarations = new List<ExplicitServiceDeclaration>();
        var datastores = new List<DeclaredDatastore>();
        var volumes = new List<DeclaredVolume>();
        var index = 0;
        foreach (var node in (servicesNode as YamlSequenceNode)?.Children ?? [])
        {
            index++;
            if (node is not YamlMappingNode service)
            {
                file.Reasons.Add($"{file.Path}: services entry {index} is not a mapping, so it is not read");
                continue;
            }

            if (ReadRenderService(file, service, index, datastores, volumes) is { } declaration)
                declarations.Add(declaration);
        }

        ReadRenderDatabases(file, map, datastores);
        return new ExplicitPlatformConfig(file.Path, file.Source, false, file.Reasons, declarations)
        {
            Datastores = datastores,
            Volumes = volumes,
        };
    }

    /// <summary>
    /// <c>databases[]</c>: Render's managed Postgres, provisioned rather than built from the repository.
    /// Before plan item 3.29 the section was not read at all, so a Blueprint that declared its database
    /// read as a repository that runs none.
    /// </summary>
    private static void ReadRenderDatabases(FileContext file, YamlMappingNode map, List<DeclaredDatastore> datastores)
    {
        if (!map.Children.TryGetValue(new YamlScalarNode("databases"), out var databasesNode))
            return;
        // `databases:` with nothing under it declares none; it is not a value set aside.
        if (databasesNode is YamlScalarNode { Value: var empty } && string.IsNullOrWhiteSpace(empty))
            return;
        if (databasesNode is not YamlSequenceNode databases)
        {
            file.Reasons.Add($"{file.Path}: databases is not a list, so the databases it declares are unknown");
            return;
        }

        for (var i = 0; i < databases.Children.Count; i++)
        {
            var entry = $"databases[{i}]";
            if (databases.Children[i] is not YamlMappingNode database)
            {
                file.Reasons.Add($"{file.Path}: {entry} is not a mapping, so it is not read");
                continue;
            }

            var name = YamlScalar(file, database, "name", entry);
            if (name is null)
            {
                file.Reasons.Add($"{file.Path}: {entry} declares no name, so the database is not read");
                continue;
            }

            var declared = YamlScalar(file, database, "postgresMajorVersion", entry);
            string? version = null;
            if (declared is not null && PlainInteger.IsMatch(declared))
                version = declared;
            else if (declared is not null)
                file.Reasons.Add($"{file.Path}, {entry} '{name}': postgresMajorVersion: {declared} is not a major version, so its version is unknown");

            datastores.Add(new DeclaredDatastore(name, DeclaredDatastoreEngines.Postgres, version, file.Path,
            [
                ExplicitConfig.Evidence(file.Path,
                    $"{file.Path}, {entry} '{name}': a Render Postgres database"
                    + (declared is null ? "" : $", postgresMajorVersion: {declared}")),
            ]));
        }
    }

    private static readonly Regex PlainInteger = new("^[0-9]+$", RegexOptions.CultureInvariant);

    private static ExplicitServiceDeclaration? ReadRenderService(
        FileContext file, YamlMappingNode service, int index, List<DeclaredDatastore> datastores, List<DeclaredVolume> volumes)
    {
        var name = YamlScalar(file, service, "name", index);
        var label = name is null ? $"services entry {index}" : $"service '{name}'";
        var type = YamlScalar(file, service, "type", index);
        var runtime = YamlScalar(file, service, "runtime", index) ?? YamlScalar(file, service, "env", index);

        // Key-value stores are provisioned like databases, not built from the repository: a datastore,
        // never a service (plan item 3.29; before it they were dropped without a trace).
        if (type is "redis" or "keyvalue")
        {
            var entry = $"services[{index - 1}]";
            if (name is null)
                file.Reasons.Add($"{file.Path}: {entry} (type: {type}) declares no name, so the key-value store is not read");
            else
                datastores.Add(new DeclaredDatastore(name, DeclaredDatastoreEngines.Redis, null, file.Path,
                [
                    ExplicitConfig.Evidence(file.Path, $"{file.Path}, {entry} '{name}': type: {type}, a Render Key Value (redis) store"),
                ]));
            return null;
        }

        UnitRole? role = type switch
        {
            "web" when runtime == "static" => UnitRole.Website,
            "web" or "pserv" => UnitRole.Server,
            "worker" => UnitRole.Worker,
            "cron" => UnitRole.Job,
            "static" => UnitRole.Website,
            _ => null,
        };
        if (role is null)
            file.Reasons.Add(type is null
                ? $"{file.Path}, {label}: declares no type, so its role is unknown"
                : $"{file.Path}, {label}: type '{type}' is not one DeployAt reads, so its role is unknown");

        var builder = new DeclarationBuilder(file, name, label) { Role = role };
        if (type is not null)
            builder.Note($"type: {type}{(runtime is null ? "" : $", runtime: {runtime}")}");

        // rootDir anchors every other path in the service; one that leaves the repository leaves nothing to anchor to.
        var rootDir = YamlScalar(file, service, "rootDir", index);
        if (rootDir is null)
        {
            builder.AppRoot = file.Directory;
        }
        else if (ExplicitConfig.Resolve(file.Directory, rootDir, RepositoryPath.Root) is { } resolvedRoot)
        {
            builder.AppRoot = resolvedRoot;
            builder.Note($"rootDir: {rootDir} is {ExplicitConfig.Label(resolvedRoot)}");
        }
        else
        {
            file.Reasons.Add($"{file.Path}, {label}: rootDir: {rootDir} reaches above the repository root, so the service is not read");
            return null;
        }

        ReadRenderDisk(file, service, name, label, builder.AppRoot, volumes);

        builder.BuildCommand = builder.Text("buildCommand", YamlScalar(file, service, "buildCommand", index));
        builder.StartCommand = builder.Text("startCommand", YamlScalar(file, service, "startCommand", index))
                               ?? builder.Text("dockerCommand", YamlScalar(file, service, "dockerCommand", index));
        builder.ReleaseCommand = builder.Text("preDeployCommand", YamlScalar(file, service, "preDeployCommand", index));
        builder.HealthPath = builder.Text("healthCheckPath", YamlScalar(file, service, "healthCheckPath", index));
        builder.CronSchedule = builder.Text("schedule", YamlScalar(file, service, "schedule", index));

        var isDocker = runtime == "docker";
        var dockerfile = YamlScalar(file, service, "dockerfilePath", index) ?? (isDocker ? "./Dockerfile" : null);
        var dockerContext = YamlScalar(file, service, "dockerContext", index) ?? (isDocker ? "." : null);
        builder.DockerfilePath = builder.Path("dockerfilePath", dockerfile, builder.AppRoot);
        builder.DockerContext = builder.Path("dockerContext", dockerContext, builder.AppRoot);
        builder.OutputDirectory = builder.Path("staticPublishPath", YamlScalar(file, service, "staticPublishPath", index), builder.AppRoot);

        return builder.Build();
    }

    /// <summary>
    /// A Render service's <c>disk</c>: a persistent volume of the unit at <paramref name="appRoot"/>. One
    /// missing its name or mount path, or on a service with no name, is a reason, not a volume.
    /// </summary>
    private static void ReadRenderDisk(
        FileContext file, YamlMappingNode service, string? name, string label, string? appRoot, List<DeclaredVolume> volumes)
    {
        if (!service.Children.TryGetValue(new YamlScalarNode("disk"), out var diskNode))
            return;
        if (diskNode is not YamlMappingNode disk)
        {
            file.Reasons.Add($"{file.Path}, {label}: disk is not a mapping, so the volume is not read");
            return;
        }

        var entry = $"{label}, disk";
        var diskName = YamlScalar(file, disk, "name", entry);
        var mountPath = YamlScalar(file, disk, "mountPath", entry);
        var missing = new[] { diskName is null ? "no name" : null, mountPath is null ? "no mountPath" : null, name is null ? "no service name" : null }
            .OfType<string>()
            .ToList();
        if (missing.Count > 0)
        {
            file.Reasons.Add($"{file.Path}, {label}: disk declares {string.Join(" and ", missing)}, so the volume is not read");
            return;
        }

        var size = YamlScalar(file, disk, "sizeGB", entry);
        var fact = $"{file.Path}, {label}: disk '{diskName}' mounted at {mountPath}"
                   + (size is null ? "" : $"; sizeGB: {size} is not carried, because Coolify has no per-volume size");
        volumes.Add(new DeclaredVolume(appRoot, name!, diskName!, mountPath!, file.Path, [ExplicitConfig.Evidence(file.Path, fact)]));
    }

    private static string? YamlScalar(FileContext file, YamlMappingNode map, string key, int index) =>
        YamlScalar(file, map, key, $"services entry {index}");

    private static string? YamlScalar(FileContext file, YamlMappingNode map, string key, string entry)
    {
        if (!map.Children.TryGetValue(new YamlScalarNode(key), out var node))
            return null;
        if (node is YamlScalarNode { Value: { } value })
            return string.IsNullOrWhiteSpace(value) ? null : value.Trim();

        file.Reasons.Add($"{file.Path}, {entry}: {key} is not a single value, so it is not read");
        return null;
    }

    // ---- railway.json / railway.toml -----------------------------------------------------------

    private static ExplicitPlatformConfig ReadRailwayJson(FileContext file, string text)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(text, JsonOptions);
        }
        catch (JsonException ex)
        {
            return Inconclusive(file.Path, file.Source, $"{file.Path} could not be parsed: {ex.Message}");
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return Inconclusive(file.Path, file.Source, $"{file.Path} is not a JSON object");

            var tables = new Dictionary<string, Dictionary<string, RailwayValue>>(StringComparer.Ordinal);
            foreach (var table in RailwayTables)
            {
                if (!document.RootElement.TryGetProperty(table, out var element))
                    continue;
                if (element.ValueKind != JsonValueKind.Object)
                {
                    file.Reasons.Add($"{file.Path}: {table} is not an object, so it is not read");
                    continue;
                }

                var values = new Dictionary<string, RailwayValue>(StringComparer.Ordinal);
                foreach (var property in element.EnumerateObject())
                {
                    if (JsonToRailwayValue(property.Value) is { } value)
                        values[property.Name] = value;
                }

                tables[table] = values;
            }

            return FromRailway(file, tables);
        }
    }

    private static RailwayValue? JsonToRailwayValue(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.String => new RailwayValue(element.GetString(), null),
        JsonValueKind.Array when element.EnumerateArray().All(e => e.ValueKind == JsonValueKind.String) =>
            new RailwayValue(null, element.EnumerateArray().Select(e => e.GetString() ?? "").ToList()),
        JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => new RailwayValue(element.GetRawText(), null),
        _ => null,
    };

    private static readonly string[] RailwayTables = ["build", "deploy"];

    private static readonly Regex TomlTableHeader = new(@"^\[\s*([A-Za-z0-9_.\-""' ]+?)\s*\]$", RegexOptions.CultureInvariant);
    private static readonly Regex TomlArrayTableHeader = new(@"^\[\[.*\]\]$", RegexOptions.CultureInvariant);
    private static readonly Regex TomlKey = new(@"^([A-Za-z0-9_\-]+(?:\.[A-Za-z0-9_\-]+)*)\s*=\s*(.*)$", RegexOptions.CultureInvariant);
    private static readonly Regex TomlInteger = new(@"^[+-]?[0-9][0-9_]*$", RegexOptions.CultureInvariant);

    /// <summary>
    /// A minimal TOML reader for <c>[build]</c> and <c>[deploy]</c>: no TOML library is referenced, and
    /// these two tables are all a Railway service config says about building and running. Every
    /// setting it cannot parse is named with its line, so an unsupported construct is never a silent gap.
    /// </summary>
    private static ExplicitPlatformConfig ReadRailwayToml(FileContext file, string text)
    {
        var tables = new Dictionary<string, Dictionary<string, RailwayValue>>(StringComparer.Ordinal);
        var parsed = 0;
        string? table = null;
        string? skipUntil = null;
        var lines = text.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            var lineNumber = i + 1;

            // The rest of a multi-line string or array that was already reported unread.
            if (skipUntil is not null)
            {
                if (line.Contains(skipUntil, StringComparison.Ordinal))
                    skipUntil = null;
                continue;
            }

            if (line.Length == 0 || line.StartsWith('#'))
                continue;

            if (TomlArrayTableHeader.IsMatch(line))
            {
                table = null;
                continue;
            }

            if (line.StartsWith('['))
            {
                var header = TomlTableHeader.Match(StripTomlComment(line));
                table = header.Success ? header.Groups[1].Value.Trim().Trim('"', '\'') : null;
                continue;
            }

            var match = TomlKey.Match(line);
            if (!match.Success)
            {
                if (table is null || RailwayTables.Contains(table))
                    file.Reasons.Add($"{file.Path} line {lineNumber}: not a 'key = value' line DeployAt can read");
                continue;
            }

            // A key inside [build]/[deploy], or a dotted build.x / deploy.x key at the top level.
            var key = match.Groups[1].Value;
            string? target = null;
            if (table is not null && RailwayTables.Contains(table) && !key.Contains('.'))
            {
                target = table;
            }
            else if (table is null && key.Split('.') is [var prefix, var rest] && RailwayTables.Contains(prefix))
            {
                target = prefix;
                key = rest;
            }

            var raw = match.Groups[2].Value;
            var value = ParseTomlValue(raw, out var unsupported, out var continuesUntil);
            skipUntil = continuesUntil;
            if (target is null)
                continue;

            if (value is null)
            {
                file.Reasons.Add($"{file.Path} line {lineNumber}: '{key}' is not read ({unsupported} is not supported by DeployAt's TOML reader)");
                continue;
            }

            if (!tables.TryGetValue(target, out var values))
                tables[target] = values = new Dictionary<string, RailwayValue>(StringComparer.Ordinal);
            values[key] = value;
            parsed++;
        }

        if (parsed == 0)
        {
            file.Reasons.Add($"{file.Path}: no [build] or [deploy] setting could be read, so the service it configures is unknown");
            return new ExplicitPlatformConfig(file.Path, file.Source, true, file.Reasons, []);
        }

        return FromRailway(file, tables);
    }

    /// <summary>
    /// A TOML value DeployAt reads: a basic or literal string, an integer, a boolean, or a single-line
    /// array of strings. Null, with what it was, for anything else; <paramref name="continuesUntil"/> is
    /// the token that ends a construct spanning more lines, so those lines are not read as keys.
    /// </summary>
    private static RailwayValue? ParseTomlValue(string raw, out string unsupported, out string? continuesUntil)
    {
        unsupported = "this value";
        continuesUntil = null;
        var value = raw.Trim();

        if (value.StartsWith("\"\"\"", StringComparison.Ordinal) || value.StartsWith("'''", StringComparison.Ordinal))
        {
            var delimiter = value[..3];
            if (value.Length < 6 || !value[3..].Contains(delimiter, StringComparison.Ordinal))
                continuesUntil = delimiter;
            unsupported = "a multi-line string";
            return null;
        }

        if (value.StartsWith('"') || value.StartsWith('\''))
        {
            if (ReadTomlString(value, 0, out var end) is { } text && StripTomlComment(value[end..]).Trim().Length == 0)
                return new RailwayValue(text, null);
            unsupported = "a malformed string";
            return null;
        }

        if (value.StartsWith('['))
        {
            var items = new List<string>();
            var position = 1;
            while (true)
            {
                while (position < value.Length && (char.IsWhiteSpace(value[position]) || value[position] == ','))
                    position++;
                if (position >= value.Length)
                {
                    continuesUntil = "]";
                    unsupported = "a multi-line array";
                    return null;
                }

                if (value[position] == ']')
                {
                    position++;
                    break;
                }

                if (value[position] is not ('"' or '\'') || ReadTomlString(value, position, out var end) is not { } item)
                {
                    unsupported = "an array of anything but strings";
                    return null;
                }

                items.Add(item);
                position = end;
            }

            if (StripTomlComment(value[position..]).Trim().Length != 0)
            {
                unsupported = "a malformed array";
                return null;
            }

            return new RailwayValue(null, items);
        }

        var bare = StripTomlComment(value).Trim();
        if (TomlInteger.IsMatch(bare) || bare is "true" or "false")
            return new RailwayValue(bare.Replace("_", "", StringComparison.Ordinal), null);

        unsupported = bare.StartsWith('{') ? "an inline table" : $"the value '{bare}'";
        return null;
    }

    /// <summary>A basic (<c>"..."</c>, with escapes) or literal (<c>'...'</c>) string starting at <paramref name="start"/>.</summary>
    private static string? ReadTomlString(string value, int start, out int end)
    {
        var quote = value[start];
        var builder = new StringBuilder();
        for (var i = start + 1; i < value.Length; i++)
        {
            var c = value[i];
            if (c == quote)
            {
                end = i + 1;
                return builder.ToString();
            }

            if (quote == '"' && c == '\\' && i + 1 < value.Length)
            {
                i++;
                builder.Append(value[i] switch
                {
                    'n' => '\n',
                    't' => '\t',
                    'r' => '\r',
                    var other => other,
                });
                continue;
            }

            builder.Append(c);
        }

        end = value.Length;
        return null;
    }

    private static string StripTomlComment(string text)
    {
        var hash = text.IndexOf('#');
        return hash < 0 ? text : text[..hash];
    }

    private static ExplicitPlatformConfig FromRailway(FileContext file, Dictionary<string, Dictionary<string, RailwayValue>> tables)
    {
        var build = tables.GetValueOrDefault("build") ?? new Dictionary<string, RailwayValue>();
        var deploy = tables.GetValueOrDefault("deploy") ?? new Dictionary<string, RailwayValue>();

        // One Railway config file configures one service, rooted where the file is.
        var builder = new DeclarationBuilder(file, null, "the service") { AppRoot = file.Directory };

        var builderName = RailwayString(file, build, "build", "builder");
        if (builderName is not null)
            builder.Note($"build.builder: {builderName}");
        builder.BuildCommand = builder.Text("build.buildCommand", RailwayString(file, build, "build", "buildCommand"));
        var dockerfile = RailwayString(file, build, "build", "dockerfilePath")
                         ?? (string.Equals(builderName, "DOCKERFILE", StringComparison.OrdinalIgnoreCase) ? "Dockerfile" : null);
        builder.DockerfilePath = builder.Path("build.dockerfilePath", dockerfile, builder.AppRoot);

        builder.StartCommand = builder.Text("deploy.startCommand", RailwayString(file, deploy, "deploy", "startCommand"));
        builder.HealthPath = builder.Text("deploy.healthcheckPath", RailwayString(file, deploy, "deploy", "healthcheckPath"));
        builder.CronSchedule = builder.Text("deploy.cronSchedule", RailwayString(file, deploy, "deploy", "cronSchedule"));
        // Railway runs a service with a cron schedule as a cron job, started on the schedule and expected
        // to exit. Plan 3.3: left role-less, a railway.json cron beside a Procfile web line was applied as
        // the app's own declaration, so its job command contended with the web command for the start.
        if (builder.CronSchedule is not null)
            builder.Role = UnitRole.Job;

        if (deploy.TryGetValue("preDeployCommand", out var preDeploy))
        {
            var command = preDeploy.Items is { } items
                ? string.Join(" && ", items.Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c.Trim()))
                : preDeploy.Text;
            builder.ReleaseCommand = builder.Text("deploy.preDeployCommand", string.IsNullOrWhiteSpace(command) ? null : command);
        }

        if (!builder.HasAnything)
            return new ExplicitPlatformConfig(file.Path, file.Source, false, file.Reasons, []);
        return new ExplicitPlatformConfig(file.Path, file.Source, false, file.Reasons, [builder.Build()]);
    }

    private static string? RailwayString(FileContext file, Dictionary<string, RailwayValue> table, string tableName, string key)
    {
        if (!table.TryGetValue(key, out var value))
            return null;
        if (value.Text is null)
        {
            file.Reasons.Add($"{file.Path}: {tableName}.{key} is a list where one value was expected, so it is not read");
            return null;
        }

        return string.IsNullOrWhiteSpace(value.Text) ? null : value.Text.Trim();
    }

    /// <summary>A Railway setting: one value (as text), or a list of strings.</summary>
    private sealed record RailwayValue(string? Text, IReadOnlyList<string>? Items);

    // ---- deployat.json -------------------------------------------------------------------------

    /// <summary>The <c>deployat.json</c> schema version this reads.</summary>
    public const int DeployAtJsonVersion = 1;

    private static ExplicitPlatformConfig ReadDeployAtJson(FileContext file, string text)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(text, JsonOptions);
        }
        catch (JsonException ex)
        {
            return Inconclusive(file.Path, file.Source, $"{file.Path} could not be parsed: {ex.Message}");
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return Inconclusive(file.Path, file.Source, $"{file.Path} is not a JSON object");

            // A later schema may mean something this one does not; reading it as version 1 would be a guess.
            if (!root.TryGetProperty("version", out var version))
                return Inconclusive(file.Path, file.Source,
                    $"{file.Path} declares no version; DeployAt reads version {DeployAtJsonVersion}");
            if (version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var v) || v != DeployAtJsonVersion)
                return Inconclusive(file.Path, file.Source,
                    $"{file.Path} declares version {version.GetRawText()}; DeployAt reads version {DeployAtJsonVersion}");

            if (!root.TryGetProperty("services", out var services))
                return new ExplicitPlatformConfig(file.Path, file.Source, false, file.Reasons, []);
            if (services.ValueKind != JsonValueKind.Array)
                return Inconclusive(file.Path, file.Source, $"{file.Path}: services is not a list");

            var declarations = new List<ExplicitServiceDeclaration>();
            var index = 0;
            foreach (var service in services.EnumerateArray())
            {
                index++;
                if (service.ValueKind != JsonValueKind.Object)
                {
                    file.Reasons.Add($"{file.Path}: services entry {index} is not an object, so it is not read");
                    continue;
                }

                if (ReadDeployAtService(file, service, index) is { } declaration)
                    declarations.Add(declaration);
            }

            return new ExplicitPlatformConfig(file.Path, file.Source, false, file.Reasons, declarations);
        }
    }

    private static ExplicitServiceDeclaration? ReadDeployAtService(FileContext file, JsonElement service, int index)
    {
        var name = JsonString(file, service, "name", $"services entry {index}");
        var label = name is null ? $"services entry {index}" : $"service '{name}'";

        var path = JsonString(file, service, "path", label) ?? ".";
        if (ExplicitConfig.Resolve(file.Directory, path, RepositoryPath.Root) is not { } appRoot)
        {
            file.Reasons.Add($"{file.Path}, {label}: path: {path} reaches above the repository root, so the service is not read");
            return null;
        }

        var builder = new DeclarationBuilder(file, name, label) { AppRoot = appRoot };
        builder.Note($"path: {path} is {ExplicitConfig.Label(appRoot)}");

        var role = JsonString(file, service, "role", label);
        builder.Role = role switch
        {
            "website" => UnitRole.Website,
            "server" => UnitRole.Server,
            "worker" => UnitRole.Worker,
            "job" => UnitRole.Job,
            _ => null,
        };
        if (builder.Role is not null)
            builder.Note($"role: {role}");
        else if (role is not null)
            file.Reasons.Add($"{file.Path}, {label}: role '{role}' is not one of website, server, worker, job, so its role is unknown");

        if (service.TryGetProperty("build", out var build))
        {
            if (build.ValueKind == JsonValueKind.Object)
            {
                builder.DockerfilePath = builder.Path("build.dockerfile", JsonString(file, build, "dockerfile", label), appRoot);
                builder.DockerContext = builder.Path("build.context", JsonString(file, build, "context", label), appRoot);
                builder.InstallCommand = builder.Text("build.install", JsonString(file, build, "install", label));
                builder.BuildCommand = builder.Text("build.command", JsonString(file, build, "command", label));
                builder.OutputDirectory = builder.Path("build.output", JsonString(file, build, "output", label), appRoot);
            }
            else
            {
                file.Reasons.Add($"{file.Path}, {label}: build is not an object, so it is not read");
            }
        }

        builder.StartCommand = builder.Text("start", JsonString(file, service, "start", label));
        builder.ReleaseCommand = builder.Text("release", JsonString(file, service, "release", label));
        builder.HealthPath = builder.Text("healthPath", JsonString(file, service, "healthPath", label));
        builder.CronSchedule = builder.Text("schedule", JsonString(file, service, "schedule", label));

        if (service.TryGetProperty("port", out var port))
        {
            if (port.ValueKind == JsonValueKind.Number && port.TryGetInt32(out var p) && p is >= 1 and <= 65535)
            {
                builder.Port = p;
                builder.Note($"port: {p}");
            }
            else
            {
                file.Reasons.Add($"{file.Path}, {label}: port {port.GetRawText()} is not a port (1-65535), so it is dropped");
            }
        }

        return builder.Build();
    }

    private static string? JsonString(FileContext file, JsonElement obj, string key, string label)
    {
        if (!obj.TryGetProperty(key, out var value) || value.ValueKind == JsonValueKind.Null)
            return null;
        if (value.ValueKind == JsonValueKind.String)
            return string.IsNullOrWhiteSpace(value.GetString()) ? null : value.GetString()!.Trim();

        file.Reasons.Add($"{file.Path}, {label}: {key} is not a string, so it is not read");
        return null;
    }

    // ---- Shared --------------------------------------------------------------------------------

    /// <summary>The file being read, and the reasons collected while reading it.</summary>
    private sealed class FileContext(string path, string directory, ExplicitSource source)
    {
        public string Path { get; } = path;
        public string Directory { get; } = directory;
        public ExplicitSource Source { get; } = source;
        public List<string> Reasons { get; } = [];
    }

    /// <summary>Collects one declaration's values, recording evidence for each and a reason for each path dropped.</summary>
    private sealed class DeclarationBuilder(FileContext file, string? name, string label)
    {
        private readonly List<Evidence> _evidence = [];
        private bool _hasValue;

        public string AppRoot { get; set; } = RepositoryPath.Root;
        public UnitRole? Role { get; set; }
        public string? BuildCommand { get; set; }
        public string? InstallCommand { get; set; }
        public string? StartCommand { get; set; }
        public string? ReleaseCommand { get; set; }
        public string? DockerfilePath { get; set; }
        public string? DockerContext { get; set; }
        public string? HealthPath { get; set; }
        public int? Port { get; set; }
        public string? OutputDirectory { get; set; }
        public string? CronSchedule { get; set; }

        /// <summary>Whether any value was read.</summary>
        public bool HasAnything => _hasValue;

        public void Note(string fact)
        {
            _hasValue = true;
            _evidence.Add(ExplicitConfig.Evidence(file.Path, $"{file.Path}{(name is null ? "" : $" service '{name}'")} {fact}"));
        }

        /// <summary><paramref name="value"/>, with evidence that <paramref name="key"/> set it.</summary>
        public string? Text(string key, string? value)
        {
            if (value is not null)
                Note($"{key}: {value}");
            return value;
        }

        /// <summary>
        /// <paramref name="declared"/> resolved below <paramref name="baseDirectory"/> as a repository path,
        /// or null with a reason when it climbs out of the repository.
        /// </summary>
        public string? Path(string key, string? declared, string baseDirectory)
        {
            if (declared is null)
                return null;
            if (ExplicitConfig.Resolve(baseDirectory, declared, RepositoryPath.Root) is not { } resolved)
            {
                file.Reasons.Add($"{file.Path}, {label}: {key}: {declared} reaches above the repository root, so it is dropped");
                return null;
            }

            Note($"{key}: {declared} is {ExplicitConfig.Label(resolved)}, resolved from {ExplicitConfig.Label(baseDirectory)}");
            return resolved;
        }

        public ExplicitServiceDeclaration Build() => new(
            file.Path, file.Source, name, AppRoot, Role, BuildCommand, InstallCommand, StartCommand, ReleaseCommand,
            DockerfilePath, DockerContext, HealthPath, Port, OutputDirectory, CronSchedule, _evidence.ToList());
    }
}
