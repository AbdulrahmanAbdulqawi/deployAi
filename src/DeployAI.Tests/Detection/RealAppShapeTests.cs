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
/// pinned against <c>RepositoryClassifier</c>; the classifier no longer plans anything, so the same
/// shapes and the same expected roots, roles and databases are pinned here instead, through
/// <see cref="DetectionPlanService"/> over the real pipeline.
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

    // ---- plumbing -----------------------------------------------------------------------------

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
        private static readonly DetectionPipeline Pipeline = new();

        public Task<ProjectDetection> DetectRepositoryAsync(string githubToken, string owner, string repo, string gitRef, CancellationToken ct)
        {
            var result = Pipeline.Detect(snapshot, []);
            return Task.FromResult(new ProjectDetection(snapshot, result, null, result));
        }

        public Task<ProjectDetection> DetectAsync(Project project, string gitRef, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<TargetDetection> DetectForTargetAsync(Project project, DeployTarget target, string gitRef, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}
