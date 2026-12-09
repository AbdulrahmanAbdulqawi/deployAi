using DeployAI.Api.Services;
using DeployAI.Api.Services.Detection;
using DeployAI.Core.Detection;
using DeployAI.Core.Security;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.GitHub;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace DeployAI.Tests.Services;

/// <summary>
/// Deploy-time storage detection, against the repository shape it has to work on.
/// </summary>
public class ObjectStorageAutoProvisionerTests
{
    private static readonly Guid UserId = Guid.NewGuid();

    private const string AppsettingsWithStorage = """
        {
          "Storage": { "Bucket": "yemenhub-media", "AccessKey": "", "SecretKey": "" }
        }
        """;

    private const string S3Csproj =
        """<Project><ItemGroup><PackageReference Include="AWSSDK.S3" Version="3.7.0" /></ItemGroup></Project>""";

    [Fact]
    public async Task EnsureAsync_FindsTheNeed_WhenTheApiIsNestedUnderTheServiceDirectory()
    {
        // yemenConnect's shape, and the reason this test exists: serviceDirectory is backend/src,
        // which holds four project directories and no files of its own. Reading only that level
        // found no appsettings.json and no csproj, so detection saw nothing, no bucket was
        // provisioned, and the app would have gone on writing uploads into its container.
        var github = MonorepoRepository();

        var (provisioner, project, target, provisioning) = Create(github);
        var outcome = await provisioner.EnsureAsync(project, target, "main", CancellationToken.None);

        Assert.True(outcome.Needed);
        Assert.NotNull(outcome.Message);
        Assert.Contains("Provisioned object storage", outcome.Message);
    }

    [Fact]
    public async Task EnsureAsync_SaysUploadsWillBeLost_WhenNoStorageIsConnected()
    {
        // The keys are the user's own, so DeployAI cannot invent them. Silence here is what leaves
        // an app accepting uploads it will lose on the next deploy.
        var (provisioner, project, target, provisioning) = Create(MonorepoRepository(), withStorageConnection: false);

        var outcome = await provisioner.EnsureAsync(project, target, "main", CancellationToken.None);

        Assert.True(outcome.Needed);
        Assert.Contains("no object storage is connected", outcome.Message);
        Assert.Contains("lost on the next deploy", outcome.Message);
    }

    [Fact]
    public async Task EnsureAsync_StillReprovisions_WhenTheAppAlreadyHasABucket()
    {
        // Provisioning is what keeps the bucket's CORS rule pointing at the site's current origin
        // and the five keys present on the server. Returning early once the link existed was an
        // operation that only ran at creation time: the bucket had been created before DeployAI
        // could set CORS, nothing revisited it, and every upload kept failing its preflight.
        var (provisioner, project, target, provisioning) = Create(MonorepoRepository(), alreadyLinked: true);

        var outcome = await provisioner.EnsureAsync(project, target, "main", CancellationToken.None);

        Assert.True(outcome.Needed);
        provisioning.Verify(p => p.ProvisionAsync(
            project.UserId, project.Id, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task EnsureAsync_SaysStorageWasNotChecked_WhenVerificationDidNotRun()
    {
        // Reporting only failures made "verified clean" and "never checked" byte-identical, so the
        // only way to tell them apart was DeployAI's own HTTP client logs. An absent check has to
        // say it is absent.
        var (provisioner, project, target, provisioning) = Create(MonorepoRepository(), alreadyLinked: true);
        provisioning.Setup(p => p.ProvisionAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ObjectStorageProvisioningResult("yemenconnect", ["Storage__Bucket"], Verification: null));

        var outcome = await provisioner.EnsureAsync(project, target, "main", CancellationToken.None);

        Assert.Contains("could not be checked", outcome.Message);
    }

    [Fact]
    public async Task EnsureAsync_ReportsAPassingCheck_NotJustAFailingOne()
    {
        var (provisioner, project, target, provisioning) = Create(MonorepoRepository(), alreadyLinked: true);
        provisioning.Setup(p => p.ProvisionAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ObjectStorageProvisioningResult(
                "yemenconnect",
                ["Storage__Bucket"],
                new ObjectStorageVerification(true, ["Storage verified: wrote, read and deleted a test object."])));

        var outcome = await provisioner.EnsureAsync(project, target, "main", CancellationToken.None);

        Assert.Contains("Storage verified", outcome.Message);
    }

    [Fact]
    public async Task EnsureAsync_StaysQuiet_ForAnAppThatStoresNoFiles()
    {
        var github = new Mock<IGitHubService>();
        StubDir(github, "backend/src", Dir("backend/src/YemenHub.Api"));
        StubDir(github, "backend/src/YemenHub.Api", File("backend/src/YemenHub.Api/appsettings.json"));
        StubFile(github, "backend/src/YemenHub.Api/appsettings.json",
            """{"ConnectionStrings":{"Postgres":"Host=db"}}""");

        var (provisioner, project, target, provisioning) = Create(github);
        var outcome = await provisioner.EnsureAsync(project, target, "main", CancellationToken.None);

        Assert.False(outcome.Needed);
        Assert.Null(outcome.Message);
    }

    [Fact]
    public async Task EnsureAsync_ReadsTheBoundUnitsOwnCsprojFirst_EvenWhenItsDirectoryCannotBeListed()
    {
        // The unit's manifest is a known path, not something to rediscover by listing: detection named
        // it at the pinned ref. Listing the directory is the step that fails on a rate limit or a
        // truncated tree, and a swallowed listing failure used to leave the S3 package unseen -- an
        // app that stores files, reported as one that does not.
        const string api = "backend/src/YemenHub.Api";
        const string manifest = api + "/YemenHub.Api.csproj";
        var github = new Mock<IGitHubService>();
        var reads = new List<string>();
        github.Setup(g => g.ListAllContentsAsync(
                It.IsAny<string>(), "tester", "yemenConnect", It.IsAny<string?>(), "main", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("API rate limit exceeded"));
        github.Setup(g => g.GetFileContentAsync(
                It.IsAny<string>(), "tester", "yemenConnect", It.IsAny<string>(), "main", It.IsAny<CancellationToken>()))
            .Callback((string _, string _, string _, string path, string? _, CancellationToken _) => reads.Add(path))
            .ReturnsAsync((string _, string _, string _, string path, string? _, CancellationToken _) =>
                path == manifest
                    ? S3Csproj
                    : null);

        var unit = DetectionUnitBindingTests.Deployable(api, UnitRole.Server) with { ManifestPath = manifest };
        var bound = new BoundUnitLayout(
            new RepositoryLayout("backend/src", api, manifest, [api, "backend/src", ""], [api]),
            BoundLayoutSource.Detection, unit, null);

        var (provisioner, project, target, _) = Create(github, bound: bound);
        var outcome = await provisioner.EnsureAsync(project, target, "main", CancellationToken.None);

        Assert.True(outcome.Needed, outcome.Message);
        Assert.Equal(manifest, reads.First(r => r.EndsWith(".csproj", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task EnsureAsync_AnUnboundTarget_SaysItCannotTell_AndWhy_RatherThanThatNothingIsNeeded()
    {
        // Plan item 1.41: with no unit there is no layout to read through. The resolver used to supply
        // one by guessing, and a guess that missed the app read as "this app stores no files".
        var github = new Mock<IGitHubService>(MockBehavior.Strict);
        var unbound = new BoundUnitLayout(
            new RepositoryLayout("backend/src", "backend/src", null, ["backend/src"], []),
            BoundLayoutSource.Unbound,
            null,
            "Two apps could be this target: 'api-one' (server), 'api-two' (server). Choose which one it deploys.");

        var (provisioner, project, target, provisioning) = Create(github, bound: unbound);
        var outcome = await provisioner.EnsureAsync(project, target, "main", CancellationToken.None);

        Assert.False(outcome.Needed);
        Assert.NotNull(outcome.Message);
        Assert.Contains("DeployAt could not tell which app this target is", outcome.Message);
        Assert.Contains("Choose which one it deploys", outcome.Message);
        Assert.Contains("needs storage", outcome.Message);
        github.VerifyNoOtherCalls();
        provisioning.Verify(p => p.ProvisionAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>backend/src holds only directories; the API's files live one level down.</summary>
    private static Mock<IGitHubService> MonorepoRepository()
    {
        var github = new Mock<IGitHubService>();
        StubDir(github, "backend/src",
            Dir("backend/src/YemenHub.Api"),
            Dir("backend/src/YemenHub.Persistence"));
        StubDir(github, "backend/src/YemenHub.Api",
            File("backend/src/YemenHub.Api/appsettings.json"),
            File("backend/src/YemenHub.Api/YemenHub.Api.csproj"));
        StubDir(github, "backend/src/YemenHub.Persistence",
            File("backend/src/YemenHub.Persistence/YemenHub.Persistence.csproj"));

        StubFile(github, "backend/src/YemenHub.Api/appsettings.json", AppsettingsWithStorage);
        StubFile(github, "backend/src/YemenHub.Api/YemenHub.Api.csproj",
            S3Csproj);
        StubFile(github, "backend/src/YemenHub.Persistence/YemenHub.Persistence.csproj", "<Project />");
        return github;
    }

    private static (ObjectStorageAutoProvisioner Provisioner, Project Project, DeployTarget Target, Mock<IObjectStorageProvisioningService> Provisioning) Create(
        Mock<IGitHubService> github,
        bool withStorageConnection = true,
        bool alreadyLinked = false,
        BoundUnitLayout? bound = null)
    {
        var db = new DeployAIDbContext(new DbContextOptionsBuilder<DeployAIDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);

        db.Users.Add(new User
        {
            Id = UserId,
            GitHubId = 1,
            GitHubLogin = "tester",
            GitHubTokenEncrypted = [1],
            CreatedAt = DateTimeOffset.UtcNow
        });

        if (withStorageConnection)
        {
            db.ProviderCredentials.Add(new ProviderCredential
            {
                Id = Guid.NewGuid(),
                UserId = UserId,
                ProviderName = "hetzner-storage",
                Kind = CredentialKind.ObjectStorage,
                TokenEncrypted = [2],
                CreatedAt = DateTimeOffset.UtcNow
            });
        }

        db.SaveChanges();

        var project = new Project
        {
            Id = Guid.NewGuid(),
            UserId = UserId,
            Name = "yemenConnect",
            GitHubRepoFullName = "tester/yemenConnect",
            DefaultBranch = "main",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };

        var target = new DeployTarget
        {
            Id = Guid.NewGuid(),
            ProjectId = project.Id,
            ProviderName = "coolify",
            ProviderProjectId = "api-uuid",
            ConfigJson = """{"role":"server","serviceDirectory":"backend/src","framework":"docker"}""",
            CreatedAt = DateTimeOffset.UtcNow
        };
        project.DeployTargets.Add(target);
        if (alreadyLinked)
        {
            project.DeployTargets.Add(new DeployTarget
            {
                Id = Guid.NewGuid(),
                ProjectId = project.Id,
                ProviderName = "hetzner-storage",
                ConfigJson = """{"role":"storage","linkedServiceName":"yemenconnect"}""",
                CreatedAt = DateTimeOffset.UtcNow
            });
        }

        var reader = new RepositoryFileReader(github.Object);
        var source = BoundSource(target, bound);

        var encryption = new Mock<IEncryptionService>();
        encryption.Setup(e => e.Decrypt(It.IsAny<byte[]>())).Returns("gh-token");

        var provisioning = new Mock<IObjectStorageProvisioningService>();
        provisioning.Setup(p => p.ProvisionAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ObjectStorageProvisioningResult("yemenconnect", ["Storage__Bucket"]));

        return (
            new ObjectStorageAutoProvisioner(
                db,
                // The real reader over the mocked GitHub service: these tests exist to prove the reads
                // find the app, so stubbing the reads away would remove what they check.
                source,
                reader,
                encryption.Object,
                new ObjectStorageNeedDetector(),
                provisioning.Object,
                NullLogger<ObjectStorageAutoProvisioner>.Instance),
            project,
            target,
            provisioning);
    }

    /// <summary>
    /// The source as the deploy sees it: by default <see cref="YemenHubLayout"/>, the API one level
    /// below the configured <c>backend/src</c>; <paramref name="bound"/> is a detected unit's layout
    /// handed back as-is.
    /// </summary>
    private static IBoundUnitLayoutSource BoundSource(DeployTarget target, BoundUnitLayout? bound)
    {
        var source = new Mock<IBoundUnitLayoutSource>();
        source.Setup(s => s.ResolveAsync(It.IsAny<Project>(), target, "main", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(bound ?? new BoundUnitLayout(YemenHubLayout, BoundLayoutSource.Detection, null, "no unit in this test"));
        return source.Object;
    }

    /// <summary>
    /// The layout these tests read through unless one binds a unit: the API's own folder, then
    /// <c>backend/src</c>, then the root, with no entry project named -- so the manifests are found by
    /// listing, as they were when the deleted layout resolver produced this layout from the mocked
    /// listings (the API's csproj declares no web SDK, so it named none).
    /// </summary>
    private static readonly RepositoryLayout YemenHubLayout = new(
        "backend/src", "backend/src/YemenHub.Api", null,
        ["backend/src/YemenHub.Api", "backend/src", ""], ["backend/src", "backend/src/YemenHub.Api"]);

    private static GitHubContentItem Dir(string path) => new(Path.GetFileName(path), path, "dir");

    private static GitHubContentItem File(string path) => new(Path.GetFileName(path), path, "file");

    private static void StubDir(Mock<IGitHubService> github, string path, params GitHubContentItem[] items) =>
        github.Setup(g => g.ListAllContentsAsync(
                It.IsAny<string>(), "tester", "yemenConnect", path, "main", It.IsAny<CancellationToken>()))
            .ReturnsAsync(items);

    private static void StubFile(Mock<IGitHubService> github, string path, string content) =>
        github.Setup(g => g.GetFileContentAsync(
                It.IsAny<string>(), "tester", "yemenConnect", path, "main", It.IsAny<CancellationToken>()))
            .ReturnsAsync(content);
}
