using System.Reflection;
using DeployAI.Api.Services.Detection;
using DeployAI.Core.Deployments;
using DeployAI.Core.Detection;
using DeployAI.Data;
using DeployAI.Infrastructure;
using DeployAI.Infrastructure.Detection;
using DeployAI.Infrastructure.GitHub;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using static DeployAI.Tests.Detection.DotnetWorkspaceMapperTests;

namespace DeployAI.Tests.Detection;

/// <summary>
/// The detection pipeline (plan item 1.13; research §6.1 steps 5–11): the workspace map, the Node and
/// .NET detectors, the explicit-config tier and the build-context resolver composed into the one
/// <see cref="DetectionResult"/> every consumer will read (DD-2).
///
/// The fixture numbers are research §6.4's; the D-numbers are incidents in
/// <c>docs/research/deployat-current-detection.md</c>. D1: a root <c>package.json</c> that only runs
/// husky made the repository root a Node server and the real .NET API was never looked for. D4: a
/// Turborepo root's <c>turbo start</c> was deployed as a server beside the real website. D8: a user's
/// Dockerfile's entry project was stored relative to its build context. D12: a Dockerfile's context
/// was guessed from the first segment of a COPY source. Each is pinned here at the level a deploy
/// would read it: which deployables, which roles, which plan.
/// </summary>
public class DetectionPipelineTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);

    private static readonly DetectionPipeline Pipeline = new();

    private static DetectionResult Detect(RepositorySnapshot snapshot) => Pipeline.Detect(snapshot, []);

    private static DeployableUnit Deployable(DetectionResult result, string appRoot) =>
        Assert.Single(result.Deployables, d => d.AppRoot == appRoot);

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

    // ---- Node ---------------------------------------------------------------------------------------

    [Fact]
    public void Fixture1_NextAtTheRoot_IsOneWebsite_OnDeployAtsDockerfile_BecauseNextInlinesItsPublicEnv()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("package.json", """
                {"name":"site",
                 "scripts":{"dev":"next dev","build":"next build","start":"next start"},
                 "dependencies":{"next":"14.2.0","react":"18.3.0","react-dom":"18.3.0"}}
                """)
            .Path("package-lock.json", 90_000)
            .File("next.config.js", "module.exports = {}")
            .Build());

        var site = Assert.Single(result.Deployables);
        Assert.Equal("", site.AppRoot);
        Assert.Equal("package.json", site.ManifestPath);
        Assert.Equal(UnitRole.Website, site.Role);
        AssertValue(site.Framework, "next", DetectionStatus.Detected);
        AssertValue(site.Build.Builder, Builder.OwnedDockerfile, DetectionStatus.Defaulted);
        Assert.Contains("NEXT_PUBLIC_*", site.Build.Builder.Reason);
        Assert.Contains("Nixpacks", site.Build.Builder.Reason);
        Assert.Equal("", site.Build.BuildContext.Value);
        AssertValue(site.Build.BuildCommand, "npm run build", DetectionStatus.Detected);
        AssertValue(site.Run.StartCommand, "npm run start", DetectionStatus.Detected);
        Assert.Equal(3000, site.Run.Port.Value);
        Assert.Equal(0.9, site.Confidence, 3);

        Assert.Equal(DeploymentPlanKind.CoolifySingle, result.PlanShape);
        Assert.Null(result.ComposePath);
        Assert.Empty(result.Ambiguities);
        AssertSettled(result);
        Assert.Equal(SnapshotFixture.DefaultSha, result.CommitSha);
        Assert.Equal(Pipeline.Version, result.PipelineVersion);
    }

    [Fact]
    public void Fixture2_PnpmTurbo_TheWebsiteBuildsFromTheRoot_WithTurbo_AndTheRootAndLibrariesDoNotDeploy()
    {
        var result = Detect(Fixture2());

        var web = Assert.Single(result.Deployables);
        Assert.Equal("apps/web", web.AppRoot);
        Assert.Equal("apps/web/package.json", web.ManifestPath);
        Assert.Equal(UnitRole.Website, web.Role);
        AssertValue(web.Build.BuildContext, "", DetectionStatus.Detected);
        AssertValue(web.Build.WorkingDirectory, "", DetectionStatus.Detected);
        AssertValue(web.Build.BuildCommand, "turbo run build --filter=web", DetectionStatus.Detected);
        AssertValue(web.Build.InstallCommand, "pnpm install --frozen-lockfile", DetectionStatus.Detected);

        // The units are all still in the result: they shape the context, they just do not deploy.
        Assert.Equal(["", "apps/web", "packages/tsconfig", "packages/ui"], result.Units.Select(u => u.AppRoot));
        Assert.Equal(DeploymentPlanKind.CoolifySingle, result.PlanShape);
        AssertSettled(result);
    }

    [Fact]
    public void Fixture3_TwoWebsitesOfEqualConfidence_AskWhichOneDeploys_AndThePlanWaitsForTheAnswer()
    {
        var result = Detect(Fixture3());

        Assert.Equal(["apps/api", "apps/docs", "apps/web"], result.Deployables.Select(d => d.AppRoot));
        Assert.Equal(UnitRole.Server, Deployable(result, "apps/api").Role);

        var question = Assert.Single(result.Ambiguities);
        Assert.Equal(SpecOverrideFields.Deploy, question.Field);
        Assert.Equal("", question.UnitPath);
        Assert.Equal(["apps/docs", "apps/web"], question.Candidates);
        Assert.Equal("more than one website could be the one you deploy", question.Reason);

        Assert.Equal(DeploymentPlanKind.Default, result.PlanShape);
        AssertSettled(result);
    }

    [Fact]
    public void Fixture4_NxShop_IsTheOneWebsite_TheE2eProjectAndTheLibrariesDoNotDeploy()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("package.json", """{"name":"org","private":true,"workspaces":["apps/*","libs/*"],"devDependencies":{"nx":"19.0.0"}}""")
            .Path("package-lock.json")
            .File("nx.json", "{}")
            .File("apps/shop/package.json", """{"name":"shop","scripts":{"build":"ng build"},"dependencies":{"@angular/core":"^18"}}""")
            .File("apps/shop/project.json", """{"name":"shop","projectType":"application","targets":{"build":{"executor":"@angular-devkit/build-angular:application"}}}""")
            .File("apps/shop-e2e/package.json", """{"name":"shop-e2e","devDependencies":{"@playwright/test":"^1.45.0"}}""")
            .File("libs/ui/package.json", """{"name":"@org/ui","peerDependencies":{"@angular/core":"^18"}}""")
            .File("libs/data/package.json", """{"name":"@org/data"}""")
            .Build());

        var shop = Assert.Single(result.Deployables);
        Assert.Equal("apps/shop", shop.AppRoot);
        Assert.Equal(UnitRole.Website, shop.Role);
        AssertValue(shop.Framework, "angular", DetectionStatus.Detected);
        Assert.Equal(DeploymentPlanKind.CoolifySingle, result.PlanShape);
    }

    [Fact]
    public void Fixture22_AStaticSite_IsAWebsiteServedFromItsOwnDirectory_EverythingDetectedFromIndexHtml()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("index.html", "<!doctype html><title>hi</title>")
            .Path("css/site.css")
            .Build());

        var site = Assert.Single(result.Deployables);
        Assert.Equal("", site.AppRoot);
        Assert.Equal(UnitRole.Website, site.Role);
        AssertValue(site.Framework, "static", DetectionStatus.Detected);
        AssertValue(site.Build.Builder, Builder.Static, DetectionStatus.Detected);
        AssertValue(site.Build.OutputDirectory, "", DetectionStatus.Detected);
        AssertValue(site.Build.BuildContext, "", DetectionStatus.Detected);
        Assert.All(
            new IReadOnlyList<Evidence>[] { site.Framework.Evidence, site.Build.Builder.Evidence, site.Build.OutputDirectory.Evidence },
            evidence => Assert.Contains(evidence, e => e.Path == "index.html"));
        Assert.Equal(DeploymentPlanKind.CoolifySingle, result.PlanShape);
    }

    [Fact]
    public void Fixture23_IsolatedClientAndServer_AreAFullStackPlan_EachBuiltFromItsOwnDirectory()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("client/package.json", """{"name":"client","scripts":{"build":"vite build"},"dependencies":{"react":"^18","react-dom":"^18"},"devDependencies":{"vite":"^5"}}""")
            .File("client/vite.config.ts", "export default defineConfig({})")
            .File("client/index.html", "<!doctype html><div id=root></div>")
            .Path("client/package-lock.json")
            .File("server/package.json", """{"name":"server","scripts":{"start":"node index.js"},"dependencies":{"express":"^4"}}""")
            .Path("server/yarn.lock")
            .Build());

        var client = Deployable(result, "client");
        Assert.Equal(UnitRole.Website, client.Role);
        AssertValue(client.Build.BuildContext, "client", DetectionStatus.Detected);
        AssertValue(client.Build.Builder, Builder.OwnedDockerfile, DetectionStatus.Defaulted);
        Assert.Contains("VITE_*", client.Build.Builder.Reason);

        var server = Deployable(result, "server");
        Assert.Equal(UnitRole.Server, server.Role);
        AssertValue(server.Build.BuildContext, "server", DetectionStatus.Detected);
        AssertValue(server.Build.Builder, Builder.Nixpacks, DetectionStatus.Defaulted);

        Assert.Equal(DeploymentPlanKind.CoolifyFullStack, result.PlanShape);
        AssertSettled(result);
    }

    [Fact]
    public void ExpressWithAVitestOnlyViteConfig_StillDeploys_AtConfidenceZero_KeepingTheRoleQuestion()
    {
        var result = Detect(ExpressWithVitest());

        var api = Assert.Single(result.Deployables);
        // The first candidate the detector offered; confidence 0 says it is a placeholder for the answer.
        Assert.Equal(UnitRole.Website, api.Role);
        Assert.Equal(0, api.Confidence);
        var question = Assert.Single(result.Ambiguities);
        Assert.Equal(SpecOverrideFields.Role, question.Field);
        Assert.Equal("", question.UnitPath);
        Assert.Equal(DeploymentPlanKind.CoolifySingle, result.PlanShape);
    }

    [Fact]
    public void D4_TheTurboRootWithAStartScript_IsNotAServer()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("package.json", """
                {"name":"turbo-root","private":true,"workspaces":["apps/*"],
                 "scripts":{"build":"turbo build","dev":"turbo dev","start":"turbo start"},
                 "dependencies":{"express":"^4"}}
                """)
            .Path("yarn.lock")
            .File("turbo.json", "{}")
            .File("apps/web/package.json", """{"name":"web","scripts":{"build":"next build","start":"next start"},"dependencies":{"next":"14.2.0"}}""")
            .Build());

        var web = Assert.Single(result.Deployables);
        Assert.Equal("apps/web", web.AppRoot);
        Assert.DoesNotContain(result.Deployables, d => d.Role == UnitRole.Server);
        Assert.Equal(DeploymentPlanKind.CoolifySingle, result.PlanShape);
    }

    // ---- .NET ---------------------------------------------------------------------------------------

    [Fact]
    public void Fixture8_TheApiIsTheServer_TheWorkerAWorker_LibrariesWidenTheContext_TestsAreExcluded()
    {
        var result = Detect(Fixture8());

        Assert.Equal(["src/Api", "src/Worker"], result.Deployables.Select(d => d.AppRoot));
        var api = Deployable(result, "src/Api");
        Assert.Equal(UnitRole.Server, api.Role);
        Assert.Equal("src/Api/Api.csproj", api.ManifestPath);
        AssertValue(api.Framework, "dotnet", DetectionStatus.Detected);
        AssertValue(api.Build.BuildContext, "src", DetectionStatus.Detected);
        AssertValue(api.Build.BuildCommand, "dotnet publish \"Api/Api.csproj\" -c Release -o out", DetectionStatus.Detected);
        AssertValue(api.Build.Builder, Builder.OwnedDockerfile, DetectionStatus.Defaulted);
        Assert.Equal(8080, api.Run.Port.Value);

        Assert.Equal(UnitRole.Worker, Deployable(result, "src/Worker").Role);
        Assert.DoesNotContain(result.Deployables, d => d.AppRoot.StartsWith("tests", StringComparison.Ordinal));

        // The worker deploys but is not part of the website/server plan.
        Assert.Equal(DeploymentPlanKind.CoolifySingle, result.PlanShape);
        AssertSettled(result);
    }

    [Fact]
    public void Fixture9_RootSln_TheApiUnderSrc_IsTheOneServer()
    {
        var result = Detect(Fixture9());

        var api = Assert.Single(result.Deployables);
        Assert.Equal("src/Api", api.AppRoot);
        Assert.Equal(UnitRole.Server, api.Role);
        AssertValue(api.Build.BuildContext, "src/Api", DetectionStatus.Detected);
        AssertValue(api.Build.BuildCommand, "dotnet publish \"Api.csproj\" -c Release -o out", DetectionStatus.Detected);
        Assert.Equal(DeploymentPlanKind.CoolifySingle, result.PlanShape);
        AssertSettled(result);
    }

    [Fact]
    public void Fixture11_BackendSrcWithNoSolution_PlusAnAngularFrontend_IsFullStack_WithTheServerBuiltFromBackendSrc()
    {
        var result = Detect(Fixture11());

        Assert.Equal(["backend/src/YemenHub.Api", "frontend"], result.Deployables.Select(d => d.AppRoot));
        var api = Deployable(result, "backend/src/YemenHub.Api");
        Assert.Equal(UnitRole.Server, api.Role);
        Assert.Equal("backend/src/YemenHub.Api/YemenHub.Api.csproj", api.ManifestPath);
        AssertValue(api.Build.BuildContext, "backend/src", DetectionStatus.Detected);

        var frontend = Deployable(result, "frontend");
        Assert.Equal(UnitRole.Website, frontend.Role);
        AssertValue(frontend.Framework, "angular", DetectionStatus.Detected);

        Assert.Equal(DeploymentPlanKind.CoolifyFullStack, result.PlanShape);
    }

    [Fact]
    public void Fixture36_BlazorWasm_IsAWebsitePublishingStaticFiles()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("Client/Client.csproj", """<Project Sdk="Microsoft.NET.Sdk.BlazorWebAssembly"><PropertyGroup><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>""")
            .Build());

        var client = Assert.Single(result.Deployables);
        Assert.Equal(UnitRole.Website, client.Role);
        AssertValue(client.Framework, "blazor-wasm", DetectionStatus.Detected);
        AssertValue(client.Build.OutputDirectory, "Client/out/wwwroot", DetectionStatus.Detected);
        AssertValue(client.RuntimeVersion, "net8.0", DetectionStatus.Detected);
        Assert.Equal(DeploymentPlanKind.CoolifySingle, result.PlanShape);
    }

    [Fact]
    public void Fixture37_AConsoleSeederBesideTheApi_IsAJob_AndTheApiIsTheOneServer()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("Api/Api.csproj", Web())
            .File("Seeder/Seeder.csproj", """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net8.0</TargetFramework></PropertyGroup></Project>""")
            .Build());

        Assert.Equal(UnitRole.Server, Deployable(result, "Api").Role);
        Assert.Equal(UnitRole.Job, Deployable(result, "Seeder").Role);
        Assert.Single(result.Deployables, d => d.Role == UnitRole.Server);
        Assert.Equal(DeploymentPlanKind.CoolifySingle, result.PlanShape);
    }

    [Fact]
    public void D1_AHuskyPackageJsonAtTheRoot_IsNotAServer_TheApiUnderSrcIs()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("package.json", """
                {"name":"myapp","private":true,"scripts":{"prepare":"husky install"},
                 "devDependencies":{"husky":"^9","@commitlint/cli":"^19"}}
                """)
            .Path("package-lock.json")
            .File("MyApp.sln", Sln(@"src\MyApp.Api\MyApp.Api.csproj"))
            .File("src/MyApp.Api/MyApp.Api.csproj", Web())
            .Build());

        var api = Assert.Single(result.Deployables);
        Assert.Equal("src/MyApp.Api", api.AppRoot);
        Assert.Equal(UnitRole.Server, api.Role);
        Assert.Equal("src/MyApp.Api/MyApp.Api.csproj", api.ManifestPath);
        Assert.Equal(DeploymentPlanKind.CoolifySingle, result.PlanShape);
    }

    // ---- Explicit configuration -----------------------------------------------------------------

    [Fact]
    public void Fixture21_TheUsersDockerfile_WinsOverNext_AndItsContextAndPortAreUsed()
    {
        var result = Detect(DockerfileEvidenceReaderTests.Fixture21());

        var site = Assert.Single(result.Deployables);
        Assert.Equal("", site.AppRoot);
        Assert.Equal(UnitRole.Website, site.Role);
        AssertValue(site.Framework, "next", DetectionStatus.Detected);
        AssertValue(site.Build.Builder, Builder.UserDockerfile, DetectionStatus.Detected);
        Assert.Contains(site.Build.Builder.Evidence, e => e.Path == "Dockerfile");
        AssertValue(site.Build.DockerfilePath, "Dockerfile", DetectionStatus.Detected);
        AssertValue(site.Build.BuildContext, "", DetectionStatus.Detected);
        AssertValue(site.Run.Port, 3000, DetectionStatus.Detected);
        Assert.Contains(site.Run.Port.Evidence, e => e.Path == "Dockerfile");
        Assert.Equal(DeploymentPlanKind.CoolifySingle, result.PlanShape);
        AssertSettled(result);
    }

    [Fact]
    public void D8_Mirqab_TheRootDockerfileBuildsTheApiUnderSrc_FromTheRoot_AndTheDevComposeIsOnlyEvidence()
    {
        var result = Detect(SnapshotFixture.Repo("o/mirqab")
            .File("Dockerfile", """
                FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
                WORKDIR /src
                COPY src/Mirqab.Api/Mirqab.Api.csproj src/Mirqab.Api/
                COPY src/Mirqab.Domain/Mirqab.Domain.csproj src/Mirqab.Domain/
                RUN dotnet restore src/Mirqab.Api/Mirqab.Api.csproj
                COPY . .
                RUN dotnet publish src/Mirqab.Api/Mirqab.Api.csproj -c Release -o /app

                FROM mcr.microsoft.com/dotnet/aspnet:8.0
                WORKDIR /app
                COPY --from=build /app .
                EXPOSE 8080
                ENTRYPOINT ["dotnet", "Mirqab.Api.dll"]
                """)
            .File("src/Mirqab.Api/Mirqab.Api.csproj", Web(@"..\Mirqab.Domain\Mirqab.Domain.csproj"))
            .File("src/Mirqab.Domain/Mirqab.Domain.csproj", Lib())
            .File("client/package.json", """{"name":"client","scripts":{"build":"ng build"},"dependencies":{"@angular/core":"^18"}}""")
            .Path("client/package-lock.json")
            .File("docker-compose.yml", "services:\n  db:\n    image: postgres:16\n    ports:\n      - \"5432:5432\"\n")
            .Build());

        Assert.Equal(["client", "src/Mirqab.Api"], result.Deployables.Select(d => d.AppRoot));
        var api = Deployable(result, "src/Mirqab.Api");
        Assert.Equal(UnitRole.Server, api.Role);
        Assert.Equal("src/Mirqab.Api/Mirqab.Api.csproj", api.ManifestPath);
        AssertValue(api.Build.Builder, Builder.UserDockerfile, DetectionStatus.Detected);
        AssertValue(api.Build.DockerfilePath, "Dockerfile", DetectionStatus.Detected);
        AssertValue(api.Build.BuildContext, "", DetectionStatus.Detected);
        AssertValue(api.Run.Port, 8080, DetectionStatus.Detected);
        Assert.Contains(api.Run.Port.Evidence, e => e.Path == "Dockerfile");

        Assert.Equal(DeploymentPlanKind.CoolifyFullStack, result.PlanShape);
        Assert.Null(result.ComposePath);
        AssertSettled(result);
    }

    [Fact]
    public void D12_AnAppsApiDockerfileCopyingFromTheRoot_BuildsFromTheRoot()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("apps/api/Dockerfile", "FROM node:20\nWORKDIR /app\nCOPY apps/api/package.json ./\nRUN npm install\nCOPY apps/api/ ./\nEXPOSE 4000\nCMD [\"node\", \"index.js\"]\n")
            .File("apps/api/package.json", """{"name":"api","scripts":{"start":"node index.js"},"dependencies":{"express":"^4"}}""")
            .Path("apps/api/package-lock.json")
            .Path("apps/api/index.js")
            .Build());

        var api = Assert.Single(result.Deployables);
        Assert.Equal("apps/api", api.AppRoot);
        Assert.Equal(UnitRole.Server, api.Role);
        AssertValue(api.Build.Builder, Builder.UserDockerfile, DetectionStatus.Detected);
        AssertValue(api.Build.BuildContext, "", DetectionStatus.Detected);
        AssertValue(api.Build.DockerfilePath, "apps/api/Dockerfile", DetectionStatus.Detected);
        AssertValue(api.Run.Port, 4000, DetectionStatus.Detected);
        AssertSettled(result);
    }

    [Fact]
    public void AUserDockerfileWhoseContextCannotBeTold_AsksWhereToBuildFrom_AndMakesTheResultInconclusive()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("api/Dockerfile", "FROM node:20\nWORKDIR /app\nCOPY api/package.json ./\nCOPY shared/ ./shared/\nRUN npm install\nEXPOSE 4000\nCMD [\"node\", \"index.js\"]\n")
            .File("api/package.json", """{"name":"api","scripts":{"start":"node index.js"},"dependencies":{"express":"^4"}}""")
            .Truncated("shared")
            .Build());

        var api = Assert.Single(result.Deployables);
        Assert.Equal(DetectionStatus.Inconclusive, api.Build.BuildContext.Status);
        var question = Assert.Single(result.Ambiguities, a => a.Field == SpecOverrideFields.BuildContext);
        Assert.Equal("api", question.UnitPath);
        Assert.Equal(["api", ""], question.Candidates);
        Assert.True(result.IsInconclusive);
        Assert.NotEmpty(result.InconclusiveReasons);
    }

    [Fact]
    public void AUserDockerfileThatMatchesNoUnit_IsItsOwnServer_AtHalfConfidence()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("Dockerfile", "FROM python:3.12\nWORKDIR /app\nCOPY . .\nEXPOSE 8000\nCMD [\"python\", \"app.py\"]\n")
            .Path("app.py")
            .Build());

        var app = Assert.Single(result.Deployables);
        Assert.Equal("", app.AppRoot);
        Assert.Equal(UnitRole.Server, app.Role);
        Assert.Equal(0.5, app.Confidence, 3);
        AssertValue(app.Framework, "docker", DetectionStatus.Detected);
        AssertValue(app.Build.Builder, Builder.UserDockerfile, DetectionStatus.Detected);
        AssertValue(app.Run.Port, 8000, DetectionStatus.Detected);
        Assert.Equal(DeploymentPlanKind.CoolifySingle, result.PlanShape);
    }

    [Fact]
    public void Fixture20_AComposeFileThatBuildsBothApps_IsTheComposePlan_AndItsImagesAreNotDeployables()
    {
        var result = Detect(Fixture20(compose: """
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
            """));

        Assert.Equal(["api", "web"], result.Deployables.Select(d => d.AppRoot));
        Assert.Equal(UnitRole.Website, Deployable(result, "web").Role);
        Assert.Equal(UnitRole.Server, Deployable(result, "api").Role);
        Assert.Equal(DeploymentPlanKind.CoolifyCompose, result.PlanShape);
        Assert.Equal("compose.yaml", result.ComposePath);
        AssertSettled(result);
    }

    [Fact]
    public void Fixture20_ADevComposeWithOnlyImages_IsEvidenceOnly_TheAppsAreFullStack()
    {
        var result = Detect(Fixture20(compose: """
            services:
              db:
                image: postgres:16
              redis:
                image: redis:7
            """));

        Assert.Equal(["api", "web"], result.Deployables.Select(d => d.AppRoot));
        Assert.Equal(DeploymentPlanKind.CoolifyFullStack, result.PlanShape);
        Assert.Null(result.ComposePath);
    }

    // ---- Inconclusiveness -------------------------------------------------------------------------

    [Fact]
    public void Fixture32_ATruncatedListing_IsInconclusive_WithReasons_AndKeepsWhatItSaw()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("package.json", """{"name":"acme","private":true,"workspaces":["apps/*","packages/*"]}""")
            .Path("package-lock.json")
            .File("apps/web/package.json", """{"name":"web","scripts":{"build":"next build","start":"next start"},"dependencies":{"next":"14.2.0"}}""")
            .Truncated("packages")
            .Build());

        Assert.True(result.IsInconclusive);
        Assert.Contains(result.InconclusiveReasons, r => r.Contains("packages", StringComparison.Ordinal));
        Assert.Equal("apps/web", Assert.Single(result.Deployables).AppRoot);
    }

    [Fact]
    public void Fixture32_AWholeTreeTruncatedWithNothingSeen_IsNeverNoAppFound()
    {
        var result = Detect(SnapshotFixture.Repo("o/r").Truncated().Build());

        Assert.Empty(result.Deployables);
        Assert.True(result.IsInconclusive);
        Assert.NotEmpty(result.InconclusiveReasons);
        Assert.Null(result.PlanShape);
    }

    [Fact]
    public void AnUnreadableManifestWithNothingElseToDeploy_IsInconclusive_NotEmpty()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .Path("package.json")
            .Unreadable("package.json", UnreadableReason.ReadFailed, "403")
            .Build());

        Assert.Empty(result.Deployables);
        Assert.True(result.IsInconclusive);
        Assert.Contains(result.InconclusiveReasons, r => r.Contains("package.json", StringComparison.Ordinal));
    }

    [Fact]
    public void ARubyApp_IsNoLongerAnEcosystemDeployAtCannotDetect()
    {
        // Python (1.37), then Go (1.40), then PHP (2.8), then Ruby (2.11) were this test's ecosystem until
        // detected. No manifest the map reads is undetectable any more; the projector's handling of one
        // is pinned with a synthetic unit in DetectionPlanProjectorTests.
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("Gemfile", "source 'https://rubygems.org'\ngem 'rails', '~> 7.1'\n")
            .Path("config/application.rb")
            .Build());

        Assert.Equal(20, result.PipelineVersion);
        Assert.Equal("rails", Assert.Single(result.Deployables).Framework.Value);
        Assert.DoesNotContain(result.InconclusiveReasons, r => r.Contains("cannot detect", StringComparison.Ordinal));
    }

    [Fact]
    public void ARubyGemfileThatServesNothing_SaysWhatItIs_NotCannotDetectRuby()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("Gemfile", "source 'https://rubygems.org'\ngem 'rails', '~> 7.1'\n")
            .Build());

        Assert.Empty(result.Deployables);
        Assert.DoesNotContain(result.InconclusiveReasons, r => r.Contains("cannot detect Ruby", StringComparison.Ordinal));
        Assert.NotNull(Assert.Single(result.Units).NotDeployedReason);
    }

    [Fact]
    public void DetectableEcosystems_IncludeGoRustPhpRubyJavaElixirAndDeno()
    {
        Assert.Equal(
            new[] { Ecosystem.Node, Ecosystem.DotNet, Ecosystem.Python, Ecosystem.Go, Ecosystem.Rust, Ecosystem.Php, Ecosystem.Ruby, Ecosystem.Java, Ecosystem.Elixir, Ecosystem.Deno, Ecosystem.Static }.Order(),
            DetectionPipeline.DetectableEcosystems.Order());
    }

    [Fact]
    public void AFreshApp_IsNoLongerAnEcosystemDeployAtCannotDetect()
    {
        // Version 10 never read deno.json: a Fresh repository planned nothing, with no word why (plan item 2.23).
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("deno.json", """{"tasks":{"start":"deno run -A main.ts"},"imports":{"$fresh/":"https://deno.land/x/fresh@1.6.8/"}}""")
            .Path("main.ts")
            .Build());

        Assert.Equal(20, result.PipelineVersion);
        Assert.Equal("fresh", Assert.Single(result.Deployables).Framework.Value);
        Assert.DoesNotContain(result.InconclusiveReasons, r => r.Contains("cannot detect", StringComparison.Ordinal));
    }

    [Fact]
    public void AnElysiaAppOnBun_IsOneNixpacksServer_WithItsStartSettled()
    {
        // Version 11 matched nothing in an Elysia package with no start script: Bun's idiom is
        // `bun run src/index.ts`, and the repository planned nothing (plan item 2.25).
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("package.json", """{"name":"api","module":"src/index.ts","dependencies":{"elysia":"^1.1.0"}}""")
            .Path("bun.lockb")
            .Path("src/index.ts")
            .Build());

        Assert.Equal(20, result.PipelineVersion);
        var server = Assert.Single(result.Deployables);
        Assert.Equal(UnitRole.Server, server.Role);
        Assert.Equal("elysia", server.Framework.Value);
        AssertValue(server.Build.Builder, Builder.Nixpacks, DetectionStatus.Defaulted);
        AssertValue(server.Run.StartCommand, "bun run src/index.ts", DetectionStatus.Detected);
    }

    [Fact]
    public void AHonoCloudflareWorker_IsNotDeployed_AndTheUnitSaysWhy()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("package.json", """{"name":"worker","scripts":{"deploy":"wrangler deploy"},"dependencies":{"hono":"^4"},"devDependencies":{"wrangler":"^3"}}""")
            .Path("package-lock.json")
            .File("wrangler.toml", "name = \"worker\"\nmain = \"src/index.ts\"\n")
            .Path("src/index.ts")
            .Build());

        Assert.Empty(result.Deployables);
        Assert.Equal("a Cloudflare Worker; DeployAt does not deploy Workers", Assert.Single(result.Units).NotDeployedReason);
    }

    [Fact]
    public void APhoenixApp_IsNoLongerAnEcosystemDeployAtCannotDetect()
    {
        // Version 9 never read mix.exs: a Phoenix repository planned nothing, with no word why (plan item 2.20).
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("mix.exs", "defmodule Hello.MixProject do\n  use Mix.Project\n  def project, do: [app: :hello, deps: deps()]\n  defp deps, do: [{:phoenix, \"~> 1.7\"}]\nend\n")
            .Build());

        Assert.Equal(20, result.PipelineVersion);
        Assert.Equal("phoenix", Assert.Single(result.Deployables).Framework.Value);
        Assert.DoesNotContain(result.InconclusiveReasons, r => r.Contains("cannot detect", StringComparison.Ordinal));
    }

    [Fact]
    public void ASpringBootApp_IsNoLongerAnEcosystemDeployAtCannotDetect()
    {
        // Version 8 never read pom.xml at all: a Spring Boot repository planned nothing, with no word why.
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("pom.xml", """
                <project><artifactId>demo</artifactId>
                  <parent><groupId>org.springframework.boot</groupId><artifactId>spring-boot-starter-parent</artifactId><version>3.3.0</version><relativePath/></parent>
                  <dependencies><dependency><groupId>org.springframework.boot</groupId><artifactId>spring-boot-starter-web</artifactId></dependency></dependencies>
                </project>
                """)
            .Build());

        Assert.Equal(20, result.PipelineVersion);
        Assert.Equal("spring-boot", Assert.Single(result.Deployables).Framework.Value);
        Assert.DoesNotContain(result.InconclusiveReasons, r => r.Contains("cannot detect", StringComparison.Ordinal));
    }

    [Fact]
    public void AMultiModuleSpringBootBuild_IsNoLongerOnlyAParentAndUndecidedModules()
    {
        // Version 12 called the aggregator Tooling and left its web module undecided: nothing deployed (plan item 2.27).
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("pom.xml", "<project><artifactId>shop</artifactId><version>1.0.0</version><packaging>pom</packaging><modules><module>api</module></modules></project>")
            .File("api/pom.xml", """
                <project><parent><artifactId>shop</artifactId><version>1.0.0</version></parent><artifactId>shop-api</artifactId>
                  <dependencies><dependency><groupId>org.springframework.boot</groupId><artifactId>spring-boot-starter-web</artifactId></dependency></dependencies>
                  <build><plugins><plugin><artifactId>spring-boot-maven-plugin</artifactId></plugin></plugins></build>
                </project>
                """)
            .Build());

        Assert.Equal(20, result.PipelineVersion);
        var app = Assert.Single(result.Deployables);
        Assert.Equal("api", app.AppRoot);
        Assert.Equal("", app.Build.BuildContext.Value);
    }

    // ---- PHP (plan item 2.8)---------------------------------------------------------------------

    /// <summary>
    /// Fixture 34's shape. Before 2.8 the package.json that only builds Laravel's Vite assets deployed as a
    /// static Vite website serving 'dist' — which laravel-vite-plugin never writes — and the PHP app itself
    /// was silently dropped. Now it is one Laravel server whose build runs the asset build, and the Node
    /// unit says what it is: two deployables on one app root would also leave a deploy target bound by app
    /// root unable to tell which it is.
    /// </summary>
    [Fact]
    public void ALaravelAppWithAVitePackageJson_IsOneServer_AndTheNodeUnitIsItsAssetBuild()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("composer.json", """{"name":"acme/shop","require":{"php":"^8.2","laravel/framework":"^11.0"}}""")
            .Path("composer.lock")
            .Path("artisan")
            .File("package.json", """{"private":true,"type":"module","scripts":{"dev":"vite","build":"vite build"},"devDependencies":{"vite":"^5.0","laravel-vite-plugin":"^1.0"}}""")
            .Path("pnpm-lock.yaml")
            .Path("public/index.php")
            .Build());

        var server = Assert.Single(result.Deployables);
        Assert.Equal("", server.AppRoot);
        Assert.Equal(UnitRole.Server, server.Role);
        Assert.Equal("composer.json", server.ManifestPath);
        AssertValue(server.Framework, "laravel", DetectionStatus.Detected);
        AssertValue(server.Build.Builder, Builder.Nixpacks, DetectionStatus.Defaulted);
        // The asset build runs with the Node workspace's own manager.
        AssertValue(server.Build.BuildCommand, "pnpm run build", DetectionStatus.Detected);

        var node = Assert.Single(result.Units, u => u.Ecosystem == Ecosystem.Node);
        Assert.Equal(UnitKind.Tooling, node.Kind);
        Assert.Equal("builds the Laravel app's front-end assets; the PHP app's build runs it", node.NotDeployedReason);
        Assert.Equal(DeploymentPlanKind.CoolifySingle, result.PlanShape);
        Assert.Equal(20, result.PipelineVersion);
        AssertSettled(result);
    }

    [Fact]
    public void ALaravelAppWhoseComposerJsonCouldNotBeRead_DoesNotDeployItsVitePackageJsonAsAWebsite()
    {
        // composer.json unread: the PHP side is inconclusive, but artisan and laravel-vite-plugin say the
        // package.json is a Laravel asset build. Deploying it as a static site serving 'dist' is fixture 34.
        var result = Detect(SnapshotFixture.Repo("o/r")
            .Unreadable("composer.json", UnreadableReason.ReadFailed)
            .Path("artisan")
            .File("package.json", """{"private":true,"scripts":{"dev":"vite","build":"vite build"},"devDependencies":{"vite":"^5.0","laravel-vite-plugin":"^1.0"}}""")
            .Build());

        Assert.Empty(result.Deployables);
        Assert.True(result.IsInconclusive);
        var node = Assert.Single(result.Units, u => u.Ecosystem == Ecosystem.Node);
        Assert.Equal(UnitKind.Tooling, node.Kind);
        Assert.Contains("composer.json", node.NotDeployedReason);
    }

    [Fact]
    public void ANodeServerBesideASymfonyApp_IsNotDeployed_ButTheReasonDoesNotClaimItBuildsAssets()
    {
        // One app root deploys one app (DeclaredProcess remarks). The reason must not assert what was never
        // checked: this package.json is an Express server, not an asset build.
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("composer.json", """{"require":{"php":">=8.1","symfony/framework-bundle":"7.0.*"}}""")
            .Path("public/index.php")
            .File("package.json", """{"name":"api","scripts":{"start":"node server.js"},"dependencies":{"express":"^4.19.0"}}""")
            .Path("server.js")
            .Build());

        var server = Assert.Single(result.Deployables);
        Assert.Equal("composer.json", server.ManifestPath);
        var node = Assert.Single(result.Units, u => u.Ecosystem == Ecosystem.Node);
        Assert.NotNull(node.NotDeployedReason);
        Assert.DoesNotContain("front-end assets", node.NotDeployedReason, StringComparison.Ordinal);
        Assert.Contains("PHP", node.NotDeployedReason, StringComparison.Ordinal);
    }

    [Fact]
    public void ALaravelAppWhosePackageJsonOnlyRunsVite_WithoutThePlugin_IsStillOneServer()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("composer.json", """{"require":{"laravel/framework":"^10.0"}}""")
            .Path("artisan")
            .File("package.json", """{"private":true,"scripts":{"dev":"vite","build":"vite build"},"devDependencies":{"vite":"^5.0"}}""")
            .Path("package-lock.json")
            .Build());

        var server = Assert.Single(result.Deployables);
        Assert.Equal(UnitRole.Server, server.Role);
        AssertValue(server.Framework, "laravel", DetectionStatus.Detected);
        AssertValue(server.Build.BuildCommand, "npm run build", DetectionStatus.Detected);
        Assert.Equal(UnitKind.Tooling, Assert.Single(result.Units, u => u.Ecosystem == Ecosystem.Node).Kind);
    }

    /// <summary>
    /// Plan item 1.37. A Flask API beside a Vite site was the shape that made the deployment plan fall
    /// back to the legacy classifier: detection put the API in Undetectable and planned the website alone.
    /// </summary>
    [Fact]
    public void AViteSiteBesideAFlaskApi_IsTwoDeployables_WithNoUndetectableReason()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("web/package.json", """{"name":"web","scripts":{"build":"vite build"},"dependencies":{"react":"^18"},"devDependencies":{"vite":"^5"}}""")
            .Path("web/package-lock.json")
            .File("api/requirements.txt", "flask==3.0.0\ngunicorn\n")
            .Path("api/app.py")
            .Build());

        Assert.Equal(["api", "web"], result.Deployables.Select(d => d.AppRoot));
        Assert.Equal(UnitRole.Server, Deployable(result, "api").Role);
        Assert.Equal(UnitRole.Website, Deployable(result, "web").Role);
        Assert.DoesNotContain(result.InconclusiveReasons, r => r.Contains("cannot detect", StringComparison.Ordinal));
        Assert.Equal(DeploymentPlanKind.CoolifyFullStack, result.PlanShape);
    }

    [Fact]
    public void AnEmptyRepository_HasNothingToDeploy_AndIsNotInconclusive()
    {
        var result = Detect(SnapshotFixture.Repo("o/r").File("README.md", "# hi").Build());

        Assert.Empty(result.Deployables);
        Assert.Null(result.PlanShape);
        AssertSettled(result);
    }

    // ---- Ranking ------------------------------------------------------------------------------------

    [Fact]
    public void AWebsiteUnderExamples_IsDownRanked_SoTheRealOneDeploysWithNoQuestion()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("package.json", """{"name":"site","scripts":{"build":"next build","start":"next start"},"dependencies":{"next":"14.2.0"}}""")
            .Path("package-lock.json")
            .File("examples/basic/package.json", """{"name":"basic","scripts":{"build":"next build","start":"next start"},"dependencies":{"next":"14.2.0"}}""")
            .Build());

        Assert.True(Deployable(result, "examples/basic").Confidence <= 0.3);
        Assert.DoesNotContain(result.Ambiguities, a => a.Field == SpecOverrideFields.Deploy);
        Assert.Equal(DeploymentPlanKind.CoolifySingle, result.PlanShape);
    }

    // ---- Overrides ----------------------------------------------------------------------------------

    [Fact]
    public void APortOverride_IsApplied_AndMatchesTheContract()
    {
        var snapshot = Fixture1();
        var raw = Detect(snapshot);
        var port = Assert.Single(raw.Deployables).Run.Port;
        var ov = new SpecOverride("", SpecOverrideFields.Port, "8081", port.Fingerprint(), "user-1", At);

        var result = Pipeline.Detect(snapshot, [ov]);

        var site = Assert.Single(result.Deployables);
        AssertValue(site.Run.Port, 8081, DetectionStatus.UserSet);
        Assert.False(site.Run.Port.RepositoryChangedSinceChosen);
        Assert.Equal([ov], result.OverridesApplied);
        Assert.Equal(
            DetectionJson.SerializeResult(DetectionOverrides.Apply(raw, [ov])),
            DetectionJson.SerializeResult(result));
    }

    [Fact]
    public void ARoleOverride_SettlesTheRoleQuestion()
    {
        var ov = new SpecOverride("", SpecOverrideFields.Role, "server", "", "user-1", At);

        var result = Pipeline.Detect(ExpressWithVitest(), [ov]);

        var api = Assert.Single(result.Deployables);
        Assert.Equal(UnitRole.Server, api.Role);
        Assert.Equal(1, api.Confidence);
        Assert.DoesNotContain(result.Ambiguities, a => a.Field == SpecOverrideFields.Role);
        Assert.Equal([ov], result.OverridesApplied);
    }

    [Fact]
    public void AnOverrideSetAgainstOtherEvidence_SaysTheRepositoryChangedSinceItWasChosen()
    {
        var ov = new SpecOverride("", SpecOverrideFields.Port, "8081", "fingerprint-of-an-older-commit", "user-1", At);

        var result = Pipeline.Detect(Fixture1(), [ov]);

        var port = Assert.Single(result.Deployables).Run.Port;
        AssertValue(port, 8081, DetectionStatus.UserSet);
        Assert.True(port.RepositoryChangedSinceChosen);
    }

    // ---- The plan follows the user's answers ------------------------------------------------------
    //
    // Review of 1.13: the plan shape was chosen once, before overrides, and never again — so the user
    // answered "which website deploys" and the plan went on waiting for the answer. These go through
    // Detect with overrides, and through DetectionOverrides.Apply on the cached raw result, because
    // that is the path a consumer reading the snapshot store takes.

    [Fact]
    public void Fixture3_AnsweringWhichWebsiteDeploys_GivesTheFullStackPlan()
    {
        var snapshot = Fixture3();
        var raw = Detect(snapshot);
        SpecOverride[] answers =
        [
            new("apps/web", SpecOverrideFields.Deploy, "true", "", "user-1", At),
            new("apps/docs", SpecOverrideFields.Deploy, "false", "", "user-1", At),
        ];

        var result = Pipeline.Detect(snapshot, answers);

        Assert.Equal(["apps/api", "apps/web"], result.Deployables.Select(d => d.AppRoot));
        Assert.DoesNotContain(result.Ambiguities, a => a.Field == SpecOverrideFields.Deploy);
        Assert.Equal(DeploymentPlanKind.CoolifyFullStack, result.PlanShape);
        Assert.Equal(
            DetectionJson.SerializeResult(DetectionOverrides.Apply(raw, answers)),
            DetectionJson.SerializeResult(result));
    }

    [Fact]
    public void Fixture3_ChoosingOneWebsite_IsTheAnswer_EvenWithTheOtherStillDetected()
    {
        var ov = new SpecOverride("apps/web", SpecOverrideFields.Deploy, "true", "", "user-1", At);

        var result = Pipeline.Detect(Fixture3(), [ov]);

        // apps/docs is still found; it is just not the website this plan deploys, and the user said so.
        Assert.Contains(result.Deployables, d => d.AppRoot == "apps/docs");
        Assert.DoesNotContain(result.Ambiguities, a => a.Field == SpecOverrideFields.Deploy);
        Assert.Equal(DeploymentPlanKind.CoolifyFullStack, result.PlanShape);
    }

    [Fact]
    public void AFullStackPlan_WhoseServerTheUserTurnsOff_IsASingleApp()
    {
        var snapshot = ClientAndServer();
        Assert.Equal(DeploymentPlanKind.CoolifyFullStack, Detect(snapshot).PlanShape);
        var ov = new SpecOverride("server", SpecOverrideFields.Deploy, "false", "", "user-1", At);

        var result = Pipeline.Detect(snapshot, [ov]);

        Assert.Equal("client", Assert.Single(result.Deployables).AppRoot);
        Assert.Equal(DeploymentPlanKind.CoolifySingle, result.PlanShape);
    }

    [Fact]
    public void AnApiWhoseRoleIsAQuestion_KeepsThePlanWaiting_AndAnsweringItGivesTheFullStackPlan()
    {
        var snapshot = NextBesideExpressWithVitest();

        // Raw: the api is a confidence-0 placeholder. It must not lose to the website silently and
        // leave the plan saying "one app": the plan waits on the role question instead.
        var raw = Detect(snapshot);
        Assert.Equal(["api", "web"], raw.Deployables.Select(d => d.AppRoot));
        Assert.Contains(raw.Ambiguities, a => a.Field == SpecOverrideFields.Role && a.UnitPath == "api");
        Assert.Equal(DeploymentPlanKind.Default, raw.PlanShape);

        var ov = new SpecOverride("api", SpecOverrideFields.Role, "server", "", "user-1", At);
        var result = Pipeline.Detect(snapshot, [ov]);

        Assert.Equal(UnitRole.Server, Deployable(result, "api").Role);
        Assert.DoesNotContain(result.Ambiguities, a => a.Field == SpecOverrideFields.Role);
        Assert.Equal(DeploymentPlanKind.CoolifyFullStack, result.PlanShape);
    }

    [Fact]
    public void AComposePlan_WithOneAppTurnedOff_IsASingleApp()
    {
        var snapshot = Fixture20(compose: "services:\n  web:\n    build: ./web\n  api:\n    build: ./api\n");
        Assert.Equal(DeploymentPlanKind.CoolifyCompose, Detect(snapshot).PlanShape);
        var ov = new SpecOverride("api", SpecOverrideFields.Deploy, "false", "", "user-1", At);

        var result = Pipeline.Detect(snapshot, [ov]);

        Assert.Equal("web", Assert.Single(result.Deployables).AppRoot);
        Assert.Equal(DeploymentPlanKind.CoolifySingle, result.PlanShape);
        Assert.Null(result.ComposePath);
    }

    // ---- What may join a plan without being asked -------------------------------------------------

    [Fact]
    public void ADevContainerDockerfile_IsNeverADeployable_NorABuildForTheApp()
    {
        // .devcontainer/Dockerfile is the editor's container, in a very large share of real repositories.
        // Read as "a Dockerfile no app accounts for", it became a server, made the plan full stack with
        // a dev container as its API, and — having no EXPOSE — marked the whole result inconclusive.
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("package.json", """{"name":"site","scripts":{"build":"next build","start":"next start"},"dependencies":{"next":"14.2.0"}}""")
            .Path("package-lock.json")
            .File(".devcontainer/Dockerfile", "FROM mcr.microsoft.com/devcontainers/typescript-node:20\nRUN npm i -g pnpm\n")
            .File(".devcontainer/devcontainer.json", """{"build":{"dockerfile":"Dockerfile"}}""")
            .Build());

        var site = Assert.Single(result.Deployables);
        Assert.Equal("", site.AppRoot);
        AssertValue(site.Build.Builder, Builder.OwnedDockerfile, DetectionStatus.Defaulted);
        Assert.Equal(DeploymentPlanKind.CoolifySingle, result.PlanShape);
        AssertSettled(result);
    }

    [Fact]
    public void AServerUnderExamples_DoesNotJoinThePlan_UntilTheUserSaysItDeploys()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("package.json", """{"name":"site","scripts":{"build":"next build","start":"next start"},"dependencies":{"next":"14.2.0"}}""")
            .Path("package-lock.json")
            .File("examples/api/package.json", """{"name":"example-api","scripts":{"start":"node index.js"},"dependencies":{"express":"^4"}}""")
            .Build();

        var result = Detect(snapshot);

        // Still found, down-ranked, and not deployed as the site's API.
        Assert.True(Deployable(result, "examples/api").Confidence <= 0.3);
        Assert.Equal(DeploymentPlanKind.CoolifySingle, result.PlanShape);
        Assert.DoesNotContain(result.Ambiguities, a => a.Field == SpecOverrideFields.Deploy);

        var optIn = new SpecOverride("examples/api", SpecOverrideFields.Deploy, "true", "", "user-1", At);
        Assert.Equal(DeploymentPlanKind.CoolifyFullStack, Pipeline.Detect(snapshot, [optIn]).PlanShape);
    }

    [Fact]
    public void ADockerfileNoAppAccountsFor_BesideADetectedApp_DoesNotJoinThePlan()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("package.json", """{"name":"site","scripts":{"build":"next build","start":"next start"},"dependencies":{"next":"14.2.0"}}""")
            .Path("package-lock.json")
            .File("docker/nginx/Dockerfile", "FROM nginx:1.27\nCOPY nginx.conf /etc/nginx/nginx.conf\nEXPOSE 80\n")
            .Path("docker/nginx/nginx.conf")
            .Build());

        // Kept as a deployable the user can opt into; the plan is the app DeployAt detected.
        Assert.Equal(UnitRole.Server, Deployable(result, "docker/nginx").Role);
        Assert.Equal(DeploymentPlanKind.CoolifySingle, result.PlanShape);
    }

    [Fact]
    public void AWebsiteAndAServerSharingOneDirectory_AreAQuestion_NotASilentDefault()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("package.json", """{"name":"site","scripts":{"build":"next build","start":"next start"},"dependencies":{"next":"14.2.0"}}""")
            .Path("package-lock.json")
            .File("Api.csproj", Web())
            .Build());

        Assert.Equal(2, result.Deployables.Count(d => d.AppRoot == ""));
        Assert.Equal(DeploymentPlanKind.Default, result.PlanShape);
        var question = Assert.Single(result.Ambiguities, a => a.Field == SpecOverrideFields.Deploy);
        Assert.Equal("", question.UnitPath);
        Assert.Equal(["Api.csproj", "package.json"], question.Candidates);
    }

    [Fact]
    public void AComposeFileBuildingOneImage_DoesNotCoverTwoApps()
    {
        // One service built from the root plus a database image: neither app is a service in it.
        var result = Detect(Fixture20(compose: """
            services:
              app:
                build: .
              db:
                image: postgres:16
            """));

        Assert.Equal(DeploymentPlanKind.CoolifyFullStack, result.PlanShape);
        Assert.Null(result.ComposePath);
    }

    // ---- Explicit declarations: Procfile, render.yaml, railway, deployat.json (plan item 1.23) -------

    /// <summary>Fixture 35: an Express app whose Procfile says how it starts and what runs before it does.</summary>
    private static SnapshotFixture Fixture35(string procfile) => SnapshotFixture.Repo("o/r")
        .File("package.json", """
            {"name":"app","scripts":{"start":"node index.js"},
             "dependencies":{"express":"^4.19.0","@prisma/client":"^5"},"devDependencies":{"prisma":"^5"}}
            """)
        .Path("package-lock.json")
        .File("Procfile", procfile);

    /// <summary>Fixture 35 with Prisma migrations committed, so detection has a release command of its own to infer.</summary>
    private static SnapshotFixture Fixture35WithMigrations(string procfile) => Fixture35(procfile)
        .Path("prisma/schema.prisma")
        .Path("prisma/migrations/20240101000000_init/migration.sql");

    [Fact]
    public void Fixture35_WithPrismaMigrations_AndNoReleaseLine_InfersMigrateDeploy_WithItsEvidence()
    {
        var result = Detect(Fixture35WithMigrations("web: node server.js\n").Build());

        var app = Assert.Single(result.Deployables);
        Assert.Equal(20, result.PipelineVersion);
        Assert.NotNull(app.Run.ReleaseCommand);
        AssertValue(app.Run.ReleaseCommand!, "npx prisma migrate deploy", DetectionStatus.Detected);
        Assert.Contains(app.Run.ReleaseCommand!.Evidence, e => e.Path == "package.json");
        Assert.Contains(app.Run.ReleaseCommand!.Evidence, e => e.Path == "prisma/migrations");
        AssertSettled(result);
    }

    /// <summary>
    /// The Next.js test app (2026-12-15) commits Prisma migrations and runs its own API routes, and is a
    /// website: only a server's release command was detected, so its tables would never have been made.
    /// </summary>
    [Fact]
    public void AServerRenderedSite_WithPrismaMigrations_InfersMigrateDeploy()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("package.json", """
                {"name":"web","scripts":{"build":"prisma generate && next build","start":"next start"},
                 "dependencies":{"next":"15.2.4","@prisma/client":"6.1.0","prisma":"6.1.0"}}
                """)
            .Path("package-lock.json")
            .Path("prisma/schema.prisma")
            .Path("prisma/migrations/20261215000000_init/migration.sql")
            .Build());

        var app = Assert.Single(result.Deployables);
        Assert.Equal(UnitRole.Website, app.Role);
        AssertValue(app.Run.ReleaseCommand!, "npx prisma migrate deploy", DetectionStatus.Detected);
    }

    [Fact]
    public void AStaticSite_GetsNoReleaseCommand()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("package.json", """{"name":"web","scripts":{"build":"vite build"},"devDependencies":{"vite":"5.0.0","prisma":"6.1.0"}}""")
            .Path("package-lock.json")
            .Path("index.html")
            .Path("prisma/migrations/20261215000000_init/migration.sql")
            .Build());

        var release = Assert.Single(result.Deployables).Run.ReleaseCommand;
        Assert.NotEqual(DetectionStatus.Detected, release?.Status ?? DetectionStatus.NotApplicable);
    }

    [Fact]
    public void Fixture35_AProcfileReleaseLine_BeatsTheInferredPrismaCommand_AndReplacesItsEvidence()
    {
        var result = Detect(Fixture35WithMigrations("web: node server.js\nrelease: npm run db:deploy\n").Build());

        var app = Assert.Single(result.Deployables);
        AssertValue(app.Run.ReleaseCommand!, "npm run db:deploy", DetectionStatus.Detected);
        Assert.Contains(app.Run.ReleaseCommand!.Evidence, e => e.Path == "Procfile" && e.Tier == EvidenceTiers.ExplicitConfig);
        Assert.DoesNotContain(app.Run.ReleaseCommand!.Evidence, e => e.Path == "prisma/migrations");
        Assert.DoesNotContain(result.Ambiguities, a => a.Field == SpecOverrideFields.ReleaseCommand);
    }

    [Fact]
    public void AReleaseCommandOverride_ReplacesAnInferredPrismaCommand()
    {
        var snapshot = Fixture35WithMigrations("web: node server.js\n").Build();
        var inferred = Assert.Single(Detect(snapshot).Deployables).Run.ReleaseCommand!;
        Assert.Equal(DetectionStatus.Detected, inferred.Status);
        var ov = new SpecOverride("", SpecOverrideFields.ReleaseCommand, "npm run db:deploy", inferred.Fingerprint(), "user-1", At);

        var result = Pipeline.Detect(snapshot, [ov]);

        var app = Assert.Single(result.Deployables);
        AssertValue(app.Run.ReleaseCommand!, "npm run db:deploy", DetectionStatus.UserSet);
        Assert.False(app.Run.ReleaseCommand!.RepositoryChangedSinceChosen);
        Assert.Equal([ov], result.OverridesApplied);
    }

    [Fact]
    public void Fixture35_TheProcfilesWebLine_IsTheStartCommand_AndItsReleaseLine_TheReleaseCommand()
    {
        var result = Detect(Fixture35("web: node server.js\nrelease: npx prisma migrate deploy\n").Build());

        var app = Assert.Single(result.Deployables);
        Assert.Equal(UnitRole.Server, app.Role);
        AssertValue(app.Run.StartCommand, "node server.js", DetectionStatus.Detected);
        Assert.Equal(1, app.Run.StartCommand.Confidence);
        Assert.Contains(app.Run.StartCommand.Evidence, e => e.Path == "Procfile" && e.Tier == EvidenceTiers.ExplicitConfig);
        // Explicit wins over package.json's start script, which is not a contradiction: both stay as evidence.
        Assert.Contains(app.Run.StartCommand.Evidence, e => e.Path == "package.json");
        Assert.NotNull(app.Run.ReleaseCommand);
        AssertValue(app.Run.ReleaseCommand!, "npx prisma migrate deploy", DetectionStatus.Detected);
        Assert.Contains(app.Run.ReleaseCommand!.Evidence, e => e.Path == "Procfile" && e.Tier == EvidenceTiers.ExplicitConfig);
        // The Procfile's web line agrees the app is a server.
        Assert.Equal(1, app.Confidence);
        Assert.Empty(result.Ambiguities);
        Assert.Empty(result.Processes!);
        AssertSettled(result);
    }

    [Fact]
    public void AProcfileWorkerBesideItsWebLine_IsADeclaredProcess_NotASecondDeployable()
    {
        var result = Detect(Fixture35("web: node server.js\nworker: node worker.js\n").Build());

        var app = Assert.Single(result.Deployables);
        AssertValue(app.Run.StartCommand, "node server.js", DetectionStatus.Detected);
        var worker = Assert.Single(result.Processes!);
        Assert.Equal("", worker.UnitPath);
        Assert.Equal("worker", worker.Name);
        Assert.Equal(UnitRole.Worker, worker.Role);
        Assert.Equal("node worker.js", worker.Command);
        Assert.Contains(worker.Evidence, e => e.Path == "Procfile");
        Assert.Equal(DeploymentPlanKind.CoolifySingle, result.PlanShape);
        AssertSettled(result);
    }

    // ---- Declared schedules and compose datastores (plan item 3.3) ---------------------------------

    [Fact]
    public void ARailwayCronScheduleBesideAWebDeclaration_IsAJobWithThatSchedule_NotTheAppsStartCommand()
    {
        var result = Detect(Fixture35("web: node server.js\n")
            .File("railway.json", """{"deploy":{"startCommand":"node jobs/report.js","cronSchedule":"*/15 * * * *"}}""")
            .Build());

        var app = Assert.Single(result.Deployables);
        AssertValue(app.Run.StartCommand, "node server.js", DetectionStatus.Detected);
        var job = Assert.Single(result.Processes!);
        Assert.Equal(UnitRole.Job, job.Role);
        Assert.Equal("node jobs/report.js", job.Command);
        Assert.NotNull(job.Schedule);
        AssertValue(job.Schedule!, "*/15 * * * *", DetectionStatus.Detected);
        Assert.Contains(job.Schedule!.Evidence, e => e.Path == "railway.json" && e.Tier == EvidenceTiers.ExplicitConfig);
        AssertSettled(result);
    }

    [Fact]
    public void ARenderCronServiceWithNoSchedule_IsAJobWhoseScheduleIsInconclusive_NamingTheFile()
    {
        var result = Detect(Fixture35("web: node server.js\n")
            .File("render.yaml", """
                services:
                  - type: cron
                    name: nightly
                    runtime: node
                    startCommand: node jobs/nightly.js
                """)
            .Build());

        var job = Assert.Single(result.Processes!);
        Assert.Equal(UnitRole.Job, job.Role);
        Assert.NotNull(job.Schedule);
        Assert.Equal(DetectionStatus.Inconclusive, job.Schedule!.Status);
        Assert.Equal("render.yaml declares job nightly with no schedule", job.Schedule.Reason);
    }

    [Fact]
    public void AnImageOnlyServiceDeployAtDoesNotRecognise_IsNotADatastore()
    {
        var result = Detect(Fixture35("web: node server.js\n")
            .File("docker-compose.yml", """
                services:
                  proxy:
                    image: nginx:1.27
                  mail:
                    image: mailhog/mailhog
                  cache:
                    build: ./cache
                    image: redis:7
                  db:
                    image: docker.io/bitnami/postgresql:16.2.0
                """)
            .File("cache/Dockerfile", "FROM redis:7\n")
            .Build());

        // nginx and mailhog are image-only but no datastore; cache builds its own image, so the redis
        // it tags is the user's build, not a stock datastore.
        var db = Assert.Single(result.Datastores!);
        Assert.Equal(("db", DeclaredDatastoreEngines.Postgres, "16.2.0", "docker-compose.yml"), (db.Name, db.Engine, db.Version, db.SourcePath));
        Assert.Contains(db.Evidence, e => e.Path == "docker-compose.yml" && e.Fact.Contains("'db'", StringComparison.Ordinal)
                                          && e.Tier == EvidenceTiers.ExplicitConfig);
    }

    [Fact]
    public void ADevDatabaseInAComposeFileThePlanDoesNotDeploy_IsStillRecorded()
    {
        var result = Detect(Fixture35("web: node server.js\n")
            .File("docker-compose.yml", "services:\n  postgres:\n    image: postgres\n")
            .Build());

        Assert.Equal(DeploymentPlanKind.CoolifySingle, result.PlanShape);
        var db = Assert.Single(result.Datastores!);
        Assert.Equal(("postgres", DeclaredDatastoreEngines.Postgres, (string?)null), (db.Name, db.Engine, db.Version));
    }

    [Fact]
    public void ADatastoreImageTaggedByAVariable_IsStillThatEngine_WithNoVersion_AndTheReferenceInItsEvidence()
    {
        var result = Detect(Fixture35("web: node server.js\n")
            .File("compose.yaml", "services:\n  db:\n    image: \"postgres:${PG_VERSION:-16}\"\n  cache:\n    image: localhost:5000/redis\n")
            .Build());

        // localhost:5000/redis is a private registry's image, not Docker Hub's redis: not recognised.
        var db = Assert.Single(result.Datastores!);
        // ${PG_VERSION:-16} is an expression DeployAt does not resolve, not a version: no version is recorded,
        // and the evidence keeps the reference as written.
        Assert.Equal(("db", DeclaredDatastoreEngines.Postgres, (string?)null), (db.Name, db.Engine, db.Version));
        Assert.Contains(db.Evidence, e => e.Fact.Contains("postgres:${PG_VERSION:-16}"));
    }

    [Fact]
    public void ARenderBlueprintsDatabasesAndKeyValue_AreDeclaredDatastores_AndItsServicesAreUnchanged()
    {
        const string services = """
            services:
              - type: web
                name: api
                runtime: node
                startCommand: node server.js
              - type: worker
                name: mailer
                runtime: node
                startCommand: node worker.js
            """;
        const string datastores = """

              - type: keyvalue
                name: cache
                ipAllowList: []
            databases:
              - name: main-db
                postgresMajorVersion: 16
            """;
        SnapshotFixture Repo(string renderYaml) => SnapshotFixture.Repo("o/r")
            .File("package.json", """{"name":"app","scripts":{"start":"node server.js"},"dependencies":{"express":"^4.19.0"}}""")
            .Path("package-lock.json")
            .File("render.yaml", renderYaml);

        var without = Detect(Repo(services + "\n").Build());
        var result = Detect(Repo(services + datastores + "\n").Build());

        Assert.Equal(20, result.PipelineVersion);
        Assert.Equal(
            [("cache", DeclaredDatastoreEngines.Redis, (string?)null, "render.yaml"), ("main-db", DeclaredDatastoreEngines.Postgres, "16", "render.yaml")],
            result.Datastores!.Select(d => (d.Name, d.Engine, d.Version, d.SourcePath)));
        Assert.All(result.Datastores!, d => Assert.Contains(d.Evidence, e => e.Tier == EvidenceTiers.ExplicitConfig));

        // The datastores change nothing about what deploys: the same server, the same worker beside it.
        Assert.Empty(without.Datastores!);
        Assert.Equal(DetectionJson.SerializeResult(without with { Datastores = [] }), DetectionJson.SerializeResult(result with { Datastores = [] }));
        Assert.Equal("mailer", Assert.Single(result.Processes!).Name);
        Assert.Single(result.Deployables);
    }

    [Fact]
    public void NoComposeFile_IsNoDatastores_NotDatastoresNotLookedFor()
    {
        var result = Detect(Fixture35("web: node server.js\n").Build());

        Assert.NotNull(result.Datastores);
        Assert.Empty(result.Datastores!);
    }

    /// <summary>
    /// Plan item 3.41 (pipeline version 16): a repository that declares no volume says so — an empty list,
    /// never the <c>null</c> a version-15 result carries for "did not look".
    /// </summary>
    [Fact]
    public void NoDeclaredVolume_IsAnEmptyVolumeList_NotVolumesNotLookedFor()
    {
        var result = Detect(Fixture35("web: node server.js\n").Build());

        Assert.Equal(20, result.PipelineVersion);
        Assert.NotNull(result.Volumes);
        Assert.Empty(result.Volumes!);
    }

    /// <summary>
    /// Plan item 3.41: a compose service's named volume and a Render disk are recorded against the unit
    /// each builds, in file order; the postgres volume beside them is the datastore's, and DeployAt's own
    /// generated compose file is not the repository declaring anything.
    /// </summary>
    [Fact]
    public void DeclaredVolumes_FromComposeAndRender_AreRecordedAgainstTheirUnits_AndChangeNothingElse()
    {
        SnapshotFixture Repo(bool volumes) => SnapshotFixture.Repo("o/r")
            .File("api/package.json", """{"name":"api","scripts":{"start":"node index.js"},"dependencies":{"express":"^4"}}""")
            .Path("api/package-lock.json")
            .File("api/Dockerfile", "FROM node:20\nWORKDIR /app\nCOPY package.json ./\nRUN npm install\nCOPY . .\nEXPOSE 8080\nCMD [\"node\", \"index.js\"]\n")
            .File("docker-compose.yml", volumes
                ? "services:\n  api:\n    build: ./api\n    volumes:\n      - uploads:/app/uploads\n  db:\n    image: postgres:16\n    volumes:\n      - pgdata:/var/lib/postgresql/data\nvolumes:\n  uploads: {}\n  pgdata: {}\n"
                : "services:\n  api:\n    build: ./api\n  db:\n    image: postgres:16\n")
            .File("docker-compose.coolify.yml", "services:\n  api:\n    build: ./api\n    volumes:\n      - generated:/gen\n")
            .File("render.yaml", volumes
                ? "services:\n  - type: web\n    name: api\n    runtime: node\n    rootDir: api\n    disk:\n      name: files\n      mountPath: /var/files\n      sizeGB: 5\n"
                : "services:\n  - type: web\n    name: api\n    runtime: node\n    rootDir: api\n");

        var without = Detect(Repo(volumes: false).Build());
        var result = Detect(Repo(volumes: true).Build());

        Assert.Equal(
            [("api", "api", "uploads", "/app/uploads", "docker-compose.yml"), ("api", "api", "files", "/var/files", "render.yaml")],
            result.Volumes!.Select(v => (v.UnitPath, v.ServiceName, v.Name, v.MountPath, v.SourcePath)));
        Assert.All(result.Volumes!, v => Assert.Contains(v.Evidence, e => e.Tier == EvidenceTiers.ExplicitConfig));
        Assert.Empty(without.Volumes!);
        Assert.Equal(DetectionJson.SerializeResult(without with { Volumes = [] }), DetectionJson.SerializeResult(result with { Volumes = [] }));
    }

    /// <summary>
    /// A monorepo compose service built from the root context with an app's own Dockerfile: the root is no
    /// unit, so the volume is recorded against the deployable the Dockerfile builds.
    /// </summary>
    [Fact]
    public void AVolumeOnAServiceBuiltFromTheRootWithAnAppsDockerfile_BelongsToThatApp()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("api/package.json", """{"name":"api","scripts":{"start":"node index.js"},"dependencies":{"express":"^4"}}""")
            .Path("api/package-lock.json")
            .File("api/Dockerfile", "FROM node:20\nWORKDIR /app\nCOPY api/package.json ./\nRUN npm install\nCOPY api/ .\nEXPOSE 8080\nCMD [\"node\", \"index.js\"]\n")
            .File("docker-compose.yml", "services:\n  api:\n    build:\n      context: .\n      dockerfile: api/Dockerfile\n    volumes:\n      - uploads:/app/uploads\n")
            .Build());

        Assert.Contains(result.Deployables, d => d.AppRoot == "api");
        Assert.Equal("api", Assert.Single(result.Volumes!).UnitPath);
    }

    /// <summary>
    /// Fixture 31: an Express API in <c>api/</c> and a Next website in <c>web/</c>, each with its own
    /// <c>railway.json</c>, and a root <c>render.yaml</c> listing both.
    /// </summary>
    private static RepositorySnapshot Fixture31(string renderApiStart) => SnapshotFixture.Repo("o/r")
        .File("api/package.json", """{"name":"api","scripts":{"start":"node index.js"},"dependencies":{"express":"^4"}}""")
        .Path("api/package-lock.json")
        .File("api/railway.json", """
            {"build":{"buildCommand":"npm run build"},
             "deploy":{"startCommand":"node dist/main.js","preDeployCommand":["npm run migrate"],"healthcheckPath":"/health"}}
            """)
        .File("web/package.json", """{"name":"web","scripts":{"build":"next build","start":"next start"},"dependencies":{"next":"14.2.0"}}""")
        .Path("web/package-lock.json")
        .File("web/railway.json", """{"deploy":{"startCommand":"npm run start -- -p 3000"}}""")
        .File("render.yaml", $"""
            services:
              - name: api
                type: web
                runtime: node
                rootDir: api
                startCommand: {renderApiStart}
              - name: web
                type: web
                runtime: node
                rootDir: web
                startCommand: npm run start -- -p 3000
            """)
        .Build();

    [Fact]
    public void Fixture31_EachUnitGetsItsOwnRailwayCommands()
    {
        var result = Detect(Fixture31(renderApiStart: "node dist/main.js"));

        var api = Deployable(result, "api");
        AssertValue(api.Run.StartCommand, "node dist/main.js", DetectionStatus.Detected);
        AssertValue(api.Build.BuildCommand, "npm run build", DetectionStatus.Detected);
        AssertValue(api.Run.HealthPath, "/health", DetectionStatus.Detected);
        AssertValue(api.Run.ReleaseCommand!, "npm run migrate", DetectionStatus.Detected);

        var web = Deployable(result, "web");
        Assert.Equal(UnitRole.Website, web.Role);
        AssertValue(web.Run.StartCommand, "npm run start -- -p 3000", DetectionStatus.Detected);
        AssertValue(web.Run.ReleaseCommand!, null, DetectionStatus.NotApplicable);

        // render.yaml agrees with both railway files, and its "web" type is any HTTP service, so the
        // Next site being a website is no contradiction.
        Assert.Empty(result.Ambiguities);
        Assert.Equal(DeploymentPlanKind.CoolifyFullStack, result.PlanShape);
        AssertSettled(result);
    }

    [Fact]
    public void Fixture31_RenderAndRailwayDisagreeingOnTheApisStartCommand_IsOneQuestion_NamingBothFiles()
    {
        var result = Detect(Fixture31(renderApiStart: "npm run start:prod"));

        var question = Assert.Single(result.Ambiguities);
        Assert.Equal(SpecOverrideFields.StartCommand, question.Field);
        Assert.Equal("api", question.UnitPath);
        Assert.Equal(["node dist/main.js", "npm run start:prod"], question.Candidates);
        Assert.Contains("api/railway.json", question.Reason);
        Assert.Contains("render.yaml", question.Reason);

        // Applied provisionally from the higher-precedence file, Railway's.
        var api = Deployable(result, "api");
        AssertValue(api.Run.StartCommand, "node dist/main.js", DetectionStatus.Detected);
        Assert.Contains(api.Run.StartCommand.Evidence, e => e.Path == "render.yaml");
        Assert.DoesNotContain(Deployable(result, "web").Run.StartCommand.Evidence, e => e.Path == "api/railway.json");
    }

    /// <summary>
    /// Railway's monorepo layout: one <c>railway.toml</c> at the root, which holds no app, whose
    /// <c>dockerfilePath</c> names the Dockerfile of the one server it deploys. A real .NET repository
    /// with this file and three web projects was asked "which startCommand should the repository root
    /// use?" across eight folders, then "which server?" — though the file had answered both.
    /// </summary>
    private static RepositorySnapshot RootRailwayTomlNamingOneServersDockerfile() => SnapshotFixture.Repo("o/r")
        .File("railway.toml", """
            [build]
            builder = "DOCKERFILE"
            dockerfilePath = "App.Server/Dockerfile"

            [deploy]
            restartPolicyType = "ON_FAILURE"
            """)
        .File("App.Server/App.Server.csproj", """<Project Sdk="Microsoft.NET.Sdk.Web"></Project>""")
        .File("App.Server/Dockerfile",
            "FROM mcr.microsoft.com/dotnet/sdk:9.0 AS build\nWORKDIR /src\nCOPY [\"App.Server/App.Server.csproj\", \"App.Server/\"]\nCOPY . .\nRUN dotnet publish App.Server/App.Server.csproj -c Release -o /app\nFROM mcr.microsoft.com/dotnet/aspnet:9.0\nWORKDIR /app\nCOPY --from=build /app .\nENTRYPOINT [\"dotnet\", \"App.Server.dll\"]\n")
        .File("site/site.server/site.server.csproj", """<Project Sdk="Microsoft.NET.Sdk.Web"></Project>""")
        .File("tools/DevHarness/DevHarness.csproj", """<Project Sdk="Microsoft.NET.Sdk.Web"></Project>""")
        .Build();

    [Fact]
    public void ARootRailwayToml_WhoseDockerfilePathIsInsideOneServer_IsThatServersDeclaration_AndAsksNothing()
    {
        var result = Detect(RootRailwayTomlNamingOneServersDockerfile());

        Assert.Empty(result.Ambiguities);
        var server = Deployable(result, "App.Server");
        AssertValue(server.Build.DockerfilePath, "App.Server/Dockerfile", DetectionStatus.Detected);
        Assert.True(server.NamedByDeployConfig);
        Assert.False(Deployable(result, "tools/DevHarness").NamedByDeployConfig);
        Assert.Equal(DeploymentPlanKind.CoolifySingle, result.PlanShape);
    }

    /// <summary>
    /// The YemeniCommunity repository (2026-12-17): a root <c>railway.json</c> whose
    /// <c>dockerfilePath</c> is <c>YemeniCommunity.Api/Dockerfile</c>, a path that exists only under
    /// <c>backend/</c> — the Railway service's root directory, set in Railway's dashboard and nowhere in
    /// the repository. Both Dockerfiles copy <c>YemeniCommunity.Api/…</c> relative to <c>backend/</c>.
    /// DeployAt read the path from the repository root, found nothing, and asked "which startCommand
    /// should the repository root use?" offering three folders.
    /// </summary>
    private static SnapshotFixture RootRailwayJsonWithDockerfileRelativeToItsServiceRoot()
    {
        const string dockerfile =
            "FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build\nWORKDIR /src\nCOPY YemeniCommunity.Api/*.csproj ./YemeniCommunity.Api/\nRUN dotnet restore YemeniCommunity.Api/YemeniCommunity.Api.csproj\nCOPY . .\nWORKDIR /src/YemeniCommunity.Api\nRUN dotnet publish -c Release -o /app/publish --no-restore\nFROM mcr.microsoft.com/dotnet/aspnet:8.0 AS runtime\nWORKDIR /app\nCOPY --from=build /app/publish .\nEXPOSE 8080\nENTRYPOINT [\"dotnet\", \"YemeniCommunity.Api.dll\"]\n";
        return SnapshotFixture.Repo("o/r")
            .File("railway.json", """
                {
                  "build": { "builder": "DOCKERFILE", "dockerfilePath": "YemeniCommunity.Api/Dockerfile" },
                  "deploy": { "restartPolicyType": "ON_FAILURE", "healthcheckPath": "/api/health" }
                }
                """)
            .File("backend/Dockerfile", dockerfile)
            .File("backend/YemeniCommunity.Backend.sln", "Microsoft Visual Studio Solution File, Format Version 12.00\n")
            .File("backend/YemeniCommunity.Api/YemeniCommunity.Api.csproj", """<Project Sdk="Microsoft.NET.Sdk.Web"><ItemGroup><ProjectReference Include="..\YemeniCommunity.Domain\YemeniCommunity.Domain.csproj" /></ItemGroup></Project>""")
            .File("backend/YemeniCommunity.Api/Dockerfile", dockerfile)
            .File("backend/YemeniCommunity.Domain/YemeniCommunity.Domain.csproj", """<Project Sdk="Microsoft.NET.Sdk"></Project>""")
            .File("frontend/package.json", """{ "scripts": { "build": "ng build" }, "dependencies": { "@angular/core": "^18.0.0" }, "devDependencies": { "@angular/cli": "^18.0.0" } }""")
            .File("frontend/angular.json", """{ "projects": { "frontend": { "architect": { "build": { "options": { "outputPath": "dist/frontend" } } } } } }""");
    }

    [Fact]
    public void ARootRailwayJson_WhoseDockerfilePathIsRelativeToOneFoldersRoot_IsReadFromThere_AndAsksNothingAboutIt()
    {
        var result = Detect(RootRailwayJsonWithDockerfileRelativeToItsServiceRoot().Build());

        Assert.DoesNotContain(result.Ambiguities, a => a.Reason.Contains("railway.json", StringComparison.Ordinal));
        var server = Assert.Single(result.Deployables,
            d => d.Build.DockerfilePath.Value == "backend/YemeniCommunity.Api/Dockerfile");
        AssertValue(server.Build.DockerfilePath, "backend/YemeniCommunity.Api/Dockerfile", DetectionStatus.Detected);
        // Railway builds from the service root, and both Dockerfiles copy paths relative to backend/.
        AssertValue(server.Build.BuildContext, "backend", DetectionStatus.Detected);
        Assert.True(server.NamedByDeployConfig);
        Assert.Equal("backend/YemeniCommunity.Api", server.AppRoot);
        // Nothing left to ask: the file answered which app it builds, and with it which server deploys.
        Assert.Empty(result.Ambiguities);
        Assert.Equal(DeploymentPlanKind.CoolifyFullStack, result.PlanShape);
    }

    /// <summary>
    /// The same repository's root <c>render.yaml</c>: no <c>rootDir</c>, so Render runs it from the root,
    /// and its commands <c>cd</c> into the one app they build. After the railway.json fix it still asked
    /// "which startCommand should the repository root use?" for this file, with the same three folders.
    /// </summary>
    private const string RootRenderYamlCdIntoOneApp = """
        services:
          - type: web
            name: yemeni-community-api
            env: dotnet
            buildCommand: cd backend/YemeniCommunity.Api && dotnet restore && dotnet publish -c Release -o ./publish
            startCommand: cd backend/YemeniCommunity.Api/publish && dotnet YemeniCommunity.Api.dll
            healthCheckPath: /api/health
        """;

    [Fact]
    public void ARootRenderYaml_WithNoRootDir_WhoseCommandsCdIntoOneApp_IsThatAppsDeclaration_RunFromItsFolder()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("render.yaml", RootRenderYamlCdIntoOneApp)
            .File("backend/YemeniCommunity.Api/YemeniCommunity.Api.csproj", """<Project Sdk="Microsoft.NET.Sdk.Web"></Project>""")
            .File("frontend/package.json", """{ "scripts": { "build": "ng build" }, "dependencies": { "@angular/core": "^18.0.0" }, "devDependencies": { "@angular/cli": "^18.0.0" } }""")
            .File("frontend/angular.json", """{ "projects": { "frontend": { "architect": { "build": { "options": { "outputPath": "dist/frontend" } } } } } }""")
            .Build();

        var result = Detect(snapshot);

        Assert.DoesNotContain(result.Ambiguities, a => a.Reason.Contains("render.yaml", StringComparison.Ordinal));
        var api = Deployable(result, "backend/YemeniCommunity.Api");
        AssertValue(api.Run.StartCommand, "cd publish && dotnet YemeniCommunity.Api.dll", DetectionStatus.Detected);
        // A .NET build is DeployAt's Dockerfile, which runs no declared command; the root form never reaches the app.
        Assert.DoesNotContain("cd backend", api.Build.BuildCommand.Value ?? "", StringComparison.Ordinal);
        AssertValue(api.Run.HealthPath, "/api/health", DetectionStatus.Detected);
        Assert.NotEqual("cd publish && dotnet YemeniCommunity.Api.dll", Deployable(result, "frontend").Run.StartCommand.Value);
    }

    [Fact]
    public void ARootRenderYaml_WhoseBuildCommandCannotMoveToTheApp_DropsItRatherThanRunItFromTheWrongFolder()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("render.yaml", """
                services:
                  - type: web
                    name: api
                    buildCommand: ./scripts/build.sh
                    startCommand: cd api && node server.js
                """)
            .File("api/package.json", """{ "dependencies": { "express": "^4.0.0" }, "scripts": { "start": "node server.js" } }""")
            .File("web/package.json", """{ "dependencies": { "react": "^18.0.0" }, "devDependencies": { "vite": "^5.0.0" }, "scripts": { "build": "vite build" } }""")
            .Build();

        var result = Detect(snapshot);

        Assert.DoesNotContain(result.Ambiguities, a => a.Reason.Contains("render.yaml", StringComparison.Ordinal));
        var api = Deployable(result, "api");
        AssertValue(api.Run.StartCommand, "node server.js", DetectionStatus.Detected);
        Assert.NotEqual("./scripts/build.sh", api.Build.BuildCommand.Value);
    }

    [Fact]
    public void TheYemeniCommunityRoot_WithBothRailwayJsonAndRenderYaml_AsksNeitherWhichAppItIsFor()
    {
        var result = Detect(RootRailwayJsonWithDockerfileRelativeToItsServiceRoot()
            .File("render.yaml", RootRenderYamlCdIntoOneApp)
            .Build());

        Assert.DoesNotContain(result.Ambiguities, a => a.UnitPath.Length == 0 && a.Field == SpecOverrideFields.StartCommand);
    }

    /// <summary>
    /// DeployAt's own repository (2026-12-17): a root <c>railway.toml</c> naming <c>src/Dockerfile</c>,
    /// the Dockerfile that already builds <c>src/DeployAI.Api</c> from <c>src</c>. The Dockerfile sits above
    /// the app, in no app's folder, so it was asked which of the client, the MCP server and the API the
    /// file was for — though detection itself had already said which app that Dockerfile builds.
    /// </summary>
    [Fact]
    public void ARootRailwayToml_NamingTheDockerfileThatAlreadyBuildsOneApp_IsThatAppsDeclaration()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("railway.toml", "[build]\nbuilder = \"DOCKERFILE\"\ndockerfilePath = \"src/Dockerfile\"\n\n[deploy]\nrestartPolicyType = \"ON_FAILURE\"\n")
            .File("src/Dockerfile",
                "FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build\nWORKDIR /app\nCOPY DeployAI.Api/DeployAI.Api.csproj DeployAI.Api/\nRUN dotnet restore DeployAI.Api/DeployAI.Api.csproj\nCOPY . .\nRUN dotnet publish DeployAI.Api/DeployAI.Api.csproj -c Release -o out\nFROM mcr.microsoft.com/dotnet/aspnet:8.0\nWORKDIR /app\nCOPY --from=build /app/out .\nEXPOSE 8080\nENTRYPOINT [\"dotnet\", \"DeployAI.Api.dll\"]\n")
            .File("src/DeployAI.Api/DeployAI.Api.csproj", """<Project Sdk="Microsoft.NET.Sdk.Web"></Project>""")
            .File("client/package.json", """{ "scripts": { "build": "ng build" }, "dependencies": { "@angular/core": "^18.0.0" }, "devDependencies": { "@angular/cli": "^18.0.0" } }""")
            .File("client/angular.json", """{ "projects": { "client": { "architect": { "build": { "options": { "outputPath": "dist/client" } } } } } }""")
            .Build();

        var result = Detect(snapshot);

        Assert.DoesNotContain(result.Ambiguities, a => a.Reason.Contains("railway.toml", StringComparison.Ordinal));
        var api = Deployable(result, "src/DeployAI.Api");
        AssertValue(api.Build.DockerfilePath, "src/Dockerfile", DetectionStatus.Detected);
        Assert.True(api.NamedByDeployConfig);
        Assert.False(Deployable(result, "client").NamedByDeployConfig);
    }

    [Fact]
    public void ARootRailwayJson_WhoseDockerfilePathFitsUnderTwoFolders_StillAsks()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("railway.json", """{ "build": { "builder": "DOCKERFILE", "dockerfilePath": "Dockerfile" } }""")
            .File("a/a.csproj", """<Project Sdk="Microsoft.NET.Sdk.Web"></Project>""")
            .File("a/Dockerfile", "FROM mcr.microsoft.com/dotnet/aspnet:8.0\n")
            .File("b/b.csproj", """<Project Sdk="Microsoft.NET.Sdk.Web"></Project>""")
            .File("b/Dockerfile", "FROM mcr.microsoft.com/dotnet/aspnet:8.0\n")
            .Build();

        var result = Detect(snapshot);

        Assert.Contains(result.Ambiguities, a => a.Reason.Contains("railway.json", StringComparison.Ordinal));
    }

    [Fact]
    public void ARootRailwayToml_ThatNamesNoDockerfile_StillAsksWhichAppItIsFor()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("railway.toml", "[deploy]\nstartCommand = \"dotnet run\"\n")
            .File("a/a.csproj", """<Project Sdk="Microsoft.NET.Sdk.Web"></Project>""")
            .File("b/b.csproj", """<Project Sdk="Microsoft.NET.Sdk.Web"></Project>""")
            .Build();

        var result = Detect(snapshot);

        Assert.Contains(result.Ambiguities, a => a.Reason.Contains("railway.toml", StringComparison.Ordinal));
        Assert.Contains(result.Ambiguities, a => a.Reason == DetectionPlan.MoreThanOneServer);
        Assert.DoesNotContain(result.Deployables, d => d.NamedByDeployConfig);
    }

    [Fact]
    public void ADeployatJsonSayingWebsite_OnAUnitDetectedAsAServer_IsARoleQuestion_WithTheDeclaredRoleProvisional()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("package.json", """{"name":"api","scripts":{"start":"node index.js"},"dependencies":{"express":"^4"}}""")
            .Path("package-lock.json")
            .File("deployat.json", """{"version":1,"services":[{"name":"app","role":"website"}]}""")
            .Build());

        var question = Assert.Single(result.Ambiguities, a => a.Field == SpecOverrideFields.Role);
        Assert.Equal("", question.UnitPath);
        Assert.Equal(["website", "server"], question.Candidates);
        Assert.Contains("deployat.json", question.Reason);

        var app = Assert.Single(result.Deployables);
        Assert.Equal(UnitRole.Website, app.Role);
        Assert.Equal(0, app.Confidence);
    }

    [Fact]
    public void ADeployatJsonAgreeingWithTheDetectedRole_RaisesConfidenceToOne_AndOutranksRailway()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("package.json", """{"name":"api","scripts":{"start":"node index.js"},"dependencies":{"express":"^4"}}""")
            .Path("package-lock.json")
            .File("railway.json", """{"deploy":{"startCommand":"node railway.js"}}""")
            .File("deployat.json", """{"version":1,"services":[{"name":"app","role":"server","start":"node deployat.js","port":8080,"release":"npm run migrate"}]}""")
            .Build());

        var app = Assert.Single(result.Deployables);
        Assert.Equal(1, app.Confidence);
        AssertValue(app.Run.StartCommand, "node deployat.js", DetectionStatus.Detected);
        AssertValue(app.Run.Port, 8080, DetectionStatus.Detected);
        AssertValue(app.Run.ReleaseCommand!, "npm run migrate", DetectionStatus.Detected);
        var question = Assert.Single(result.Ambiguities);
        Assert.Equal(SpecOverrideFields.StartCommand, question.Field);
        Assert.Equal(["node deployat.js", "node railway.js"], question.Candidates);
    }

    [Fact]
    public void ARenderRootDirNamingAMissingDirectory_IsAQuestion_NamingTheFileAndThePath()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("package.json", """{"name":"api","scripts":{"start":"node index.js"},"dependencies":{"express":"^4"}}""")
            .Path("package-lock.json")
            .File("render.yaml", "services:\n  - name: api\n    type: web\n    rootDir: backend\n    startCommand: node backend.js\n")
            .Build());

        var question = Assert.Single(result.Ambiguities);
        Assert.Equal("backend", question.UnitPath);
        Assert.Contains("render.yaml", question.Reason);
        Assert.Contains("backend", question.Reason);
        // Nothing was applied to the app that is there.
        AssertValue(Assert.Single(result.Deployables).Run.StartCommand, "npm run start", DetectionStatus.Detected);
        Assert.False(result.IsInconclusive);
    }

    [Fact]
    public void ARenderRootDirUnderATruncatedSubtree_IsAnInconclusiveReason_NotAQuestion()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("package.json", """{"name":"api","scripts":{"start":"node index.js"},"dependencies":{"express":"^4"}}""")
            .Path("package-lock.json")
            .File("render.yaml", "services:\n  - name: api\n    type: web\n    rootDir: services/api\n    startCommand: node api.js\n")
            .Truncated("services")
            .Build());

        Assert.DoesNotContain(result.Ambiguities, a => a.UnitPath == "services/api");
        Assert.True(result.IsInconclusive);
        Assert.Contains(result.InconclusiveReasons, r => r.Contains("render.yaml") && r.Contains("services/api"));
    }

    [Fact]
    public void AUnitBuiltFromTheUsersDockerfile_KeepsStartCommandNotApplicable_WithTheProcfileAsEvidenceOnly()
    {
        var result = Detect(Fixture35("web: node server.js\n")
            .File("Dockerfile", "FROM node:20\nWORKDIR /app\nCOPY . .\nRUN npm ci\nEXPOSE 8080\nCMD [\"node\", \"server.js\"]\n")
            .Build());

        var app = Assert.Single(result.Deployables);
        AssertValue(app.Build.Builder, Builder.UserDockerfile, DetectionStatus.Detected);
        AssertValue(app.Run.StartCommand, null, DetectionStatus.NotApplicable);
        Assert.Contains(app.Run.StartCommand.Evidence, e => e.Path == "Procfile");
        Assert.Empty(result.Ambiguities);
    }

    [Fact]
    public void ARailwayDockerfilePath_ThatExists_BuildsTheUnitFromIt()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("api/package.json", """{"name":"api","scripts":{"start":"node index.js"},"dependencies":{"express":"^4"}}""")
            .Path("api/package-lock.json")
            .File("api/docker/api.Dockerfile", "FROM node:20\nCOPY . .\nCMD [\"node\", \"index.js\"]\n")
            .File("api/railway.json", """{"build":{"builder":"DOCKERFILE","dockerfilePath":"docker/api.Dockerfile"}}""")
            .Build());

        var api = Assert.Single(result.Deployables);
        AssertValue(api.Build.Builder, Builder.UserDockerfile, DetectionStatus.Detected);
        AssertValue(api.Build.DockerfilePath, "api/docker/api.Dockerfile", DetectionStatus.Detected);
        AssertValue(api.Build.BuildContext, "api", DetectionStatus.Detected);
        AssertValue(api.Run.StartCommand, null, DetectionStatus.NotApplicable);
    }

    [Fact]
    public void ARailwayDockerfilePath_ThatIsMissing_IsAQuestion_AndTheBuilderIsUnchanged()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("api/package.json", """{"name":"api","scripts":{"start":"node index.js"},"dependencies":{"express":"^4"}}""")
            .Path("api/package-lock.json")
            .File("api/railway.json", """{"build":{"dockerfilePath":"docker/api.Dockerfile"}}""")
            .Build());

        var api = Assert.Single(result.Deployables);
        AssertValue(api.Build.Builder, Builder.Nixpacks, DetectionStatus.Defaulted);
        var question = Assert.Single(result.Ambiguities);
        Assert.Equal(SpecOverrideFields.DockerfilePath, question.Field);
        Assert.Contains("api/railway.json", question.Reason);
        Assert.Contains("api/docker/api.Dockerfile", question.Reason);
    }

    [Fact]
    public void AProcfileAboveTwoDeployables_AppliesToNeither_AndAsksWhichItIsFor()
    {
        var result = Detect(ClientAndServerWith("Procfile", "web: node server/index.js\n"));

        var question = Assert.Single(result.Ambiguities);
        Assert.Equal(SpecOverrideFields.StartCommand, question.Field);
        Assert.Equal("", question.UnitPath);
        Assert.Equal(["client", "server"], question.Candidates);
        Assert.Contains("Procfile", question.Reason);
        Assert.DoesNotContain(result.Deployables, d => d.Run.StartCommand.Value == "node server/index.js");
    }

    [Fact]
    public void ARootProcfileWithOneDeployableUnderIt_AppliesToThatOne()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("server/package.json", """{"name":"server","scripts":{"start":"node index.js"},"dependencies":{"express":"^4"}}""")
            .Path("server/yarn.lock")
            .File("Procfile", "web: cd server && node index.js\n")
            .Build());

        AssertValue(Assert.Single(result.Deployables).Run.StartCommand, "cd server && node index.js", DetectionStatus.Detected);
        Assert.Empty(result.Ambiguities);
    }

    /// <summary>An Express app at the repository root, plus one more file.</summary>
    private static RepositorySnapshot ExpressWith(string path, string text) => SnapshotFixture.Repo("o/r")
        .File("package.json", """{"name":"api","scripts":{"start":"node index.js"},"dependencies":{"express":"^4"}}""")
        .Path("package-lock.json")
        .File(path, text)
        .Build();

    [Fact]
    public void ADeployatJsonWhoseOnlyServiceIsAWorker_IsARoleQuestion_NotASilentServer()
    {
        // Review of 1.23: the worker was recorded as a process beside a web process nobody declared, and
        // the unit went on deploying as a server running npm run start — DeployAt's own file overruled
        // without a word.
        var result = Detect(ExpressWith("deployat.json", """{"version":1,"services":[{"name":"app","role":"worker","start":"node w.js"}]}"""));

        var question = Assert.Single(result.Ambiguities, a => a.Field == SpecOverrideFields.Role);
        Assert.Equal("", question.UnitPath);
        Assert.Equal(["worker", "server"], question.Candidates);
        Assert.Contains("deployat.json", question.Reason);

        var app = Assert.Single(result.Deployables);
        Assert.Equal(UnitRole.Worker, app.Role);
        Assert.Equal(0, app.Confidence);
        AssertValue(app.Run.StartCommand, "node w.js", DetectionStatus.Detected);
        Assert.Empty(result.Processes!);
    }

    [Fact]
    public void ARenderWorkerInItsOwnDirectory_IsARoleQuestion_NotASecondServer()
    {
        // The common Render layout: a web service in api/ and a background worker in worker/, each its
        // own package. The worker has no web process beside it, so it is not a process of anything.
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("api/package.json", """{"name":"api","scripts":{"start":"node index.js"},"dependencies":{"express":"^4"}}""")
            .Path("api/package-lock.json")
            .File("worker/package.json", """{"name":"worker","scripts":{"start":"node index.js"},"dependencies":{"express":"^4"}}""")
            .Path("worker/package-lock.json")
            .File("render.yaml", """
                services:
                  - name: api
                    type: web
                    rootDir: api
                    startCommand: node index.js
                  - name: jobs
                    type: worker
                    rootDir: worker
                    startCommand: node consume.js
                """)
            .Build());

        Assert.Empty(result.Processes!);
        var question = Assert.Single(result.Ambiguities, a => a.Field == SpecOverrideFields.Role);
        Assert.Equal("worker", question.UnitPath);
        Assert.Equal(["worker", "server"], question.Candidates);
        Assert.Contains("render.yaml", question.Reason);

        var worker = Deployable(result, "worker");
        Assert.Equal(UnitRole.Worker, worker.Role);
        Assert.Equal(0, worker.Confidence);
        AssertValue(worker.Run.StartCommand, "node consume.js", DetectionStatus.Detected);
        Assert.Equal(UnitRole.Server, Deployable(result, "api").Role);
    }

    [Fact]
    public void RenderWorkerAndCronServicesBesideItsWebService_AreDeclaredProcesses()
    {
        var result = Detect(ExpressWith("render.yaml", """
            services:
              - name: app
                type: web
                startCommand: node server.js
              - name: queue
                type: worker
                startCommand: node worker.js
              - name: nightly
                type: cron
                schedule: "0 3 * * *"
                startCommand: node nightly.js
            """));

        var app = Assert.Single(result.Deployables);
        Assert.Equal(UnitRole.Server, app.Role);
        AssertValue(app.Run.StartCommand, "node server.js", DetectionStatus.Detected);
        Assert.Collection(result.Processes!.OrderBy(p => p.Name, StringComparer.Ordinal),
            p => { Assert.Equal("nightly", p.Name); Assert.Equal(UnitRole.Job, p.Role); Assert.Equal("node nightly.js", p.Command); },
            p => { Assert.Equal("queue", p.Name); Assert.Equal(UnitRole.Worker, p.Role); Assert.Equal("node worker.js", p.Command); });
        Assert.All(result.Processes!, p => Assert.Equal("", p.UnitPath));
        Assert.Empty(result.Ambiguities);
        Assert.Equal(DeploymentPlanKind.CoolifySingle, result.PlanShape);
    }

    [Fact]
    public void ARenderStaticSite_OnAUnitDetectedAsAServer_IsARoleQuestion()
    {
        var result = Detect(ExpressWith("render.yaml", "services:\n  - name: app\n    type: static\n    staticPublishPath: dist\n"));

        var question = Assert.Single(result.Ambiguities, a => a.Field == SpecOverrideFields.Role);
        Assert.Equal(["website", "server"], question.Candidates);
        Assert.Contains("render.yaml", question.Reason);
        var app = Assert.Single(result.Deployables);
        Assert.Equal(UnitRole.Website, app.Role);
        Assert.Equal(0, app.Confidence);
    }

    [Fact]
    public void ADeployatRole_AnswersTheRoleQuestionDetectionHadOpen()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("package.json", """
                {"name":"api","scripts":{"start":"node src/index.js","test":"vitest run"},
                 "dependencies":{"express":"^4"},"devDependencies":{"vitest":"^1.6.0","vite":"^5"}}
                """)
            .Path("package-lock.json")
            .File("vite.config.ts", "export default defineConfig({ test: { environment: 'node' } })")
            .File("deployat.json", """{"version":1,"services":[{"name":"api","role":"server"}]}""")
            .Build());

        var api = Assert.Single(result.Deployables);
        Assert.Equal(UnitRole.Server, api.Role);
        Assert.Equal(1, api.Confidence);
        Assert.DoesNotContain(result.Ambiguities, a => a.Field == SpecOverrideFields.Role);
    }

    [Fact]
    public void AProcfileInADirectoryWithNoApp_AsksWithTheRepositorysDeployablesAsCandidates()
    {
        var result = Detect(ClientAndServerWith("docs/Procfile", "web: node docs.js\n"));

        var question = Assert.Single(result.Ambiguities, a => a.UnitPath == "docs");
        Assert.Equal(["client", "server"], question.Candidates);
        Assert.Contains("docs/Procfile", question.Reason);
    }

    [Fact]
    public void TwoFilesDisagreeingOnTheStartCommand_OfAUnitBuiltFromTheUsersDockerfile_AskNothing()
    {
        // The Dockerfile's CMD is how it starts; choosing between the two files would change nothing.
        var result = Detect(Fixture35("web: node server.js\n")
            .File("Dockerfile", "FROM node:20\nWORKDIR /app\nCOPY . .\nRUN npm ci\nEXPOSE 8080\nCMD [\"node\", \"server.js\"]\n")
            .File("railway.json", """{"deploy":{"startCommand":"node railway.js"}}""")
            .Build());

        var app = Assert.Single(result.Deployables);
        AssertValue(app.Run.StartCommand, null, DetectionStatus.NotApplicable);
        Assert.Contains(app.Run.StartCommand.Evidence, e => e.Path == "Procfile");
        Assert.Contains(app.Run.StartCommand.Evidence, e => e.Path == "railway.json");
        Assert.Empty(result.Ambiguities);
    }

    [Fact]
    public void DeclarationsThatSetNoRole_LeaveThePlanShapeAsDetectionChoseIt()
    {
        var without = Detect(ClientAndServer());
        var with = Detect(SnapshotFixture.Repo("o/r")
            .File("client/package.json", """{"name":"client","scripts":{"build":"vite build"},"dependencies":{"react":"^18","react-dom":"^18"},"devDependencies":{"vite":"^5"}}""")
            .File("client/vite.config.ts", "export default defineConfig({})")
            .File("client/index.html", "<!doctype html><div id=root></div>")
            .Path("client/package-lock.json")
            .File("client/railway.json", """{"build":{"buildCommand":"npm run build:prod"}}""")
            .File("server/package.json", """{"name":"server","scripts":{"start":"node index.js"},"dependencies":{"express":"^4"}}""")
            .Path("server/yarn.lock")
            .File("server/railway.json", """{"deploy":{"startCommand":"node dist/index.js","healthcheckPath":"/health"}}""")
            .Build());

        Assert.Equal(without.PlanShape, with.PlanShape);
        Assert.Equal(without.Deployables.Select(d => (d.AppRoot, d.Role)), with.Deployables.Select(d => (d.AppRoot, d.Role)));
    }

    public static TheoryData<string> PlainFixtures() => new() { "1", "2", "3", "8", "11", "20", "21" };

    [Theory]
    [MemberData(nameof(PlainFixtures))]
    public void ARepositoryWithNoDeclarations_DeclaresNoReleaseCommand_AndNoProcesses(string fixture)
    {
        var snapshot = fixture switch
        {
            "1" => Fixture1(),
            "2" => Fixture2(),
            "3" => Fixture3(),
            "8" => Fixture8(),
            "11" => Fixture11(),
            "20" => Fixture20(compose: "services:\n  web:\n    build: ./web\n  api:\n    build: ./api\n"),
            _ => DockerfileEvidenceReaderTests.Fixture21(),
        };

        var result = Detect(snapshot);

        Assert.Equal(20, result.PipelineVersion);
        Assert.NotNull(result.Processes);
        Assert.Empty(result.Processes!);
        Assert.NotEmpty(result.Deployables);
        Assert.All(result.Deployables, d =>
        {
            Assert.NotNull(d.Run.ReleaseCommand);
            Assert.Equal(DetectionStatus.NotApplicable, d.Run.ReleaseCommand!.Status);
            // DeployAt's own .NET image migrates in its entrypoint (plan item 2.4); everything else here
            // has no ORM migrations to infer and declares none.
            if (d.Build.Builder.Value == Builder.OwnedDockerfile && d.ManifestPath?.EndsWith(".csproj", StringComparison.Ordinal) == true)
                Assert.Contains("entrypoint", d.Run.ReleaseCommand.Reason);
            else
                Assert.Equal("nothing in the repository declares a release command", d.Run.ReleaseCommand.Reason);
        });
    }

    [Fact]
    public void WithDeclarations_DetectWithOverrides_IsApplyOverTheOverrideFreeResult()
    {
        var snapshot = Fixture31(renderApiStart: "npm run start:prod");
        var raw = Detect(snapshot);
        SpecOverride[] overrides =
        [
            new("api", SpecOverrideFields.StartCommand, "npm run start:prod", Deployable(raw, "api").Run.StartCommand.Fingerprint(), "user-1", At),
            new("web", SpecOverrideFields.Port, "3001", "", "user-1", At),
        ];

        var result = Pipeline.Detect(snapshot, overrides);

        Assert.Equal(
            DetectionJson.SerializeResult(DetectionOverrides.Apply(raw, overrides)),
            DetectionJson.SerializeResult(result));
        // The answer settles the question the two files raised.
        Assert.DoesNotContain(result.Ambiguities, a => a.Field == SpecOverrideFields.StartCommand);
        AssertValue(Deployable(result, "api").Run.ReleaseCommand!, "npm run migrate", DetectionStatus.Detected);
    }

    // ---- Determinism, purity, wiring --------------------------------------------------------------

    public static TheoryData<string> Fixtures() => new() { "1", "2", "3", "8", "11", "20", "21", "32" };

    [Theory]
    [MemberData(nameof(Fixtures))]
    public void TwoRunsOnTheSameSnapshot_SerialiseIdentically(string fixture)
    {
        var snapshot = fixture switch
        {
            "1" => Fixture1(),
            "2" => Fixture2(),
            "3" => Fixture3(),
            "8" => Fixture8(),
            "11" => Fixture11(),
            "20" => Fixture20(compose: "services:\n  web:\n    build: ./web\n  api:\n    build: ./api\n"),
            "21" => DockerfileEvidenceReaderTests.Fixture21(),
            _ => SnapshotFixture.Repo("o/r").File("apps/web/package.json", """{"dependencies":{"next":"14"}}""").Truncated("packages").Build(),
        };

        var first = DetectionJson.SerializeResult(new DetectionPipeline().Detect(snapshot, []));
        var second = DetectionJson.SerializeResult(new DetectionPipeline().Detect(snapshot, []));

        Assert.Equal(first, second);
        Assert.NotEmpty(Detect(snapshot).Units);
    }

    [Fact]
    public void Deployables_AreOrderedByAppRootThenManifest()
    {
        var result = Detect(Fixture20(compose: "services:\n  db:\n    image: postgres:16\n"));

        var keys = result.Deployables.Select(d => (d.AppRoot, d.ManifestPath ?? "")).ToList();
        Assert.Equal(
            keys.OrderBy(k => k.AppRoot, StringComparer.Ordinal).ThenBy(k => k.Item2, StringComparer.Ordinal),
            keys);
    }

    [Fact]
    public void ThePipeline_TakesNoGitHubClient_NorAnythingElseThatCouldReadTheNetwork()
    {
        var type = typeof(DetectionPipeline);
        var parameters = type.GetConstructors().SelectMany(c => c.GetParameters()).Select(p => p.ParameterType);
        var fields = type.GetFields(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
            .Select(f => f.FieldType);

        Assert.Empty(parameters);
        Assert.DoesNotContain(fields, t => t == typeof(IGitHubService) || t == typeof(IGitHubTreeReader)
                                           || t == typeof(IRepositorySnapshotSource) || t == typeof(HttpClient));
    }

    [Fact]
    public void AddInfrastructure_RegistersThePipeline_AsASingleton()
    {
        var services = new ServiceCollection();
        services.AddInfrastructure(new ConfigurationBuilder().Build());

        using var provider = services.BuildServiceProvider();
        var pipeline = provider.GetRequiredService<IDetectionPipeline>();

        Assert.IsType<DetectionPipeline>(pipeline);
        Assert.Same(pipeline, provider.GetRequiredService<IDetectionPipeline>());
        Assert.Equal(20, pipeline.Version);
        Assert.Equal(DeploymentPlanKind.CoolifySingle, pipeline.Detect(Fixture1(), []).PlanShape);
    }

    // ---- Fixtures ---------------------------------------------------------------------------------

    private static RepositorySnapshot Fixture1() => SnapshotFixture.Repo("o/r")
        .File("package.json", """
            {"name":"site","scripts":{"build":"next build","start":"next start"},
             "dependencies":{"next":"14.2.0","react":"18.3.0","react-dom":"18.3.0"}}
            """)
        .Path("package-lock.json", 90_000)
        .Build();

    private static RepositorySnapshot Fixture2() => SnapshotFixture.Repo("o/r")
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
        .File("packages/tsconfig/package.json", """{"name":"tsconfig"}""")
        .Build();

    private static RepositorySnapshot Fixture3() => SnapshotFixture.Repo("o/r")
        .File("package.json", """{"name":"acme","private":true,"workspaces":["apps/*","packages/*"]}""")
        .Path("package-lock.json")
        .File("turbo.json", "{}")
        .File("apps/web/package.json", """{"name":"web","scripts":{"build":"next build","start":"next start"},"dependencies":{"next":"14.2.0","@acme/ui":"*"}}""")
        .File("apps/docs/package.json", """{"name":"docs","scripts":{"build":"next build","start":"next start"},"dependencies":{"next":"14.2.0","@acme/ui":"*"}}""")
        .File("apps/api/package.json", """{"name":"api","scripts":{"start":"node index.js"},"dependencies":{"express":"^4.19.0"}}""")
        .File("packages/ui/package.json", """{"name":"@acme/ui","peerDependencies":{"react":"^18"}}""")
        .Build();

    /// <summary>D5's neighbour (plan item 1.8): an Express API whose vite.config only configures vitest.</summary>
    private static RepositorySnapshot ExpressWithVitest() => SnapshotFixture.Repo("o/r")
        .File("package.json", """
            {"name":"api","scripts":{"start":"node src/index.js","test":"vitest run"},
             "dependencies":{"express":"^4"},"devDependencies":{"vitest":"^1.6.0","vite":"^5"}}
            """)
        .Path("package-lock.json")
        .File("vite.config.ts", "export default defineConfig({ test: { environment: 'node' } })")
        .Build();

    /// <summary>Fixture 23's shape: a Vite client and an Express server, each in its own directory.</summary>
    private static RepositorySnapshot ClientAndServer() => SnapshotFixture.Repo("o/r")
        .File("client/package.json", """{"name":"client","scripts":{"build":"vite build"},"dependencies":{"react":"^18","react-dom":"^18"},"devDependencies":{"vite":"^5"}}""")
        .File("client/vite.config.ts", "export default defineConfig({})")
        .File("client/index.html", "<!doctype html><div id=root></div>")
        .Path("client/package-lock.json")
        .File("server/package.json", """{"name":"server","scripts":{"start":"node index.js"},"dependencies":{"express":"^4"}}""")
        .Path("server/yarn.lock")
        .Build();

    /// <summary><see cref="ClientAndServer"/> with one more file.</summary>
    private static RepositorySnapshot ClientAndServerWith(string path, string text) => SnapshotFixture.Repo("o/r")
        .File("client/package.json", """{"name":"client","scripts":{"build":"vite build"},"dependencies":{"react":"^18","react-dom":"^18"},"devDependencies":{"vite":"^5"}}""")
        .File("client/vite.config.ts", "export default defineConfig({})")
        .File("client/index.html", "<!doctype html><div id=root></div>")
        .Path("client/package-lock.json")
        .File("server/package.json", """{"name":"server","scripts":{"start":"node index.js"},"dependencies":{"express":"^4"}}""")
        .Path("server/yarn.lock")
        .File(path, text)
        .Build();

    /// <summary>A Next website in <c>web/</c> beside an Express API in <c>api/</c> whose vite.config only configures vitest.</summary>
    private static RepositorySnapshot NextBesideExpressWithVitest() => SnapshotFixture.Repo("o/r")
        .File("web/package.json", """{"name":"web","scripts":{"build":"next build","start":"next start"},"dependencies":{"next":"14.2.0"}}""")
        .Path("web/package-lock.json")
        .File("api/package.json", """
            {"name":"api","scripts":{"start":"node src/index.js","test":"vitest run"},
             "dependencies":{"express":"^4"},"devDependencies":{"vitest":"^1.6.0","vite":"^5"}}
            """)
        .Path("api/package-lock.json")
        .File("api/vite.config.ts", "export default defineConfig({ test: { environment: 'node' } })")
        .Build();

    /// <summary>Fixture 20: a Next website in <c>web/</c> and an Express API in <c>api/</c>, each with its own Dockerfile.</summary>
    private static RepositorySnapshot Fixture20(string compose) => SnapshotFixture.Repo("o/compose-app")
        .File("compose.yaml", compose)
        .File("web/Dockerfile", "FROM node:20\nWORKDIR /app\nCOPY package.json ./\nRUN npm install\nCOPY . .\nEXPOSE 3000\nCMD [\"npm\", \"start\"]\n")
        .File("web/package.json", """{"name":"web","scripts":{"build":"next build","start":"next start"},"dependencies":{"next":"14.2.0"}}""")
        .Path("web/package-lock.json")
        .File("api/Dockerfile", "FROM node:20\nWORKDIR /app\nCOPY package.json ./\nRUN npm install\nCOPY . .\nEXPOSE 8080\nCMD [\"node\", \"server.js\"]\n")
        .File("api/package.json", """{"name":"api","scripts":{"start":"node server.js"},"dependencies":{"express":"^4"}}""")
        .Path("api/package-lock.json")
        .Build();
}

/// <summary>
/// The pipeline's result through the snapshot store (plan item 1.7) against a real relational
/// database: the new fields — plan shape, compose path, manifest path — must survive the round trip,
/// or a cached result would come back as a different answer from a fresh one.
/// </summary>
public class DetectionPipelinePersistenceTests : IAsyncLifetime
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");

    public async Task InitializeAsync()
    {
        await _connection.OpenAsync();
        await using var db = new DeployAIDbContext(Options());
        await db.Database.EnsureCreatedAsync();
    }

    public async Task DisposeAsync() => await _connection.DisposeAsync();

    private DbContextOptions<DeployAIDbContext> Options() =>
        new DbContextOptionsBuilder<DeployAIDbContext>().UseSqlite(_connection).Options;

    [Fact]
    public async Task ADetectedResult_IsStoredAndFoundAgain_Unchanged()
    {
        var snapshot = SnapshotFixture.Repo("Acme/Shop")
            .File("compose.yaml", "services:\n  web:\n    build: ./web\n  api:\n    build: ./api\n")
            .File("web/package.json", """{"name":"web","scripts":{"build":"next build","start":"next start"},"dependencies":{"next":"14.2.0"}}""")
            .File("api/package.json", """{"name":"api","scripts":{"start":"node server.js"},"dependencies":{"express":"^4"}}""")
            .Build();
        var pipeline = new DetectionPipeline();
        var result = pipeline.Detect(snapshot, []);
        Assert.Equal(DeploymentPlanKind.CoolifyCompose, result.PlanShape);

        var store = new EfRepositorySnapshotStore(Options(), NullLogger<EfRepositorySnapshotStore>.Instance, TimeProvider.System);
        // A result is only cached beside the snapshot it was detected from, so it can be recomputed.
        await store.SaveAsync(snapshot, CancellationToken.None);
        await store.SaveDetectionAsync("Acme", "Shop", snapshot.CommitSha, result, CancellationToken.None);
        var found = await store.FindDetectionAsync("Acme", "Shop", snapshot.CommitSha, pipeline.Version, CancellationToken.None);

        Assert.NotNull(found);
        Assert.Equal(DetectionJson.SerializeResult(result), DetectionJson.SerializeResult(found));
        Assert.Equal("compose.yaml", found.ComposePath);
        Assert.Equal("web/package.json", found.Deployables.Single(d => d.AppRoot == "web").ManifestPath);
    }
}
