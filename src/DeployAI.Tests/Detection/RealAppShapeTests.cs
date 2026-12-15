using DeployAI.Api.Services.Detection;
using DeployAI.Core.Deployments;
using DeployAI.Core.Detection;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.Detection;
using DeployAI.Infrastructure.GitHub;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace DeployAI.Tests.Detection;

/// <summary>
/// Real repositories whose shape once produced a wrong plan, held against the plan detection makes
/// (plan item 1.43). These were <c>MirqabClassificationTests</c> and <c>TicketHubClassificationTests</c>,
/// pinned against the scan-time classifier; the classifier no longer exists (plan item 1.45), so the
/// same shapes and the same expected roots, roles and databases are pinned here instead, through
/// <see cref="DetectionPlanService"/> over the real pipeline. The later sections hold the shapes the
/// deleted layout answerers' own tests pinned, against the pipeline directly.
/// </summary>
/// <remarks>
/// The repository is a <see cref="SnapshotFixture"/> and the plan's database reads come from it: the
/// reader is a mock that finds nothing, so a database in a plan here was read from the snapshot.
/// </remarks>
public class RealAppShapeTests
{
    private const string Token = "token";

    // ---- Mirqab -------------------------------------------------------------------------------

    /// <summary>
    /// Mirqab's layout as of 3969669: Angular in <c>client/</c>, a .NET solution in <c>src/</c> with the
    /// API beside five class libraries, and the Postgres it needs in the root compose file. Its first
    /// deploy produced a website and nothing else — no server, no database.
    /// </summary>
    private static RepositorySnapshot Mirqab()
    {
        var fixture = SnapshotFixture.Repo("owner/Mirqab")
            .File("client/angular.json", """
                {
                  "projects": {
                    "client": {
                      "projectType": "application",
                      "architect": {
                        "build": {
                          "builder": "@angular-devkit/build-angular:application",
                          "options": { "outputPath": "dist/client" }
                        }
                      }
                    }
                  }
                }
                """)
            .File("client/package.json", """
                {
                  "name": "client",
                  "dependencies": { "@angular/core": "^20.3.0" },
                  "devDependencies": { "@angular/cli": "^20.3.32" },
                  "scripts": { "build": "ng build", "start": "ng serve" }
                }
                """)
            .Path("client/package-lock.json")
            .File("client/proxy.conf.json", "{}")
            .File("src/Mirqab.Api/Mirqab.Api.csproj", """
                <Project Sdk="Microsoft.NET.Sdk.Web">
                  <ItemGroup>
                    <ProjectReference Include="..\Mirqab.Application\Mirqab.Application.csproj" />
                  </ItemGroup>
                </Project>
                """)
            .File("docker-compose.yml", """
                services:
                  postgres:
                    image: postgres:17
                  api:
                    build: .
                """)
            .Path("docs/README.md")
            .Path("tests/.gitkeep");
        foreach (var library in (string[])
                 ["Mirqab.Application", "Mirqab.Core", "Mirqab.Data", "Mirqab.Providers.Coolify", "Mirqab.Providers.GitHub"])
        {
            fixture = fixture.File($"src/{library}/{library}.csproj", """<Project Sdk="Microsoft.NET.Sdk"></Project>""");
        }

        return fixture.Build();
    }

    [Fact]
    public async Task Mirqab_OffersTheDotnetApiAlongsideTheAngularSite()
    {
        var plan = (await PlanAsync(Mirqab(), preferCoolify: true)).Plan;

        var server = Assert.Single(plan.Parts, part => part.Role == "server");
        Assert.Equal("dotnet", server.Framework);
        Assert.Equal("src/Mirqab.Api", server.ServiceDirectory);

        var website = Assert.Single(plan.Parts, part => part.Role == "website");
        Assert.Equal("angular", website.Framework);
        Assert.Equal("client", website.RootDirectory);
    }

    [Fact]
    public async Task Mirqab_OffersThePostgresItsComposeFileAsksFor()
    {
        var plan = (await PlanAsync(Mirqab(), preferCoolify: true)).Plan;

        Assert.Contains(plan.Parts, part => part.Role == "database" && part.DatabaseEngine == "postgres");
    }

    /// <summary>
    /// <c>client/</c> holds a <c>package.json</c> and sorts before <c>src/</c>; the classifier's ranking
    /// had to exclude frontend folder names so the site was not deployed twice and the API not at all.
    /// </summary>
    [Fact]
    public async Task Mirqab_DoesNotMistakeTheAngularClientForTheServer()
    {
        var plan = (await PlanAsync(Mirqab(), preferCoolify: true)).Plan;

        Assert.DoesNotContain(plan.Parts, part => part.Role == "server" && part.RootDirectory == "client");
    }

    // ---- TicketHub ----------------------------------------------------------------------------

    /// <summary>
    /// TicketHub: an Angular client, a solution at the root, the API beside its class library. No
    /// compose file, no Prisma schema, and the committed connection string is <c>""</c> — the right,
    /// secret-free thing to commit. Its plan offered no database for an app whose startup runs
    /// migrations; the driver package in the project file is the one signal that is never empty.
    /// </summary>
    private static RepositorySnapshot TicketHub(string serverPackages) =>
        SnapshotFixture.Repo("owner/TicketHub")
            .File("TicketHub.sln", """
                Microsoft Visual Studio Solution File, Format Version 12.00
                Project("{9A19103F-16F7-4668-BE54-9A1E7A4F7556}") = "TicketHub.Data", "TicketHub.Data\TicketHub.Data.csproj", "{A1}"
                EndProject
                Project("{9A19103F-16F7-4668-BE54-9A1E7A4F7556}") = "TicketHub.Server", "TicketHub.Server\TicketHub.Server.csproj", "{A2}"
                EndProject
                """)
            .File("NuGet.config", "<configuration />")
            .File("tickethub.client/angular.json",
                """{ "projects": { "client": { "projectType": "application", "architect": { "build": { "options": { "outputPath": "dist/tickethub.client/browser" } } } } } }""")
            .File("tickethub.client/package.json",
                """{ "dependencies": { "@angular/core": "^20.0.0" }, "devDependencies": { "@angular/cli": "^20.0.0" }, "scripts": { "build": "ng build" } }""")
            .Path("tickethub.client/package-lock.json")
            .File("TicketHub.Server/TicketHub.Server.csproj", $"""
                <Project Sdk="Microsoft.NET.Sdk.Web">
                  <ItemGroup>
                {serverPackages}
                    <ProjectReference Include="..\TicketHub.Data\TicketHub.Data.csproj" />
                  </ItemGroup>
                </Project>
                """)
            .File("TicketHub.Server/appsettings.json", """{ "ConnectionStrings": { "DefaultConnection": "" } }""")
            .File("TicketHub.Server/Program.cs", "var app = WebApplication.CreateBuilder(args).Build(); app.Run();")
            .File("TicketHub.Data/TicketHub.Data.csproj", """<Project Sdk="Microsoft.NET.Sdk" />""")
            .Build();

    private const string NpgsqlPackage =
        """    <PackageReference Include="Npgsql.EntityFrameworkCore.PostgreSQL" Version="8.0.10" />""";

    private const string LoggingPackageOnly =
        """    <PackageReference Include="Serilog.AspNetCore" Version="8.0.0" />""";

    [Fact]
    public async Task TicketHub_IsTheAngularClientAndTheServerProject()
    {
        var plan = (await PlanAsync(TicketHub(NpgsqlPackage), preferCoolify: false)).Plan;

        var website = Assert.Single(plan.Parts, part => part.Role == "website");
        Assert.Equal("angular", website.Framework);
        Assert.Equal("tickethub.client", website.RootDirectory);
        var server = Assert.Single(plan.Parts, part => part.Role == "server");
        Assert.Equal("dotnet", server.Framework);
        Assert.Equal("TicketHub.Server", server.ServiceDirectory);
    }

    [Fact]
    public async Task TicketHub_OffersThePostgresTheProjectFileAsksFor()
    {
        var plan = (await PlanAsync(TicketHub(NpgsqlPackage), preferCoolify: false)).Plan;

        Assert.Contains(plan.Parts, part => part.Role == "database" && part.DatabaseEngine == "postgres");
    }

    /// <summary>
    /// The plan is what the user reads before agreeing to it, so it has to say the database is coming —
    /// not provision one silently, and not leave them to know they needed it.
    /// </summary>
    [Fact]
    public async Task TicketHub_SaysTheDatabaseIsPartOfThePlan()
    {
        var plan = (await PlanAsync(TicketHub(NpgsqlPackage), preferCoolify: false)).Plan;

        Assert.Contains("needs a database", plan.PlainSummary);
    }

    /// <summary>
    /// The same repository without a database driver gets no database: guessing one provisions a
    /// resource the app never opens, and bills for it.
    /// </summary>
    [Fact]
    public async Task TicketHub_OffersNoDatabase_WhenTheProjectReferencesNoDriver()
    {
        var plan = (await PlanAsync(TicketHub(LoggingPackageOnly), preferCoolify: false)).Plan;

        Assert.DoesNotContain(plan.Parts, part => part.Role == "database");
    }

    // ---- Shapes the deleted legacy answerers' tests pinned (plan item 1.45) --------------------
    // Ported before those tests went: each is a real repository shape that neither the corpus (1.44)
    // nor the detection tests already held.

    /// <summary>
    /// iDaara: Visual Studio's "ASP.NET Core with Angular" template. The server project names the
    /// client's <c>.esproj</c> through its SPA proxy, the solution lists both, and the server's own
    /// Dockerfile sits in <c>iDaara.Server/</c> but copies from the repository root —
    /// <c>COPY [iDaara.Server/iDaara.Server.csproj, iDaara.Server/]</c> — so building it from its own
    /// folder fails on a path that is not there. The legacy server detector's and Dockerfile analyser's
    /// tests pinned that root context against the code detection replaced; it is pinned here instead.
    /// </summary>
    private static RepositorySnapshot IDaara() =>
        SnapshotFixture.Repo("owner/iDaara")
            .File("iDaara.sln", """
                Microsoft Visual Studio Solution File, Format Version 12.00
                Project("{54A90642-561A-4BB1-A94E-469ADEE60C69}") = "idaara.client", "idaara.client\idaara.client.esproj", "{B1}"
                EndProject
                Project("{9A19103F-16F7-4668-BE54-9A1E7A4F7556}") = "iDaara.Server", "iDaara.Server\iDaara.Server.csproj", "{B2}"
                EndProject
                """)
            .File("iDaara.Server/iDaara.Server.csproj", """
                <Project Sdk="Microsoft.NET.Sdk.Web">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <SpaRoot>..\idaara.client</SpaRoot>
                    <SpaProxyLaunchCommand>npm start</SpaProxyLaunchCommand>
                    <SpaProxyServerUrl>https://localhost:4200</SpaProxyServerUrl>
                  </PropertyGroup>
                  <ItemGroup>
                    <PackageReference Include="Microsoft.AspNetCore.SpaProxy" Version="10.0.0" />
                  </ItemGroup>
                  <ItemGroup>
                    <ProjectReference Include="..\idaara.client\idaara.client.esproj">
                      <ReferenceOutputAssembly>false</ReferenceOutputAssembly>
                    </ProjectReference>
                  </ItemGroup>
                </Project>
                """)
            .Path("iDaara.Server/Program.cs")
            .File("iDaara.Server/Dockerfile", """
                FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS base
                WORKDIR /app
                EXPOSE 8080

                FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
                WORKDIR /src
                COPY ["iDaara.Server/iDaara.Server.csproj", "iDaara.Server/"]
                COPY ["idaara.client/idaara.client.esproj", "idaara.client/"]
                RUN dotnet restore "./iDaara.Server/iDaara.Server.csproj"
                COPY . .
                WORKDIR "/src/iDaara.Server"
                RUN dotnet publish "./iDaara.Server.csproj" -c Release -o /app/publish

                FROM base AS final
                WORKDIR /app
                COPY --from=build /app/publish .
                ENTRYPOINT ["dotnet", "iDaara.Server.dll"]
                """)
            .File("idaara.client/idaara.client.esproj", """<Project Sdk="Microsoft.VisualStudio.JavaScript.Sdk/1.0.1184077" />""")
            .File("idaara.client/package.json", """
                { "name": "idaara.client", "scripts": { "start": "ng serve", "build": "ng build" },
                  "dependencies": { "@angular/core": "^19.0.0" }, "devDependencies": { "@angular/cli": "^19.0.0" } }
                """)
            .File("idaara.client/angular.json", """
                { "projects": { "idaara.client": { "projectType": "application",
                  "architect": { "build": { "builder": "@angular-devkit/build-angular:application",
                    "options": { "outputPath": "dist/idaara.client" } } } } } }
                """)
            .Path("idaara.client/package-lock.json")
            .Build();

    [Fact]
    public void IDaara_TheServerBuildsFromTheRepositoryRoot_WithItsOwnDockerfile()
    {
        var result = Pipeline.Detect(IDaara(), []);

        var server = Assert.Single(result.Deployables);
        Assert.Equal("iDaara.Server", server.AppRoot);
        Assert.Equal(UnitRole.Server, server.Role);
        Assert.Equal("iDaara.Server/iDaara.Server.csproj", server.ManifestPath);
        Assert.Equal("iDaara.Server/Dockerfile", server.Build.DockerfilePath.Value);
        // The repository root, because every COPY source is written from there.
        Assert.Equal(DetectionStatus.Detected, server.Build.BuildContext.Status);
        Assert.Equal(RepositoryPath.Root, server.Build.BuildContext.Value);
    }

    /// <summary>The Angular client is built by MSBuild as the server's SPA, not deployed beside it.</summary>
    [Fact]
    public void IDaara_TheClientIsPartOfTheServerBuild_NotASecondDeployable()
    {
        var result = Pipeline.Detect(IDaara(), []);

        var client = Assert.Single(result.Units, u => u.AppRoot == "idaara.client");
        Assert.Equal(UnitKind.Library, client.Kind);
        Assert.Contains("iDaara.Server/iDaara.Server.csproj", client.NotDeployedReason);
        Assert.Equal(DeploymentPlanKind.CoolifySingle, result.PlanShape);
    }

    /// <summary>
    /// An Angular <c>client/</c> beside a .NET <c>server/</c>, nothing else. <c>client</c> sorts first,
    /// and the one-level layout resolver took the first directory holding any application manifest — so
    /// asked "where is the server" at the root it answered <c>client</c>, which is why the server
    /// discovery's tests kept a folder-name ranking of their own. Detection answers both roles.
    /// </summary>
    [Fact]
    public void ClientBeforeServer_TheServerIsTheDotnetFolder_AndTheClientIsTheWebsite()
    {
        var result = Pipeline.Detect(
            SnapshotFixture.Repo("owner/split")
                .File("client/package.json", """{ "name": "client", "dependencies": { "@angular/core": "19.0.0" }, "scripts": { "build": "ng build" } }""")
                .Path("client/package-lock.json")
                .File("server/My.Api.csproj", """<Project Sdk="Microsoft.NET.Sdk.Web"></Project>""")
                .Path("server/Program.cs")
                .Build(),
            []);

        var server = Assert.Single(result.Deployables, d => d.Role == UnitRole.Server);
        Assert.Equal("server", server.AppRoot);
        Assert.Equal("dotnet", server.Framework.Value);
        var website = Assert.Single(result.Deployables, d => d.Role == UnitRole.Website);
        Assert.Equal("client", website.AppRoot);
        Assert.Equal("angular", website.Framework.Value);
        Assert.Equal(DeploymentPlanKind.CoolifyFullStack, result.PlanShape);
    }

    /// <summary>
    /// One directory, two project files: <c>Nabdah.Modules.csproj</c> listed before
    /// <c>Nabdah.Api.csproj</c>. Publishing the first is an image with no entry point — the incident the
    /// compose signals reader's web-project preference existed for. The web project is the deployable,
    /// and its manifest is named, because the directory alone does not say which project to publish.
    /// </summary>
    [Fact]
    public void Nabdah_TwoProjectsInOneFolder_TheWebProjectIsTheOneDeployed()
    {
        var result = Pipeline.Detect(
            SnapshotFixture.Repo("owner/nabdah")
                .File("server/Nabdah.Modules.csproj", """<Project Sdk="Microsoft.NET.Sdk" />""")
                .File("server/Nabdah.Api.csproj", """<Project Sdk="Microsoft.NET.Sdk.Web" />""")
                .Path("server/Program.cs")
                .Build(),
            []);

        var server = Assert.Single(result.Deployables);
        Assert.Equal("server", server.AppRoot);
        Assert.Equal("server/Nabdah.Api.csproj", server.ManifestPath);
        Assert.Equal("dotnet publish \"Nabdah.Api.csproj\" -c Release -o out", server.Build.BuildCommand.Value);
        Assert.Contains(result.Units, u => u.ManifestPath == "server/Nabdah.Modules.csproj" && u.Kind == UnitKind.Library);
    }

    /// <summary>
    /// A solution of class libraries and nothing else. The project locator and the layout resolver both
    /// refused to nominate one — guessing is how a build ends up with no entry point — and so does
    /// detection: no deployable, and not an inconclusive scan either, because everything was read.
    /// </summary>
    [Fact]
    public void LibrariesOnly_NothingIsDeployed_AndTheScanIsNotBlind()
    {
        var result = Pipeline.Detect(
            SnapshotFixture.Repo("owner/libs")
                .File("Libs.sln", """
                    Microsoft Visual Studio Solution File, Format Version 12.00
                    Project("{9A19103F-16F7-4668-BE54-9A1E7A4F7556}") = "Domain", "src\Domain\Domain.csproj", "{A1}"
                    EndProject
                    Project("{9A19103F-16F7-4668-BE54-9A1E7A4F7556}") = "Persistence", "src\Persistence\Persistence.csproj", "{A2}"
                    EndProject
                    """)
                .File("src/Domain/Domain.csproj", """<Project Sdk="Microsoft.NET.Sdk" />""")
                .File("src/Persistence/Persistence.csproj", """<Project Sdk="Microsoft.NET.Sdk" />""")
                .Build(),
            []);

        Assert.Empty(result.Deployables);
        Assert.Equal(2, result.Units.Count);
        Assert.All(result.Units, u => Assert.Equal(UnitKind.Library, u.Kind));
        Assert.False(result.IsInconclusive);
    }

    // ---- Internhub ----------------------------------------------------------------------------

    /// <summary>
    /// Internhub, the first app deployed onto DeployAt's servers (2026-12-11): the API project names no
    /// driver itself, the Postgres driver is in the Infrastructure library it references, appsettings.json
    /// declares no connection string, and Program.cs throws "Set ConnectionStrings__Database." without one.
    /// The plan offered no database and the deploy crash-looped on that exception.
    /// </summary>
    private static RepositorySnapshot Internhub() =>
        SnapshotFixture.Repo("owner/Internhub")
            .File("src/frontend/internhub-web/angular.json",
                """{ "projects": { "internhub-web": { "projectType": "application", "architect": { "build": { "options": { "outputPath": "dist/internhub-web" } } } } } }""")
            .File("src/frontend/internhub-web/package.json",
                """{ "dependencies": { "@angular/core": "^20.0.0" }, "devDependencies": { "@angular/cli": "^20.0.0" }, "scripts": { "build": "ng build" } }""")
            .Path("src/frontend/internhub-web/package-lock.json")
            .File("src/backend/Internhub.Api/Internhub.Api.csproj", """
                <Project Sdk="Microsoft.NET.Sdk.Web">
                  <ItemGroup>
                    <ProjectReference Include="..\Internhub.Infrastructure\Internhub.Infrastructure.csproj" />
                  </ItemGroup>
                </Project>
                """)
            .File("src/backend/Internhub.Api/appsettings.json", """{ "Logging": { "LogLevel": { "Default": "Information" } } }""")
            .File("src/backend/Internhub.Api/Program.cs", """
                var builder = WebApplication.CreateBuilder(args);
                var connection = builder.Configuration.GetConnectionString("Database")
                    ?? throw new InvalidOperationException("Set ConnectionStrings__Database.");
                var app = builder.Build(); app.Run();
                """)
            .File("src/backend/Internhub.Infrastructure/Internhub.Infrastructure.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <ItemGroup>
                    <ProjectReference Include="../Internhub.Domain/Internhub.Domain.csproj" />
                    <PackageReference Include="Npgsql.EntityFrameworkCore.PostgreSQL" Version="10.0.0" />
                  </ItemGroup>
                </Project>
                """)
            .File("src/backend/Internhub.Domain/Internhub.Domain.csproj", """<Project Sdk="Microsoft.NET.Sdk" />""")
            .Build();

    [Fact]
    public async Task Internhub_OffersThePostgresItsReferencedLibraryAsksFor()
    {
        var plan = (await PlanAsync(Internhub(), preferCoolify: true)).Plan;

        Assert.Contains(plan.Parts, part => part.Role == "database" && part.DatabaseEngine == "postgres");
    }

    [Fact]
    public async Task Internhub_WiresTheConnectionStringNameItsCodeAsksFor()
    {
        var snapshot = Internhub();
        var result = Pipeline.Detect(snapshot, []);
        var server = DetectionPlanProjector.PlannedServer(result);
        Assert.NotNull(server);

        var profile = await PlanService(snapshot).DatabaseRequirementForAsync(
            Token, "owner", "repo", result, snapshot, BoundUnitLayoutSource.LayoutFor(server!), CancellationToken.None);

        Assert.True(profile.RequiresPostgres);
        Assert.Contains("Database", profile.ConnectionStringKeys);
    }

    /// <summary>
    /// The FastAPI and Go test apps (2026-12-15): each opens PostgreSQL through <c>DATABASE_URL</c> and names its
    /// driver only in its dependency list (psycopg, pgx). The plan offered no database for either, and the wizard's
    /// menu has no PostgreSQL to add, so each deployed into a crash on its first connection.
    /// </summary>
    [Theory]
    [InlineData("requirements.txt", "fastapi==0.115.6\nuvicorn[standard]==0.34.0\npsycopg[binary]==3.2.3\n", "main.py", "from fastapi import FastAPI\napp = FastAPI()\n")]
    [InlineData("go.mod", "module example.com/notes\n\ngo 1.23\n\nrequire github.com/jackc/pgx/v5 v5.7.2\n", "main.go", "package main\n\nimport \"net/http\"\n\nfunc main() { http.ListenAndServe(\":8080\", nil) }\n")]
    public async Task AServerThatListsAPostgresDriver_IsOfferedPostgres(string manifest, string manifestContent, string entry, string entryContent)
    {
        var snapshot = SnapshotFixture.Repo("owner/notes").File(manifest, manifestContent).File(entry, entryContent).Build();

        var plan = (await PlanAsync(snapshot, preferCoolify: true)).Plan;

        Assert.Contains(plan.Parts, part => part.Role == "server");
        Assert.Contains(plan.Parts, part => part.Role == "database" && part.DatabaseEngine == "postgres");
    }

    [Fact]
    public async Task AServerThatListsNoDatabaseDriver_IsOfferedNone()
    {
        var snapshot = SnapshotFixture.Repo("owner/notes")
            .File("requirements.txt", "fastapi==0.115.6\nuvicorn==0.34.0\n")
            .File("main.py", "from fastapi import FastAPI\napp = FastAPI()\n")
            .Build();

        var plan = (await PlanAsync(snapshot, preferCoolify: true)).Plan;

        Assert.DoesNotContain(plan.Parts, part => part.Role == "database");
    }

    private static readonly DetectionPipeline Pipeline = new();

    // ---- plumbing -----------------------------------------------------------------------------

    private static DetectionPlanService PlanService(RepositorySnapshot snapshot)
    {
        var reader = new Mock<IRepositoryReader>();
        reader.Setup(r => r.FindAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(),
                It.IsAny<RepositoryLayout>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((RepositoryFile?)null);
        return new DetectionPlanService(
            new SnapshotDetection(snapshot), reader.Object, new DatabaseRequirementDetector(),
            NullLogger<DetectionPlanService>.Instance);
    }

    private static async Task<DeploymentPlanProjection> PlanAsync(RepositorySnapshot snapshot, bool preferCoolify)
    {
        var reader = new Mock<IRepositoryReader>();
        reader.Setup(r => r.FindAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(),
                It.IsAny<RepositoryLayout>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((RepositoryFile?)null);
        var service = new DetectionPlanService(
            new SnapshotDetection(snapshot), reader.Object, new DatabaseRequirementDetector(),
            NullLogger<DetectionPlanService>.Instance);

        var projection = await service.PlanAsync(Token, "owner", "repo", "main", preferCoolify, CancellationToken.None);

        Assert.Equal(PlanDetectionSource.Detection, projection.Detection.Source);
        return projection;
    }

    /// <summary>The real pipeline over one snapshot.</summary>
    private sealed class SnapshotDetection(RepositorySnapshot snapshot) : IDetectionService
    {
        public Task<ProjectDetection> DetectRepositoryAsync(string githubToken, string owner, string repo, string gitRef, CancellationToken ct)
        {
            var result = RealAppShapeTests.Pipeline.Detect(snapshot, []);
            return Task.FromResult(new ProjectDetection(snapshot, result, null, result));
        }

        public Task<ProjectDetection> DetectAsync(Project project, string gitRef, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<TargetDetection> DetectForTargetAsync(Project project, DeployTarget target, string gitRef, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}
