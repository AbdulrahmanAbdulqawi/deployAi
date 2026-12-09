using DeployAI.Api.Services.Detection;
using DeployAI.Core.Deployments;
using DeployAI.Core.Deployments.Generation;
using DeployAI.Core.Detection;
using DeployAI.Core.Providers;
using DeployAI.Infrastructure.Detection;
using DeployAI.Providers.Coolify;
using DeployAI.Tests.Detection.Corpus;

namespace DeployAI.Tests.Detection;

/// <summary>
/// Ruby detection (plan item 2.11; doc 14 Phase 2). Until this item a <c>Gemfile</c> was a unit no
/// detector read: a Rails API beside a website was "a Ruby app DeployAt cannot detect", and a Rails app on
/// its own deployed nothing at all.
///
/// A Ruby server builds on Nixpacks' Ruby provider. A Rails app's committed migrations become
/// <c>bundle exec rails db:migrate</c>, which 2.5's wrapper runs before the new container starts; a gem
/// that serves nothing says so, and a listing that could not see <c>config/</c> or <c>config.ru</c> stays
/// "could not look", never "a library".
/// </summary>
public class RubyDetectionTests
{
    private static readonly DetectionPipeline Pipeline = new();

    private const string RailsStart = "bundle exec rails server -b 0.0.0.0";
    private const string RailsMigrate = "bundle exec rails db:migrate";
    private const string RackStart = "bundle exec rackup config.ru -o 0.0.0.0 -p $PORT";

    private static DetectionResult Detect(SnapshotFixture fixture) => Pipeline.Detect(fixture.Build(), []);

    private static void AssertValue<T>(DetectedValue<T> value, T expected, DetectionStatus status)
    {
        Assert.Equal(status, value.Status);
        Assert.Equal(expected, value.Value);
    }

    private static void AssertSettled(DetectionResult result)
    {
        Assert.False(result.IsInconclusive, string.Join(" | ", result.InconclusiveReasons));
        Assert.Empty(result.InconclusiveReasons);
    }

    private static SnapshotFixture Rails(string gemfile = "source 'https://rubygems.org'\nruby \"3.3.0\"\ngem 'rails', '~> 7.1'\ngem \"pg\"\n") =>
        SnapshotFixture.Repo("o/r")
            .File("Gemfile", gemfile)
            .Path("Gemfile.lock")
            .Path("bin/rails")
            .Path("config/application.rb")
            .Path("config.ru");

    // ---- Rails ------------------------------------------------------------------------------------

    [Fact]
    public void Rails_WithMigrations_IsANixpacksServer_StartedByRailsServer_ThatMigratesFirst()
    {
        var result = Detect(Rails().Path("db/migrate/20240101000000_create_users.rb"));

        var app = Assert.Single(result.Deployables);
        Assert.Equal("", app.AppRoot);
        Assert.Equal(UnitRole.Server, app.Role);
        Assert.Equal("Gemfile", app.ManifestPath);
        AssertValue(app.Framework, "rails", DetectionStatus.Detected);
        Assert.Contains(app.Framework.Evidence, e => e.Path == "Gemfile");
        Assert.Contains(app.Framework.Evidence, e => e.Path is "config/application.rb" or "bin/rails");
        AssertValue(app.Build.Builder, Builder.Nixpacks, DetectionStatus.Defaulted);
        AssertValue(app.Build.InstallCommand, "bundle install", DetectionStatus.Defaulted);
        Assert.Equal(DetectionStatus.NotApplicable, app.Build.BuildCommand.Status);
        Assert.Equal(DetectionStatus.NotApplicable, app.Build.OutputDirectory.Status);
        AssertValue(app.Run.StartCommand, RailsStart, DetectionStatus.Detected);
        AssertValue(app.Run.Port, 3000, DetectionStatus.Defaulted);
        Assert.Contains("PORT", app.Run.Port.Reason);
        Assert.Equal(DetectionStatus.NotApplicable, app.Run.HealthPath.Status);
        Assert.Null(app.Run.HealthPath.Value);
        Assert.NotNull(app.Run.ReleaseCommand);
        AssertValue(app.Run.ReleaseCommand!, RailsMigrate, DetectionStatus.Detected);
        Assert.Contains(app.Run.ReleaseCommand!.Evidence, e => e.Path.StartsWith("db/migrate/", StringComparison.Ordinal));
        AssertSettled(result);
    }

    [Fact]
    public void Rails_WithNoMigrationsCommitted_HasNoReleaseCommand_AndSaysWhy()
    {
        var result = Detect(Rails());

        var app = Assert.Single(result.Deployables);
        Assert.NotNull(app.Run.ReleaseCommand);
        Assert.Equal(DetectionStatus.NotApplicable, app.Run.ReleaseCommand!.Status);
        Assert.Null(app.Run.ReleaseCommand.Value);
        Assert.Contains("no migrations committed", app.Run.ReleaseCommand.Reason);
        AssertSettled(result);
    }

    [Fact]
    public void Rails_WhoseListingWasCutShortUnderDb_HasAnInconclusiveRelease_NotNoMigrations()
    {
        var result = Detect(Rails().Truncated("db"));

        var app = Assert.Single(result.Deployables);
        Assert.Equal(DetectionStatus.Inconclusive, app.Run.ReleaseCommand!.Status);
        Assert.Contains("db/migrate", app.Run.ReleaseCommand.Reason);
        Assert.DoesNotContain("no migrations committed", app.Run.ReleaseCommand.Reason ?? "", StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("app/assets/stylesheets/application.css")]
    [InlineData("app/javascript/application.js")]
    public void Rails_WithAssets_PrecompilesThem(string asset)
    {
        var result = Detect(Rails().Path(asset));

        AssertValue(Assert.Single(result.Deployables).Build.BuildCommand, "bundle exec rails assets:precompile", DetectionStatus.Defaulted);
    }

    [Fact]
    public void Railties_WithBinRailsOnly_IsRails()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("Gemfile", "source 'https://rubygems.org'\ngem \"railties\"\n")
            .Path("bin/rails"));

        AssertValue(Assert.Single(result.Deployables).Framework, "rails", DetectionStatus.Detected);
    }

    [Fact]
    public void ACommentedOutRailsGem_IsNotRails()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("Gemfile", "source 'https://rubygems.org'\n# gem 'rails'\ngem 'rake'\n")
            .Path("config/application.rb"));

        Assert.Empty(result.Deployables);
        Assert.Equal(UnitKind.Tooling, Assert.Single(result.Units).Kind);
    }

    // ---- Runtime ----------------------------------------------------------------------------------

    [Fact]
    public void TheRubyDirective_PinsTheRuntime_OverRubyVersion()
    {
        var result = Detect(Rails().File(".ruby-version", "3.2.2\n"));

        var app = Assert.Single(result.Deployables);
        AssertValue(app.RuntimeVersion, "3.3.0", DetectionStatus.Detected);
        Assert.Contains(app.RuntimeVersion.Evidence, e => e.Path == "Gemfile");
    }

    [Fact]
    public void WithNoRubyDirective_RubyVersionPinsTheRuntime()
    {
        var result = Detect(Rails("source 'https://rubygems.org'\ngem 'rails'\n").File(".ruby-version", "ruby-3.2.2\n"));

        var app = Assert.Single(result.Deployables);
        AssertValue(app.RuntimeVersion, "3.2.2", DetectionStatus.Detected);
        Assert.Contains(app.RuntimeVersion.Evidence, e => e.Path == ".ruby-version");
    }

    [Fact]
    public void WithNothingPinningRuby_TheRuntimeIsTheBuildersChoice()
    {
        var result = Detect(Rails("source 'https://rubygems.org'\ngem 'rails'\n"));

        var app = Assert.Single(result.Deployables);
        Assert.Equal(DetectionStatus.NotApplicable, app.RuntimeVersion.Status);
        Assert.Null(app.RuntimeVersion.Value);
    }

    // ---- Rack -------------------------------------------------------------------------------------

    [Fact]
    public void Sinatra_WithConfigRu_IsARackServer_OnPort9292_WithNoReleaseOfItsOwn()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("Gemfile", "source 'https://rubygems.org'\ngem 'sinatra'\ngem 'puma'\n")
            .Path("config.ru")
            .Path("app.rb"));

        var app = Assert.Single(result.Deployables);
        Assert.Equal(UnitRole.Server, app.Role);
        AssertValue(app.Framework, "rack", DetectionStatus.Detected);
        Assert.Contains(app.Framework.Evidence, e => e.Path == "config.ru");
        AssertValue(app.Build.Builder, Builder.Nixpacks, DetectionStatus.Defaulted);
        AssertValue(app.Run.Port, 9292, DetectionStatus.Defaulted);
        Assert.Equal(DetectionStatus.NotApplicable, app.Build.BuildCommand.Status);
        // Only the pipeline's "nothing in the repository declares one".
        Assert.Equal(DetectionStatus.NotApplicable, app.Run.ReleaseCommand!.Status);
        Assert.Null(app.Run.ReleaseCommand.Value);
        AssertSettled(result);
    }

    [Fact]
    public void TheRackStartCommand_IsDetectedOnlyIfCoolifyWouldAcceptIt()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("Gemfile", "source 'https://rubygems.org'\ngem 'roda'\n")
            .Path("config.ru"));

        var start = Assert.Single(result.Deployables).Run.StartCommand;
        Assert.Equal(RackStart, start.Value);
        // Coolify's start_command rule refuses '$' outside a single-quoted string, so the rackup line that
        // reads PORT cannot be sent as it is: it is a default, never a settled start Coolify would 422 on.
        Assert.False(CoolifyCommandRules.IsAccepted(RackStart));
        Assert.Equal(CoolifyCommandRules.IsAccepted(RackStart) ? DetectionStatus.Detected : DetectionStatus.Defaulted, start.Status);
        Assert.True(CoolifyCommandRules.IsAccepted(RailsStart));
    }

    // ---- What does not deploy ---------------------------------------------------------------------

    [Fact]
    public void AGemspecWithNoServer_IsALibrary_AndSaysSo()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("Gemfile", "source 'https://rubygems.org'\ngemspec\n")
            .Path("money.gemspec")
            .Path("lib/money.rb"));

        Assert.Empty(result.Deployables);
        var unit = Assert.Single(result.Units);
        Assert.Equal(UnitKind.Library, unit.Kind);
        Assert.Equal("a Ruby gem: nothing serves HTTP here", unit.NotDeployedReason);
        Assert.DoesNotContain(result.InconclusiveReasons, r => r.Contains("cannot detect Ruby", StringComparison.Ordinal));
    }

    [Fact]
    public void AGemfileWithNoServerAndNoGemspec_IsTooling_WithANeutralReason()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("Gemfile", "source 'https://rubygems.org'\ngem 'jekyll'\n")
            .Path("_config.yml"));

        Assert.Empty(result.Deployables);
        var unit = Assert.Single(result.Units);
        Assert.Equal(UnitKind.Tooling, unit.Kind);
        Assert.False(string.IsNullOrWhiteSpace(unit.NotDeployedReason));
        Assert.DoesNotContain(result.InconclusiveReasons, r => r.Contains("cannot detect Ruby", StringComparison.Ordinal));
    }

    // ---- Could not look is not "found nothing" ----------------------------------------------------

    [Fact]
    public void ARailsApp_WhoseListingWasCutShort_IsUndecided_NotCalledALibrary()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("Gemfile", "source 'https://rubygems.org'\ngem 'rails'\ngemspec\n")
            .Truncated());

        Assert.Empty(result.Deployables);
        var unit = Assert.Single(result.Units, u => u.Ecosystem == Ecosystem.Ruby);
        Assert.NotEqual(UnitKind.Library, unit.Kind);
        Assert.DoesNotContain("library", unit.NotDeployedReason ?? "", StringComparison.Ordinal);
        Assert.True(result.IsInconclusive);
        Assert.Contains(result.InconclusiveReasons, r => r.Contains("DeployAt could not see whether the Ruby app", StringComparison.Ordinal));
    }

    [Fact]
    public void AnUnreadableGemfile_IsInconclusive_NotALibrary_AndNotCannotDetectRuby()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .Unreadable("Gemfile", UnreadableReason.ReadFailed)
            .Path("config/application.rb")
            .Path("bin/rails"));

        Assert.Empty(result.Deployables);
        Assert.True(result.IsInconclusive);
        Assert.Contains(result.InconclusiveReasons, r => r.Contains("Gemfile", StringComparison.Ordinal));
        Assert.DoesNotContain(result.InconclusiveReasons, r => r.Contains("cannot detect Ruby", StringComparison.Ordinal));
        var unit = Assert.Single(result.Units, u => u.Ecosystem == Ecosystem.Ruby);
        Assert.NotEqual(UnitKind.Library, unit.Kind);
        Assert.Null(unit.NotDeployedReason);
    }

    // ---- Declarations win -------------------------------------------------------------------------

    [Fact]
    public void AProcfilesWebAndRelease_WinOverWhatRailsWouldDo()
    {
        var result = Detect(Rails()
            .Path("db/migrate/20240101000000_create_users.rb")
            .File("Procfile", "web: bundle exec puma -C config/puma.rb\nrelease: bundle exec rails db:prepare\n"));

        var app = Assert.Single(result.Deployables);
        AssertValue(app.Run.StartCommand, "bundle exec puma -C config/puma.rb", DetectionStatus.Detected);
        Assert.Contains(app.Run.StartCommand.Evidence, e => e.Path == "Procfile");
        AssertValue(app.Run.ReleaseCommand!, "bundle exec rails db:prepare", DetectionStatus.Detected);
        Assert.Contains(app.Run.ReleaseCommand!.Evidence, e => e.Path == "Procfile");
    }

    // ---- Coolify boundary -------------------------------------------------------------------------

    /// <remarks>
    /// The builder is settled here by hand. Detection defaults Nixpacks for every ecosystem (no Dockerfile
    /// seen), and <see cref="CoolifyUnitBuild.From"/> declines any builder that is not Detected or UserSet —
    /// so, as of this item, no detected Nixpacks unit of any ecosystem reaches the 2.5 wrapper on Coolify.
    /// That gap is recorded in the 2.11 report rather than widened here; this pins what the Rails unit
    /// carries into the sync once its build is settled.
    /// </remarks>
    [Fact]
    public void ARailsUnit_OnCoolify_BuildsWithNixpacks_AndItsStartRunsTheMigrationFirst()
    {
        var result = Detect(DetectionCorpus.Get("ruby-rails").Tree());
        var detected = Assert.Single(result.Deployables);
        var unit = detected with
        {
            Build = detected.Build with
            {
                Builder = DetectedValue<Builder>.Detected(Builder.Nixpacks, 1, (detected.Build.Builder.Evidence ?? []).ToArray()),
            },
        };

        var build = CoolifyUnitBuild.From(unit, new DeployTargetConfig { Role = "server", RootDirectory = "" }, out var why, result.CommitSha);

        Assert.Null(why);
        Assert.NotNull(build);
        Assert.Equal(CoolifyBuildPackValues.Nixpacks, build!.BuildPack);
        Assert.Equal("/", build.BaseDirectory);
        Assert.Equal(ReleaseCommandWrapper.Wrap(RailsMigrate, RailsStart), build.StartCommand);
        Assert.True(CoolifyCommandRules.IsAccepted(build.StartCommand!));
        Assert.Equal("bundle exec rails assets:precompile", unit.Build.BuildCommand.Value);
        // A defaulted install or asset build is Nixpacks' own; the sync sends only what detection settled.
        Assert.Null(build.InstallCommand);
        Assert.Contains(RailsMigrate, build.LogLine);
    }

    /// <summary>The corpus pins builder and port only as far as its record goes; the rest is pinned here.</summary>
    [Fact]
    public void TheRailsCorpusFixture_IsNixpacksOnPort3000()
    {
        var result = Detect(DetectionCorpus.Get("ruby-rails").Tree());

        var app = Assert.Single(result.Deployables);
        AssertValue(app.Build.Builder, Builder.Nixpacks, DetectionStatus.Defaulted);
        AssertValue(app.Run.Port, 3000, DetectionStatus.Defaulted);
        AssertSettled(result);
    }
}
