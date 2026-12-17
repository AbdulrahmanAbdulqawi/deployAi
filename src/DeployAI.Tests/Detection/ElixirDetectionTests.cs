using DeployAI.Core.Deployments;
using DeployAI.Core.Detection;
using DeployAI.Infrastructure.Detection;
using DeployAI.Providers.Coolify;

namespace DeployAI.Tests.Detection;

/// <summary>
/// Elixir detection (plan item 2.20; doc 14 Phase 2). Until this item <c>mix.exs</c> was never read: a
/// Phoenix repository planned nothing and gave no reason.
///
/// A Phoenix server builds on Nixpacks' Elixir provider with <c>MIX_ENV=prod</c>. Committed Ecto migrations
/// become <c>mix ecto.migrate</c>, which 2.5's wrapper runs before <c>mix phx.server</c> starts; an umbrella
/// is never deployed wrong, a Hex package says it is a library, and a listing that could not see
/// <c>priv/</c> stays "could not look", never "nothing to migrate".
/// </summary>
public class ElixirDetectionTests
{
    private static readonly DetectionPipeline Pipeline = new();

    private const string UmbrellaReason = "DeployAt does not build umbrella apps yet";

    private static DetectionResult Detect(SnapshotFixture fixture) => Pipeline.Detect(fixture.Build(), []);

    private static void AssertValue<T>(DetectedValue<T> value, T expected, DetectionStatus status)
    {
        Assert.Equal(status, value.Status);
        Assert.Equal(expected, value.Value);
    }

    /// <summary>A <c>mix.exs</c> shaped like the one <c>mix phx.new</c> and <c>mix new</c> write.</summary>
    private static string MixExs(string deps, string project = "", string aliases = "", string elixir = "~> 1.15") => $$"""
        defmodule App.MixProject do
          use Mix.Project

          def project do
            [
              app: :app,
              version: "0.1.0",
              elixir: "{{elixir}}",
              start_permanent: Mix.env() == :prod,
              {{project}}
              aliases: aliases(),
              deps: deps()
            ]
          end

          # Run "mix help deps" to learn about dependencies.
          defp deps do
            [
              {{deps}}
            ]
          end

          defp aliases do
            [
              setup: ["deps.get"],
              {{aliases}}
            ]
          end
        end
        """;

    private const string PhoenixDeps = """{:phoenix, "~> 1.7.14"}, {:phoenix_html, "~> 4.1"}, {:bandit, "~> 1.5"}""";

    private const string PhoenixEctoDeps = PhoenixDeps + """, {:ecto_sql, "~> 3.10"}, {:postgrex, ">= 0.0.0"}""";

    private const string AssetsAlias = """
        "assets.deploy": ["tailwind app --minify", "esbuild app --minify", "phx.digest"]
        """;

    private static SnapshotFixture Elixir(string mixExs, string root = "") =>
        SnapshotFixture.Repo("o/r")
            .File(RepositoryPath.Combine(root, "mix.exs")!, mixExs)
            .Path(RepositoryPath.Combine(root, "mix.lock")!)
            .Path(RepositoryPath.Combine(root, "lib/app.ex")!);

    // ---- Phoenix ----------------------------------------------------------------------------------

    [Fact]
    public void Phoenix_WithMigrations_IsANixpacksServer_StartedByPhxServer_ThatMigratesFirst()
    {
        var result = Detect(Elixir(MixExs(PhoenixEctoDeps, aliases: AssetsAlias))
            .Path("priv/repo/migrations/20240101000000_create_users.exs")
            .Path("priv/repo/migrations/20240201000000_create_posts.exs"));

        var app = Assert.Single(result.Deployables);
        Assert.Equal("", app.AppRoot);
        Assert.Equal(UnitRole.Server, app.Role);
        Assert.Equal("mix.exs", app.ManifestPath);
        AssertValue(app.Framework, "phoenix", DetectionStatus.Detected);
        Assert.Contains(app.Framework.Evidence, e => e.Path == "mix.exs" && e.Fact.Contains(":phoenix", StringComparison.Ordinal));
        AssertValue(app.Build.Builder, Builder.Nixpacks, DetectionStatus.Defaulted);
        Assert.Contains("MIX_ENV=prod", app.Build.Builder.Reason);
        AssertValue(app.Build.InstallCommand, "mix deps.get --only prod", DetectionStatus.Defaulted);
        AssertValue(app.Build.BuildCommand, "mix assets.deploy", DetectionStatus.Defaulted);
        Assert.Equal(DetectionStatus.NotApplicable, app.Build.OutputDirectory.Status);
        AssertValue(app.Run.StartCommand, "mix phx.server", DetectionStatus.Detected);
        AssertValue(app.Run.Port, 4000, DetectionStatus.Defaulted);
        Assert.Contains("PORT", app.Run.Port.Reason);
        Assert.Equal(DetectionStatus.NotApplicable, app.Run.HealthPath.Status);
        Assert.Null(app.Run.HealthPath.Value);
        Assert.Contains("health", app.Run.HealthPath.Reason);
        AssertValue(app.Run.ReleaseCommand!, "mix ecto.migrate", DetectionStatus.Detected);
        // The first migration by name, so the evidence is the same on every run.
        Assert.Contains(app.Run.ReleaseCommand!.Evidence, e => e.Path == "priv/repo/migrations/20240101000000_create_users.exs");
        Assert.False(result.IsInconclusive, string.Join(" | ", result.InconclusiveReasons));
        Assert.Equal(DeploymentPlanKind.CoolifySingle, result.PlanShape);
    }

    [Fact]
    public void Phoenix_WithEctoSqlButNoMigrations_HasNothingToMigrate()
    {
        var result = Detect(Elixir(MixExs(PhoenixEctoDeps)).Dir("priv/repo/migrations"));

        var app = Assert.Single(result.Deployables);
        Assert.NotNull(app.Run.ReleaseCommand);
        Assert.Equal(DetectionStatus.NotApplicable, app.Run.ReleaseCommand!.Status);
        Assert.Contains("nothing to migrate", app.Run.ReleaseCommand.Reason);
    }

    [Fact]
    public void Phoenix_WithoutEctoSql_DeclaresNoRelease_SoAProcfileOrTheOverrideStillWins()
    {
        var result = Detect(Elixir(MixExs(PhoenixDeps))
            .File("Procfile", "web: mix phx.server\nrelease: mix run priv/seeds.exs\n"));

        var app = Assert.Single(result.Deployables);
        AssertValue(app.Run.ReleaseCommand!, "mix run priv/seeds.exs", DetectionStatus.Detected);
        Assert.Contains(app.Run.ReleaseCommand!.Evidence, e => e.Path == "Procfile");
    }

    [Fact]
    public void Phoenix_WithoutTheAssetsDeployAlias_HasNoBuildStep()
    {
        var result = Detect(Elixir(MixExs(PhoenixDeps)));

        var app = Assert.Single(result.Deployables);
        Assert.Equal(DetectionStatus.NotApplicable, app.Build.BuildCommand.Status);
        Assert.Null(app.Build.BuildCommand.Value);
    }

    [Fact]
    public void Phoenix_WhoseListingWasCutShortUnderPriv_HasAnInconclusiveRelease_NotNothingToMigrate()
    {
        var result = Detect(Elixir(MixExs(PhoenixEctoDeps)).Truncated("priv"));

        var app = Assert.Single(result.Deployables);
        Assert.Equal(DetectionStatus.Inconclusive, app.Run.ReleaseCommand!.Status);
        Assert.Contains("priv/repo/migrations", app.Run.ReleaseCommand.Reason);
    }

    [Fact]
    public void ThePhxServerStart_IsOneCoolifyAccepts()
    {
        Assert.True(CoolifyCommandRules.IsAccepted("mix phx.server"));
        Assert.True(CoolifyCommandRules.IsAccepted("mix ecto.migrate"));
    }

    [Fact]
    public void ADepWhoseNameOnlyStartsWithPhoenix_IsNotPhoenix()
    {
        // phoenix_pubsub alone is a library a Plug or OTP app can use; it is not a Phoenix endpoint.
        var result = Detect(Elixir(MixExs("""{:phoenix_pubsub, "~> 2.1"}, {:jason, "~> 1.4"}""",
            project: """package: package(),""")));

        Assert.Empty(result.Deployables);
        Assert.Equal(UnitKind.Library, Assert.Single(result.Units).Kind);
    }

    // ---- Runtime version --------------------------------------------------------------------------

    [Fact]
    public void TheElixirConstraint_IsADefaultedVersion_NeverDetected()
    {
        var result = Detect(Elixir(MixExs(PhoenixDeps)));

        var app = Assert.Single(result.Deployables);
        AssertValue(app.RuntimeVersion, "1.15", DetectionStatus.Defaulted);
        Assert.Contains("mix.exs requires ~> 1.15", app.RuntimeVersion.Reason);
        Assert.Contains(app.RuntimeVersion.Evidence ?? [], e => e.Path == "mix.exs" && e.Fact == "mix.exs requires ~> 1.15");
    }

    [Fact]
    public void NoElixirConstraint_LeavesTheVersionToTheBuilder()
    {
        var result = Detect(Elixir(MixExs(PhoenixDeps).Replace("elixir: \"~> 1.15\",", "")));

        var app = Assert.Single(result.Deployables);
        Assert.Equal(DetectionStatus.NotApplicable, app.RuntimeVersion.Status);
    }

    // ---- Plug, workers and libraries --------------------------------------------------------------

    [Fact]
    public void APlugAppWithoutPhoenix_IsAServer_StartedByMixRun_WithAnInconclusivePort()
    {
        var result = Detect(Elixir(MixExs("""{:plug_cowboy, "~> 2.7"}, {:jason, "~> 1.4"}""")));

        var app = Assert.Single(result.Deployables);
        Assert.Equal(UnitRole.Server, app.Role);
        AssertValue(app.Framework, "plug", DetectionStatus.Detected);
        AssertValue(app.Run.StartCommand, "mix run --no-halt", DetectionStatus.Detected);
        Assert.Equal(DetectionStatus.Inconclusive, app.Run.Port.Status);
        Assert.Contains("in code", app.Run.Port.Reason);
        AssertValue(app.Build.Builder, Builder.Nixpacks, DetectionStatus.Defaulted);
    }

    [Fact]
    public void ABanditAppWithoutPhoenix_IsAPlugServer()
    {
        var result = Detect(Elixir(MixExs("""{:bandit, "~> 1.5"}""")));

        AssertValue(Assert.Single(result.Deployables).Framework, "plug", DetectionStatus.Detected);
    }

    [Fact]
    public void AHexPackageDependingOnPhoenix_IsALibrary_NotAPhoenixServer()
    {
        // A LiveView component library depends on :phoenix and publishes to Hex; deploying it as a server
        // would boot a VM with no endpoint. No app's mix.exs declares package:.
        var result = Detect(Elixir(MixExs("""{:phoenix, "~> 1.7"}, {:phoenix_live_view, "~> 1.0"}""",
            project: """package: package(),""")));

        Assert.Empty(result.Deployables);
        Assert.Equal(UnitKind.Library, Assert.Single(result.Units).Kind);
    }

    [Fact]
    public void CommittedDeps_AreVendoredCode_NeverWorkersOfTheirOwn()
    {
        var result = Detect(Elixir(MixExs(PhoenixDeps))
            .File("deps/telemetry_poller/mix.exs", MixExs("""{:telemetry, "~> 1.0"}"""))
            .File("deps/plug_crypto/mix.exs", MixExs("", project: """package: package(),""")));

        var app = Assert.Single(result.Deployables);
        Assert.Equal("", app.AppRoot);
        Assert.All(result.Units.Where(u => u.AppRoot.StartsWith("deps/", StringComparison.Ordinal)),
            u => Assert.NotNull(u.NotDeployedReason));
        Assert.False(result.IsInconclusive, string.Join(" | ", result.InconclusiveReasons));
    }

    [Fact]
    public void AHexPackage_IsALibrary_AndSaysSo()
    {
        var result = Detect(Elixir(MixExs("""{:jason, "~> 1.4"}, {:ex_doc, ">= 0.0.0", only: :dev, runtime: false}""",
            project: """package: package(),""")));

        Assert.Empty(result.Deployables);
        var unit = Assert.Single(result.Units);
        Assert.Equal(Ecosystem.Elixir, unit.Ecosystem);
        Assert.Equal(UnitKind.Library, unit.Kind);
        Assert.Contains("Hex package", unit.NotDeployedReason);
        Assert.DoesNotContain(result.InconclusiveReasons, r => r.Contains("cannot detect", StringComparison.Ordinal));
    }

    [Fact]
    public void AnOtpAppWithNoWebServerAndNoPackage_IsAWorker_StartedByMixRun()
    {
        var result = Detect(Elixir(MixExs("""{:broadway, "~> 1.0"}, {:ecto_sql, "~> 3.10"}"""))
            .Path("priv/repo/migrations/20240101000000_create_jobs.exs"));

        var app = Assert.Single(result.Deployables);
        Assert.Equal(UnitRole.Worker, app.Role);
        AssertValue(app.Run.StartCommand, "mix run --no-halt", DetectionStatus.Detected);
        AssertValue(app.Run.ReleaseCommand!, "mix ecto.migrate", DetectionStatus.Detected);
    }

    // ---- Umbrella projects ------------------------------------------------------------------------

    [Fact]
    public void AnUmbrella_IsTooling_AndItsAppsAreUndecided_NeverDeployedWrong()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("mix.exs", """
                defmodule Shop.Umbrella.MixProject do
                  use Mix.Project

                  def project do
                    [apps_path: "apps", version: "0.1.0", start_permanent: Mix.env() == :prod, deps: deps()]
                  end

                  defp deps, do: []
                end
                """)
            .File("apps/shop_web/mix.exs", MixExs(PhoenixDeps + """, {:shop, in_umbrella: true}""",
                project: """build_path: "../../_build", config_path: "../../config/config.exs", deps_path: "../../deps", lockfile: "../../mix.lock","""))
            .File("apps/shop/mix.exs", MixExs("""{:ecto_sql, "~> 3.10"}""",
                project: """build_path: "../../_build", config_path: "../../config/config.exs", deps_path: "../../deps", lockfile: "../../mix.lock","""))
            .Path("apps/shop/priv/repo/migrations/20240101000000_create_users.exs"));

        Assert.Empty(result.Deployables);
        var root = Assert.Single(result.Units, u => u.AppRoot == "");
        Assert.Equal(UnitKind.Tooling, root.Kind);
        Assert.Contains("umbrella project", root.NotDeployedReason);
        Assert.Contains(UmbrellaReason, root.NotDeployedReason);
        Assert.True(result.IsInconclusive);
        Assert.Contains(result.InconclusiveReasons, r => r.Contains(UmbrellaReason, StringComparison.Ordinal) && r.Contains("apps/shop_web", StringComparison.Ordinal));
        Assert.Contains(result.InconclusiveReasons, r => r.Contains(UmbrellaReason, StringComparison.Ordinal) && r.Contains("'apps/shop'", StringComparison.Ordinal));
        Assert.All(result.Units.Where(u => u.AppRoot.StartsWith("apps/", StringComparison.Ordinal)),
            u => Assert.NotEqual(UnitKind.Library, u.Kind));
    }

    // ---- Could not look is not "found nothing" ----------------------------------------------------

    [Fact]
    public void AnUnreadableMixExs_IsInconclusive_NotALibrary_AndNotCannotDetectElixir()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .Unreadable("mix.exs", UnreadableReason.ReadFailed)
            .Path("lib/app.ex"));

        Assert.Empty(result.Deployables);
        Assert.True(result.IsInconclusive);
        Assert.Contains(result.InconclusiveReasons, r => r.Contains("mix.exs", StringComparison.Ordinal));
        Assert.DoesNotContain(result.InconclusiveReasons, r => r.Contains("cannot detect Elixir", StringComparison.Ordinal));
        var unit = Assert.Single(result.Units, u => u.Ecosystem == Ecosystem.Elixir);
        Assert.NotEqual(UnitKind.Library, unit.Kind);
        Assert.Null(unit.NotDeployedReason);
    }
}
