using DeployAI.Core.Detection;
using DeployAI.Core.Deployments;

namespace DeployAI.Infrastructure.Detection.Go;

/// <summary>What the Go detector concluded about one module.</summary>
/// <param name="Role">What it deploys as; <c>null</c> when it does not deploy.</param>
/// <param name="Framework">Always <c>go</c> when it deploys, with the <c>main.go</c> that says it is a program.</param>
/// <param name="RuntimeVersion">The <c>go</c> directive's version.</param>
/// <param name="BuildCommand">The <c>go build</c> of the server binary.</param>
/// <param name="StartCommand">The binary it runs.</param>
/// <param name="Port">The port it listens on.</param>
/// <param name="Confidence">How sure the role is: 0 when it is a placeholder for a question.</param>
/// <param name="Processes">The module's other binaries that are jobs or workers, recorded rather than deployed.</param>
/// <param name="Question">A role question when several binaries and none is plainly the server.</param>
/// <param name="NotDeployedKind">What the module is when it does not deploy.</param>
/// <param name="NotDeployedReason">Why it does not deploy, in words a user can read.</param>
internal sealed record GoUnitDetection(
    UnitRole? Role,
    DetectedValue<string> Framework,
    DetectedValue<string> RuntimeVersion,
    DetectedValue<string> BuildCommand,
    DetectedValue<string> StartCommand,
    DetectedValue<int> Port,
    double Confidence,
    IReadOnlyList<DeclaredProcess> Processes,
    Ambiguity? Question = null,
    UnitKind? NotDeployedKind = null,
    string? NotDeployedReason = null);

/// <summary>
/// The Go detector (plan item 1.40; research §4, the Go row). A module's programs come from the listing
/// alone, with no file read: <c>main.go</c> at the module root is one binary, and every
/// <c>cmd/&lt;name&gt;/main.go</c> is one. Pure: reads only the snapshot.
/// </summary>
/// <remarks>
/// <para>
/// Fixture 19 is the reason for the naming rule. One module with <c>cmd/api</c> and <c>cmd/migrate</c> is
/// a server and a migration job; deploying both as servers gives a migrate container that exits, restarts
/// and never serves anything. The binary named like a server (<c>api</c>, <c>server</c>, <c>web</c>,
/// <c>http</c>) is the server; one named like a job (<c>migrate</c>, <c>worker</c>, <c>cron</c>,
/// <c>seed</c>, <c>job</c>) is a <see cref="DeclaredProcess"/>, recorded beside it. When no name settles
/// it, the role is a question, never a guess.
/// </para>
/// <para>
/// The build and start are <see cref="DetectionStatus.Defaulted"/> with the <c>main.go</c> named: the
/// file says a program is there, not how the repository means to build it.
/// </para>
/// </remarks>
internal static class GoUnitDetector
{
    /// <summary>The detector name on every <see cref="Evidence"/> this writes.</summary>
    public const string DetectorName = "go";

    /// <summary>The port DeployAI hands a Go server through <c>$PORT</c>.</summary>
    internal const int DefaultPort = 8080;

    private const string MainGo = "main.go";
    private const string GoModName = "go.mod";

    private static readonly string[] ServerNames = ["api", "server", "web", "http"];

    private static readonly Dictionary<string, UnitRole> ProcessNames = new(StringComparer.Ordinal)
    {
        ["migrate"] = UnitRole.Job,
        ["worker"] = UnitRole.Worker,
        ["cron"] = UnitRole.Job,
        ["seed"] = UnitRole.Job,
        ["job"] = UnitRole.Job,
    };

    private sealed record Binary(string Name, string MainPath, string PackageDirectory);

    /// <summary>
    /// Detects <paramref name="unit"/>. Commands run from <paramref name="workingDirectory"/>: a
    /// <c>go.work</c> member builds from the workspace root, so its package path is written from there.
    /// </summary>
    public static GoUnitDetection Detect(Unit unit, string workingDirectory, RepositorySnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(unit);
        ArgumentNullException.ThrowIfNull(snapshot);

        var read = snapshot.TryReadText(unit.ManifestPath, out var text);
        var goMod = read ? GoModFile.Parse(text) : null;
        var runtime = goMod?.GoVersion is { Length: > 0 } version
            ? DetectedValue<string>.Detected(version, 0.9,
                new Evidence(unit.ManifestPath, $"the go directive is {version}", DetectorName, EvidenceTiers.OwnManifest))
            : read
                ? DetectedValue<string>.NotApplicable("go.mod has no go directive, so the builder chooses a Go version")
                // Unread is not "has no go directive": nothing is known about the version it asks for.
                : DetectedValue<string>.Inconclusive(
                    $"{SnapshotManifests.UnreadReason(snapshot, unit.ManifestPath) ?? $"'{unit.ManifestPath}' was not read"}; "
                    + "the Go version it asks for is unknown, so the builder chooses one");

        var binaries = Binaries(unit, snapshot, goMod);
        if (binaries.Count == 0 && SnapshotManifests.CouldNotLook(snapshot, RepositoryPath.Combine(unit.AppRoot, MainGo)!))
        {
            // "Could not look" is never "a library": the listing that would show a main.go was cut short.
            return NotDeployed(runtime, UnitKind.Unknown, "") with { NotDeployedKind = null, NotDeployedReason = null };
        }

        if (binaries.Count == 0)
        {
            // No program in a module the listing showed is a library; with go.mod unread the listing
            // still decides it, since binaries come from the index, not the file.
            return NotDeployed(runtime, UnitKind.Library,
                $"a Go module with no main.go at its root or under cmd/<name>/ is a library other modules import");
        }

        if (binaries.Count == 1)
            return Server(unit, workingDirectory, binaries[0], runtime, [], 0.8);

        var named = binaries.Where(b => ServerNames.Contains(b.Name, StringComparer.Ordinal)).ToList();
        var others = binaries.Except(named).ToList();
        if (named.Count == 1)
        {
            var recorded = others.Where(b => ProcessNames.ContainsKey(b.Name)).ToList();
            var unrecognised = others.Except(recorded).ToList();
            var processes = recorded
                .Select(b => new DeclaredProcess(
                    unit.AppRoot,
                    b.Name,
                    ProcessNames[b.Name],
                    BinaryPath(b),
                    [new Evidence(b.MainPath, $"{b.MainPath} builds the '{b.Name}' program, which by its name runs beside the server rather than serving",
                        DetectorName, EvidenceTiers.ConfigFileOnly)],
                    // Nothing in a Go module declares a schedule: a job's is a question, a worker has none.
                    ProcessNames[b.Name] == UnitRole.Job
                        ? DetectedValue<string>.Inconclusive($"{b.MainPath} builds job {b.Name}, and nothing declares a schedule for it")
                        : DetectedValue<string>.NotApplicable($"{b.Name} is a worker, which runs continuously rather than on a schedule")))
                .ToList();
            return Server(unit, workingDirectory, named[0], runtime, processes, 0.8, recorded, unrecognised);
        }

        // Nothing settles which binary serves: deploy a placeholder at confidence 0 so the question has a
        // unit to answer for, and ask.
        var list = string.Join(", ", binaries.Select(b => $"{b.Name} ({b.MainPath})"));
        var reason = $"the Go module at {Label(unit.AppRoot)} builds {binaries.Count} programs — {list} — and "
                     + (named.Count == 0
                         ? $"none is named {string.Join(", ", ServerNames)}"
                         : $"more than one is named like a server")
                     + ", so which one serves HTTP is unknown";
        var evidence = binaries.Select(b => Evidence(b.MainPath, $"{b.MainPath} is a Go program")).ToArray();
        return new GoUnitDetection(
            UnitRole.Server,
            DetectedValue<string>.Detected("go", 0.8, evidence),
            runtime,
            DetectedValue<string>.Inconclusive(reason, evidence),
            DetectedValue<string>.Inconclusive(reason, evidence),
            DetectedValue<int>.Defaulted(DefaultPort, "DeployAI sets PORT; the server binds it"),
            0,
            [],
            new Ambiguity(SpecOverrideFields.Role, unit.AppRoot,
                [DeploymentPartRoles.Server, nameof(UnitRole.Worker).ToLowerInvariant(), nameof(UnitRole.Job).ToLowerInvariant()],
                reason));
    }

    /// <summary>
    /// The server <paramref name="binary"/>. Every recorded process is built beside it, so the
    /// <c>/app/&lt;name&gt;</c> its <see cref="DeclaredProcess"/> names exists in the image; a binary no
    /// rule recognises is named in the build's reason rather than dropped without a word.
    /// </summary>
    private static GoUnitDetection Server(
        Unit unit, string workingDirectory, Binary binary, DetectedValue<string> runtime, IReadOnlyList<DeclaredProcess> processes, double confidence,
        IReadOnlyList<Binary>? alsoBuilt = null, IReadOnlyList<Binary>? unrecognised = null)
    {
        var evidence = Evidence(binary.MainPath, $"{binary.MainPath} is the '{binary.Name}' program");
        var convention = "nothing in the repository says how it builds; this is the Go convention for one program";
        if (unrecognised is { Count: > 0 })
        {
            convention += $". The module also has {string.Join(", ", unrecognised.Select(b => $"'{b.Name}' ({b.MainPath})"))}, "
                          + "which no rule names a server, worker or job, so DeployAI neither builds nor runs it";
        }

        var build = string.Join(" && ", new[] { binary }.Concat(alsoBuilt ?? [])
            .Select(b => $"go build -o {BinaryPath(b)} {PackageArgument(b, workingDirectory)}"));
        return new GoUnitDetection(
            UnitRole.Server,
            DetectedValue<string>.Detected("go", 0.8, evidence),
            runtime,
            DetectedValue<string>.Defaulted(build, convention, evidence),
            DetectedValue<string>.Defaulted(BinaryPath(binary), convention, evidence),
            DetectedValue<int>.Defaulted(DefaultPort, "DeployAI sets PORT; the server binds it"),
            confidence,
            processes);
    }

    private static GoUnitDetection NotDeployed(DetectedValue<string> runtime, UnitKind kind, string reason) =>
        new(null,
            DetectedValue<string>.NotApplicable("no Go program in the module"),
            runtime,
            DetectedValue<string>.NotApplicable("nothing to build"),
            DetectedValue<string>.NotApplicable("nothing to start"),
            DetectedValue<int>.NotApplicable("nothing listens"),
            0,
            [],
            NotDeployedKind: kind,
            NotDeployedReason: reason);

    /// <summary>
    /// The module's programs, from the listing: <c>main.go</c> at its root, and <c>cmd/&lt;name&gt;/main.go</c>.
    /// Files inside a nested module (a directory below with its own <c>go.mod</c>) are that module's.
    /// </summary>
    private static List<Binary> Binaries(Unit unit, RepositorySnapshot snapshot, GoModFile? goMod)
    {
        var root = unit.AppRoot;
        var known = SnapshotManifests.KnownFiles(snapshot);
        var nested = known
            .Where(f => RepositoryPath.FileName(f) == GoModName && f != unit.ManifestPath && RepositoryPath.IsUnder(f, root))
            .Select(f => RepositoryPath.Parent(f)!)
            .ToList();

        var binaries = new List<Binary>();
        var rootMain = RepositoryPath.Combine(root, MainGo)!;
        if (SnapshotManifests.FileExists(snapshot, rootMain))
            binaries.Add(new Binary(RootBinaryName(root, goMod), rootMain, root));

        var cmd = RepositoryPath.Combine(root, "cmd")!;
        foreach (var main in known.Where(f => RepositoryPath.FileName(f) == MainGo
                                              && RepositoryPath.Parent(RepositoryPath.Parent(f)) == cmd
                                              && !nested.Any(n => RepositoryPath.IsUnder(f, n)))
                     .OrderBy(f => f, StringComparer.Ordinal))
        {
            var directory = RepositoryPath.Parent(main)!;
            binaries.Add(new Binary(RepositoryPath.FileName(directory), main, directory));
        }

        return binaries;
    }

    /// <summary>The last element of the module path (<c>github.com/acme/api</c> → <c>api</c>), else the folder's name.</summary>
    private static string RootBinaryName(string root, GoModFile? goMod)
    {
        var fromModule = goMod?.Module?.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
        // A major-version suffix (example.com/app/v2) is not the program's name.
        if (fromModule is { Length: > 1 } && fromModule[0] == 'v' && fromModule[1..].All(char.IsDigit))
            fromModule = goMod!.Module!.Split('/', StringSplitOptions.RemoveEmptyEntries).SkipLast(1).LastOrDefault();
        var name = fromModule ?? (root.Length == 0 ? null : RepositoryPath.FileName(root));
        return string.IsNullOrWhiteSpace(name) ? "app" : name;
    }

    private static string BinaryPath(Binary binary) => $"/app/{binary.Name}";

    /// <summary>The package argument to <c>go build</c>, written from <paramref name="workingDirectory"/>.</summary>
    private static string PackageArgument(Binary binary, string workingDirectory) =>
        RepositoryPath.RelativeTo(binary.PackageDirectory, workingDirectory) is { } relative
            ? relative.Length == 0 ? "." : "./" + relative
            : "./" + binary.PackageDirectory;

    private static Evidence Evidence(string path, string fact) =>
        new(path, fact, DetectorName, EvidenceTiers.ConfigFileOnly);

    private static string Label(string directory) => directory.Length == 0 ? "the repository root" : $"'{directory}'";
}
