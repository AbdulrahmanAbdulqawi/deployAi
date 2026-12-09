using DeployAI.Core.Detection;
using DeployAI.Infrastructure.Detection;
using DeployAI.Infrastructure.Detection.Frameworks;

namespace DeployAI.Tests.Detection;

/// <summary>
/// Stage 2 of the detection pipeline (doc 14 §2.3, Phase 1 step 3; research §6.1 step 7): the Node
/// framework table evaluated per unit, every value carrying its status and the file that produced it.
///
/// The fixture numbers are research §6.4's; the D-numbers are incidents in
/// <c>docs/research/deployat-current-detection.md</c>. D5: an Express server that renders React
/// emails was called "not a server" because it depended on react. D17: a Vite app at <c>web/</c> was
/// given <c>dist/web</c> as its output and Coolify was sent <c>/dist/web</c>; an Angular workspace
/// whose first project was a library published the library. D18: a NestJS API with vitest in its
/// devDependencies was ranked a "vite" website.
/// </summary>
public class NodeFrameworkDetectorTests
{
    private static NodeUnitDetection Detect(RepositorySnapshot snapshot, string appRoot)
    {
        var map = WorkspaceMap.Build(snapshot);
        var unit = Assert.Single(map.Units, u => u.AppRoot == appRoot);
        var workspace = Assert.Single(map.Workspaces, w => w.Path == unit.WorkspaceRootPath);
        return NodeFrameworkDetector.Detect(unit, workspace, snapshot);
    }

    private static void AssertValue<T>(DetectedValue<T> value, T expected, DetectionStatus status, string evidencePath)
    {
        Assert.Equal(status, value.Status);
        Assert.Equal(expected, value.Value);
        Assert.Contains(value.Evidence, e => e.Path == evidencePath);
    }

    private static void AssertDetected<T>(DetectedValue<T> value, T expected, string evidencePath) =>
        AssertValue(value, expected, DetectionStatus.Detected, evidencePath);

    private static void AssertDefaulted<T>(DetectedValue<T> value, T expected, string evidencePath)
    {
        AssertValue(value, expected, DetectionStatus.Defaulted, evidencePath);
        Assert.False(string.IsNullOrWhiteSpace(value.Reason));
    }

    // ---- The table --------------------------------------------------------------------------------

    [Fact]
    public void Table_HasEveryPortedFramework_AndEverySupersededSlugExists()
    {
        var slugs = NodeFrameworkRecords.All.Select(r => r.Slug).ToList();

        foreach (var expected in new[]
                 {
                     "next", "nuxt", "sveltekit", "astro", "angular", "vite", "cra", "react",
                     "nest", "express", "fastify", "koa", "static",
                 })
            Assert.Contains(expected, slugs);

        Assert.Equal(slugs.Count, slugs.Distinct(StringComparer.Ordinal).Count());
        Assert.All(NodeFrameworkRecords.All.SelectMany(r => r.Supersedes), s => Assert.Contains(s, slugs));
        Assert.All(NodeFrameworkRecords.All, r => Assert.True(r.Every.Count + r.Some.Count > 0, $"{r.Slug} has no rules"));
    }

    // ---- Research fixtures ------------------------------------------------------------------------

    [Fact]
    public void Fixture1_NextAtTheRoot_WithNpm()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("package.json", """
                {"name":"site",
                 "scripts":{"dev":"next dev","build":"next build","start":"next start"},
                 "dependencies":{"next":"14.2.0","react":"18.3.0","react-dom":"18.3.0"}}
                """)
            .Path("package-lock.json", 90_000)
            .File("next.config.js", "module.exports = {}")
            .Build();

        var result = Detect(snapshot, "");

        Assert.Equal(UnitRole.Website, result.Role);
        AssertDetected(result.Framework, "next", "package.json");
        Assert.Contains(result.Framework.Evidence, e => e.Tier == EvidenceTiers.OwnManifest);
        AssertDetected(result.InstallCommand, "npm ci", "package-lock.json");
        AssertDetected(result.BuildCommand, "npm run build", "package.json");
        AssertDetected(result.StartCommand, "npm run start", "package.json");
        AssertDefaulted(result.OutputDirectory, ".next", "package.json");
        AssertDefaulted(result.Port, 3000, "package.json");
        Assert.Equal("NEXT_PUBLIC_", result.PublicEnvPrefix);
        Assert.Empty(result.Ambiguities);
    }

    [Fact]
    public void Fixture2_PnpmTurbo_BuildFiltersToTheApp_AndInstallIsFrozen()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("package.json", """
                {"name":"monorepo","private":true,
                 "scripts":{"build":"turbo build","dev":"turbo dev"},
                 "devDependencies":{"turbo":"^2.0.0"}}
                """)
            .File("pnpm-workspace.yaml", "packages:\n  - \"apps/*\"\n  - 'packages/*'\n")
            .Path("pnpm-lock.yaml", 120_000)
            .File("turbo.json", """{"tasks":{"build":{"dependsOn":["^build"]}}}""")
            .File("apps/web/package.json", """
                {"name":"web","scripts":{"build":"next build","start":"next start"},
                 "dependencies":{"next":"14.2.0","react":"18.3.0","react-dom":"18.3.0","ui":"workspace:*"}}
                """)
            .File("apps/web/next.config.js", "module.exports = {}")
            .File("packages/ui/package.json", """{"name":"ui","peerDependencies":{"react":"^18"}}""")
            .Build();

        var result = Detect(snapshot, "apps/web");

        Assert.Equal(UnitRole.Website, result.Role);
        AssertDetected(result.Framework, "next", "apps/web/package.json");
        AssertDetected(result.BuildCommand, "turbo run build --filter=web", "turbo.json");
        AssertDetected(result.InstallCommand, "pnpm install --frozen-lockfile", "pnpm-lock.yaml");
        // D17's contract: outputs are paths from the repository root.
        AssertDefaulted(result.OutputDirectory, "apps/web/.next", "apps/web/package.json");

        // The library beside it matches no framework, and says so rather than guessing a role.
        var ui = Detect(snapshot, "packages/ui");
        Assert.Null(ui.Role);
        Assert.Equal(DetectionStatus.NotApplicable, ui.Framework.Status);
    }

    [Fact]
    public void Fixture5_NxPackageBasedWithInferredTargets_BuildIsNxBuild()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("package.json", """{"name":"org","private":true,"workspaces":["packages/*"],"devDependencies":{"nx":"19.0.0","@nx/vite":"19.0.0"}}""")
            .Path("package-lock.json")
            .File("nx.json", """{"plugins":["@nx/vite/plugin"]}""")
            .File("packages/shop/package.json", """{"name":"shop","dependencies":{"react":"18.3.0","react-dom":"18.3.0"},"devDependencies":{"vite":"^5"}}""")
            .File("packages/shop/vite.config.ts", "export default defineConfig({ plugins: [react()] })")
            .File("packages/shop/index.html", "<!doctype html>")
            .Build();

        var result = Detect(snapshot, "packages/shop");

        Assert.Equal(UnitRole.Website, result.Role);
        AssertDetected(result.Framework, "vite", "packages/shop/vite.config.ts");
        AssertDetected(result.BuildCommand, "nx build shop", "nx.json");
        AssertDetected(result.InstallCommand, "npm ci", "package-lock.json");
        AssertDefaulted(result.OutputDirectory, "packages/shop/dist", "packages/shop/vite.config.ts");
        Assert.Equal("VITE_", result.PublicEnvPrefix);
    }

    [Fact]
    public void Fixture6_AngularLibraryListedFirst_OutputIsTheApplicationsBrowserDirectory()
    {
        // D17: the old detector took the first project in angular.json, which here is the library.
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("package.json", """
                {"name":"shop","scripts":{"build":"ng build","start":"ng serve"},
                 "dependencies":{"@angular/core":"^18.0.0"},"devDependencies":{"@angular/cli":"^18.0.0"}}
                """)
            .Path("package-lock.json")
            .File("angular.json", """
                {"version":1,"projects":{
                  "ui-kit":{"projectType":"library","root":"projects/ui-kit",
                    "architect":{"build":{"builder":"@angular-devkit/build-angular:ng-packagr",
                      "options":{"outputPath":"dist/ui-kit"}}}},
                  "shop":{"projectType":"application","root":"",
                    "architect":{"build":{"builder":"@angular-devkit/build-angular:application",
                      "options":{"outputPath":"dist/shop"}}}}}}
                """)
            .Build();

        var result = Detect(snapshot, "");

        Assert.Equal(UnitRole.Website, result.Role);
        AssertDetected(result.Framework, "angular", "package.json");
        AssertDetected(result.OutputDirectory, "dist/shop/browser", "angular.json");
        Assert.Equal(EvidenceTiers.ExplicitConfig, Assert.Single(result.OutputDirectory.Evidence, e => e.Path == "angular.json").Tier);
        AssertDetected(result.BuildCommand, "npm run build", "package.json");
        // ng serve is a dev server; a static bundle has no start command.
        Assert.Equal(DetectionStatus.NotApplicable, result.StartCommand.Status);
        Assert.Empty(result.Ambiguities);
    }

    [Fact]
    public void Fixture6_AngularObjectOutputPath_IsBasePlusBrowser_InsideANestedAppRoot()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("client/package.json", """{"name":"client","dependencies":{"@angular/core":"^19.0.0"}}""")
            .Path("client/package-lock.json")
            .File("client/angular.json", """
                {"projects":{"admin":{"projectType":"application",
                  "architect":{"build":{"builder":"@angular/build:application",
                    "options":{"outputPath":{"base":"dist/admin","browser":"public"}}}}}}}
                """)
            .Build();

        var result = Detect(snapshot, "client");

        AssertDetected(result.OutputDirectory, "client/dist/admin/public", "client/angular.json");
    }

    [Fact]
    public void Fixture6_AngularBrowserBuilder_KeepsTheOutputPathAsWritten()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("package.json", """{"name":"legacy","dependencies":{"@angular/core":"^15.0.0"}}""")
            .File("angular.json", """
                {"projects":{"legacy":{"projectType":"application",
                  "architect":{"build":{"builder":"@angular-devkit/build-angular:browser",
                    "options":{"outputPath":"dist/legacy"}}}}}}
                """)
            .Build();

        AssertDetected(Detect(snapshot, "").OutputDirectory, "dist/legacy", "angular.json");
    }

    /// <summary>Fixture 7: one Angular workspace with two applications and a library.</summary>
    internal static RepositorySnapshot Fixture7() => SnapshotFixture.Repo("o/r")
        .File("package.json", """{"name":"ws","dependencies":{"@angular/core":"^18.0.0"}}""")
        .Path("package-lock.json")
        .File("angular.json", """
            {"projects":{
              "storefront":{"projectType":"application","architect":{"build":{"builder":"@angular-devkit/build-angular:application","options":{"outputPath":"dist/storefront"}}}},
              "backoffice":{"projectType":"application","architect":{"build":{"builder":"@angular-devkit/build-angular:application","options":{"outputPath":"dist/backoffice"}}}},
              "shared":{"projectType":"library","architect":{"build":{"builder":"@angular-devkit/build-angular:ng-packagr"}}}}}
            """)
        .Build();

    [Fact]
    public void Fixture7_TheQuestion_CarriesWhatEachApplicationWouldSet()
    {
        // The answer cannot be applied by detecting again (Detect(s, o) == Apply(Detect(s, []), o)), so
        // the question itself carries each application's output and build command (plan item 1.42).
        var ambiguity = Assert.Single(Detect(Fixture7(), "").Ambiguities);

        Assert.NotNull(ambiguity.Alternatives);
        Assert.Equal(["backoffice", "storefront"], ambiguity.Alternatives!.Keys.OrderBy(k => k, StringComparer.Ordinal));
        foreach (var name in ambiguity.Candidates)
        {
            var values = ambiguity.Alternatives[name];
            var output = Assert.Single(values, v => v.Field == SpecOverrideFields.OutputDirectory);
            Assert.Equal("", output.UnitPath);
            Assert.Equal($"dist/{name}/browser", output.Value);
            Assert.Equal("angular.json", output.Evidence.Path);
            Assert.Contains(name, output.Evidence.Fact);
            var build = Assert.Single(values, v => v.Field == SpecOverrideFields.BuildCommand);
            Assert.Equal("", build.UnitPath);
            // A bare "ng build" is not on PATH in the generated image, and the website provisioner keeps
            // only npm commands: the package manager runs the workspace's own ng.
            Assert.Equal($"npm exec -- ng build {name}", build.Value);
            Assert.Equal("angular.json", build.Evidence.Path);
        }
    }

    /// <summary>Fixture 7 with a build script, the shape most Angular workspaces have.</summary>
    private static RepositorySnapshot Fixture7WithBuildScript(string build, string lockFile = "package-lock.json") => SnapshotFixture.Repo("o/r")
        .File("package.json", $$$"""{"name":"ws","scripts":{"build":"{{{build}}}"},"dependencies":{"@angular/core":"^18.0.0"}}""")
        .Path(lockFile)
        .File("angular.json", """
            {"projects":{
              "storefront":{"projectType":"application","architect":{"build":{"builder":"@angular-devkit/build-angular:application","options":{"outputPath":"dist/storefront"}}}},
              "backoffice":{"projectType":"application","architect":{"build":{"builder":"@angular-devkit/build-angular:application","options":{"outputPath":"dist/backoffice"}}}}}}
            """)
        .Build();

    private static string AlternativeBuild(RepositorySnapshot snapshot, string name) =>
        Assert.Single(Assert.Single(Detect(snapshot, "").Ambiguities).Alternatives![name],
            v => v.Field == SpecOverrideFields.BuildCommand).Value;

    [Theory]
    [InlineData("ng build", "npm run build -- backoffice")]
    [InlineData("ng build --configuration production", "npm run build -- backoffice")]
    [InlineData("node scripts/write-api-env.mjs && ng build", "npm run build -- backoffice")]
    [InlineData("npx ng build", "npm run build -- backoffice")]
    // The name would land on something that is not ng build, or beside a project already named.
    [InlineData("ng build && node scripts/post.js", "npm exec -- ng build backoffice")]
    [InlineData("ng build storefront", "npm exec -- ng build backoffice")]
    [InlineData("vite build", "npm exec -- ng build backoffice")]
    public void Fixture7_WithABuildScript_TheChoiceBuildsThroughIt_WhenTheNameReachesNgBuild(string script, string expected)
    {
        // Review of 1.42: "ng build backoffice" was dropped by the website provisioner, which keeps only
        // npm commands, for "npm run build", which built the default project while the output directory
        // named the chosen one; reaching a Dockerfile, it failed with "ng: not found".
        Assert.Equal(expected, AlternativeBuild(Fixture7WithBuildScript(script), "backoffice"));
    }

    [Theory]
    [InlineData("pnpm-lock.yaml", "ng build", "pnpm run build -- backoffice")]
    [InlineData("pnpm-lock.yaml", "vite build", "pnpm exec ng build backoffice")]
    [InlineData("yarn.lock", "vite build", "yarn ng build backoffice")]
    public void Fixture7_TheChoicesBuildCommand_RunsUnderTheWorkspacesPackageManager(string lockFile, string script, string expected)
    {
        Assert.Equal(expected, AlternativeBuild(Fixture7WithBuildScript(script, lockFile), "backoffice"));
    }

    [Fact]
    public void AnApplicationThatBuildsOutsideTheRepository_IsNamedInTheReason_ItsChoiceSetsNoOutput()
    {
        // Review of 1.42: choosing such an application closes the question but leaves the output
        // unknown, so the reason the field keeps must say why rather than ask a question that is gone.
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("package.json", """{"name":"ws","dependencies":{"@angular/core":"^18.0.0"}}""")
            .Path("package-lock.json")
            .File("angular.json", """
                {"projects":{
                  "shop":{"projectType":"application","architect":{"build":{"builder":"@angular-devkit/build-angular:application","options":{"outputPath":"dist/shop"}}}},
                  "admin":{"projectType":"application","architect":{"build":{"builder":"@angular-devkit/build-angular:application","options":{"outputPath":"/srv/admin"}}}}}}
                """)
            .Build();

        var result = Detect(snapshot, "");

        Assert.Contains("'admin' builds outside the repository", result.OutputDirectory.Reason);
        var ambiguity = Assert.Single(result.Ambiguities);
        Assert.DoesNotContain(ambiguity.Alternatives!["admin"], v => v.Field == SpecOverrideFields.OutputDirectory);
        Assert.Contains(ambiguity.Alternatives["shop"], v => v.Field == SpecOverrideFields.OutputDirectory);
    }

    [Fact]
    public void Fixture7_TwoAngularApplications_FrameworkIsKnown_OutputIsAQuestion()
    {
        var snapshot = Fixture7();

        var result = Detect(snapshot, "");

        AssertDetected(result.Framework, "angular", "angular.json");
        Assert.Equal(DetectionStatus.Inconclusive, result.OutputDirectory.Status);
        Assert.Contains("angular.json", result.OutputDirectory.Reason);
        var ambiguity = Assert.Single(result.Ambiguities);
        Assert.Equal(NodeFrameworkDetector.AngularProjectField, ambiguity.Field);
        Assert.Equal("", ambiguity.UnitPath);
        Assert.Equal(["backoffice", "storefront"], ambiguity.Candidates.OrderBy(c => c, StringComparer.Ordinal));
    }

    [Fact]
    public void Fixture22_StaticSite_IsAWebsiteServedAsItIs()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("index.html", "<!doctype html><title>hi</title>")
            .File("about/index.html", "<!doctype html><title>about</title>")
            .Path("css/site.css")
            .Build();

        var result = Detect(snapshot, "");

        Assert.Equal(UnitRole.Website, result.Role);
        AssertDetected(result.Framework, "static", "index.html");
        AssertDefaulted(result.OutputDirectory, "", "index.html");
        Assert.Equal(DetectionStatus.NotApplicable, result.InstallCommand.Status);
        Assert.Equal(DetectionStatus.NotApplicable, result.BuildCommand.Status);
        Assert.Equal(DetectionStatus.NotApplicable, result.StartCommand.Status);
        Assert.Null(result.PublicEnvPrefix);
    }

    // ---- Incidents --------------------------------------------------------------------------------

    [Fact]
    public void D5_ExpressServerThatRendersReactEmails_IsAServer()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("server/package.json", """
                {"name":"api","scripts":{"start":"node src/index.js"},
                 "dependencies":{"express":"^4.19.0","react":"^18.3.0","react-dom":"^18.3.0","@react-email/components":"^0.0.20"}}
                """)
            .Path("server/package-lock.json")
            .Build();

        var result = Detect(snapshot, "server");

        Assert.Equal(UnitRole.Server, result.Role);
        AssertDetected(result.Framework, "express", "server/package.json");
        AssertDetected(result.StartCommand, "npm run start", "server/package.json");
        AssertDefaulted(result.Port, 3000, "server/package.json");
        Assert.Equal(DetectionStatus.NotApplicable, result.OutputDirectory.Status);
        Assert.Empty(result.Ambiguities);
    }

    [Fact]
    public void D17_ViteAppInWeb_OutputIsWebDist_NeverDistWeb()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("web/package.json", """
                {"name":"web","scripts":{"dev":"vite","build":"tsc && vite build","start":"vite preview"},
                 "dependencies":{"react":"^18.3.0","react-dom":"^18.3.0"},"devDependencies":{"vite":"^5.2.0"}}
                """)
            .Path("web/package-lock.json")
            .File("web/vite.config.ts", "import { defineConfig } from 'vite'\nexport default defineConfig({ plugins: [react()] })\n")
            .File("web/index.html", "<!doctype html>")
            .Build();

        var result = Detect(snapshot, "web");

        Assert.Equal(UnitRole.Website, result.Role);
        AssertDetected(result.Framework, "vite", "web/vite.config.ts");
        AssertDefaulted(result.OutputDirectory, "web/dist", "web/vite.config.ts");
        AssertDetected(result.BuildCommand, "npm run build", "web/package.json");
        AssertDetected(result.InstallCommand, "npm ci", "web/package-lock.json");
        // "vite preview" is a dev convenience, not how a static bundle is served.
        Assert.Equal(DetectionStatus.NotApplicable, result.StartCommand.Status);
        Assert.Equal("VITE_", result.PublicEnvPrefix);
    }

    [Theory]
    [InlineData("build: { outDir: 'build/client' }", "web/build/client")]
    [InlineData("build: {\n    outDir: \"public\",\n  }", "web/public")]
    [InlineData("build: { outDir: '../server/wwwroot' }", "server/wwwroot")]
    [InlineData("build: { outDir: `static` }", "web/static")]
    public void D17_ViteOutDirOverride_IsHonoured_AsAPathFromTheRoot(string buildBlock, string expected)
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("web/package.json", """{"name":"web","scripts":{"build":"vite build"},"devDependencies":{"vite":"^5"}}""")
            .File("web/vite.config.mjs", $"export default {{\n  {buildBlock}\n}}\n")
            .Build();

        var result = Detect(snapshot, "web");

        AssertDetected(result.OutputDirectory, expected, "web/vite.config.mjs");
        Assert.Equal(EvidenceTiers.ExplicitConfig, Assert.Single(result.OutputDirectory.Evidence).Tier);
    }

    [Fact]
    public void ViteOutDirThatLeavesTheRepository_IsInconclusive()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("package.json", """{"name":"web","scripts":{"build":"vite build"}}""")
            .File("vite.config.js", "export default { build: { outDir: '../outside' } }")
            .Build();

        var result = Detect(snapshot, "");

        Assert.Equal(DetectionStatus.Inconclusive, result.OutputDirectory.Status);
        Assert.Contains(result.OutputDirectory.Evidence, e => e.Path == "vite.config.js");
    }

    [Theory]
    [InlineData("outDir: resolve(__dirname, '../public')")]
    // A template literal with a substitution is an expression too, backticks or not: reporting
    // "${base}/out" as a literal path is D17 again, a directory no build ever wrote.
    [InlineData("outDir: `${base}/out`")]
    public void ViteOutDirComputedByAnExpression_IsInconclusive_NotTheDefaultItOverrides(string outDir)
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("web/package.json", """{"name":"web","scripts":{"build":"vite build"}}""")
            .File("web/vite.config.ts", "const base = 'out'\nexport default { build: { " + outDir + " } }")
            .Build();

        var result = Detect(snapshot, "web");

        Assert.Equal(DetectionStatus.Inconclusive, result.OutputDirectory.Status);
        Assert.Contains(result.OutputDirectory.Evidence, e => e.Path == "web/vite.config.ts");
    }

    [Fact]
    public void IndexHtmlInATruncatedListing_IsNotCalledAStaticSite()
    {
        // The listing was cut short, so it cannot vouch for there being no package.json beside it.
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("index.html", "<!doctype html>")
            .Truncated()
            .Build();

        var result = Detect(snapshot, "");

        Assert.Null(result.Role);
        Assert.Equal(DetectionStatus.Inconclusive, result.Framework.Status);
        Assert.Contains("package.json", result.Framework.Reason);
    }

    [Fact]
    public void ViteOutput_WhenTheListingCouldNotShowTheConfig_IsInconclusive_NotTheDefault()
    {
        // Vite here only because of the build script. The listing over web/ was cut short, so it
        // cannot vouch that there is no vite.config — and a config it cannot see may set build.outDir.
        // "Could not look" must not come back as "no vite.config is committed".
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("web/package.json", """{"name":"web","scripts":{"build":"vite build"},"devDependencies":{"vite":"^5"}}""")
            .Truncated("web")
            .Build();

        var result = Detect(snapshot, "web");

        AssertDetected(result.Framework, "vite", "web/package.json");
        Assert.Equal(DetectionStatus.Inconclusive, result.OutputDirectory.Status);
        Assert.Null(result.OutputDirectory.Value);
        Assert.Contains("vite.config", result.OutputDirectory.Reason);
        Assert.DoesNotContain("no vite.config is committed", result.OutputDirectory.Reason);
        Assert.Contains(result.OutputDirectory.Evidence, e => e.Path == "web/package.json");
    }

    [Fact]
    public void ViteConfigListedButNotRead_OutputIsInconclusive_NamingTheConfig()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("package.json", """{"name":"web","scripts":{"build":"vite build"},"devDependencies":{"vite":"^5"}}""")
            .Path("vite.config.ts")
            .Unreadable("vite.config.ts", UnreadableReason.ReadBudgetExceeded)
            .Build();

        var result = Detect(snapshot, "");

        AssertDetected(result.Framework, "vite", "package.json");
        Assert.Equal(DetectionStatus.Inconclusive, result.OutputDirectory.Status);
        Assert.Contains("vite.config.ts", result.OutputDirectory.Reason);
    }

    [Fact]
    public void D18_NestApiWithVitestAndViteInDevDependencies_IsAServer_NotAViteWebsite()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("api/package.json", """
                {"name":"api",
                 "scripts":{"build":"nest build","start":"node dist/main","test":"vitest run"},
                 "dependencies":{"@nestjs/core":"^10.0.0","@nestjs/common":"^10.0.0","@nestjs/platform-express":"^10.0.0"},
                 "devDependencies":{"vite":"^5.0.0","vitest":"^1.6.0","@nestjs/cli":"^10.0.0"}}
                """)
            .Path("api/pnpm-lock.yaml")
            .File("api/vitest.config.ts", "export default defineConfig({ test: { globals: true } })")
            .Build();

        var result = Detect(snapshot, "api");

        Assert.Equal(UnitRole.Server, result.Role);
        AssertDetected(result.Framework, "nest", "api/package.json");
        AssertDetected(result.BuildCommand, "pnpm run build", "api/package.json");
        AssertDetected(result.StartCommand, "pnpm run start", "api/package.json");
        AssertDetected(result.InstallCommand, "pnpm install --frozen-lockfile", "api/pnpm-lock.yaml");
        Assert.Null(result.PublicEnvPrefix);
        Assert.Empty(result.Ambiguities);
    }

    [Fact]
    public void NestWithNoStartScript_TakesTheRecordsStart_AsADefault()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("package.json", """{"name":"api","scripts":{"build":"nest build"},"dependencies":{"@nestjs/core":"^10.0.0"}}""")
            .Path("package-lock.json")
            .Build();

        AssertDefaulted(Detect(snapshot, "").StartCommand, "node dist/main", "package.json");
    }

    [Fact]
    public void ViteDevDependencyAlone_IsNotEvidence_TheReactFallbackAnswers()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("package.json", """
                {"name":"spa","scripts":{"build":"webpack --mode production"},
                 "dependencies":{"react":"^18","react-dom":"^18"},"devDependencies":{"vite":"^5"}}
                """)
            .Build();

        var result = Detect(snapshot, "");

        Assert.Equal(UnitRole.Website, result.Role);
        AssertDetected(result.Framework, "react", "package.json");
        Assert.True(result.Framework.Confidence < 0.9);
    }

    [Fact]
    public void ViteBuildScriptWithoutAConfig_IsVite()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("package.json", """{"name":"spa","scripts":{"build":"tsc -b && vite build"},"dependencies":{"vue":"^3"},"devDependencies":{"vite":"^5"}}""")
            .Build();

        var result = Detect(snapshot, "");

        AssertDetected(result.Framework, "vite", "package.json");
        Assert.Contains(result.Framework.Evidence, e => e.Fact.Contains("vite build", StringComparison.Ordinal));
        AssertDefaulted(result.OutputDirectory, "dist", "package.json");
    }

    [Fact]
    public void ExpressApiWithItsVitestSetupInViteConfig_AsksWhichRole_RatherThanGuessingWebsite()
    {
        // D18's shape on Express rather than Nest: vitest's documented default is to read its config
        // from vite.config.ts, so the file alone matches the vite record. Nest supersedes vite; the
        // plain server frameworks deliberately do not (an Express app may really serve the bundle its
        // vite.config builds), so this stays a question for the user — never a "vite website".
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("package.json", """
                {"name":"api","scripts":{"start":"node src/index.js","test":"vitest run"},
                 "dependencies":{"express":"^4"},"devDependencies":{"vitest":"^1.6.0","vite":"^5"}}
                """)
            .Path("package-lock.json")
            .File("vite.config.ts", "export default defineConfig({ test: { environment: 'node' } })")
            .Build();

        var result = Detect(snapshot, "");

        Assert.NotEqual(UnitRole.Website, result.Role);
        Assert.Null(result.Role);
        var ambiguity = Assert.Single(result.Ambiguities);
        Assert.Equal(SpecOverrideFields.Role, ambiguity.Field);
        Assert.Equal(["server", "website"], ambiguity.Candidates.OrderBy(c => c, StringComparer.Ordinal));
        AssertDetected(result.StartCommand, "npm run start", "package.json");
    }

    [Fact]
    public void CreateReactApp_BuildsToBuild_WithTheReactAppPrefix()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("frontend/package.json", """
                {"name":"frontend","scripts":{"start":"react-scripts start","build":"react-scripts build"},
                 "dependencies":{"react":"^18","react-dom":"^18","react-scripts":"5.0.1"}}
                """)
            .Path("frontend/yarn.lock")
            .Build();

        var result = Detect(snapshot, "frontend");

        Assert.Equal(UnitRole.Website, result.Role);
        AssertDetected(result.Framework, "cra", "frontend/package.json");
        AssertDefaulted(result.OutputDirectory, "frontend/build", "frontend/package.json");
        AssertDetected(result.BuildCommand, "yarn run build", "frontend/package.json");
        AssertDetected(result.InstallCommand, "yarn install --frozen-lockfile", "frontend/yarn.lock");
        Assert.Equal(DetectionStatus.NotApplicable, result.StartCommand.Status);
        Assert.Equal("REACT_APP_", result.PublicEnvPrefix);
    }

    [Fact]
    public void Nuxt_WithNoStartScript_DefaultsToItsServerEntry()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("package.json", """
                {"name":"shop","scripts":{"build":"nuxt build","dev":"nuxt dev","preview":"nuxt preview"},
                 "dependencies":{"nuxt":"^3.12.0","vue":"^3.4.0"}}
                """)
            .Path("bun.lockb")
            .File("nuxt.config.ts", "export default defineNuxtConfig({})")
            .Build();

        var result = Detect(snapshot, "");

        Assert.Equal(UnitRole.Website, result.Role);
        AssertDetected(result.Framework, "nuxt", "package.json");
        AssertDefaulted(result.OutputDirectory, ".output", "package.json");
        AssertDetected(result.BuildCommand, "bun run build", "package.json");
        AssertDetected(result.InstallCommand, "bun install", "bun.lockb");
        AssertDefaulted(result.StartCommand, "node .output/server/index.mjs", "package.json");
        AssertDefaulted(result.Port, 3000, "package.json");
        Assert.Equal("NUXT_PUBLIC_", result.PublicEnvPrefix);
    }

    [Fact]
    public void NuxtKitAlone_IsNuxt()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("package.json", """{"name":"x","devDependencies":{"@nuxt/kit":"^3"}}""")
            .Build();

        AssertDetected(Detect(snapshot, "").Framework, "nuxt", "package.json");
    }

    [Fact]
    public void NoBuildScript_TakesTheRecordDefault_AsDefaulted()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("package.json", """{"name":"site","dependencies":{"astro":"^4"}}""")
            .Build();

        var result = Detect(snapshot, "");

        AssertDetected(result.Framework, "astro", "package.json");
        AssertDefaulted(result.BuildCommand, "astro build", "package.json");
        AssertDefaulted(result.OutputDirectory, "dist", "package.json");
        // No lockfile and no packageManager field: npm, but a default that says why.
        Assert.Equal(DetectionStatus.Defaulted, result.InstallCommand.Status);
        Assert.Equal("npm install", result.InstallCommand.Value);
    }

    [Fact]
    public void NextWithAnExpressCustomServer_AsksWhichRole()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("package.json", """
                {"name":"app","scripts":{"build":"next build","start":"node server.js"},
                 "dependencies":{"next":"14","react":"18","react-dom":"18","express":"^4"}}
                """)
            .Path("package-lock.json")
            .Build();

        var result = Detect(snapshot, "");

        Assert.Null(result.Role);
        Assert.Equal(DetectionStatus.Inconclusive, result.Framework.Status);
        Assert.Contains(result.Framework.Evidence, e => e.Path == "package.json");
        var ambiguity = Assert.Single(result.Ambiguities);
        Assert.Equal(SpecOverrideFields.Role, ambiguity.Field);
        Assert.Equal("", ambiguity.UnitPath);
        Assert.Equal(["server", "website"], ambiguity.Candidates.OrderBy(c => c, StringComparer.Ordinal));
        // What does not depend on the answer is still answered.
        AssertDetected(result.InstallCommand, "npm ci", "package-lock.json");
        AssertDetected(result.BuildCommand, "npm run build", "package.json");
    }

    [Fact]
    public void ExpressInDevDependenciesOfAViteApp_IsAMockServer_NotTheApp()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("package.json", """
                {"name":"spa","scripts":{"build":"vite build","start":"node mock-server.js"},
                 "devDependencies":{"vite":"^5","express":"^4"}}
                """)
            .Build();

        var result = Detect(snapshot, "");

        Assert.Equal(UnitRole.Website, result.Role);
        AssertDetected(result.Framework, "vite", "package.json");
        Assert.Empty(result.Ambiguities);
    }

    [Fact]
    public void PlainNodeServerWithAStartScript_IsAServer()
    {
        // The legacy server detector's Node rule: a package that is not a front end and can be started.
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("worker/package.json", """{"name":"svc","scripts":{"start":"node index.js"},"dependencies":{"pg":"^8"}}""")
            .Build();

        var result = Detect(snapshot, "worker");

        Assert.Equal(UnitRole.Server, result.Role);
        AssertDetected(result.Framework, "node", "worker/package.json");
        AssertDetected(result.StartCommand, "npm run start", "worker/package.json");
    }

    [Theory]
    [InlineData("vite")]
    [InlineData("vite --port 3000")]
    [InlineData("ng serve")]
    [InlineData("NEXT DEV")]
    public void StartScriptThatRunsADevServer_IsNotAPlainNodeServer(string start)
    {
        // The legacy server detector's dev-only start guard: a start script that runs a front end's dev server
        // is not a server, and running it in production serves an unbuilt development bundle.
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("package.json", "{\"name\":\"site\",\"scripts\":{\"start\":\"" + start + "\",\"build\":\"vite-ssg build\"},\"devDependencies\":{\"vite\":\"^5\"}}")
            .Build();

        var result = Detect(snapshot, "");

        Assert.NotEqual(UnitRole.Server, result.Role);
        Assert.NotEqual("node", result.Framework.Value);
        Assert.NotEqual(DetectionStatus.Detected, result.StartCommand.Status);
    }

    // ---- Nx builds ----------------------------------------------------------------------------------

    private static SnapshotFixture NxWorkspace(string nxJson) =>
        SnapshotFixture.Repo("o/r")
            .File("package.json", """{"name":"org","private":true,"workspaces":["packages/*"],"devDependencies":{"nx":"19.0.0"}}""")
            .Path("package-lock.json")
            .File("nx.json", nxJson);

    [Fact]
    public void NxMemberWithNoBuildTarget_IsNotGivenNxBuild()
    {
        // Turbo skips a package that lacks the task; Nx fails with "cannot find configuration for
        // task api:build". An Express member with no build script, no project.json target and no
        // plugin that infers one has nothing to build.
        var snapshot = NxWorkspace("""{"targetDefaults":{"build":{"cache":true}}}""")
            .File("packages/api/package.json", """{"name":"api","scripts":{"start":"node index.js"},"dependencies":{"express":"^4"}}""")
            .Build();

        var result = Detect(snapshot, "packages/api");

        AssertDetected(result.Framework, "express", "packages/api/package.json");
        Assert.Equal(DetectionStatus.NotApplicable, result.BuildCommand.Status);
        Assert.Null(result.BuildCommand.Value);
    }

    [Fact]
    public void NxPluginWhoseConfigFileTheMemberLacks_InfersNoBuild()
    {
        // @nx/vite/plugin infers build only for a project with a vite.config.
        var snapshot = NxWorkspace("""{"plugins":["@nx/vite/plugin"]}""")
            .File("packages/api/package.json", """{"name":"api","scripts":{"start":"node index.js"},"dependencies":{"express":"^4"}}""")
            .Build();

        var result = Detect(snapshot, "packages/api");

        Assert.NotEqual("nx build api", result.BuildCommand.Value);
        Assert.Equal(DetectionStatus.NotApplicable, result.BuildCommand.Status);
    }

    [Fact]
    public void NxMemberWithAProjectJsonBuildTarget_IsNxBuild_NamingProjectJson()
    {
        var snapshot = NxWorkspace("""{"targetDefaults":{}}""")
            .File("packages/api/package.json", """{"name":"api","scripts":{"start":"node dist/main.js"},"dependencies":{"express":"^4"}}""")
            .File("packages/api/project.json", """{"name":"api-svc","targets":{"build":{"executor":"@nx/esbuild:esbuild"}}}""")
            .Build();

        var result = Detect(snapshot, "packages/api");

        AssertDetected(result.BuildCommand, "nx build api-svc", "packages/api/project.json");
        Assert.Contains(result.BuildCommand.Evidence, e => e.Path == "nx.json");
    }

    [Fact]
    public void NxMemberWithABuildScript_IsNxBuild_NamingThePackage()
    {
        var snapshot = NxWorkspace("{}")
            .File("packages/api/package.json", """{"name":"api","scripts":{"build":"tsc","start":"node dist/index.js"},"dependencies":{"express":"^4"}}""")
            .Build();

        var result = Detect(snapshot, "packages/api");

        AssertDetected(result.BuildCommand, "nx build api", "packages/api/package.json");
    }

    [Fact]
    public void NxJsonThatCouldNotBeRead_LeavesAScriptlessMembersBuildInconclusive()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("package.json", """{"name":"org","private":true,"workspaces":["packages/*"],"devDependencies":{"nx":"19.0.0"}}""")
            .Path("package-lock.json")
            .Path("nx.json")
            .Unreadable("nx.json", UnreadableReason.ReadBudgetExceeded)
            .File("packages/shop/package.json", """{"name":"shop","dependencies":{"react-dom":"^18"}}""")
            .File("packages/shop/vite.config.ts", "export default {}")
            .Build();

        var result = Detect(snapshot, "packages/shop");

        AssertDetected(result.Framework, "vite", "packages/shop/vite.config.ts");
        Assert.Equal(DetectionStatus.Inconclusive, result.BuildCommand.Status);
        Assert.Contains("nx.json", result.BuildCommand.Reason);
    }

    [Theory]
    [InlineData("package-lock.json", null, "npm ci")]
    [InlineData("pnpm-lock.yaml", null, "pnpm install --frozen-lockfile")]
    [InlineData("yarn.lock", null, "yarn install --frozen-lockfile")]
    [InlineData("yarn.lock", ".yarnrc.yml", "yarn install --immutable")]
    [InlineData("bun.lock", null, "bun install")]
    public void InstallCommand_FollowsTheWorkspacesManager(string lockfile, string? extra, string expected)
    {
        var fixture = SnapshotFixture.Repo("o/r")
            .File("package.json", """{"name":"api","scripts":{"start":"node a.js"},"dependencies":{"fastify":"^4"}}""")
            .Path(lockfile);
        if (extra is not null)
            fixture.Path(extra);

        var result = Detect(fixture.Build(), "");

        AssertDetected(result.Framework, "fastify", "package.json");
        AssertDetected(result.InstallCommand, expected, lockfile);
    }

    [Fact]
    public void YarnBerryWithNoLockfileCommitted_DoesNotInstallImmutably()
    {
        // --immutable refuses to write a lockfile, so with none committed it fails every install.
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("package.json", """{"name":"api","scripts":{"start":"node a.js"},"dependencies":{"koa":"^2"}}""")
            .File(".yarnrc.yml", "nodeLinker: node-modules\n")
            .Build();

        var result = Detect(snapshot, "");

        AssertDetected(result.Framework, "koa", "package.json");
        AssertDetected(result.InstallCommand, "yarn install", ".yarnrc.yml");
    }

    [Fact]
    public void ServerFrameworkWithoutAStartScript_IsNotAServer()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("package.json", """{"name":"lib","dependencies":{"express":"^4"}}""")
            .Build();

        var result = Detect(snapshot, "");

        Assert.Null(result.Role);
        Assert.Equal(DetectionStatus.NotApplicable, result.Framework.Status);
    }

    // ---- Could not look ---------------------------------------------------------------------------

    [Fact]
    public void UnreadableManifest_MakesEveryFieldInconclusive_NamingThePath()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("package.json", """{"name":"root","workspaces":["apps/*"]}""")
            .Path("package-lock.json")
            .File("apps/web/package.json", """{"name":"web","dependencies":{"next":"14"}}""")
            .Path("apps/api/package.json")
            .Unreadable("apps/api/package.json", UnreadableReason.ReadFailed, "403 Forbidden")
            .Build();

        var result = Detect(snapshot, "apps/api");

        Assert.Null(result.Role);
        Assert.Null(result.PublicEnvPrefix);
        foreach (var value in new[]
                 {
                     result.Framework, result.OutputDirectory, result.InstallCommand, result.BuildCommand, result.StartCommand,
                 })
        {
            Assert.Equal(DetectionStatus.Inconclusive, value.Status);
            Assert.Contains("apps/api/package.json", value.Reason);
        }

        Assert.Equal(DetectionStatus.Inconclusive, result.Port.Status);
        Assert.Contains("apps/api/package.json", result.Port.Reason);

        // Its neighbour is unaffected (fixture 38).
        Assert.Equal(UnitRole.Website, Detect(snapshot, "apps/web").Role);
    }

    [Fact]
    public void UnparseableManifest_IsInconclusive_NotAnEmptyPackage()
    {
        var snapshot = SnapshotFixture.Repo("o/r").File("package.json", "{ not json").Build();

        var result = Detect(snapshot, "");

        Assert.Equal(DetectionStatus.Inconclusive, result.Framework.Status);
        Assert.Contains("package.json", result.Framework.Reason);
    }

    [Fact]
    public void AngularJsonListedButNotRead_OutputIsInconclusive_NamingIt()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("package.json", """{"name":"app","dependencies":{"@angular/core":"^18"}}""")
            .Path("angular.json")
            .Unreadable("angular.json", UnreadableReason.TooLarge)
            .Build();

        var result = Detect(snapshot, "");

        AssertDetected(result.Framework, "angular", "package.json");
        Assert.Equal(DetectionStatus.Inconclusive, result.OutputDirectory.Status);
        Assert.Contains("angular.json", result.OutputDirectory.Reason);
    }

    [Fact]
    public void Detect_IsDeterministic()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("package.json", """{"name":"app","scripts":{"build":"next build"},"dependencies":{"next":"14","express":"^4"}}""")
            .Build();

        var a = Detect(snapshot, "");
        var b = Detect(snapshot, "");

        Assert.Equal(a.Framework.Fingerprint(), b.Framework.Fingerprint());
        Assert.Equal(a.BuildCommand.Value, b.BuildCommand.Value);
        Assert.Equal(a.BuildCommand.Fingerprint(), b.BuildCommand.Fingerprint());
    }

    // ---- Release command: Prisma migrations (plan item 2.4) -------------------------------------------

    private static DetectedValue<string>? Release(RepositorySnapshot snapshot, string appRoot)
    {
        var map = WorkspaceMap.Build(snapshot);
        var unit = Assert.Single(map.Units, u => u.AppRoot == appRoot);
        var workspace = Assert.Single(map.Workspaces, w => w.Path == unit.WorkspaceRootPath);
        return NodeFrameworkDetector.ReleaseCommand(unit, workspace, snapshot);
    }

    private const string PrismaServer = """
        {"name":"api","scripts":{"start":"node index.js"},
         "dependencies":{"express":"^4.19.0","@prisma/client":"^5.14.0"},"devDependencies":{"prisma":"^5.14.0"}}
        """;

    [Theory]
    [InlineData("package-lock.json", "npx prisma migrate deploy")]
    [InlineData("pnpm-lock.yaml", "pnpm exec prisma migrate deploy")]
    [InlineData("yarn.lock", "yarn prisma migrate deploy")]
    [InlineData("bun.lockb", "bunx prisma migrate deploy")]
    public void Prisma_WithCommittedMigrations_ReleasesMigrateDeploy_ThroughTheWorkspacesPackageManager(string lockfile, string expected)
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("package.json", PrismaServer)
            .Path(lockfile)
            .Path("prisma/schema.prisma")
            .Path("prisma/migrations/migration_lock.toml")
            .Path("prisma/migrations/20240101000000_init/migration.sql")
            .Build();

        var release = Release(snapshot, "");

        Assert.NotNull(release);
        AssertDetected(release!, expected, "package.json");
        Assert.Contains(release!.Evidence, e => e.Path == "prisma/migrations");
        Assert.Contains(release.Evidence, e => e.Path == "package.json" && e.Fact.Contains("prisma", StringComparison.Ordinal));
    }

    [Fact]
    public void Prisma_WithASchemaPathInPackageJson_ReadsItsMigrationsBesideIt_AndNamesTheSchema()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("package.json", """
                {"name":"api","scripts":{"start":"node index.js"},"prisma":{"schema":"db/schema.prisma"},
                 "dependencies":{"express":"^4","@prisma/client":"^5"}}
                """)
            .Path("package-lock.json")
            .Path("db/schema.prisma")
            .Path("db/migrations/20240101000000_init/migration.sql")
            .Build();

        var release = Release(snapshot, "");

        Assert.NotNull(release);
        AssertDetected(release!, "npx prisma migrate deploy --schema db/schema.prisma", "db/migrations");
    }

    [Fact]
    public void Prisma_WithNoMigrationsDirectory_HasNothingToRelease_AndSaysDbPushIsNotRun()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("package.json", PrismaServer)
            .Path("package-lock.json")
            .Path("prisma/schema.prisma")
            .Build();

        var release = Release(snapshot, "");

        Assert.NotNull(release);
        Assert.Equal(DetectionStatus.NotApplicable, release!.Status);
        Assert.Equal("Prisma has no migrations directory, so there is nothing to apply (db push is not run automatically)", release.Reason);
    }

    [Fact]
    public void Prisma_WhereTheListingWasCutShort_IsInconclusive_NeverNothingToApply()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("package.json", PrismaServer)
            .Path("package-lock.json")
            .Dir("prisma")
            .Truncated("prisma")
            .Build();

        var release = Release(snapshot, "");

        Assert.NotNull(release);
        Assert.Equal(DetectionStatus.Inconclusive, release!.Status);
        Assert.Contains("prisma/migrations", release.Reason);
    }

    [Fact]
    public void WithoutPrisma_NothingIsInferred()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("package.json", """{"name":"api","scripts":{"start":"node index.js"},"dependencies":{"express":"^4"}}""")
            .Path("package-lock.json")
            .Path("prisma/migrations/20240101000000_init/migration.sql")
            .Build();

        Assert.Null(Release(snapshot, ""));
    }

    // ---- Bun as a server runtime (plan item 2.25) ---------------------------------------------------
    // Before 2.25 an Elysia or Hono app with no start script matched nothing: Bun's own idiom is
    // `bun run src/index.ts`, and nothing in the table could start a package without scripts.start.

    private static SnapshotFixture BunPackage(string packageJson, string lockfile = "bun.lockb") =>
        SnapshotFixture.Repo("o/r")
            .File("package.json", packageJson)
            .Path(lockfile)
            .Path("src/index.ts");

    private const string ElysiaNoStart = """
        {"name":"api","module":"src/index.ts","type":"module",
         "scripts":{"dev":"bun run --watch src/index.ts","test":"bun test"},
         "dependencies":{"elysia":"^1.1.0"},"devDependencies":{"bun-types":"latest"}}
        """;

    [Fact]
    public void Elysia_OnBun_WithNoStartScript_RunsItsModuleWithBun()
    {
        var result = Detect(BunPackage(ElysiaNoStart).Build(), "");

        Assert.Equal(UnitRole.Server, result.Role);
        AssertDetected(result.Framework, "elysia", "package.json");
        AssertDetected(result.InstallCommand, "bun install", "bun.lockb");
        AssertDetected(result.StartCommand, "bun run src/index.ts", "package.json");
        Assert.Contains(result.StartCommand.Evidence, e => e.Fact == "package.json module is 'src/index.ts'");
        AssertDefaulted(result.Port, 3000, "package.json");
        Assert.Equal(DetectionStatus.NotApplicable, result.BuildCommand.Status);
        Assert.Null(result.NotDeployedReason);
    }

    [Theory]
    [InlineData("bun.lockb")]
    [InlineData("bun.lock")]
    public void Elysia_WithEitherBunLockfile_SettlesTheBunStart(string lockfile)
    {
        var result = Detect(BunPackage(ElysiaNoStart, lockfile).Build(), "");

        AssertDetected(result.StartCommand, "bun run src/index.ts", "package.json");
    }

    [Fact]
    public void Elysia_WithAStartScript_RunsTheStartScript()
    {
        var result = Detect(BunPackage("""
            {"name":"api","module":"src/index.ts","scripts":{"start":"bun src/index.ts"},
             "dependencies":{"elysia":"^1.1.0"}}
            """).Build(), "");

        Assert.Equal(UnitRole.Server, result.Role);
        AssertDetected(result.Framework, "elysia", "package.json");
        AssertDetected(result.StartCommand, "bun run start", "package.json");
    }

    [Fact]
    public void Hono_OnBun_IsAServer_RunningItsModuleWithBun()
    {
        var result = Detect(BunPackage("""
            {"name":"api","module":"src/index.ts","scripts":{"dev":"bun run --hot src/index.ts"},
             "dependencies":{"hono":"^4.6.0"},"devDependencies":{"@types/bun":"latest"}}
            """, "bun.lock").Build(), "");

        Assert.Equal(UnitRole.Server, result.Role);
        AssertDetected(result.Framework, "hono", "package.json");
        AssertDetected(result.StartCommand, "bun run src/index.ts", "package.json");
        AssertDefaulted(result.Port, 3000, "package.json");
    }

    [Theory]
    [InlineData("wrangler.toml", null)]
    [InlineData("wrangler.json", null)]
    [InlineData("wrangler.jsonc", null)]
    [InlineData(null, "wrangler")]
    [InlineData(null, "@cloudflare/workers-types")]
    public void Hono_AsACloudflareWorker_IsNotDeployed_AndSaysWhy(string? config, string? devDependency)
    {
        var dev = devDependency is null ? "" : $$""","devDependencies":{"{{devDependency}}":"^3"}""";
        var fixture = SnapshotFixture.Repo("o/r")
            .File("package.json", $$"""
                {"name":"worker","scripts":{"dev":"wrangler dev","deploy":"wrangler deploy --minify"},
                 "dependencies":{"hono":"^4.6.0"}{{dev}}}
                """)
            .Path("package-lock.json")
            .Path("src/index.ts");
        if (config is not null)
            fixture = fixture.File(config, "name = \"worker\"");

        var result = Detect(fixture.Build(), "");

        Assert.Null(result.Role);
        Assert.Equal(UnitKind.Application, result.NotDeployedKind);
        Assert.Equal("a Cloudflare Worker; DeployAt does not deploy Workers", result.NotDeployedReason);
    }

    [Fact]
    public void Express_OnBun_WithAStartScript_IsUnchanged()
    {
        var result = Detect(BunPackage("""
            {"name":"api","module":"src/index.ts","scripts":{"start":"bun src/index.ts"},
             "dependencies":{"express":"^4.19.0"}}
            """).Build(), "");

        Assert.Equal(UnitRole.Server, result.Role);
        AssertDetected(result.Framework, "express", "package.json");
        AssertDetected(result.StartCommand, "bun run start", "package.json");
    }

    [Theory]
    [InlineData("module")]
    [InlineData("main")]
    public void APlainBunPackage_WhoseEntryIsCommitted_IsABunServer(string field)
    {
        var result = Detect(BunPackage($$$"""{"name":"api","{{{field}}}":"src/index.ts","devDependencies":{"@types/bun":"latest"}}""").Build(), "");

        Assert.Equal(UnitRole.Server, result.Role);
        AssertDetected(result.Framework, "bun", "bun.lockb");
        AssertDetected(result.StartCommand, "bun run src/index.ts", "package.json");
        Assert.Contains(result.StartCommand.Evidence, e => e.Fact == $"package.json {field} is 'src/index.ts'");
        AssertDefaulted(result.Port, 3000, "package.json");
    }

    [Fact]
    public void ABunPackage_WhoseModuleNamesAMissingFile_IsUndecided()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("package.json", """{"name":"api","module":"src/index.ts","devDependencies":{"@types/bun":"latest"}}""")
            .Path("bun.lockb")
            .Path("src/app.ts")
            .Build();

        var result = Detect(snapshot, "");

        Assert.Null(result.Role);
        Assert.Equal(DetectionStatus.NotApplicable, result.Framework.Status);
        Assert.Equal(DetectionStatus.NotApplicable, result.StartCommand.Status);
    }

    [Fact]
    public void ABunPackage_WhoseModuleTheListingCouldNotShow_IsInconclusive_NotNothing()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("package.json", """{"name":"api","module":"src/index.ts"}""")
            .Path("bun.lockb")
            .Truncated("src")
            .Build();

        var result = Detect(snapshot, "");

        Assert.Null(result.Role);
        Assert.Equal(DetectionStatus.Inconclusive, result.Framework.Status);
        Assert.Contains("src/index.ts", result.Framework.Reason);
    }

    [Fact]
    public void Elysia_WithOnlyTypesBun_AndNoLockfile_HasAnInconclusiveStart()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("package.json", """
                {"name":"api","module":"src/index.ts","dependencies":{"elysia":"^1.1.0"},"devDependencies":{"@types/bun":"latest"}}
                """)
            .Path("src/index.ts")
            .Build();

        var result = Detect(snapshot, "");

        Assert.Equal(UnitRole.Server, result.Role);
        AssertDetected(result.Framework, "elysia", "package.json");
        Assert.Equal(DetectionStatus.Inconclusive, result.StartCommand.Status);
        Assert.Contains("npm", result.StartCommand.Reason);
        Assert.Contains("no bun", result.StartCommand.Reason);
    }

    [Fact]
    public void APlainPackage_WithNoBunLockfile_IsNotABunServer()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("package.json", """{"name":"lib","module":"src/index.ts","devDependencies":{"@types/bun":"latest"}}""")
            .Path("src/index.ts")
            .Build();

        Assert.Null(Detect(snapshot, "").Role);
    }

    [Fact]
    public void AReactWebsite_OnBun_IsStillAWebsite()
    {
        var result = Detect(BunPackage("""
            {"name":"web","module":"src/index.ts","scripts":{"build":"bun build ./src/index.ts --outdir dist"},
             "dependencies":{"react":"^18.3.0","react-dom":"^18.3.0"}}
            """).Build(), "");

        Assert.Equal(UnitRole.Website, result.Role);
        AssertDetected(result.Framework, "react", "package.json");
        Assert.Empty(result.Ambiguities);
    }
}
