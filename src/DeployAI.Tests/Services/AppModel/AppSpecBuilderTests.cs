using DeployAI.Api.Services.AppModel;
using DeployAI.Core.AppSpec;
using DeployAI.Core.Deployments;
using DeployAI.Core.Deployments.Graph;
using Xunit;

namespace DeployAI.Tests.Services.AppModel;

/// <summary>
/// The bindings an AppSpec starts with come from what the app reads, not from a list of names DeployAI
/// hopes it reads. The guessed list this replaces wrote <c>Cors__Origins__0</c>,
/// <c>Cors__AllowedOrigins__0</c>, <c>App__BaseUrl</c> and <c>App__FrontendUrl</c> onto every .NET
/// server whatever it bound, and it was still the wrong guess for an API whose policy read a fifth name:
/// that site's login failed on CORS while the API logged nothing.
/// </summary>
public class AppSpecBuilderTests
{
    private const string PublicOrigins = "${{web.PUBLIC_ORIGINS}}";
    private const string WebUrl = "${{web.PUBLIC_URL}}";
    private const string ApiUrl = "${{api.PUBLIC_URL}}";

    private static DetectedEnvVar Var(string name, string source) =>
        new(name, IsSecret: false, Sources: [source]);

    private static AppServiceScan Read(string[] files, params DetectedEnvVar[] variables) =>
        new(variables, IsInconclusive: false, files);

    private static readonly AppServiceScan Unread = new([], IsInconclusive: true, []);

    private static AppServiceInput Website(string framework, AppServiceScan? scan = null, ServiceKind kind = ServiceKind.Static) =>
        new("web", kind, AppServiceRole.Website, framework, "client", scan ?? Read(["dotenv"]));

    private static AppServiceInput Server(
        string framework,
        AppServiceScan? scan,
        string name = "api",
        DatabaseRequirementProfile? database = null,
        string unitPath = "server") =>
        new(name, ServiceKind.Web, AppServiceRole.Server, framework, unitPath, scan, database);

    private static AppSpecBuildResult Build(
        IReadOnlyList<AppServiceInput> services,
        IReadOnlyList<DatastoreSpec>? datastores = null,
        IReadOnlyCollection<string>? userSet = null)
    {
        var result = AppSpecBuilder.Build(new AppSpecInputs(
            "production",
            EnvironmentKind.Production,
            services,
            datastores ?? [],
            userSet));

        Assert.Empty(AppSpecValidator.Validate(result.Spec));
        return result;
    }

    private static IReadOnlyList<EnvBinding> Env(AppSpecBuildResult result, string service) =>
        result.Spec.Services.Single(s => s.Name == service).Env;

    private static EnvBinding Binding(AppSpecBuildResult result, string service, string key) =>
        Env(result, service).Single(b => b.Key == key);

    private static string[] Keys(AppSpecBuildResult result, string service) =>
        Env(result, service).Select(b => b.Key).OrderBy(k => k, StringComparer.Ordinal).ToArray();

    private static readonly DatastoreSpec Postgres = new("postgres", DatastoreEngine.Postgres);
    private static readonly DatastoreSpec Redis = new("redis", DatastoreEngine.Redis);
    private static readonly DatastoreSpec MySql = new("mysql", DatastoreEngine.MySql);
    private static readonly DatastoreSpec MariaDb = new("mariadb", DatastoreEngine.MariaDb);
    private static readonly DatastoreSpec Mongo = new("mongodb", DatastoreEngine.MongoDb);

    /// <summary>
    /// The Next.js test app (2026-12-15) runs its own API routes against Postgres and Redis with no server
    /// beside it; databases were bound only to servers, so its DATABASE_URL would never have been set.
    /// </summary>
    [Fact]
    public void Build_AServerRenderedSiteWithNoServer_GetsTheDatabasesItReads()
    {
        var site = Website("next", Read(["source"], Var("DATABASE_URL", "source"), Var("REDIS_URL", "source")), ServiceKind.Web);

        var result = Build([site], [Postgres, Redis]);

        var env = Env(result, "web").ToDictionary(b => b.Key, b => b.Value);
        Assert.Equal("${{postgres.DATABASE_URL}}", env["DATABASE_URL"]);
        Assert.Equal("${{redis.REDIS_URL}}", env["REDIS_URL"]);
    }

    [Fact]
    public void Build_AServerRenderedSiteBesideAServer_LeavesTheDatabasesToTheServer()
    {
        var site = Website("next", Read(["source"], Var("DATABASE_URL", "source")), ServiceKind.Web);

        var result = Build([site, Server("node", Read(["dotenv"], Var("DATABASE_URL", "dotenv")))], [Postgres]);

        Assert.DoesNotContain(Env(result, "web"), b => b.Key == "DATABASE_URL");
        Assert.Contains(Env(result, "api"), b => b.Key == "DATABASE_URL");
    }

    [Fact]
    public void Build_DotnetBindingCorsOrigins_GetsOnlyThatKey_NotTheGuessedList()
    {
        var result = Build(
        [
            Website("angular"),
            Server("dotnet", Read(["appsettings"], Var("Cors__Origins__0", "appsettings")))
        ]);

        var binding = Binding(result, "api", "Cors__Origins__0");
        Assert.Equal(ValueSource.Reference, binding.Source);
        Assert.Equal(PublicOrigins, binding.Value);
        Assert.False(binding.BuildTime);
        Assert.Equal(["Cors__Origins__0"], Keys(result, "api"));
        Assert.Contains(result.Notes, n => n.Service == "api" && n.Key == "Cors__Origins__0"
            && n.Why.Contains("appsettings.json", StringComparison.Ordinal));
    }

    [Fact]
    public void Build_ExpressReadingCorsOrigin_GetsOnlyCorsOrigin()
    {
        var result = Build(
        [
            Website("vite", Read(["dotenv"], Var("VITE_API_URL", "dotenv"))),
            Server("express", Read(["dotenv"], Var("CORS_ORIGIN", "dotenv"), Var("JWT_SECRET", "dotenv")))
        ]);

        Assert.Equal(["CORS_ORIGIN"], Keys(result, "api"));
        Assert.Equal(WebUrl, Binding(result, "api", "CORS_ORIGIN").Value);
        Assert.Equal(["VITE_API_URL"], Keys(result, "web"));
        Assert.Equal(ApiUrl, Binding(result, "web", "VITE_API_URL").Value);
    }

    [Fact]
    public void Build_ServerReadingItsOwnApiUrl_PointsAtItself()
    {
        var result = Build(
        [
            Website("vite"),
            Server("express", Read(["dotenv"], Var("PUBLIC_API_URL", "dotenv")))
        ]);

        Assert.Equal(ApiUrl, Binding(result, "api", "PUBLIC_API_URL").Value);
    }

    [Fact]
    public void Build_IndexedOriginsDetectedTwice_BindsOnlyIndexZero()
    {
        var result = Build(
        [
            Website("angular"),
            Server("dotnet", Read(["appsettings"],
                Var("Cors__Origins__0", "appsettings"),
                Var("Cors__Origins__1", "appsettings")))
        ]);

        Assert.Equal(["Cors__Origins__0"], Keys(result, "api"));
    }

    [Fact]
    public void Build_ConclusiveScanWithNoCorsKey_BindsNothingAndSaysWhatItRead()
    {
        var result = Build(
        [
            Website("angular"),
            Server("dotnet", Read(["appsettings", "dockerfile"], Var("Jwt__Key", "appsettings")))
        ]);

        Assert.Empty(Env(result, "api"));
        var note = Assert.Single(result.Notes, n => n.Service == "api" && n.Why.Contains("no CORS", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("appsettings.json", note.Why, StringComparison.Ordinal);
        Assert.Contains("Dockerfile", note.Why, StringComparison.Ordinal);
    }

    [Fact]
    public void Build_InconclusiveServerScan_UsesTheLegacyKeysAndSaysSo()
    {
        var result = Build(
            [Website("angular"), Server("dotnet", Unread)],
            [Postgres, Redis]);

        var env = Env(result, "api").ToDictionary(b => b.Key, b => b.Value);
        // The keys CrossProviderUrlWiring.BuildServerRuntimeEnvAssignments writes for Angular + .NET.
        Assert.Equal(PublicOrigins, env["AllowedOrigins__0"]);
        Assert.Equal(WebUrl, env["App__BaseUrl"]);
        Assert.Equal(WebUrl, env["App__FrontendUrl"]);

        // RailwayDatabaseProvisioningService.BuildCoolifyVariableLinks' key set, plus POSTGRES_URL.
        Assert.Equal("${{postgres.DATABASE_URL}}", env["DATABASE_URL"]);
        Assert.Equal("${{postgres.DATABASE_URL}}", env["POSTGRES_URL"]);
        Assert.Equal("${{postgres.CONNECTION_STRING}}", env["ConnectionStrings__Default"]);
        Assert.Equal("${{postgres.CONNECTION_STRING}}", env["ConnectionStrings__DefaultConnection"]);
        Assert.Equal("${{redis.CONNECTION_STRING}}", env["ConnectionStrings__Redis"]);
        Assert.Equal("${{redis.REDIS_URL}}", env["REDIS_URL"]);

        Assert.All(Env(result, "api").Where(b => b.Value.Contains("postgres.", StringComparison.Ordinal)
            || b.Value.Contains("redis.", StringComparison.Ordinal)), b => Assert.True(b.Secret));
        Assert.Contains(result.Notes, n => n.Service == "api" && n.Key == "AllowedOrigins__0"
            && n.Why.Contains("could not read the server's configuration", StringComparison.Ordinal));
        Assert.Contains(result.Notes, n => n.Service == "api" && n.Key == "DATABASE_URL"
            && n.Why.Contains("could not read the server's configuration", StringComparison.Ordinal));
    }

    [Fact]
    public void Build_DotnetReadingConnectionStringsPostgres_BindsThatKeyToTheConnectionString()
    {
        var result = Build(
            [Server("dotnet", Read(["appsettings"]), database: new DatabaseRequirementProfile(true, false, ["Postgres"]))],
            [Postgres]);

        var binding = Binding(result, "api", "ConnectionStrings__Postgres");
        Assert.Equal("${{postgres.CONNECTION_STRING}}", binding.Value);
        Assert.True(binding.Secret);
        Assert.Equal(["ConnectionStrings__Postgres"], Keys(result, "api"));
    }

    [Fact]
    public void Build_PrismaReadingDatabaseUrl_GetsOnlyDatabaseUrl()
    {
        var result = Build(
            [Server("node", Read(["dotenv"], Var("DATABASE_URL", "dotenv")))],
            [Postgres, Redis]);

        Assert.Equal(["DATABASE_URL"], Keys(result, "api"));
        var binding = Binding(result, "api", "DATABASE_URL");
        Assert.Equal("${{postgres.DATABASE_URL}}", binding.Value);
        Assert.True(binding.Secret);
    }

    [Fact]
    public void Build_ConclusiveScanWithNoDatabaseKey_SetsDatabaseUrlAndSaysWhy()
    {
        var result = Build([Server("node", Read(["dotenv"], Var("JWT_SECRET", "dotenv")))], [Postgres]);

        Assert.Equal(["DATABASE_URL"], Keys(result, "api"));
        Assert.Contains(result.Notes, n => n.Key == "DATABASE_URL"
            && n.Why.Contains("no database setting found", StringComparison.OrdinalIgnoreCase));
    }

    // Owner decision D-E: the common-name fallback handed DATABASE_URL, pointing at whatever Postgres the
    // project had, to an app whose scan showed it reads only Redis. Nothing reads that key; it only adds a
    // secret the app never asked for and a binding the deploy log presents as a reason.
    [Fact]
    public void Build_RedisOnlyScan_BindsOnlyTheRedisKey_AndNoDatabaseUrl()
    {
        var result = Build([Server("node", Read(["dotenv"], Var("REDIS_URL", "dotenv"), Var("JWT_SECRET", "dotenv")))], [Postgres, Redis]);

        Assert.Equal(["REDIS_URL"], Keys(result, "api"));
        Assert.Equal("${{redis.REDIS_URL}}", Binding(result, "api", "REDIS_URL").Value);
        Assert.DoesNotContain(result.Notes, n => n.Key == "DATABASE_URL");
        Assert.Contains(result.Notes, n => n.Service == "api" && n.Key is null
            && n.Why.Contains("reads only Redis", StringComparison.Ordinal)
            && n.Why.Contains("DATABASE_URL", StringComparison.Ordinal));
    }

    [Fact]
    public void Build_DotnetReadingOnlyARedisConnectionString_GetsNoDatabaseUrl()
    {
        var result = Build(
            [Server("dotnet", Read(["appsettings"]), database: new DatabaseRequirementProfile(false, true, ["Redis"]))],
            [Postgres, Redis]);

        Assert.Equal(["ConnectionStrings__Redis"], Keys(result, "api"));
        Assert.Equal("${{redis.CONNECTION_STRING}}", Binding(result, "api", "ConnectionStrings__Redis").Value);
    }

    [Fact]
    public void Build_RedisKeysButTheProfileNeedsPostgres_KeepsTheCommonName()
    {
        // The scan's keys name only Redis, but detection found a Postgres requirement (a Prisma schema,
        // a compose service): the app is not Redis-only, so the fallback stays where it was.
        var result = Build(
            [Server("node", Read(["dotenv"], Var("REDIS_URL", "dotenv")), database: new DatabaseRequirementProfile(true, true, []))],
            [Postgres, Redis]);

        Assert.Equal(["DATABASE_URL", "REDIS_URL"], Keys(result, "api"));
    }

    [Fact]
    public void Build_ScanWithSqlAndRedisKeys_BindsBothExactlyAsBefore()
    {
        var result = Build(
            [Server("node", Read(["dotenv"], Var("DATABASE_URL", "dotenv"), Var("REDIS_URL", "dotenv")))],
            [Postgres, Redis]);

        Assert.Equal(["DATABASE_URL", "REDIS_URL"], Keys(result, "api"));
        Assert.Equal("${{postgres.DATABASE_URL}}", Binding(result, "api", "DATABASE_URL").Value);
        Assert.Equal("${{redis.REDIS_URL}}", Binding(result, "api", "REDIS_URL").Value);
        Assert.DoesNotContain(result.Notes, n => n.Why.Contains("reads only Redis", StringComparison.Ordinal));
    }

    [Fact]
    public void Build_InconclusiveScan_KeepsTheLegacyDatabaseKeys_AndSaysItCouldNotLook()
    {
        var result = Build([Server("node", Unread)], [Postgres, Redis]);

        Assert.Equal(
            ["ConnectionStrings__Default", "ConnectionStrings__DefaultConnection", "ConnectionStrings__Redis", "DATABASE_URL", "POSTGRES_URL", "REDIS_URL"],
            Keys(result, "api"));
        Assert.Contains(result.Notes, n => n.Service == "api" && n.Key == "DATABASE_URL"
            && n.Why.Contains("could not look", StringComparison.OrdinalIgnoreCase)
            && n.Why.Contains("only Redis", StringComparison.Ordinal));
    }

    [Fact]
    public void Build_DatabaseKeyWithNoSuchDatastore_BindsNothing()
    {
        var result = Build([Server("node", Read(["dotenv"], Var("DATABASE_URL", "dotenv"), Var("REDIS_URL", "dotenv")))], [Redis]);

        Assert.Equal(["REDIS_URL"], Keys(result, "api"));
    }

    // Plan item 3.38: until then only the first Postgres and the first Redis were ever bound, so a
    // provisioned MySQL or MongoDB existed and never reached the app that read it.
    [Fact]
    public void Build_MongoUriWithOneMongo_BindsItsDatabaseUrl()
    {
        var result = Build([Server("node", Read(["dotenv"], Var("MONGODB_URI", "dotenv")))], [Mongo]);

        Assert.Equal(["MONGODB_URI"], Keys(result, "api"));
        var binding = Binding(result, "api", "MONGODB_URI");
        Assert.Equal("${{mongodb.DATABASE_URL}}", binding.Value);
        Assert.True(binding.Secret);
    }

    [Fact]
    public void Build_DatabaseUrlWithOnlyMySql_BindsTheMySql()
    {
        var result = Build([Server("node", Read(["dotenv"], Var("DATABASE_URL", "dotenv")))], [MySql]);

        Assert.Equal("${{mysql.DATABASE_URL}}", Binding(result, "api", "DATABASE_URL").Value);
    }

    [Fact]
    public void Build_DotnetConnectionStringWithOnlyMariaDb_BindsTheConnectionString()
    {
        var result = Build([Server("dotnet", Read(["appsettings"], Var("ConnectionStrings__Default", "appsettings")))], [MariaDb]);

        Assert.Equal("${{mariadb.CONNECTION_STRING}}", Binding(result, "api", "ConnectionStrings__Default").Value);
    }

    [Fact]
    public void Build_DotnetConnectionStringWithOnlyMongo_BindsTheUrl_BecauseTheMongoDriverTakesAUri()
    {
        var result = Build([Server("dotnet", Read(["appsettings"], Var("ConnectionStrings__Mongo", "appsettings")))], [Mongo]);

        Assert.Equal("${{mongodb.DATABASE_URL}}", Binding(result, "api", "ConnectionStrings__Mongo").Value);
    }

    [Fact]
    public void Build_PostgresAndMySql_DatabaseUrlGoesToPostgres_MySqlUrlToMySql()
    {
        var result = Build(
            [Server("node", Read(["dotenv"], Var("DATABASE_URL", "dotenv"), Var("MYSQL_URL", "dotenv")))],
            [MySql, Postgres]);

        Assert.Equal("${{postgres.DATABASE_URL}}", Binding(result, "api", "DATABASE_URL").Value);
        Assert.Equal("${{mysql.DATABASE_URL}}", Binding(result, "api", "MYSQL_URL").Value);
    }

    [Fact]
    public void Build_TwoMySqlDatabases_BindNeither_AndSayWhy()
    {
        var result = Build(
            [Server("node", Read(["dotenv"], Var("MYSQL_URL", "dotenv")))],
            [MySql, new DatastoreSpec("mysql-2", DatastoreEngine.MySql)]);

        Assert.Empty(Keys(result, "api"));
        Assert.Contains(result.Notes, n => n.Key == "MYSQL_URL"
            && n.Why == "The app reads MYSQL_URL, and this app has 2 MySQL databases; DeployAt did not guess which one it means.");
    }

    [Fact]
    public void Build_DatabaseUrlWithMySqlAndMongo_AndNoPostgres_BindsNothing()
    {
        var result = Build([Server("node", Read(["dotenv"], Var("DATABASE_URL", "dotenv")))], [MySql, Mongo]);

        Assert.Empty(Keys(result, "api"));
        Assert.Contains(result.Notes, n => n.Key == "DATABASE_URL");
    }

    [Fact]
    public void Build_PostgresUrlWithOnlyMySql_BindsNothing()
    {
        var result = Build([Server("node", Read(["dotenv"], Var("POSTGRES_URL", "dotenv")))], [MySql]);

        Assert.Empty(Keys(result, "api"));
    }

    [Fact]
    public void Build_UnreadScanWithOnlyMySql_GuessesNoNamesForIt()
    {
        var result = Build([Server("node", Unread)], [MySql]);

        Assert.Empty(Keys(result, "api"));
    }

    [Fact]
    public void Build_NoDatabaseKeyRead_WithOnlyMySqlOrMongo_SetsNoDatabaseUrlFallback()
    {
        var result = Build([Server("node", Read(["dotenv"], Var("JWT_SECRET", "dotenv")))], [MySql, Mongo]);

        Assert.Empty(Keys(result, "api"));
    }

    [Fact]
    public void Build_KeyTheUserSet_IsLeftAlone()
    {
        var result = Build(
            [Website("vite"), Server("express", Read(["dotenv"], Var("CORS_ORIGIN", "dotenv"), Var("DATABASE_URL", "dotenv")))],
            [Postgres],
            userSet: ["CORS_ORIGIN", "database_url"]);

        Assert.Empty(Env(result, "api"));
        Assert.Contains(result.Notes, n => n.Key == "CORS_ORIGIN" && n.Why.Contains("you set CORS_ORIGIN yourself", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(result.Notes, n => n.Key == "DATABASE_URL" && n.Why.Contains("yourself", StringComparison.Ordinal));
    }

    [Fact]
    public void Build_TwoServers_NoCrossServiceBindingsAndANoteNamingThem()
    {
        var result = Build(
        [
            Website("vite"),
            Server("express", Read(["dotenv"], Var("CORS_ORIGIN", "dotenv"), Var("DATABASE_URL", "dotenv"))),
            Server("express", Read(["dotenv"], Var("FRONTEND_URL", "dotenv")), name: "admin-api", unitPath: "admin")
        ],
            [Postgres]);

        Assert.Empty(Env(result, "web"));
        Assert.DoesNotContain(Env(result, "api"), b => b.Key == "CORS_ORIGIN");
        Assert.DoesNotContain(Env(result, "admin-api"), b => b.Key == "FRONTEND_URL");
        // Databases are not cross-service wiring: they still bind.
        Assert.Contains(Env(result, "api"), b => b.Key == "DATABASE_URL");
        Assert.Contains(result.Notes, n => n.Why.Contains("api", StringComparison.Ordinal)
            && n.Why.Contains("admin-api", StringComparison.Ordinal));
    }

    [Fact]
    public void Build_NextWebsite_ApiUrlIsBuildTime()
    {
        var result = Build(
        [
            Website("next", Read(["dotenv"], Var("NEXT_PUBLIC_API_URL", "dotenv")), ServiceKind.Web),
            Server("express", Read(["dotenv"]))
        ]);

        var binding = Binding(result, "web", "NEXT_PUBLIC_API_URL");
        Assert.Equal(ApiUrl, binding.Value);
        Assert.True(binding.BuildTime);
        Assert.Equal(["NEXT_PUBLIC_API_URL"], Keys(result, "web"));
    }

    [Fact]
    public void Build_NextWebsiteReadingNothing_UsesTheFrameworkConvention()
    {
        var result = Build(
        [
            Website("next", Read(["dotenv"]), ServiceKind.Web),
            Server("express", Read(["dotenv"]))
        ]);

        Assert.Equal(["API_URL", "NEXT_PUBLIC_API_URL"], Keys(result, "web"));
        Assert.All(Env(result, "web"), b => Assert.True(b.BuildTime));
        Assert.Contains(result.Notes, n => n.Service == "web" && n.Key == "NEXT_PUBLIC_API_URL"
            && n.Why.Contains("convention", StringComparison.Ordinal));
    }

    [Fact]
    public void Build_SingleOriginComposeWebsite_GetsNoApiUrl()
    {
        var result = Build(
        [
            new AppServiceInput("web", ServiceKind.Web, AppServiceRole.Website, "next", "client", Read(["dotenv"]), SingleOriginCompose: true),
            Server("express", Read(["dotenv"]))
        ]);

        Assert.Empty(Env(result, "web"));
    }

    [Fact]
    public void Build_WorkerSharingTheServersUnit_InheritsDatabaseBindingsButNoCors()
    {
        var result = Build(
        [
            Website("vite"),
            Server("express", Read(["dotenv"], Var("CORS_ORIGIN", "dotenv"), Var("DATABASE_URL", "dotenv"))),
            new AppServiceInput("jobs", ServiceKind.Worker, AppServiceRole.Declared, "express", "server")
        ],
            [Postgres]);

        Assert.Equal(["DATABASE_URL"], Keys(result, "jobs"));
        Assert.True(Binding(result, "jobs", "DATABASE_URL").Secret);
        Assert.Contains(Env(result, "api"), b => b.Key == "CORS_ORIGIN");
    }

    [Fact]
    public void Build_WorkerSharingTheServersUnit_KeepsItsOwnConnectionStringKeysToo()
    {
        var result = Build(
        [
            Website("vite"),
            Server("dotnet", Read(["appsettings"]), database: new DatabaseRequirementProfile(true, false, ["Postgres"])),
            new AppServiceInput("jobs", ServiceKind.Worker, AppServiceRole.Declared, "dotnet", "server",
                Database: new DatabaseRequirementProfile(true, false, ["Jobs"]))
        ],
            [Postgres]);

        var keys = Keys(result, "jobs");
        Assert.Contains("ConnectionStrings__Jobs", keys);
        Assert.Contains("ConnectionStrings__Postgres", keys);
    }

    [Fact]
    public void Build_CronWithItsOwnScan_GetsDatabaseOnly()
    {
        var result = Build(
        [
            Website("vite"),
            Server("express", Read(["dotenv"])),
            new AppServiceInput("nightly", ServiceKind.Cron, AppServiceRole.Declared, "node", "cron",
                Read(["dotenv"], Var("DATABASE_URL", "dotenv"), Var("FRONTEND_URL", "dotenv")), CronSchedule: "0 3 * * *")
        ],
            [Postgres]);

        Assert.Equal(["DATABASE_URL"], Keys(result, "nightly"));
    }

    [Fact]
    public void Build_StaticWebsiteOfAFrameworkThatDoesNotInline_StillBuildTimeOnly()
    {
        var result = Build([Website("static", Read(["dotenv"], Var("API_URL", "dotenv"))), Server("express", Read(["dotenv"]))]);

        var binding = Binding(result, "web", "API_URL");
        Assert.Equal(ApiUrl, binding.Value);
        Assert.True(binding.BuildTime);
    }

    // Plan item 3.47: a Coolify compose app gets its settings from references too. On Coolify's compose
    // build pack a variable set on the resource reaches a container only through the compose file, so the
    // guessed key list the legacy wiring wrote (VITE_API_URL, REACT_APP_API_URL, NEXT_PUBLIC_API_URL, ...)
    // did nothing for every key the file never mentioned, and said nothing about it.

    private const string ComposeOrigins = "${{app.PUBLIC_ORIGINS}}";
    private const string ComposeUrl = "${{app.PUBLIC_URL}}";
    private const string SharedAddressNote = "The website and its API share one address, so the website needs no API address.";

    private static DetectedEnvVar Var(string name, params string[] sources) =>
        new(name, IsSecret: false, Sources: sources);

    private static AppServiceInput Compose(string framework, AppServiceScan? scan) =>
        new("app", ServiceKind.Web, AppServiceRole.Compose, framework, null, scan, SingleOriginCompose: true);

    [Fact]
    public void Build_ComposePassingViteApiUrl_BindsItToTheProxyPath_AtBuildTime()
    {
        var result = Build([Compose("vite", Read(["compose", "dotenv"], Var("VITE_API_URL", "compose", "dotenv")))]);

        Assert.Equal(["VITE_API_URL"], Keys(result, "app"));
        var binding = Binding(result, "app", "VITE_API_URL");
        Assert.Equal("/api", binding.Value);
        Assert.Equal(ValueSource.Literal, binding.Source);
        Assert.True(binding.BuildTime);
    }

    [Fact]
    public void Build_AngularCompose_WritesNoApiAddress_AndSaysTheWebsiteAndApiShareOneAddress()
    {
        var result = Build([Compose("angular", Read(["compose", "dotenv"], Var("API_BASE_URL", "compose")))]);

        Assert.Empty(Env(result, "app"));
        Assert.Contains(result.Notes, n => n.Service == "app" && n.Why == SharedAddressNote);
    }

    [Fact]
    public void Build_ComposeWhoseCodeReadsAKeyTheComposeFileDoesNotPass_WritesNothing_AndSaysItWouldHaveNoEffect()
    {
        var result = Build([Compose("vite", Read(["compose", "dotenv"], Var("VITE_API_URL", "dotenv")))]);

        Assert.Empty(Env(result, "app"));
        Assert.Contains(result.Notes, n => n.Service == "app" && n.Key == "VITE_API_URL"
            && n.Why == "VITE_API_URL is read by the code but docker-compose.yml does not pass it to any service, so setting it would have no effect.");
        Assert.Contains(result.Notes, n => n.Service == "app" && n.Why == SharedAddressNote);
    }

    [Fact]
    public void Build_ComposePassingCorsAndFrontendUrlKeys_PointsThemAtItsOwnAddress_AndGuessesNothingElse()
    {
        var result = Build(
        [
            Compose("vite", Read(
                ["compose", "appsettings"],
                Var("CORS_ORIGINS", "compose"),
                Var("FRONTEND_URL", "compose"),
                Var("Cors__Origins__0", "compose"),
                Var("App__BaseUrl", "appsettings")))
        ]);

        // Exactly the keys the compose file passes: none of CrossProviderUrlWiring's guessed names.
        Assert.Equal(["CORS_ORIGINS", "Cors__Origins__0", "FRONTEND_URL"], Keys(result, "app"));
        Assert.Equal(ComposeOrigins, Binding(result, "app", "CORS_ORIGINS").Value);
        Assert.Equal(ComposeOrigins, Binding(result, "app", "Cors__Origins__0").Value);
        Assert.Equal(ComposeUrl, Binding(result, "app", "FRONTEND_URL").Value);
        Assert.All(Env(result, "app"), b => Assert.False(b.BuildTime));
        Assert.Contains(result.Notes, n => n.Key == "App__BaseUrl" && n.Why.Contains("does not pass it", StringComparison.Ordinal));
    }

    [Fact]
    public void Build_ComposePassingDatabaseUrl_BindsIt_AndSetsNoCommonNameTheFileDoesNotPass()
    {
        var passes = Build([Compose("vite", Read(["compose"], Var("DATABASE_URL", "compose")))], [Postgres]);
        Assert.Equal(["DATABASE_URL"], Keys(passes, "app"));
        Assert.Equal("${{postgres.DATABASE_URL}}", Binding(passes, "app", "DATABASE_URL").Value);

        // Off compose, DATABASE_URL is set when nothing names a database; here it would reach no container.
        var silent = Build([Compose("vite", Read(["compose"], Var("SOME_FLAG", "compose")))], [Postgres]);
        Assert.Empty(Env(silent, "app"));
    }

    [Fact]
    public void Build_ComposeWhoseFileWasNotRead_WritesNothing_AndSaysItCouldNotLook()
    {
        var result = Build([Compose("vite", Read(["dotenv"], Var("VITE_API_URL", "dotenv")))], [Postgres]);

        Assert.Empty(Env(result, "app"));
        Assert.Contains(result.Notes, n => n.Service == "app" && n.Why.Contains("could not read docker-compose.yml", StringComparison.Ordinal));
    }
}
