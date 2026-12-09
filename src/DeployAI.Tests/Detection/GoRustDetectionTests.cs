using DeployAI.Core.Detection;
using DeployAI.Infrastructure.Detection;

namespace DeployAI.Tests.Detection;

/// <summary>
/// Go and Rust detection (plan item 1.40; research §4 and §6.4 fixtures 13, 18 and 19). Until this item
/// the workspace map found Go and Rust units and the pipeline put every one in <c>Undetectable</c>, so a
/// Go API was "DeployAt cannot detect Go yet" while the legacy <c>ServerBuildDetector</c> answered it with
/// <c>go build</c>; and a root <c>Cargo.toml</c> for a helper CLI beside a Next app was a question rather
/// than tooling.
///
/// The shape that matters most is fixture 19: one module with <c>cmd/api</c> and <c>cmd/migrate</c> is a
/// server plus a recorded job, never two servers.
/// </summary>
public class GoRustDetectionTests
{
    private static readonly DetectionPipeline Pipeline = new();

    private static DetectionResult Detect(SnapshotFixture fixture) => Pipeline.Detect(fixture.Build(), []);

    private static DeployableUnit Deployable(DetectionResult result, string appRoot) =>
        Assert.Single(result.Deployables, d => d.AppRoot == appRoot);

    private static Unit UnitAt(DetectionResult result, string appRoot) =>
        Assert.Single(result.Units, u => u.AppRoot == appRoot);

    private static void AssertValue<T>(DetectedValue<T> value, T expected, DetectionStatus status)
    {
        Assert.Equal(status, value.Status);
        Assert.Equal(expected, value.Value);
    }

    private static void AssertEvidenceOn<T>(DetectedValue<T> value, string path) =>
        Assert.Contains(value.Evidence ?? [], e => e.Path == path);

    private static void AssertNothingUndetectable(DetectionResult result) =>
        Assert.DoesNotContain(result.InconclusiveReasons, r => r.Contains("cannot detect", StringComparison.Ordinal));

    // ---- Go -----------------------------------------------------------------------------------------

    /// <summary>Fixture 18: <c>go.work</c> using <c>./api</c>, <c>./worker</c> and <c>./shared</c>.</summary>
    private static SnapshotFixture Fixture18() => SnapshotFixture.Repo("o/r")
        .File("go.work", """
            go 1.22

            // every module the repository builds
            use (
                ./api
                ./worker
                ./shared
            )
            """)
        .Path("go.work.sum")
        .File("api/go.mod", """
            module github.com/acme/api

            go 1.22

            require github.com/acme/shared v0.0.0

            replace github.com/acme/shared => ../shared
            """)
        .Path("api/main.go")
        .Path("api/handlers/orders.go")
        .File("worker/go.mod", """
            module github.com/acme/worker

            go 1.22

            replace (
                github.com/acme/shared => ../shared
                golang.org/x/net => golang.org/x/net v0.20.0
            )
            """)
        .Path("worker/main.go")
        .File("shared/go.mod", "module github.com/acme/shared\n\ngo 1.22\n")
        .Path("shared/pkg/models/order.go")
        .Path("shared/internal/db/db.go");

    [Fact]
    public void Fixture18_AGoWorkspace_IsTwoBinariesAndOneLibrary()
    {
        var result = Detect(Fixture18());

        var workspace = Assert.Single(result.Workspaces);
        Assert.Equal(RepositoryPath.Root, workspace.Path);
        Assert.Equal(Ecosystem.Go, workspace.Ecosystem);
        Assert.Equal("go.work", workspace.ManifestPath);
        AssertValue(workspace.Manager, PackageManagerNames.Go, DetectionStatus.Detected);
        AssertEvidenceOn(workspace.Manager, "go.work");
        Assert.Equal(["./api", "./worker", "./shared"], workspace.MemberGlobs);

        Assert.Equal(["api", "shared", "worker"], result.Units.Select(u => u.AppRoot));
        Assert.All(result.Units, u =>
        {
            Assert.Equal(Ecosystem.Go, u.Ecosystem);
            Assert.Equal(RepositoryPath.Root, u.WorkspaceRootPath);
        });
        Assert.Equal("github.com/acme/api", UnitAt(result, "api").Name);

        // A replace to a local path is the edge that widens the build context to the module it names.
        Assert.Equal(["shared"], UnitAt(result, "api").DependsOn);
        Assert.Equal(["shared"], UnitAt(result, "worker").DependsOn);

        Assert.Equal(["api", "worker"], result.Deployables.Select(d => d.AppRoot));
        var api = Deployable(result, "api");
        Assert.Equal(UnitRole.Server, api.Role);
        AssertValue(api.Run.StartCommand, "/app/api", DetectionStatus.Defaulted);
        AssertEvidenceOn(api.Run.StartCommand, "api/main.go");
        AssertValue(api.Build.BuildCommand, "go build -o /app/api ./api", DetectionStatus.Defaulted);
        AssertEvidenceOn(api.Build.BuildCommand, "api/main.go");
        AssertValue(api.Run.Port, 8080, DetectionStatus.Defaulted);
        AssertValue(api.RuntimeVersion, "1.22", DetectionStatus.Detected);
        AssertEvidenceOn(api.RuntimeVersion, "api/go.mod");
        AssertValue(api.Build.Builder, Builder.Nixpacks, DetectionStatus.Defaulted);
        // The workspace builds from where go.work is, so ../shared is inside the context.
        Assert.Equal(RepositoryPath.Root, api.Build.BuildContext.Value);
        Assert.Equal(RepositoryPath.Root, api.Build.WorkingDirectory.Value);
        Assert.Equal("api/go.mod", api.ManifestPath);

        AssertValue(Deployable(result, "worker").Build.BuildCommand, "go build -o /app/worker ./worker", DetectionStatus.Defaulted);

        var shared = UnitAt(result, "shared");
        Assert.Equal(UnitKind.Library, shared.Kind);
        Assert.Contains("library", shared.NotDeployedReason);

        AssertNothingUndetectable(result);
        Assert.False(result.IsInconclusive, string.Join(" | ", result.InconclusiveReasons));
    }

    [Fact]
    public void Fixture19_CmdApiAndCmdMigrate_AreOneServerAndARecordedJob_NotTwoServers()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("go.mod", "module github.com/acme/shop\n\ngo 1.23\n")
            .Path("go.sum")
            .Path("cmd/api/main.go")
            .Path("cmd/migrate/main.go")
            .Path("internal/store/store.go"));

        var api = Assert.Single(result.Deployables);
        Assert.Equal(RepositoryPath.Root, api.AppRoot);
        Assert.Equal(UnitRole.Server, api.Role);
        AssertValue(api.Run.StartCommand, "/app/api", DetectionStatus.Defaulted);
        AssertEvidenceOn(api.Run.StartCommand, "cmd/api/main.go");
        // The recorded job's /app/migrate has to exist in the image, so it is built beside the server.
        AssertValue(api.Build.BuildCommand, "go build -o /app/api ./cmd/api && go build -o /app/migrate ./cmd/migrate", DetectionStatus.Defaulted);
        AssertValue(api.RuntimeVersion, "1.23", DetectionStatus.Detected);

        var migrate = Assert.Single(result.Processes!);
        Assert.Equal(RepositoryPath.Root, migrate.UnitPath);
        Assert.Equal("migrate", migrate.Name);
        Assert.Equal(UnitRole.Job, migrate.Role);
        Assert.Equal("/app/migrate", migrate.Command);
        Assert.Contains(migrate.Evidence, e => e.Path == "cmd/migrate/main.go");

        Assert.DoesNotContain(result.Ambiguities, a => a.Field == SpecOverrideFields.Role);
        AssertNothingUndetectable(result);
    }

    [Fact]
    public void ASingleMainGoAtTheModuleRoot_IsAServer_NamedAfterTheModule()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("go.mod", "module github.com/acme/hello\n\ngo 1.21\n\nrequire github.com/gin-gonic/gin v1.9.1\n")
            .Path("main.go")
            .Path("routes.go"));

        var server = Assert.Single(result.Deployables);
        Assert.Equal(UnitRole.Server, server.Role);
        AssertValue(server.Run.StartCommand, "/app/hello", DetectionStatus.Defaulted);
        AssertEvidenceOn(server.Run.StartCommand, "main.go");
        AssertValue(server.Build.BuildCommand, "go build -o /app/hello .", DetectionStatus.Defaulted);
        AssertValue(server.Run.Port, 8080, DetectionStatus.Defaulted);
        Assert.Contains("PORT", server.Run.Port.Reason);
        AssertValue(server.RuntimeVersion, "1.21", DetectionStatus.Detected);
        Assert.Empty(result.Processes!);
        AssertNothingUndetectable(result);
        Assert.False(result.IsInconclusive, string.Join(" | ", result.InconclusiveReasons));
    }

    [Fact]
    public void SeveralBinaries_NoneNamedLikeAServer_AreARoleQuestion_ListingTheBinaries()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("go.mod", "module github.com/acme/tools\n\ngo 1.22\n")
            .Path("cmd/alpha/main.go")
            .Path("cmd/beta/main.go"));

        var question = Assert.Single(result.Ambiguities, a => a.Field == SpecOverrideFields.Role);
        Assert.Equal(RepositoryPath.Root, question.UnitPath);
        Assert.Contains("alpha", question.Reason);
        Assert.Contains("beta", question.Reason);

        // The question has a deployable behind it — one with nothing to answer for could never be
        // answered — and nothing mistakes the placeholder for a decision.
        var placeholder = Assert.Single(result.Deployables);
        Assert.Equal(0, placeholder.Confidence);
        Assert.Equal(DetectionStatus.Inconclusive, placeholder.Run.StartCommand.Status);
    }

    [Fact]
    public void AGoWorkNamingAModuleThatIsNotThere_SaysWhich_AndKeepsTheRest()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("go.work", "go 1.22\n\nuse ./api\nuse ./billing\n")
            .File("api/go.mod", "module github.com/acme/api\n\ngo 1.22\n")
            .Path("api/main.go"));

        Assert.Contains(result.InconclusiveReasons, r => r.Contains("./billing", StringComparison.Ordinal)
                                                         && r.Contains("go.mod", StringComparison.Ordinal));
        var api = Assert.Single(result.Deployables);
        Assert.Equal("api", api.AppRoot);
        Assert.Equal(RepositoryPath.Root, UnitAt(result, "api").WorkspaceRootPath);
    }

    // ---- Rust ---------------------------------------------------------------------------------------

    [Fact]
    public void ACargoWorkspace_CratesStarMinusExclude_MapsMembers_AndTheAxumCrateServes()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("Cargo.toml", """
                [workspace]
                resolver = "2"
                members = ["crates/*"]
                exclude = ["crates/legacy"]

                [workspace.dependencies]
                serde = { version = "1", features = ["derive"] }
                """)
            .Path("Cargo.lock")
            .File("crates/api/Cargo.toml", """
                [package]
                name = "api"
                version = "0.1.0"
                edition = "2021"

                [dependencies]
                axum = "0.7"
                tokio = { version = "1", features = ["full"] }
                serde.workspace = true
                core = { path = "../core" }
                """)
            .Path("crates/api/src/main.rs")
            .File("crates/core/Cargo.toml", """
                [package]
                name = "core"
                version = "0.1.0"

                [lib]
                path = "src/lib.rs"
                """)
            .Path("crates/core/src/lib.rs")
            .File("crates/legacy/Cargo.toml", "[package]\nname = \"legacy\"\nversion = \"0.0.1\"\n")
            .Path("crates/legacy/src/main.rs"));

        var workspace = Assert.Single(result.Workspaces, w => w.Path == RepositoryPath.Root);
        Assert.Equal(Ecosystem.Rust, workspace.Ecosystem);
        AssertValue(workspace.Manager, PackageManagerNames.Cargo, DetectionStatus.Detected);
        Assert.Equal("Cargo.lock", workspace.LockfilePath);
        Assert.Equal(["crates/*"], workspace.MemberGlobs);

        // The root only gathers members; it is tooling, never a deployable of its own (D4).
        Assert.Equal(UnitKind.Tooling, UnitAt(result, RepositoryPath.Root).Kind);
        Assert.Equal(RepositoryPath.Root, UnitAt(result, "crates/api").WorkspaceRootPath);
        Assert.Equal(RepositoryPath.Root, UnitAt(result, "crates/core").WorkspaceRootPath);
        // Excluded: not a member, so it is a workspace of its own.
        Assert.Equal("crates/legacy", UnitAt(result, "crates/legacy").WorkspaceRootPath);

        Assert.Equal(["crates/core"], UnitAt(result, "crates/api").DependsOn);
        Assert.Equal(UnitKind.Library, UnitAt(result, "crates/core").Kind);

        var api = Assert.Single(result.Deployables);
        Assert.Equal("crates/api", api.AppRoot);
        Assert.Equal(UnitRole.Server, api.Role);
        AssertValue(api.Framework, "axum", DetectionStatus.Detected);
        AssertEvidenceOn(api.Framework, "crates/api/Cargo.toml");
        AssertValue(api.Run.StartCommand, "./target/release/api", DetectionStatus.Defaulted);
        AssertValue(api.Build.BuildCommand, "cargo build --release --bin api", DetectionStatus.Defaulted);
        // A member builds from the workspace root, where Cargo.lock and target/ are.
        Assert.Equal(RepositoryPath.Root, api.Build.BuildContext.Value);
        Assert.Equal(RepositoryPath.Root, api.Build.WorkingDirectory.Value);

        var legacy = UnitAt(result, "crates/legacy");
        Assert.Equal(UnitKind.Tooling, legacy.Kind);
        Assert.Contains("CLI", legacy.NotDeployedReason);
        AssertNothingUndetectable(result);
    }

    [Fact]
    public void Fixture13_ARootCargoHelperCli_BesideANextApp_IsTooling_AndTheWebsiteDeploys()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("package.json", """{"name":"site","scripts":{"build":"next build","start":"next start"},"dependencies":{"next":"14.2.0","react":"18.3.0","react-dom":"18.3.0"}}""")
            .Path("package-lock.json")
            .Path("app/page.tsx")
            .File("Cargo.toml", """
                [package]
                name = "gen-sitemap"
                version = "0.1.0"
                edition = "2021"

                [dependencies]
                clap = { version = "4", features = ["derive"] }
                walkdir = "2"
                """)
            .Path("Cargo.lock")
            .Path("src/main.rs"));

        var site = Assert.Single(result.Deployables);
        Assert.Equal(UnitRole.Website, site.Role);
        Assert.Equal("package.json", site.ManifestPath);

        var cli = Assert.Single(result.Units, u => u.Ecosystem == Ecosystem.Rust);
        Assert.Equal(UnitKind.Tooling, cli.Kind);
        Assert.Contains("gen-sitemap", cli.NotDeployedReason);
        Assert.Contains("CLI", cli.NotDeployedReason);
        Assert.DoesNotContain(result.Ambiguities, a => a.Field == SpecOverrideFields.Role);
        AssertNothingUndetectable(result);
    }

    [Fact]
    public void AnAxumServer_WithANamedBin_DeploysThatBin()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("server/Cargo.toml", """
                [package]
                name = "acme-server"
                version = "0.1.0"
                rust-version = "1.78"

                [[bin]]
                name = "web-api"
                path = "src/main.rs"

                [dependencies]
                axum = { version = "0.7" }
                tokio = { version = "1", features = ["full"] }
                """)
            .Path("server/src/main.rs"));

        var server = Assert.Single(result.Deployables);
        Assert.Equal("server", server.AppRoot);
        Assert.Equal(UnitRole.Server, server.Role);
        AssertValue(server.Framework, "axum", DetectionStatus.Detected);
        AssertValue(server.Run.StartCommand, "./target/release/web-api", DetectionStatus.Defaulted);
        AssertValue(server.Build.BuildCommand, "cargo build --release --bin web-api", DetectionStatus.Defaulted);
        AssertValue(server.Run.Port, 8080, DetectionStatus.Defaulted);
        AssertValue(server.RuntimeVersion, "1.78", DetectionStatus.Detected);
        AssertValue(server.Build.Builder, Builder.Nixpacks, DetectionStatus.Defaulted);
        AssertNothingUndetectable(result);
        Assert.False(result.IsInconclusive, string.Join(" | ", result.InconclusiveReasons));
    }

    [Fact]
    public void ALibOnlyCrate_IsALibrary_WithAReason_NotUndetectable()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("Cargo.toml", "[package]\nname = \"util\"\nversion = \"0.1.0\"\n\n[lib]\npath = \"src/lib.rs\"\n")
            .Path("src/lib.rs"));

        Assert.Empty(result.Deployables);
        var unit = Assert.Single(result.Units);
        Assert.Equal(UnitKind.Library, unit.Kind);
        Assert.Contains("library", unit.NotDeployedReason);
        AssertNothingUndetectable(result);
        Assert.Empty(result.InconclusiveReasons);
    }

    // ---- Review findings (plan item 1.40) -----------------------------------------------------------

    [Fact]
    public void ABinaryNoRuleRecognises_IsNamedInTheBuildReason_NotDroppedWithoutAWord()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("go.mod", "module github.com/acme/shop\n\ngo 1.23\n")
            .Path("cmd/server/main.go")
            .Path("cmd/tool/main.go")
            .Path("cmd/worker/main.go"));

        var server = Assert.Single(result.Deployables);
        AssertValue(server.Run.StartCommand, "/app/server", DetectionStatus.Defaulted);
        AssertValue(server.Build.BuildCommand, "go build -o /app/server ./cmd/server && go build -o /app/worker ./cmd/worker", DetectionStatus.Defaulted);
        Assert.Contains("'tool' (cmd/tool/main.go)", server.Build.BuildCommand.Reason);
        var worker = Assert.Single(result.Processes!);
        Assert.Equal("worker", worker.Name);
        Assert.Equal(UnitRole.Worker, worker.Role);
    }

    [Fact]
    public void AGoModThatWasNotRead_SaysSo_RatherThanThatItHasNoGoDirective()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .Path("go.mod")
            .Path("main.go"));

        var server = Assert.Single(result.Deployables);
        Assert.Equal(DetectionStatus.Inconclusive, server.RuntimeVersion.Status);
        Assert.DoesNotContain("no go directive", server.RuntimeVersion.Reason);
        Assert.Contains("go.mod", server.RuntimeVersion.Reason);
    }

    [Fact]
    public void AnAxumCrate_WhoseListingWasCutShort_IsUndecided_NotCalledALibrary()
    {
        // The listing that would show src/main.rs never reached it. "Could not look" is not "has no binary".
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("Cargo.toml", "[package]\nname = \"svc\"\nversion = \"0.1.0\"\n\n[dependencies]\naxum = \"0.7\"\n")
            .Truncated());

        var unit = Assert.Single(result.Units);
        Assert.NotEqual(UnitKind.Library, unit.Kind);
        Assert.DoesNotContain("library", unit.NotDeployedReason ?? "", StringComparison.Ordinal);
        Assert.True(result.IsInconclusive);
        Assert.Contains(result.InconclusiveReasons, r => r.Contains("could not see whether the Rust crate 'svc'", StringComparison.Ordinal));
    }

    [Fact]
    public void ALibCrate_WhoseListingWasCutShort_IsUndecided_BecauseCargoStillFindsAMainRsBesideALib()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("Cargo.toml", "[package]\nname = \"svc\"\nversion = \"0.1.0\"\n\n[lib]\npath = \"src/lib.rs\"\n")
            .Truncated());

        var unit = Assert.Single(result.Units);
        Assert.NotEqual(UnitKind.Library, unit.Kind);
        Assert.Contains(result.InconclusiveReasons, r => r.Contains("could not see whether", StringComparison.Ordinal));
    }

    [Fact]
    public void ADeclaredBin_DoesNotHideSrcMainRs_TheBinaryNamedAfterThePackageServes()
    {
        // Cargo's autobins builds src/main.rs as 'svc' beside the declared 'admin'.
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("Cargo.toml", """
                [package]
                name = "svc"
                version = "0.1.0"

                [[bin]]
                name = "admin"
                path = "src/admin.rs"

                [dependencies]
                axum = "0.7"
                """)
            .Path("src/main.rs")
            .Path("src/admin.rs"));

        var server = Assert.Single(result.Deployables);
        AssertValue(server.Build.BuildCommand, "cargo build --release --bin svc", DetectionStatus.Defaulted);
        AssertValue(server.Run.StartCommand, "./target/release/svc", DetectionStatus.Defaulted);
    }

    [Fact]
    public void AutobinsOff_LeavesOnlyTheDeclaredBins()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("Cargo.toml", """
                [package]
                name = "svc"
                version = "0.1.0"
                autobins = false

                [[bin]]
                name = "admin"
                path = "src/admin.rs"

                [dependencies]
                axum = "0.7"
                """)
            .Path("src/main.rs")
            .Path("src/admin.rs"));

        var server = Assert.Single(result.Deployables);
        AssertValue(server.Build.BuildCommand, "cargo build --release --bin admin", DetectionStatus.Defaulted);
    }

    [Fact]
    public void AWebFrameworkDeclaredPerPlatform_StillMakesAServer()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("Cargo.toml", """
                [package]
                name = "svc"
                version = "0.1.0"

                [target.'cfg(unix)'.dependencies]
                actix-web = "4"
                """)
            .Path("src/main.rs"));

        var server = Assert.Single(result.Deployables);
        Assert.Equal(UnitRole.Server, server.Role);
        AssertValue(server.Framework, "actix-web", DetectionStatus.Detected);
    }
}
