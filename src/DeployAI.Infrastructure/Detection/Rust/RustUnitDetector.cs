using DeployAI.Core.Detection;

namespace DeployAI.Infrastructure.Detection.Rust;

/// <summary>What the Rust detector concluded about one crate.</summary>
/// <param name="Role">What it deploys as; <c>null</c> when it does not deploy.</param>
/// <param name="Framework">The web framework dependency that makes it a server.</param>
/// <param name="RuntimeVersion">The Rust version the repository pins.</param>
/// <param name="BuildCommand">The <c>cargo build</c> of the server binary.</param>
/// <param name="StartCommand">The binary it runs.</param>
/// <param name="Port">The port it listens on.</param>
/// <param name="Question">A role question when several binaries and none is plainly the server.</param>
/// <param name="NotDeployedKind">What the crate is when it does not deploy.</param>
/// <param name="NotDeployedReason">Why it does not deploy, in words a user can read.</param>
/// <param name="Unread">Why the manifest could not be used, when it could not.</param>
internal sealed record RustUnitDetection(
    UnitRole? Role,
    DetectedValue<string> Framework,
    DetectedValue<string> RuntimeVersion,
    DetectedValue<string> BuildCommand,
    DetectedValue<string> StartCommand,
    DetectedValue<int> Port,
    double Confidence,
    Ambiguity? Question = null,
    UnitKind? NotDeployedKind = null,
    string? NotDeployedReason = null,
    string? Unread = null);

/// <summary>
/// The Rust detector (plan item 1.40; research §4, the Rust row). A crate's binaries are its
/// <c>[[bin]]</c> targets plus what Cargo discovers (<c>src/main.rs</c> named after the package, each
/// <c>src/bin/*.rs</c>) unless <c>autobins = false</c>; a crate with none is a library, and a crate whose
/// listing was cut short before it could show one is undecided, not a library. A binary is a server only when the crate depends
/// on a web framework (actix-web, axum, rocket, warp, poem, hyper). Pure: reads only the snapshot.
/// </summary>
/// <remarks>
/// Fixture 13 is the reason any other binary does not deploy: a root <c>Cargo.toml</c> for a helper CLI
/// beside a Next app is tooling. Nixpacks and Railpack check Rust before Node and build the repository as
/// the CLI; deploying it as a server here would have been the same mistake in a second place.
/// </remarks>
internal static class RustUnitDetector
{
    /// <summary>The detector name on every <see cref="Evidence"/> this writes.</summary>
    public const string DetectorName = "rust";

    /// <summary>The port DeployAI hands a Rust server through <c>$PORT</c>.</summary>
    internal const int DefaultPort = 8080;

    /// <summary>The web framework crates that make a binary a server, in the order they are named.</summary>
    internal static readonly string[] WebFrameworks = ["actix-web", "axum", "rocket", "warp", "poem", "hyper"];

    private static readonly string[] ServerNames = ["api", "server", "web", "http"];

    /// <summary>Detects <paramref name="unit"/>.</summary>
    public static RustUnitDetection Detect(Unit unit, RepositorySnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(unit);
        ArgumentNullException.ThrowIfNull(snapshot);

        var manifest = unit.ManifestPath;
        if (!snapshot.TryReadText(manifest, out var text))
            return Undecided(SnapshotManifests.UnreadReason(snapshot, manifest));
        if (TomlLite.Parse(text) is not { } document)
            return Undecided($"'{manifest}' could not be parsed as TOML, so nothing in it was used and DeployAt cannot tell what the Rust crate there is.");

        var runtime = Runtime(snapshot, unit, document);
        var package = document.Table("package")?.String("name");
        var binaries = Binaries(unit, snapshot, document, package);
        if (binaries.Count == 0 && CouldNotLookForBinaries(unit, snapshot, document))
        {
            // "Could not look" is never "a library": the listing that would show src/main.rs or src/bin/
            // was cut short, and an axum crate whose main.rs fell outside it is still a server.
            return Undecided(
                $"DeployAt could not see whether the Rust crate{(package is null ? "" : $" '{package}'")} at {Label(unit.AppRoot)} has a binary "
                + "(src/main.rs or src/bin/): the repository listing was cut short there, so it is neither deployed nor called a library") with
            {
                RuntimeVersion = runtime,
            };
        }

        if (binaries.Count == 0)
        {
            var what = document.Table("lib") is not null ? "has only a [lib] target" : "has no binary target ([[bin]], src/main.rs or src/bin/)";
            return Undecided(null) with
            {
                RuntimeVersion = runtime,
                NotDeployedKind = UnitKind.Library,
                NotDeployedReason = $"a library: the Rust crate{(package is null ? "" : $" '{package}'")} {what}, so there is no program to run",
            };
        }

        var web = WebFrameworks.FirstOrDefault(f => DependsOn(document, f));
        if (web is null)
        {
            return Undecided(null) with
            {
                RuntimeVersion = runtime,
                NotDeployedKind = UnitKind.Tooling,
                NotDeployedReason = $"a CLI or job: the Rust binary {string.Join(", ", binaries.Select(b => $"'{b}'"))} depends on no web framework "
                                    + $"({string.Join(", ", WebFrameworks)}), so it serves nothing and is not deployed",
            };
        }

        var frameworkEvidence = new Evidence(manifest, $"{manifest} depends on {web}", DetectorName, EvidenceTiers.OwnManifest);
        var framework = DetectedValue<string>.Detected(web, 0.9, frameworkEvidence);
        var port = DetectedValue<int>.Defaulted(DefaultPort, "DeployAI sets PORT; the server binds it");

        var chosen = binaries.Count == 1
            ? binaries[0]
            : binaries.Where(b => b == package || ServerNames.Contains(b, StringComparer.Ordinal)).ToList() is { Count: 1 } named
                ? named[0]
                : null;
        if (chosen is null)
        {
            var reason = $"the Rust crate at {Label(unit.AppRoot)} builds {binaries.Count} binaries — {string.Join(", ", binaries)} — "
                         + "and none is named after the package or like a server, so which one serves HTTP is unknown";
            return new RustUnitDetection(
                UnitRole.Server, framework, runtime,
                DetectedValue<string>.Inconclusive(reason, frameworkEvidence),
                DetectedValue<string>.Inconclusive(reason, frameworkEvidence),
                port, 0,
                new Ambiguity(SpecOverrideFields.Role, unit.AppRoot,
                    [Core.Deployments.DeploymentPartRoles.Server, nameof(UnitRole.Worker).ToLowerInvariant(), nameof(UnitRole.Job).ToLowerInvariant()],
                    reason));
        }

        var convention = $"nothing in the repository says how '{chosen}' builds or starts; this is Cargo's release build";
        return new RustUnitDetection(
            UnitRole.Server,
            framework,
            runtime,
            DetectedValue<string>.Defaulted($"cargo build --release --bin {chosen}", convention, frameworkEvidence),
            DetectedValue<string>.Defaulted($"./target/release/{chosen}", convention, frameworkEvidence),
            port,
            0.9);
    }

    private static RustUnitDetection Undecided(string? unread) =>
        new(null,
            DetectedValue<string>.NotApplicable("no Rust web framework DeployAI recognises"),
            DetectedValue<string>.NotApplicable("nothing pins a Rust version"),
            DetectedValue<string>.NotApplicable("nothing to build"),
            DetectedValue<string>.NotApplicable("nothing to start"),
            DetectedValue<int>.NotApplicable("nothing listens"),
            0,
            Unread: unread);

    /// <summary>
    /// The crate's binary names: every <c>[[bin]]</c>, plus what Cargo discovers on its own unless
    /// <c>autobins = false</c> — <c>src/main.rs</c> named after the package, and each <c>src/bin/*</c>.
    /// </summary>
    /// <remarks>
    /// A declared <c>[[bin]]</c> does not switch discovery off. Treating it as if it did built
    /// <c>--bin admin</c> for a crate whose server is <c>src/main.rs</c>, and never considered the real one.
    /// </remarks>
    private static List<string> Binaries(Unit unit, RepositorySnapshot snapshot, TomlTable document, string? package)
    {
        var declaredTables = document.TableArray("bin") ?? [];
        var names = new List<string>();
        foreach (var name in declaredTables.Select(b => b.String("name") ?? package))
        {
            if (!string.IsNullOrWhiteSpace(name) && !names.Contains(name, StringComparer.Ordinal))
                names.Add(name);
        }

        if (AutoBinsOff(document))
            return names;

        var declaredPaths = declaredTables
            .Select(b => b.String("path") is { } path ? RepositoryPath.Combine(unit.AppRoot, path) : null)
            .Where(p => p is not null)
            .ToHashSet(StringComparer.Ordinal);

        var mainRs = RepositoryPath.Combine(unit.AppRoot, "src/main.rs")!;
        if (!declaredPaths.Contains(mainRs) && SnapshotManifests.FileExists(snapshot, mainRs))
        {
            var name = package ?? (unit.AppRoot.Length == 0 ? "app" : RepositoryPath.FileName(unit.AppRoot));
            if (!names.Contains(name, StringComparer.Ordinal))
                names.Add(name);
        }

        var binDir = RepositoryPath.Combine(unit.AppRoot, "src/bin")!;
        var discovered = SnapshotManifests.KnownFiles(snapshot)
            .Where(f => RepositoryPath.IsUnder(f, binDir) && !declaredPaths.Contains(f))
            .Select(f => RepositoryPath.RelativeTo(f, binDir)!)
            .Select(r => r.EndsWith(".rs", StringComparison.Ordinal) && !r.Contains('/') ? r[..^3]
                : r.EndsWith("/main.rs", StringComparison.Ordinal) && r.Count(c => c == '/') == 1 ? r[..r.IndexOf('/')]
                : null)
            .Where(n => n is not null)
            .Select(n => n!)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(n => n, StringComparer.Ordinal);
        foreach (var name in discovered)
        {
            if (!names.Contains(name, StringComparer.Ordinal))
                names.Add(name);
        }

        return names;
    }

    private static bool AutoBinsOff(TomlTable document) => document.Table("package")?.Bool("autobins") == false;

    /// <summary>
    /// Whether the listing cannot vouch for the crate having no binary Cargo would discover: a truncated
    /// listing that does not show <c>src/main.rs</c> or <c>src/bin/</c> may simply not have reached them.
    /// </summary>
    private static bool CouldNotLookForBinaries(Unit unit, RepositorySnapshot snapshot, TomlTable document)
    {
        if (AutoBinsOff(document))
            return false;
        return SnapshotManifests.CouldNotLook(snapshot, RepositoryPath.Combine(unit.AppRoot, "src/main.rs")!)
               || snapshot.Lookup(RepositoryPath.Combine(unit.AppRoot, "src/bin")!) == PathState.Unreadable;
    }

    /// <summary>
    /// Whether the crate depends on <paramref name="crate"/>, in <c>[dependencies]</c> or any
    /// <c>[target.'cfg(..)'.dependencies]</c> — a server whose framework is declared per platform is
    /// still a server.
    /// </summary>
    private static bool DependsOn(TomlTable document, string crate)
    {
        if (document.Table("dependencies")?.Has(crate) == true)
            return true;
        if (document.Table("target") is not { } targets)
            return false;
        return targets.Keys.Any(k => targets.Get(k) is TomlTable target && target.Table("dependencies")?.Has(crate) == true);
    }

    /// <summary><c>rust-version</c>, else a <c>rust-toolchain(.toml)</c> beside the crate.</summary>
    private static DetectedValue<string> Runtime(RepositorySnapshot snapshot, Unit unit, TomlTable document)
    {
        if (document.Table("package")?.String("rust-version") is { Length: > 0 } version)
            return DetectedValue<string>.Detected(version, 0.8,
                new Evidence(unit.ManifestPath, $"rust-version is {version}", DetectorName, EvidenceTiers.OwnManifest));

        var directories = new List<string> { unit.AppRoot };
        if (unit.WorkspaceRootPath is { } workspace && workspace != unit.AppRoot)
            directories.Add(workspace);
        foreach (var directory in directories)
        {
            var toml = RepositoryPath.Combine(directory, "rust-toolchain.toml")!;
            if (snapshot.TryReadText(toml, out var tomlText)
                && TomlLite.Parse(tomlText)?.Table("toolchain")?.String("channel") is { Length: > 0 } channel)
                return DetectedValue<string>.Detected(channel, 0.9,
                    new Evidence(toml, $"{toml} pins the {channel} toolchain", DetectorName, EvidenceTiers.ExplicitConfig));

            var plain = RepositoryPath.Combine(directory, "rust-toolchain")!;
            if (snapshot.TryReadText(plain, out var plainText) && plainText.Trim() is { Length: > 0 } pinned && !pinned.Contains('['))
                return DetectedValue<string>.Detected(pinned, 0.9,
                    new Evidence(plain, $"{plain} pins the {pinned} toolchain", DetectorName, EvidenceTiers.ExplicitConfig));
        }

        return DetectedValue<string>.NotApplicable(
            "nothing pins a Rust version (rust-version or rust-toolchain), so the builder chooses one");
    }

    private static string Label(string directory) => directory.Length == 0 ? "the repository root" : $"'{directory}'";
}
