using DeployAI.Core.Deployments;
using DeployAI.Core.Detection;
using DeployAI.Infrastructure.Detection;
using DeployAI.Providers.Coolify;

namespace DeployAI.Tests.Detection;

/// <summary>
/// Deno detection (plan item 2.23; doc 14 Phase 2). Until this item <c>deno.json</c> was never read: a Fresh
/// repository planned nothing and gave no reason, and a Deno repository that also carried a
/// <c>package.json</c> was deployed as a Node app, which Nixpacks then built with Deno.
///
/// A Deno server builds on Nixpacks' Deno provider, which runs <c>deno task start</c>; Fresh and
/// <c>Deno.serve</c> listen on 8000, and <c>Deno.serve</c> does not read <c>PORT</c>, so that is the port routed.
/// </summary>
public class DenoDetectionTests
{
    private static readonly DetectionPipeline Pipeline = new();

    private static DetectionResult Detect(SnapshotFixture fixture) => Pipeline.Detect(fixture.Build(), []);

    private static void AssertValue<T>(DetectedValue<T> value, T expected, DetectionStatus status)
    {
        Assert.Equal(status, value.Status);
        Assert.Equal(expected, value.Value);
    }

    /// <summary>The deno.json <c>deno init --serve</c> writes.</summary>
    private const string PlainServe = """
        {
          "tasks": {
            "dev": "deno serve --watch -R main.ts",
            "start": "deno serve -R main.ts"
          },
          "imports": {
            "@std/assert": "jsr:@std/assert@1"
          }
        }
        """;

    /// <summary>Fresh 1's generated deno.json: the <c>$fresh/</c> import and a start task.</summary>
    private const string Fresh1 = """
        {
          "lock": false,
          "tasks": {
            "check": "deno fmt --check && deno lint && deno check **/*.ts && deno check **/*.tsx",
            "start": "deno run -A --watch=static/,routes/ dev.ts",
            "preview": "deno run -A main.ts"
          },
          "imports": {
            "$fresh/": "https://deno.land/x/fresh@1.6.8/",
            "preact": "https://esm.sh/preact@10.19.6"
          },
          "compilerOptions": { "jsx": "react-jsx", "jsxImportSource": "preact" }
        }
        """;

    /// <summary>Fresh 2's generated deno.json: <c>jsr:@fresh/core</c>, and a build that must run first.</summary>
    private const string Fresh2 = """
        {
          "nodeModulesDir": "auto",
          "tasks": {
            "dev": "vite",
            "build": "vite build",
            "start": "deno serve -A _fresh/server.js"
          },
          "imports": {
            "fresh": "jsr:@fresh/core@^2.0.0",
            "preact": "npm:preact@^10.26.6"
          }
        }
        """;

    // ---- tasks.start --------------------------------------------------------------------------------

    [Fact]
    public void APlainStartTask_IsANixpacksDenoServer_OnPort8000()
    {
        var result = Detect(SnapshotFixture.Repo("o/r").File("deno.json", PlainServe).Path("main.ts"));

        var app = Assert.Single(result.Deployables);
        Assert.Equal("", app.AppRoot);
        Assert.Equal("deno.json", app.ManifestPath);
        Assert.Equal(UnitRole.Server, app.Role);
        AssertValue(app.Framework, "deno", DetectionStatus.Detected);
        AssertValue(app.Build.Builder, Builder.Nixpacks, DetectionStatus.Defaulted);
        Assert.Contains("Deno provider", app.Build.Builder.Reason);
        AssertValue(app.Run.StartCommand, "deno task start", DetectionStatus.Detected);
        Assert.Contains(app.Run.StartCommand.Evidence, e => e.Path == "deno.json" && e.Fact.Contains("deno serve -R main.ts", StringComparison.Ordinal));
        AssertValue(app.Run.Port, 8000, DetectionStatus.Defaulted);
        Assert.Contains("PORT", app.Run.Port.Reason);
        Assert.Equal(DetectionStatus.NotApplicable, app.Build.BuildCommand.Status);
        Assert.Equal(DetectionStatus.Defaulted, app.Build.InstallCommand.Status);
        Assert.Contains("deno cache", app.Build.InstallCommand.Reason);
        Assert.Equal(DetectionStatus.NotApplicable, app.Run.HealthPath.Status);
        Assert.Null(app.Run.ReleaseCommand?.Value);
        Assert.Equal(DetectionStatus.NotApplicable, app.RuntimeVersion.Status);
        Assert.Equal(DetectionStatus.NotApplicable, app.Build.OutputDirectory.Status);
        Assert.Equal(Ecosystem.Deno, Assert.Single(result.Units).Ecosystem);
        Assert.False(result.IsInconclusive, string.Join(" | ", result.InconclusiveReasons));
        Assert.Equal(DeploymentPlanKind.CoolifySingle, result.PlanShape);
    }

    [Fact]
    public void Fresh1_IsNamedByItsFreshImport()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("deno.json", Fresh1).Path("main.ts").Path("dev.ts").Path("fresh.gen.ts").Path("routes/index.tsx"));

        var app = Assert.Single(result.Deployables);
        AssertValue(app.Framework, "fresh", DetectionStatus.Detected);
        Assert.Contains(app.Framework.Evidence, e => e.Path == "deno.json" && e.Fact.Contains("$fresh/", StringComparison.Ordinal));
        AssertValue(app.Run.StartCommand, "deno task start", DetectionStatus.Detected);
        AssertValue(app.Run.Port, 8000, DetectionStatus.Defaulted);
        // Fresh 1 renders on request; it declares no build task.
        Assert.Equal(DetectionStatus.NotApplicable, app.Build.BuildCommand.Status);
        Assert.False(result.IsInconclusive, string.Join(" | ", result.InconclusiveReasons));
    }

    [Fact]
    public void Fresh2_IsNamedByJsrFreshCore_AndBuildsWithItsBuildTask()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("deno.json", Fresh2).Path("main.ts").Path("vite.config.ts").Path("routes/index.tsx"));

        var app = Assert.Single(result.Deployables);
        AssertValue(app.Framework, "fresh", DetectionStatus.Detected);
        Assert.Contains(app.Framework.Evidence, e => e.Path == "deno.json" && e.Fact.Contains("@fresh/core", StringComparison.Ordinal));
        AssertValue(app.Build.BuildCommand, "deno task build", DetectionStatus.Detected);
        Assert.Contains(app.Build.BuildCommand.Evidence, e => e.Path == "deno.json" && e.Fact.Contains("vite build", StringComparison.Ordinal));
        AssertValue(app.Run.StartCommand, "deno task start", DetectionStatus.Detected);
        AssertValue(app.Run.Port, 8000, DetectionStatus.Defaulted);
    }

    [Fact]
    public void ABareFreshCoreSpecifier_IsFreshToo()
    {
        var result = Detect(SnapshotFixture.Repo("o/r").File("deno.json", """
            {"tasks":{"start":"deno run -A main.ts"},"imports":{"@fresh/core":"jsr:@fresh/core@^2"}}
            """).Path("main.ts"));

        AssertValue(Assert.Single(result.Deployables).Framework, "fresh", DetectionStatus.Detected);
    }

    [Fact]
    public void AnObjectStartTask_IsReadAsDeno2WritesIt()
    {
        var result = Detect(SnapshotFixture.Repo("o/r").File("deno.json", """
            {"tasks":{"start":{"command":"deno run -A main.ts","description":"Run the server"}}}
            """).Path("main.ts"));

        AssertValue(Assert.Single(result.Deployables).Run.StartCommand, "deno task start", DetectionStatus.Detected);
    }

    [Fact]
    public void DenoJsonc_WithCommentsAndTrailingCommas_IsRead()
    {
        var result = Detect(SnapshotFixture.Repo("o/r").File("deno.jsonc", """
            {
              // the server
              "tasks": {
                "start": "deno run -A main.ts", /* prod */
              },
              "imports": { "$fresh/": "https://deno.land/x/fresh@1.6.8/", },
            }
            """).Path("main.ts"));

        var app = Assert.Single(result.Deployables);
        Assert.Equal("deno.jsonc", app.ManifestPath);
        AssertValue(app.Framework, "fresh", DetectionStatus.Detected);
        AssertValue(app.Run.StartCommand, "deno task start", DetectionStatus.Detected);
        Assert.False(result.IsInconclusive, string.Join(" | ", result.InconclusiveReasons));
    }

    [Fact]
    public void DenoJsonAndDenoJsonc_AreOneUnit_ReadFromDenoJson()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("deno.json", PlainServe)
            .File("deno.jsonc", """{"tasks":{}}""")
            .Path("main.ts"));

        var unit = Assert.Single(result.Units);
        Assert.Equal("deno.json", unit.ManifestPath);
        Assert.Equal("deno task start", Assert.Single(result.Deployables).Run.StartCommand.Value);
    }

    // ---- No start task ------------------------------------------------------------------------------

    [Theory]
    [InlineData("main.ts")]
    [InlineData("mod.ts")]
    [InlineData("server.ts")]
    public void NoStartTask_WithAnEntryFile_IsAServer_StartedTheWayNixpacksFallsBack(string entry)
    {
        var result = Detect(SnapshotFixture.Repo("o/r").File("deno.json", """{"imports":{}}""").Path(entry));

        var app = Assert.Single(result.Deployables);
        Assert.Equal(UnitRole.Server, app.Role);
        AssertValue(app.Framework, "deno", DetectionStatus.Detected);
        // Nixpacks' own fallback, named so the user sees it, never sent.
        AssertValue(app.Run.StartCommand, $"deno run -A {entry}", DetectionStatus.Defaulted);
        AssertValue(app.Run.Port, 8000, DetectionStatus.Defaulted);
    }

    [Fact]
    public void ExportsAndNoEntryFile_IsALibrary_AndSaysSo()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("deno.json", """{"name":"@acme/util","version":"1.0.0","exports":"./lib.ts"}""")
            .Path("lib.ts"));

        Assert.Empty(result.Deployables);
        var unit = Assert.Single(result.Units);
        Assert.Equal(UnitKind.Library, unit.Kind);
        Assert.Contains("exports", unit.NotDeployedReason);
    }

    [Fact]
    public void AJsrPackageExportingItsModTs_IsALibrary_NotAServer()
    {
        // `deno init --lib` writes exports: "./mod.ts". mod.ts there is the package's module, not a program.
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("deno.json", """{"name":"@acme/util","version":"0.1.0","exports":"./mod.ts"}""")
            .Path("mod.ts"));

        Assert.Empty(result.Deployables);
        Assert.Equal(UnitKind.Library, Assert.Single(result.Units).Kind);
    }

    [Fact]
    public void NothingToStart_IsUndecided_WithWhy_NeverALibrary()
    {
        var result = Detect(SnapshotFixture.Repo("o/r").File("deno.json", """{"fmt":{"lineWidth":100}}""").Path("app.ts"));

        Assert.Empty(result.Deployables);
        Assert.True(result.IsInconclusive);
        Assert.Contains(result.InconclusiveReasons, r => r.Contains("nothing says what to start", StringComparison.Ordinal));
        var unit = Assert.Single(result.Units);
        Assert.NotEqual(UnitKind.Library, unit.Kind);
        Assert.DoesNotContain(result.InconclusiveReasons, r => r.Contains("cannot detect", StringComparison.Ordinal));
    }

    [Fact]
    public void AWorkspaceRoot_IsTooling_AndItsMemberDeploys()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("deno.json", """{"workspace":["./api"]}""")
            .File("api/deno.json", PlainServe)
            .Path("api/main.ts"));

        var app = Assert.Single(result.Deployables);
        Assert.Equal("api", app.AppRoot);
        var root = Assert.Single(result.Units, u => u.AppRoot == "");
        Assert.Equal(UnitKind.Tooling, root.Kind);
        Assert.Contains("workspace", root.NotDeployedReason);
        Assert.DoesNotContain(result.InconclusiveReasons, r => r.Contains("nothing says what to start", StringComparison.Ordinal));
    }

    // ---- package.json beside deno.json --------------------------------------------------------------

    [Fact]
    public void APackageJsonBesideDenoJson_IsWithheld_NeverDeployedAsNode()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("deno.json", PlainServe)
            .File("package.json", """{"name":"app","scripts":{"start":"node server.js"},"dependencies":{"express":"^4"}}""")
            .Path("package-lock.json")
            .Path("main.ts"));

        var app = Assert.Single(result.Deployables);
        Assert.Equal("deno.json", app.ManifestPath);
        Assert.Equal("deno", app.Framework.Value);
        var node = Assert.Single(result.Units, u => u.Ecosystem == Ecosystem.Node);
        Assert.Equal(
            "both deno.json and package.json are here; Nixpacks builds it with Deno, and DeployAt does not yet decide which runtime you mean",
            node.NotDeployedReason);
        Assert.Equal(DeploymentPlanKind.CoolifySingle, result.PlanShape);
    }

    [Fact]
    public void APackageJsonBesideAnUnreadDenoJson_IsStillWithheld()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .Unreadable("deno.json", UnreadableReason.ReadFailed)
            .File("package.json", """{"name":"app","scripts":{"start":"node server.js"}}""")
            .Path("package-lock.json"));

        Assert.Empty(result.Deployables);
        Assert.True(result.IsInconclusive);
        Assert.NotNull(Assert.Single(result.Units, u => u.Ecosystem == Ecosystem.Node).NotDeployedReason);
    }

    // ---- Could not look is not "found nothing" ------------------------------------------------------

    [Fact]
    public void AnUnreadableDenoJson_IsInconclusive_NotALibrary_AndNotCannotDetectDeno()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .Unreadable("deno.json", UnreadableReason.TooLarge)
            .Path("main.ts"));

        Assert.Empty(result.Deployables);
        Assert.True(result.IsInconclusive);
        Assert.Contains(result.InconclusiveReasons, r => r.Contains("deno.json", StringComparison.Ordinal));
        Assert.DoesNotContain(result.InconclusiveReasons, r => r.Contains("cannot detect Deno", StringComparison.Ordinal));
        var unit = Assert.Single(result.Units, u => u.Ecosystem == Ecosystem.Deno);
        Assert.NotEqual(UnitKind.Library, unit.Kind);
        Assert.Null(unit.NotDeployedReason);
    }

    [Fact]
    public void NoStartTask_WhereTheListingWasCutShort_IsUndecided_NotALibrary()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("deno.json", """{"exports":"./lib.ts"}""")
            .Truncated());

        Assert.Empty(result.Deployables);
        Assert.True(result.IsInconclusive);
        Assert.NotEqual(UnitKind.Library, Assert.Single(result.Units, u => u.Ecosystem == Ecosystem.Deno).Kind);
    }

    [Fact]
    public void TheDenoStarts_AreOnesCoolifyAccepts()
    {
        Assert.True(CoolifyCommandRules.IsAccepted("deno task start"));
        Assert.True(CoolifyCommandRules.IsAccepted("deno task build"));
    }
}
