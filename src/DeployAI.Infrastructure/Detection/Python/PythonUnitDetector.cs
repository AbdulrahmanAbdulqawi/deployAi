using DeployAI.Core.Deployments.Generation;
using System.Text.RegularExpressions;
using DeployAI.Core.Detection;
using DeployAI.Infrastructure.Detection.Explicit;

namespace DeployAI.Infrastructure.Detection.Python;

/// <summary>What the Python detector concluded about one unit.</summary>
/// <param name="Role">What it deploys as; <c>null</c> when it does not deploy.</param>
/// <param name="Framework">The framework slug, with the dependency or file that named it.</param>
/// <param name="RuntimeVersion">The Python version the repository pins.</param>
/// <param name="InstallCommand">The dependency install, following the unit's package manager.</param>
/// <param name="StartCommand">The start command.</param>
/// <param name="Port">The port it listens on.</param>
/// <param name="NotDeployedKind">
/// What the unit is when it does not deploy (<see cref="UnitKind.Tooling"/> for documentation,
/// <see cref="UnitKind.Library"/> for a package or CLI); <c>null</c> when it deploys or nothing could be read.
/// </param>
/// <param name="NotDeployedReason">Why it does not deploy, in words a user can read.</param>
/// <param name="Unread">
/// One reason per manifest in the unit that could not be read or parsed. Any at all means the detector
/// could not look at everything, so the unit is never called a library or documentation on what remains.
/// </param>
/// <param name="ReleaseCommand">
/// The migrate step a web server's ORM needs before it starts (plan item 2.4): Django's
/// <c>manage.py migrate</c> or Alembic's <c>upgrade head</c>. <c>null</c> when nothing points at one,
/// so a declaration or the pipeline's "nothing declares one" stands.
/// </param>
internal sealed record PythonUnitDetection(
    UnitRole? Role,
    DetectedValue<string> Framework,
    DetectedValue<string> RuntimeVersion,
    DetectedValue<string> InstallCommand,
    DetectedValue<string> StartCommand,
    DetectedValue<int> Port,
    UnitKind? NotDeployedKind = null,
    string? NotDeployedReason = null,
    IReadOnlyList<string>? Unread = null,
    DetectedValue<string>? ReleaseCommand = null);

/// <summary>
/// The Python detector (plan item 1.37; research §4): Django, FastAPI and Flask servers, Celery,
/// Dramatiq and RQ workers, documentation tooling, and libraries, from the dependencies the unit's own
/// manifests declare. Pure: reads only the snapshot.
/// </summary>
/// <remarks>
/// <para>
/// Every value carries the file and the fact it came from. A start command built from a convention
/// (<c>uvicorn main:app</c> because <c>main.py</c> exists) is <see cref="DetectionStatus.Defaulted"/>
/// with the file named, never <see cref="DetectionStatus.Detected"/>: nothing in the repository said
/// that is how it starts. One DeployAI cannot build at all is <see cref="DetectionStatus.Inconclusive"/>
/// with what it would have needed — a Django <c>manage.py</c> it could not read is "could not look",
/// not a guessed settings package.
/// </para>
/// <para>
/// A unit with no web framework and no Procfile is not deployed, and says why: documentation tooling
/// (fixture 14), or a library or CLI. Before this item every Python unit was "DeployAt cannot detect
/// Python yet", which for a MkDocs requirements file beside an Express server was a false alarm.
/// </para>
/// </remarks>
internal static class PythonUnitDetector
{
    private const string Detector = PythonFrameworkRecords.DetectorName;
    private const string Pyproject = "pyproject.toml";
    private const string Requirements = "requirements.txt";
    private const string Pipfile = "Pipfile";
    private const string ManagePy = "manage.py";
    private const string PythonVersionFile = ".python-version";

    /// <summary>The port DeployAI hands a Python server through <c>$PORT</c>.</summary>
    internal const int DefaultPort = 8000;

    private static readonly Regex SettingsModule = new(
        @"DJANGO_SETTINGS_MODULE['""]\s*,\s*['""]([A-Za-z_][\w.]*)['""]", RegexOptions.CultureInvariant);

    /// <summary>Detects <paramref name="unit"/>, a member of <paramref name="workspace"/> when it has one.</summary>
    /// <param name="unit">The unit.</param>
    /// <param name="workspace">Its Python workspace, when it has one.</param>
    /// <param name="snapshot">The snapshot the unit was mapped from.</param>
    /// <param name="workingDirectory">
    /// Where its commands run (<see cref="DetectedBuild.WorkingDirectory"/>); the app root when omitted.
    /// A release command names files relative to it.
    /// </param>
    public static PythonUnitDetection Detect(Unit unit, WorkspaceRoot? workspace, RepositorySnapshot snapshot, string? workingDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(unit);
        ArgumentNullException.ThrowIfNull(snapshot);

        var dependencies = PythonDependencies.Read(snapshot, unit.AppRoot, out var unread, out var pyproject);
        var detection = Classify(unit, workspace, snapshot, dependencies, unread, pyproject) with { Unread = unread };
        return detection.Role == UnitRole.Server
            ? detection with { ReleaseCommand = Release(detection, dependencies, snapshot, unit.AppRoot, workingDirectory ?? unit.AppRoot) }
            : detection;
    }

    private static PythonUnitDetection Classify(
        Unit unit,
        WorkspaceRoot? workspace,
        RepositorySnapshot snapshot,
        IReadOnlyDictionary<string, Evidence> dependencies,
        IReadOnlyList<string> unread,
        TomlTable? pyproject)
    {
        var root = unit.AppRoot;
        var runtime = Runtime(snapshot, unit, workspace, pyproject);
        var install = Install(snapshot, root, workspace);

        var web = PythonFrameworkRecords.All
            .Where(r => r.Kind == PythonFrameworkKind.Web)
            .Select(r => (Record: r, Evidence: Matches(r, dependencies, snapshot, root)))
            .FirstOrDefault(m => m.Evidence is not null);
        if (web.Record is not null)
        {
            return new PythonUnitDetection(
                UnitRole.Server,
                DetectedValue<string>.Detected(web.Record.Slug, web.Evidence!.Tier == EvidenceTiers.OwnManifest ? 0.9 : 0.8, web.Evidence),
                runtime,
                install,
                Start(web.Record, snapshot, root),
                DetectedValue<int>.Defaulted(DefaultPort, "DeployAI sets PORT; the start command binds it"));
        }

        var worker = PythonFrameworkRecords.All
            .Where(r => r.Kind == PythonFrameworkKind.Worker)
            .Select(r => (Record: r, Evidence: Matches(r, dependencies, snapshot, root)))
            .FirstOrDefault(m => m.Evidence is not null);
        if (worker.Record is not null)
        {
            return new PythonUnitDetection(
                UnitRole.Worker,
                DetectedValue<string>.Detected(worker.Record.Slug, 0.9, worker.Evidence!),
                runtime,
                install,
                DetectedValue<string>.Inconclusive(
                    $"{worker.Record.Slug} runs the worker, but nothing in the repository names the app module to start it with; a Procfile 'worker:' line would",
                    worker.Evidence!),
                DetectedValue<int>.NotApplicable("a worker serves no HTTP port"));
        }

        // A Procfile in the unit's own directory says how it runs even when no framework DeployAI knows does.
        if (ProcfileRole(snapshot, root) is { } declared)
        {
            var (role, evidence) = declared;
            return new PythonUnitDetection(
                role,
                DetectedValue<string>.Defaulted("python", "no framework DeployAI recognises; the Procfile says how it runs", evidence),
                runtime,
                install,
                DetectedValue<string>.Inconclusive("the Procfile declares how it starts", evidence),
                role == UnitRole.Server
                    ? DetectedValue<int>.Defaulted(DefaultPort, "DeployAI sets PORT; the start command binds it")
                    : DetectedValue<int>.NotApplicable("a worker serves no HTTP port"));
        }

        // "Could not look" is never "a library": with any manifest unread or unparsed, "no web
        // framework" is not known, so no decision is made and Unread says which file. Review of 1.37:
        // this once checked only "every manifest unread", so a pyproject.toml that would not parse beside
        // a requirements.txt listing requests was confidently a library; and an unparsed file alone left
        // the unit with no reason anywhere, because the map only asks whether the text was read.
        if (unread.Count > 0)
            return Undecided(runtime, install);

        var docs = PythonFrameworkRecords.All
            .Where(r => r.Kind == PythonFrameworkKind.Documentation)
            .Select(r => (Record: r, Evidence: Matches(r, dependencies, snapshot, root)))
            .FirstOrDefault(m => m.Evidence is not null);
        if (docs.Record is not null)
            return Undecided(runtime, install) with
            {
                Framework = DetectedValue<string>.Detected(docs.Record.Slug, 0.9, docs.Evidence!),
                NotDeployedKind = UnitKind.Tooling,
                NotDeployedReason =
                    $"documentation tooling: {docs.Evidence!.Path} lists {docs.Record.Slug} and no web framework, so it builds documentation rather than running an app",
            };

        return Undecided(runtime, install) with
        {
            NotDeployedKind = UnitKind.Library,
            NotDeployedReason = "a Python package with no web framework or Procfile reads as a library or CLI",
        };
    }

    private static PythonUnitDetection Undecided(DetectedValue<string> runtime, DetectedValue<string> install) =>
        new(null,
            DetectedValue<string>.NotApplicable("no Python framework DeployAI recognises"),
            runtime,
            install,
            DetectedValue<string>.NotApplicable("nothing to start"),
            DetectedValue<int>.NotApplicable("nothing listens"));

    /// <summary>The evidence that selects <paramref name="record"/>, or null.</summary>
    private static Evidence? Matches(
        PythonFrameworkRecord record, IReadOnlyDictionary<string, Evidence> dependencies, RepositorySnapshot snapshot, string root)
    {
        foreach (var name in record.Dependencies)
        {
            if (dependencies.TryGetValue(name, out var evidence))
                return evidence;
        }

        if (record.MarkerFile is { } marker && RepositoryPath.Combine(root, marker) is { } path
                                            && SnapshotManifests.FileExists(snapshot, path))
            return new Evidence(path, $"{path} is {record.Slug}'s entry point", Detector, EvidenceTiers.ConfigFileOnly);

        return null;
    }

    // ---- Start ------------------------------------------------------------------------------------

    private static DetectedValue<string> Start(PythonFrameworkRecord record, RepositorySnapshot snapshot, string root) =>
        record.Start == PythonStartKind.DjangoWsgi
            ? DjangoStart(snapshot, root)
            : AppModuleStart(record, snapshot, root);

    /// <summary>
    /// gunicorn on the package <c>DJANGO_SETTINGS_MODULE</c> names (<c>'mysite.settings'</c> gives
    /// <c>mysite</c>), from the unit's <c>manage.py</c> or, when it has none, the one <c>manage.py</c> one
    /// folder down — gunicorn then changes into that folder.
    /// </summary>
    /// <remarks>
    /// Review of 1.37: the common Django layout keeps <c>requirements.txt</c> at the root and the project
    /// in <c>src/</c>. The unit is the root, and the start once read "there is no manage.py" with
    /// <c>src/manage.py</c> in the index.
    /// </remarks>
    private static DetectedValue<string> DjangoStart(RepositorySnapshot snapshot, string root)
    {
        var (located, problem, several) = LocateManagePy(snapshot, root);
        if (located is not { } path)
            return DetectedValue<string>.Inconclusive(several
                ? $"{problem}, so which Django project gunicorn serves is unknown"
                : $"{problem}, so the settings package gunicorn serves is unknown");
        var chdir = RepositoryPath.Parent(path) == root ? "" : RepositoryPath.RelativeTo(RepositoryPath.Parent(path), root)!;

        if (!snapshot.TryReadText(path, out var text))
            return DetectedValue<string>.Inconclusive($"{path} could not be read, so the settings package gunicorn serves is unknown");

        var match = SettingsModule.Match(text);
        if (!match.Success)
            return DetectedValue<string>.Inconclusive($"{path} sets no DJANGO_SETTINGS_MODULE, so the settings package gunicorn serves is unknown");

        var module = match.Groups[1].Value;
        var package = module.Split('.')[0];
        var command = string.Format(System.Globalization.CultureInfo.InvariantCulture,
            PythonFrameworkRecords.StartTemplate(PythonStartKind.DjangoWsgi), package);
        if (chdir.Length > 0)
            command = $"gunicorn --chdir {chdir} {command["gunicorn ".Length..]}";
        return DetectedValue<string>.Detected(
            command,
            0.9,
            new Evidence(path, $"{path} sets DJANGO_SETTINGS_MODULE to '{module}'", Detector, EvidenceTiers.OwnManifest));
    }

    /// <summary>
    /// The unit's <c>manage.py</c>, or the one <c>manage.py</c> one folder down; otherwise null and why
    /// none could be chosen, and whether that is because there are several.
    /// </summary>
    private static (string? Path, string? Problem, bool Several) LocateManagePy(RepositorySnapshot snapshot, string root)
    {
        var path = RepositoryPath.Combine(root, ManagePy)!;
        if (SnapshotManifests.FileExists(snapshot, path))
            return (path, null, false);

        var below = SnapshotManifests.KnownFiles(snapshot)
            .Where(f => RepositoryPath.FileName(f) == ManagePy
                        && RepositoryPath.Parent(f) is { } parent && parent != root
                        && RepositoryPath.Parent(parent) == root)
            .ToList();
        return below.Count switch
        {
            1 => (below[0], null, false),
            0 => (null, $"there is no {path}, nor one a folder below it", false),
            _ => (null, $"{path} is not there, and {string.Join(" and ", below)} are each one folder down", true),
        };
    }

    // ---- Release ----------------------------------------------------------------------------------

    private static readonly Regex DjangoInitialMigration = new(@"^0001_\w*\.py$", RegexOptions.CultureInvariant);

    /// <summary>
    /// The migrate step a Python server's ORM needs (plan item 2.4): Django's <c>manage.py migrate</c>
    /// when any app below the unit commits a migrations package, else Alembic's <c>upgrade head</c> when
    /// <c>alembic</c> is a dependency and <c>alembic.ini</c> is at the working directory or app root.
    /// Django wins when both are there: its migrate owns the tables of the models it serves. Tree lookup
    /// only; the one file read is the <c>manage.py</c> the start command already read.
    /// </summary>
    private static DetectedValue<string>? Release(
        PythonUnitDetection detection,
        IReadOnlyDictionary<string, Evidence> dependencies,
        RepositorySnapshot snapshot,
        string root,
        string workingDirectory)
    {
        if (detection.Framework.Value == "django")
            return DjangoRelease(snapshot, root, workingDirectory);

        if (!dependencies.TryGetValue("alembic", out var alembic))
            return null;

        foreach (var directory in new[] { workingDirectory, root }.Distinct(StringComparer.Ordinal))
        {
            var ini = RepositoryPath.Combine(directory, "alembic.ini")!;
            if (!SnapshotManifests.FileExists(snapshot, ini))
                continue;
            // alembic.ini's script_location is relative to where alembic runs, so it runs from the ini's directory.
            var prefix = directory == workingDirectory
                ? ""
                : $"cd {RepositoryPath.RelativeTo(directory, workingDirectory) ?? directory} && ";
            return DetectedValue<string>.Detected($"{prefix}alembic upgrade head", 0.85,
                alembic,
                new Evidence(ini, $"{ini} is committed", Detector, EvidenceTiers.ConfigFileOnly));
        }

        return null;
    }

    private static DetectedValue<string> DjangoRelease(RepositorySnapshot snapshot, string root, string workingDirectory)
    {
        var where = root.Length == 0 ? "the repository root" : root;
        var migrations = SnapshotManifests.KnownFiles(snapshot)
            .Where(f => RepositoryPath.IsUnder(f, root)
                        && RepositoryPath.Parent(f) is { } dir
                        && RepositoryPath.FileName(dir) == "migrations"
                        && (RepositoryPath.FileName(f) == "__init__.py" || DjangoInitialMigration.IsMatch(RepositoryPath.FileName(f))))
            // The package marker names the migrations package best; an initial migration stands in when it is all there is.
            .OrderBy(f => RepositoryPath.FileName(f) == "__init__.py" ? 0 : 1)
            .ThenBy(f => f, StringComparer.Ordinal)
            .ToList();
        if (migrations.Count == 0)
        {
            // As for Prisma: a listing cut short below the unit cannot vouch that no app has migrations.
            var probe = RepositoryPath.Combine(root, "app/migrations/__init__.py")!;
            return snapshot.Lookup(probe) == PathState.Unreadable
                ? DetectedValue<string>.Inconclusive(
                    $"the repository listing could not show everything below {where}, so whether a Django app there has migrations is unknown")
                : DetectedValue<string>.NotApplicable(
                    $"no Django app below {where} has a migrations package, so there is nothing to migrate");
        }

        var migrationsEvidence = new Evidence(migrations[0], $"{migrations[0]} is a committed Django migration", Detector, EvidenceTiers.ConfigFileOnly);
        var (managePy, problem, _) = LocateManagePy(snapshot, root);
        if (managePy is null)
            return DetectedValue<string>.Inconclusive($"{problem}, so the manage.py that runs the migrations is unknown", migrationsEvidence);

        if (RepositoryPath.RelativeTo(managePy, workingDirectory) is not { } relative)
            return DetectedValue<string>.Inconclusive(
                $"{managePy} is outside the working directory '{workingDirectory}', so how to run its migrations from there is unknown",
                migrationsEvidence);

        return DetectedValue<string>.Detected($"python {relative} migrate --noinput", 0.9,
            new Evidence(managePy, $"{managePy} is the Django project's manage.py", Detector, EvidenceTiers.OwnManifest),
            migrationsEvidence);
    }

    /// <summary>
    /// The framework's server on the first conventional module the index lists. Defaulted: the file's
    /// existence is evidence for where the app is, not a statement of how to start it.
    /// </summary>
    private static DetectedValue<string> AppModuleStart(PythonFrameworkRecord record, RepositorySnapshot snapshot, string root)
    {
        foreach (var candidate in PythonFrameworkRecords.AppModuleCandidates)
        {
            var path = RepositoryPath.Combine(root, candidate)!;
            if (!SnapshotManifests.FileExists(snapshot, path))
                continue;
            var module = candidate[..^".py".Length].Replace('/', '.');
            return DetectedValue<string>.Defaulted(
                string.Format(System.Globalization.CultureInfo.InvariantCulture, PythonFrameworkRecords.StartTemplate(record.Start), module),
                $"{record.Slug} apps conventionally expose 'app' in {candidate}; nothing in the repository says how it starts",
                new Evidence(path, $"{path} is the first of {string.Join(", ", PythonFrameworkRecords.AppModuleCandidates)} in the app",
                    Detector, EvidenceTiers.ConfigFileOnly));
        }

        return DetectedValue<string>.Inconclusive(
            $"none of {string.Join(", ", PythonFrameworkRecords.AppModuleCandidates)} is in {(root.Length == 0 ? "the repository root" : root)}, so which module holds the {record.Slug} app is unknown");
    }

    private static (UnitRole Role, Evidence Evidence)? ProcfileRole(RepositorySnapshot snapshot, string root)
    {
        var path = RepositoryPath.Combine(root, ProcfileReader.FileName)!;
        if (!SnapshotManifests.FileExists(snapshot, path))
            return null;
        var procfile = ProcfileReader.Read(snapshot, path);
        if (procfile.Processes.FirstOrDefault(p => p.Name == "web") is { } web)
            return (UnitRole.Server, web.Evidence);
        return procfile.Processes.FirstOrDefault(p => p.Name != "release") is { } other
            ? (UnitRole.Worker, other.Evidence)
            : null;
    }

    // ---- Install and runtime ---------------------------------------------------------------------

    /// <summary>The install command of the unit's package manager, as sure as the manager is.</summary>
    private static DetectedValue<string> Install(RepositorySnapshot snapshot, string root, WorkspaceRoot? workspace)
    {
        var manager = workspace?.Manager ?? DetectedValue<string>.Defaulted(PackageManagerNames.Pip, "no Python workspace names a package manager");
        var command = manager.Value switch
        {
            PackageManagerNames.Uv => "uv sync --frozen",
            PackageManagerNames.Poetry => "poetry install --no-root",
            PackageManagerNames.Pipenv => "pipenv install --deploy",
            _ => NixpacksPythonInstall.Wrap(SnapshotManifests.FileExists(snapshot, RepositoryPath.Combine(root, Requirements)!)
                ? "pip install -r requirements.txt"
                : "pip install ."),
        };

        return manager.Status == DetectionStatus.Detected
            ? DetectedValue<string>.Detected(command, manager.Confidence, (manager.Evidence ?? []).ToArray())
            : DetectedValue<string>.Defaulted(command, manager.Reason ?? "the package manager is a default", (manager.Evidence ?? []).ToArray());
    }

    /// <summary>The Python version the repository pins, nearest first.</summary>
    private static DetectedValue<string> Runtime(RepositorySnapshot snapshot, Unit unit, WorkspaceRoot? workspace, TomlTable? pyproject)
    {
        var directories = new List<string> { unit.AppRoot };
        if (workspace is not null && workspace.Path != unit.AppRoot)
            directories.Add(workspace.Path);

        foreach (var directory in directories)
        {
            var path = RepositoryPath.Combine(directory, PythonVersionFile)!;
            if (snapshot.TryReadText(path, out var text) && text.Trim() is { Length: > 0 } version)
                return DetectedValue<string>.Detected(version, 0.9,
                    new Evidence(path, $"{path} pins Python {version}", Detector, EvidenceTiers.ExplicitConfig));
        }

        if (pyproject?.Table("project")?.String("requires-python") is { Length: > 0 } range)
            return DetectedValue<string>.Detected(range, 0.8,
                new Evidence(RepositoryPath.Combine(unit.AppRoot, Pyproject)!, $"requires-python is {range}", Detector, EvidenceTiers.OwnManifest));

        return DetectedValue<string>.NotApplicable(
            "nothing pins a Python version (.python-version or requires-python), so the builder chooses one");
    }
}

/// <summary>Python dependency lists, read from every manifest a unit's directory holds.</summary>
internal static class PythonDependencies
{
    private static readonly char[] NameEnd = ['=', '<', '>', '~', '[', ';', '!', '@', '(', ' ', '\t', ','];

    /// <summary>
    /// Every dependency <paramref name="directory"/>'s manifests declare — <c>[project].dependencies</c>
    /// and <c>[tool.poetry.dependencies]</c> in <c>pyproject.toml</c>, <c>requirements.txt</c>, and
    /// <c>Pipfile</c>'s <c>[packages]</c> — by normalised name, each with the first evidence naming it.
    /// <paramref name="unread"/> holds one reason for each manifest there that could not be read or parsed.
    /// </summary>
    public static IReadOnlyDictionary<string, Evidence> Read(
        RepositorySnapshot snapshot, string directory, out IReadOnlyList<string> unread, out TomlTable? pyproject)
    {
        var found = new Dictionary<string, Evidence>(StringComparer.Ordinal);
        var problems = new List<string>();
        unread = problems;
        pyproject = null;

        var pyprojectPath = RepositoryPath.Combine(directory, "pyproject.toml")!;
        if (SnapshotManifests.FileExists(snapshot, pyprojectPath))
        {
            pyproject = Toml(snapshot, pyprojectPath, problems);
            if (pyproject is not null)
            {
                foreach (var spec in pyproject.Table("project")?.StringArray("dependencies") ?? [])
                    Add(found, NameOf(spec), pyprojectPath, $"{pyprojectPath} lists {spec} in [project].dependencies");
                if (pyproject.Table("tool.poetry.dependencies") is { } poetry)
                {
                    foreach (var key in poetry.Keys.Where(k => !string.Equals(k, "python", StringComparison.OrdinalIgnoreCase)))
                        Add(found, Normalize(key), pyprojectPath, $"{pyprojectPath} lists {key} in [tool.poetry.dependencies]");
                }
            }
        }

        var requirementsPath = RepositoryPath.Combine(directory, "requirements.txt")!;
        if (SnapshotManifests.FileExists(snapshot, requirementsPath))
        {
            if (!snapshot.TryReadText(requirementsPath, out var text))
                problems.Add(SnapshotManifests.UnreadReason(snapshot, requirementsPath)!);
            else
            {
                foreach (var raw in text.Split('\n'))
                {
                    var hash = raw.IndexOf('#');
                    var line = (hash >= 0 ? raw[..hash] : raw).Trim();
                    if (line.Length == 0 || line.StartsWith('-'))
                        continue;
                    Add(found, NameOf(line), requirementsPath, $"{requirementsPath} lists {line}");
                }
            }
        }

        var pipfilePath = RepositoryPath.Combine(directory, "Pipfile")!;
        if (SnapshotManifests.FileExists(snapshot, pipfilePath))
        {
            if (Toml(snapshot, pipfilePath, problems) is { } pipfile)
            {
                foreach (var key in pipfile.Table("packages")?.Keys ?? [])
                    Add(found, Normalize(key), pipfilePath, $"{pipfilePath} lists {key} in [packages]");
            }
        }

        return found;
    }

    /// <summary>The file's TOML, or null with a reason saying whether it could not be read or could not be parsed.</summary>
    private static TomlTable? Toml(RepositorySnapshot snapshot, string path, List<string> problems)
    {
        if (!snapshot.TryReadText(path, out var text))
        {
            problems.Add(SnapshotManifests.UnreadReason(snapshot, path)!);
            return null;
        }

        var table = TomlLite.Parse(text);
        if (table is null)
            problems.Add($"'{path}' could not be parsed as TOML, so nothing in it was used and DeployAt cannot tell what the Python app there is.");
        return table;
    }

    /// <summary>The normalised package name of a requirement specifier (<c>uvicorn[standard]>=0.29</c> → <c>uvicorn</c>), or null.</summary>
    public static string? NameOf(string spec)
    {
        var trimmed = spec.Trim();
        if (trimmed.Length == 0 || trimmed.Contains("://", StringComparison.Ordinal))
            return null;
        var end = trimmed.IndexOfAny(NameEnd);
        var name = (end < 0 ? trimmed : trimmed[..end]).Trim();
        return name.Length == 0 ? null : Normalize(name);
    }

    /// <summary>PEP 503's normal form: lower case, with every run of <c>-</c>, <c>_</c> and <c>.</c> one <c>-</c>.</summary>
    public static string Normalize(string name) =>
        Regex.Replace(name.Trim().ToLowerInvariant(), "[-_.]+", "-");

    private static void Add(Dictionary<string, Evidence> found, string? name, string path, string fact)
    {
        if (name is not null)
            found.TryAdd(name, new Evidence(path, fact, PythonFrameworkRecords.DetectorName, EvidenceTiers.OwnManifest));
    }
}
