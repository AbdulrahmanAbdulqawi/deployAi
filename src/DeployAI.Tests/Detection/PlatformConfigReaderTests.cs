using DeployAI.Core.Detection;
using DeployAI.Infrastructure.Detection.Explicit;

namespace DeployAI.Tests.Detection;

/// <summary>
/// <c>render.yaml</c>, <c>railway.json</c>/<c>railway.toml</c> and <c>deployat.json</c>, read as
/// explicit-config evidence and normalised to one <see cref="ExplicitServiceDeclaration"/> shape (plan
/// item 1.20). Read, never written (doc 14 open question 5). Every path is resolved against the
/// directory that file says it is relative to, and a path climbing out of the repository is dropped
/// with a reason rather than guessed at. A malformed file is a reason, never an exception.
/// </summary>
public class PlatformConfigReaderTests
{
    private static ExplicitPlatformConfig Read(RepositorySnapshot snapshot, string path) =>
        PlatformConfigReader.Read(snapshot, path);

    // ---- render.yaml ---------------------------------------------------------------------------

    [Fact]
    public void RenderYaml_ServicesAreMappedByType_WithCommandsAndRoots()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("render.yaml", """
                services:
                  - type: web
                    name: api
                    runtime: node
                    rootDir: server
                    buildCommand: npm ci && npm run build
                    startCommand: node dist/main.js
                    preDeployCommand: npm run migrate
                    healthCheckPath: /healthz
                  - type: worker
                    name: jobs
                    runtime: node
                    rootDir: server
                    startCommand: node dist/worker.js
                  - type: cron
                    name: nightly
                    runtime: node
                    schedule: "0 3 * * *"
                    startCommand: node cleanup.js
                  - type: web
                    runtime: static
                    name: site
                    rootDir: ./web
                    buildCommand: npm run build
                    staticPublishPath: ./dist
                databases:
                  - name: db
                """)
            .Dir("server").Dir("web")
            .Build();

        var config = Read(snapshot, "render.yaml");

        Assert.False(config.IsInconclusive);
        Assert.Equal(ExplicitSource.RenderYaml, config.Source);
        Assert.Equal(["api", "jobs", "nightly", "site"], config.Services.Select(s => s.Name));

        var api = config.Services[0];
        Assert.Equal(UnitRole.Server, api.Role);
        Assert.Equal("server", api.AppRoot);
        Assert.Equal("npm ci && npm run build", api.BuildCommand);
        Assert.Equal("node dist/main.js", api.StartCommand);
        Assert.Equal("npm run migrate", api.ReleaseCommand);
        Assert.Equal("/healthz", api.HealthPath);
        Assert.Equal("render.yaml", api.SourcePath);
        Assert.All(api.Evidence, e =>
        {
            Assert.Equal(ExplicitConfig.Detector, e.Detector);
            Assert.Equal(EvidenceTiers.ExplicitConfig, e.Tier);
        });
        Assert.NotEmpty(api.Evidence);

        Assert.Equal(UnitRole.Worker, config.Services[1].Role);
        Assert.Equal(UnitRole.Job, config.Services[2].Role);
        Assert.Equal("0 3 * * *", config.Services[2].CronSchedule);
        Assert.Equal("", config.Services[2].AppRoot);

        var site = config.Services[3];
        Assert.Equal(UnitRole.Website, site.Role);
        Assert.Equal("web", site.AppRoot);
        Assert.Equal("web/dist", site.OutputDirectory);
    }

    [Fact]
    public void RenderYaml_DockerRuntime_ResolvesDockerfileAndContextAgainstRootDir()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("render.yaml", """
                services:
                  - type: pserv
                    name: api
                    runtime: docker
                    rootDir: backend
                    dockerfilePath: ./docker/Dockerfile.prod
                    dockerContext: .
                """)
            .File("backend/docker/Dockerfile.prod", "FROM node:20\n")
            .Build();

        var api = Assert.Single(Read(snapshot, "render.yaml").Services);

        Assert.Equal(UnitRole.Server, api.Role);
        Assert.Equal("backend", api.AppRoot);
        Assert.Equal("backend/docker/Dockerfile.prod", api.DockerfilePath);
        Assert.Equal("backend", api.DockerContext);
    }

    [Fact]
    public void RenderYaml_ARootDirClimbingOutOfTheRepository_IsDroppedWithAReason()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("render.yaml", """
                services:
                  - type: web
                    name: escape
                    rootDir: ../x
                    startCommand: npm start
                  - type: web
                    name: fine
                    startCommand: npm start
                """)
            .Build();

        var config = Read(snapshot, "render.yaml");

        Assert.DoesNotContain(config.Services, s => s.AppRoot.Contains("..", StringComparison.Ordinal));
        Assert.DoesNotContain(config.Services, s => s.Name == "escape" && s.AppRoot == "");
        Assert.Contains(config.Services, s => s.Name == "fine");
        Assert.Contains(config.Reasons, r => r.Contains("../x", StringComparison.Ordinal) && r.Contains("escape", StringComparison.Ordinal));
    }

    [Fact]
    public void RenderYaml_Malformed_IsAReason_NotAnException()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("render.yaml", "services:\n  - type: web\n    name: [unclosed\n")
            .Build();

        var config = Read(snapshot, "render.yaml");

        Assert.True(config.IsInconclusive);
        Assert.Empty(config.Services);
        Assert.Contains(config.Reasons, r => r.Contains("render.yaml", StringComparison.Ordinal));
    }

    // ---- render.yaml datastores (plan item 3.29) -------------------------------------------------

    [Fact]
    public void RenderYaml_ADatabaseWithAPostgresMajorVersion_IsAPostgresDatastoreOfThatVersion()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("render.yaml", """
                services:
                  - type: web
                    name: api
                    runtime: node
                    startCommand: node server.js
                databases:
                  - name: main-db
                    postgresMajorVersion: 16
                  - name: analytics
                    postgresMajorVersion: "15"
                """)
            .Build();

        var datastores = PlatformConfigReader.RenderDatastores(Read(snapshot, "render.yaml"));

        Assert.Equal(
            [("main-db", DeclaredDatastoreEngines.Postgres, "16", "render.yaml"), ("analytics", DeclaredDatastoreEngines.Postgres, "15", "render.yaml")],
            datastores.Select(d => (d.Name, d.Engine, d.Version, d.SourcePath)));
        Assert.Contains(datastores[0].Evidence, e => e.Path == "render.yaml" && e.Tier == EvidenceTiers.ExplicitConfig
                                                     && e.Fact.Contains("databases[0]", StringComparison.Ordinal));
        Assert.Contains(datastores[1].Evidence, e => e.Fact.Contains("databases[1]", StringComparison.Ordinal));
    }

    [Fact]
    public void RenderYaml_ADatabaseWhoseVersionIsNotAPlainInteger_HasNoVersion_AndSaysWhy()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("render.yaml", "databases:\n  - name: db\n    postgresMajorVersion: latest\n  - name: plain\n")
            .Build();

        var config = Read(snapshot, "render.yaml");
        var datastores = PlatformConfigReader.RenderDatastores(config);

        Assert.Equal([("db", (string?)null), ("plain", (string?)null)], datastores.Select(d => (d.Name, d.Version)));
        Assert.Contains(config.Reasons, r => r.Contains("postgresMajorVersion", StringComparison.Ordinal) && r.Contains("latest", StringComparison.Ordinal));
        // A database that names no version gets Render's default: nothing was set aside.
        Assert.DoesNotContain(config.Reasons, r => r.Contains("plain", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("keyvalue")]
    [InlineData("redis")]
    public void RenderYaml_AKeyValueService_IsARedisDatastore_NotAService(string type)
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("render.yaml", $"services:\n  - type: {type}\n    name: cache\n    ipAllowList: []\n")
            .Build();

        var config = Read(snapshot, "render.yaml");
        var datastore = Assert.Single(PlatformConfigReader.RenderDatastores(config));

        Assert.Empty(config.Services);
        Assert.Equal(("cache", DeclaredDatastoreEngines.Redis, (string?)null, "render.yaml"),
            (datastore.Name, datastore.Engine, datastore.Version, datastore.SourcePath));
        Assert.Contains(datastore.Evidence, e => e.Path == "render.yaml" && e.Tier == EvidenceTiers.ExplicitConfig
                                                 && e.Fact.Contains("services[0]", StringComparison.Ordinal));
        Assert.Empty(config.Reasons);
    }

    /// <summary>Plan item 3.41: a Render service's disk is a declared volume of the unit at its rootDir.</summary>
    [Fact]
    public void RenderYaml_AServicesDisk_IsADeclaredVolume_AtItsRootDir()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("render.yaml", """
                services:
                  - type: web
                    name: api
                    runtime: node
                    rootDir: backend
                    startCommand: node server.js
                    disk:
                      name: uploads
                      mountPath: /var/data
                      sizeGB: 10
                """)
            .Build();

        var config = Read(snapshot, "render.yaml");
        var volume = Assert.Single(PlatformConfigReader.RenderVolumes(config));

        Assert.Equal(("backend", "api", "uploads", "/var/data", "render.yaml"),
            (volume.UnitPath, volume.ServiceName, volume.Name, volume.MountPath, volume.SourcePath));
        // Coolify has no per-volume size: the evidence says sizeGB was read and not carried.
        Assert.Contains(volume.Evidence, e => e.Path == "render.yaml" && e.Tier == EvidenceTiers.ExplicitConfig
                                              && e.Fact.Contains("sizeGB", StringComparison.Ordinal));
        Assert.Empty(config.Reasons);
        // The disk changes nothing about the service itself.
        Assert.Equal("backend", Assert.Single(config.Services).AppRoot);
    }

    [Fact]
    public void RenderYaml_ADiskMissingItsNameOrMountPath_IsSkippedWithAReason_NotSilently()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("render.yaml", """
                services:
                  - type: web
                    name: api
                    runtime: node
                    disk:
                      mountPath: /var/data
                  - type: worker
                    name: mailer
                    runtime: node
                    disk:
                      name: spool
                """)
            .Build();

        var config = Read(snapshot, "render.yaml");

        Assert.Empty(PlatformConfigReader.RenderVolumes(config));
        Assert.False(config.IsInconclusive);
        Assert.Contains(config.Reasons, r => r.Contains("'api'", StringComparison.Ordinal) && r.Contains("disk", StringComparison.Ordinal)
                                             && r.Contains("no name", StringComparison.Ordinal));
        Assert.Contains(config.Reasons, r => r.Contains("'mailer'", StringComparison.Ordinal) && r.Contains("disk", StringComparison.Ordinal)
                                             && r.Contains("no mountPath", StringComparison.Ordinal));
    }

    [Fact]
    public void RenderYaml_ANamelessDatastore_IsSkippedWithAReason_NotSilently()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("render.yaml", """
                services:
                  - type: keyvalue
                databases:
                  - postgresMajorVersion: 16
                  - name: kept
                """)
            .Build();

        var config = Read(snapshot, "render.yaml");

        Assert.Equal(["kept"], PlatformConfigReader.RenderDatastores(config).Select(d => d.Name));
        Assert.False(config.IsInconclusive);
        Assert.Contains(config.Reasons, r => r.Contains("databases[0]", StringComparison.Ordinal) && r.Contains("no name", StringComparison.Ordinal));
        Assert.Contains(config.Reasons, r => r.Contains("services[0]", StringComparison.Ordinal) && r.Contains("no name", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("")]
    [InlineData("databases:\n")]
    public void RenderYaml_WithoutDatabases_DeclaresNoDatastores(string databases)
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("render.yaml", "services:\n  - type: web\n    name: api\n    startCommand: node server.js\n" + databases)
            .Build();

        var config = Read(snapshot, "render.yaml");

        Assert.Empty(PlatformConfigReader.RenderDatastores(config));
        Assert.Empty(config.Reasons);
        Assert.Single(config.Services);
    }

    [Fact]
    public void RenderYaml_DatabasesThatAreNotAList_IsAReason()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("render.yaml", "databases: main\n")
            .Build();

        var config = Read(snapshot, "render.yaml");

        Assert.Empty(PlatformConfigReader.RenderDatastores(config));
        Assert.Contains(config.Reasons, r => r.Contains("databases is not a list", StringComparison.Ordinal));
    }

    // ---- railway.json / railway.toml -------------------------------------------------------------

    [Fact]
    public void Fixture31_PerServiceRailwayJson_GivesOneDeclarationPerDirectory()
    {
        var result = ExplicitConfig.Read(Fixture31());

        var railway = result.Services.Where(s => s.Source == ExplicitSource.RailwayConfig).ToList();
        Assert.Equal(["api", "web"], railway.Select(s => s.AppRoot));
        Assert.All(railway, s => Assert.Null(s.Role));

        var api = railway[0];
        Assert.Equal("api/railway.json", api.SourcePath);
        Assert.Equal("api/Dockerfile", api.DockerfilePath);
        Assert.Equal("node dist/main.js", api.StartCommand);
        Assert.Equal("/health", api.HealthPath);

        var web = railway[1];
        Assert.Equal("npm run build", web.BuildCommand);
        Assert.Equal("npx serve dist", web.StartCommand);

        // The render.yaml alongside is imported too.
        Assert.Contains(result.Services, s => s.Source == ExplicitSource.RenderYaml && s.Name == "api");
    }

    [Fact]
    public void RailwayJson_PreDeployCommandArray_IsJoined()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("railway.json", """
                { "deploy": { "preDeployCommand": ["npm run migrate", "npm run seed"], "cronSchedule": "*/5 * * * *" } }
                """)
            .Build();

        var service = Assert.Single(Read(snapshot, "railway.json").Services);

        Assert.Equal("npm run migrate && npm run seed", service.ReleaseCommand);
        Assert.Equal("*/5 * * * *", service.CronSchedule);
        // Railway runs a service with a cron schedule as a cron job (plan 3.3).
        Assert.Equal(UnitRole.Job, service.Role);
        Assert.Equal("", service.AppRoot);
    }

    [Fact]
    public void RailwayJson_Malformed_IsAReason_NotAnException()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("railway.json", "{ \"deploy\": { \"startCommand\": ")
            .Build();

        var config = Read(snapshot, "railway.json");

        Assert.True(config.IsInconclusive);
        Assert.Empty(config.Services);
        Assert.Contains(config.Reasons, r => r.Contains("railway.json", StringComparison.Ordinal));
    }

    [Fact]
    public void RailwayToml_TheSupportedSubset_IsParsed_AndAnInlineTableIsReportedUnread()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("server/railway.toml", """
                # Railway config
                [build]
                builder = "DOCKERFILE"
                dockerfilePath = 'Dockerfile.prod'

                [deploy]
                startCommand = "node dist/main.js" # trailing comment
                preDeployCommand = ["npm run migrate", "npm run seed"]
                healthcheckPath = "/health"
                healthcheckTimeout = 100
                multiRegionConfig = { us-west2 = { numReplicas = 2 } }
                """)
            .Build();

        var config = Read(snapshot, "server/railway.toml");

        Assert.False(config.IsInconclusive);
        var service = Assert.Single(config.Services);
        Assert.Equal(ExplicitSource.RailwayConfig, service.Source);
        Assert.Equal("server", service.AppRoot);
        Assert.Equal("server/Dockerfile.prod", service.DockerfilePath);
        Assert.Equal("node dist/main.js", service.StartCommand);
        Assert.Equal("npm run migrate && npm run seed", service.ReleaseCommand);
        Assert.Equal("/health", service.HealthPath);
        Assert.Contains(config.Reasons, r =>
            r.Contains("server/railway.toml", StringComparison.Ordinal)
            && r.Contains("line 11", StringComparison.Ordinal)
            && r.Contains("multiRegionConfig", StringComparison.Ordinal));
    }

    [Fact]
    public void RailwayToml_NothingParsed_IsInconclusive()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("railway.toml", "[deploy]\nstartCommand = \"\"\"\nnode a.js\n\"\"\"\n")
            .Build();

        var config = Read(snapshot, "railway.toml");

        Assert.True(config.IsInconclusive);
        Assert.Empty(config.Services);
        Assert.NotEmpty(config.Reasons);
    }

    // ---- deployat.json ---------------------------------------------------------------------------

    [Fact]
    public void DeployAtJson_Version1_IsParsed()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("deploy/deployat.json", """
                {
                  "version": 1,
                  "extra": true,
                  "services": [
                    {
                      "name": "api",
                      "path": "../server",
                      "role": "server",
                      "build": { "dockerfile": "Dockerfile", "context": ".", "install": "npm ci", "command": "npm run build" },
                      "start": "node dist/main.js",
                      "release": "npm run migrate",
                      "port": 8080,
                      "healthPath": "/api/health",
                      "unknownKey": 1
                    },
                    { "name": "site", "path": "../web", "role": "website", "build": { "command": "npm run build", "output": "dist" } },
                    { "name": "nightly", "path": "../server", "role": "job", "schedule": "0 1 * * *", "start": "node cron.js" }
                  ]
                }
                """)
            .Build();

        var config = Read(snapshot, "deploy/deployat.json");

        Assert.False(config.IsInconclusive);
        Assert.Equal(ExplicitSource.DeployAtJson, config.Source);
        Assert.Equal(3, config.Services.Count);

        var api = config.Services[0];
        Assert.Equal("api", api.Name);
        Assert.Equal("server", api.AppRoot);
        Assert.Equal(UnitRole.Server, api.Role);
        Assert.Equal("server/Dockerfile", api.DockerfilePath);
        Assert.Equal("server", api.DockerContext);
        Assert.Equal("npm ci", api.InstallCommand);
        Assert.Equal("npm run build", api.BuildCommand);
        Assert.Equal("node dist/main.js", api.StartCommand);
        Assert.Equal("npm run migrate", api.ReleaseCommand);
        Assert.Equal(8080, api.Port);
        Assert.Equal("/api/health", api.HealthPath);

        Assert.Equal(UnitRole.Website, config.Services[1].Role);
        Assert.Equal("web/dist", config.Services[1].OutputDirectory);
        Assert.Equal(UnitRole.Job, config.Services[2].Role);
        Assert.Equal("0 1 * * *", config.Services[2].CronSchedule);
    }

    [Fact]
    public void DeployAtJson_AnUnknownVersion_MakesTheWholeFileInconclusive()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("deployat.json", """{ "version": 2, "services": [ { "name": "api", "path": ".", "role": "server" } ] }""")
            .Build();

        var config = Read(snapshot, "deployat.json");

        Assert.True(config.IsInconclusive);
        Assert.Empty(config.Services);
        Assert.Contains(config.Reasons, r => r.Contains("version", StringComparison.Ordinal) && r.Contains('2'));
    }

    [Fact]
    public void DeployAtJson_APortOutOfRange_IsDroppedWithAReason()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("deployat.json", """{ "version": 1, "services": [ { "name": "api", "path": ".", "role": "server", "port": 70000 } ] }""")
            .Build();

        var config = Read(snapshot, "deployat.json");

        Assert.False(config.IsInconclusive);
        var api = Assert.Single(config.Services);
        Assert.Null(api.Port);
        Assert.Equal(UnitRole.Server, api.Role);
        Assert.Contains(config.Reasons, r => r.Contains("70000", StringComparison.Ordinal));
    }

    [Fact]
    public void DeployAtJson_Malformed_IsAReason_NotAnException()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("deployat.json", "{ version: 1 ")
            .Build();

        var config = Read(snapshot, "deployat.json");

        Assert.True(config.IsInconclusive);
        Assert.Contains(config.Reasons, r => r.Contains("deployat.json", StringComparison.Ordinal));
    }

    [Fact]
    public void AnUnreadPlatformFile_IsInconclusive()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .Path("railway.json", 400_000)
            .Unreadable("railway.json", UnreadableReason.TooLarge)
            .Build();

        var config = Read(snapshot, "railway.json");

        Assert.True(config.IsInconclusive);
        Assert.Empty(config.Services);
        Assert.Contains(config.Reasons, r => r.Contains("could not be read", StringComparison.Ordinal));
    }

    // ---- ExplicitConfig.Read -------------------------------------------------------------------

    [Fact]
    public void ExplicitConfigRead_WithAllFiveFiles_PopulatesBothNewLists_AndLeavesDockerfilesAndComposeAlone()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("Procfile", "web: npm start\n")
            .File("render.yaml", "services:\n  - type: web\n    name: api\n    startCommand: npm start\n")
            .File("railway.json", """{ "deploy": { "startCommand": "npm start" } }""")
            .File("worker/railway.toml", "[deploy]\nstartCommand = \"node worker.js\"\n")
            .File("deployat.json", """{ "version": 1, "services": [ { "name": "api", "path": ".", "role": "server", "start": "npm start" } ] }""")
            .File("Dockerfile", "FROM node:20\nCOPY . .\nEXPOSE 3000\n")
            .File("docker-compose.yml", "services:\n  api:\n    build: .\n")
            .File("package.json", """{ "name": "x" }""")
            .File(".github/Procfile", "web: nope\n")
            .File("node_modules/x/render.yaml", "services: []\n")
            .Build();

        var result = ExplicitConfig.Read(snapshot);

        Assert.Equal(["Procfile"], result.Procfiles.Select(p => p.Path));
        Assert.Equal(
            [ExplicitSource.Procfile, ExplicitSource.DeployAtJson, ExplicitSource.RailwayConfig, ExplicitSource.RenderYaml, ExplicitSource.RailwayConfig],
            result.Services.Select(s => s.Source));
        Assert.Equal(["Procfile", "deployat.json", "railway.json", "render.yaml", "worker/railway.toml"], result.Services.Select(s => s.SourcePath));

        Assert.Equal(["Dockerfile"], result.Dockerfiles.Select(d => d.Path));
        Assert.Equal(["docker-compose.yml"], result.ComposeFiles.Select(c => c.Path));
        Assert.Equal(DetectionStatus.Detected, result.Dockerfiles[0].BuildContext.Status);
        Assert.Empty(result.InconclusiveReasons);
    }

    [Fact]
    public void ExplicitConfigRead_PrefixesEveryReadersReason_WithTheFilePath()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("svc/deployat.json", """{ "version": 9 }""")
            .File("Procfile", "nothing here\n")
            .Build();

        var result = ExplicitConfig.Read(snapshot);

        Assert.Contains(result.InconclusiveReasons, r => r.StartsWith("svc/deployat.json", StringComparison.Ordinal));
        Assert.Contains(result.InconclusiveReasons, r => r.StartsWith("Procfile", StringComparison.Ordinal));
    }

    internal static RepositorySnapshot Fixture31() => SnapshotFixture.Repo("o/railway-monorepo")
        .File("api/railway.json", """
            {
              "$schema": "https://railway.com/railway.schema.json",
              "build": { "builder": "DOCKERFILE", "dockerfilePath": "Dockerfile" },
              "deploy": { "startCommand": "node dist/main.js", "healthcheckPath": "/health", "restartPolicyType": "ON_FAILURE" }
            }
            """)
        .File("api/Dockerfile", "FROM node:20\nCOPY . .\n")
        .File("api/package.json", """{ "name": "api" }""")
        .File("web/railway.json", """
            { "build": { "builder": "RAILPACK", "buildCommand": "npm run build" }, "deploy": { "startCommand": "npx serve dist" } }
            """)
        .File("web/package.json", """{ "name": "web" }""")
        .File("render.yaml", "services:\n  - type: web\n    name: api\n    rootDir: api\n    runtime: docker\n")
        .Build();
}
