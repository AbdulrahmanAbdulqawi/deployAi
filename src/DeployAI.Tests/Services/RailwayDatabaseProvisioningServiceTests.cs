using DeployAI.Api.Services;
using DeployAI.Api.Services.Detection;
using DeployAI.Core.Detection;
using DeployAI.Core.Providers;
using DeployAI.Core.Security;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.GitHub;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace DeployAI.Tests.Services;

public class RailwayDatabaseProvisioningServiceTests
{
    private const string Owner = "tester";
    private const string Repo = "yemenConnect";
    private const string Branch = "main";

    private const string WebCsproj = """<Project Sdk="Microsoft.NET.Sdk.Web"></Project>""";

    [Fact]
    public async Task DetectRequirements_ReadsTheAppsettingsInsideTheNestedProject()
    {
        // The layout this service used to walk to by hand: the service directory is the build
        // context and holds project directories, and the connection strings live one level down.
        // Behaviour must be identical now that the walk is detection's: the layout names the API's folder.
        var github = Monorepo("""{ "ConnectionStrings": { "Postgres": "Host=localhost;Database=yemenhub" } }""");

        var profile = await Detect(github, serviceDirectory: "backend/src", YemenHubApi);

        Assert.True(profile.RequiresPostgres);
        Assert.Contains("Postgres", profile.ConnectionStringKeys);
        Assert.False(profile.IsInconclusive);
    }

    /// <summary>TicketHub's appsettings: the right thing to commit, and no database named anywhere in it.</summary>
    private const string EmptyConnectionString = """{ "ConnectionStrings": { "DefaultConnection": "" } }""";

    private const string NpgsqlCsproj = """
        <Project Sdk="Microsoft.NET.Sdk.Web">
          <ItemGroup>
            <PackageReference Include="Npgsql.EntityFrameworkCore.PostgreSQL" Version="8.0.4" />
          </ItemGroup>
        </Project>
        """;

    [Fact]
    public async Task DetectRequirements_ReadsTheUnitsCsproj_WhenTheConnectionStringIsEmpty()
    {
        // D16. TicketHub commits "DefaultConnection": "" and runs migrations at startup; its only
        // declaration of Postgres is the Npgsql package reference. The wizard's classifier already
        // read the csproj and offered a database, but this deploy-time scan did not, so the deploy
        // provisioned nothing and the API crash-looped against an empty connection string.
        var github = new Mock<IGitHubService>();
        StubDir(github, "backend/src", Dir("backend/src/TicketHub.Api"));
        StubDir(github, "backend/src/TicketHub.Api",
            File("backend/src/TicketHub.Api/TicketHub.Api.csproj"),
            File("backend/src/TicketHub.Api/appsettings.json"));
        StubFile(github, "backend/src/TicketHub.Api/TicketHub.Api.csproj", NpgsqlCsproj);
        StubFile(github, "backend/src/TicketHub.Api/appsettings.json", EmptyConnectionString);

        var profile = await Detect(github, serviceDirectory: "backend/src",
            Read("backend/src", "backend/src/TicketHub.Api", "backend/src/TicketHub.Api/TicketHub.Api.csproj"));

        Assert.False(profile.IsInconclusive);
        Assert.True(profile.RequiresPostgres);
    }

    [Fact]
    public async Task DetectRequirements_ReadsTheBoundUnitsCsproj_AtItsManifestPath()
    {
        // The same TicketHub shape, through a unit detection bound: the target is configured as
        // "backend", which the resolver's one-level descent cannot see past. The csproj is read at the
        // path detection named, not rediscovered.
        const string api = "backend/src/TicketHub.Api";
        var github = new Mock<IGitHubService>();
        StubFile(github, api + "/TicketHub.Api.csproj", NpgsqlCsproj);
        StubFile(github, api + "/appsettings.json", EmptyConnectionString);

        var (service, project, target) = Build(github, serviceDirectory: "backend",
            bind: _ => BoundUnit(api, api + "/TicketHub.Api.csproj"));
        var profile = await service.DetectRequirementsAsync(project, target, Branch, CancellationToken.None);

        Assert.False(profile.IsInconclusive);
        Assert.True(profile.RequiresPostgres);
    }

    [Fact]
    public async Task DetectRequirements_FindsTheDriverInAReferencedLibrary_AndTheNameTheCodeAsksFor()
    {
        // Internhub (2026-12-11): Npgsql is in the Infrastructure library the API references, and the
        // connection string is named only in Program.cs. The deploy-time scan read only the API's own
        // project file, so the deploy provisioned nothing and the API crash-looped on
        // "Set ConnectionStrings__Database."
        const string api = "src/backend/Internhub.Api";
        var github = new Mock<IGitHubService>();
        StubFile(github, api + "/Internhub.Api.csproj",
            """<Project Sdk="Microsoft.NET.Sdk.Web"><ItemGroup><ProjectReference Include="..\Internhub.Infrastructure\Internhub.Infrastructure.csproj" /></ItemGroup></Project>""");
        StubFile(github, "src/backend/Internhub.Infrastructure/Internhub.Infrastructure.csproj", NpgsqlCsproj);
        StubFile(github, api + "/Program.cs",
            """var c = builder.Configuration.GetConnectionString("Database") ?? throw new InvalidOperationException("Set ConnectionStrings__Database.");""");

        var (service, project, target) = Build(github, serviceDirectory: api,
            bind: _ => BoundUnit(api, api + "/Internhub.Api.csproj"));
        var profile = await service.DetectRequirementsAsync(project, target, Branch, CancellationToken.None);

        Assert.True(profile.RequiresPostgres);
        Assert.Contains("Database", profile.ConnectionStringKeys);
    }

    [Fact]
    public async Task DetectRequirements_ForAComposeTarget_ReadsTheBoundServerUnit_NotTheWebsite()
    {
        // Picking the server half of a compose target is the source's job now (BoundUnitLayoutSource).
        // The service asks for the target as stored and reads whatever unit comes back -- the API, not
        // the website's client/ folder.
        var github = new Mock<IGitHubService>();
        StubFile(github, "src/Mirqab.Api/Mirqab.Api.csproj", NpgsqlCsproj);
        StubFile(github, "src/Mirqab.Api/appsettings.json",
            """{ "ConnectionStrings": { "Postgres": "Host=localhost;Database=mirqab" } }""");

        DeployTarget? asked = null;
        var (service, project, target) = BuildCompose(github, websiteRoot: "client", composeServerDirectory: "src/Mirqab.Api",
            bind: t =>
            {
                asked = t;
                return BoundUnit("src/Mirqab.Api", "src/Mirqab.Api/Mirqab.Api.csproj");
            });

        var profile = await service.DetectRequirementsAsync(project, target, Branch, CancellationToken.None);

        Assert.Same(target, asked);
        Assert.True(profile.RequiresPostgres);
        Assert.Contains("Postgres", profile.ConnectionStringKeys);
        github.Verify(g => g.GetFileContentAsync(
            It.IsAny<string>(), Owner, Repo, It.Is<string>(path => path.StartsWith("client/")), Branch, It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task DetectRequirements_ForAComposeTarget_ReadsTheServerDirectoryNotTheWebsites()
    {
        // Mirqab's shape: one compose target carries the website's own rootDirectory ("client")
        // because that is the half facing the browser, and the server's actual location separately
        // in composeServerDirectory. Reading serviceDirectory/rootDirectory off this target — the
        // rule for a split deploy's dedicated server target — searched under client/ for
        // appsettings.json, found nothing, and reported no database requirement for an app whose
        // Program.cs throws on line one without one.
        var github = new Mock<IGitHubService>();
        StubDir(github, "src/Mirqab.Api", File("src/Mirqab.Api/Mirqab.Api.csproj"), File("src/Mirqab.Api/appsettings.json"));
        StubFile(github, "src/Mirqab.Api/Mirqab.Api.csproj", WebCsproj);
        StubFile(github, "src/Mirqab.Api/appsettings.json",
            """{ "ConnectionStrings": { "Postgres": "Host=localhost;Database=mirqab" } }""");

        var (service, project, target) = BuildCompose(github, websiteRoot: "client", composeServerDirectory: "src/Mirqab.Api",
            layout: Read("src/Mirqab.Api", "src/Mirqab.Api", "src/Mirqab.Api/Mirqab.Api.csproj"));

        var profile = await service.DetectRequirementsAsync(project, target, Branch, CancellationToken.None);

        Assert.True(profile.RequiresPostgres);
        Assert.Contains("Postgres", profile.ConnectionStringKeys);
        Assert.False(profile.IsInconclusive);
    }

    [Fact]
    public async Task DetectRequirements_ReadsAPrismaSchemaBesideTheApp()
    {
        // New here. Classification already looked at prisma/schema.prisma, but the deploy path did
        // not, so a Node app whose only evidence is its schema was promised Postgres at the wizard
        // and then deployed without one.
        var github = new Mock<IGitHubService>();
        StubDir(github, "apps/api", File("apps/api/package.json"));
        StubFile(github, "apps/api/package.json", """{ "name": "api" }""");
        StubFile(github, "apps/api/prisma/schema.prisma",
            """datasource db { provider = "postgresql" url = env("DATABASE_URL") }""");

        var profile = await Detect(github, serviceDirectory: "apps/api", Read("apps/api", "apps/api", "apps/api/package.json"));

        Assert.True(profile.RequiresPostgres);
        Assert.False(profile.IsInconclusive);
    }

    [Fact]
    public async Task DetectRequirements_ReadsAPythonServersDependencyList()
    {
        // The FastAPI test app (2026-12-15) named PostgreSQL only in requirements.txt (psycopg); the plan
        // and this scan read no dependency list outside .NET, so it deployed with no database.
        var github = new Mock<IGitHubService>();
        StubDir(github, "api", File("api/requirements.txt"), File("api/main.py"));
        StubFile(github, "api/requirements.txt", "fastapi==0.115.6\npsycopg[binary]==3.2.3\n");

        var profile = await Detect(github, serviceDirectory: "api", Read("api", "api", "api/requirements.txt"));

        Assert.True(profile.RequiresPostgres);
        Assert.False(profile.IsInconclusive);
    }

    [Fact]
    public async Task DetectRequirements_ReadsACompose_FileBesideTheAppNotOnlyAtTheRepoRoot()
    {
        // Root-only was the old rule, so a monorepo that keeps its compose file with its backend
        // was read as needing nothing.
        var github = Monorepo(appsettings: null);
        StubFile(github, "backend/src/YemenHub.Api/docker-compose.yml",
            """
            services:
              cache:
                image: redis:7
            """);

        var profile = await Detect(github, serviceDirectory: "backend/src", YemenHubApi);

        Assert.True(profile.RequiresRedis);
    }

    [Fact]
    public async Task DetectRequirements_SaysItCouldNotLook_RatherThanThatNoDatabaseIsNeeded()
    {
        // The distinction the whole migration is for. An app that needs Postgres and gets none
        // starts cleanly and fails at its first query, which looks nothing like a scan that could
        // not run — so the two must never produce the same profile.
        var github = new Mock<IGitHubService>();

        var profile = await Detect(github, serviceDirectory: "backend/src");

        Assert.True(profile.IsInconclusive);
        Assert.False(profile.RequiresPostgres);
        Assert.False(profile.RequiresRedis);
    }

    [Fact]
    public async Task EnsureFromRepo_ReportsAnInconclusiveScanForTheDeployLog()
    {
        var github = new Mock<IGitHubService>();
        var (service, project, target) = Build(github);

        var note = await service.EnsureFromRepoAsync(project, target, Branch, CancellationToken.None);

        Assert.NotNull(note);
        Assert.Contains("Could not read", note);
    }

    /// <summary>What <see cref="BoundUnitLayoutSource"/> hands back when detection gave no unit (plan item 1.41).</summary>
    private static BoundUnitLayout Unbound(string directory) => new(
        new RepositoryLayout(directory, directory, null, [directory], []),
        BoundLayoutSource.Unbound,
        null,
        "Two apps could be this target: 'api-one' (server), 'api-two' (server). Choose which one it deploys.");

    [Fact]
    public async Task DetectRequirements_AnUnboundTarget_IsInconclusive_AndReadsNothing()
    {
        // The resolver used to supply a layout here by guessing; a guess that missed the app read as
        // "needs no database", and the app failed at its first query.
        var github = new Mock<IGitHubService>(MockBehavior.Strict);
        var (service, project, target) = Build(github, serviceDirectory: "backend/src", bind: _ => Unbound("backend/src"));

        var profile = await service.DetectRequirementsAsync(project, target, Branch, CancellationToken.None);

        Assert.True(profile.IsInconclusive);
        Assert.False(profile.RequiresPostgres);
        Assert.False(profile.RequiresRedis);
        github.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task EnsureFromRepo_AnUnboundTarget_SaysItCannotTell_AndWhy_RatherThanNothing()
    {
        var github = new Mock<IGitHubService>(MockBehavior.Strict);
        var (service, project, target) = Build(github, serviceDirectory: "backend/src", bind: _ => Unbound("backend/src"));

        var note = await service.EnsureFromRepoAsync(project, target, Branch, CancellationToken.None);

        Assert.NotNull(note);
        Assert.Contains("DeployAt could not tell which app this target is", note);
        Assert.Contains("Choose which one it deploys", note);
        Assert.Contains("needs a database", note);
        github.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task EnsureFromRepo_SaysNothingWhenTheAppGenuinelyNeedsNoDatabase()
    {
        // A readable repo with no database evidence is not news, and a line every deploy for every
        // app is how a log stops being read.
        var github = Monorepo("""{ "Logging": { "LogLevel": { "Default": "Information" } } }""");
        var (service, project, target) = Build(github, layout: YemenHubApi);

        var note = await service.EnsureFromRepoAsync(project, target, Branch, CancellationToken.None);

        Assert.Null(note);
    }

    [Fact]
    public async Task EnsureFromRepo_SaysItCouldNotLook_WhenThePlacementCouldNotBeRead()
    {
        // Plan item 3.48 (b): Coolify could not list one of the user's projects, so it could not
        // tell where the app lives. The ensure used to return null for that, which this service
        // read as "nothing provisioned" and the deploy said nothing while the database the app
        // needs was never created. It must reach the deploy log as could-not-look.
        var github = Monorepo("""{ "ConnectionStrings": { "Postgres": "Host=localhost;Database=yemenhub" } }""");
        var provisioning = new Mock<IProviderDatabaseProvisioning>();
        provisioning.Setup(p => p.EnsurePostgresAsync(
                It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new DeployAI.Core.Exceptions.DeployAIException(
                "coolify_placement_unreadable",
                "DeployAt could not read 1 of your Coolify projects, so it could not find where this app lives to add its database next to it."));
        var (service, project, target) = Build(github, layout: YemenHubApi, provisioning: provisioning.Object);

        var note = await service.EnsureFromRepoAsync(project, target, Branch, CancellationToken.None);

        Assert.NotNull(note);
        Assert.StartsWith("Could not look for or create the database: DeployAt could not read 1 of your Coolify projects", note);
        Assert.EndsWith("Nothing was created; the next deploy tries again.", note);
        provisioning.Verify(p => p.LinkDatabaseVariablesAsync(
            It.IsAny<ProviderCredentials>(), It.IsAny<string>(),
            It.IsAny<IReadOnlyList<DatabaseVariableLink>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Provision_SaysItCouldNotLook_ToAUserWhoAskedForTheDatabase()
    {
        // The manual add-database request used to be a silent no-op when Coolify could not read a
        // project; the user asked for a database, so the could-not-look answer must reach them as
        // an error rather than as a success with nothing created.
        var github = Monorepo("""{ "ConnectionStrings": { "Postgres": "Host=localhost;Database=yemenhub" } }""");
        var provisioning = new Mock<IProviderDatabaseProvisioning>();
        provisioning.Setup(p => p.EnsurePostgresAsync(
                It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new DeployAI.Core.Exceptions.DeployAIException(
                "coolify_placement_unreadable",
                "DeployAt could not read 1 of your Coolify projects, so it could not find where this app lives to add its database next to it."));
        var (service, project, target) = Build(github, layout: YemenHubApi, provisioning: provisioning.Object);

        var ex = await Assert.ThrowsAsync<DeployAI.Core.Exceptions.DeployAIException>(() =>
            service.ProvisionAsync(
                project,
                target,
                new DatabaseProvisioningRequest(IncludePostgres: true, IncludeRedis: false),
                CancellationToken.None));

        Assert.Equal("coolify_placement_unreadable", ex.ErrorCode);
        provisioning.Verify(p => p.LinkDatabaseVariablesAsync(
            It.IsAny<ProviderCredentials>(), It.IsAny<string>(),
            It.IsAny<IReadOnlyList<DatabaseVariableLink>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task EnsureFromRepo_LetsAnyOtherProviderFailureThrough()
    {
        // Only the could-not-look answer becomes a note; any other provider error stays an error
        // for the orchestrator's own handling.
        var github = Monorepo("""{ "ConnectionStrings": { "Postgres": "Host=localhost;Database=yemenhub" } }""");
        var provisioning = new Mock<IProviderDatabaseProvisioning>();
        provisioning.Setup(p => p.EnsurePostgresAsync(
                It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new DeployAI.Core.Exceptions.DeployAIException("coolify_api_error", "boom"));
        var (service, project, target) = Build(github, layout: YemenHubApi, provisioning: provisioning.Object);

        await Assert.ThrowsAsync<DeployAI.Core.Exceptions.DeployAIException>(() =>
            service.EnsureFromRepoAsync(project, target, Branch, CancellationToken.None));
    }

    [Fact]
    public void BuildVariableLinks_UsesRailwayReferenceSyntax()
    {
        var links = RailwayDatabaseProvisioningService.BuildVariableLinks("Postgres", "Redis");

        // Only the generic default connection strings — the app-specific Admin/Tenant/Test
        // links (idaara multi-tenant) no longer leak into every deployment.
        Assert.Equal(3, links.Count);
        Assert.Equal("ConnectionStrings__Default", links[0].Key);
        Assert.Contains("Postgres.POSTGRES_DB", links[0].ReferenceValue, StringComparison.Ordinal);
        Assert.Equal("ConnectionStrings__DefaultConnection", links[1].Key);
        Assert.Contains("Postgres.POSTGRES_DB", links[1].ReferenceValue, StringComparison.Ordinal);
        Assert.Equal("ConnectionStrings__Redis", links[2].Key);
        Assert.Equal("${{Redis.REDIS_URL}}", links[2].ReferenceValue);
        Assert.DoesNotContain(links, link => link.ReferenceValue.Contains("idaara_test", StringComparison.Ordinal));
    }

    [Fact]
    public void BuildVariableLinks_SkipsMissingServices()
    {
        var links = RailwayDatabaseProvisioningService.BuildVariableLinks("Postgres", null);

        Assert.Equal(2, links.Count);
        Assert.Equal("ConnectionStrings__Default", links[0].Key);
        Assert.Contains("Postgres.RAILWAY_PRIVATE_DOMAIN", links[0].ReferenceValue, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildCoolifyVariableLinks_IncludesPostgresAndRedisDatabaseIds()
    {
        var links = RailwayDatabaseProvisioningService.BuildCoolifyVariableLinks(
            new ProvisionedDatabaseService("db-pg", "my-api-postgres", "proj-1", "env-1"),
            new ProvisionedDatabaseService("db-redis", "my-api-redis", "proj-1", "env-1"));

        Assert.Equal(5, links.Count);
        Assert.Contains(links, link => link.Key == "DATABASE_URL" && link.ReferenceValue == "db-pg");
        Assert.Contains(links, link => link.Key == "ConnectionStrings__Redis" && link.ReferenceValue == "db-redis");
        Assert.Contains(links, link => link.Key == "REDIS_URL" && link.ReferenceValue == "db-redis");
    }

    [Fact]
    // yemenConnect reads ConnectionStrings:Postgres and ConnectionStrings:Redis (not the
    // conventional "Default"), so the provisioned databases must be wired to those exact keys or
    // the app never sees them.
    public void BuildCoolifyVariableLinks_WiresDetectedConnectionStringKeys()
    {
        var links = RailwayDatabaseProvisioningService.BuildCoolifyVariableLinks(
            new ProvisionedDatabaseService("db-pg", "yemenhub-postgres", "proj-1", "env-1"),
            new ProvisionedDatabaseService("db-redis", "yemenhub-redis", "proj-1", "env-1"),
            detectedConnectionStringKeys: ["Postgres", "Redis"]);

        // The app's own key gets the Postgres service; the Redis-named key gets Redis.
        Assert.Contains(links, link => link.Key == "ConnectionStrings__Postgres" && link.ReferenceValue == "db-pg");
        Assert.Contains(links, link => link.Key == "ConnectionStrings__Redis" && link.ReferenceValue == "db-redis");
        // Still keyless-safe: no duplicate ConnectionStrings__Redis.
        Assert.Single(links, link => link.Key == "ConnectionStrings__Redis");
    }

    [Fact]
    public async Task Provision_LeavesTheTrackedServerTargetHoldingTheConfigItWroteToTheRow()
    {
        // The service writes the server's config through raw SQL and sets the same JSON on the
        // tracked instance, then stops the job's own SaveChanges from writing it again. Setting a
        // modified entry to Unchanged also puts EF's original values back, so the instance the rest
        // of the deploy reads went back to the config loaded at job start - the database link the
        // row now records was invisible to everything after this call in the same job.
        await using var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        await using var db = new DeployAIDbContext(new DbContextOptionsBuilder<DeployAIDbContext>()
            .UseSqlite(connection)
            .Options);
        await db.Database.EnsureCreatedAsync();

        var userId = Guid.NewGuid();
        var credentialId = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        var serverTargetId = Guid.NewGuid();
        db.Users.Add(new User
        {
            Id = userId,
            GitHubId = 1,
            GitHubLogin = Owner,
            GitHubTokenEncrypted = [1],
            CreatedAt = DateTimeOffset.UtcNow
        });
        db.ProviderCredentials.Add(new ProviderCredential
        {
            Id = credentialId,
            UserId = userId,
            ProviderName = ProviderNameValues.Railway,
            TokenEncrypted = [1],
            CreatedAt = DateTimeOffset.UtcNow
        });
        db.Projects.Add(new Project
        {
            Id = projectId,
            UserId = userId,
            Name = Repo,
            GitHubRepoFullName = $"{Owner}/{Repo}",
            DefaultBranch = Branch,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            DeployTargets =
            [
                new DeployTarget
                {
                    Id = serverTargetId,
                    ProjectId = projectId,
                    ProviderName = ProviderNameValues.Railway,
                    CredentialId = credentialId,
                    ProviderProjectId = "api-service",
                    ConfigJson = """{"role":"server","rootDirectory":"api"}""",
                    CreatedAt = DateTimeOffset.UtcNow
                }
            ]
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        // Loaded the way the deploy job loads it: tracked, with its targets.
        var project = await db.Projects.Include(p => p.DeployTargets).SingleAsync(p => p.Id == projectId);
        var serverTarget = project.DeployTargets.Single(t => t.Id == serverTargetId);

        var provisioning = new Mock<IProviderDatabaseProvisioning>();
        provisioning
            .Setup(p => p.EnsurePostgresAsync(It.IsAny<ProviderCredentials>(), "api-service", It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProvisionedDatabaseService("pg-service", "Postgres", "railway-project", "production"));
        var provisioningFactory = new Mock<IProviderDatabaseProvisioningFactory>();
        provisioningFactory.Setup(f => f.GetProvisioning(It.IsAny<string>())).Returns(provisioning.Object);
        var tokens = new Mock<IProviderCredentialTokenService>();
        tokens.Setup(t => t.GetTokenAsync(It.IsAny<ProviderCredential>(), It.IsAny<CancellationToken>())).ReturnsAsync("token");
        var service = new RailwayDatabaseProvisioningService(
            db,
            provisioningFactory.Object,
            Mock.Of<IProviderManagementFactory>(),
            Mock.Of<IProviderServiceOperationsFactory>(),
            tokens.Object,
            Mock.Of<IBoundUnitLayoutSource>(),
            new RepositoryFileReader(Mock.Of<IGitHubService>()),
            Mock.Of<IEncryptionService>(),
            new DatabaseRequirementDetector(),
            NullLogger<RailwayDatabaseProvisioningService>.Instance);

        await service.ProvisionAsync(
            project,
            serverTarget,
            new DatabaseProvisioningRequest(IncludePostgres: true, IncludeRedis: false),
            CancellationToken.None);

        var row = await db.DeployTargets.AsNoTracking().SingleAsync(t => t.Id == serverTargetId);
        Assert.Contains("\"includePostgres\":true", row.ConfigJson, StringComparison.Ordinal);
        Assert.Equal(row.ConfigJson, serverTarget.ConfigJson);

        // And nothing is left for the job's next SaveChanges to write over the row.
        Assert.Equal(EntityState.Unchanged, db.Entry(serverTarget).State);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Provision_WithoutLinkVariables_StillEnsuresAndRecordsTheDatabase_ButWritesNoKeys(bool linkVariables)
    {
        // Plan item 3.9: a server whose settings come from references must not also get the fixed list of
        // connection keys, but its database still has to exist and be recorded for references to name it.
        await using var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        await using var db = new DeployAIDbContext(new DbContextOptionsBuilder<DeployAIDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();

        var userId = Guid.NewGuid();
        var credentialId = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        db.Users.Add(new User { Id = userId, GitHubId = 1, GitHubLogin = Owner, GitHubTokenEncrypted = [1], CreatedAt = DateTimeOffset.UtcNow });
        db.ProviderCredentials.Add(new ProviderCredential
        {
            Id = credentialId, UserId = userId, ProviderName = ProviderNameValues.Coolify, TokenEncrypted = [1], CreatedAt = DateTimeOffset.UtcNow
        });
        db.Projects.Add(new Project
        {
            Id = projectId, UserId = userId, Name = Repo, GitHubRepoFullName = $"{Owner}/{Repo}", DefaultBranch = Branch,
            CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
            DeployTargets =
            [
                new DeployTarget
                {
                    Id = Guid.NewGuid(), ProjectId = projectId, ProviderName = ProviderNameValues.Coolify, CredentialId = credentialId,
                    ProviderProjectId = "app-api", ConfigJson = """{"role":"server","rootDirectory":"api"}""", CreatedAt = DateTimeOffset.UtcNow
                }
            ]
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var project = await db.Projects.Include(p => p.DeployTargets).SingleAsync(p => p.Id == projectId);

        var provisioning = new Mock<IProviderDatabaseProvisioning>();
        provisioning
            .Setup(p => p.EnsurePostgresAsync(It.IsAny<ProviderCredentials>(), "app-api", It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProvisionedDatabaseService("db-pg", "app-postgres", "proj-1", "env-1"));
        var provisioningFactory = new Mock<IProviderDatabaseProvisioningFactory>();
        provisioningFactory.Setup(f => f.GetProvisioning(It.IsAny<string>())).Returns(provisioning.Object);
        var tokens = new Mock<IProviderCredentialTokenService>();
        tokens.Setup(t => t.GetTokenAsync(It.IsAny<ProviderCredential>(), It.IsAny<CancellationToken>())).ReturnsAsync("token");
        var service = new RailwayDatabaseProvisioningService(
            db, provisioningFactory.Object, Mock.Of<IProviderManagementFactory>(), Mock.Of<IProviderServiceOperationsFactory>(),
            tokens.Object, Mock.Of<IBoundUnitLayoutSource>(), new RepositoryFileReader(Mock.Of<IGitHubService>()),
            Mock.Of<IEncryptionService>(), new DatabaseRequirementDetector(), NullLogger<RailwayDatabaseProvisioningService>.Instance);

        await service.ProvisionAsync(
            project,
            project.DeployTargets.Single(),
            new DatabaseProvisioningRequest(IncludePostgres: true, IncludeRedis: false, ConnectionStringKeys: ["Default"]),
            CancellationToken.None,
            linkVariables);

        provisioning.Verify(p => p.LinkDatabaseVariablesAsync(
            It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<DatabaseVariableLink>>(), It.IsAny<CancellationToken>()),
            linkVariables ? Times.Once() : Times.Never());
        var targets = await db.DeployTargets.AsNoTracking().Where(t => t.ProjectId == projectId).ToListAsync();
        Assert.Contains(targets, t => t.ProviderProjectId == "db-pg|env-1");
    }

    private static async Task<DeployAI.Core.Deployments.DatabaseRequirementProfile> Detect(
        Mock<IGitHubService> github,
        string serviceDirectory,
        RepositoryLayout? layout = null)
    {
        var (service, project, target) = Build(github, serviceDirectory, layout: layout);
        return await service.DetectRequirementsAsync(project, target, Branch, CancellationToken.None);
    }

    /// <summary>
    /// yemenConnect's shape: the service directory holds project directories, and appsettings.json
    /// sits inside the one that is actually an application.
    /// </summary>
    private static Mock<IGitHubService> Monorepo(string? appsettings)
    {
        var github = new Mock<IGitHubService>();
        StubDir(github, "backend/src", Dir("backend/src/YemenHub.Api"));
        StubDir(github, "backend/src/YemenHub.Api",
            File("backend/src/YemenHub.Api/YemenHub.Api.csproj"),
            File("backend/src/YemenHub.Api/appsettings.json"));
        StubFile(github, "backend/src/YemenHub.Api/YemenHub.Api.csproj", WebCsproj);

        if (appsettings is not null)
        {
            StubFile(github, "backend/src/YemenHub.Api/appsettings.json", appsettings);
        }

        return github;
    }

    private static (RailwayDatabaseProvisioningService Service, Project Project, DeployTarget Target) Build(
        Mock<IGitHubService> github,
        string serviceDirectory = "backend/src",
        Func<DeployTarget, BoundUnitLayout?>? bind = null,
        RepositoryLayout? layout = null,
        IProviderDatabaseProvisioning? provisioning = null)
    {
        var db = new DeployAIDbContext(new DbContextOptionsBuilder<DeployAIDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);

        var userId = Guid.NewGuid();
        db.Users.Add(new User
        {
            Id = userId,
            GitHubId = 1,
            GitHubLogin = Owner,
            GitHubTokenEncrypted = [1],
            CreatedAt = DateTimeOffset.UtcNow
        });
        db.SaveChanges();

        var project = new Project
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            Name = Repo,
            GitHubRepoFullName = $"{Owner}/{Repo}",
            DefaultBranch = Branch,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };

        var target = new DeployTarget
        {
            Id = Guid.NewGuid(),
            ProjectId = project.Id,
            ProviderName = ProviderNameValues.Coolify,
            ProviderProjectId = "api-uuid",
            ConfigJson = $$"""{"role":"server","serviceDirectory":"{{serviceDirectory}}"}""",
            CreatedAt = DateTimeOffset.UtcNow
        };
        project.DeployTargets.Add(target);

        var encryption = new Mock<IEncryptionService>();
        encryption.Setup(e => e.Decrypt(It.IsAny<byte[]>())).Returns("gh-token");

        var provisioningFactory = new Mock<IProviderDatabaseProvisioningFactory>();
        provisioningFactory
            .Setup(f => f.GetProvisioning(It.IsAny<string>()))
            .Returns(provisioning ?? Mock.Of<IProviderDatabaseProvisioning>());

        var reader = new RepositoryFileReader(github.Object);

        // The source as the deploy sees it. Unless a test binds a unit, it is the layout the test names,
        // or one that read nothing at the directory the source would hand it. The layout resolver used
        // to produce these from the mocked listings; plan item 1.45 deleted it, so each test writes out
        // the layout it reads through.
        var source = new Mock<IBoundUnitLayoutSource>();
        source.Setup(s => s.ResolveAsync(It.IsAny<Project>(), It.IsAny<DeployTarget>(), Branch, "gh-token", It.IsAny<CancellationToken>()))
            .ReturnsAsync((Project _, DeployTarget t, string _, string _, CancellationToken _) =>
                bind?.Invoke(t) ?? new BoundUnitLayout(
                    layout ?? Blind(FallbackDirectory(t)),
                    BoundLayoutSource.Detection, null, "no unit in this test"));

        var service = new RailwayDatabaseProvisioningService(
            db,
            provisioningFactory.Object,
            Mock.Of<IProviderManagementFactory>(),
            Mock.Of<IProviderServiceOperationsFactory>(),
            Mock.Of<IProviderCredentialTokenService>(),
            source.Object,
            reader,
            encryption.Object,
            new DatabaseRequirementDetector(),
            NullLogger<RailwayDatabaseProvisioningService>.Instance);

        return (service, project, target);
    }

    /// <summary>
    /// Mirqab's actual shape: one target, role "website" (it faces the browser), rootDirectory the
    /// client folder, and the server's own location in composeServerDirectory — the field that
    /// exists so this target never has to be mistaken for a plain website.
    /// </summary>
    private static (RailwayDatabaseProvisioningService Service, Project Project, DeployTarget Target) BuildCompose(
        Mock<IGitHubService> github,
        string websiteRoot,
        string composeServerDirectory,
        Func<DeployTarget, BoundUnitLayout?>? bind = null,
        RepositoryLayout? layout = null)
    {
        var (service, project, target) = Build(github, serviceDirectory: websiteRoot, bind: bind, layout: layout);
        target.ConfigJson = $$"""
            {"role":"website","rootDirectory":"{{websiteRoot}}",
             "composeFileLocation":"docker-compose.coolify.yml",
             "composeServerDirectory":"{{composeServerDirectory}}"}
            """;
        return (service, project, target);
    }

    /// <summary>The directory <see cref="BoundUnitLayoutSource"/> names when it binds no unit.</summary>
    private static string? FallbackDirectory(DeployTarget target)
    {
        var config = DeployAI.Core.Deployments.DeployTargetConfig.Parse(target.ConfigJson);
        return config.IsComposeTarget ? config.ComposeServerDirectory : config.ServiceDirectory ?? config.RootDirectory;
    }

    /// <summary>A layout that read nothing at <paramref name="directory"/>: the repository could not be listed.</summary>
    private static RepositoryLayout Blind(string? directory)
    {
        var dir = directory?.Trim().Trim('/') ?? string.Empty;
        return new RepositoryLayout(dir, dir, null, dir.Length == 0 ? [""] : [dir, ""], []);
    }

    /// <summary>
    /// A layout read through an app's own folder: <paramref name="projectDirectory"/>, then the
    /// <paramref name="buildRoot"/>, then the repository root, with <paramref name="entry"/> as its manifest.
    /// </summary>
    private static RepositoryLayout Read(string buildRoot, string projectDirectory, string entry) => new(
        buildRoot, projectDirectory, entry,
        new[] { projectDirectory, buildRoot, "" }.Distinct().ToList(),
        new[] { buildRoot, projectDirectory }.Distinct().ToList());

    /// <summary>yemenConnect's API, one level below the configured <c>backend/src</c>.</summary>
    private static readonly RepositoryLayout YemenHubApi =
        Read("backend/src", "backend/src/YemenHub.Api", "backend/src/YemenHub.Api/YemenHub.Api.csproj");

    /// <summary>A layout detection would produce for a server unit at <paramref name="appRoot"/>.</summary>
    private static BoundUnitLayout BoundUnit(string appRoot, string manifest) => new(
        new RepositoryLayout(appRoot, appRoot, manifest, [appRoot, ""], [appRoot]),
        BoundLayoutSource.Detection,
        DetectionUnitBindingTests.Deployable(appRoot, UnitRole.Server) with { ManifestPath = manifest },
        null);

    private static GitHubContentItem Dir(string path) => new(Path.GetFileName(path), path, "dir");

    private static GitHubContentItem File(string path) => new(Path.GetFileName(path), path, "file");

    private static void StubDir(Mock<IGitHubService> github, string path, params GitHubContentItem[] items) =>
        github.Setup(g => g.ListAllContentsAsync(
                It.IsAny<string>(), Owner, Repo, path, Branch, It.IsAny<CancellationToken>()))
            .ReturnsAsync(items);

    private static void StubFile(Mock<IGitHubService> github, string path, string content) =>
        github.Setup(g => g.GetFileContentAsync(
                It.IsAny<string>(), Owner, Repo, path, Branch, It.IsAny<CancellationToken>()))
            .ReturnsAsync(content);
}
