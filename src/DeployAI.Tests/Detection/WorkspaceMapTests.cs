using DeployAI.Core.Detection;
using DeployAI.Infrastructure.Detection;

namespace DeployAI.Tests.Detection;

/// <summary>
/// Stage 1 of the detection pipeline (doc 14 §5 Phase 1; research §6.1 steps 3, 5 and 6): workspace
/// roots and units, answered from the snapshot alone before any framework is considered.
///
/// The fixture numbers are research §6.4's. D4 is the incident in
/// <c>docs/research/deployat-current-detection.md</c>: a Turborepo root whose <c>package.json</c> says
/// <c>build: turbo build</c> was taken for a Node server at the repository root, started with
/// <c>npm run dev</c>, while the real website sat in <c>apps/web</c>. The roots differed, so no
/// question was asked and the plan was confidently wrong. Here the workspace root's own manifest is a
/// <see cref="UnitKind.Tooling"/> unit, so nothing downstream can mistake it for an application.
/// </summary>
public class WorkspaceMapTests
{
    private static Unit UnitAt(WorkspaceMapResult result, string appRoot) =>
        Assert.Single(result.Units, u => u.AppRoot == appRoot);

    private static WorkspaceRoot WorkspaceAt(WorkspaceMapResult result, string path) =>
        Assert.Single(result.Workspaces, w => w.Path == path);

    // ---- Node workspaces --------------------------------------------------------------------------

    [Fact]
    public void Fixture2_PnpmTurbo_WebDependsOnUiAndTsconfig_RootIsTooling()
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
                {"name":"web","dependencies":{"next":"14.2.0","ui":"workspace:*"},
                 "devDependencies":{"tsconfig":"workspace:*"}}
                """)
            .File("apps/web/next.config.js", "module.exports = {}")
            .File("packages/ui/package.json", """{"name":"ui","devDependencies":{"tsconfig":"workspace:*"}}""")
            .File("packages/tsconfig/package.json", """{"name":"tsconfig"}""")
            .Build();

        var result = WorkspaceMap.Build(snapshot);

        var ws = Assert.Single(result.Workspaces);
        Assert.Equal("", ws.Path);
        Assert.Equal(Ecosystem.Node, ws.Ecosystem);
        Assert.Equal("pnpm-workspace.yaml", ws.ManifestPath);
        Assert.Equal("pnpm-lock.yaml", ws.LockfilePath);
        Assert.Equal(["apps/*", "packages/*"], ws.MemberGlobs);
        Assert.Equal(["turbo"], ws.Orchestrators);
        Assert.Equal("pnpm", ws.Manager.Value);
        Assert.Equal(DetectionStatus.Detected, ws.Manager.Status);
        var lockEvidence = Assert.Single(ws.Manager.Evidence);
        Assert.Equal("pnpm-lock.yaml", lockEvidence.Path);
        Assert.Equal(EvidenceTiers.OwnManifest, lockEvidence.Tier);

        Assert.Equal(["", "apps/web", "packages/tsconfig", "packages/ui"], result.Units.Select(u => u.AppRoot));

        var web = UnitAt(result, "apps/web");
        Assert.Equal("web", web.Name);
        Assert.Equal(Ecosystem.Node, web.Ecosystem);
        Assert.Equal("apps/web/package.json", web.ManifestPath);
        Assert.Equal("", web.WorkspaceRootPath);
        Assert.Equal(UnitKind.Unknown, web.Kind);
        Assert.Equal(["packages/tsconfig", "packages/ui"], web.DependsOn);
        Assert.True(web.ManifestReadable);
        Assert.False(web.InExampleDirectory);

        Assert.Equal(["packages/tsconfig"], UnitAt(result, "packages/ui").DependsOn);
        Assert.Empty(UnitAt(result, "packages/tsconfig").DependsOn);

        var root = UnitAt(result, "");
        Assert.Equal(UnitKind.Tooling, root.Kind);
        Assert.Equal("monorepo", root.Name);
        Assert.Equal("package.json", root.ManifestPath);
        Assert.Equal("", root.WorkspaceRootPath);

        Assert.Empty(result.InconclusiveReasons);
        Assert.Empty(result.Ambiguities);
    }

    [Fact]
    public void Fixture3_TurboWithThreeApps_EachKeepsItsOwnEdges()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("package.json", """{"name":"acme","private":true,"workspaces":["apps/*","packages/*"]}""")
            .Path("package-lock.json")
            .File("turbo.json", "{}")
            .File("apps/web/package.json", """{"name":"web","dependencies":{"next":"14.2.0","@acme/ui":"*"}}""")
            .File("apps/docs/package.json", """{"name":"docs","dependencies":{"next":"14.2.0","@acme/ui":"^1.0.0"}}""")
            .File("apps/api/package.json", """{"name":"api","dependencies":{"express":"^4.19.0"},"devDependencies":{"@acme/config":"workspace:^"}}""")
            .File("packages/ui/package.json", """{"name":"@acme/ui","peerDependencies":{"react":"^18"}}""")
            .File("packages/config/package.json", """{"name":"@acme/config"}""")
            .Build();

        var result = WorkspaceMap.Build(snapshot);

        var ws = Assert.Single(result.Workspaces);
        Assert.Equal("package.json", ws.ManifestPath);
        Assert.Equal("npm", ws.Manager.Value);
        Assert.Equal(DetectionStatus.Detected, ws.Manager.Status);
        Assert.Equal("package-lock.json", ws.LockfilePath);
        Assert.Equal(["turbo"], ws.Orchestrators);

        Assert.Equal(6, result.Units.Count);
        Assert.Equal(["packages/ui"], UnitAt(result, "apps/web").DependsOn);
        Assert.Equal(["packages/ui"], UnitAt(result, "apps/docs").DependsOn);
        Assert.Equal(["packages/config"], UnitAt(result, "apps/api").DependsOn);
        Assert.All(result.Units.Where(u => u.AppRoot.Length > 0), u => Assert.Equal("", u.WorkspaceRootPath));

        // apps/docs is one of the three deployables: a directory *named* docs is not under docs/.
        Assert.False(UnitAt(result, "apps/docs").InExampleDirectory);
    }

    [Fact]
    public void D4_TurboRootWithBuildScript_IsTooling_NotAnApplicationAtTheRoot()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("package.json", """
                {"name":"turbo-root","private":true,"workspaces":["apps/*"],
                 "scripts":{"build":"turbo build","dev":"turbo dev","start":"turbo start"}}
                """)
            .Path("yarn.lock")
            .File("turbo.json", "{}")
            .File("apps/web/package.json", """{"name":"web","dependencies":{"next":"14.2.0"}}""")
            .Build();

        var result = WorkspaceMap.Build(snapshot);

        // Exactly one unit at the root (the fallback did not add a second, "real" one) and it is tooling.
        var root = UnitAt(result, "");
        Assert.Equal(UnitKind.Tooling, root.Kind);
        Assert.Equal("yarn", WorkspaceAt(result, "").Manager.Value);
        Assert.Equal(UnitKind.Unknown, UnitAt(result, "apps/web").Kind);
        Assert.Single(result.Workspaces);
    }

    [Fact]
    public void Fixture23_IsolatedClientAndServer_AreTwoWorkspacesWithTheirOwnManagers()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("client/package.json", """{"name":"client","dependencies":{"react":"^18"},"devDependencies":{"vite":"^5"}}""")
            .File("client/index.html", "<!doctype html><div id=root></div>")
            .Path("client/package-lock.json")
            .File("server/package.json", """{"name":"server","dependencies":{"express":"^4"}}""")
            .Path("server/yarn.lock")
            .Build();

        var result = WorkspaceMap.Build(snapshot);

        Assert.Equal(["client", "server"], result.Workspaces.Select(w => w.Path));
        var client = WorkspaceAt(result, "client");
        Assert.Equal("npm", client.Manager.Value);
        Assert.Equal("client/package-lock.json", client.LockfilePath);
        Assert.Equal("client/package.json", client.ManifestPath);
        var server = WorkspaceAt(result, "server");
        Assert.Equal("yarn", server.Manager.Value);
        Assert.Equal("server/yarn.lock", server.LockfilePath);

        Assert.Equal(["client", "server"], result.Units.Select(u => u.AppRoot));
        Assert.Equal("client", UnitAt(result, "client").WorkspaceRootPath);
        Assert.Equal("server", UnitAt(result, "server").WorkspaceRootPath);
        Assert.All(result.Units, u => Assert.Equal(Ecosystem.Node, u.Ecosystem));
        Assert.All(result.Units, u => Assert.Equal(UnitKind.Unknown, u.Kind));
    }

    [Fact]
    public void Fixture24_NegationExcludesLegacy_FromTheWorkspace()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("package.json", """{"name":"root","workspaces":["packages/*","!packages/legacy"]}""")
            .Path("package-lock.json")
            .File("packages/a/package.json", """{"name":"a"}""")
            .File("packages/legacy/package.json", """{"name":"legacy"}""")
            .Build();

        var result = WorkspaceMap.Build(snapshot);

        Assert.Equal(["packages/*", "!packages/legacy"], WorkspaceAt(result, "").MemberGlobs);
        Assert.Equal("", UnitAt(result, "packages/a").WorkspaceRootPath);

        // Not a member: it is still a package in the repository, so it stands alone rather than
        // being installed as part of the root workspace.
        Assert.NotEqual("", UnitAt(result, "packages/legacy").WorkspaceRootPath);
        Assert.DoesNotContain(result.Units, u => u.WorkspaceRootPath == "" && u.AppRoot == "packages/legacy");
    }

    [Fact]
    public void Fixture25_YarnBerryFromYarnrc_SaysTheLockfileIsAbsent_InsteadOfDefaultingToNpm()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("package.json", """{"name":"berry","private":true,"workspaces":["packages/*"]}""")
            .File(".yarnrc.yml", "nodeLinker: node-modules\n")
            .File("packages/a/package.json", """{"name":"a"}""")
            .Build();

        var manager = WorkspaceAt(WorkspaceMap.Build(snapshot), "").Manager;

        Assert.Equal("yarn-berry", manager.Value);
        Assert.Equal(DetectionStatus.Detected, manager.Status);
        var evidence = Assert.Single(manager.Evidence);
        Assert.Equal(".yarnrc.yml", evidence.Path);
        Assert.Contains("no lockfile", evidence.Fact, StringComparison.OrdinalIgnoreCase);
        Assert.Null(WorkspaceAt(WorkspaceMap.Build(snapshot), "").LockfilePath);
    }

    [Fact]
    public void YarnLockWithYarnrc_IsYarnBerry()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("package.json", """{"workspaces":["packages/*"]}""")
            .File(".yarnrc.yml", "nodeLinker: pnp\n")
            .Path("yarn.lock")
            .Build();

        var ws = WorkspaceAt(WorkspaceMap.Build(snapshot), "");
        Assert.Equal("yarn-berry", ws.Manager.Value);
        Assert.Equal("yarn.lock", ws.LockfilePath);
    }

    [Theory]
    [InlineData("bun.lock", "bun")]
    [InlineData("bun.lockb", "bun")]
    [InlineData("pnpm-lock.yaml", "pnpm")]
    [InlineData("package-lock.json", "npm")]
    public void Lockfile_NamesTheManager(string lockfile, string manager)
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("package.json", """{"workspaces":["packages/*"]}""")
            .Path(lockfile)
            .Build();

        var ws = WorkspaceAt(WorkspaceMap.Build(snapshot), "");
        Assert.Equal(manager, ws.Manager.Value);
        Assert.Equal(lockfile, ws.LockfilePath);
    }

    [Theory]
    [InlineData("pnpm@9.1.0+sha512.abc", "pnpm")]
    [InlineData("yarn@1.22.19", "yarn")]
    [InlineData("yarn@4.1.0", "yarn-berry")]
    [InlineData("bun@1.1.0", "bun")]
    public void PackageManagerField_BeatsTheLockfile(string field, string manager)
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("package.json", $$"""{"packageManager":"{{field}}","workspaces":["packages/*"]}""")
            .Path("package-lock.json")
            .Build();

        var ws = WorkspaceAt(WorkspaceMap.Build(snapshot), "");
        Assert.Equal(manager, ws.Manager.Value);
        Assert.Equal(DetectionStatus.Detected, ws.Manager.Status);
        Assert.Contains(ws.Manager.Evidence, e => e.Path == "package.json" && e.Tier == EvidenceTiers.ExplicitConfig);
        Assert.Equal("package-lock.json", ws.LockfilePath);
    }

    [Fact]
    public void NoLockfileAndNoPackageManager_DefaultsToNpm_AndSaysWhy()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("package.json", """{"workspaces":["packages/*"]}""")
            .File("packages/a/package.json", """{"name":"a"}""")
            .Build();

        var manager = WorkspaceAt(WorkspaceMap.Build(snapshot), "").Manager;

        Assert.Equal("npm", manager.Value);
        Assert.Equal(DetectionStatus.Defaulted, manager.Status);
        Assert.Equal("no lockfile or packageManager field", manager.Reason);
    }

    [Fact]
    public void YarnClassicObjectForm_ReadsPackages()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("package.json", """{"workspaces":{"packages":["packages/*"],"nohoist":["**/react-native"]}}""")
            .Path("yarn.lock")
            .File("packages/a/package.json", """{"name":"a"}""")
            .Build();

        var result = WorkspaceMap.Build(snapshot);

        Assert.Equal(["packages/*"], WorkspaceAt(result, "").MemberGlobs);
        Assert.Equal("", UnitAt(result, "packages/a").WorkspaceRootPath);
    }

    [Fact]
    public void Fixture26_DoubleStarFindsAnAppThreeLevelsDown_AndSkipsNodeModules()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("package.json", """{"name":"root","private":true}""")
            .File("pnpm-workspace.yaml", "packages:\n  - apps/**\n")
            .Path("pnpm-lock.yaml")
            .File("apps/web/package.json", """{"name":"web"}""")
            .File("apps/marketing/site/package.json", """{"name":"site"}""")
            .File("apps/web/node_modules/left-pad/package.json", """{"name":"left-pad"}""")
            .Build();

        var result = WorkspaceMap.Build(snapshot);

        Assert.Equal(["", "apps/marketing/site", "apps/web"], result.Units.Select(u => u.AppRoot));
        Assert.Equal("", UnitAt(result, "apps/marketing/site").WorkspaceRootPath);
        Assert.DoesNotContain(result.Units, u => u.AppRoot.Contains("node_modules"));
        Assert.DoesNotContain(result.Workspaces, w => w.Path.Contains("node_modules"));
    }

    [Fact]
    public void Fixture27_LernaWithoutPackages_DefaultsToPackagesStar()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("package.json", """{"name":"legacy-lerna","private":true,"devDependencies":{"lerna":"^3.22.0"}}""")
            .File("lerna.json", """{"version":"independent"}""")
            .Path("yarn.lock")
            .File("packages/a/package.json", """{"name":"a","dependencies":{"b":"^1.0.0"}}""")
            .File("packages/b/package.json", """{"name":"b"}""")
            .Build();

        var result = WorkspaceMap.Build(snapshot);

        var ws = Assert.Single(result.Workspaces);
        Assert.Equal("lerna.json", ws.ManifestPath);
        Assert.Equal(["packages/*"], ws.MemberGlobs);
        Assert.Equal(["lerna"], ws.Orchestrators);
        Assert.Equal("yarn", ws.Manager.Value);
        Assert.Equal(["packages/b"], UnitAt(result, "packages/a").DependsOn);
        Assert.Equal(UnitKind.Tooling, UnitAt(result, "").Kind);
    }

    [Fact]
    public void Fixture28_RushJsonWithComments_ListsProjectFolders()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("rush.json", """
                // This is the main configuration file for Rush.
                {
                  "$schema": "https://developer.microsoft.com/json-schemas/rush/v5/rush.schema.json",
                  "rushVersion": "5.112.0",
                  /* Rush installs with pnpm. */
                  "pnpmVersion": "8.15.0",
                  "projects": [
                    { "packageName": "web", "projectFolder": "apps/web" },
                    { "packageName": "lib", "projectFolder": "libraries/lib", },
                  ],
                }
                """)
            .File("apps/web/package.json", """{"name":"web","dependencies":{"lib":"workspace:*"}}""")
            .File("libraries/lib/package.json", """{"name":"lib"}""")
            .Build();

        var result = WorkspaceMap.Build(snapshot);

        var ws = Assert.Single(result.Workspaces);
        Assert.Equal("", ws.Path);
        Assert.Equal("rush.json", ws.ManifestPath);
        Assert.Equal(["apps/web", "libraries/lib"], ws.MemberGlobs);
        Assert.Equal(["rush"], ws.Orchestrators);
        Assert.Equal("pnpm", ws.Manager.Value);
        Assert.Contains(ws.Manager.Evidence, e => e.Path == "rush.json" && e.Tier == EvidenceTiers.ExplicitConfig);

        // No package.json at the root, so no root unit.
        Assert.Equal(["apps/web", "libraries/lib"], result.Units.Select(u => u.AppRoot));
        Assert.Equal(["libraries/lib"], UnitAt(result, "apps/web").DependsOn);
        Assert.Empty(result.InconclusiveReasons);
    }

    [Fact]
    public void Fixture29_AppFourLevelsDeep_IsFound()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("package.json", """{"name":"root","workspaces":["code/**"]}""")
            .Path("package-lock.json")
            .File("code/platform/apps/web/package.json", """{"name":"web"}""")
            .Build();

        var result = WorkspaceMap.Build(snapshot);

        var web = UnitAt(result, "code/platform/apps/web");
        Assert.Equal("", web.WorkspaceRootPath);
        Assert.Equal("code/platform/apps/web/package.json", web.ManifestPath);
    }

    // ---- Single-manifest fallback -----------------------------------------------------------------

    [Fact]
    public void Fixture30_StarterTemplate_ExamplesAreFlagged_TheRealAppIsNot()
    {
        var fixture = SnapshotFixture.Repo("o/r")
            .File("package.json", """{"name":"starter","dependencies":{"next":"14.2.0"}}""")
            .Path("package-lock.json");
        for (var i = 1; i <= 20; i++)
            fixture.File($"examples/ex{i:00}/package.json", $$"""{"name":"example-{{i}}"}""");

        var result = WorkspaceMap.Build(fixture.Build());

        Assert.Equal(21, result.Units.Count);
        Assert.False(UnitAt(result, "").InExampleDirectory);
        Assert.Equal(20, result.Units.Count(u => u.InExampleDirectory));
        Assert.All(result.Units.Where(u => u.AppRoot.StartsWith("examples/", StringComparison.Ordinal)),
            u => Assert.True(u.InExampleDirectory));
        Assert.Empty(result.Ambiguities);
    }

    [Theory]
    [InlineData("templates/basic")]
    [InlineData("fixtures/app")]
    [InlineData("tests/e2e/app")]
    [InlineData("test-apps/a")]
    [InlineData("docs/site")]
    public void UnitsUnderExampleStyleDirectories_AreFlagged(string appRoot)
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File($"{appRoot}/package.json", """{"name":"x"}""")
            .Build();

        Assert.True(UnitAt(WorkspaceMap.Build(snapshot), appRoot).InExampleDirectory);
    }

    [Fact]
    public void Fixture22_NoManifestStaticSite_IsOneStaticUnit()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("index.html", "<!doctype html><title>hi</title>")
            .File("about/index.html", "<!doctype html><title>about</title>")
            .Path("css/site.css")
            .Path("img/logo.png")
            .Build();

        var result = WorkspaceMap.Build(snapshot);

        var unit = Assert.Single(result.Units);
        Assert.Equal("", unit.AppRoot);
        Assert.Equal(Ecosystem.Static, unit.Ecosystem);
        Assert.Equal("index.html", unit.ManifestPath);
        var ws = Assert.Single(result.Workspaces);
        Assert.Equal(Ecosystem.Static, ws.Ecosystem);
        Assert.Equal(DetectionStatus.NotApplicable, ws.Manager.Status);
    }

    [Fact]
    public void IndexHtmlBesideOrBelowAManifest_IsNotAStaticSite()
    {
        // A Vite app keeps index.html beside package.json; an Angular app keeps it in src/.
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("package.json", """{"name":"spa","devDependencies":{"vite":"^5"}}""")
            .File("index.html", "<!doctype html>")
            .File("src/index.html", "<!doctype html>")
            .Path("package-lock.json")
            .Build();

        var unit = Assert.Single(WorkspaceMap.Build(snapshot).Units);
        Assert.Equal(Ecosystem.Node, unit.Ecosystem);
    }

    [Fact]
    public void PythonGoAndRust_EachBecomeOneUnit()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("api/pyproject.toml", "[project]\nname = \"acme-api\"\nversion = \"0.1.0\"\n")
            .File("api/requirements.txt", "fastapi==0.110.0\n")
            .File("worker/go.mod", "module github.com/acme/worker\n\ngo 1.22\n")
            .File("cli/Cargo.toml", "[package]\nname = \"acme-cli\"\nversion = \"0.1.0\"\n\n[dependencies]\nclap = \"4\"\n")
            .Build();

        var result = WorkspaceMap.Build(snapshot);

        Assert.Equal(["api", "cli", "worker"], result.Units.Select(u => u.AppRoot));

        var api = UnitAt(result, "api");
        Assert.Equal(Ecosystem.Python, api.Ecosystem);
        Assert.Equal("api/pyproject.toml", api.ManifestPath);
        Assert.Equal("acme-api", api.Name);

        var worker = UnitAt(result, "worker");
        Assert.Equal(Ecosystem.Go, worker.Ecosystem);
        Assert.Equal("worker/go.mod", worker.ManifestPath);
        Assert.Equal("github.com/acme/worker", worker.Name);

        var cli = UnitAt(result, "cli");
        Assert.Equal(Ecosystem.Rust, cli.Ecosystem);
        Assert.Equal("cli/Cargo.toml", cli.ManifestPath);
        Assert.Equal("acme-cli", cli.Name);

        Assert.Equal(["api", "cli", "worker"], result.Workspaces.Select(w => w.Path));
        Assert.All(result.Units, u => Assert.Equal(u.AppRoot, u.WorkspaceRootPath));
        Assert.All(result.Workspaces, w => Assert.NotEqual(DetectionStatus.Inconclusive, w.Manager.Status));
    }

    [Fact]
    public void RequirementsTxtAlone_IsAPythonUnit()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("requirements.txt", "flask\n")
            .File("app.py", "from flask import Flask\n")
            .Build();

        var unit = Assert.Single(WorkspaceMap.Build(snapshot).Units);
        Assert.Equal(Ecosystem.Python, unit.Ecosystem);
        Assert.Equal("requirements.txt", unit.ManifestPath);
        Assert.Equal("", unit.AppRoot);
    }

    [Fact]
    public void DotNetProjects_AreOneUnitPerProjectFile_WithTheirReferencesAsEdges()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("src/Api/Api.csproj", """
                <Project Sdk="Microsoft.NET.Sdk.Web">
                  <ItemGroup><ProjectReference Include="..\Domain\Domain.csproj" /></ItemGroup>
                </Project>
                """)
            .File("src/Domain/Domain.csproj", """<Project Sdk="Microsoft.NET.Sdk"></Project>""")
            .File("src/Fs/Lib.fsproj", """<Project Sdk="Microsoft.NET.Sdk"></Project>""")
            .Path("src/Api/obj/Api.csproj.nuget.g.props")
            .Build();

        var result = WorkspaceMap.Build(snapshot);

        Assert.Equal(["src/Api", "src/Domain", "src/Fs"], result.Units.Select(u => u.AppRoot));
        Assert.All(result.Units, u => Assert.Equal(Ecosystem.DotNet, u.Ecosystem));
        // Plan item 1.9: the .NET mapper turns ProjectReference into an edge, as package names are for Node.
        Assert.Equal(["src/Domain"], UnitAt(result, "src/Api").DependsOn);
        Assert.Empty(UnitAt(result, "src/Domain").DependsOn);
        Assert.Equal("src/Api/Api.csproj", UnitAt(result, "src/Api").ManifestPath);
        Assert.Equal("Api", UnitAt(result, "src/Api").Name);
        Assert.Equal("src/Fs/Lib.fsproj", UnitAt(result, "src/Fs").ManifestPath);
    }

    [Theory]
    [InlineData("composer.json", Ecosystem.Php)]
    [InlineData("Gemfile", Ecosystem.Ruby)]
    public void PhpAndRubyManifests_AreUnits(string manifest, Ecosystem ecosystem)
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File($"site/{manifest}", manifest.EndsWith(".json") ? """{"name":"acme/site"}""" : "source 'https://rubygems.org'\n")
            .Build();

        var unit = Assert.Single(WorkspaceMap.Build(snapshot).Units);
        Assert.Equal(ecosystem, unit.Ecosystem);
        Assert.Equal($"site/{manifest}", unit.ManifestPath);
    }

    [Theory]
    [InlineData("pom.xml", "maven")]
    [InlineData("build.gradle", "gradle")]
    [InlineData("build.gradle.kts", "gradle")]
    public void JvmBuildFiles_AreJavaUnits_WithTheirBuildTool(string manifest, string manager)
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File($"api/{manifest}", manifest == "pom.xml" ? "<project><artifactId>api</artifactId></project>" : "plugins { id 'java' }\n")
            .Build();

        var map = WorkspaceMap.Build(snapshot);

        var unit = Assert.Single(map.Units);
        Assert.Equal(Ecosystem.Java, unit.Ecosystem);
        Assert.Equal($"api/{manifest}", unit.ManifestPath);
        Assert.Equal("api", unit.AppRoot);
        Assert.Equal(manager, Assert.Single(map.Workspaces, w => w.Path == "api").Manager.Value);
    }

    [Fact]
    public void APomAndAGradleBuildInOneDirectory_AreOneUnit_TheMavenOne()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("pom.xml", "<project><artifactId>demo</artifactId></project>")
            .File("build.gradle", "plugins { id 'java' }\n")
            .File("settings.gradle", "rootProject.name = 'demo'\n")
            .Build();

        var unit = Assert.Single(WorkspaceMap.Build(snapshot).Units);
        Assert.Equal("pom.xml", unit.ManifestPath);
        Assert.Equal(Ecosystem.Java, unit.Ecosystem);
    }

    [Fact]
    public void APomsName_IsItsOwnArtifactId_NotItsParents()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("pom.xml", """
                <project xmlns="http://maven.apache.org/POM/4.0.0">
                  <parent><groupId>org.springframework.boot</groupId><artifactId>spring-boot-starter-parent</artifactId></parent>
                  <groupId>com.acme</groupId>
                  <artifactId>shop-api</artifactId>
                </project>
                """)
            .Build();

        Assert.Equal("shop-api", Assert.Single(WorkspaceMap.Build(snapshot).Units).Name);
    }

    [Fact]
    public void ASettingsGradleAlone_IsNeverAUnit_AndAStaticSiteBelowABuildFileIsNotASite()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("settings.gradle", "rootProject.name = 'demo'\n")
            .File("tools/build.gradle", "plugins { id 'java' }\n")
            .Path("tools/src/main/resources/static/index.html")
            .Build();

        var unit = Assert.Single(WorkspaceMap.Build(snapshot).Units);
        Assert.Equal("tools/build.gradle", unit.ManifestPath);
    }

    // ---- Absences that must say which absence they are -------------------------------------------

    [Fact]
    public void Fixture32_TruncatedSubtree_IsNamed_AndTheUnitsSeenAreKept()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("package.json", """{"name":"root","workspaces":["apps/*"]}""")
            .Path("package-lock.json")
            .File("apps/web/package.json", """{"name":"web"}""")
            .Truncated("apps")
            .Build();

        var result = WorkspaceMap.Build(snapshot);

        Assert.Contains(result.InconclusiveReasons, r => r.Contains("'apps'", StringComparison.Ordinal));
        Assert.Equal("", UnitAt(result, "apps/web").WorkspaceRootPath);
        Assert.NotEmpty(result.Units);
    }

    [Fact]
    public void WholeTreeTruncated_SaysSo()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("package.json", """{"name":"app"}""")
            .Truncated()
            .Build();

        var result = WorkspaceMap.Build(snapshot);

        Assert.NotEmpty(result.InconclusiveReasons);
        Assert.Single(result.Units);
    }

    [Fact]
    public void Submodule_IsNamed()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("package.json", """{"name":"app"}""")
            .Submodule("libs/shared")
            .Build();

        var result = WorkspaceMap.Build(snapshot);

        Assert.Contains(result.InconclusiveReasons, r => r.Contains("'libs/shared'", StringComparison.Ordinal));
    }

    [Fact]
    public void Fixture38_UnreadableMemberManifest_KeepsTheUnit_AndNamesThePath()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("package.json", """{"name":"root","workspaces":["apps/*"]}""")
            .Path("package-lock.json")
            .File("apps/web/package.json", """{"name":"web","dependencies":{"next":"14"}}""")
            .Path("apps/api/package.json")
            .Unreadable("apps/api/package.json", UnreadableReason.ReadFailed, "403 Forbidden")
            .Build();

        var result = WorkspaceMap.Build(snapshot);

        var api = UnitAt(result, "apps/api");
        Assert.False(api.ManifestReadable);
        Assert.Equal("", api.WorkspaceRootPath);
        Assert.Null(api.Name);
        Assert.Contains(result.InconclusiveReasons, r => r.Contains("'apps/api/package.json'", StringComparison.Ordinal));

        var web = UnitAt(result, "apps/web");
        Assert.True(web.ManifestReadable);
        Assert.Equal("web", web.Name);
    }

    [Fact]
    public void Fixture38_UnreadableStandaloneManifest_StillYieldsAUnit()
    {
        // Recorded as unreadable and never listed in the tree: still a manifest DeployAI knows exists.
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("client/package.json", """{"name":"client"}""")
            .Path("client/package-lock.json")
            .Unreadable("server/go.mod", UnreadableReason.ReadBudgetExceeded)
            .Build();

        var result = WorkspaceMap.Build(snapshot);

        var server = UnitAt(result, "server");
        Assert.Equal(Ecosystem.Go, server.Ecosystem);
        Assert.False(server.ManifestReadable);
        Assert.Contains(result.InconclusiveReasons, r => r.Contains("'server/go.mod'", StringComparison.Ordinal));
        Assert.True(UnitAt(result, "client").ManifestReadable);
    }

    [Fact]
    public void UnparseablePackageJson_IsKept_AsUnreadable()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("package.json", "{ this is not json")
            .Build();

        var result = WorkspaceMap.Build(snapshot);

        Assert.False(Assert.Single(result.Units).ManifestReadable);
        Assert.Contains(result.InconclusiveReasons, r => r.Contains("'package.json'", StringComparison.Ordinal));
    }

    [Fact]
    public void ASnapshotWithNothingInIt_HasNoUnits_AndNoInventedReasons()
    {
        var result = WorkspaceMap.Build(SnapshotFixture.Repo("o/r").File("README.md", "# hi").Build());

        Assert.Empty(result.Units);
        Assert.Empty(result.Workspaces);
        Assert.Empty(result.InconclusiveReasons);
    }

    [Fact]
    public void Build_IsDeterministic()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("package.json", """{"workspaces":["apps/*","packages/*"]}""")
            .File("packages/z/package.json", """{"name":"z"}""")
            .File("apps/b/package.json", """{"name":"b","dependencies":{"z":"*","a":"*"}}""")
            .File("apps/a/package.json", """{"name":"a"}""")
            .Build();

        var first = WorkspaceMap.Build(snapshot);
        var second = WorkspaceMap.Build(snapshot);

        Assert.Equal(first.Units.Select(u => u.AppRoot), second.Units.Select(u => u.AppRoot));
        Assert.Equal(["", "apps/a", "apps/b", "packages/z"], first.Units.Select(u => u.AppRoot));
        Assert.Equal(["apps/a", "packages/z"], UnitAt(first, "apps/b").DependsOn);
    }

    // ---- Review findings on plan item 1.5 ---------------------------------------------------------

    /// <summary>
    /// D4 in reverse. pnpm 10 keeps settings such as <c>onlyBuiltDependencies</c> in
    /// <c>pnpm-workspace.yaml</c>, and <c>pnpm approve-builds</c> writes them there, so an ordinary
    /// single-app repository carries one with no <c>packages:</c>. Calling its root Tooling would make
    /// the only application in the repository non-deployable.
    /// </summary>
    [Fact]
    public void SettingsOnlyPnpmWorkspace_DeclaresNoMembers_SoTheSingleAppIsNotTooling()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("package.json", """{"name":"shop","scripts":{"build":"next build","start":"next start"},"dependencies":{"next":"15.0.0"}}""")
            .File("pnpm-workspace.yaml", "onlyBuiltDependencies:\n  - esbuild\n  - sharp\n")
            .Path("pnpm-lock.yaml")
            .File("next.config.js", "module.exports = {}")
            .Build();

        var result = WorkspaceMap.Build(snapshot);

        var unit = Assert.Single(result.Units);
        Assert.Equal("", unit.AppRoot);
        Assert.Equal(UnitKind.Unknown, unit.Kind);
        Assert.Equal("shop", unit.Name);
        var ws = Assert.Single(result.Workspaces);
        Assert.Equal("pnpm", ws.Manager.Value);
        Assert.Equal("pnpm-lock.yaml", ws.LockfilePath);
    }

    [Fact]
    public void EmptyWorkspacesArray_DeclaresNoMembers_SoTheAppIsNotTooling()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("package.json", """{"name":"api","workspaces":[],"scripts":{"start":"node server.js"},"dependencies":{"express":"^4"}}""")
            .Path("package-lock.json")
            .Build();

        var unit = Assert.Single(WorkspaceMap.Build(snapshot).Units);
        Assert.Equal("", unit.AppRoot);
        Assert.Equal(UnitKind.Unknown, unit.Kind);
    }

    [Fact]
    public void WorkspaceThatListsItsOwnRoot_HasOneRootUnit_AndItIsNotTooling()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("package.json", """{"name":"app","dependencies":{"express":"^4","lib":"workspace:*"}}""")
            .File("pnpm-workspace.yaml", "packages:\n  - '.'\n  - 'packages/*'\n")
            .Path("pnpm-lock.yaml")
            .File("packages/lib/package.json", """{"name":"lib"}""")
            .Build();

        var result = WorkspaceMap.Build(snapshot);

        var root = UnitAt(result, "");
        Assert.Equal(UnitKind.Unknown, root.Kind);
        Assert.Equal(["packages/lib"], root.DependsOn);
        Assert.Equal("", UnitAt(result, "packages/lib").WorkspaceRootPath);
    }

    [Fact]
    public void PackageTheGlobsDoNotCover_TakesTheEnclosingLockfile_InsteadOfAFalseNoLockfileDefault()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("package.json", """{"name":"root","workspaces":["packages/*","!packages/legacy"]}""")
            .Path("yarn.lock")
            .File("packages/a/package.json", """{"name":"a"}""")
            .File("packages/legacy/package.json", """{"name":"legacy"}""")
            .Build();

        var legacy = WorkspaceAt(WorkspaceMap.Build(snapshot), "packages/legacy");

        Assert.Equal("yarn", legacy.Manager.Value);
        Assert.Equal(DetectionStatus.Detected, legacy.Manager.Status);
        Assert.True(legacy.Manager.Confidence < 0.9);
        var evidence = Assert.Single(legacy.Manager.Evidence);
        Assert.Equal("yarn.lock", evidence.Path);
        Assert.True(evidence.Tier < EvidenceTiers.OwnManifest);
        Assert.Null(legacy.LockfilePath);
    }

    [Fact]
    public void UnreadableRootManifestBesideTurbo_SaysTheWorkspaceMembersAreUnknown()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .Path("package.json")
            .Unreadable("package.json", UnreadableReason.ReadFailed, "502 Bad Gateway")
            .File("turbo.json", "{}")
            .Path("pnpm-lock.yaml")
            .File("apps/web/package.json", """{"name":"web","dependencies":{"next":"14"}}""")
            .Build();

        var result = WorkspaceMap.Build(snapshot);

        Assert.Contains(result.InconclusiveReasons, r =>
            r.Contains("'package.json'", StringComparison.Ordinal)
            && r.Contains("turbo", StringComparison.Ordinal)
            && r.Contains("members", StringComparison.Ordinal));
        Assert.Equal("pnpm", WorkspaceAt(result, "apps/web").Manager.Value);
        Assert.False(UnitAt(result, "").ManifestReadable);
    }

    [Fact]
    public void PythonUnit_WithAnUnreadablePyproject_ButARequirementsFileRead_IsReadable()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .Path("pyproject.toml")
            .Unreadable("pyproject.toml", UnreadableReason.TooLarge)
            .File("requirements.txt", "fastapi\n")
            .Build();

        var result = WorkspaceMap.Build(snapshot);

        var unit = Assert.Single(result.Units);
        Assert.Equal(Ecosystem.Python, unit.Ecosystem);
        Assert.Equal("pyproject.toml", unit.ManifestPath);
        Assert.True(unit.ManifestReadable);
        Assert.Contains(result.InconclusiveReasons, r => r.Contains("'pyproject.toml'", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("testimonials/api")]
    [InlineData("testnet/node")]
    [InlineData("testing-library/app")]
    public void DirectoriesThatOnlyStartWithTest_AreNotExampleDirectories(string appRoot)
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File($"{appRoot}/package.json", """{"name":"x"}""")
            .Build();

        Assert.False(UnitAt(WorkspaceMap.Build(snapshot), appRoot).InExampleDirectory);
    }

    [Theory]
    [InlineData("test/app")]
    [InlineData("testing/app")]
    [InlineData("__tests__/app")]
    [InlineData("test_apps/app")]
    public void TestDirectories_AreExampleDirectories(string appRoot)
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File($"{appRoot}/package.json", """{"name":"x"}""")
            .Build();

        Assert.True(UnitAt(WorkspaceMap.Build(snapshot), appRoot).InExampleDirectory);
    }

    [Fact]
    public void UnrecognisedPackageManagerField_IsNotPutOnTheWire_AndSaysWhatItRead()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("package.json", """{"name":"x","packageManager":"deno@2.1.0"}""")
            .Build();

        var manager = WorkspaceAt(WorkspaceMap.Build(snapshot), "").Manager;

        Assert.Equal(DetectionStatus.Inconclusive, manager.Status);
        Assert.Null(manager.Value);
        Assert.Contains("deno@2.1.0", manager.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void UnrecognisedPackageManagerField_FallsBackToTheLockfile()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("package.json", """{"name":"x","packageManager":"cnpm@9.0.0"}""")
            .Path("package-lock.json")
            .Build();

        var manager = WorkspaceAt(WorkspaceMap.Build(snapshot), "").Manager;

        Assert.Equal("npm", manager.Value);
        Assert.Equal(DetectionStatus.Detected, manager.Status);
        Assert.Equal("package-lock.json", Assert.Single(manager.Evidence).Path);
    }

    // ---- Python (uv) workspaces (plan item 1.37) ------------------------------------------------

    [Fact]
    public void Fixture16_AUvWorkspace_IsOneWorkspaceRoot_WhoseMembersAreClaimedBeforeTheFallback()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("pyproject.toml", """
                [tool.uv.workspace]
                members = ["packages/*"]
                exclude = ["packages/legacy"]

                [tool.uv.sources]
                core = { workspace = true }
                """)
            .Path("uv.lock", 300_000)
            .File("packages/api/pyproject.toml", "[project]\nname = \"api\"\ndependencies = [\n  \"fastapi\",\n  \"core>=0.1\",\n]\n")
            .File("packages/core/pyproject.toml", "[project]\nname = \"core\"\n")
            .File("packages/legacy/pyproject.toml", "[project]\nname = \"legacy\"\n")
            .Build();

        var result = WorkspaceMap.Build(snapshot);

        var workspace = WorkspaceAt(result, "");
        Assert.Equal(Ecosystem.Python, workspace.Ecosystem);
        Assert.Equal(PackageManagerNames.Uv, workspace.Manager.Value);
        Assert.Equal(DetectionStatus.Detected, workspace.Manager.Status);
        Assert.Contains(workspace.Manager.Evidence!, e => e.Path == "pyproject.toml" && e.Fact.Contains("[tool.uv.workspace]"));
        Assert.Equal("pyproject.toml", workspace.ManifestPath);
        Assert.Equal("uv.lock", workspace.LockfilePath);
        Assert.Equal(["packages/*"], workspace.MemberGlobs);

        var root = UnitAt(result, "");
        Assert.Equal(UnitKind.Tooling, root.Kind);
        var api = UnitAt(result, "packages/api");
        Assert.Equal("", api.WorkspaceRootPath);
        Assert.Equal(UnitKind.Unknown, api.Kind);
        Assert.Equal(["packages/core"], api.DependsOn);
        Assert.Equal("", UnitAt(result, "packages/core").WorkspaceRootPath);

        // The excluded member falls to the fallback: a workspace of its own, not a member.
        Assert.Equal("packages/legacy", UnitAt(result, "packages/legacy").WorkspaceRootPath);
        Assert.Equal(["", "packages/legacy"], result.Workspaces.Select(w => w.Path));
    }

    [Fact]
    public void AUvWorkspaceRoot_WithItsOwnProjectTable_IsNotTooling()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("pyproject.toml", "[project]\nname = \"app\"\ndependencies = [\"fastapi\"]\n\n[tool.uv.workspace]\nmembers = [\"libs/*\"]\n")
            .File("libs/core/pyproject.toml", "[project]\nname = \"core\"\n")
            .Build();

        var result = WorkspaceMap.Build(snapshot);

        Assert.Equal(UnitKind.Unknown, UnitAt(result, "").Kind);
        Assert.Equal("", UnitAt(result, "libs/core").WorkspaceRootPath);
        Assert.Equal(PackageManagerNames.Uv, WorkspaceAt(result, "").Manager.Value);
    }

    [Fact]
    public void AnUnreadableRootPyproject_AbovePythonPackages_IsAReason_NotAThrow()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .Path("pyproject.toml")
            .Unreadable("pyproject.toml", UnreadableReason.ReadFailed, "502")
            .File("packages/api/pyproject.toml", "[project]\nname = \"api\"\n")
            .Build();

        var result = WorkspaceMap.Build(snapshot);

        Assert.Contains(result.InconclusiveReasons, r => r.Contains("'pyproject.toml'") && r.Contains("uv workspace"));
        Assert.Equal(["", "packages/api"], result.Units.Select(u => u.AppRoot));
    }

    [Fact]
    public void TheUvMapper_RunsAfterDotnet_AndBeforeTheFallback()
    {
        var mappers = WorkspaceMap.DefaultMappers.Select(m => m.GetType()).ToList();

        var python = mappers.IndexOf(typeof(DeployAI.Infrastructure.Detection.Python.PythonWorkspaceMapper));
        Assert.True(python > mappers.IndexOf(typeof(DeployAI.Infrastructure.Detection.Dotnet.DotnetWorkspaceMapper)));
        Assert.True(python < mappers.IndexOf(typeof(ManifestFallback)));
    }

    /// <summary>
    /// Plan item 1.40. The SPA mapper must run before the Node mapper and the fallback, or
    /// <c>ClientApp/package.json</c> is claimed as a Node unit of its own first (fixture 10); the Go and
    /// Cargo mappers must run before the fallback, or each workspace member is a workspace of itself.
    /// </summary>
    [Fact]
    public void DefaultMappers_RunInTheOrderThatDecidesWhoClaimsEachManifest()
    {
        Assert.Equal(
            [
                typeof(DeployAI.Infrastructure.Detection.Dotnet.DotnetSpaClientMapper),
                typeof(NodeWorkspaceMapper),
                typeof(DeployAI.Infrastructure.Detection.Dotnet.DotnetWorkspaceMapper),
                typeof(DeployAI.Infrastructure.Detection.Python.PythonWorkspaceMapper),
                typeof(DeployAI.Infrastructure.Detection.Go.GoWorkspaceMapper),
                typeof(DeployAI.Infrastructure.Detection.Rust.CargoWorkspaceMapper),
                typeof(DeployAI.Infrastructure.Detection.Java.JvmWorkspaceMapper),
                typeof(ManifestFallback),
            ],
            WorkspaceMap.DefaultMappers.Select(m => m.GetType()));
    }

    [Fact]
    public void AGoWorkMember_IsClaimedByTheGoMapper_NotMadeAWorkspaceOfItsOwnByTheFallback()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("go.work", "go 1.22\n\nuse ./api\n")
            .File("api/go.mod", "module github.com/acme/api\n\ngo 1.22\n")
            .Path("api/main.go")
            .Build();

        var result = WorkspaceMap.Build(snapshot);

        var api = Assert.Single(result.Units);
        Assert.Equal("api", api.AppRoot);
        Assert.Equal(RepositoryPath.Root, api.WorkspaceRootPath);
        Assert.Equal([RepositoryPath.Root], result.Workspaces.Select(w => w.Path));
    }

    [Fact]
    public void ACargoWorkspaceMember_IsClaimedByTheCargoMapper_NotMadeAWorkspaceOfItsOwnByTheFallback()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("Cargo.toml", "[workspace]\nmembers = [\"api\"]\n")
            .File("api/Cargo.toml", "[package]\nname = \"api\"\nversion = \"0.1.0\"\n")
            .Build();

        var result = WorkspaceMap.Build(snapshot);

        Assert.Equal(["", "api"], result.Units.Select(u => u.AppRoot));
        Assert.All(result.Units, u => Assert.Equal(RepositoryPath.Root, u.WorkspaceRootPath));
        Assert.Equal([RepositoryPath.Root], result.Workspaces.Select(w => w.Path));
    }

    /// <summary>
    /// Plan item 2.27. A Maven reactor builds its modules from the root: mapped by the fallback, each module
    /// was a workspace of its own directory, where neither the reactor nor its sibling modules exist.
    /// </summary>
    [Fact]
    public void AMavenAggregatorsModules_AreMembersOfOneWorkspaceAtTheRoot()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("pom.xml", "<project><artifactId>shop</artifactId><version>1.0</version><packaging>pom</packaging>"
                             + "<modules><module>api</module><module>libs/core</module></modules></project>")
            .File("api/pom.xml", "<project><artifactId>shop-api</artifactId></project>")
            .File("libs/core/pom.xml", "<project><artifactId>shop-core</artifactId></project>")
            .Build();

        var result = WorkspaceMap.Build(snapshot);

        Assert.Equal(["", "api", "libs/core"], result.Units.Select(u => u.AppRoot));
        Assert.Equal(["shop", "shop-api", "shop-core"], result.Units.Select(u => u.Name));
        Assert.All(result.Units, u => Assert.Equal(RepositoryPath.Root, u.WorkspaceRootPath));
        Assert.All(result.Units, u => Assert.Equal(Ecosystem.Java, u.Ecosystem));
        var workspace = Assert.Single(result.Workspaces);
        Assert.Equal(RepositoryPath.Root, workspace.Path);
        Assert.Equal(["api", "libs/core"], workspace.MemberGlobs);
        Assert.Empty(result.InconclusiveReasons);
    }

    [Fact]
    public void AGradleSettingsIncludes_AreMembersOfOneWorkspaceAtTheRoot()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("settings.gradle.kts", "rootProject.name = \"shop\"\ninclude(\":services:web\", \"core\")\n")
            .File("build.gradle.kts", "plugins { java }\n")
            .File("services/web/build.gradle.kts", "plugins { id(\"org.springframework.boot\") }\n")
            .File("core/build.gradle", "plugins { id 'java-library' }\n")
            .Build();

        var result = WorkspaceMap.Build(snapshot);

        Assert.Equal(["", "core", "services/web"], result.Units.Select(u => u.AppRoot));
        Assert.Equal(["build.gradle.kts", "core/build.gradle", "services/web/build.gradle.kts"], result.Units.Select(u => u.ManifestPath));
        Assert.All(result.Units, u => Assert.Equal(RepositoryPath.Root, u.WorkspaceRootPath));
        var workspace = Assert.Single(result.Workspaces);
        Assert.Equal("settings.gradle.kts", workspace.ManifestPath);
        Assert.Equal(PackageManagerNames.Gradle, workspace.Manager.Value);
        Assert.Empty(result.InconclusiveReasons);
    }

    [Fact]
    public void ASpaProxyClientApp_IsClaimedBeforeTheNodeMapperAndTheFallback_AsOneUnit()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("Web/Web.csproj", DotnetSpaClientMapperTests.SpaProxyCsproj())
            .File("Web/ClientApp/package.json", """{"name":"client","dependencies":{"@angular/core":"^17"}}""")
            .Build();

        var result = WorkspaceMap.Build(snapshot);

        var client = Assert.Single(result.Units, u => u.AppRoot == "Web/ClientApp");
        Assert.Equal(UnitKind.Library, client.Kind);
        Assert.DoesNotContain(result.Workspaces, w => w.Path == "Web/ClientApp");
    }
}
