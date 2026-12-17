using System.Text.Json;
using DeployAI.Core.Detection;
using DeployAI.Infrastructure.Detection.Frameworks;

namespace DeployAI.Infrastructure.Detection.Php;

/// <summary>What the PHP detector concluded about one <c>composer.json</c> unit.</summary>
/// <param name="Role">What it deploys as; <c>null</c> when it does not deploy or could not be read.</param>
/// <param name="Framework">The framework slug (<c>laravel</c>, <c>symfony</c>, <c>php</c>) with what named it.</param>
/// <param name="RuntimeVersion">The PHP constraint <c>require.php</c> declares.</param>
/// <param name="InstallCommand">The dependency install Nixpacks' PHP provider runs.</param>
/// <param name="BuildCommand">The front-end asset build, when a sibling <c>package.json</c> has a <c>build</c> script.</param>
/// <param name="StartCommand">Not applicable: Nixpacks' PHP image starts nginx and php-fpm itself.</param>
/// <param name="Port">The port the image listens on.</param>
/// <param name="HealthPath">Laravel's <c>/up</c>, only when <c>bootstrap/app.php</c> was read and routes it.</param>
/// <param name="ReleaseCommand">
/// <c>php artisan migrate --force</c> for a Laravel app with migrations committed; not applicable for a
/// Laravel app with none; <c>null</c> for Symfony and plain PHP, so a declaration or the pipeline's
/// "nothing declares one" stands.
/// </param>
/// <param name="NotDeployedKind">What the unit is when it serves nothing (<see cref="UnitKind.Library"/>).</param>
/// <param name="NotDeployedReason">Why it does not deploy, in words a user can read.</param>
/// <param name="Unread">
/// Why <c>composer.json</c> could not be used: a read failure (the map's own reason, word for word) or a
/// parse failure (this detector's). Set, the unit is never called a library on what remains.
/// </param>
internal sealed record PhpUnitDetection(
    UnitRole? Role,
    DetectedValue<string> Framework,
    DetectedValue<string> RuntimeVersion,
    DetectedValue<string> InstallCommand,
    DetectedValue<string> BuildCommand,
    DetectedValue<string> StartCommand,
    DetectedValue<int> Port,
    DetectedValue<string> HealthPath,
    DetectedValue<string>? ReleaseCommand,
    UnitKind? NotDeployedKind = null,
    string? NotDeployedReason = null,
    string? Unread = null);

/// <summary>
/// The PHP detector (plan item 2.8; doc 14 Phase 2): Laravel, Symfony and plain PHP servers, and Composer
/// packages that serve nothing. Pure: reads only the snapshot — <c>composer.json</c> (already a manifest the
/// snapshot reads), and from the tree listing <c>artisan</c>, <c>public/index.php</c>, <c>index.php</c> and
/// <c>database/migrations/*.php</c>.
/// </summary>
/// <remarks>
/// <para>
/// Fixture 34 is why this exists. A Laravel app ships a <c>package.json</c> whose only job is building its
/// Vite assets into <c>public/build</c>. With no PHP detector that <c>package.json</c> was the only thing
/// detection could read, so the app deployed as a static Vite website serving <c>dist</c> — a folder
/// Laravel never writes — and the PHP app itself was dropped with no reason anywhere.
/// </para>
/// <para>
/// A PHP server builds on Nixpacks' PHP provider, which serves nginx + php-fpm and runs the asset build
/// when a <c>package.json</c> is present. That behaviour is the provider's, not something DeployAI has
/// watched run on Coolify yet, so the builder and install are <see cref="DetectionStatus.Defaulted"/>,
/// never <see cref="DetectionStatus.Detected"/>.
/// </para>
/// </remarks>
internal static class PhpUnitDetector
{
    /// <summary>The detector name on every <see cref="Evidence"/> this detector writes.</summary>
    public const string Detector = "php-detector";

    /// <summary>The port Nixpacks' PHP image listens on when <c>PORT</c> is unset.</summary>
    internal const int DefaultPort = 80;

    /// <summary>Nixpacks' PHP provider's own install.</summary>
    internal const string Install = "composer install --no-dev --optimize-autoloader";

    internal const string MigrateCommand = "php artisan migrate --force";

    internal const string LibraryReason = "a PHP library or tool: nothing serves HTTP here";

    private static readonly string[] LaravelPackages = ["laravel/framework", "laravel/lumen-framework"];

    /// <summary>
    /// Detects <paramref name="unit"/>. <paramref name="assetWorkspace"/> is the Node workspace of a
    /// <c>package.json</c> in the same directory, when there is one: its package manager runs the asset build.
    /// </summary>
    public static PhpUnitDetection Detect(Unit unit, RepositorySnapshot snapshot, WorkspaceRoot? assetWorkspace)
    {
        ArgumentNullException.ThrowIfNull(unit);
        ArgumentNullException.ThrowIfNull(snapshot);

        var root = unit.AppRoot;
        var manifest = unit.ManifestPath;
        if (!snapshot.TryReadText(manifest, out var text))
            return Undecided(SnapshotManifests.UnreadReason(snapshot, manifest));
        if (SnapshotManifests.ParseJsonObject(text) is not { } composer)
            return Undecided($"'{manifest}' could not be parsed as JSON, so whether it is a PHP app is unknown.");

        var require = composer.TryGetProperty("require", out var r) && r.ValueKind == JsonValueKind.Object ? r : (JsonElement?)null;
        var runtime = Runtime(manifest, require);

        if (LaravelPackages.FirstOrDefault(p => Requires(require, p)) is { } laravelPackage
            && At(root, "artisan") is { } artisan && SnapshotManifests.FileExists(snapshot, artisan))
        {
            var framework = DetectedValue<string>.Detected("laravel", 0.9,
                new Evidence(manifest, $"require lists {laravelPackage}", Detector, EvidenceTiers.OwnManifest),
                new Evidence(artisan, "artisan is Laravel's console entry point", Detector, EvidenceTiers.ConfigFileOnly));
            return Server(framework, runtime, snapshot, root, assetWorkspace) with
            {
                HealthPath = LaravelHealth(snapshot, root),
                ReleaseCommand = LaravelRelease(snapshot, root),
            };
        }

        // laravel/framework required but artisan unseen: deciding "plain PHP" from index.php would drop the
        // migrate release a Laravel app needs.
        if (LaravelPackages.Any(p => Requires(require, p)) && SnapshotManifests.CouldNotLook(snapshot, At(root, "artisan")!))
        {
            return Undecided(
                $"DeployAt could not see whether the PHP app at {Label(root)} is a Laravel app ({At(root, "artisan")}): "
                + "the repository listing was cut short there, so it is neither deployed nor called a library") with
            {
                RuntimeVersion = runtime,
            };
        }

        if (Requires(require, "symfony/framework-bundle"))
        {
            var framework = DetectedValue<string>.Detected("symfony", 0.9,
                new Evidence(manifest, "require lists symfony/framework-bundle", Detector, EvidenceTiers.OwnManifest));
            return Server(framework, runtime, snapshot, root, assetWorkspace);
        }

        foreach (var entry in new[] { "public/index.php", "index.php" })
        {
            if (At(root, entry) is { } index && SnapshotManifests.FileExists(snapshot, index))
            {
                var framework = DetectedValue<string>.Detected("php", 0.6,
                    new Evidence(index, $"{index} beside {manifest} is a PHP front controller", Detector, EvidenceTiers.ConfigFileOnly));
                return Server(framework, runtime, snapshot, root, assetWorkspace);
            }
        }

        // "Could not look" is never "a library": the listing that would show artisan or a front controller
        // was cut short. Called a library, fixture 34 with a truncated listing dropped the Laravel app with a
        // confident reason and deployed its Vite package.json as the static site this detector exists to stop.
        var unseen = new[] { "artisan", "public/index.php", "index.php" }
            .Select(e => At(root, e)!)
            .Where(p => SnapshotManifests.CouldNotLook(snapshot, p))
            .ToList();
        if (unseen.Count > 0)
        {
            return Undecided(
                $"DeployAt could not see whether the PHP app at {Label(root)} serves HTTP ({string.Join(", ", unseen)}): "
                + "the repository listing was cut short there, so it is neither deployed nor called a library") with
            {
                RuntimeVersion = runtime,
            };
        }

        return Undecided(null) with
        {
            RuntimeVersion = runtime,
            NotDeployedKind = UnitKind.Library,
            NotDeployedReason = LibraryReason,
        };
    }

    /// <summary>
    /// Whether <paramref name="packageJsonPath"/> only builds a Laravel app's front-end assets: it depends
    /// on <c>laravel-vite-plugin</c>, or every script it has runs Vite. Unread or unparsed is not.
    /// </summary>
    public static bool IsLaravelAssetBuild(RepositorySnapshot snapshot, string packageJsonPath)
    {
        if (!snapshot.TryReadText(packageJsonPath, out var text) || SnapshotManifests.ParseJsonObject(text) is not { } package)
            return false;

        foreach (var section in new[] { "dependencies", "devDependencies" })
        {
            if (package.TryGetProperty(section, out var deps) && deps.ValueKind == JsonValueKind.Object
                && deps.TryGetProperty("laravel-vite-plugin", out _))
                return true;
        }

        var scripts = Scripts(package);
        return scripts.Count > 0 && scripts.All(s => s.Command.Trim() is var c && (c == "vite" || c.StartsWith("vite ", StringComparison.Ordinal)));
    }

    private static PhpUnitDetection Server(
        DetectedValue<string> framework, DetectedValue<string> runtime, RepositorySnapshot snapshot, string root, WorkspaceRoot? assetWorkspace) =>
        new(UnitRole.Server,
            framework,
            runtime,
            DetectedValue<string>.Defaulted(Install, "Nixpacks' PHP provider installs Composer dependencies with this itself"),
            AssetBuild(snapshot, root, assetWorkspace),
            DetectedValue<string>.NotApplicable("Nixpacks' PHP image starts nginx and php-fpm"),
            DetectedValue<int>.Defaulted(DefaultPort,
                "Nixpacks' PHP image listens on $PORT, 80 when it is unset; DeployAI sets PORT to the routed port"),
            DetectedValue<string>.NotApplicable("DeployAt knows no health endpoint for this PHP app"),
            null);

    /// <summary>The sibling <c>package.json</c>'s <c>build</c> script, run by that workspace's manager.</summary>
    private static DetectedValue<string> AssetBuild(RepositorySnapshot snapshot, string root, WorkspaceRoot? assetWorkspace)
    {
        var path = At(root, "package.json")!;
        if (snapshot.TryReadText(path, out var text)
            && SnapshotManifests.ParseJsonObject(text) is { } package
            && Scripts(package).FirstOrDefault(s => s.Name == "build") is { Name: not null } build)
        {
            var runner = assetWorkspace is null ? "npm" : NodeFrameworkDetector.RunnerFor(assetWorkspace);
            return DetectedValue<string>.Detected($"{runner} run build", 0.9,
                new Evidence(path, $"scripts.build is '{build.Command}', the PHP app's front-end asset build", Detector, EvidenceTiers.OwnManifest));
        }

        return DetectedValue<string>.NotApplicable("no package.json build script beside composer.json; a PHP app has no build step of its own");
    }

    /// <summary>
    /// Laravel 11's <c>/up</c>, only when <c>bootstrap/app.php</c> is in the snapshot's reads and routes it.
    /// The snapshot does not read that file today, so this stays not applicable rather than guessing.
    /// </summary>
    private static DetectedValue<string> LaravelHealth(RepositorySnapshot snapshot, string root)
    {
        var path = At(root, "bootstrap/app.php")!;
        if (snapshot.TryReadText(path, out var text)
            && (text.Contains("health: '/up'", StringComparison.Ordinal) || text.Contains("health: \"/up\"", StringComparison.Ordinal)))
            return DetectedValue<string>.Detected("/up", 0.9,
                new Evidence(path, "withRouting(health: '/up') routes Laravel's health check", Detector, EvidenceTiers.ExplicitConfig));
        return DetectedValue<string>.NotApplicable("Laravel 11 serves /up only when health routing is configured");
    }

    /// <summary>
    /// <c>php artisan migrate --force</c> when <c>database/migrations</c> holds a migration: without
    /// <c>--force</c> artisan refuses to migrate in production and waits for a confirmation nobody gives.
    /// </summary>
    private static DetectedValue<string> LaravelRelease(RepositorySnapshot snapshot, string root)
    {
        var directory = At(root, "database/migrations")!;
        var migration = SnapshotManifests.KnownFiles(snapshot)
            .FirstOrDefault(f => RepositoryPath.Parent(f) == directory && f.EndsWith(".php", StringComparison.OrdinalIgnoreCase));
        // A listing cut short under database/ cannot vouch for an empty migrations folder; "nothing to migrate"
        // there would start an app with migrations against an unmigrated schema.
        if (migration is null && SnapshotManifests.CouldNotLook(snapshot, RepositoryPath.Combine(directory, "_.php")!))
            return DetectedValue<string>.Inconclusive(
                $"the repository listing was cut short before {directory}, so whether it holds migrations to run is unknown");
        if (migration is null)
            return DetectedValue<string>.NotApplicable("no migrations under database/migrations, so there is nothing to migrate");
        return DetectedValue<string>.Detected(MigrateCommand, 0.9,
            new Evidence(migration, $"{directory} holds Laravel migrations", Detector, EvidenceTiers.ConfigFileOnly));
    }

    private static DetectedValue<string> Runtime(string manifest, JsonElement? require) =>
        require is { } req && SnapshotManifests.StringProperty(req, "php") is { Length: > 0 } constraint
            ? DetectedValue<string>.Detected(constraint, 0.8,
                new Evidence(manifest, $"require.php is {constraint}", Detector, EvidenceTiers.OwnManifest))
            : DetectedValue<string>.NotApplicable("nothing pins a PHP version (require.php), so the builder chooses one");

    private static bool Requires(JsonElement? require, string package) =>
        require is { } req && req.TryGetProperty(package, out _);

    private static List<(string Name, string Command)> Scripts(JsonElement package) =>
        package.TryGetProperty("scripts", out var scripts) && scripts.ValueKind == JsonValueKind.Object
            ? scripts.EnumerateObject()
                .Where(s => s.Value.ValueKind == JsonValueKind.String)
                .Select(s => (s.Name, s.Value.GetString() ?? ""))
                .ToList()
            : [];

    private static string? At(string root, string relative) => RepositoryPath.Combine(root, relative);

    private static string Label(string root) => string.IsNullOrEmpty(root) ? "the repository root" : $"'{root}'";

    /// <summary>
    /// Whether the directory <paramref name="root"/> carries Laravel's own markers beside a package.json:
    /// an <c>artisan</c> file, or a package.json that is a Laravel asset build. Used when composer.json
    /// itself could not be read or settled, so the PHP side is undecided.
    /// </summary>
    public static bool LooksLikeLaravel(RepositorySnapshot snapshot, string root, string packageJsonPath) =>
        SnapshotManifests.FileExists(snapshot, At(root, "artisan")!) || IsLaravelAssetBuild(snapshot, packageJsonPath);

    private static PhpUnitDetection Undecided(string? unread) =>
        new(null,
            DetectedValue<string>.NotApplicable("no PHP framework or front controller DeployAI recognises"),
            DetectedValue<string>.NotApplicable("nothing to run"),
            DetectedValue<string>.NotApplicable("nothing to install"),
            DetectedValue<string>.NotApplicable("nothing to build"),
            DetectedValue<string>.NotApplicable("nothing to start"),
            DetectedValue<int>.NotApplicable("nothing listens"),
            DetectedValue<string>.NotApplicable("nothing serves HTTP"),
            null,
            Unread: unread);
}
