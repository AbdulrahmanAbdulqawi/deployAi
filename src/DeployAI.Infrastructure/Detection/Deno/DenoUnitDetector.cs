using System.Text.Json;
using DeployAI.Core.Detection;

namespace DeployAI.Infrastructure.Detection.Deno;

/// <summary>What the Deno detector concluded about one <c>deno.json</c> / <c>deno.jsonc</c> unit.</summary>
/// <param name="Role">What it deploys as; <c>null</c> when it does not deploy or could not be decided.</param>
/// <param name="Framework">The framework slug (<c>fresh</c>, <c>deno</c>) with what named it.</param>
/// <param name="RuntimeVersion">
/// Not applicable when the manifest was read: <c>deno.json</c> has no field that pins a Deno version, so the
/// builder chooses one, as for a <c>go.mod</c> with no <c>go</c> directive. Inconclusive when it was not read.
/// </param>
/// <param name="InstallCommand">The dependency cache Nixpacks' Deno provider runs itself; never sent.</param>
/// <param name="BuildCommand"><c>deno task build</c> when <c>tasks.build</c> exists; otherwise not applicable.</param>
/// <param name="StartCommand">The command that runs the app.</param>
/// <param name="Port">The port the server listens on.</param>
/// <param name="HealthPath">Not applicable: no Deno app declares a health route DeployAt reads.</param>
/// <param name="NotDeployedKind">What the unit is when it serves nothing.</param>
/// <param name="NotDeployedReason">Why it does not deploy, in words a user can read.</param>
/// <param name="Unread">
/// Why the unit is undecided: the manifest could not be read or parsed, the listing could not show whether an
/// entry file exists, or nothing says what to start. Set, the unit is never called a library.
/// </param>
internal sealed record DenoUnitDetection(
    UnitRole? Role,
    DetectedValue<string> Framework,
    DetectedValue<string> RuntimeVersion,
    DetectedValue<string> InstallCommand,
    DetectedValue<string> BuildCommand,
    DetectedValue<string> StartCommand,
    DetectedValue<int> Port,
    DetectedValue<string> HealthPath,
    UnitKind? NotDeployedKind = null,
    string? NotDeployedReason = null,
    string? Unread = null);

/// <summary>
/// The Deno detector (plan item 2.23; doc 14 Phase 2): Fresh and plain Deno servers, and JSR packages. Pure:
/// reads only the snapshot — the manifest's JSON (comments and trailing commas allowed, as <c>deno.jsonc</c>
/// writes them) and, from the tree listing, whether an entry file sits at the app root.
/// </summary>
/// <remarks>
/// <para>
/// Before this <c>deno.json</c> was never read: a Fresh repository planned nothing and said nothing about why.
/// </para>
/// <para>
/// A Deno app builds on Nixpacks' Deno provider, which runs <c>deno task start</c> when the manifest declares it
/// and otherwise <c>deno run</c> on an entry file. That behaviour is the provider's, not something DeployAI has
/// watched run on Coolify yet, so the builder and install are <see cref="DetectionStatus.Defaulted"/>.
/// </para>
/// <para>
/// The port is 8000, Defaulted: <c>Deno.serve</c> and Fresh listen there, and <c>Deno.serve</c> does not read
/// <c>PORT</c>, so setting it would not move the server — routing has to follow the app.
/// </para>
/// </remarks>
internal static class DenoUnitDetector
{
    /// <summary>The detector name on every <see cref="Evidence"/> this detector writes.</summary>
    public const string Detector = "deno-detector";

    internal const string StartTask = "deno task start";

    internal const string BuildTask = "deno task build";

    internal const int DenoPort = 8000;

    /// <summary>
    /// Files Nixpacks' Deno provider would run with no start task, in the order DeployAt looks for them at the
    /// app root.
    /// </summary>
    internal static readonly string[] EntryFiles = ["main.ts", "mod.ts", "server.ts"];

    private const string PortReason =
        "Deno.serve and Fresh listen on 8000 by default, and Deno.serve does not read PORT, so DeployAI routes to 8000";

    /// <summary>Detects <paramref name="unit"/>, a directory holding a <c>deno.json</c> or <c>deno.jsonc</c>.</summary>
    public static DenoUnitDetection Detect(Unit unit, RepositorySnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(unit);
        ArgumentNullException.ThrowIfNull(snapshot);

        var root = unit.AppRoot;
        var manifest = unit.ManifestPath;
        var file = RepositoryPath.FileName(manifest);

        if (!snapshot.TryReadText(manifest, out var text))
        {
            var why = SnapshotManifests.UnreadReason(snapshot, manifest) ?? $"Could not read '{manifest}'.";
            return Undecided(why) with
            {
                // Unread is not "pins nothing": nothing is known about it.
                RuntimeVersion = DetectedValue<string>.Inconclusive(
                    $"'{manifest}' was not read, so whether it says anything about the Deno version is unknown"),
            };
        }

        if (SnapshotManifests.ParseJsonObject(text) is not { } json)
            return Undecided($"'{manifest}' is not a JSON object DeployAt can read, so what the Deno app at {Label(root)} starts is unknown.");

        var runtime = DetectedValue<string>.NotApplicable($"{file} pins no Deno version, so the builder chooses one");

        if (Task(json, "start") is { } start)
        {
            var startEvidence = new Evidence(manifest, $"{file} declares tasks.start: \"{start}\"", Detector, EvidenceTiers.OwnManifest);
            var framework = FreshImport(json) is { } fresh
                ? DetectedValue<string>.Detected("fresh", 0.9,
                    new Evidence(manifest, $"{file} imports {fresh}", Detector, EvidenceTiers.OwnManifest), startEvidence)
                : DetectedValue<string>.Detected("deno", 0.8, startEvidence);
            var build = Task(json, "build") is { } buildTask
                ? DetectedValue<string>.Detected(BuildTask, 0.9,
                    new Evidence(manifest, $"{file} declares tasks.build: \"{buildTask}\"", Detector, EvidenceTiers.OwnManifest))
                : DetectedValue<string>.NotApplicable($"{file} declares no tasks.build, so there is nothing to build first");

            return new DenoUnitDetection(
                UnitRole.Server,
                framework,
                runtime,
                Install(snapshot, root),
                build,
                DetectedValue<string>.Detected(StartTask, framework.Confidence, startEvidence),
                DetectedValue<int>.Defaulted(DenoPort, PortReason),
                DetectedValue<string>.NotApplicable("a Deno app declares no health route DeployAt reads"));
        }

        // A Deno 2 workspace root with no start of its own configures its members; each member is a unit of
        // its own. Read as "nothing to start" it made every such repository inconclusive.
        if (json.TryGetProperty("workspace", out _))
            return Undecided(null) with
            {
                RuntimeVersion = runtime,
                NotDeployedKind = UnitKind.Tooling,
                NotDeployedReason = $"a Deno workspace root ({file} declares workspace and no tasks.start): its members deploy, not it",
            };

        // A JSR package's exports name its module (`deno init --lib` writes exports: "./mod.ts"): that file is
        // what others import, not a program to run, so it is never taken as the entry.
        var exported = Exports(json);
        var candidates = EntryFiles.Where(e => !exported.Contains(e)).ToList();
        var entry = candidates.FirstOrDefault(e => SnapshotManifests.FileExists(snapshot, At(root, e)));
        if (entry is not null)
        {
            var framework = DetectedValue<string>.Detected("deno", 0.6,
                new Evidence(manifest, $"{file} declares no tasks.start", Detector, EvidenceTiers.OwnManifest),
                new Evidence(At(root, entry), $"{entry} is at the app root", Detector, EvidenceTiers.ConfigFileOnly));
            return new DenoUnitDetection(
                UnitRole.Server,
                framework,
                runtime,
                Install(snapshot, root),
                DetectedValue<string>.NotApplicable($"{file} declares no tasks.build, so there is nothing to build first"),
                // Nixpacks' own fallback, named so the user can see it; Defaulted, so it is never sent.
                DetectedValue<string>.Defaulted($"deno run -A {entry}",
                    $"{file} declares no tasks.start; Nixpacks' Deno provider runs {entry} itself",
                    framework.Evidence?.ToArray() ?? []),
                DetectedValue<int>.Defaulted(DenoPort, PortReason),
                DetectedValue<string>.NotApplicable("a Deno app declares no health route DeployAt reads"));
        }

        // A listing cut short could be hiding the entry file: "could not look" is never "a library".
        if (candidates.Any(e => SnapshotManifests.CouldNotLook(snapshot, At(root, e))))
            return Undecided(
                $"the repository listing was cut short, so whether the Deno app at {Label(root)} has a "
                + $"{string.Join(", ", candidates)} to start is unknown.");

        if (json.TryGetProperty("exports", out _))
            return Undecided(null) with
            {
                RuntimeVersion = runtime,
                NotDeployedKind = UnitKind.Library,
                NotDeployedReason = $"a JSR package ({file} declares exports and no tasks.start): nothing here runs as an app",
            };

        return Undecided(
            $"the Deno app at {Label(root)} has no tasks.start in {file} and no {string.Join(", ", EntryFiles)} at its root, "
            + "so nothing says what to start; it is not deployed") with
        {
            RuntimeVersion = runtime,
        };
    }

    /// <summary>
    /// The task's command: <c>"start": "…"</c>, or Deno 2's <c>"start": { "command": "…" }</c>. Null when absent
    /// or empty.
    /// </summary>
    private static string? Task(JsonElement json, string name)
    {
        if (!json.TryGetProperty("tasks", out var tasks) || tasks.ValueKind != JsonValueKind.Object
            || !tasks.TryGetProperty(name, out var task))
            return null;
        var command = task.ValueKind switch
        {
            JsonValueKind.String => task.GetString(),
            JsonValueKind.Object when task.TryGetProperty("command", out var c) && c.ValueKind == JsonValueKind.String => c.GetString(),
            _ => null,
        };
        return string.IsNullOrWhiteSpace(command) ? null : command.Trim();
    }

    /// <summary>
    /// The import that names Fresh: Fresh 1's <c>$fresh/</c> key, or a <c>@fresh/core</c> key or
    /// <c>jsr:@fresh/core</c> specifier (Fresh 2). <c>@fresh/plugin-vite</c> alone is not Fresh's runtime.
    /// </summary>
    private static string? FreshImport(JsonElement json)
    {
        if (!json.TryGetProperty("imports", out var imports) || imports.ValueKind != JsonValueKind.Object)
            return null;
        foreach (var import in imports.EnumerateObject())
        {
            var target = import.Value.ValueKind == JsonValueKind.String ? import.Value.GetString() ?? "" : "";
            if (import.Name == "$fresh/" || import.Name == "@fresh/core" || import.Name.StartsWith("@fresh/core/", StringComparison.Ordinal))
                return $"\"{import.Name}\"";
            if (target.StartsWith("jsr:@fresh/core", StringComparison.Ordinal) || target.StartsWith("jsr:/@fresh/core", StringComparison.Ordinal))
                return $"\"{import.Name}\": \"{target}\"";
        }

        return null;
    }

    /// <summary>The app-root file names <c>exports</c> points at (<c>"./mod.ts"</c> or <c>{ ".": "./mod.ts" }</c>).</summary>
    private static HashSet<string> Exports(JsonElement json)
    {
        var files = new HashSet<string>(StringComparer.Ordinal);
        if (!json.TryGetProperty("exports", out var exports))
            return files;
        IEnumerable<JsonElement> targets = exports.ValueKind switch
        {
            JsonValueKind.String => [exports],
            JsonValueKind.Object => exports.EnumerateObject().Select(p => p.Value),
            _ => [],
        };
        foreach (var target in targets.Where(t => t.ValueKind == JsonValueKind.String))
        {
            var path = (target.GetString() ?? "").Trim();
            if (path.StartsWith("./", StringComparison.Ordinal))
                path = path[2..];
            if (path.Length > 0)
                files.Add(path);
        }

        return files;
    }

    private static DetectedValue<string> Install(RepositorySnapshot snapshot, string root) =>
        EntryFiles.FirstOrDefault(e => SnapshotManifests.FileExists(snapshot, At(root, e))) is { } entry
            ? DetectedValue<string>.Defaulted($"deno cache {entry}",
                "Nixpacks' Deno provider fetches and caches the app's dependencies with deno cache itself")
            : DetectedValue<string>.Defaulted("deno install",
                "Nixpacks' Deno provider fetches and caches the app's dependencies with deno cache itself");

    private static string At(string root, string relative) => RepositoryPath.Combine(root, relative)!;

    private static string Label(string root) => string.IsNullOrEmpty(root) ? "the repository root" : $"'{root}'";

    private static DenoUnitDetection Undecided(string? unread) =>
        new(null,
            DetectedValue<string>.NotApplicable("no Deno server DeployAI recognises"),
            DetectedValue<string>.NotApplicable("nothing to run"),
            DetectedValue<string>.NotApplicable("nothing to install"),
            DetectedValue<string>.NotApplicable("nothing to build"),
            DetectedValue<string>.NotApplicable("nothing to start"),
            DetectedValue<int>.NotApplicable("nothing listens"),
            DetectedValue<string>.NotApplicable("nothing serves HTTP"),
            Unread: unread);
}
