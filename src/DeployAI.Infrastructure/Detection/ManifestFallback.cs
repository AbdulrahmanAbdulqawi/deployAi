using System.Text.RegularExpressions;
using DeployAI.Core.Detection;

namespace DeployAI.Infrastructure.Detection;

/// <summary>
/// The last mapper: every manifest no workspace claimed becomes a unit in a single-unit workspace of
/// its own (research §6.1 step 5), for every ecosystem, so no manifest is silently dropped.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><c>package.json</c> → Node, with the package manager read from its own directory, so an
/// isolated <c>client/</c> and <c>server/</c> each get their own (fixture 23).</item>
/// <item><c>*.csproj</c> / <c>*.fsproj</c> → .NET, one unclassified unit per project file. In the
/// default mapper list <see cref="Dotnet.DotnetWorkspaceMapper"/> claims every project file first, with
/// kinds and edges; this branch only runs without it.</item>
/// <item><c>pyproject.toml</c>, <c>requirements.txt</c>, <c>Pipfile</c> in one directory → one Python
/// unit.</item>
/// <item><c>go.mod</c> → Go, <c>Cargo.toml</c> → Rust, <c>composer.json</c> → PHP, <c>Gemfile</c> →
/// Ruby, <c>mix.exs</c> → Elixir (plan item 2.20).</item>
/// <item><c>deno.json</c> / <c>deno.jsonc</c> → Deno (plan item 2.23): one unit per directory, read from
/// <c>deno.json</c> when both are there (Deno's own precedence), the other claimed with it.</item>
/// <item><c>pom.xml</c> → Java on Maven, <c>build.gradle</c> / <c>build.gradle.kts</c> → Java on Gradle (plan
/// item 2.13): one unit per directory, Maven's manifest when both are there, the other build files claimed
/// with it. <c>settings.gradle*</c> is always claimed and never a unit: it configures a build, it is not
/// one. The modules of a multi-module build are claimed first by <see cref="Java.JvmWorkspaceMapper"/>
/// (plan item 2.27); what reaches this branch is a single-module build, or a build whose root could not be
/// read to say which modules it has.</item>
/// <item>A directory with <c>index.html</c> and no manifest in it or above it → Static (fixture 22).
/// The "or above it" is what keeps a Vite app's root <c>index.html</c> and an Angular app's
/// <c>src/index.html</c> from becoming second units.</item>
/// </list>
/// A manifest the snapshot could not read still yields a unit, with
/// <see cref="Unit.ManifestReadable"/> false and a reason naming the path (fixture 38): a unit known
/// to exist but unread is an honest answer; a missing one is a confident wrong one.
/// </remarks>
internal sealed class ManifestFallback : IWorkspaceMapper
{
    private static readonly string[] PythonManifests = ["pyproject.toml", "Pipfile", "requirements.txt"];

    /// <summary>JVM build files, in the order one is chosen as a directory's unit manifest.</summary>
    private static readonly (string File, string Manager)[] JvmBuildFiles =
    [
        ("pom.xml", PackageManagerNames.Maven),
        ("build.gradle", PackageManagerNames.Gradle),
        ("build.gradle.kts", PackageManagerNames.Gradle),
    ];

    private static readonly string[] GradleSettingsFiles = ["settings.gradle", "settings.gradle.kts"];

    /// <summary>Deno's config files, in the order one is chosen as a directory's unit manifest.</summary>
    private static readonly string[] DenoManifests = ["deno.json", "deno.jsonc"];

    private static readonly Dictionary<string, (Ecosystem Ecosystem, string Manager)> SingleFileManifests =
        new(StringComparer.Ordinal)
        {
            ["go.mod"] = (Ecosystem.Go, PackageManagerNames.Go),
            ["Cargo.toml"] = (Ecosystem.Rust, PackageManagerNames.Cargo),
            ["composer.json"] = (Ecosystem.Php, PackageManagerNames.Composer),
            ["Gemfile"] = (Ecosystem.Ruby, PackageManagerNames.Bundler),
            ["mix.exs"] = (Ecosystem.Elixir, PackageManagerNames.Mix),
        };

    /// <inheritdoc />
    public WorkspaceMapperOutput Map(RepositorySnapshot snapshot, ISet<string> claimedManifests)
    {
        var known = SnapshotManifests.KnownFiles(snapshot);
        var knownSet = new HashSet<string>(known, StringComparer.Ordinal);
        var workspaces = new List<WorkspaceRoot>();
        var units = new List<Unit>();
        var reasons = new List<string>();

        // Every directory holding any manifest, claimed or not: a static index.html under one is part
        // of that unit, not a site of its own.
        var manifestDirs = new HashSet<string>(StringComparer.Ordinal);

        foreach (var file in known)
        {
            var name = RepositoryPath.FileName(file);
            var dir = RepositoryPath.Parent(file)!;
            if (IsManifest(name))
                manifestDirs.Add(dir);
            if (claimedManifests.Contains(file))
                continue;

            if (name == "package.json")
            {
                var (manager, lockfile) = NodeWorkspaceMapper.DetectManagerForPackage(snapshot, dir);
                var orchestrators = NodeWorkspaceMapper.Orchestrators(snapshot, dir);
                workspaces.Add(new WorkspaceRoot(dir, Ecosystem.Node, manager, file, lockfile, [], orchestrators));
                // A monorepo tool beside a package.json DeployAI could not read is almost certainly a
                // workspace root whose member list is in that file. Its packages are still mapped, as
                // workspaces of their own; this says why they are not grouped, rather than letting the
                // split read as the repository's real shape.
                if (orchestrators.Count > 0
                    && !(snapshot.TryReadText(file, out var rootText) && SnapshotManifests.ParseJsonObject(rootText) is not null))
                    reasons.Add($"'{file}' could not be read, and {(dir.Length == 0 ? "the repository root" : $"'{dir}'")} configures "
                                + $"{string.Join(", ", orchestrators)}, so it is probably a workspace root whose members are unknown. "
                                + "The packages below it are mapped as separate workspaces.");
                units.AddRange(NodeWorkspaceMapper.BuildUnits(snapshot, dir, [(file, UnitKind.Unknown)], reasons));
                claimedManifests.Add(file);
            }
            else if (name.EndsWith(".csproj", StringComparison.Ordinal) || name.EndsWith(".fsproj", StringComparison.Ordinal))
            {
                // One unit per project file; a directory with two project files is two units.
                if (!workspaces.Any(w => w.Path == dir && w.Ecosystem == Ecosystem.DotNet))
                    workspaces.Add(SingleTool(dir, Ecosystem.DotNet, file, PackageManagerNames.DotNet,
                        "a .NET project restores with the dotnet CLI"));
                units.Add(NewUnit(snapshot, file, Path.GetFileNameWithoutExtension(name), Ecosystem.DotNet, reasons, readName: false));
                claimedManifests.Add(file);
            }
            else if (SingleFileManifests.TryGetValue(name, out var single))
            {
                workspaces.Add(SingleTool(dir, single.Ecosystem, file, single.Manager, $"{name} is {single.Ecosystem}'s manifest"));
                units.Add(NewUnit(snapshot, file, null, single.Ecosystem, reasons, readName: true));
                claimedManifests.Add(file);
            }
        }

        foreach (var dir in known
                     .Where(f => PythonManifests.Contains(RepositoryPath.FileName(f)) && !claimedManifests.Contains(f))
                     .Select(f => RepositoryPath.Parent(f)!)
                     .Distinct(StringComparer.Ordinal))
        {
            var files = PythonManifests
                .Select(m => RepositoryPath.Combine(dir, m)!)
                .Where(p => knownSet.Contains(p) && !claimedManifests.Contains(p))
                .ToList();
            var primary = files[0];
            workspaces.Add(new WorkspaceRoot(dir, Ecosystem.Python, PythonManager(snapshot, dir), primary,
                PythonLockfile(snapshot, dir), [], []));
            var unit = NewUnit(snapshot, primary, null, Ecosystem.Python, reasons, readName: true);
            // The unit's manifests are read together: an unreadable pyproject.toml beside a
            // requirements.txt that was read is a partly-seen unit, not an unseen one.
            foreach (var other in files.Skip(1))
            {
                if (snapshot.TryReadText(other, out _))
                    unit = unit with { ManifestReadable = true };
                else
                    reasons.Add(SnapshotManifests.UnreadReason(snapshot, other)!);
            }

            units.Add(unit);
            foreach (var f in files)
                claimedManifests.Add(f);
        }

        foreach (var dir in known
                     .Where(f => JvmBuildFiles.Any(b => b.File == RepositoryPath.FileName(f)) && !claimedManifests.Contains(f))
                     .Select(f => RepositoryPath.Parent(f)!)
                     .Distinct(StringComparer.Ordinal))
        {
            var files = JvmBuildFiles
                .Select(b => (Path: RepositoryPath.Combine(dir, b.File)!, b.File, b.Manager))
                .Where(b => knownSet.Contains(b.Path) && !claimedManifests.Contains(b.Path))
                .ToList();
            var primary = files[0];
            workspaces.Add(SingleTool(dir, Ecosystem.Java, primary.Path, primary.Manager,
                $"{primary.File} is {(primary.Manager == PackageManagerNames.Maven ? "Maven" : "Gradle")}'s build file"));
            units.Add(NewUnit(snapshot, primary.Path, null, Ecosystem.Java, reasons, readName: true));
            foreach (var file in files)
                claimedManifests.Add(file.Path);
        }

        foreach (var dir in known
                     .Where(f => DenoManifests.Contains(RepositoryPath.FileName(f)) && !claimedManifests.Contains(f))
                     .Select(f => RepositoryPath.Parent(f)!)
                     .Distinct(StringComparer.Ordinal))
        {
            var files = DenoManifests
                .Select(m => RepositoryPath.Combine(dir, m)!)
                .Where(p => knownSet.Contains(p) && !claimedManifests.Contains(p))
                .ToList();
            var primary = files[0];
            workspaces.Add(SingleTool(dir, Ecosystem.Deno, primary, PackageManagerNames.Deno,
                $"{RepositoryPath.FileName(primary)} is Deno's config file"));
            units.Add(NewUnit(snapshot, primary, null, Ecosystem.Deno, reasons, readName: true));
            foreach (var file in files)
                claimedManifests.Add(file);
        }

        // A Gradle settings file is part of the build beside or above it; the Java detector reads it.
        foreach (var settings in known.Where(f => GradleSettingsFiles.Contains(RepositoryPath.FileName(f))))
            claimedManifests.Add(settings);

        // Shallowest first, so a site's nested about/index.html is part of it rather than a second site.
        foreach (var html in known
                     .Where(f => RepositoryPath.FileName(f) == "index.html")
                     .OrderBy(f => f.Count(c => c == '/'))
                     .ThenBy(f => f, StringComparer.Ordinal))
        {
            var dir = RepositoryPath.Parent(html)!;
            if (claimedManifests.Contains(html) || HasManifestAtOrAbove(dir, manifestDirs))
                continue;

            workspaces.Add(new WorkspaceRoot(dir, Ecosystem.Static,
                DetectedValue<string>.NotApplicable("a static site has no packages to install"), html, null, [], []));
            units.Add(NewUnit(snapshot, html, null, Ecosystem.Static, reasons, readName: false, manifestMustBeRead: false));
            claimedManifests.Add(html);
            manifestDirs.Add(dir); // a nested about/index.html is part of this site
        }

        return new WorkspaceMapperOutput(workspaces, units, [], reasons);
    }

    private static bool IsManifest(string name) =>
        name == "package.json"
        || name.EndsWith(".csproj", StringComparison.Ordinal)
        || name.EndsWith(".fsproj", StringComparison.Ordinal)
        || PythonManifests.Contains(name)
        || SingleFileManifests.ContainsKey(name)
        || JvmBuildFiles.Any(b => b.File == name)
        || GradleSettingsFiles.Contains(name)
        || DenoManifests.Contains(name);

    private static bool HasManifestAtOrAbove(string dir, HashSet<string> manifestDirs)
    {
        for (string? d = dir; d is not null; d = RepositoryPath.Parent(d))
        {
            if (manifestDirs.Contains(d))
                return true;
        }

        return false;
    }

    private static WorkspaceRoot SingleTool(string dir, Ecosystem ecosystem, string manifest, string manager, string fact) =>
        new(dir, ecosystem,
            DetectedValue<string>.Detected(manager, 1.0,
                new Evidence(manifest, fact, SnapshotManifests.Detector, EvidenceTiers.ExplicitConfig)),
            manifest, null, [], []);

    private static Unit NewUnit(
        RepositorySnapshot snapshot,
        string manifest,
        string? fixedName,
        Ecosystem ecosystem,
        List<string> reasons,
        bool readName,
        bool manifestMustBeRead = true)
    {
        var appRoot = RepositoryPath.Parent(manifest)!;
        var readable = snapshot.TryReadText(manifest, out var text);
        if (!readable && manifestMustBeRead)
            reasons.Add(SnapshotManifests.UnreadReason(snapshot, manifest)!);

        return new Unit(
            appRoot,
            fixedName ?? (readName && readable ? ReadName(RepositoryPath.FileName(manifest), text) : null),
            ecosystem,
            manifest,
            appRoot,
            UnitKind.Unknown,
            [],
            SnapshotManifests.IsInExampleDirectory(appRoot),
            readable || !manifestMustBeRead);
    }

    /// <summary>The name a manifest declares, read with the least parsing that answers it.</summary>
    private static string? ReadName(string manifestName, string text) => manifestName switch
    {
        "go.mod" => Regex.Match(text, @"^\s*module\s+(\S+)", RegexOptions.Multiline) is { Success: true } m ? m.Groups[1].Value : null,
        "Cargo.toml" => TomlName(text, "package"),
        "pyproject.toml" => TomlName(text, "project") ?? TomlName(text, "tool.poetry"),
        "composer.json" => SnapshotManifests.ParseJsonObject(text) is { } json ? SnapshotManifests.StringProperty(json, "name") : null,
        // A JSR package's name (@scope/name); an app usually declares none.
        "deno.json" or "deno.jsonc" => SnapshotManifests.ParseJsonObject(text) is { } deno ? SnapshotManifests.StringProperty(deno, "name") : null,
        // The project's own artifactId, never the <parent>'s: spring-boot-starter-parent names every app.
        "pom.xml" => Java.PomFile.Parse(text)?.ArtifactId,
        _ => null,
    };

    /// <summary><c>name = "…"</c> inside the <c>[table]</c> section of a TOML file.</summary>
    private static string? TomlName(string text, string table)
    {
        var inTable = false;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith('['))
            {
                inTable = line == $"[{table}]";
                continue;
            }

            if (inTable && Regex.Match(line, @"^name\s*=\s*[""']([^""']+)[""']") is { Success: true } m)
                return m.Groups[1].Value;
        }

        return null;
    }

    private static readonly (string File, string Manager)[] PythonLockfiles =
    [
        ("uv.lock", PackageManagerNames.Uv),
        ("poetry.lock", PackageManagerNames.Poetry),
        ("Pipfile.lock", PackageManagerNames.Pipenv),
    ];

    private static string? PythonLockfile(RepositorySnapshot snapshot, string dir) =>
        PythonLockfiles
            .Select(l => RepositoryPath.Combine(dir, l.File)!)
            .FirstOrDefault(p => SnapshotManifests.FileExists(snapshot, p));

    private static DetectedValue<string> PythonManager(RepositorySnapshot snapshot, string dir)
    {
        foreach (var (file, manager) in PythonLockfiles)
        {
            var path = RepositoryPath.Combine(dir, file)!;
            if (SnapshotManifests.FileExists(snapshot, path))
                return DetectedValue<string>.Detected(manager, 0.9,
                    new Evidence(path, $"{file} is committed", SnapshotManifests.Detector, EvidenceTiers.OwnManifest));
        }

        var pipfile = RepositoryPath.Combine(dir, "Pipfile")!;
        if (SnapshotManifests.FileExists(snapshot, pipfile))
            return DetectedValue<string>.Detected(PackageManagerNames.Pipenv, 0.8,
                new Evidence(pipfile, "Pipfile is Pipenv's manifest", SnapshotManifests.Detector, EvidenceTiers.OwnManifest));

        var requirements = RepositoryPath.Combine(dir, "requirements.txt")!;
        if (SnapshotManifests.FileExists(snapshot, requirements))
            return DetectedValue<string>.Detected(PackageManagerNames.Pip, 0.8,
                new Evidence(requirements, "requirements.txt is pip's dependency list", SnapshotManifests.Detector, EvidenceTiers.OwnManifest));

        return DetectedValue<string>.Defaulted(PackageManagerNames.Pip, "no lockfile or requirements file names a Python package manager");
    }
}
