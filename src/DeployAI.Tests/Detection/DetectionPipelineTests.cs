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
    public void AnEcosystemDeployAtCannotDetectYet_SaysSo_InsteadOfFindingNothing()
    {
        var result = Detect(SnapshotFixture.Repo("o/r")
            .File("pyproject.toml", "[project]\nname = \"api\"\n")
            .Build());

        Assert.Empty(result.Deployables);
        Assert.True(result.IsInconclusive);
        Assert.Contains("found a Python app at the repository root; DeployAt cannot detect Python yet", result.InconclusiveReasons);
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
        Assert.Equal(1, pipeline.Version);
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
