using DeployAI.Core.Detection;
using DeployAI.Infrastructure.Detection;

namespace DeployAI.Tests.Detection;

/// <summary>
/// PHP detection (plan item 2.8; doc 14 Phase 2, research §6.4 fixture 34). Until this item a
/// <c>composer.json</c> was a unit no detector read: a Laravel app with a Vite <c>package.json</c> beside
/// it deployed as a static Vite website serving a <c>dist</c> folder Laravel never writes, and the PHP
/// app itself vanished without a reason once anything else deployed.
///
/// A PHP server builds on Nixpacks' PHP provider (nginx + php-fpm), never as a static site. Every value
/// carries its evidence, and a <c>composer.json</c> that serves nothing says so — "a library" — while one
/// that could not be read stays "could not look", never "not PHP".
/// </summary>
public class PhpDetectionTests
{
    private static readonly DetectionPipeline Pipeline = new();

    private const string Install = "composer install --no-dev --optimize-autoloader";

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

    private static SnapshotFixture Laravel(string require = """{"php":"^8.2","laravel/framework":"^11.0"}""") =>
        SnapshotFixture.Repo("o/r")
            .File("composer.json", $$"""{"name":"acme/shop","require":{{require}}}""")
            .Path("composer.lock")
            .Path("artisan")
            .Path("public/index.php");

    // ---- Laravel ------------------------------------------------------------------------------------

    [Fact]
    public void Laravel_WithNoMigrations_IsANixpacksServer_OnPort80_WithNoReleaseCommand()
    {
        var result = Detect(Laravel());

        var app = Assert.Single(result.Deployables);
        Assert.Equal("", app.AppRoot);
        Assert.Equal(UnitRole.Server, app.Role);
        Assert.Equal("composer.json", app.ManifestPath);
        AssertValue(app.Framework, "laravel", DetectionStatus.Detected);
        Assert.Contains(app.Framework.Evidence, e => e.Path == "composer.json");
        Assert.Contains(app.Framework.Evidence, e => e.Path == "artisan");
        AssertValue(app.Build.Builder, Builder.Nixpacks, DetectionStatus.Defaulted);
        AssertValue(app.Build.InstallCommand, Install, DetectionStatus.Defaulted);
        // No package.json: nothing to build.
        Assert.Equal(DetectionStatus.NotApplicable, app.Build.BuildCommand.Status);
        Assert.Equal(DetectionStatus.NotApplicable, app.Run.StartCommand.Status);
        Assert.Contains("nginx and php-fpm", app.Run.StartCommand.Reason);
        AssertValue(app.Run.Port, 80, DetectionStatus.Defaulted);
        Assert.Contains("PORT", app.Run.Port.Reason);
        Assert.Equal(DetectionStatus.NotApplicable, app.Run.HealthPath.Status);
        Assert.NotNull(app.Run.ReleaseCommand);
        Assert.Equal(DetectionStatus.NotApplicable, app.Run.ReleaseCommand!.Status);
        AssertSettled(result);
    }

    [Fact]
    public void Laravel_WithAMigration_RunsArtisanMigrate_BeforeItStarts()
    {
        var result = Detect(Laravel().Path("database/migrations/2024_01_01_000000_create_users_table.php"));

        var app = Assert.Single(result.Deployables);
        Assert.NotNull(app.Run.ReleaseCommand);
        AssertValue(app.Run.ReleaseCommand!, "php artisan migrate --force", DetectionStatus.Detected);
        Assert.Contains(app.Run.ReleaseCommand!.Evidence, e => e.Path.StartsWith("database/migrations", StringComparison.Ordinal));
        AssertSettled(result);
    }

    [Fact]
    public void Laravel_WithAMigrationsDirectoryHoldingNoPhpFile_HasNoReleaseCommand()
    {
        var result = Detect(Laravel().Path("database/migrations/.gitkeep"));

        var app = Assert.Single(result.Deployables);
        Assert.Equal(DetectionStatus.NotApplicable, app.Run.ReleaseCommand!.Status);
    }

    [Fact]
    public void Laravel_TheRuntimeIsRequirePhp_WithItsEvidence()
    {
        var result = Detect(Laravel());

        var app = Assert.Single(result.Deployables);
        AssertValue(app.RuntimeVersion, "^8.2", DetectionStatus.Detected);
        Assert.Contains(app.RuntimeVersion.Evidence, e => e.Path == "composer.json");
    }

    [Fact]
    public void Laravel_WithNoRequirePhp_LeavesTheRuntimeToTheBuilder()
    {
        var result = Detect(Laravel("""{"laravel/framework":"^11.0"}"""));

        var app = Assert.Single(result.Deployables);
        Assert.Equal(DetectionStatus.NotApplicable, app.RuntimeVersion.Status);
        Assert.Null(app.RuntimeVersion.Value);
    }

    [Fact]
    public void Lumen_IsLaravel()
    {
        var result = Detect(Laravel("""{"laravel/lumen-framework":"^10.0"}"""));

        AssertValue(Assert.Single(result.Deployables).Framework, "laravel", DetectionStatus.Detected);
    }

    [Fact]
    public void Laravel_WithAPackageJsonBuildScript_BuildsItsAssets_WithThatWorkspacesManager()
    {
        var result = Detect(Laravel()
            .File("package.json", """{"private":true,"scripts":{"build":"vite build"},"devDependencies":{"vite":"^5.0","laravel-vite-plugin":"^1.0"}}""")
            .Path("yarn.lock"));

        var app = Assert.Single(result.Deployables);
        AssertValue(app.Build.BuildCommand, "yarn run build", DetectionStatus.Detected);
        Assert.Contains(app.Build.BuildCommand.Evidence, e => e.Path == "package.json");
        Assert.Equal(UnitKind.Tooling, Assert.Single(result.Units, u => u.Ecosystem == Ecosystem.Node).Kind);
        AssertSettled(result);
    }

    // ---- Symfony and plain PHP ----------------------------------------------------------------------

    [Fact]
    public void Symfony_IsAServer_WithTheSameBuilderAndPort_AndNoReleaseCommand()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("composer.json", """{"require":{"php":">=8.1","symfony/framework-bundle":"7.0.*"}}""")
            .Path("public/index.php")
            .Path("migrations/Version20240101000000.php"));

        var app = Assert.Single(result.Deployables);
        Assert.Equal(UnitRole.Server, app.Role);
        AssertValue(app.Framework, "symfony", DetectionStatus.Detected);
        AssertValue(app.Build.Builder, Builder.Nixpacks, DetectionStatus.Defaulted);
        AssertValue(app.Run.Port, 80, DetectionStatus.Defaulted);
        AssertValue(app.RuntimeVersion, ">=8.1", DetectionStatus.Detected);
        // No release command of its own: only "nothing in the repository declares one".
        Assert.Equal(DetectionStatus.NotApplicable, app.Run.ReleaseCommand!.Status);
        Assert.Null(app.Run.ReleaseCommand.Value);
        AssertSettled(result);
    }

    [Theory]
    [InlineData("public/index.php")]
    [InlineData("index.php")]
    public void PlainPhp_WithAnIndexPhp_IsAServer(string index)
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("composer.json", """{"require":{"vlucas/phpdotenv":"^5.6"}}""")
            .Path(index));

        var app = Assert.Single(result.Deployables);
        Assert.Equal(UnitRole.Server, app.Role);
        AssertValue(app.Framework, "php", DetectionStatus.Detected);
        Assert.Contains(app.Framework.Evidence, e => e.Path == index);
        AssertValue(app.Build.Builder, Builder.Nixpacks, DetectionStatus.Defaulted);
        AssertValue(app.Run.Port, 80, DetectionStatus.Defaulted);
        // No release command of its own: only "nothing in the repository declares one".
        Assert.Equal(DetectionStatus.NotApplicable, app.Run.ReleaseCommand!.Status);
        Assert.Null(app.Run.ReleaseCommand.Value);
        AssertSettled(result);
    }

    // ---- What does not deploy -----------------------------------------------------------------------

    [Fact]
    public void AComposerPackageThatServesNothing_IsALibrary_AndSaysSo()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("composer.json", """{"name":"acme/money","type":"library","require":{"php":"^8.1"}}""")
            .Path("src/Money.php"));

        Assert.Empty(result.Deployables);
        var unit = Assert.Single(result.Units);
        Assert.Equal(UnitKind.Library, unit.Kind);
        Assert.Equal("a PHP library or tool: nothing serves HTTP here", unit.NotDeployedReason);
        Assert.DoesNotContain(result.InconclusiveReasons, r => r.Contains("cannot detect PHP", StringComparison.Ordinal));
    }

    [Fact]
    public void AnUnreadableComposerJson_IsInconclusive_NotALibrary_AndNotCannotDetectPhp()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .Unreadable("composer.json", UnreadableReason.ReadFailed)
            .Path("artisan"));

        Assert.Empty(result.Deployables);
        Assert.True(result.IsInconclusive);
        Assert.Contains(result.InconclusiveReasons, r => r.Contains("composer.json", StringComparison.Ordinal));
        Assert.DoesNotContain(result.InconclusiveReasons, r => r.Contains("cannot detect PHP", StringComparison.Ordinal));
        var unit = Assert.Single(result.Units, u => u.Ecosystem == Ecosystem.Php);
        Assert.NotEqual(UnitKind.Library, unit.Kind);
        Assert.Null(unit.NotDeployedReason);
    }

    [Fact]
    public void AComposerJsonThatIsNotJson_IsInconclusive_WithItsOwnReason()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("composer.json", "{ not json")
            .Path("artisan"));

        Assert.Empty(result.Deployables);
        Assert.True(result.IsInconclusive);
        Assert.Contains(result.InconclusiveReasons, r => r.Contains("composer.json", StringComparison.Ordinal) && r.Contains("JSON", StringComparison.Ordinal));
        Assert.Null(Assert.Single(result.Units).NotDeployedReason);
    }

    // ---- Could not look is not "found nothing" ------------------------------------------------------

    [Fact]
    public void ALaravelApp_WhoseListingWasCutShort_IsUndecided_NotCalledALibrary_AndItsViteSiteDoesNotDeploy()
    {
        // Fixture 34 with the listing truncated before artisan and public/index.php: "could not see the
        // front controller" is not "a library", and the Vite package.json must not become the static site
        // this detector exists to stop.
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("composer.json", """{"name":"acme/shop","require":{"php":"^8.2","laravel/framework":"^11.0"}}""")
            .File("package.json", """{"private":true,"scripts":{"dev":"vite","build":"vite build"},"devDependencies":{"vite":"^5.0","laravel-vite-plugin":"^1.0"}}""")
            .Truncated());

        Assert.Empty(result.Deployables);
        var php = Assert.Single(result.Units, u => u.Ecosystem == Ecosystem.Php);
        Assert.NotEqual(UnitKind.Library, php.Kind);
        Assert.DoesNotContain("library", php.NotDeployedReason ?? "", StringComparison.Ordinal);
        Assert.True(result.IsInconclusive);
        Assert.Contains(result.InconclusiveReasons, r => r.Contains("DeployAt could not see whether the PHP app", StringComparison.Ordinal));
        var node = Assert.Single(result.Units, u => u.Ecosystem == Ecosystem.Node);
        Assert.NotNull(node.NotDeployedReason);
    }

    [Fact]
    public void ALaravelApp_WhoseArtisanWasNotListed_IsNotDowngradedToPlainPhp_WithoutItsMigrateRelease()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("composer.json", """{"require":{"php":"^8.2","laravel/framework":"^11.0"}}""")
            .Path("public/index.php")
            .Truncated());

        Assert.DoesNotContain(result.Deployables, d => d.Framework.Value == "php");
        Assert.True(result.IsInconclusive);
        Assert.Contains(result.InconclusiveReasons, r => r.Contains("is a Laravel app", StringComparison.Ordinal));
    }

    [Fact]
    public void AComposerPackage_WhoseListingWasCutShort_IsUndecided_NotCalledALibrary()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("composer.json", """{"require":{"vlucas/phpdotenv":"^5.6"}}""")
            .Truncated());

        var unit = Assert.Single(result.Units);
        Assert.NotEqual(UnitKind.Library, unit.Kind);
        Assert.True(result.IsInconclusive);
        Assert.Contains(result.InconclusiveReasons, r => r.Contains("DeployAt could not see whether the PHP app", StringComparison.Ordinal));
    }

    [Fact]
    public void Laravel_WhoseListingWasCutShortUnderDatabase_HasAnInconclusiveRelease_NotNothingToMigrate()
    {
        // An app with migrations would start against an unmigrated schema while the result claimed there
        // was nothing to migrate.
        var result = Detect(Laravel().Truncated("database"));

        var app = Assert.Single(result.Deployables);
        Assert.NotNull(app.Run.ReleaseCommand);
        Assert.Equal(DetectionStatus.Inconclusive, app.Run.ReleaseCommand!.Status);
        Assert.Contains("database/migrations", app.Run.ReleaseCommand.Reason);
        Assert.DoesNotContain("nothing to migrate", app.Run.ReleaseCommand.Reason ?? "", StringComparison.Ordinal);
    }
}
