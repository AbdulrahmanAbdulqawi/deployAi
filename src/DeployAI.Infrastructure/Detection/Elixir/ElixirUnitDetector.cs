using System.Text.RegularExpressions;
using DeployAI.Core.Detection;

namespace DeployAI.Infrastructure.Detection.Elixir;

/// <summary>What the Elixir detector concluded about one <c>mix.exs</c> unit.</summary>
/// <param name="Role">What it deploys as; <c>null</c> when it does not deploy or could not be decided.</param>
/// <param name="Framework">The framework slug (<c>phoenix</c>, <c>plug</c>, <c>elixir</c>) with what named it.</param>
/// <param name="RuntimeVersion">
/// The Elixir version the <c>elixir:</c> requirement in <c>project/0</c> names. Always Defaulted: it is a
/// constraint (<c>~&gt; 1.15</c>), not a pin, so it never settles which Elixir the builder installs.
/// </param>
/// <param name="InstallCommand">The dependency fetch Nixpacks' Elixir provider runs.</param>
/// <param name="BuildCommand"><c>mix assets.deploy</c> when <c>mix.exs</c> aliases it; otherwise not applicable.</param>
/// <param name="StartCommand">The command that runs the app.</param>
/// <param name="Port">The port the server listens on when <c>PORT</c> is unset.</param>
/// <param name="HealthPath">Not applicable: no Elixir app declares a health route DeployAt reads.</param>
/// <param name="ReleaseCommand">
/// <c>mix ecto.migrate</c> for an app depending on <c>ecto_sql</c> with migrations committed; not
/// applicable with none; inconclusive when the listing could not see <c>priv/repo/migrations</c>; <c>null</c>
/// without <c>ecto_sql</c>, so a Procfile <c>release:</c> or the user's override still stands.
/// </param>
/// <param name="NotDeployedKind">What the unit is when it serves nothing.</param>
/// <param name="NotDeployedReason">Why it does not deploy, in words a user can read.</param>
/// <param name="Unread">
/// Why the unit is undecided: <c>mix.exs</c> could not be read (the map's own reason, word for word), or it
/// is one app of an umbrella project. Set, the unit is never called a library.
/// </param>
internal sealed record ElixirUnitDetection(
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
/// The Elixir detector (plan item 2.20; doc 14 Phase 2): Phoenix and Plug servers, OTP workers, Hex
/// packages, and umbrella projects. Pure: reads only the snapshot — <c>mix.exs</c>'s text, matched with
/// regular expressions and never evaluated, and from the tree listing <c>priv/repo/migrations/*.exs</c>.
/// </summary>
/// <remarks>
/// <para>
/// Before this <c>mix.exs</c> was never read: a Phoenix repository planned nothing and said nothing about
/// why.
/// </para>
/// <para>
/// An Elixir app builds on Nixpacks' Elixir provider with <c>MIX_ENV=prod</c>. That behaviour is the
/// provider's, not something DeployAI has watched run on Coolify yet, so the builder, install and asset
/// build are <see cref="DetectionStatus.Defaulted"/>. The start command is
/// <see cref="DetectionStatus.Detected"/> so plan items 2.5/2.19's wrapper can run <c>mix ecto.migrate</c>
/// in the new container before it: Coolify's pre-deployment command runs in the old one.
/// </para>
/// <para>
/// <c>mix.exs</c> is Elixir code. It is matched, never run, so a dependency computed at runtime is not
/// seen; every pattern below is the shape <c>mix phx.new</c> and <c>mix new</c> write.
/// </para>
/// </remarks>
internal static class ElixirUnitDetector
{
    /// <summary>The detector name on every <see cref="Evidence"/> this detector writes.</summary>
    public const string Detector = "elixir-detector";

    internal const string Install = "mix deps.get --only prod";

    internal const string AssetsDeploy = "mix assets.deploy";

    /// <summary>
    /// Phoenix's endpoint server. The port comes from the generated <c>config/runtime.exs</c>
    /// (<c>String.to_integer(System.get_env("PORT") || "4000")</c>), and plan item 2.6 sets <c>PORT</c> to
    /// the routed port.
    /// </summary>
    internal const string PhoenixStart = "mix phx.server";

    /// <summary>Starts the application's supervision tree and keeps the VM running.</summary>
    internal const string MixRunStart = "mix run --no-halt";

    internal const string MigrateCommand = "mix ecto.migrate";

    internal const int PhoenixPort = 4000;

    internal const string UmbrellaReason = "DeployAt does not build umbrella apps yet";

    internal const string LibraryReason = "a Hex package (mix.exs declares package:): nothing here runs as an app";

    private const string MigrationsDirectory = "priv/repo/migrations";

    private static readonly string[] PlugServers = ["plug_cowboy", "bandit"];

    // project/0's keyword list. Matched anywhere outside a comment: no other part of a generated mix.exs
    // carries these keys.
    private static readonly Regex AppsPath = new(@"\bapps_path\s*:", RegexOptions.CultureInvariant);

    private static readonly Regex Package = new(@"(?<![\w.])package\s*:", RegexOptions.CultureInvariant);

    private static readonly Regex ElixirRequirement = new(
        @"(?<![\w.])elixir\s*:\s*""([^""]+)""", RegexOptions.CultureInvariant);

    private static readonly Regex VersionNumber = new(@"\d+(?:\.\d+){1,2}", RegexOptions.CultureInvariant);

    // An umbrella child: a sibling dependency, or the build path every generated child points at the umbrella's.
    private static readonly Regex UmbrellaChild = new(
        @"in_umbrella\s*:\s*true|\bbuild_path\s*:\s*""\.\./\.\./_build""", RegexOptions.CultureInvariant);

    private static readonly Regex AssetsDeployAlias = new(
        @"[""']assets\.deploy[""']\s*:", RegexOptions.CultureInvariant);

    /// <summary>Detects <paramref name="unit"/>, a directory holding a <c>mix.exs</c>.</summary>
    public static ElixirUnitDetection Detect(Unit unit, RepositorySnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(unit);
        ArgumentNullException.ThrowIfNull(snapshot);

        var root = unit.AppRoot;
        var manifest = unit.ManifestPath;

        // deps/ beside a mix.exs is Mix's dependency checkout. Committed, every dependency's own mix.exs is a
        // unit, and most declare no package: -- each would read as an OTP worker of its own.
        if (VendoredDependency(snapshot, root) is { } project)
            return Undecided(null) with
            {
                NotDeployedKind = UnitKind.Tooling,
                NotDeployedReason = $"a Mix dependency checked out under {project}'s deps/: someone else's code, not an app",
            };

        if (!snapshot.TryReadText(manifest, out var raw))
            return Undecided(SnapshotManifests.UnreadReason(snapshot, manifest));

        var text = string.Join('\n', raw.Split('\n').Select(StripComment));
        var runtime = Runtime(manifest, text);

        if (AppsPath.IsMatch(text))
            return Undecided(null) with
            {
                RuntimeVersion = runtime,
                NotDeployedKind = UnitKind.Tooling,
                NotDeployedReason = $"an umbrella project; {UmbrellaReason}",
            };

        // A child is built against the umbrella's shared deps and _build; from its own directory it does not
        // compile. Undecided, not "a library": it is very likely the app the user means to deploy.
        if (UmbrellaChild.IsMatch(text))
            return Undecided(
                $"the Elixir app at {Label(root)} is part of an umbrella project; {UmbrellaReason}, so it is not deployed") with
            {
                RuntimeVersion = runtime,
            };

        // A Hex package is published, not run -- even one depending on Phoenix (a LiveView component
        // library, a dashboard): no app's mix.exs declares package:, and deploying a library as a server
        // would boot a VM with no endpoint.
        if (Package.IsMatch(text))
            return Undecided(null) with
            {
                RuntimeVersion = runtime,
                NotDeployedKind = UnitKind.Library,
                NotDeployedReason = LibraryReason,
            };

        if (HasDep(text, "phoenix"))
        {
            var framework = DetectedValue<string>.Detected("phoenix", 0.9,
                new Evidence(manifest, "mix.exs depends on {:phoenix, ...}", Detector, EvidenceTiers.OwnManifest));
            return new ElixirUnitDetection(
                UnitRole.Server,
                framework,
                runtime,
                InstallDefault(),
                Assets(manifest, text),
                DetectedValue<string>.Detected(PhoenixStart, framework.Confidence, framework.Evidence?.ToArray() ?? []),
                DetectedValue<int>.Defaulted(PhoenixPort,
                    "Phoenix's generated config/runtime.exs listens on $PORT, 4000 when it is unset; DeployAI sets PORT to the routed port"),
                DetectedValue<string>.NotApplicable("Phoenix declares no health route DeployAt reads"),
                Release(snapshot, root, text));
        }

        if (PlugServers.FirstOrDefault(s => HasDep(text, s)) is { } plugServer)
        {
            var framework = DetectedValue<string>.Detected("plug", 0.7,
                new Evidence(manifest, $"mix.exs depends on {{:{plugServer}, ...}} and not Phoenix", Detector, EvidenceTiers.OwnManifest));
            return new ElixirUnitDetection(
                UnitRole.Server,
                framework,
                runtime,
                InstallDefault(),
                Assets(manifest, text),
                DetectedValue<string>.Detected(MixRunStart, framework.Confidence, framework.Evidence?.ToArray() ?? []),
                DetectedValue<int>.Inconclusive(
                    $"a Plug app picks its port in code DeployAt does not read ({plugServer}'s child spec); set the port it listens on"),
                DetectedValue<string>.NotApplicable("DeployAt knows no health endpoint for this Plug app"),
                Release(snapshot, root, text));
        }

        // No web server and nothing published: an OTP application whose supervision tree is the app, the
        // same reading as a Spring Boot app with no web starter (plan item 2.13).
        var worker = DetectedValue<string>.Detected("elixir", 0.6,
            new Evidence(manifest, "mix.exs declares no package: and no Phoenix or Plug server", Detector, EvidenceTiers.OwnManifest));
        return new ElixirUnitDetection(
            UnitRole.Worker,
            worker,
            runtime,
            InstallDefault(),
            Assets(manifest, text),
            DetectedValue<string>.Detected(MixRunStart, worker.Confidence, worker.Evidence?.ToArray() ?? []),
            DetectedValue<int>.NotApplicable("an Elixir app with no Phoenix or Plug server serves no HTTP"),
            DetectedValue<string>.NotApplicable("an Elixir app with no Phoenix or Plug server serves no HTTP"),
            Release(snapshot, root, text));
    }

    /// <summary>Whether the deps list names <paramref name="dep"/> exactly: <c>:phoenix_html</c> is not <c>:phoenix</c>.</summary>
    private static bool HasDep(string text, string dep) =>
        Regex.IsMatch(text, $@"\{{\s*:{Regex.Escape(dep)}\s*[,}}]", RegexOptions.CultureInvariant);

    private static DetectedValue<string> InstallDefault() =>
        DetectedValue<string>.Defaulted(Install, "Nixpacks' Elixir provider fetches the production dependencies with this itself");

    /// <summary><c>mix assets.deploy</c> when <c>mix.exs</c> defines that alias, as <c>mix phx.new</c> does.</summary>
    private static DetectedValue<string> Assets(string manifest, string text) =>
        AssetsDeployAlias.IsMatch(text)
            ? DetectedValue<string>.Defaulted(AssetsDeploy,
                "mix.exs aliases assets.deploy, which builds and digests the app's static assets",
                new Evidence(manifest, "mix.exs aliases \"assets.deploy\"", Detector, EvidenceTiers.OwnManifest))
            : DetectedValue<string>.NotApplicable("mix.exs defines no assets.deploy alias, so there are no assets to build");

    /// <summary>
    /// <c>mix ecto.migrate</c> when <c>ecto_sql</c> is a dependency and <c>priv/repo/migrations</c> holds a
    /// migration. A listing cut short under <c>priv/</c> cannot vouch for an empty folder: "no migrations"
    /// there would start an app with migrations against an unmigrated schema.
    /// </summary>
    private static DetectedValue<string>? Release(RepositorySnapshot snapshot, string root, string text)
    {
        if (!HasDep(text, "ecto_sql"))
            return null;

        var directory = At(root, MigrationsDirectory);
        var migration = SnapshotManifests.KnownFiles(snapshot)
            .FirstOrDefault(f => RepositoryPath.Parent(f) == directory && f.EndsWith(".exs", StringComparison.OrdinalIgnoreCase));
        if (migration is null && SnapshotManifests.CouldNotLook(snapshot, RepositoryPath.Combine(directory, "_.exs")!))
            return DetectedValue<string>.Inconclusive(
                $"the repository listing was cut short before {directory}, so whether it holds migrations to run is unknown");
        if (migration is null)
            return DetectedValue<string>.NotApplicable($"no migrations committed under {directory}, so there is nothing to migrate");
        return DetectedValue<string>.Detected(MigrateCommand, 0.9,
            new Evidence(migration, $"{directory} holds Ecto migrations and mix.exs depends on ecto_sql", Detector, EvidenceTiers.ConfigFileOnly));
    }

    /// <summary>
    /// The <c>elixir:</c> requirement. Defaulted, never Detected: <c>~&gt; 1.15</c> accepts every 1.x from
    /// 1.15, so it says which Elixir the app needs at least, not which one it runs on.
    /// </summary>
    private static DetectedValue<string> Runtime(string manifest, string text)
    {
        if (ElixirRequirement.Match(text) is { Success: true } requirement
            && VersionNumber.Match(requirement.Groups[1].Value) is { Success: true } version)
        {
            var fact = $"mix.exs requires {requirement.Groups[1].Value.Trim()}";
            return DetectedValue<string>.Defaulted(version.Value, fact,
                new Evidence(manifest, fact, Detector, EvidenceTiers.OwnManifest));
        }

        return DetectedValue<string>.NotApplicable("mix.exs requires no Elixir version, so the builder chooses one");
    }

    /// <summary>The Mix project whose <c>deps/</c> holds <paramref name="root"/>, labelled; <c>null</c> otherwise.</summary>
    private static string? VendoredDependency(RepositorySnapshot snapshot, string root)
    {
        var deps = RepositoryPath.Parent(root);
        if (string.IsNullOrEmpty(root) || deps is null || RepositoryPath.FileName(deps) != "deps")
            return null;
        var project = RepositoryPath.Parent(deps) ?? string.Empty;
        return SnapshotManifests.FileExists(snapshot, At(project, "mix.exs")) ? Label(project) : null;
    }

    private static string StripComment(string line)
    {
        var trimmed = line.TrimEnd('\r');
        return trimmed.TrimStart().StartsWith('#') ? string.Empty : trimmed;
    }

    private static string At(string root, string relative) => RepositoryPath.Combine(root, relative)!;

    private static string Label(string root) => string.IsNullOrEmpty(root) ? "the repository root" : $"'{root}'";

    private static ElixirUnitDetection Undecided(string? unread) =>
        new(null,
            DetectedValue<string>.NotApplicable("no Phoenix, Plug or OTP app DeployAI recognises"),
            DetectedValue<string>.NotApplicable("nothing to run"),
            DetectedValue<string>.NotApplicable("nothing to install"),
            DetectedValue<string>.NotApplicable("nothing to build"),
            DetectedValue<string>.NotApplicable("nothing to start"),
            DetectedValue<int>.NotApplicable("nothing listens"),
            DetectedValue<string>.NotApplicable("nothing serves HTTP"),
            null,
            Unread: unread);
}
