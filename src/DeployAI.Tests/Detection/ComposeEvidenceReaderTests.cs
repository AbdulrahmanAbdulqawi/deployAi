using DeployAI.Api.Services;
using DeployAI.Core.Detection;
using DeployAI.Infrastructure.Detection.Explicit;

namespace DeployAI.Tests.Detection;

/// <summary>
/// A compose file, read as evidence: which services it builds, from where, and which it only pulls.
///
/// D13 in <c>docs/research/deployat-current-detection.md</c>: build contexts were read as if relative to
/// the repository root, so <c>backend/docker-compose.yml</c> with <c>build: .</c> built the whole
/// repository, and <c>deploy/docker-compose.yml</c> with <c>build: ../server</c> named a directory that
/// does not exist. Compose resolves a context against the compose file's own directory, and so does
/// this.
/// </summary>
public class ComposeEvidenceReaderTests
{
    private static void AssertContext(ExplicitComposeService service, string expected)
    {
        Assert.Equal(DetectionStatus.Detected, service.BuildContext.Status);
        Assert.Equal(expected, service.BuildContext.Value);
        Assert.NotEmpty(service.BuildContext.Evidence);
        Assert.All(service.BuildContext.Evidence, e =>
        {
            Assert.Equal(ExplicitConfig.Detector, e.Detector);
            Assert.Equal(EvidenceTiers.ExplicitConfig, e.Tier);
        });
    }

    [Fact]
    public void D13_BuildDot_InASubdirectoryComposeFile_IsThatSubdirectory()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("backend/docker-compose.yml", "services:\n  api:\n    build: .\n    ports:\n      - \"8080:5000\"\n")
            .File("backend/Dockerfile", "FROM node:20\n")
            .Build();

        var compose = ComposeEvidenceReader.Read(snapshot, "backend/docker-compose.yml");

        Assert.False(compose.IsInconclusive);
        var api = Assert.Single(compose.Services);
        AssertContext(api, "backend");
        Assert.Equal("backend/Dockerfile", api.DockerfilePath);
        Assert.Equal([5000], api.Ports);
    }

    [Fact]
    public void D13_ADotDotContext_IsResolvedFromTheComposeFilesDirectory()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("deploy/docker-compose.yml", "services:\n  server:\n    build:\n      context: ../server\n      dockerfile: docker/Dockerfile.prod\n")
            .File("server/docker/Dockerfile.prod", "FROM node:20\n")
            .Build();

        var server = Assert.Single(ComposeEvidenceReader.Read(snapshot, "deploy/docker-compose.yml").Services);

        AssertContext(server, "server");
        Assert.Equal("server/docker/Dockerfile.prod", server.DockerfilePath);
    }

    [Fact]
    public void AContextEscapingTheRepository_IsInconclusive()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("docker-compose.yml", "services:\n  api:\n    build: ../elsewhere\n")
            .Build();

        var api = Assert.Single(ComposeEvidenceReader.Read(snapshot, "docker-compose.yml").Services);

        Assert.Equal(DetectionStatus.Inconclusive, api.BuildContext.Status);
        Assert.Contains("../elsewhere", api.BuildContext.Reason, StringComparison.Ordinal);
        Assert.Null(api.DockerfilePath);
    }

    [Fact]
    public void Fixture20_BuiltServicesHaveContexts_PulledImagesDoNot()
    {
        var result = ExplicitConfig.Read(Fixture20());

        var compose = Assert.Single(result.ComposeFiles);
        Assert.Equal("compose.yaml", compose.Path);
        Assert.False(compose.GeneratedByDeployAt);
        Assert.False(compose.IsInconclusive);
        Assert.Equal(["web", "api", "db", "redis"], compose.Services.Select(s => s.Name));

        var web = compose.Services.Single(s => s.Name == "web");
        AssertContext(web, "web");
        Assert.Equal("web/Dockerfile", web.DockerfilePath);
        Assert.Equal(["api"], web.DependsOn);

        var api = compose.Services.Single(s => s.Name == "api");
        AssertContext(api, "api");
        Assert.Equal(["db", "redis"], api.DependsOn);
        Assert.Equal([8080], api.Ports);

        var db = compose.Services.Single(s => s.Name == "db");
        Assert.Equal(DetectionStatus.NotApplicable, db.BuildContext.Status);
        Assert.Equal("postgres:16", db.Image);
        Assert.Null(db.DockerfilePath);

        Assert.Equal(DetectionStatus.NotApplicable, compose.Services.Single(s => s.Name == "redis").BuildContext.Status);

        // The services' own Dockerfiles are read as Dockerfiles too.
        Assert.Equal(["api/Dockerfile", "web/Dockerfile"], result.Dockerfiles.Select(d => d.Path).OrderBy(p => p, StringComparer.Ordinal));
        Assert.Empty(result.InconclusiveReasons);
    }

    [Fact]
    public void AnUnparseableFile_IsInconclusive_NeverDeclaresNothing()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("docker-compose.yml", "services:\n  api:\n    build: [unclosed\n")
            .Build();

        var result = ExplicitConfig.Read(snapshot);

        var compose = Assert.Single(result.ComposeFiles);
        Assert.True(compose.IsInconclusive);
        Assert.False(string.IsNullOrWhiteSpace(compose.Reason));
        Assert.Contains("docker-compose.yml", compose.Reason, StringComparison.Ordinal);
        Assert.Empty(compose.Services);
        Assert.Contains(result.InconclusiveReasons, r => r.Contains("docker-compose.yml", StringComparison.Ordinal));
    }

    [Fact]
    public void AnUnreadFile_IsInconclusive()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .Path("docker-compose.yml", 300_000)
            .Unreadable("docker-compose.yml", UnreadableReason.TooLarge)
            .Build();

        var compose = Assert.Single(ExplicitConfig.Read(snapshot).ComposeFiles);

        Assert.True(compose.IsInconclusive);
        Assert.Contains("docker-compose.yml", compose.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void DeployAtsOwnComposeFile_IsFlagged()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("docker-compose.coolify.yml", "services:\n  web:\n    build: ./client\n")
            .File("docker-compose.yml", "services:\n  web:\n    build: ./client\n")
            .Dir("client")
            .Build();

        var files = ExplicitConfig.Read(snapshot).ComposeFiles.ToDictionary(c => c.Path);

        Assert.True(files["docker-compose.coolify.yml"].GeneratedByDeployAt);
        Assert.False(files["docker-compose.yml"].GeneratedByDeployAt);
    }

    [Fact]
    public void TheGeneratedFileName_IsTheOneTheComposeReadinessEvaluatorWrites()
    {
        // Two names for one file: if the evaluator's ever changes alone, DeployAt's own compose file
        // would be read back as the user's explicit configuration.
        Assert.Equal(SingleOriginComposeReadinessEvaluator.ComposeFileName, ComposeEvidenceReader.DeployAtComposeFileName);
    }

    /// <summary>
    /// Plan item 3.41: a named volume a built service mounts is recorded against the unit its build context
    /// resolves to. A bind mount is a host path DeployAt must never send, and the postgres service's volume
    /// belongs to the datastore the provider manages, so neither is recorded.
    /// </summary>
    [Fact]
    public void ANamedVolumeOnABuiltService_IsRecordedWithItsUnit_ButBindMountsAndADatastoresVolumeAreNot()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("deploy/docker-compose.yml", """
                services:
                  api:
                    build: ../api
                    volumes:
                      - uploads:/app/uploads
                      - ../api/src:/app/src
                      - /srv/host:/app/host
                      - ./config:/app/config:ro
                      - /app/node_modules
                  db:
                    image: postgres:16
                    volumes:
                      - pgdata:/var/lib/postgresql/data
                volumes:
                  uploads: {}
                  pgdata: {}
                """)
            .File("api/Dockerfile", "FROM node:20\n")
            .Build();

        var volume = Assert.Single(ComposeEvidenceReader.Volumes(ComposeEvidenceReader.Read(snapshot, "deploy/docker-compose.yml")));

        Assert.Equal(("api", "api", "uploads", "/app/uploads", "deploy/docker-compose.yml"),
            (volume.UnitPath, volume.ServiceName, volume.Name, volume.MountPath, volume.SourcePath));
        Assert.Contains(volume.Evidence, e => e.Path == "deploy/docker-compose.yml" && e.Tier == EvidenceTiers.ExplicitConfig
                                              && e.Fact.Contains("uploads", StringComparison.Ordinal));
    }

    [Fact]
    public void TheLongVolumeSyntax_IsRead_AndOnlyItsTypeVolumeEntries()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("docker-compose.yml", """
                services:
                  api:
                    build: .
                    volumes:
                      - type: volume
                        source: data
                        target: /app/data
                      - type: bind
                        source: ./src
                        target: /app/src
                      - type: volume
                        target: /app/anonymous
                      - type: tmpfs
                        target: /tmp
                """)
            .File("Dockerfile", "FROM node:20\n")
            .Build();

        var volume = Assert.Single(ComposeEvidenceReader.Volumes(ComposeEvidenceReader.Read(snapshot, "docker-compose.yml")));

        Assert.Equal(("", "api", "data", "/app/data"), (volume.UnitPath, volume.ServiceName, volume.Name, volume.MountPath));
    }

    [Fact]
    public void AVolumeOnAServiceWhoseContextLeavesTheRepository_IsRecordedWithNoUnit()
    {
        var snapshot = SnapshotFixture.Repo("o/r")
            .File("docker-compose.yml", "services:\n  api:\n    build: ../elsewhere\n    volumes:\n      - data:/data\n")
            .Build();

        var volume = Assert.Single(ComposeEvidenceReader.Volumes(ComposeEvidenceReader.Read(snapshot, "docker-compose.yml")));

        Assert.Null(volume.UnitPath);
        Assert.Equal(("api", "data", "/data"), (volume.ServiceName, volume.Name, volume.MountPath));
    }

    internal static RepositorySnapshot Fixture20() =>SnapshotFixture.Repo("o/compose-app")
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
                  db:
                    condition: service_healthy
                  redis:
                    condition: service_started
              db:
                image: postgres:16
                volumes:
                  - pgdata:/var/lib/postgresql/data
              redis:
                image: redis:7
            volumes:
              pgdata: {}
            """)
        .File("web/Dockerfile", "FROM node:20\nWORKDIR /app\nCOPY package.json ./\nRUN npm install\nCOPY . .\nEXPOSE 3000\nCMD [\"npm\", \"start\"]\n")
        .File("web/package.json", """{ "name": "web" }""")
        .File("api/Dockerfile", "FROM node:20\nWORKDIR /app\nCOPY package.json ./\nRUN npm install\nCOPY . .\nEXPOSE 8080\nCMD [\"node\", \"server.js\"]\n")
        .File("api/package.json", """{ "name": "api" }""")
        .Build();
}
