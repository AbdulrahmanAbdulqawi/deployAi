using DeployAI.Core.Deployments;
using DeployAI.Core.Detection;
using DeployAI.Infrastructure.Detection.Frameworks;
using static DeployAI.Tests.Detection.DotnetWorkspaceMapperTests;

namespace DeployAI.Tests.Detection.Corpus;

/// <summary>A command (or any detected string) and the status it was detected with.</summary>
public sealed record ExpectedValue(string? Value, DetectionStatus Status)
{
    public override string ToString() => $"{Status}:{Value ?? "<null>"}";
}

/// <summary>What one deployable must look like. Every field is compared; null means the value is null.</summary>
public sealed record ExpectedDeployable(
    string AppRoot,
    UnitRole Role,
    string? Framework,
    string? BuildContext,
    string? WorkingDirectory,
    ExpectedValue Install,
    ExpectedValue Build,
    ExpectedValue Start,
    string? OutputDirectory,
    ExpectedValue? Release = null,
    string? DockerfilePath = null)
{
    /// <summary>The pre-deploy (release) command; null in the record means not applicable.</summary>
    public ExpectedValue ReleaseOrNa => Release ?? new(null, DetectionStatus.NotApplicable);
}

/// <summary>A unit that is in the result but does not deploy, and what kind of thing it was taken for.</summary>
public sealed record ExpectedExcluded(string AppRoot, Ecosystem Ecosystem, UnitKind Kind);

/// <summary>A question the result asks: which field, on which unit, between which candidates.</summary>
public sealed record ExpectedAmbiguity(string Field, string UnitPath, params string[] Candidates);

/// <summary>The whole expected answer for one corpus fixture.</summary>
public sealed record CorpusExpected
{
    public IReadOnlyList<ExpectedDeployable> Deployables { get; init; } = [];
    public IReadOnlyList<ExpectedExcluded> Excluded { get; init; } = [];
    public IReadOnlyList<ExpectedAmbiguity> Ambiguities { get; init; } = [];
    public bool IsInconclusive { get; init; }
    /// <summary>Each must appear in at least one of the result's inconclusive reasons.</summary>
    public IReadOnlyList<string> ReasonSubstrings { get; init; } = [];
    public DeploymentPlanKind? PlanShape { get; init; }
    /// <summary>The compose file the plan deploys; null for every shape but a compose plan.</summary>
    public string? ComposePath { get; init; }
    /// <summary>
    /// Processes declared beside a deployable, each as <c>unit:name:role:command@schedule</c>, the
    /// schedule as <c>Status:value</c> (plan item 3.3).
    /// </summary>
    public IReadOnlyList<string> Processes { get; init; } = [];
    /// <summary>
    /// Image-only compose services recognised as datastores, each as <c>name:engine:version:source</c>.
    /// Empty means detection looked and found none; a result that did not look fails every fixture.
    /// </summary>
    public IReadOnlyList<string> Datastores { get; init; } = [];
}

/// <summary>
/// One fixture of the corpus. <see cref="Tree"/> is a factory so every run starts from a fresh
/// <see cref="SnapshotFixture"/>: the fixture builder is mutable.
/// </summary>
public sealed record CorpusCase(string Id, string Title, Func<SnapshotFixture> Tree, CorpusExpected Expected)
{
    public override string ToString() => $"{Id}: {Title}";
}

/// <summary>
/// The detection regression corpus (plan item 1.44): every shape in
/// <c>docs/research/detection-and-root-resolution.md</c> §6.4 (fixtures 1–38) and every example layout
/// in <c>docs/research/deployat-current-detection.md</c> §3 (layouts A–F), each with the whole answer
/// the pipeline gives today — deployables field by field, what was excluded and as what, which
/// questions it asks, whether it is inconclusive and why, and the plan shape.
///
/// Phase 1's "done when" is that all of these pass and a scan costs at most five GitHub requests
/// uncached (doc 14 §5). Before this corpus, fourteen of the 38 shapes were pinned, scattered over a
/// dozen test classes, and the budget was asserted for one pnpm + Turbo repository.
///
/// The expectations are the honest current answer, not the ideal one. Where today's answer is wrong
/// the entry says so with a <c>// GAP:</c> comment naming what is wrong; shapes whose detector belongs
/// to a later phase say "Phase 2 detector". Fixing a gap means changing the expectation here, in the
/// same commit as the fix — which is the point: a change in any detector that moves any of these
/// answers fails here first, by fixture number and field.
/// </summary>
public static class DetectionCorpus
{
    private static ExpectedValue Det(string value) => new(value, DetectionStatus.Detected);
    private static ExpectedValue Def(string value) => new(value, DetectionStatus.Defaulted);
    private static ExpectedValue Inc() => new(null, DetectionStatus.Inconclusive);
    private static ExpectedValue Na() => new(null, DetectionStatus.NotApplicable);

    private static ExpectedDeployable D(
        string appRoot, UnitRole role, string? framework, string? context, string? workdir,
        ExpectedValue install, ExpectedValue build, ExpectedValue start, string? output,
        ExpectedValue? release = null, string? dockerfile = null) =>
        new(appRoot, role, framework, context, workdir, install, build, start, output, release, dockerfile);

    private static ExpectedExcluded X(string appRoot, Ecosystem ecosystem, UnitKind kind) => new(appRoot, ecosystem, kind);

    private static ExpectedAmbiguity Q(string field, string unitPath, params string[] candidates) => new(field, unitPath, candidates);

    private static SnapshotFixture Repo() => SnapshotFixture.Repo("o/r");

    /// <summary>The install Nixpacks' PHP provider runs; DeployAt names it, nothing in the repository does.</summary>
    private const string PhpInstall = "composer install --no-dev --optimize-autoloader";

    /// <summary>Fixture 34: a Laravel 11 app whose package.json only builds its Vite assets.</summary>
    private static SnapshotFixture Fixture34() => Repo()
        .File("composer.json", """{"name":"acme/shop","require":{"php":"^8.2","laravel/framework":"^11.0"}}""")
        .Path("composer.lock")
        .Path("artisan")
        .File("package.json", """{"private":true,"type":"module","scripts":{"dev":"vite","build":"vite build"},"devDependencies":{"vite":"^5.0","laravel-vite-plugin":"^1.0"}}""")
        .Path("package-lock.json")
        .File("vite.config.js", "import laravel from 'laravel-vite-plugin';\nexport default defineConfig({ plugins: [laravel({ input: ['resources/js/app.js'] })] });\n")
        .Path("resources/js/app.js")
        .Path("public/index.php");

    public static IReadOnlyList<CorpusCase> All { get; } = Build();

    public static CorpusCase Get(string id) => All.Single(c => c.Id == id);

    private static List<CorpusCase> Build() =>
    [
        // ---- Node -------------------------------------------------------------------------------

        new("01", "Next.js app at the repository root, npm, nothing else",
            () => Repo()
                .File("package.json", """
                    {"name":"site",
                     "scripts":{"dev":"next dev","build":"next build","start":"next start"},
                     "dependencies":{"next":"14.2.0","react":"18.3.0","react-dom":"18.3.0"}}
                    """)
                .Path("package-lock.json", 90_000)
                .File("next.config.js", "module.exports = {}")
                .Path("app/page.tsx"),
            new CorpusExpected
            {
                Deployables =
                [
                    D("", UnitRole.Website, "next", "", "",
                        Det("npm ci"), Det("npm run build"), Det("npm run start"), ".next"),
                ],
                PlanShape = DeploymentPlanKind.CoolifySingle,
            }),

        new("02", "pnpm + Turborepo: Next app in apps/web importing packages/ui and packages/tsconfig",
            () => Repo()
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
                     "dependencies":{"next":"14.2.0","react":"18.3.0","react-dom":"18.3.0","ui":"workspace:*"},
                     "devDependencies":{"tsconfig":"workspace:*"}}
                    """)
                .File("apps/web/next.config.js", "module.exports = {}")
                .File("packages/ui/package.json", """{"name":"ui","peerDependencies":{"react":"^18"},"devDependencies":{"tsconfig":"workspace:*"}}""")
                .File("packages/tsconfig/package.json", """{"name":"tsconfig"}"""),
            new CorpusExpected
            {
                Deployables =
                [
                    D("apps/web", UnitRole.Website, "next", "", "",
                        Det("pnpm install --frozen-lockfile"), Det("turbo run build --filter=web"), Det("pnpm run start"), "apps/web/.next"),
                ],
                // The workspace packages come out as UnitKind.Unknown, not Library: nothing marks a
                // manifest with no scripts and no framework as a library. They are still excluded,
                // which is what matters for the plan (as in fixture 04).
                Excluded = [X("", Ecosystem.Node, UnitKind.Tooling), X("packages/tsconfig", Ecosystem.Node, UnitKind.Unknown), X("packages/ui", Ecosystem.Node, UnitKind.Unknown)],
                PlanShape = DeploymentPlanKind.CoolifySingle,
            }),

        new("03", "Turborepo with apps/web (Next), apps/docs (Next) and apps/api (Express)",
            () => Repo()
                .File("package.json", """{"name":"acme","private":true,"workspaces":["apps/*","packages/*"]}""")
                .Path("package-lock.json")
                .File("turbo.json", "{}")
                .File("apps/web/package.json", """{"name":"web","scripts":{"build":"next build","start":"next start"},"dependencies":{"next":"14.2.0","@acme/ui":"*"}}""")
                .File("apps/docs/package.json", """{"name":"docs","scripts":{"build":"next build","start":"next start"},"dependencies":{"next":"14.2.0","@acme/ui":"*"}}""")
                .File("apps/api/package.json", """{"name":"api","scripts":{"start":"node index.js"},"dependencies":{"express":"^4.19.0"}}""")
                .File("packages/ui/package.json", """{"name":"@acme/ui","peerDependencies":{"react":"^18"}}"""),
            new CorpusExpected
            {
                Deployables =
                [
                    D("apps/api", UnitRole.Server, "express", "", "",
                        Det("npm ci"), Det("turbo run build --filter=api"), Det("npm run start"), null),
                    D("apps/docs", UnitRole.Website, "next", "", "",
                        Det("npm ci"), Det("turbo run build --filter=docs"), Det("npm run start"), "apps/docs/.next"),
                    D("apps/web", UnitRole.Website, "next", "", "",
                        Det("npm ci"), Det("turbo run build --filter=web"), Det("npm run start"), "apps/web/.next"),
                ],
                Excluded = [X("", Ecosystem.Node, UnitKind.Tooling), X("packages/ui", Ecosystem.Node, UnitKind.Unknown)],
                Ambiguities = [Q(SpecOverrideFields.Deploy, "", "apps/docs", "apps/web")],
                PlanShape = DeploymentPlanKind.Default,
            }),

        new("04", "Nx integrated: apps/shop (Angular application), apps/shop-e2e, libs/*",
            () => Repo()
                .File("package.json", """{"name":"org","private":true,"workspaces":["apps/*","libs/*"],"devDependencies":{"nx":"19.0.0"}}""")
                .Path("package-lock.json")
                .File("nx.json", "{}")
                .File("apps/shop/package.json", """{"name":"shop","scripts":{"build":"ng build"},"dependencies":{"@angular/core":"^18"}}""")
                .File("apps/shop/project.json", """{"name":"shop","projectType":"application","targets":{"build":{"executor":"@angular-devkit/build-angular:application"}}}""")
                .File("apps/shop-e2e/package.json", """{"name":"shop-e2e","devDependencies":{"@playwright/test":"^1.45.0"}}""")
                .File("libs/ui/package.json", """{"name":"@org/ui","peerDependencies":{"@angular/core":"^18"}}""")
                .File("libs/data/package.json", """{"name":"@org/data"}"""),
            new CorpusExpected
            {
                Deployables =
                [
                    D("apps/shop", UnitRole.Website, "angular", "", "",
                        Det("npm ci"), Det("nx build shop"), Na(), null),
                ],
                Excluded = [X("", Ecosystem.Node, UnitKind.Tooling), X("apps/shop-e2e", Ecosystem.Node, UnitKind.Unknown), X("libs/data", Ecosystem.Node, UnitKind.Unknown), X("libs/ui", Ecosystem.Node, UnitKind.Unknown)],
                PlanShape = DeploymentPlanKind.CoolifySingle,
            }),

        new("05", "Nx package-based with inferred targets and no build script anywhere",
            () => Repo()
                .File("package.json", """{"name":"org","private":true,"workspaces":["packages/*"],"devDependencies":{"nx":"19.0.0","@nx/vite":"19.0.0"}}""")
                .Path("package-lock.json")
                .File("nx.json", """{"plugins":["@nx/vite/plugin"]}""")
                .File("packages/shop/package.json", """{"name":"shop","dependencies":{"react":"18.3.0","react-dom":"18.3.0"},"devDependencies":{"vite":"^5"}}""")
                .File("packages/shop/vite.config.ts", "export default defineConfig({ plugins: [react()] })")
                .File("packages/shop/index.html", "<!doctype html>"),
            new CorpusExpected
            {
                Deployables =
                [
                    D("packages/shop", UnitRole.Website, "vite", "", "",
                        Det("npm ci"), Det("nx build shop"), Na(), "packages/shop/dist"),
                ],
                Excluded = [X("", Ecosystem.Node, UnitKind.Tooling)],
                PlanShape = DeploymentPlanKind.CoolifySingle,
            }),

        new("06", "Angular CLI app at the root whose angular.json has one application and one library",
            () => Repo()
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
                    """),
            new CorpusExpected
            {
                Deployables =
                [
                    D("", UnitRole.Website, "angular", "", "",
                        Det("npm ci"), Det("npm run build"), Na(), "dist/shop/browser"),
                ],
                PlanShape = DeploymentPlanKind.CoolifySingle,
            }),

        new("07", "Angular workspace with two applications in angular.json",
            () => Repo()
                .File("package.json", """{"name":"ws","scripts":{"build":"ng build"},"dependencies":{"@angular/core":"^18.0.0"}}""")
                .Path("package-lock.json")
                .File("angular.json", """
                    {"projects":{
                      "storefront":{"projectType":"application","architect":{"build":{"builder":"@angular-devkit/build-angular:application","options":{"outputPath":"dist/storefront"}}}},
                      "backoffice":{"projectType":"application","architect":{"build":{"builder":"@angular-devkit/build-angular:application","options":{"outputPath":"dist/backoffice"}}}},
                      "shared":{"projectType":"library","architect":{"build":{"builder":"@angular-devkit/build-angular:ng-packagr"}}}}}
                    """),
            new CorpusExpected
            {
                Deployables =
                [
                    D("", UnitRole.Website, "angular", "", "",
                        Det("npm ci"), Det("npm run build"), Na(), null),
                ],
                Ambiguities = [Q(NodeFrameworkDetector.AngularProjectField, "", "storefront", "backoffice")],
                PlanShape = DeploymentPlanKind.CoolifySingle,
            }),

        // ---- .NET -------------------------------------------------------------------------------

        new("08", ".slnx with Api (Web), Worker (Worker), Domain and Infrastructure (libraries), Api.Tests",
            () => Repo()
                .File("App.slnx", Slnx(
                    "src/Api/Api.csproj", "src/Worker/Worker.csproj", "src/Domain/Domain.csproj",
                    "src/Infrastructure/Infrastructure.csproj", "tests/Api.Tests/Api.Tests.csproj"))
                .File("src/Api/Api.csproj", Web(@"..\Domain\Domain.csproj", @"..\Infrastructure\Infrastructure.csproj"))
                .File("src/Worker/Worker.csproj", Worker(@"..\Infrastructure\Infrastructure.csproj"))
                .File("src/Domain/Domain.csproj", Lib())
                .File("src/Infrastructure/Infrastructure.csproj", Lib(@"..\Domain\Domain.csproj"))
                .File("tests/Api.Tests/Api.Tests.csproj", Test(@"..\..\src\Api\Api.csproj")),
            new CorpusExpected
            {
                Deployables =
                [
                    D("src/Api", UnitRole.Server, "dotnet", "src", "src",
                        Na(), Det("dotnet publish \"Api/Api.csproj\" -c Release -o out"), Det("dotnet out/Api.dll"), null),
                    D("src/Worker", UnitRole.Worker, "dotnet-worker", "src", "src",
                        Na(), Det("dotnet publish \"Worker/Worker.csproj\" -c Release -o out"), Det("dotnet out/Worker.dll"), null),
                ],
                Excluded = [X("src/Domain", Ecosystem.DotNet, UnitKind.Library), X("src/Infrastructure", Ecosystem.DotNet, UnitKind.Library), X("tests/Api.Tests", Ecosystem.DotNet, UnitKind.Test)],
                PlanShape = DeploymentPlanKind.CoolifySingle,
            }),

        new("09", "Classic .sln at the root, src/Api/Api.csproj and tests/Api.Tests, no csproj at the root",
            () => Repo()
                .File("Shop.sln", Sln(@"src\Api\Api.csproj", @"tests\Api.Tests\Api.Tests.csproj"))
                .File("src/Api/Api.csproj", Web())
                .Path("src/Api/Program.cs")
                .File("tests/Api.Tests/Api.Tests.csproj", Test(@"..\..\src\Api\Api.csproj")),
            new CorpusExpected
            {
                Deployables =
                [
                    D("src/Api", UnitRole.Server, "dotnet", "src/Api", "src/Api",
                        Na(), Det("dotnet publish \"Api.csproj\" -c Release -o out"), Det("dotnet out/Api.dll"), null),
                ],
                Excluded = [X("tests/Api.Tests", Ecosystem.DotNet, UnitKind.Test)],
                PlanShape = DeploymentPlanKind.CoolifySingle,
            }),

        new("10", "ASP.NET Core with an Angular ClientApp/ inside the web project (SPA proxy template)",
            () => Repo()
                .File("src/Shop.Web/Shop.Web.csproj", DotnetSpaClientMapperTests.SpaProxyCsproj())
                .Path("src/Shop.Web/Program.cs")
                .File("src/Shop.Web/ClientApp/package.json", """
                    {"name":"shop-client","scripts":{"start":"ng serve","build":"ng build"},
                     "dependencies":{"@angular/core":"^17.3.0","@angular/common":"^17.3.0"},
                     "devDependencies":{"@angular/cli":"^17.3.0","@angular-devkit/build-angular":"^17.3.0"}}
                    """)
                .Path("src/Shop.Web/ClientApp/package-lock.json")
                .File("src/Shop.Web/ClientApp/angular.json", """
                    {"version":1,"projects":{"shop-client":{"projectType":"application","root":"","sourceRoot":"src",
                     "architect":{"build":{"builder":"@angular-devkit/build-angular:application","options":{"outputPath":"dist/shop-client"}}}}}}
                    """)
                .Path("src/Shop.Web/ClientApp/src/main.ts"),
            new CorpusExpected
            {
                Deployables =
                [
                    D("src/Shop.Web", UnitRole.Server, "dotnet", "src/Shop.Web", "src/Shop.Web",
                        Na(), Det("dotnet publish \"Shop.Web.csproj\" -c Release -o out"), Det("dotnet out/Shop.Web.dll"), null),
                ],
                Excluded = [X("src/Shop.Web/ClientApp", Ecosystem.Node, UnitKind.Library)],
                PlanShape = DeploymentPlanKind.CoolifySingle,
            }),

        new("11", "backend/src/X.Api + backend/src/X.Modules + frontend/ (Angular), no solution file",
            () => Repo()
                .File("backend/src/YemenHub.Api/YemenHub.Api.csproj", Web(@"..\YemenHub.Modules\YemenHub.Modules.csproj", @"..\YemenHub.Persistence\YemenHub.Persistence.csproj"))
                .File("backend/src/YemenHub.Modules/YemenHub.Modules.csproj", Lib(@"..\YemenHub.Persistence\YemenHub.Persistence.csproj"))
                .File("backend/src/YemenHub.Persistence/YemenHub.Persistence.csproj", Lib())
                .File("frontend/package.json", """{"name":"frontend","scripts":{"build":"ng build"},"dependencies":{"@angular/core":"^18"}}""")
                .Path("frontend/package-lock.json"),
            new CorpusExpected
            {
                Deployables =
                [
                    D("backend/src/YemenHub.Api", UnitRole.Server, "dotnet", "backend/src", "backend/src",
                        Na(), Det("dotnet publish \"YemenHub.Api/YemenHub.Api.csproj\" -c Release -o out"), Det("dotnet out/YemenHub.Api.dll"), null),
                    D("frontend", UnitRole.Website, "angular", "frontend", "frontend",
                        Det("npm ci"), Det("npm run build"), Na(), null),
                ],
                Excluded = [X("backend/src/YemenHub.Modules", Ecosystem.DotNet, UnitKind.Library), X("backend/src/YemenHub.Persistence", Ecosystem.DotNet, UnitKind.Library)],
                PlanShape = DeploymentPlanKind.CoolifyFullStack,
            }),

        new("12a", "Two solutions at the root, one a subset of the other: the superset is chosen",
            () => Repo()
                .File("All.sln", Sln(@"src\Api\Api.csproj", @"src\Domain\Domain.csproj", @"src\Worker\Worker.csproj"))
                .File("Api.sln", Sln(@"src\Api\Api.csproj", @"src\Domain\Domain.csproj"))
                .File("src/Api/Api.csproj", Web(@"..\Domain\Domain.csproj"))
                .File("src/Domain/Domain.csproj", Lib())
                .File("src/Worker/Worker.csproj", Worker(@"..\Domain\Domain.csproj")),
            new CorpusExpected
            {
                Deployables =
                [
                    D("src/Api", UnitRole.Server, "dotnet", "src", "src",
                        Na(), Det("dotnet publish \"Api/Api.csproj\" -c Release -o out"), Det("dotnet out/Api.dll"), null),
                    D("src/Worker", UnitRole.Worker, "dotnet-worker", "src", "src",
                        Na(), Det("dotnet publish \"Worker/Worker.csproj\" -c Release -o out"), Det("dotnet out/Worker.dll"), null),
                ],
                Excluded = [X("src/Domain", Ecosystem.DotNet, UnitKind.Library)],
                PlanShape = DeploymentPlanKind.CoolifySingle,
            }),

        new("12b", "Two solutions at the root overlapping, neither containing the other: a question",
            () => Repo()
                .File("Api.sln", Sln(@"src\Api\Api.csproj", @"src\Domain\Domain.csproj"))
                .File("Worker.sln", Sln(@"src\Worker\Worker.csproj", @"src\Domain\Domain.csproj"))
                .File("src/Api/Api.csproj", Web(@"..\Domain\Domain.csproj"))
                .File("src/Domain/Domain.csproj", Lib())
                .File("src/Worker/Worker.csproj", Worker(@"..\Domain\Domain.csproj")),
            new CorpusExpected
            {
                Deployables =
                [
                    D("src/Api", UnitRole.Server, "dotnet", "src", "src",
                        Na(), Det("dotnet publish \"Api/Api.csproj\" -c Release -o out"), Det("dotnet out/Api.dll"), null),
                    D("src/Worker", UnitRole.Worker, "dotnet-worker", "src", "src",
                        Na(), Det("dotnet publish \"Worker/Worker.csproj\" -c Release -o out"), Det("dotnet out/Worker.dll"), null),
                ],
                Excluded = [X("src/Domain", Ecosystem.DotNet, UnitKind.Library)],
                Ambiguities = [Q(SpecOverrideFields.Solution, "", "Api.sln", "Worker.sln")],
                PlanShape = DeploymentPlanKind.CoolifySingle,
            }),

        // ---- Other ecosystems beside the app ------------------------------------------------------

        new("13", "Root Cargo.toml for a helper CLI plus a Next app in the root package.json",
            () => Repo()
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
                .Path("src/main.rs"),
            new CorpusExpected
            {
                Deployables =
                [
                    D("", UnitRole.Website, "next", "", "",
                        Det("npm ci"), Det("npm run build"), Det("npm run start"), ".next"),
                ],
                Excluded = [X("", Ecosystem.Rust, UnitKind.Tooling)],
                PlanShape = DeploymentPlanKind.CoolifySingle,
            }),

        new("14", "Root requirements.txt used only for MkDocs plus a Node server",
            () => Repo()
                .File("package.json", """{"name":"api","scripts":{"start":"node server.js"},"dependencies":{"express":"^4.19.0"}}""")
                .Path("package-lock.json", 40_000)
                .Path("server.js")
                .File("requirements.txt", "mkdocs==1.6.0\nmkdocs-material>=9  # theme\n")
                .Path("mkdocs.yml"),
            new CorpusExpected
            {
                Deployables =
                [
                    D("", UnitRole.Server, "express", "", "",
                        Det("npm ci"), Na(), Det("npm run start"), null),
                ],
                Excluded = [X("", Ecosystem.Python, UnitKind.Tooling)],
                PlanShape = DeploymentPlanKind.CoolifySingle,
            }),

        // ---- Python -----------------------------------------------------------------------------

        new("15", "Python services/api (FastAPI) and services/worker (Celery) with a root Procfile naming both",
            () => Repo()
                .File("Procfile", "web: cd services/api && uvicorn main:app --host 0.0.0.0 --port $PORT\nworker: celery -A services.worker.tasks worker --loglevel=info\n")
                .File("services/api/pyproject.toml", """
                    [project]
                    name = "api"
                    requires-python = ">=3.11"
                    dependencies = [
                        "fastapi>=0.110",
                        "uvicorn[standard]>=0.29",
                    ]
                    """)
                .Path("services/api/main.py")
                .File("services/worker/pyproject.toml", """
                    [project]
                    name = "worker"
                    dependencies = ["celery[redis]>=5.3"]
                    """)
                .Path("services/worker/tasks.py"),
            new CorpusExpected
            {
                Deployables =
                [
                    D("services/api", UnitRole.Server, "fastapi", "services/api", "services/api",
                        Def("python -m venv --copies /opt/venv && . /opt/venv/bin/activate && pip install ."), Na(), Det("uvicorn main:app --host 0.0.0.0 --port $PORT"), null),
                    D("services/worker", UnitRole.Worker, "celery", "services/worker", "services/worker",
                        Def("python -m venv --copies /opt/venv && . /opt/venv/bin/activate && pip install ."), Na(), Def("celery -A tasks worker --loglevel=info"), null),
                ],
                PlanShape = DeploymentPlanKind.CoolifySingle,
            }),

        new("16", "uv workspace with one FastAPI app and two libraries",
            () => Repo()
                .File("pyproject.toml", """
                    [tool.uv.workspace]
                    members = ["packages/*"]

                    [tool.uv.sources]
                    core = { workspace = true }
                    utils = { workspace = true }
                    """)
                .Path("uv.lock", 300_000)
                .File("packages/api/pyproject.toml", """
                    [project]
                    name = "api"
                    dependencies = ["fastapi", "core"]
                    """)
                .Path("packages/api/app/main.py")
                .File("packages/core/pyproject.toml", "[project]\nname = \"core\"\ndependencies = [\"pydantic>=2\"]\n")
                .File("packages/utils/pyproject.toml", "[project]\nname = \"utils\"\n"),
            new CorpusExpected
            {
                Deployables =
                [
                    D("packages/api", UnitRole.Server, "fastapi", "", "packages/api",
                        Det("uv sync --frozen"), Na(), Def("uvicorn app.main:app --host 0.0.0.0 --port $PORT"), null),
                ],
                Excluded = [X("", Ecosystem.Python, UnitKind.Tooling), X("packages/core", Ecosystem.Python, UnitKind.Library), X("packages/utils", Ecosystem.Python, UnitKind.Library)],
                PlanShape = DeploymentPlanKind.CoolifySingle,
            }),

        new("17", "Django with manage.py in src/",
            () => Repo()
                .Path("README.md")
                .File("src/requirements.txt", "Django==5.0.4\ngunicorn==22.0.0\npsycopg[binary]\n")
                .File("src/manage.py", """
                    #!/usr/bin/env python
                    import os, sys

                    def main():
                        os.environ.setdefault('DJANGO_SETTINGS_MODULE', 'mysite.settings')
                        from django.core.management import execute_from_command_line
                        execute_from_command_line(sys.argv)
                    """)
                .Path("src/mysite/settings.py")
                .Path("src/mysite/wsgi.py")
                .Path("src/polls/models.py")
                .Path("src/polls/migrations/__init__.py")
                .Path("src/polls/migrations/0001_initial.py")
                .File("src/.python-version", "3.12\n"),
            new CorpusExpected
            {
                Deployables =
                [
                    D("src", UnitRole.Server, "django", "src", "src",
                        Det("python -m venv --copies /opt/venv && . /opt/venv/bin/activate && pip install -r requirements.txt"), Na(), Det("gunicorn mysite.wsgi --bind 0.0.0.0:$PORT"), null,
                        release: Det("python manage.py migrate --noinput")),
                ],
                PlanShape = DeploymentPlanKind.CoolifySingle,
            }),

        // ---- Go ---------------------------------------------------------------------------------

        new("18", "go.work using ./api, ./worker and ./shared",
            () => Repo()
                .File("go.work", """
                    go 1.22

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

                    replace github.com/acme/shared => ../shared
                    """)
                .Path("worker/main.go")
                .File("shared/go.mod", "module github.com/acme/shared\n\ngo 1.22\n")
                .Path("shared/pkg/models/order.go"),
            new CorpusExpected
            {
                Deployables =
                [
                    D("api", UnitRole.Server, "go", "", "",
                        Na(), Def("go build -o /app/api ./api"), Def("/app/api"), null),
                    // GAP: worker/ is taken for a second HTTP server. Nothing reads a Go main.go for a
                    // listener, so a module named worker with no port is a Server like api/, and the
                    // plan waits on "which server deploys" instead of deploying api/ beside a worker.
                    D("worker", UnitRole.Server, "go", "", "",
                        Na(), Def("go build -o /app/worker ./worker"), Def("/app/worker"), null),
                ],
                Excluded = [X("shared", Ecosystem.Go, UnitKind.Library)],
                Ambiguities = [Q(SpecOverrideFields.Deploy, "", "api", "worker")],
                PlanShape = DeploymentPlanKind.Default,
            }),

        new("19", "One Go module with cmd/api/main.go and cmd/migrate/main.go",
            () => Repo()
                .File("go.mod", "module github.com/acme/shop\n\ngo 1.23\n")
                .Path("go.sum")
                .Path("cmd/api/main.go")
                .Path("cmd/migrate/main.go")
                .Path("internal/store/store.go"),
            new CorpusExpected
            {
                Deployables =
                [
                    D("", UnitRole.Server, "go", "", "",
                        Na(), Def("go build -o /app/api ./cmd/api && go build -o /app/migrate ./cmd/migrate"), Def("/app/api"), null),
                ],
                // "server + job, not two servers": cmd/migrate is compiled into the same image and
                // recorded as a declared Job beside the server, not as a second deployable.
                Processes = [":migrate:Job:/app/migrate@Inconclusive:<null>"],
                PlanShape = DeploymentPlanKind.CoolifySingle,
            }),

        // ---- Explicit configuration ---------------------------------------------------------------

        new("20", "compose.yaml with web and api (both build:), db and redis (image: only)",
            () => SnapshotFixture.Repo("o/compose-app")
                .File("compose.yaml", """
                    services:
                      web:
                        build: ./web
                        ports:
                          - "3000:3000"
                        depends_on:
                          - api
                      api:
                        build:
                          context: ./api
                        expose:
                          - "8080"
                        depends_on:
                          - db
                          - redis
                      db:
                        image: postgres:16
                      redis:
                        image: redis:7
                    """)
                .File("web/Dockerfile", "FROM node:20\nWORKDIR /app\nCOPY package.json ./\nRUN npm install\nCOPY . .\nEXPOSE 3000\nCMD [\"npm\", \"start\"]\n")
                .File("web/package.json", """{"name":"web","scripts":{"build":"next build","start":"next start"},"dependencies":{"next":"14.2.0"}}""")
                .Path("web/package-lock.json")
                .File("api/Dockerfile", "FROM node:20\nWORKDIR /app\nCOPY package.json ./\nRUN npm install\nCOPY . .\nEXPOSE 8080\nCMD [\"node\", \"server.js\"]\n")
                .File("api/package.json", """{"name":"api","scripts":{"start":"node server.js"},"dependencies":{"express":"^4"}}""")
                .Path("api/package-lock.json"),
            new CorpusExpected
            {
                Deployables =
                [
                    D("api", UnitRole.Server, "express", "api", "api",
                        Na(), Na(), Na(), null, dockerfile: "api/Dockerfile"),
                    D("web", UnitRole.Website, "next", "web", "web",
                        Na(), Na(), Na(), null, dockerfile: "web/Dockerfile"),
                ],
                // db and redis are image-only services: never units, never deploy targets — that half
                // of research §6.4 holds (no unit, no deployable, no excluded unit). Since plan 3.3 they
                // are recorded as what they are, a postgres 16 and a redis 7 declared in compose.yaml,
                // so a later plan can provision them without reading the repository again (DD-2).
                Datastores = ["db:postgres:16:compose.yaml", "redis:redis:7:compose.yaml"],
                PlanShape = DeploymentPlanKind.CoolifyCompose,
                ComposePath = "compose.yaml",
            }),

        new("21", "Next.js app with a hand-written Dockerfile at the root",
            () => SnapshotFixture.Repo("o/next-docker")
                .File("Dockerfile", DockerfileEvidenceReaderTests.NextDockerfile)
                .File("package.json", """{ "name": "site", "dependencies": { "next": "14.2.0", "react": "18.3.0" } }""")
                .Path("package-lock.json")
                .File("next.config.js", "module.exports = { output: 'standalone' };")
                .Path("app/page.tsx")
                .Path("public/favicon.ico"),
            new CorpusExpected
            {
                Deployables =
                [
                    // The Dockerfile is honoured and the result says so: commands are not applicable
                    // because the user's Dockerfile builds it.
                    D("", UnitRole.Website, "next", "", "",
                        Na(), Na(), Na(), null, dockerfile: "Dockerfile"),
                ],
                PlanShape = DeploymentPlanKind.CoolifySingle,
            }),

        new("22", "Plain static site: index.html and assets at the root, no manifest",
            () => Repo()
                .File("index.html", "<!doctype html><title>hi</title>")
                .File("about/index.html", "<!doctype html><title>about</title>")
                .Path("css/site.css")
                .Path("img/logo.png"),
            new CorpusExpected
            {
                Deployables =
                [
                    D("", UnitRole.Website, "static", "", "",
                        Na(), Na(), Na(), ""),
                ],
                PlanShape = DeploymentPlanKind.CoolifySingle,
            }),

        new("23", "Isolated monorepo: Vite React SPA in client/, Express in server/, no workspaces",
            () => Repo()
                .File("client/package.json", """{"name":"client","scripts":{"build":"vite build"},"dependencies":{"react":"^18","react-dom":"^18"},"devDependencies":{"vite":"^5"}}""")
                .File("client/vite.config.ts", "export default defineConfig({})")
                .File("client/index.html", "<!doctype html><div id=root></div>")
                .Path("client/package-lock.json")
                .File("server/package.json", """{"name":"server","scripts":{"start":"node index.js"},"dependencies":{"express":"^4","@prisma/client":"^5"},"devDependencies":{"prisma":"^5"}}""")
                .Path("server/yarn.lock")
                .Path("server/prisma/schema.prisma")
                .Path("server/prisma/migrations/20240101000000_init/migration.sql"),
            new CorpusExpected
            {
                Deployables =
                [
                    D("client", UnitRole.Website, "vite", "client", "client",
                        Det("npm ci"), Det("npm run build"), Na(), "client/dist"),
                    D("server", UnitRole.Server, "express", "server", "server",
                        Det("yarn install --frozen-lockfile"), Na(), Det("yarn run start"), null,
                        release: Det("yarn prisma migrate deploy")),
                ],
                PlanShape = DeploymentPlanKind.CoolifyFullStack,
            }),

        // ---- Workspace managers -------------------------------------------------------------------

        new("24", "npm workspaces [\"packages/*\", \"!packages/legacy\"]: legacy excluded",
            () => Repo()
                .File("package.json", """{"name":"root","private":true,"workspaces":["packages/*","!packages/legacy"]}""")
                .Path("package-lock.json")
                .File("packages/web/package.json", """{"name":"web","scripts":{"build":"next build","start":"next start"},"dependencies":{"next":"14.2.0"}}""")
                .File("packages/legacy/package.json", """{"name":"legacy","scripts":{"build":"next build","start":"next start"},"dependencies":{"next":"12.3.0"}}"""),
            new CorpusExpected
            {
                Deployables =
                [
                    // GAP: the negation keeps legacy out of the root workspace (it installs alone, with
                    // `npm install`), but it is then a standalone app like any other: a second website
                    // at full confidence, so the plan asks which website deploys. Research §6.4 says
                    // legacy is excluded; today it is only excluded from the workspace.
                    D("packages/legacy", UnitRole.Website, "next", "packages/legacy", "packages/legacy",
                        Det("npm install"), Det("npm run build"), Det("npm run start"), "packages/legacy/.next"),
                    D("packages/web", UnitRole.Website, "next", "", "packages/web",
                        Det("npm ci"), Det("npm run build"), Det("npm run start"), "packages/web/.next"),
                ],
                Excluded = [X("", Ecosystem.Node, UnitKind.Tooling)],
                Ambiguities = [Q(SpecOverrideFields.Deploy, "", "packages/legacy", "packages/web")],
                PlanShape = DeploymentPlanKind.Default,
            }),

        new("25", "Yarn Berry workspace with .yarnrc.yml, no packageManager field, no yarn.lock",
            () => Repo()
                .File("package.json", """{"name":"berry","private":true,"workspaces":["packages/*"]}""")
                .File(".yarnrc.yml", "nodeLinker: node-modules\n")
                .File("packages/api/package.json", """{"name":"api","scripts":{"start":"node index.js"},"dependencies":{"express":"^4"}}"""),
            new CorpusExpected
            {
                Deployables =
                [
                    D("packages/api", UnitRole.Server, "express", "", "packages/api",
                        Det("yarn install"), Na(), Det("yarn run start"), null),
                ],
                Excluded = [X("", Ecosystem.Node, UnitKind.Tooling)],
                PlanShape = DeploymentPlanKind.CoolifySingle,
            }),

        new("26", "pnpm apps/** with an app at apps/marketing/site",
            () => Repo()
                .File("package.json", """{"name":"root","private":true}""")
                .File("pnpm-workspace.yaml", "packages:\n  - apps/**\n")
                .Path("pnpm-lock.yaml")
                .File("apps/marketing/site/package.json", """{"name":"site","scripts":{"build":"next build","start":"next start"},"dependencies":{"next":"14.2.0"}}""")
                .File("apps/marketing/site/node_modules/left-pad/package.json", """{"name":"left-pad"}"""),
            new CorpusExpected
            {
                Deployables =
                [
                    D("apps/marketing/site", UnitRole.Website, "next", "", "apps/marketing/site",
                        Det("pnpm install --frozen-lockfile"), Det("pnpm run build"), Det("pnpm run start"), "apps/marketing/site/.next"),
                ],
                Excluded = [X("", Ecosystem.Node, UnitKind.Tooling)],
                PlanShape = DeploymentPlanKind.CoolifySingle,
            }),

        new("27", "Legacy Lerna repository: lerna.json, no workspaces field",
            () => Repo()
                .File("package.json", """{"name":"legacy-lerna","private":true,"devDependencies":{"lerna":"^3.22.0"}}""")
                .File("lerna.json", """{"version":"independent"}""")
                .Path("yarn.lock")
                .File("packages/api/package.json", """{"name":"api","scripts":{"start":"node index.js"},"dependencies":{"express":"^4","shared":"^1.0.0"}}""")
                .File("packages/shared/package.json", """{"name":"shared"}"""),
            new CorpusExpected
            {
                Deployables =
                [
                    D("packages/api", UnitRole.Server, "express", "", "packages/api",
                        Det("yarn install --frozen-lockfile"), Na(), Det("yarn run start"), null),
                ],
                // packages/shared is Unknown rather than Library, as in 02 and 04; still excluded.
                Excluded = [X("", Ecosystem.Node, UnitKind.Tooling), X("packages/shared", Ecosystem.Node, UnitKind.Unknown)],
                PlanShape = DeploymentPlanKind.CoolifySingle,
            }),

        new("28", "Rush monorepo: rush.json (with comments) listing projectFolders",
            () => Repo()
                .File("rush.json", """
                    // This is the main configuration file for Rush.
                    {
                      "rushVersion": "5.112.0",
                      /* Rush installs with pnpm. */
                      "pnpmVersion": "8.15.0",
                      "projects": [
                        { "packageName": "web", "projectFolder": "apps/web" },
                        { "packageName": "lib", "projectFolder": "libraries/lib", },
                      ],
                    }
                    """)
                .File("apps/web/package.json", """{"name":"web","scripts":{"build":"next build","start":"next start"},"dependencies":{"next":"14.2.0","lib":"workspace:*"}}""")
                .File("libraries/lib/package.json", """{"name":"lib"}"""),
            new CorpusExpected
            {
                Deployables =
                [
                    // GAP: rush.json is read for its members and its manager (pnpm), but the commands
                    // are plain pnpm run at a root that has no package.json and no pnpm-workspace.yaml.
                    // A Rush repository installs with `rush install` and builds with `rush build`;
                    // `pnpm install` there installs nothing the app needs.
                    D("apps/web", UnitRole.Website, "next", "", "apps/web",
                        Det("pnpm install"), Det("pnpm run build"), Det("pnpm run start"), "apps/web/.next"),
                ],
                Excluded = [X("libraries/lib", Ecosystem.Node, UnitKind.Unknown)],
                PlanShape = DeploymentPlanKind.CoolifySingle,
            }),

        new("29", "App four levels deep, code/platform/apps/web",
            () => Repo()
                .File("package.json", """{"name":"root","private":true,"workspaces":["code/**"]}""")
                .Path("package-lock.json")
                .File("code/platform/apps/web/package.json", """{"name":"web","scripts":{"build":"next build","start":"next start"},"dependencies":{"next":"14.2.0"}}"""),
            new CorpusExpected
            {
                Deployables =
                [
                    D("code/platform/apps/web", UnitRole.Website, "next", "", "code/platform/apps/web",
                        Det("npm ci"), Det("npm run build"), Det("npm run start"), "code/platform/apps/web/.next"),
                ],
                Excluded = [X("", Ecosystem.Node, UnitKind.Tooling)],
                PlanShape = DeploymentPlanKind.CoolifySingle,
            }),

        new("30", "Starter-template repository with 20 examples/*/package.json and one real app",
            () =>
            {
                var fixture = Repo()
                    .File("package.json", """{"name":"starter","scripts":{"build":"next build","start":"next start"},"dependencies":{"next":"14.2.0"}}""")
                    .Path("package-lock.json");
                for (var i = 1; i <= 20; i++)
                    fixture.File($"examples/ex{i:00}/package.json", $$$"""{"name":"example-{{{i}}}","scripts":{"build":"next build","start":"next start"},"dependencies":{"next":"14.2.0"}}""");
                return fixture;
            },
            new CorpusExpected
            {
                Deployables =
                [
                    D("", UnitRole.Website, "next", "", "",
                        Det("npm ci"), Det("npm run build"), Det("npm run start"), ".next"),
                    .. ExampleSites(),
                ],
                // One candidate shapes the plan and nothing is asked: the examples stay deployables
                // only so a deploy=true can bring one in (DetectionPlan.Members).
                PlanShape = DeploymentPlanKind.CoolifySingle,
            }),

        new("31", "Per-service railway.json in api/ and web/, plus a render.yaml",
            () => Repo()
                .File("api/package.json", """{"name":"api","scripts":{"start":"node index.js"},"dependencies":{"express":"^4"}}""")
                .Path("api/package-lock.json")
                .File("api/railway.json", """
                    {"build":{"buildCommand":"npm run build"},
                     "deploy":{"startCommand":"node dist/main.js","preDeployCommand":["npm run migrate"],"healthcheckPath":"/health"}}
                    """)
                .File("web/package.json", """{"name":"web","scripts":{"build":"next build","start":"next start"},"dependencies":{"next":"14.2.0"}}""")
                .Path("web/package-lock.json")
                .File("web/railway.json", """{"deploy":{"startCommand":"npm run start -- -p 3000"}}""")
                .File("render.yaml", """
                    services:
                      - name: api
                        type: web
                        runtime: node
                        rootDir: api
                        startCommand: node dist/main.js
                      - name: web
                        type: web
                        runtime: node
                        rootDir: web
                        startCommand: npm run start -- -p 3000
                    """),
            new CorpusExpected
            {
                Deployables =
                [
                    D("api", UnitRole.Server, "express", "api", "api",
                        Det("npm ci"), Det("npm run build"), Det("node dist/main.js"), null,
                        release: Det("npm run migrate")),
                    D("web", UnitRole.Website, "next", "web", "web",
                        Det("npm ci"), Det("npm run build"), Det("npm run start -- -p 3000"), "web/.next"),
                ],
                PlanShape = DeploymentPlanKind.CoolifyFullStack,
            }),

        // ---- What could not be read -----------------------------------------------------------------

        new("32a", "Tree listing truncated under packages/: inconclusive, keeps what it saw",
            () => Repo()
                .File("package.json", """{"name":"acme","private":true,"workspaces":["apps/*","packages/*"]}""")
                .Path("package-lock.json")
                .File("apps/web/package.json", """{"name":"web","scripts":{"build":"next build","start":"next start"},"dependencies":{"next":"14.2.0"}}""")
                .Dir("packages")
                .Truncated("packages"),
            new CorpusExpected
            {
                Deployables =
                [
                    D("apps/web", UnitRole.Website, "next", "", "apps/web",
                        Det("npm ci"), Det("npm run build"), Det("npm run start"), "apps/web/.next"),
                ],
                Excluded = [X("", Ecosystem.Node, UnitKind.Tooling)],
                IsInconclusive = true,
                ReasonSubstrings = ["cut short at 'packages'", "could not see inside packages"],
                PlanShape = DeploymentPlanKind.CoolifySingle,
            }),

        new("32b", "Whole tree listing truncated with nothing seen: never \"no app found\"",
            () => Repo().Truncated(),
            new CorpusExpected
            {
                Deployables = [],
                IsInconclusive = true,
                ReasonSubstrings = ["cut short, so units anywhere in it may be missing", "DeployAt found nothing to deploy, but parts of the repository could not be read"],
                PlanShape = null,
            }),

        new("33", "The app directory is a Git submodule",
            () => Repo()
                .Path("README.md")
                .Submodule("web"),
            new CorpusExpected
            {
                Deployables = [],
                IsInconclusive = true,
                ReasonSubstrings = ["'web' is a git submodule; its contents live in another repository and were not read", "DeployAt found nothing to deploy"],
                PlanShape = null,
            }),

        // ---- Shapes a later detector owns -------------------------------------------------------------

        new("34", "Laravel: composer.json plus a package.json used only for Vite assets",
            () => Fixture34(),
            new CorpusExpected
            {
                // Plan item 2.8: one Laravel server built by Nixpacks' PHP provider, whose build runs the
                // Vite asset build. Before it, the package.json was deployed as a static Vite website
                // serving 'dist' (laravel-vite-plugin writes public/build) and the PHP app was dropped.
                Deployables =
                [
                    D("", UnitRole.Server, "laravel", "", "",
                        Def(PhpInstall), Det("npm run build"), Na(), null),
                ],
                Excluded = [X("", Ecosystem.Node, UnitKind.Tooling)],
                PlanShape = DeploymentPlanKind.CoolifySingle,
            }),

        new("34b", "Laravel with committed migrations: artisan migrate is the release command",
            () => Fixture34().Path("database/migrations/2024_01_01_000000_create_users_table.php"),
            new CorpusExpected
            {
                Deployables =
                [
                    D("", UnitRole.Server, "laravel", "", "",
                        Def(PhpInstall), Det("npm run build"), Na(), null,
                        release: Det("php artisan migrate --force")),
                ],
                Excluded = [X("", Ecosystem.Node, UnitKind.Tooling)],
                PlanShape = DeploymentPlanKind.CoolifySingle,
            }),

        new("ruby-rails", "Rails with committed migrations and assets (plan item 2.11)",
            () => Repo()
                .File("Gemfile", "source 'https://rubygems.org'\nruby \"3.3.0\"\ngem 'rails', '~> 7.1'\ngem 'pg'\ngem 'puma'\n")
                .Path("Gemfile.lock")
                .Path("bin/rails")
                .Path("config/application.rb")
                .Path("config.ru")
                .Path("app/assets/config/manifest.js")
                .Path("db/migrate/20240101000000_create_users.rb"),
            new CorpusExpected
            {
                // Before 2.11 this was "a Ruby app DeployAt cannot detect" and deployed nothing. Nixpacks'
                // Ruby provider builds it; the migration runs through 2.5's wrapper before the server starts.
                Deployables =
                [
                    D("", UnitRole.Server, "rails", "", "",
                        Def("bundle install"), Def("bundle exec rails assets:precompile"), Det("bundle exec rails server -b 0.0.0.0"), null,
                        release: Det("bundle exec rails db:migrate")),
                ],
                PlanShape = DeploymentPlanKind.CoolifySingle,
            }),

        new("java-spring-maven", "Spring Boot on Maven with the web starter and mvnw (plan item 2.13)",
            () => Repo()
                .File("pom.xml", """
                    <?xml version="1.0" encoding="UTF-8"?>
                    <project xmlns="http://maven.apache.org/POM/4.0.0">
                      <parent><groupId>org.springframework.boot</groupId><artifactId>spring-boot-starter-parent</artifactId><version>3.3.0</version><relativePath/></parent>
                      <groupId>com.example</groupId><artifactId>demo</artifactId>
                      <properties><java.version>21</java.version></properties>
                      <dependencies><dependency><groupId>org.springframework.boot</groupId><artifactId>spring-boot-starter-web</artifactId></dependency></dependencies>
                    </project>
                    """)
                .Path("mvnw")
                .Path(".mvn/wrapper/maven-wrapper.properties")
                .Path("src/main/java/com/example/demo/DemoApplication.java")
                .Path("src/main/resources/application.properties"),
            new CorpusExpected
            {
                // Before 2.13 pom.xml was never read and this repository planned nothing. Nixpacks' Java
                // provider builds it; builder (Nixpacks, Defaulted) and port (8080, Defaulted) are pinned in
                // JavaDetectionTests, since this corpus records commands only.
                Deployables =
                [
                    D("", UnitRole.Server, "spring-boot", "", "",
                        Na(), Def("./mvnw -DskipTests package"), Def("java -jar target/*.jar"), null),
                ],
                PlanShape = DeploymentPlanKind.CoolifySingle,
            }),

        new("java-maven-multimodule", "A Maven aggregator with a Spring Boot web module and a library module (plan item 2.27)",
            () => Repo()
                .File("pom.xml", """
                    <?xml version="1.0" encoding="UTF-8"?>
                    <project xmlns="http://maven.apache.org/POM/4.0.0">
                      <parent><groupId>org.springframework.boot</groupId><artifactId>spring-boot-starter-parent</artifactId><version>3.3.0</version><relativePath/></parent>
                      <groupId>com.example</groupId><artifactId>shop-parent</artifactId><version>1.0.0</version>
                      <packaging>pom</packaging>
                      <properties><java.version>21</java.version></properties>
                      <modules><module>api</module><module>core</module></modules>
                    </project>
                    """)
                .File("api/pom.xml", """
                    <project xmlns="http://maven.apache.org/POM/4.0.0">
                      <parent><groupId>com.example</groupId><artifactId>shop-parent</artifactId><version>1.0.0</version></parent>
                      <artifactId>shop-api</artifactId>
                      <dependencies>
                        <dependency><groupId>org.springframework.boot</groupId><artifactId>spring-boot-starter-web</artifactId></dependency>
                        <dependency><groupId>com.example</groupId><artifactId>shop-core</artifactId><version>${project.version}</version></dependency>
                      </dependencies>
                      <build><plugins><plugin><groupId>org.springframework.boot</groupId><artifactId>spring-boot-maven-plugin</artifactId></plugin></plugins></build>
                    </project>
                    """)
                .File("core/pom.xml", """
                    <project xmlns="http://maven.apache.org/POM/4.0.0">
                      <parent><groupId>com.example</groupId><artifactId>shop-parent</artifactId><version>1.0.0</version></parent>
                      <artifactId>shop-core</artifactId>
                    </project>
                    """)
                .Path("mvnw")
                .Path(".mvn/wrapper/maven-wrapper.properties")
                .Path("api/src/main/java/com/example/shop/ShopApplication.java")
                .Path("core/src/main/java/com/example/shop/core/Cart.java"),
            new CorpusExpected
            {
                // Before 2.27 the aggregator was Tooling and api undecided: nothing deployed. The module
                // builds from the root, where the reactor is, and runs the jar named by its own artifactId and
                // the parent's literal version.
                Deployables =
                [
                    D("api", UnitRole.Server, "spring-boot", "", "",
                        Na(), Det("./mvnw -pl api -am -DskipTests package"), Det("java -jar api/target/shop-api-1.0.0.jar"), null),
                ],
                Excluded = [X("", Ecosystem.Java, UnitKind.Tooling), X("core", Ecosystem.Java, UnitKind.Library)],
                PlanShape = DeploymentPlanKind.CoolifySingle,
            }),

        new("elixir-phoenix", "Phoenix with Ecto migrations and the assets.deploy alias (plan item 2.20)",
            () => Repo()
                .File("mix.exs", """
                    defmodule Hello.MixProject do
                      use Mix.Project

                      def project do
                        [
                          app: :hello,
                          version: "0.1.0",
                          elixir: "~> 1.15",
                          start_permanent: Mix.env() == :prod,
                          aliases: aliases(),
                          deps: deps()
                        ]
                      end

                      defp deps do
                        [
                          {:phoenix, "~> 1.7.14"},
                          {:phoenix_ecto, "~> 4.5"},
                          {:ecto_sql, "~> 3.10"},
                          {:postgrex, ">= 0.0.0"},
                          {:bandit, "~> 1.5"}
                        ]
                      end

                      defp aliases do
                        [
                          setup: ["deps.get", "ecto.setup"],
                          "assets.deploy": ["tailwind hello --minify", "esbuild hello --minify", "phx.digest"]
                        ]
                      end
                    end
                    """)
                .Path("mix.lock")
                .Path("config/runtime.exs")
                .Path("lib/hello_web/endpoint.ex")
                .Path("priv/repo/migrations/20240101000000_create_users.exs"),
            new CorpusExpected
            {
                // Before 2.20 mix.exs was never read and this repository planned nothing. Nixpacks' Elixir
                // provider builds it with MIX_ENV=prod; the migration runs through 2.5's wrapper before
                // `mix phx.server` starts. Builder (Nixpacks, Defaulted) and port (4000, Defaulted) are
                // pinned in ElixirDetectionTests, since this corpus records commands only.
                Deployables =
                [
                    D("", UnitRole.Server, "phoenix", "", "",
                        Def("mix deps.get --only prod"), Def("mix assets.deploy"), Det("mix phx.server"), null,
                        release: Det("mix ecto.migrate")),
                ],
                PlanShape = DeploymentPlanKind.CoolifySingle,
            }),

        new("deno-fresh", "Fresh 2 on Deno: jsr:@fresh/core, a build task and a start task (plan item 2.23)",
            () => Repo()
                .File("deno.json", """
                    {
                      "nodeModulesDir": "auto",
                      "tasks": {
                        "check": "deno fmt --check . && deno lint . && deno check",
                        "dev": "vite",
                        "build": "vite build",
                        "start": "deno serve -A _fresh/server.js"
                      },
                      "imports": {
                        "fresh": "jsr:@fresh/core@^2.0.0",
                        "preact": "npm:preact@^10.26.6",
                        "@fresh/plugin-vite": "jsr:@fresh/plugin-vite@^1.0.0",
                        "vite": "npm:vite@^7.1.3"
                      },
                      "compilerOptions": { "jsx": "precompile", "jsxImportSource": "preact" }
                    }
                    """)
                .Path("deno.lock")
                .Path("main.ts")
                .Path("client.ts")
                .Path("vite.config.ts")
                .Path("routes/index.tsx")
                .Path("static/favicon.ico"),
            new CorpusExpected
            {
                // Before 2.23 deno.json was never read and this repository planned nothing. Nixpacks' Deno
                // provider runs `deno task start`; Fresh 2 must build first. Builder (Nixpacks, Defaulted) and
                // port (8000, Defaulted) are pinned in DenoDetectionTests, since this corpus records commands only.
                Deployables =
                [
                    D("", UnitRole.Server, "fresh", "", "",
                        Def("deno cache main.ts"), Det("deno task build"), Det("deno task start"), null),
                ],
                PlanShape = DeploymentPlanKind.CoolifySingle,
            }),

        new("bun-elysia", "Elysia on Bun: bun.lockb, a module field and no start script (plan item 2.25)",
            () => Repo()
                .File("package.json", """
                    {
                      "name": "api",
                      "version": "1.0.50",
                      "module": "src/index.ts",
                      "type": "module",
                      "scripts": {
                        "test": "echo \"Error: no test specified\" && exit 1",
                        "dev": "bun run --watch src/index.ts"
                      },
                      "dependencies": { "elysia": "latest" },
                      "devDependencies": { "bun-types": "latest" }
                    }
                    """)
                .Path("bun.lockb")
                .Path("tsconfig.json")
                .Path("src/index.ts"),
            new CorpusExpected
            {
                // `bun create elysia`'s scaffold. Before 2.25 it matched nothing and planned nothing. Nixpacks
                // installs Bun from the lockfile; port (3000, Defaulted) and builder (Nixpacks, Defaulted) are
                // pinned in NodeFrameworkDetectorTests and DetectionPipelineTests.
                Deployables =
                [
                    D("", UnitRole.Server, "elysia", "", "",
                        Det("bun install"), Na(), Det("bun run src/index.ts"), null),
                ],
                PlanShape = DeploymentPlanKind.CoolifySingle,
            }),

        new("35", "Procfile with web: and release:",
            () => Repo()
                .File("package.json", """
                    {"name":"app","scripts":{"start":"node index.js"},
                     "dependencies":{"express":"^4.19.0","@prisma/client":"^5"},"devDependencies":{"prisma":"^5"}}
                    """)
                .Path("package-lock.json")
                .Path("prisma/schema.prisma")
                .Path("prisma/migrations/20240101000000_init/migration.sql")
                .File("Procfile", "web: node server.js\nrelease: npm run db:deploy\n"),
            new CorpusExpected
            {
                Deployables =
                [
                    D("", UnitRole.Server, "express", "", "",
                        Det("npm ci"), Na(), Det("node server.js"), null,
                        // Declared beats inferred: detection would say 'npx prisma migrate deploy'.
                        release: Det("npm run db:deploy")),
                ],
                PlanShape = DeploymentPlanKind.CoolifySingle,
            }),

        new("36", "Blazor WebAssembly standalone (Microsoft.NET.Sdk.BlazorWebAssembly)",
            () => Repo()
                .File("Client/Client.csproj", """<Project Sdk="Microsoft.NET.Sdk.BlazorWebAssembly"><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>""")
                .Path("Client/Program.cs"),
            new CorpusExpected
            {
                Deployables =
                [
                    D("Client", UnitRole.Website, "blazor-wasm", "Client", "Client",
                        Na(), Det("dotnet publish \"Client.csproj\" -c Release -o out"), Na(), "Client/out/wwwroot"),
                ],
                PlanShape = DeploymentPlanKind.CoolifySingle,
            }),

        new("37", "Microsoft.NET.Sdk with OutputType=Exe only, a console tool beside a Web API",
            () => Repo()
                .File("Api/Api.csproj", Web())
                .File("Seeder/Seeder.csproj", """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>"""),
            new CorpusExpected
            {
                Deployables =
                [
                    D("Api", UnitRole.Server, "dotnet", "Api", "Api",
                        Na(), Det("dotnet publish \"Api.csproj\" -c Release -o out"), Det("dotnet out/Api.dll"), null),
                    D("Seeder", UnitRole.Job, "dotnet-console", "Seeder", "Seeder",
                        Na(), Det("dotnet publish \"Seeder.csproj\" -c Release -o out"), Det("dotnet out/Seeder.dll"), null),
                ],
                PlanShape = DeploymentPlanKind.CoolifySingle,
            }),

        new("38", "A GraphQL batch where one manifest read fails with 403",
            () => Repo()
                .File("package.json", """{"name":"acme","private":true,"workspaces":["apps/*"]}""")
                .Path("package-lock.json")
                .File("apps/web/package.json", """{"name":"web","scripts":{"build":"next build","start":"next start"},"dependencies":{"next":"14.2.0"}}""")
                .Path("apps/api/package.json")
                .Unreadable("apps/api/package.json", UnreadableReason.ReadFailed, "Resource not accessible by integration (403)"),
            new CorpusExpected
            {
                Deployables =
                [
                    D("apps/web", UnitRole.Website, "next", "", "apps/web",
                        Det("npm ci"), Det("npm run build"), Det("npm run start"), "apps/web/.next"),
                ],
                // The unread unit is kept, with no role and nothing taken from it; the website beside
                // it is unaffected. Its fields are not merely inconclusive: it is not a deployable at
                // all until it can be read, and the reason names the path and the 403.
                Excluded = [X("", Ecosystem.Node, UnitKind.Tooling), X("apps/api", Ecosystem.Node, UnitKind.Unknown)],
                IsInconclusive = true,
                ReasonSubstrings = ["Could not read 'apps/api/package.json'", "(403)"],
                PlanShape = DeploymentPlanKind.CoolifySingle,
            }),

        // ---- Layouts A–F (deployat-current-detection.md §3) ------------------------------------------

        // ---- Declared schedules (plan item 3.3) -----------------------------------------------------

        new("39", "render.yaml with a web service and a cron service on the same rootDir",
            () => Repo()
                .File("api/package.json", """{"name":"api","scripts":{"start":"node server.js"},"dependencies":{"express":"^4.19.0"}}""")
                .Path("api/package-lock.json")
                .File("render.yaml", """
                    services:
                      - type: web
                        name: api
                        runtime: node
                        rootDir: api
                        startCommand: node server.js
                      - type: cron
                        name: nightly
                        runtime: node
                        rootDir: api
                        schedule: "0 3 * * *"
                        startCommand: node jobs/nightly.js
                    """),
            new CorpusExpected
            {
                Deployables =
                [
                    D("api", UnitRole.Server, "express", "api", "api",
                        Det("npm ci"), Na(), Det("node server.js"), null),
                ],
                Processes = ["api:nightly:Job:node jobs/nightly.js@Detected:0 3 * * *"],
                PlanShape = DeploymentPlanKind.CoolifySingle,
            }),

        new("40", "Procfile with web: and worker:",
            () => Repo()
                .File("package.json", """{"name":"app","scripts":{"start":"node server.js"},"dependencies":{"express":"^4.19.0"}}""")
                .Path("package-lock.json")
                .File("Procfile", "web: node server.js\nworker: node worker.js\n"),
            new CorpusExpected
            {
                Deployables =
                [
                    D("", UnitRole.Server, "express", "", "",
                        Det("npm ci"), Na(), Det("node server.js"), null),
                ],
                // A worker runs continuously: "no schedule" is the answer, not a missing one.
                Processes = [":worker:Worker:node worker.js@NotApplicable:<null>"],
                PlanShape = DeploymentPlanKind.CoolifySingle,
            }),

        new("A", "husky-dotnet: a husky-only root package.json, MyApp.sln, src/MyApp.Api and an Angular client/",
            () => Repo()
                .File("package.json", """
                    {"name":"myapp","private":true,"scripts":{"prepare":"husky install"},
                     "devDependencies":{"husky":"^9","@commitlint/cli":"^19"}}
                    """)
                .Path("package-lock.json")
                .File("MyApp.sln", Sln(@"src\MyApp.Api\MyApp.Api.csproj"))
                .File("src/MyApp.Api/MyApp.Api.csproj", Web())
                .File("src/MyApp.Api/appsettings.json", """{"ConnectionStrings":{"Default":""}}""")
                .File("client/package.json", """{"name":"client","scripts":{"build":"ng build"},"dependencies":{"@angular/core":"^18"}}""")
                .Path("client/package-lock.json"),
            new CorpusExpected
            {
                Deployables =
                [
                    D("client", UnitRole.Website, "angular", "client", "client",
                        Det("npm ci"), Det("npm run build"), Na(), null),
                    D("src/MyApp.Api", UnitRole.Server, "dotnet", "src/MyApp.Api", "src/MyApp.Api",
                        Na(), Det("dotnet publish \"MyApp.Api.csproj\" -c Release -o out"), Det("dotnet out/MyApp.Api.dll"), null),
                ],
                Excluded = [X("", Ecosystem.Node, UnitKind.Unknown)],
                PlanShape = DeploymentPlanKind.CoolifyFullStack,
            }),

        new("B", "turbo: workspaces root with turbo start, apps/web (Next) and services/api (Express)",
            () => Repo()
                .File("package.json", """
                    {"name":"turbo","private":true,"workspaces":["apps/*","services/*"],
                     "scripts":{"build":"turbo build","dev":"turbo dev","start":"turbo start"},
                     "devDependencies":{"turbo":"^2.0.0"}}
                    """)
                .Path("package-lock.json")
                .File("turbo.json", "{}")
                .File("apps/web/package.json", """{"name":"web","scripts":{"dev":"next dev","build":"next build","start":"next start"},"dependencies":{"next":"14.2.0"}}""")
                .File("services/api/package.json", """{"name":"api","scripts":{"dev":"nodemon index.js","start":"node index.js"},"dependencies":{"express":"^4"}}"""),
            new CorpusExpected
            {
                Deployables =
                [
                    D("apps/web", UnitRole.Website, "next", "", "",
                        Det("npm ci"), Det("turbo run build --filter=web"), Det("npm run start"), "apps/web/.next"),
                    D("services/api", UnitRole.Server, "express", "", "",
                        Det("npm ci"), Det("turbo run build --filter=api"), Det("npm run start"), null),
                ],
                Excluded = [X("", Ecosystem.Node, UnitKind.Tooling)],
                PlanShape = DeploymentPlanKind.CoolifyFullStack,
            }),

        new("C", "root-dockerfile: a root Dockerfile serving client/ through nginx, beside server/Api.csproj",
            () => Repo()
                .File("Dockerfile", "FROM node:20 AS build\nWORKDIR /app\nCOPY client/package.json client/package-lock.json ./\nRUN npm ci\nCOPY client/ ./\nRUN npm run build\n\nFROM nginx:alpine\nCOPY --from=build /app/dist /usr/share/nginx/html\nEXPOSE 80\n")
                .File("client/package.json", """{"name":"client","scripts":{"build":"vite build"},"dependencies":{"react":"^18","react-dom":"^18"},"devDependencies":{"vite":"^5"}}""")
                .File("client/vite.config.ts", "export default defineConfig({})")
                .Path("client/package-lock.json")
                .File("server/Api.csproj", Web())
                .Path("server/Program.cs"),
            new CorpusExpected
            {
                Deployables =
                [
                    D("client", UnitRole.Website, "vite", "", "",
                        Na(), Na(), Na(), null, dockerfile: "Dockerfile"),
                    D("server", UnitRole.Server, "dotnet", "server", "server",
                        Na(), Det("dotnet publish \"Api.csproj\" -c Release -o out"), Det("dotnet out/Api.dll"), null),
                ],
                PlanShape = DeploymentPlanKind.CoolifyFullStack,
            }),

        new("D", "nested-compose: backend/docker-compose.yml whose api builds from backend/",
            () => Repo()
                .File("backend/docker-compose.yml", """
                    services:
                      api:
                        build: .
                        ports:
                          - "8080:8080"
                        depends_on:
                          - db
                      db:
                        image: postgres:16
                    """)
                .File("backend/Dockerfile", "FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build\nWORKDIR /src\nCOPY . .\nRUN dotnet publish Api.csproj -c Release -o /app\n\nFROM mcr.microsoft.com/dotnet/aspnet:8.0\nWORKDIR /app\nCOPY --from=build /app .\nEXPOSE 8080\nENTRYPOINT [\"dotnet\", \"Api.dll\"]\n")
                .File("backend/Api.csproj", Web())
                .Path("backend/Program.cs"),
            new CorpusExpected
            {
                Deployables =
                [
                    // The user's Dockerfile builds it, from backend/ (D13's context read at the
                    // repository root no longer happens). The nested compose builds only this one
                    // service, so it is evidence, not a compose plan: one member is a single app.
                    D("backend", UnitRole.Server, "dotnet", "backend", "backend",
                        Na(), Na(), Na(), null, dockerfile: "backend/Dockerfile"),
                ],
                // Not a compose plan, but its db is still evidence the API needs a postgres 16 (plan 3.3).
                Datastores = ["db:postgres:16:backend/docker-compose.yml"],
                PlanShape = DeploymentPlanKind.CoolifySingle,
            }),

        new("E", "yemenhub: apps/web (Next) and backend/src/{Api,Modules,Persistence} with no solution",
            () => Repo()
                .File("apps/web/package.json", """{"name":"web","scripts":{"build":"next build","start":"next start"},"dependencies":{"next":"14.2.0"}}""")
                .Path("apps/web/package-lock.json")
                .File("backend/src/Api/Api.csproj", Web(@"..\Modules\Modules.csproj", @"..\Persistence\Persistence.csproj"))
                .File("backend/src/Modules/Modules.csproj", Lib(@"..\Persistence\Persistence.csproj"))
                .File("backend/src/Persistence/Persistence.csproj", Lib()),
            new CorpusExpected
            {
                Deployables =
                [
                    D("apps/web", UnitRole.Website, "next", "apps/web", "apps/web",
                        Det("npm ci"), Det("npm run build"), Det("npm run start"), "apps/web/.next"),
                    D("backend/src/Api", UnitRole.Server, "dotnet", "backend/src", "backend/src",
                        Na(), Det("dotnet publish \"Api/Api.csproj\" -c Release -o out"), Det("dotnet out/Api.dll"), null),
                ],
                Excluded = [X("backend/src/Modules", Ecosystem.DotNet, UnitKind.Library), X("backend/src/Persistence", Ecosystem.DotNet, UnitKind.Library)],
                PlanShape = DeploymentPlanKind.CoolifyFullStack,
            }),

        new("F", "docker-in-subdir: backend/Dockerfile copying src/Api/Api.csproj, the API at backend/src/Api",
            () => Repo()
                .File("backend/Dockerfile", "FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build\nWORKDIR /src\nCOPY src/Api/Api.csproj src/Api/\nRUN dotnet restore src/Api/Api.csproj\nCOPY . .\nRUN dotnet publish src/Api/Api.csproj -c Release -o /app\n\nFROM mcr.microsoft.com/dotnet/aspnet:8.0\nWORKDIR /app\nCOPY --from=build /app .\nEXPOSE 8080\nENTRYPOINT [\"dotnet\", \"Api.dll\"]\n")
                .File("backend/src/Api/Api.csproj", Web())
                .Path("backend/src/Api/Program.cs"),
            new CorpusExpected
            {
                Deployables =
                [
                    // backend/Dockerfile, not a root one, built from backend/ (D13).
                    D("backend/src/Api", UnitRole.Server, "dotnet", "backend", "backend",
                        Na(), Na(), Na(), null, dockerfile: "backend/Dockerfile"),
                ],
                PlanShape = DeploymentPlanKind.CoolifySingle,
            }),
    ];

    /// <summary>
    /// Fixture 30's examples: each is still a deployable — a <c>deploy=true</c> brings one in — but at
    /// confidence 0.3 and under an examples directory, so none shapes the plan or raises a question.
    /// </summary>
    private static IEnumerable<ExpectedDeployable> ExampleSites() =>
        Enumerable.Range(1, 20).Select(i => $"examples/ex{i:00}").Select(root =>
            D(root, UnitRole.Website, "next", root, root,
                Det("npm install"), Det("npm run build"), Det("npm run start"), $"{root}/.next"));
}
