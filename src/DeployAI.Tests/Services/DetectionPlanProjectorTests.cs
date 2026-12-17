using DeployAI.Api.Services.AppModel;
using DeployAI.Api.Services.Detection;
using DeployAI.Core.AppSpec;
using DeployAI.Core.Deployments;
using DeployAI.Core.Detection;
using DeployAI.Core.Providers;
using DeployAI.Infrastructure.Detection;
using DeployAI.Tests.Detection;
using static DeployAI.Tests.Detection.DotnetWorkspaceMapperTests;

namespace DeployAI.Tests.Services;

/// <summary>
/// The wizard's deployment plan answered from one <see cref="DetectionResult"/> (plan item 1.31)
/// instead of the scan-time classifier's two discoveries.
/// </summary>
/// <remarks>
/// The D-numbers are incidents in <c>docs/research/deployat-current-detection.md</c>, each a plan the
/// classifier got wrong: D1 offered a Node server at the root of a .NET repository because a husky
/// <c>package.json</c> sat there; D3 never found a server under <c>services/</c>; D4 deployed a Turborepo
/// root's <c>turbo start</c> as a server; D17 published an Angular workspace's library; D18 called a
/// NestJS API a Vite website because vitest pulled in <c>vite</c>. Each is pinned here at the level the
/// wizard reads: which parts, which roles, which directories.
/// </remarks>
public class DetectionPlanProjectorTests
{
    private static readonly DetectionPipeline Pipeline = new();

    private static readonly DatabaseRequirementProfile NoDatabase = new(false, false, []);

    private static DeploymentPlanProjection Plan(RepositorySnapshot snapshot, DatabaseRequirementProfile? database = null, bool preferCoolify = true) =>
        DetectionPlanProjector.Project(Pipeline.Detect(snapshot, []), database ?? NoDatabase, preferCoolify);

    private static DeploymentPlanPart Part(DeploymentPlanProjection projection, string role) =>
        Assert.Single(projection.Plan.Parts, p => p.Role == role);

    [Fact]
    public void D1_AHuskyRootBesideADotnetSolution_IsTheApiUnderSrc_NotANodeServerAtTheRoot()
    {
        var projection = Plan(SnapshotFixture.Repo("o/r")
            .File("package.json", """
                {"name":"myapp","private":true,"scripts":{"prepare":"husky install"},
                 "devDependencies":{"husky":"^9","@commitlint/cli":"^19"}}
                """)
            .Path("package-lock.json")
            .File("MyApp.sln", Sln(@"src\MyApp.Api\MyApp.Api.csproj"))
            .File("src/MyApp.Api/MyApp.Api.csproj", Web())
            .Build());

        var server = Assert.Single(projection.Plan.Parts);
        Assert.Equal("server", server.Role);
        Assert.Equal("dotnet", server.Framework);
        Assert.Equal("src/MyApp.Api", server.ServiceDirectory);
        Assert.Equal(ProviderNameValues.Coolify, server.ProviderName);
        Assert.Equal("high", projection.Plan.Confidence);
        Assert.Null(projection.Plan.ClarifyingQuestion);
        Assert.Equal(DeploymentPlanKind.CoolifySingle, projection.Plan.PlanKind);

        var detection = projection.DetectionFor(server);
        Assert.NotNull(detection);
        Assert.Equal("src/MyApp.Api", detection.UnitPath);
        Assert.Contains("src/MyApp.Api/MyApp.Api.csproj", detection.Evidence["framework"]);
        Assert.Equal(PlanDetectionSource.Detection, projection.Detection.Source);
        Assert.Equal(SnapshotFixture.DefaultSha, projection.Detection.CommitSha);
    }

    [Fact]
    public void D3_AWebsiteUnderAppsAndAnApiUnderServices_AreBothParts()
    {
        var projection = Plan(SnapshotFixture.Repo("o/r")
            .File("apps/web/package.json", """{"name":"web","scripts":{"build":"next build","start":"next start"},"dependencies":{"next":"14.2.0"}}""")
            .Path("apps/web/package-lock.json")
            .File("services/api/package.json", """{"name":"api","scripts":{"start":"node index.js"},"dependencies":{"express":"^4"}}""")
            .Path("services/api/package-lock.json")
            .Build());

        var website = Part(projection, "website");
        Assert.Equal("apps/web", website.RootDirectory);
        Assert.Equal("next", website.Framework);
        var server = Part(projection, "server");
        Assert.Equal("services/api", server.RootDirectory);
        Assert.Equal("services/api", server.ServiceDirectory);
        Assert.Equal("node", server.Framework);
        Assert.Equal("services/api", projection.DetectionFor(server)!.UnitPath);
        Assert.Equal("apps/web", projection.DetectionFor(website)!.UnitPath);
        Assert.Equal(DeploymentPlanKind.CoolifyFullStack, projection.Plan.PlanKind);
    }

    [Fact]
    public void D4_ATurboRootWithAStartScript_IsNoServer()
    {
        var projection = Plan(SnapshotFixture.Repo("o/r")
            .File("package.json", """
                {"name":"turbo-root","private":true,"workspaces":["apps/*"],
                 "scripts":{"build":"turbo build","dev":"turbo dev","start":"turbo start"},
                 "dependencies":{"express":"^4"}}
                """)
            .Path("yarn.lock")
            .File("turbo.json", "{}")
            .File("apps/web/package.json", """{"name":"web","scripts":{"build":"next build","start":"next start"},"dependencies":{"next":"14.2.0"}}""")
            .Build());

        var website = Assert.Single(projection.Plan.Parts);
        Assert.Equal("website", website.Role);
        Assert.Equal("apps/web", website.RootDirectory);
        Assert.DoesNotContain(projection.Plan.Parts, p => p.Role == "server");
    }

    [Fact]
    public void D18_ANestApiWithVitest_IsAServer_NotAWebsite()
    {
        var projection = Plan(SnapshotFixture.Repo("o/r")
            .File("api/package.json", """
                {"name":"api",
                 "scripts":{"build":"nest build","start":"node dist/main","test":"vitest run"},
                 "dependencies":{"@nestjs/core":"^10.0.0","@nestjs/common":"^10.0.0","@nestjs/platform-express":"^10.0.0"},
                 "devDependencies":{"vite":"^5.0.0","vitest":"^1.6.0","@nestjs/cli":"^10.0.0"}}
                """)
            .Path("api/pnpm-lock.yaml")
            .File("api/vitest.config.ts", "export default defineConfig({ test: { globals: true } })")
            .Build());

        var server = Assert.Single(projection.Plan.Parts);
        Assert.Equal("server", server.Role);
        Assert.Equal("node", server.Framework);
        Assert.Equal("pnpm run start", server.StartCommand);
        Assert.Equal("pnpm run build", server.BuildCommand);
        Assert.Contains("api/package.json", projection.DetectionFor(server)!.Evidence["startCommand"]);
    }

    [Fact]
    public void D17_AnAngularWorkspaceWithALibraryFirst_PublishesTheApplication()
    {
        var projection = Plan(SnapshotFixture.Repo("o/r")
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
            .Build());

        var website = Assert.Single(projection.Plan.Parts);
        Assert.Equal("website", website.Role);
        Assert.Equal("angular", website.Framework);
        Assert.Equal("dist/shop/browser", website.OutputDirectory);
        Assert.Contains("angular.json", projection.DetectionFor(website)!.Evidence["outputDirectory"]);
    }

    [Fact]
    public void AWebsiteOutputDirectory_IsRelativeToItsRootDirectory_AsTheLegacyPartSaidIt()
    {
        var projection = Plan(SnapshotFixture.Repo("o/r")
            .File("web/package.json", """{"name":"web","scripts":{"build":"vite build"},"dependencies":{"react":"^18","react-dom":"^18"},"devDependencies":{"vite":"^5"}}""")
            .File("web/vite.config.ts", "export default defineConfig({})")
            .File("web/index.html", "<!doctype html>")
            .Path("web/package-lock.json")
            .Build());

        var website = Assert.Single(projection.Plan.Parts);
        Assert.Equal("web", website.RootDirectory);
        Assert.Equal("dist", website.OutputDirectory);
        Assert.Equal("vite", website.Framework);
    }

    [Fact]
    public void ADotnetApiWithLibraries_BuildsFromItsContext_WithTheApiAsServiceDirectory_AndTheWorkerIsUnsupported()
    {
        var projection = Plan(Fixture8());

        var server = Assert.Single(projection.Plan.Parts);
        Assert.Equal("src", server.RootDirectory);
        Assert.Equal("src/Api", server.ServiceDirectory);
        Assert.Equal("src/Api", projection.DetectionFor(server)!.UnitPath);
        Assert.Contains("src/Api/Api.csproj", projection.DetectionFor(server)!.Evidence["buildContext"]);
        var unsupported = Assert.Single(projection.Detection.Unsupported);
        Assert.Equal("src/Worker", unsupported.UnitPath);
        Assert.Equal("worker", unsupported.Role);
    }

    [Fact]
    public void ADatabaseRequirement_AddsTheDatabaseParts_AsTheClassifierDid()
    {
        var projection = Plan(Fixture9(), new DatabaseRequirementProfile(true, true, ["DefaultConnection"]));

        Assert.Equal(["server", "database", "database"], projection.Plan.Parts.Select(p => p.Role));
        Assert.Equal(["postgres", "redis"], projection.Plan.Parts.Where(p => p.Role == "database").Select(p => p.DatabaseEngine));
        Assert.All(projection.Plan.Parts, p => Assert.Equal(ProviderNameValues.Coolify, p.ProviderName));
        Assert.Contains("database", projection.Plan.PlainSummary);
        Assert.Null(projection.DetectionFor(projection.Plan.Parts[1]));
    }

    private static RepositorySnapshot NextAppWithItsOwnApi() => SnapshotFixture.Repo("o/r")
        .File("package.json", """{"name":"web","scripts":{"build":"prisma generate && next build","start":"next start"},"dependencies":{"next":"15.2.4","@prisma/client":"6.1.0","ioredis":"5.4.2"}}""")
        .Path("package-lock.json")
        .File("prisma/schema.prisma", "datasource db {\n  provider = \"postgresql\"\n  url = env(\"DATABASE_URL\")\n}")
        .Path("app/api/notes/route.js")
        .Build();

    /// <summary>
    /// The Next.js test app (2026-12-15) runs its own API routes against Postgres and Redis, and its plan
    /// listed one website and no database: only a server part could carry one. A website that renders on
    /// a server is the app's server when the plan has no other.
    /// </summary>
    [Fact]
    public void AServerRenderedSiteWithNoServer_CarriesTheDatabasesItNeeds()
    {
        var snapshot = NextAppWithItsOwnApi();

        var owner = DetectionPlanProjector.PlannedDatastoreOwner(Pipeline.Detect(snapshot, []));
        var projection = Plan(snapshot, new DatabaseRequirementProfile(true, true, ["DATABASE_URL"]));

        Assert.NotNull(owner);
        Assert.Equal(["website", "database", "database"], projection.Plan.Parts.Select(p => p.Role));
        Assert.Equal(["postgres", "redis"], projection.Plan.Parts.Where(p => p.Role == "database").Select(p => p.DatabaseEngine));
    }

    [Fact]
    public void AStaticSiteWithNoServer_CarriesNoDatabase()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("package.json", """{"name":"web","scripts":{"build":"vite build"},"devDependencies":{"vite":"5.0.0"}}""")
            .Path("package-lock.json")
            .Path("index.html")
            .Build();

        var projection = Plan(snapshot, new DatabaseRequirementProfile(true, false, []));

        Assert.Null(DetectionPlanProjector.PlannedDatastoreOwner(Pipeline.Detect(snapshot, [])));
        Assert.DoesNotContain(projection.Plan.Parts, p => p.Role == "database");
    }

    [Fact]
    public void WithoutCoolify_TheWebsiteGoesToVercel_TheServerToRailway_AndTheDatabaseToRailway()
    {
        var projection = Plan(SnapshotFixture.Repo("o/r")
            .File("apps/web/package.json", """{"name":"web","scripts":{"build":"next build","start":"next start"},"dependencies":{"next":"14.2.0"}}""")
            .Path("apps/web/package-lock.json")
            .File("services/api/package.json", """{"name":"api","scripts":{"start":"node index.js"},"dependencies":{"express":"^4"}}""")
            .Path("services/api/package-lock.json")
            .Build(), new DatabaseRequirementProfile(true, false, []), preferCoolify: false);

        Assert.Equal(ProviderNameValues.Vercel, Part(projection, "website").ProviderName);
        Assert.Equal(ProviderNameValues.Railway, Part(projection, "server").ProviderName);
        Assert.Equal(ProviderNameValues.Railway, Part(projection, "database").ProviderName);
        Assert.Equal(DeploymentPlanKind.Default, projection.Plan.PlanKind);
    }

    [Fact]
    public void AWebsiteAndAServerInOneDirectory_AreAClarifyingQuestion_WithOneOptionPerRole()
    {
        var projection = Plan(SnapshotFixture.Repo("o/r")
            .File("package.json", """{"name":"site","scripts":{"build":"next build","start":"next start"},"dependencies":{"next":"14.2.0"}}""")
            .Path("package-lock.json")
            .File("Api.csproj", Web())
            .Build());

        Assert.Empty(projection.Plan.Parts);
        Assert.Equal("low", projection.Plan.Confidence);
        var question = projection.Plan.ClarifyingQuestion;
        Assert.NotNull(question);
        Assert.Equal(["pages", "server"], question.Options.Select(o => o.Id));
        var pages = Assert.Single(question.Options[0].ResolvesToParts);
        Assert.Equal("website", pages.Role);
        Assert.Equal("next", pages.Framework);
        var server = Assert.Single(question.Options[1].ResolvesToParts);
        Assert.Equal("server", server.Role);
        Assert.Equal("dotnet", server.Framework);
        Assert.Equal("", projection.DetectionFor(server)!.UnitPath);
        Assert.NotEmpty(projection.Detection.Ambiguities);
    }

    [Fact]
    public void ARoleQuestionOnOneUnit_IsAClarifyingQuestion_WhoseAnswersKeepTheOtherParts()
    {
        var projection = Plan(SnapshotFixture.Repo("o/r")
            .File("web/package.json", """{"name":"web","scripts":{"build":"next build","start":"next start"},"dependencies":{"next":"14.2.0"}}""")
            .Path("web/package-lock.json")
            .File("api/package.json", """
                {"name":"api","scripts":{"start":"node src/index.js","test":"vitest run"},
                 "dependencies":{"express":"^4"},"devDependencies":{"vitest":"^1.6.0","vite":"^5"}}
                """)
            .Path("api/package-lock.json")
            .File("api/vite.config.ts", "export default defineConfig({ test: { environment: 'node' } })")
            .Build());

        Assert.Equal("low", projection.Plan.Confidence);
        var question = projection.Plan.ClarifyingQuestion;
        Assert.NotNull(question);
        Assert.Equal(["pages", "server"], question.Options.Select(o => o.Id));

        var asServer = question.Options.Single(o => o.Id == "server").ResolvesToParts;
        Assert.Equal(["web", "api"], asServer.Select(p => p.RootDirectory));
        Assert.Equal(["website", "server"], asServer.Select(p => p.Role));
        Assert.Equal("node", asServer[1].Framework);

        var asPages = question.Options.Single(o => o.Id == "pages").ResolvesToParts;
        Assert.Contains(asPages, p => p.Role == "website" && p.RootDirectory == "api");
        var ambiguity = Assert.Single(projection.Detection.Ambiguities, a => a.Field == SpecOverrideFields.Role);
        Assert.Equal("api", ambiguity.UnitPath);
    }

    [Fact]
    public void ARepositoryDetectionCouldNotFullyRead_IsLowConfidence_WithItsReasons()
    {
        var projection = Plan(SnapshotFixture.Repo("o/r")
            .File("package.json", """{"name":"acme","private":true,"workspaces":["apps/*","packages/*"]}""")
            .Path("package-lock.json")
            .File("apps/web/package.json", """{"name":"web","scripts":{"build":"next build","start":"next start"},"dependencies":{"next":"14.2.0"}}""")
            .Truncated("packages")
            .Build());

        Assert.Equal("low", projection.Plan.Confidence);
        Assert.True(projection.Detection.Inconclusive);
        Assert.NotEmpty(projection.Detection.Reasons);
    }

    /// <summary>
    /// An API detection cannot read beside a Vite site (Flask until plan item 1.37 taught detection Python, Go until 1.40,
    /// PHP until 2.8, Ruby until 2.11, Java until 2.13; now a synthetic unit of no known ecosystem, since no manifest the map reads is undetectable). Detection
    /// cannot read it, and said so only when it found nothing else; the first projection then answered a
    /// confident website-only plan with no reason, ambiguity or unsupported entry — "could not look"
    /// reported as "found nothing", for a server the classifier used to plan.
    /// </summary>
    [Fact]
    public void AnApiDetectionCannotRead_BesideAWebsite_IsListedAsAnUnsupportedServer_WithAReason_AndLowConfidence()
    {
        var result = Pipeline.Detect(SnapshotFixture.Repo("o/r")
            .File("web/package.json", """{"name":"web","scripts":{"build":"vite build"},"dependencies":{"react":"^18"},"devDependencies":{"vite":"^5"}}""")
            .Path("web/package-lock.json")
            .Build(), []).WithUndetectableApp("api");
        var projection = DetectionPlanProjector.Project(result, NoDatabase, preferCoolify: true);

        Assert.Equal("low", projection.Plan.Confidence);
        var unsupported = Assert.Single(projection.Detection.Unsupported);
        Assert.Equal("api", unsupported.UnitPath);
        Assert.Equal("server", unsupported.Role);
        Assert.Contains(projection.Detection.Reasons, r => r.Contains("unrecognised") && r.Contains("api"));
        Assert.True(DetectionPlanProjector.MissesAServerItCannotDetect(result));
    }

    /// <summary>
    /// Plan item 2.8: a Laravel app (fixture 34's shape) is one server part on Coolify, named as what it
    /// is, with no unsupported entry and no deploy question — the PHP app is no longer "cannot detect".
    /// </summary>
    [Fact]
    public void ALaravelApp_IsOnePhpServerPart_NotAStaticViteSite()
    {
        var result = Pipeline.Detect(SnapshotFixture.Repo("o/r")
            .File("composer.json", """{"name":"acme/shop","require":{"php":"^8.2","laravel/framework":"^11.0"}}""")
            .Path("artisan")
            .File("package.json", """{"private":true,"type":"module","scripts":{"dev":"vite","build":"vite build"},"devDependencies":{"vite":"^5.0","laravel-vite-plugin":"^1.0"}}""")
            .Path("package-lock.json")
            .Build(), []);
        var projection = DetectionPlanProjector.Project(result, NoDatabase, preferCoolify: true);

        var server = Assert.Single(projection.Plan.Parts);
        Assert.Equal("server", server.Role);
        Assert.Equal("laravel", server.Framework);
        Assert.Equal(ProviderNameValues.Coolify, server.ProviderName);
        Assert.Equal("npm run build", server.BuildCommand);
        Assert.Empty(projection.Detection.Unsupported);
        Assert.DoesNotContain(projection.Detection.Ambiguities, a => a.Field == SpecOverrideFields.Deploy);
        Assert.Contains("a PHP server", projection.Plan.PlainSummary);
    }

    /// <summary>
    /// Plan item 2.23: a Fresh app is one Deno server part on Coolify, where before deno.json was never read and
    /// the repository planned nothing.
    /// </summary>
    [Fact]
    public void AFreshApp_IsOneDenoServerPart()
    {
        var result = Pipeline.Detect(SnapshotFixture.Repo("o/r")
            .File("deno.json", """{"tasks":{"start":"deno run -A main.ts"},"imports":{"$fresh/":"https://deno.land/x/fresh@1.6.8/"}}""")
            .Path("main.ts")
            .Build(), []);
        var projection = DetectionPlanProjector.Project(result, NoDatabase, preferCoolify: true);

        var server = Assert.Single(projection.Plan.Parts);
        Assert.Equal("server", server.Role);
        Assert.Equal("fresh", server.Framework);
        Assert.Equal(ProviderNameValues.Coolify, server.ProviderName);
        Assert.Empty(projection.Detection.Unsupported);
        Assert.DoesNotContain(projection.Detection.Ambiguities, a => a.Field == SpecOverrideFields.Deploy);
        Assert.Contains("a Deno server", projection.Plan.PlainSummary);
    }

    /// <summary>
    /// Plan item 2.25: an Elysia app on Bun is one Bun server part on Coolify, started with its module, where
    /// before it matched nothing and the repository planned nothing. The slug passes through as itself: mapped
    /// to "node" it would read as a Node server, which Bun's start is not.
    /// </summary>
    [Fact]
    public void AnElysiaAppOnBun_IsOneBunServerPart()
    {
        var result = Pipeline.Detect(SnapshotFixture.Repo("o/r")
            .File("package.json", """{"name":"api","module":"src/index.ts","dependencies":{"elysia":"^1.1.0"}}""")
            .Path("bun.lockb")
            .Path("src/index.ts")
            .Build(), []);
        var projection = DetectionPlanProjector.Project(result, NoDatabase, preferCoolify: true);

        var server = Assert.Single(projection.Plan.Parts);
        Assert.Equal("server", server.Role);
        Assert.Equal("elysia", server.Framework);
        Assert.Equal("bun run src/index.ts", server.StartCommand);
        Assert.Equal(ProviderNameValues.Coolify, server.ProviderName);
        Assert.Empty(projection.Detection.Unsupported);
        Assert.Contains("a Bun server", projection.Plan.PlainSummary);
    }

    /// <summary>
    /// A package.json beside a deno.json is withheld (plan item 2.23): the plan is the Deno server alone, and it
    /// does not offer the Node unit as a second part.
    /// </summary>
    [Fact]
    public void APackageJsonBesideDenoJson_PlansOnlyTheDenoServer()
    {
        var result = Pipeline.Detect(SnapshotFixture.Repo("o/r")
            .File("deno.json", """{"tasks":{"start":"deno run -A main.ts"}}""")
            .File("package.json", """{"name":"app","scripts":{"start":"node server.js"},"dependencies":{"express":"^4"}}""")
            .Path("package-lock.json")
            .Path("main.ts")
            .Build(), []);
        var projection = DetectionPlanProjector.Project(result, NoDatabase, preferCoolify: true);

        var server = Assert.Single(projection.Plan.Parts);
        Assert.Equal("deno", server.Framework);
        Assert.Empty(projection.Detection.Unsupported);
    }

    /// <summary>
    /// Plan item 2.20: a Phoenix app is one Elixir server part on Coolify, with its migration settled, where
    /// before mix.exs was never read and the repository planned nothing.
    /// </summary>
    [Fact]
    public void APhoenixApp_IsOneElixirServerPart()
    {
        var result = Pipeline.Detect(SnapshotFixture.Repo("o/r")
            .File("mix.exs", "defmodule Hello.MixProject do\n  use Mix.Project\n  def project, do: [app: :hello, deps: deps()]\n  defp deps, do: [{:phoenix, \"~> 1.7\"}, {:ecto_sql, \"~> 3.10\"}]\nend\n")
            .Path("priv/repo/migrations/20240101000000_create_users.exs")
            .Build(), []);
        var projection = DetectionPlanProjector.Project(result, NoDatabase, preferCoolify: true);

        var server = Assert.Single(projection.Plan.Parts);
        Assert.Equal("server", server.Role);
        Assert.Equal("phoenix", server.Framework);
        Assert.Equal(ProviderNameValues.Coolify, server.ProviderName);
        Assert.Empty(projection.Detection.Unsupported);
        Assert.DoesNotContain(projection.Detection.Ambiguities, a => a.Field == SpecOverrideFields.Deploy);
        Assert.Contains("an Elixir server", projection.Plan.PlainSummary);
    }

    /// <summary>
    /// Plan item 1.43: the classifier used to answer this shape, as a second plan that disagreed with
    /// detection's. Now detection's plan keeps the website and asks one question about the server it
    /// cannot read — deploy the website alone, or point at the server's folder — and the plan stays low
    /// so the review card will not deploy until it is answered.
    /// </summary>
    [Fact]
    public void AServerDetectionCannotRead_BesideAWebsite_IsTheWebsite_AndOneDeployQuestionAboutTheServer()
    {
        var result = Pipeline.Detect(SnapshotFixture.Repo("o/r")
            .File("web/package.json", """{"name":"web","scripts":{"build":"vite build"},"dependencies":{"react":"^18"},"devDependencies":{"vite":"^5"}}""")
            .Path("web/package-lock.json")
            .Build(), []).WithUndetectableApp("api");
        var projection = DetectionPlanProjector.Project(result, NoDatabase, preferCoolify: true);

        Assert.Equal(PlanDetectionSource.Detection, projection.Detection.Source);
        Assert.Equal("website", Assert.Single(projection.Plan.Parts).Role);
        Assert.Equal("low", projection.Plan.Confidence);
        Assert.Null(projection.Plan.ClarifyingQuestion);
        var question = Assert.Single(projection.Detection.Ambiguities, a => a.Field == SpecOverrideFields.Deploy);
        Assert.Equal("api", question.UnitPath);
        Assert.Equal([SpecOverrideFields.DeployFalse], question.Candidates);
        Assert.Equal(
            "found a unrecognised app at api; DeployAt cannot detect unrecognised yet. Deploy the website alone, or pick the server's folder if it is somewhere else.",
            question.Reason);
        Assert.Contains(projection.Detection.Unsupported, u => u.UnitPath == "api" && u.Role == "server");
    }

    [Fact]
    public void Unread_IsNoParts_FromNoUnit_InconclusiveWithTheReason()
    {
        var projection = DetectionPlanProjector.Unread("Detection could not read acme/gone at main.");

        Assert.Empty(projection.Plan.Parts);
        Assert.Equal("low", projection.Plan.Confidence);
        Assert.Null(projection.Plan.ClarifyingQuestion);
        Assert.Equal(PlanDetectionSource.Unread, projection.Detection.Source);
        Assert.Equal("unread", PlanDetectionSourceValues.ToApiValue(projection.Detection.Source));
        Assert.True(projection.Detection.Inconclusive);
        Assert.Equal(["Detection could not read acme/gone at main."], projection.Detection.Reasons);
        Assert.Null(projection.Detection.CommitSha);
        Assert.Empty(projection.Detection.Ambiguities);
        Assert.Empty(projection.Detection.Unsupported);
    }

    [Fact]
    public void AnUndetectableDirectoryBesideADotnetApi_KeepsTheServer_AndListsWhatItCouldNotRead()
    {
        var result = Pipeline.Detect(SnapshotFixture.Repo("o/r")
            .File("Shop.sln", Sln(@"src\Api\Api.csproj"))
            .File("src/Api/Api.csproj", Web())
            // A directory detection cannot read (PHP until plan item 2.8, Ruby until 2.11, which now reads a
            // bare Gemfile as tooling, Java until 2.13): synthetic, since no manifest the map reads is undetectable any more.
            .Build(), []).WithUndetectableApp("tools");
        var projection = DetectionPlanProjector.Project(result, NoDatabase, preferCoolify: true);

        Assert.Equal("server", Assert.Single(projection.Plan.Parts).Role);
        Assert.Equal("low", projection.Plan.Confidence);
        Assert.Contains(projection.Detection.Unsupported, u => u.UnitPath == "tools");
        Assert.False(DetectionPlanProjector.MissesAServerItCannotDetect(result));
    }

    [Fact]
    public void AUserDockerfileServer_IsTheDockerFramework_OnCoolify_WithItsDockerfileRelativeToItsRoot()
    {
        var projection = Plan(SnapshotFixture.Repo("o/r")
            .File("api/package.json", """{"name":"api","scripts":{"start":"node index.js"},"dependencies":{"express":"^4"}}""")
            .Path("api/package-lock.json")
            .File("api/Dockerfile", "FROM node:20\nWORKDIR /app\nCOPY . .\nEXPOSE 4000\nCMD [\"node\",\"index.js\"]\n")
            .Build(), preferCoolify: false);

        var server = Assert.Single(projection.Plan.Parts);
        Assert.Equal("docker", server.Framework);
        Assert.Equal("api", server.RootDirectory);
        Assert.Equal("Dockerfile", server.DockerfilePath);
        Assert.Equal(ProviderNameValues.Coolify, server.ProviderName);
        Assert.Contains("api/Dockerfile", projection.DetectionFor(server)!.Evidence["port"]);
    }

    [Fact]
    public void NothingToDeploy_IsTheLegacyLowConfidenceQuestion()
    {
        var projection = Plan(SnapshotFixture.Repo("o/r").File("README.md", "# hi").Build());

        Assert.Empty(projection.Plan.Parts);
        Assert.Equal("low", projection.Plan.Confidence);
        Assert.NotNull(projection.Plan.ClarifyingQuestion);
        Assert.Equal(["pages", "server"], projection.Plan.ClarifyingQuestion.Options.Select(o => o.Id));
    }

    [Theory]
    [InlineData("next", UnitRole.Website, Builder.OwnedDockerfile, "next")]
    [InlineData("nuxt", UnitRole.Website, Builder.Nixpacks, "nuxt")]
    [InlineData("sveltekit", UnitRole.Website, Builder.OwnedDockerfile, "sveltekit")]
    [InlineData("astro", UnitRole.Website, Builder.Nixpacks, "astro")]
    [InlineData("angular", UnitRole.Website, Builder.OwnedDockerfile, "angular")]
    [InlineData("vite", UnitRole.Website, Builder.OwnedDockerfile, "vite")]
    [InlineData("react", UnitRole.Website, Builder.Nixpacks, "react")]
    [InlineData("cra", UnitRole.Website, Builder.OwnedDockerfile, "react")]
    [InlineData("static", UnitRole.Website, Builder.Static, null)]
    [InlineData("blazor-wasm", UnitRole.Website, Builder.OwnedDockerfile, "blazor-wasm")]
    [InlineData("nest", UnitRole.Server, Builder.Nixpacks, "node")]
    [InlineData("node", UnitRole.Server, Builder.Nixpacks, "node")]
    [InlineData("express", UnitRole.Server, Builder.Nixpacks, "node")]
    [InlineData("fastify", UnitRole.Server, Builder.Nixpacks, "node")]
    [InlineData("koa", UnitRole.Server, Builder.Nixpacks, "node")]
    [InlineData("dotnet", UnitRole.Server, Builder.OwnedDockerfile, "dotnet")]
    [InlineData("dotnet", UnitRole.Server, Builder.UserDockerfile, "docker")]
    [InlineData("nest", UnitRole.Server, Builder.UserDockerfile, "docker")]
    [InlineData("docker", UnitRole.Server, Builder.UserDockerfile, "docker")]
    [InlineData("next", UnitRole.Website, Builder.UserDockerfile, "next")]
    [InlineData("python", UnitRole.Server, Builder.Nixpacks, "python")]
    [InlineData("go", UnitRole.Server, Builder.OwnedDockerfile, "go")]
    [InlineData("rust", UnitRole.Server, Builder.OwnedDockerfile, "rust")]
    [InlineData("django", UnitRole.Server, Builder.Nixpacks, "django")]
    [InlineData("fastapi", UnitRole.Server, Builder.Nixpacks, "fastapi")]
    [InlineData("flask", UnitRole.Server, Builder.Nixpacks, "flask")]
    public void TheFrameworkSlug_MapsToTheValueTheClientAndTargetConfigExpect(string slug, UnitRole role, Builder builder, string? expected)
    {
        Assert.Equal(expected, DetectionPlanProjector.LegacyFramework(slug, role, builder));
    }
    /// <summary>
    /// Plan item 3.26: the plan lists what the repository declares beside its deployables, so the wizard
    /// can ask before the project exists instead of the first deploy recording it unconfirmed.
    /// </summary>
    [Fact]
    public void DeclaredWorkersAndCronJobs_AreListed_AJobWithNoScheduleAsNotSchedulable()
    {
        var procfile = new Evidence("api/Procfile", "worker: node worker.js", "procfile", EvidenceTiers.ExplicitConfig);
        var render = new Evidence("render.yaml", "cron service", "render", EvidenceTiers.ExplicitConfig);
        var result = WithProcesses(
            new DeclaredProcess("api", "worker", UnitRole.Worker, "node worker.js", [procfile],
                DetectedValue<string>.NotApplicable("a worker runs continuously")),
            new DeclaredProcess("api", "nightly", UnitRole.Job, "node nightly.js", [render],
                DetectedValue<string>.Detected("0 3 * * *", 0.95, render)),
            new DeclaredProcess("", "cleanup", UnitRole.Job, "node cleanup.js", [render],
                DetectedValue<string>.Inconclusive("render.yaml declares cleanup with no schedule", render)));

        var listed = DetectionPlanProjector.Project(result, null, preferCoolify: true).Detection.DeclaredProcesses;

        Assert.Equal(
            [
                new PlanDeclaredProcess("", "cleanup", "cron", "node cleanup.js", null, "render.yaml", false),
                new PlanDeclaredProcess("api", "nightly", "cron", "node nightly.js", "0 3 * * *", "render.yaml", true),
                new PlanDeclaredProcess("api", "worker", "worker", "node worker.js", null, "api/Procfile", true),
            ],
            listed);
    }

    /// <summary>
    /// A Go binary whose role is inferred from its directory (<c>cmd/migrate</c>) is a guess, not a
    /// declaration; the app model never adopts one, so the plan never offers one.
    /// </summary>
    [Fact]
    public void AnInferredProcess_BelowExplicitConfig_IsNotListed()
    {
        var guess = new Evidence("cmd/migrate/main.go", "package main", "go", EvidenceTiers.ConfigFileOnly);
        var result = WithProcesses(new DeclaredProcess("", "migrate", UnitRole.Job, "/app/migrate", [guess],
            DetectedValue<string>.Inconclusive("no schedule", guess)));

        Assert.Empty(DetectionPlanProjector.Project(result, null, preferCoolify: true).Detection.DeclaredProcesses);
    }

    [Fact]
    public void AnUnreadPlan_AndAResultThatNeverLookedForProcesses_ListNone()
    {
        Assert.Empty(DetectionPlanProjector.Unread("could not read").Detection.DeclaredProcesses);
        Assert.Empty(DetectionPlanProjector.Project(WithProcesses(null), null, preferCoolify: true).Detection.DeclaredProcesses);
    }

    /// <summary>
    /// Plan item 3.41: every declared volume is listed with the one zero-downtime warning; a volume in the
    /// compose file a Coolify compose plan deploys also says Coolify takes it from that file itself.
    /// </summary>
    [Fact]
    public void DeclaredVolumes_CarryTheZeroDowntimeWarning_AndTheDeployedComposeFilesSayCoolifyOwnsThem()
    {
        var evidence = new Evidence("docker-compose.yml", "uploads", ExplicitConfigDetector, EvidenceTiers.ExplicitConfig);
        var result = new DetectionResult("abc123", 16, [], [], [], [], [], false, [],
            PlanShape: DeploymentPlanKind.CoolifyCompose, ComposePath: "docker-compose.yml",
            Volumes:
            [
                new DeclaredVolume("api", "api", "uploads", "/app/uploads", "docker-compose.yml", [evidence]),
                new DeclaredVolume("api", "api", "files", "/var/files", "render.yaml", [evidence]),
            ]);

        var listed = DetectionPlanProjector.Project(result, null, preferCoolify: true).Detection.DeclaredVolumes;

        Assert.Equal(
            [
                ("uploads", "/app/uploads", "api", (string?)"api", "docker-compose.yml", (string?)VolumeWarnings.ComposeManaged),
                ("files", "/var/files", "api", "api", "render.yaml", null),
            ],
            listed.Select(v => (v.Name, v.MountPath, v.ServiceName, v.UnitPath, v.DeclaredIn, v.Note)));
        Assert.All(listed, v => Assert.Equal(VolumeWarnings.ZeroDowntime, v.Warning));

        // Not a compose plan: Coolify reads no compose file, so no volume is its own.
        var single = DetectionPlanProjector.Project(result with { PlanShape = DeploymentPlanKind.CoolifySingle, ComposePath = null },
            null, preferCoolify: true).Detection.DeclaredVolumes;
        Assert.All(single, v => Assert.Null(v.Note));
        Assert.Equal(2, single.Count);
    }

    [Fact]
    public void AnUnreadPlan_AndAResultThatNeverLookedForVolumes_ListNone()
    {
        Assert.Empty(DetectionPlanProjector.Unread("could not read").Detection.DeclaredVolumes);
        Assert.Empty(DetectionPlanProjector.Project(WithProcesses(null), null, preferCoolify: true).Detection.DeclaredVolumes);
    }

    private const string ExplicitConfigDetector = "explicit-config";

    private static DetectionResult WithProcesses(params DeclaredProcess[]? processes) =>
        new("abc123", 14, [], [], [], [], [], false, [], Processes: processes);

    /// <summary>
    /// The iDaara repository: <c>iDaara.Server</c> builds and serves its own Angular app (<c>SpaRoot</c> is
    /// <c>..\idaara.client</c>), and a second, unrelated Angular site lives elsewhere in the repository.
    /// The plan paired the server with that other site as "site and API together", deploying a website
    /// that never calls this server and wiring the server's CORS and API URL to it.
    /// </summary>
    private static RepositorySnapshot ServerThatServesItsOwnSpa_BesideAnotherSite() => SnapshotFixture.Repo("o/r")
        .File("App.Server/App.Server.csproj", DotnetSpaClientMapperTests.SpaProxyCsproj(spaRoot: @"..\app.client\"))
        .Path("App.Server/Program.cs")
        .File("app.client/package.json", """
            {"name":"app-client","scripts":{"build":"ng build"},"dependencies":{"@angular/core":"^18.0.0"},
             "devDependencies":{"@angular/cli":"^18.0.0","@angular-devkit/build-angular":"^18.0.0"}}
            """)
        .Path("app.client/package-lock.json")
        .File("marketing/package.json", """
            {"name":"marketing","scripts":{"build":"ng build"},"dependencies":{"@angular/core":"^18.0.0"},
             "devDependencies":{"@angular/cli":"^18.0.0","@angular-devkit/build-angular":"^18.0.0"}}
            """)
        .Path("marketing/package-lock.json")
        .File("marketing/angular.json", """
            {"version":1,"projects":{"marketing":{"projectType":"application","root":"","sourceRoot":"src",
             "architect":{"build":{"builder":"@angular-devkit/build-angular:application","options":{"outputPath":"dist/marketing"}}}}}}
            """)
        .Build();

    [Fact]
    public void AServerThatServesItsOwnSpa_IsNotPairedWithAnotherWebsite()
    {
        var result = Pipeline.Detect(ServerThatServesItsOwnSpa_BesideAnotherSite(), []);
        var projection = DetectionPlanProjector.Project(result, NoDatabase, preferCoolify: true);

        Assert.Equal(DeploymentPlanKind.CoolifySingle, result.PlanShape);
        Assert.Empty(result.Ambiguities);
        var server = Assert.Single(projection.Plan.Parts);
        Assert.Equal(DeploymentPartRoles.Server, server.Role);
        Assert.Equal("App.Server", server.RootDirectory);
        Assert.Equal("app.client/package.json",
            Assert.Single(result.Units, u => u.AppRoot == "app.client").ManifestPath);
        Assert.Equal("App.Server/App.Server.csproj",
            Assert.Single(result.Units, u => u.AppRoot == "app.client").BuiltByManifest);
    }
}
