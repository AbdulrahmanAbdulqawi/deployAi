using System.Text.RegularExpressions;
using DeployAI.Core.Detection;

namespace DeployAI.Infrastructure.Detection.Ruby;

/// <summary>What the Ruby detector concluded about one <c>Gemfile</c> unit.</summary>
/// <param name="Role">What it deploys as; <c>null</c> when it does not deploy or could not be decided.</param>
/// <param name="Framework">The framework slug (<c>rails</c>, <c>rack</c>) with what named it.</param>
/// <param name="RuntimeVersion">The Ruby the Gemfile's <c>ruby</c> directive or <c>.ruby-version</c> pins.</param>
/// <param name="InstallCommand">The dependency install Nixpacks' Ruby provider runs.</param>
/// <param name="BuildCommand">Rails' asset precompile, when the app has assets; otherwise not applicable.</param>
/// <param name="StartCommand">The command that serves HTTP on the routed port.</param>
/// <param name="Port">The port the server listens on when <c>PORT</c> is unset.</param>
/// <param name="HealthPath">Not applicable: Rails' <c>/up</c> is routed in <c>config/routes.rb</c>, which is not read.</param>
/// <param name="ReleaseCommand">
/// <c>bundle exec rails db:migrate</c> for a Rails app with migrations committed; not applicable for a
/// Rails app with none; inconclusive when the listing could not see <c>db/migrate</c>; <c>null</c> for a
/// Rack app, so a declaration or the pipeline's "nothing declares one" stands.
/// </param>
/// <param name="NotDeployedKind">What the unit is when it serves nothing.</param>
/// <param name="NotDeployedReason">Why it does not deploy, in words a user can read.</param>
/// <param name="Unread">
/// Why the unit is undecided: the Gemfile could not be read (the map's own reason, word for word), or the
/// listing was cut short where the server's markers would be. Set, the unit is never called a library.
/// </param>
internal sealed record RubyUnitDetection(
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
/// The Ruby detector (plan item 2.11; doc 14 Phase 2): Rails and Rack servers, gems that serve nothing,
/// and Gemfiles that only carry tooling. Pure: reads only the snapshot — the <c>Gemfile</c> and
/// <c>.ruby-version</c> (manifests the snapshot reads), and from the tree listing <c>config/application.rb</c>,
/// <c>bin/rails</c>, <c>config.ru</c>, <c>*.gemspec</c>, <c>app/assets</c>, <c>app/javascript</c> and
/// <c>db/migrate/*.rb</c>.
/// </summary>
/// <remarks>
/// <para>
/// Before this a <c>Gemfile</c> was a unit no detector read: a Rails API beside a website was "a Ruby app
/// DeployAt cannot detect", with a question asking whether to deploy the website alone, and a Rails app on
/// its own deployed nothing.
/// </para>
/// <para>
/// A Ruby server builds on Nixpacks' Ruby provider. That behaviour is the provider's, not something DeployAI
/// has watched run on Coolify yet, so the builder, install and asset build are
/// <see cref="DetectionStatus.Defaulted"/>. The Rails start command is <see cref="DetectionStatus.Detected"/>
/// so plan item 2.5's wrapper can run <c>rails db:migrate</c> in the new container before it: Coolify's
/// pre-deployment command runs in the old one.
/// </para>
/// </remarks>
internal static class RubyUnitDetector
{
    /// <summary>The detector name on every <see cref="Evidence"/> this detector writes.</summary>
    public const string Detector = "ruby-detector";

    internal const string Install = "bundle install";

    internal const string AssetPrecompile = "bundle exec rails assets:precompile";

    /// <summary>
    /// Rails' server bound to every interface. The port comes from Rails' generated <c>config/puma.rb</c>
    /// (<c>port ENV.fetch("PORT", 3000)</c>), and plan item 2.6 sets <c>PORT</c> to the routed port.
    /// </summary>
    internal const string RailsStart = "bundle exec rails server -b 0.0.0.0";

    /// <summary>
    /// rackup on the routed port. Coolify's API refuses a <c>$</c> outside single quotes in a start command
    /// (<c>CoolifyCommandRules</c>), so this is only ever <see cref="DetectionStatus.Defaulted"/>: Nixpacks'
    /// Ruby provider starts a Rack app itself, and a settled command that read <c>$PORT</c> would be a 422
    /// on every deploy.
    /// </summary>
    internal const string RackStart = "bundle exec rackup config.ru -o 0.0.0.0 -p $PORT";

    internal const string MigrateCommand = "bundle exec rails db:migrate";

    internal const int RailsPort = 3000;

    internal const int RackPort = 9292;

    internal const string GemReason = "a Ruby gem: nothing serves HTTP here";

    internal const string ToolingReason =
        "a Ruby project with no Rails app or Rack server (config.ru): nothing here serves HTTP";

    private const string RubyVersionFile = ".ruby-version";

    private static readonly string[] RailsGems = ["rails", "railties"];

    private static readonly string[] RackGems = ["sinatra", "roda", "hanami", "rack"];

    private static readonly string[] RailsMarkers = ["config/application.rb", "bin/rails"];

    private static readonly Regex GemLine = new(
        """^\s*gem\s*\(?\s*["']([^"']+)["']""", RegexOptions.CultureInvariant);

    // ruby "3.3.0" or ruby '3.3.0' — never ruby file: ".ruby-version", which names a file, not a version.
    private static readonly Regex RubyDirective = new(
        """^\s*ruby\s*\(?\s*["']([^"']+)["']""", RegexOptions.CultureInvariant);

    /// <summary>Detects <paramref name="unit"/>, a directory holding a <c>Gemfile</c>.</summary>
    public static RubyUnitDetection Detect(Unit unit, RepositorySnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(unit);
        ArgumentNullException.ThrowIfNull(snapshot);

        var root = unit.AppRoot;
        var manifest = unit.ManifestPath;
        if (!snapshot.TryReadText(manifest, out var text))
            return Undecided(SnapshotManifests.UnreadReason(snapshot, manifest));

        var lines = text.Split('\n').Select(StripComment).ToList();
        var gems = lines
            .Select(l => GemLine.Match(l))
            .Where(m => m.Success)
            .Select(m => m.Groups[1].Value)
            .ToHashSet(StringComparer.Ordinal);
        var runtime = Runtime(snapshot, root, manifest, lines);

        if (RailsGems.FirstOrDefault(gems.Contains) is { } railsGem)
        {
            if (RailsMarkers.Select(m => At(root, m)).FirstOrDefault(p => SnapshotManifests.FileExists(snapshot, p)) is { } marker)
            {
                var framework = DetectedValue<string>.Detected("rails", 0.9,
                    new Evidence(manifest, $"the Gemfile lists {railsGem}", Detector, EvidenceTiers.OwnManifest),
                    new Evidence(marker, $"{marker} is part of a Rails application", Detector, EvidenceTiers.ConfigFileOnly));
                return Rails(framework, runtime, snapshot, root);
            }

            // The rails gem with its markers unseen: calling it a Rack app or tooling would drop the migrate
            // release a Rails app needs.
            if (Unseen(snapshot, root, RailsMarkers) is { Count: > 0 } unseenRails)
                return CouldNotSee(root, unseenRails, runtime, "is a Rails app");
        }

        if (RackGems.FirstOrDefault(gems.Contains) is { } rackGem)
        {
            var configRu = At(root, "config.ru");
            if (SnapshotManifests.FileExists(snapshot, configRu))
            {
                var framework = DetectedValue<string>.Detected("rack", 0.8,
                    new Evidence(manifest, $"the Gemfile lists {rackGem}", Detector, EvidenceTiers.OwnManifest),
                    new Evidence(configRu, $"{configRu} is a Rack application's entry point", Detector, EvidenceTiers.ConfigFileOnly));
                return Rack(framework, runtime);
            }
        }

        // "Could not look" is never "a library": the listing that would show a Rails app or config.ru was cut
        // short, the same rule PHP's detector keeps for a truncated listing (fixture 34).
        if (Unseen(snapshot, root, [.. RailsMarkers, "config.ru"]) is { Count: > 0 } unseen)
            return CouldNotSee(root, unseen, runtime, "serves HTTP");

        var gemspec = SnapshotManifests.KnownFiles(snapshot)
            .FirstOrDefault(f => RepositoryPath.Parent(f) == root && f.EndsWith(".gemspec", StringComparison.OrdinalIgnoreCase));
        return Undecided(null) with
        {
            RuntimeVersion = runtime,
            NotDeployedKind = gemspec is null ? UnitKind.Tooling : UnitKind.Library,
            NotDeployedReason = gemspec is null ? ToolingReason : GemReason,
        };
    }

    private static RubyUnitDetection Rails(DetectedValue<string> framework, DetectedValue<string> runtime, RepositorySnapshot snapshot, string root) =>
        new(UnitRole.Server,
            framework,
            runtime,
            DetectedValue<string>.Defaulted(Install, "Nixpacks' Ruby provider installs the Gemfile's gems with this itself"),
            RailsAssets(snapshot, root),
            DetectedValue<string>.Detected(RailsStart, framework.Confidence, framework.Evidence?.ToArray() ?? []),
            DetectedValue<int>.Defaulted(RailsPort,
                "Rails' generated config/puma.rb listens on $PORT, 3000 when it is unset; DeployAI sets PORT to the routed port"),
            DetectedValue<string>.NotApplicable("Rails serves /up only when config/routes.rb routes it, and DeployAt does not read that file"),
            RailsRelease(snapshot, root));

    private static RubyUnitDetection Rack(DetectedValue<string> framework, DetectedValue<string> runtime) =>
        new(UnitRole.Server,
            framework,
            runtime,
            DetectedValue<string>.Defaulted(Install, "Nixpacks' Ruby provider installs the Gemfile's gems with this itself"),
            DetectedValue<string>.NotApplicable("a Rack app is served from its source; it has no build step"),
            DetectedValue<string>.Defaulted(RackStart,
                "rackup on the routed port; Coolify does not accept $PORT in a start command, so Nixpacks' Ruby provider starts the app itself",
                framework.Evidence?.ToArray() ?? []),
            DetectedValue<int>.Defaulted(RackPort, "rackup listens on 9292 unless it is told a port; DeployAI sets PORT to the routed port"),
            DetectedValue<string>.NotApplicable("DeployAt knows no health endpoint for this Rack app"),
            null);

    /// <summary>Rails' asset precompile, when <c>app/assets</c> or <c>app/javascript</c> holds anything.</summary>
    private static DetectedValue<string> RailsAssets(RepositorySnapshot snapshot, string root)
    {
        foreach (var directory in new[] { "app/assets", "app/javascript" })
        {
            var path = At(root, directory);
            if (snapshot.Tree.KindOf(path) == PathEntryKind.Directory
                || SnapshotManifests.KnownFiles(snapshot).Any(f => f.StartsWith(path + "/", StringComparison.Ordinal)))
                return DetectedValue<string>.Defaulted(AssetPrecompile,
                    $"{path} holds the app's assets, which Rails serves only once they are precompiled",
                    new Evidence(path, $"{path} holds Rails assets", Detector, EvidenceTiers.ConfigFileOnly));
        }

        return DetectedValue<string>.NotApplicable("no app/assets or app/javascript, so there are no assets to precompile");
    }

    /// <summary>
    /// <c>bundle exec rails db:migrate</c> when <c>db/migrate</c> holds a migration. A listing cut short under
    /// <c>db/</c> cannot vouch for an empty folder: "no migrations" there would start an app with migrations
    /// against an unmigrated schema.
    /// </summary>
    private static DetectedValue<string> RailsRelease(RepositorySnapshot snapshot, string root)
    {
        var directory = At(root, "db/migrate");
        var migration = SnapshotManifests.KnownFiles(snapshot)
            .FirstOrDefault(f => RepositoryPath.Parent(f) == directory && f.EndsWith(".rb", StringComparison.OrdinalIgnoreCase));
        if (migration is null && SnapshotManifests.CouldNotLook(snapshot, RepositoryPath.Combine(directory, "_.rb")!))
            return DetectedValue<string>.Inconclusive(
                $"the repository listing was cut short before {directory}, so whether it holds migrations to run is unknown");
        if (migration is null)
            return DetectedValue<string>.NotApplicable($"no migrations committed under {directory}, so there is nothing to migrate");
        return DetectedValue<string>.Detected(MigrateCommand, 0.9,
            new Evidence(migration, $"{directory} holds Rails migrations", Detector, EvidenceTiers.ConfigFileOnly));
    }

    /// <summary>The Gemfile's <c>ruby</c> directive, else <c>.ruby-version</c>.</summary>
    private static DetectedValue<string> Runtime(RepositorySnapshot snapshot, string root, string manifest, IEnumerable<string> lines)
    {
        if (lines.Select(l => RubyDirective.Match(l)).FirstOrDefault(m => m.Success) is { } directive)
        {
            var version = directive.Groups[1].Value;
            return DetectedValue<string>.Detected(version, 0.9,
                new Evidence(manifest, $"the Gemfile's ruby directive pins {version}", Detector, EvidenceTiers.OwnManifest));
        }

        var file = At(root, RubyVersionFile);
        if (snapshot.TryReadText(file, out var text) && text.Trim() is { Length: > 0 } pinned)
        {
            var version = pinned.StartsWith("ruby-", StringComparison.Ordinal) ? pinned["ruby-".Length..] : pinned;
            return DetectedValue<string>.Detected(version, 0.9,
                new Evidence(file, $"{file} pins Ruby {version}", Detector, EvidenceTiers.ExplicitConfig));
        }

        if (SnapshotManifests.FileExists(snapshot, file))
            return DetectedValue<string>.Inconclusive($"{file} pins the Ruby version, but it could not be read");

        return DetectedValue<string>.NotApplicable(
            "nothing pins a Ruby version (a ruby directive in the Gemfile or .ruby-version), so the builder chooses one");
    }

    private static List<string> Unseen(RepositorySnapshot snapshot, string root, IEnumerable<string> markers) =>
        markers.Select(m => At(root, m)).Where(p => SnapshotManifests.CouldNotLook(snapshot, p)).ToList();

    private static RubyUnitDetection CouldNotSee(string root, IReadOnlyList<string> unseen, DetectedValue<string> runtime, string question) =>
        Undecided(
            $"DeployAt could not see whether the Ruby app at {Label(root)} {question} ({string.Join(", ", unseen)}): "
            + "the repository listing was cut short there, so it is neither deployed nor called a library") with
        {
            RuntimeVersion = runtime,
        };

    private static string StripComment(string line)
    {
        var trimmed = line.TrimEnd('\r');
        return trimmed.TrimStart().StartsWith('#') ? string.Empty : trimmed;
    }

    private static string At(string root, string relative) => RepositoryPath.Combine(root, relative)!;

    private static string Label(string root) => string.IsNullOrEmpty(root) ? "the repository root" : $"'{root}'";

    private static RubyUnitDetection Undecided(string? unread) =>
        new(null,
            DetectedValue<string>.NotApplicable("no Rails app or Rack server DeployAI recognises"),
            DetectedValue<string>.NotApplicable("nothing to run"),
            DetectedValue<string>.NotApplicable("nothing to install"),
            DetectedValue<string>.NotApplicable("nothing to build"),
            DetectedValue<string>.NotApplicable("nothing to start"),
            DetectedValue<int>.NotApplicable("nothing listens"),
            DetectedValue<string>.NotApplicable("nothing serves HTTP"),
            null,
            Unread: unread);
}
