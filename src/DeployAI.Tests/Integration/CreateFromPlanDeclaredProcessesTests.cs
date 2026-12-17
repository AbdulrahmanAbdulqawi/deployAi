using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using DeployAI.Api.Services;
using DeployAI.Api.Services.Detection;
using DeployAI.Api.Services.AppModel;
using DeployAI.Core.AppSpec;
using DeployAI.Core.Detection;
using DeployAI.Core.Providers;
using DeployAI.Core.Security;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.Auth;
using DeployAI.Infrastructure.Detection;
using DeployAI.Infrastructure.GitHub;
using DeployAI.Tests.Detection;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;

namespace DeployAI.Tests.Integration;

/// <summary>
/// Plan item 3.26, through the real controllers, binding and authentication: the deployment plan lists
/// the workers and cron jobs the repository declares, and <c>from-plan</c> records the ones the user
/// confirmed in the wizard as confirmed services of the new project.
/// </summary>
/// <remarks>
/// Before this, a declared worker was recorded unconfirmed at the first deploy and ran only after the
/// user found Settings → Services (3.17). The wizard is where the user already says what runs; asking
/// there saves the second trip. The client sends only which process and which kind: the command and
/// schedule come from the repository at the first sync, never from the request.
/// </remarks>
public sealed class CreateFromPlanDeclaredProcessesTests : IClassFixture<DeployAIWebApplicationFactory>
{
    private const string Token = "gh-token";

    private readonly WebApplicationFactory<Program> _app;
    private readonly FakeDetection _detection = new();

    public CreateFromPlanDeclaredProcessesTests(DeployAIWebApplicationFactory factory)
    {
        var reader = new Mock<IRepositoryReader>();
        reader.Setup(r => r.FindAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(),
                It.IsAny<RepositoryLayout>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((RepositoryFile?)null);
        var encryption = new Mock<IEncryptionService>();
        encryption.Setup(e => e.Decrypt(It.IsAny<byte[]>())).Returns(Token);
        _app = factory.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.RemoveAll<IDetectionService>();
            services.AddSingleton<IDetectionService>(_detection);
            services.RemoveAll<IRailwayDatabaseProvisioningService>();
            services.AddSingleton(new Mock<IRailwayDatabaseProvisioningService>().Object);
            services.RemoveAll<IGitHubService>();
            services.AddSingleton(new Mock<IGitHubService>().Object);
            services.RemoveAll<IRepositoryReader>();
            services.AddSingleton(reader.Object);
            services.RemoveAll<IEncryptionService>();
            services.AddSingleton(encryption.Object);
        }));
    }

    [Fact]
    public async Task TheDeploymentPlan_ListsTheDeclaredProcesses_InTheDetectionBlock()
    {
        var (client, _, _) = await SignedInClientAsync();

        var response = await client.GetAsync("/api/github/repos/acme/procfile/deployment-plan?ref=main");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var declared = Assert.Single(body.RootElement.GetProperty("detection").GetProperty("declaredProcesses").EnumerateArray());
        Assert.Equal("", declared.GetProperty("unitPath").GetString());
        Assert.Equal("worker", declared.GetProperty("name").GetString());
        Assert.Equal("worker", declared.GetProperty("kind").GetString());
        Assert.Equal("node worker.js", declared.GetProperty("command").GetString());
        Assert.Equal(JsonValueKind.Null, declared.GetProperty("schedule").ValueKind);
        Assert.Equal("Procfile", declared.GetProperty("declaredIn").GetString());
        Assert.True(declared.GetProperty("schedulable").GetBoolean());
    }

    [Fact]
    public async Task TwoConfirmedProcesses_OnACoolifyPlan_AreRecordedAsConfirmedDeclaredServices()
    {
        _detection.Processes = [NightlyJob(schedule: "0 3 * * *")];
        var (client, userId, credentialId) = await SignedInClientAsync();

        var response = await client.PostAsJsonAsync("/api/projects/from-plan", Plan(credentialId, ProviderNameValues.Coolify,
        [
            new { unitPath = "", name = "worker", kind = "worker" },
            new { unitPath = "api", name = "nightly", kind = "cron" },
            // The same process twice is one service.
            new { unitPath = "api", name = "nightly", kind = "cron" },
        ]));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var declared = await DeclaredServicesAsync(userId);
        Assert.Equal(2, declared.Count);
        Assert.All(declared, s => Assert.NotNull(s.ConfirmedAt));
        var worker = declared.Single(s => s.ProcessName == "worker");
        Assert.Null(worker.UnitPath);
        Assert.Equal(ServiceKindValues.Worker, worker.Kind);
        // Never from the client: the first sync reads the command from the repository.
        Assert.Null(worker.StartCommand);
        var nightly = declared.Single(s => s.ProcessName == "nightly");
        Assert.Equal("api", nightly.UnitPath);
        Assert.Equal(ServiceKindValues.Cron, nightly.Kind);
        // The schedule the repository declares, never one the request carried.
        Assert.Equal("0 3 * * *", nightly.CronSchedule);
        Assert.Equal(declared.Count, declared.Select(s => s.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Empty(await AppSpecErrorsAsync(userId));
    }

    /// <summary>
    /// A cron job is valid only with a schedule, and the reference wiring validates the whole app before
    /// it writes anything. A confirmed cron recorded with none — the plan listed it as not schedulable,
    /// the plan was stale, or the repository could not be read at creation — made every later deploy
    /// refuse the server's CORS and database wiring ("this app's settings did not check out") until
    /// someone deleted the row. The sync never fills a schedule the repository does not declare, so
    /// such a confirmation is not recorded; the first deploy's sync records the job, unconfirmed, once
    /// the repository gives it a schedule.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AConfirmedCron_WithNoScheduleFromTheRepository_IsNotRecorded_SoTheAppStillChecksOut(bool repositoryRead)
    {
        _detection.Processes = repositoryRead ? [NightlyJob(schedule: null)] : null;
        var (client, userId, credentialId) = await SignedInClientAsync();

        var response = await client.PostAsJsonAsync("/api/projects/from-plan", Plan(credentialId, ProviderNameValues.Coolify,
        [
            new { unitPath = "api", name = "nightly", kind = "cron" },
            new { unitPath = "", name = "worker", kind = "worker" },
        ]));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var declared = await DeclaredServicesAsync(userId);
        Assert.DoesNotContain(declared, s => s.Kind == ServiceKindValues.Cron);
        Assert.Equal("worker", Assert.Single(declared).ProcessName);
        Assert.Empty(await AppSpecErrorsAsync(userId));
    }

    private static DeclaredProcess NightlyJob(string? schedule)
    {
        var declaration = new Evidence("api/Procfile", "nightly: node nightly.js", "procfile", EvidenceTiers.ExplicitConfig);
        return new("api", "nightly", UnitRole.Job, "node nightly.js", [declaration],
            schedule is null
                ? DetectedValue<string>.Inconclusive("no schedule declared")
                : DetectedValue<string>.Detected(schedule, 1.0, declaration));
    }

    /// <summary>
    /// What <c>ServiceEnvironmentWriter</c> validates before it writes any reference: the app spec built
    /// from every service of the project. An error here is a deploy whose wiring is refused.
    /// </summary>
    private async Task<IReadOnlyList<string>> AppSpecErrorsAsync(Guid userId)
    {
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
        var services = await db.Services.AsNoTracking().Where(s => s.Project.UserId == userId).ToListAsync();
        var inputs = services.Select(s => new AppServiceInput(
            s.Name,
            ServiceKindValues.TryParse(s.Kind, out var kind) ? kind : ServiceKind.Web,
            s.Origin == Service.Origins.Declared ? AppServiceRole.Declared : AppServiceRole.Server,
            UnitPath: s.UnitPath,
            CronSchedule: s.CronSchedule,
            StartCommand: s.StartCommand)).ToList();
        var built = AppSpecBuilder.Build(new AppSpecInputs(AppModelService.ProductionName, EnvironmentKind.Production, inputs, []));
        return AppSpecValidator.Validate(built.Spec).Select(e => e.Code).ToList();
    }

    /// <summary>
    /// Creation runs the app model sync, which records every declared process unconfirmed. A confirmed
    /// one must be that same row, confirmed — not a second service for the same process.
    /// </summary>
    [Fact]
    public async Task AConfirmedProcess_TheCreationSyncAlreadyRecorded_IsConfirmed_NotDuplicated()
    {
        _detection.Processes =
        [
            new DeclaredProcess("", "worker", UnitRole.Worker, "node worker.js",
                [new Evidence("Procfile", "worker: node worker.js", "procfile", EvidenceTiers.ExplicitConfig)],
                DetectedValue<string>.NotApplicable("a worker runs continuously")),
        ];
        var (client, userId, credentialId) = await SignedInClientAsync();

        var response = await client.PostAsJsonAsync("/api/projects/from-plan", Plan(credentialId, ProviderNameValues.Coolify,
            [new { unitPath = "", name = "worker", kind = "worker" }]));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var worker = Assert.Single(await DeclaredServicesAsync(userId));
        Assert.NotNull(worker.ConfirmedAt);
        Assert.Equal("node worker.js", worker.StartCommand);
    }

    [Theory]
    [InlineData("web", "worker")]
    [InlineData("daemon", "worker")]
    [InlineData("worker", "   ")]
    public async Task AnInvalidConfirmedProcess_Is400_AndCreatesNoProject(string kind, string name)
    {
        var (client, userId, credentialId) = await SignedInClientAsync();

        var response = await client.PostAsJsonAsync("/api/projects/from-plan", Plan(credentialId, ProviderNameValues.Coolify,
            [new { unitPath = "", name, kind }]));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
        Assert.False(await db.Projects.AnyAsync(p => p.UserId == userId));
    }

    [Fact]
    public async Task AnUnknownKind_IsRefusedWithItsOwnCode()
    {
        var (client, _, credentialId) = await SignedInClientAsync();

        var response = await client.PostAsJsonAsync("/api/projects/from-plan", Plan(credentialId, ProviderNameValues.Coolify,
            [new { unitPath = "", name = "worker", kind = "daemon" }]));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("invalid_process_kind", await response.Content.ReadAsStringAsync());
    }

    /// <summary>Workers and cron jobs run only through the Coolify reconcile; elsewhere there is nothing to record.</summary>
    [Fact]
    public async Task ConfirmedProcesses_OnAPlanWithNoCoolifyPart_RecordNoService()
    {
        var (client, userId, credentialId) = await SignedInClientAsync(ProviderNameValues.Railway);

        var response = await client.PostAsJsonAsync("/api/projects/from-plan", Plan(credentialId, ProviderNameValues.Railway,
            [new { unitPath = "", name = "worker", kind = "worker" }]));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Empty(await DeclaredServicesAsync(userId));
    }

    /// <summary>
    /// Plan item 3.37: a database the repository declares, asked for in the wizard, is recorded as that
    /// declaration's row, already requested, so the first deploy creates it. The repository is not read at
    /// creation here, so the row comes from the request alone; the later sync must find that same row by
    /// its file, engine and name, not insert a second one beside it.
    /// </summary>
    [Fact]
    public async Task ARequestedDeclaredMySql_IsADeclaredRequestedRow_ThatTheNextSyncMatches()
    {
        var (client, userId, credentialId) = await SignedInClientAsync();

        var response = await client.PostAsJsonAsync("/api/projects/from-plan", Plan(credentialId, ProviderNameValues.Coolify, [],
        [
            new { engine = "mysql", name = "DB", version = "8.4", declaredIn = "docker-compose.yml" },
            // The same declaration twice is one row.
            new { engine = "mysql", name = "DB", version = "8.4", declaredIn = "docker-compose.yml" },
        ]));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var row = Assert.Single(await DatastoresAsync(userId));
        Assert.Equal("db", row.Name);
        Assert.Equal(DatastoreEngineValues.MySql, row.Engine);
        Assert.Equal("8.4", row.Version);
        Assert.Equal(DatastoreOriginValues.Declared, row.Origin);
        Assert.Equal("docker-compose.yml", row.DeclaredIn);
        Assert.NotNull(row.RequestedAt);
        Assert.Null(row.DeployTargetId);

        // The first deploy reads the repository: the same declaration is the same row.
        _detection.Datastores = [ComposeMySql()];
        using (var scope = _app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
            var project = await db.Projects.Include(p => p.DeployTargets).SingleAsync(p => p.UserId == userId);
            await scope.ServiceProvider.GetRequiredService<IAppModelService>().EnsureAsync(project, "main", CancellationToken.None);
        }

        var after = Assert.Single(await DatastoresAsync(userId));
        Assert.Equal(row.Id, after.Id);
        Assert.NotNull(after.RequestedAt);
    }

    /// <summary>When the creation's own sync already recorded the declaration, the request marks that row.</summary>
    [Fact]
    public async Task ARequestedDeclaration_TheCreationSyncAlreadyRecorded_IsRequested_NotDuplicated()
    {
        _detection.Datastores = [ComposeMySql()];
        var (client, userId, credentialId) = await SignedInClientAsync();

        var response = await client.PostAsJsonAsync("/api/projects/from-plan", Plan(credentialId, ProviderNameValues.Coolify, [],
            [new { engine = "mysql", name = "db", version = "8.4", declaredIn = "docker-compose.yml" }]));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var row = Assert.Single(await DatastoresAsync(userId));
        Assert.Equal(DatastoreOriginValues.Declared, row.Origin);
        Assert.NotNull(row.RequestedAt);
    }

    [Fact]
    public async Task ARequestedDatastore_WithNoDeclaration_IsARequestedUserRow()
    {
        var (client, userId, credentialId) = await SignedInClientAsync();

        var response = await client.PostAsJsonAsync("/api/projects/from-plan", Plan(credentialId, ProviderNameValues.Coolify, [],
            [new { engine = "mongodb", name = (string?)null, version = (string?)null, declaredIn = (string?)null }]));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var row = Assert.Single(await DatastoresAsync(userId));
        Assert.Equal(DatastoreOriginValues.User, row.Origin);
        Assert.Equal(DatastoreEngineValues.MongoDb, row.Engine);
        Assert.NotNull(row.RequestedAt);
    }

    [Fact]
    public async Task RequestedDatastores_OnAPlanWithNoCoolifyPart_Are400_AndCreateNoProject()
    {
        var (client, userId, credentialId) = await SignedInClientAsync(ProviderNameValues.Railway);

        var response = await client.PostAsJsonAsync("/api/projects/from-plan", Plan(credentialId, ProviderNameValues.Railway, [],
            [new { engine = "mysql", name = "db", version = "8.4", declaredIn = "docker-compose.yml" }]));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync();
        Assert.Contains("datastores_need_coolify", text);
        Assert.Contains("Databases other than Postgres and Redis are created on Coolify; this app has no Coolify server.", text);
        Assert.False(await ProjectExistsAsync(userId));
    }

    [Fact]
    public async Task AnUnknownDatastoreEngine_Is400_AndCreatesNoProject()
    {
        var (client, userId, credentialId) = await SignedInClientAsync();

        var response = await client.PostAsJsonAsync("/api/projects/from-plan", Plan(credentialId, ProviderNameValues.Coolify, [],
            [new { engine = "oracle", name = "db", version = (string?)null, declaredIn = (string?)null }]));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("invalid_datastore", await response.Content.ReadAsStringAsync());
        Assert.False(await ProjectExistsAsync(userId));
    }

    private static DeclaredDatastore ComposeMySql() =>
        new("db", DeclaredDatastoreEngines.MySql, "8.4", "docker-compose.yml",
            [new Evidence("docker-compose.yml", "service 'db' runs image mysql:8.4", "compose", EvidenceTiers.ExplicitConfig)]);

    private async Task<List<Datastore>> DatastoresAsync(Guid userId)
    {
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
        return await db.Datastores.AsNoTracking().Where(d => d.Project.UserId == userId).ToListAsync();
    }

    private async Task<bool> ProjectExistsAsync(Guid userId)
    {
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
        return await db.Projects.AnyAsync(p => p.UserId == userId);
    }

    private static object Plan(Guid credentialId, string provider, object[] confirmed, object[]? datastores = null) => new
    {
        name = "Worker app",
        githubRepoFullName = $"tester/workers-{Guid.NewGuid():N}",
        defaultBranch = "main",
        parts = new[]
        {
            new Dictionary<string, object?>
            {
                ["role"] = "server",
                ["providerName"] = provider,
                ["credentialId"] = credentialId,
                ["providerProjectId"] = $"api-{Guid.NewGuid():N}",
                ["rootDirectory"] = "",
                ["framework"] = "node",
                ["detectionUnitPath"] = "",
            },
        },
        confirmedProcesses = confirmed,
        requestedDatastores = datastores,
    };

    private async Task<List<Service>> DeclaredServicesAsync(Guid userId)
    {
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
        return await db.Services.AsNoTracking()
            .Where(s => s.Project.UserId == userId && s.Origin == Service.Origins.Declared)
            .ToListAsync();
    }

    private async Task<(HttpClient Client, Guid UserId, Guid CredentialId)> SignedInClientAsync(string provider = ProviderNameValues.Coolify)
    {
        var userId = Guid.NewGuid();
        var credentialId = Guid.NewGuid();
        using (var scope = _app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
            db.Users.Add(new User
            {
                Id = userId,
                GitHubId = Random.Shared.NextInt64(1, long.MaxValue),
                GitHubLogin = $"user-{userId:N}",
                GitHubTokenEncrypted = [1, 2, 3],
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            });
            db.ProviderCredentials.Add(new ProviderCredential
            {
                Id = credentialId,
                UserId = userId,
                ProviderName = provider,
                Label = "Default",
                TokenEncrypted = [1, 2, 3],
                CreatedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }

        string accessToken;
        using (var scope = _app.Services.CreateScope())
        {
            accessToken = scope.ServiceProvider.GetRequiredService<IJwtTokenService>()
                .CreateTokenPair(userId, $"user-{userId:N}").AccessToken;
        }

        var client = _app.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return (client, userId, credentialId);
    }

    /// <summary>
    /// The plan reads a Procfile repository through the real pipeline; a project's sync reads whatever
    /// <see cref="Processes"/> holds, or fails to read when it holds nothing, so only the confirmed rows
    /// from the request are there to find.
    /// </summary>
    private sealed class FakeDetection : IDetectionService
    {
        private static readonly DetectionPipeline Pipeline = new();

        public IReadOnlyList<DeclaredProcess>? Processes { get; set; }

        public IReadOnlyList<DeclaredDatastore>? Datastores { get; set; }

        public Task<ProjectDetection> DetectRepositoryAsync(string githubToken, string owner, string repo, string gitRef, CancellationToken ct)
        {
            var snapshot = SnapshotFixture.Repo($"{owner}/{repo}")
                .File("package.json", """{"name":"app","scripts":{"start":"node server.js"},"dependencies":{"express":"^4.19.0"}}""")
                .Path("package-lock.json")
                .File("Procfile", "web: node server.js\nworker: node worker.js\n")
                .Build();
            var result = Pipeline.Detect(snapshot, []);
            return Task.FromResult(new ProjectDetection(snapshot, result, null, result));
        }

        public Task<ProjectDetection> DetectAsync(Project project, string gitRef, CancellationToken ct)
        {
            if (Processes is null && Datastores is null)
                return Task.FromResult(new ProjectDetection(null, null, "not read in this test"));
            var result = new DetectionResult(gitRef, 14, [], [], [], [], [], false, [], Processes: Processes ?? [], Datastores: Datastores);
            return Task.FromResult(new ProjectDetection(null, result, null, result));
        }

        public Task<TargetDetection> DetectForTargetAsync(Project project, DeployTarget target, string gitRef, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}
