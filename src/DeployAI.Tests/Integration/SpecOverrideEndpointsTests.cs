using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using DeployAI.Api.Services.Detection;
using DeployAI.Core.Detection;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.Auth;
using DeployAI.Tests.Detection;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace DeployAI.Tests.Integration;

/// <summary>
/// <c>/api/projects/{id}/spec-overrides</c> through the real controller, binding, authentication and
/// database, with only detection faked (plan item 1.24).
/// </summary>
/// <remarks>
/// The settings save that replaced a target's config wholesale was a wiring bug — the request shape
/// was wrong, not the logic behind it — so the per-field endpoints are exercised over HTTP.
/// </remarks>
public sealed class SpecOverrideEndpointsTests : IClassFixture<DeployAIWebApplicationFactory>
{
    private readonly WebApplicationFactory<Program> _app;

    public SpecOverrideEndpointsTests(DeployAIWebApplicationFactory factory)
    {
        _app = factory.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.RemoveAll<IDetectionService>();
            services.AddScoped<IDetectionService, FakeDetection>();
        }));
    }

    /// <summary>
    /// Two first saves of one field at once used to answer 500 to the loser: both looked, both found
    /// nothing, both inserted, and the unique index refused the second (plan item 1.30). InMemory does
    /// not enforce unique indexes, so this host runs on SQLite, and both inserts are held until both
    /// requests have reached them so the race happens on every run rather than now and then.
    /// </summary>
    [Fact]
    public async Task TwoSimultaneousFirstSaves_OfOneField_BothSucceed_AndLeaveOneRow()
    {
        var connectionString = $"Data Source=file:specrace{Guid.NewGuid():N}?mode=memory&cache=shared";
        await using var keepAlive = new SqliteConnection(connectionString);
        await keepAlive.OpenAsync();
        var rendezvous = new InsertRendezvous();
        await using var app = _app.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.RemoveAll<DbContextOptions<DeployAIDbContext>>();
            services.AddDbContext<DeployAIDbContext>(o => DeployAIWebApplicationFactory.IgnoreOneProviderPerHost(
                o.UseSqlite(connectionString).AddInterceptors(rendezvous)));
        }));
        using (var scope = app.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<DeployAIDbContext>().Database.EnsureCreatedAsync();
        var (client, projectId, _) = await SeedAsync(app);

        var puts = await Task.WhenAll(
            client.PutAsJsonAsync($"/api/projects/{projectId}/spec-overrides", new { unitPath = "api", field = "port", value = "8080" }),
            client.PutAsJsonAsync($"/api/projects/{projectId}/spec-overrides", new { unitPath = "api", field = "port", value = "9090" }));

        Assert.All(puts, p => Assert.Equal(HttpStatusCode.OK, p.StatusCode));
        using var scope2 = app.Services.CreateScope();
        var row = Assert.Single(await scope2.ServiceProvider.GetRequiredService<DeployAIDbContext>()
            .SpecOverrides.AsNoTracking().Where(o => o.ProjectId == projectId).ToListAsync());
        Assert.Contains(row.Value, new[] { "8080", "9090" });
    }

    [Fact]
    public async Task Put_ThenGet_RoundTripsTheChoice_WithItsFingerprint()
    {
        var (client, projectId, userId) = await SeedAsync();

        var put = await client.PutAsJsonAsync($"/api/projects/{projectId}/spec-overrides",
            new { unitPath = "api", field = "port", value = "8080" });
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);

        var get = await client.GetAsync($"/api/projects/{projectId}/spec-overrides?ref=main");
        Assert.Equal(HttpStatusCode.OK, get.StatusCode);
        using var body = JsonDocument.Parse(await get.Content.ReadAsStringAsync());
        var item = Assert.Single(body.RootElement.GetProperty("overrides").EnumerateArray());
        Assert.Equal("api", item.GetProperty("unitPath").GetString());
        Assert.Equal("port", item.GetProperty("field").GetString());
        Assert.Equal("8080", item.GetProperty("value").GetString());
        Assert.Equal(userId.ToString(), item.GetProperty("setBy").GetString());
        Assert.False(item.GetProperty("repositoryChangedSinceChosen").GetBoolean());
        Assert.True(item.GetProperty("stillApplies").GetBoolean());
        Assert.Equal("UserSet", item.GetProperty("status").GetString());

        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
        var row = await db.SpecOverrides.AsNoTracking().SingleAsync(o => o.ProjectId == projectId);
        Assert.Equal(EvidenceFingerprint.Compute(FakeDetection.Raw.Deployables[0].Run.Port.Evidence), row.EvidenceFingerprint);
    }

    [Fact]
    public async Task AnotherUsersProject_IsNotFound_ForEveryVerb()
    {
        var (_, projectId, _) = await SeedAsync();
        var (otherClient, _, _) = await SeedAsync();

        var get = await otherClient.GetAsync($"/api/projects/{projectId}/spec-overrides");
        var put = await otherClient.PutAsJsonAsync($"/api/projects/{projectId}/spec-overrides",
            new { unitPath = "api", field = "port", value = "8080" });
        var delete = await otherClient.DeleteAsync($"/api/projects/{projectId}/spec-overrides?unitPath=api&field=port");

        Assert.Equal(HttpStatusCode.NotFound, get.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, put.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, delete.StatusCode);
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
        Assert.False(await db.SpecOverrides.AnyAsync(o => o.ProjectId == projectId));
    }

    [Fact]
    public async Task Delete_RemovesTheChoice()
    {
        var (client, projectId, _) = await SeedAsync();
        var put = await client.PutAsJsonAsync($"/api/projects/{projectId}/spec-overrides",
            new { unitPath = "api", field = "port", value = "8080" });
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);

        var delete = await client.DeleteAsync($"/api/projects/{projectId}/spec-overrides?unitPath=api&field=port");
        Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);

        var again = await client.DeleteAsync($"/api/projects/{projectId}/spec-overrides?unitPath=api&field=port");
        Assert.Equal(HttpStatusCode.NotFound, again.StatusCode);
        using var body = JsonDocument.Parse(await (await client.GetAsync($"/api/projects/{projectId}/spec-overrides")).Content.ReadAsStringAsync());
        Assert.Empty(body.RootElement.GetProperty("overrides").EnumerateArray());
    }

    /// <summary>
    /// Fixture 7, one Angular workspace with two applications, through the real pipeline: the choice is
    /// stored over HTTP and the project's next detection builds the application chosen (plan item 1.42).
    /// </summary>
    [Fact]
    public async Task PuttingAnAngularProject_ThenDetecting_BuildsTheChosenApplication()
    {
        var (client, projectId, _) = await SeedAsync(_app, FakeDetection.AngularRepo);

        var put = await client.PutAsJsonAsync($"/api/projects/{projectId}/spec-overrides",
            new { unitPath = "", field = "angularProject", value = "backoffice" });
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);

        using var scope = _app.Services.CreateScope();
        var project = await scope.ServiceProvider.GetRequiredService<DeployAIDbContext>().Projects.SingleAsync(p => p.Id == projectId);
        var detection = await scope.ServiceProvider.GetRequiredService<IDetectionService>().DetectAsync(project, "main", CancellationToken.None);
        var site = Assert.Single(detection.Result!.Deployables);
        Assert.Equal("dist/backoffice/browser", site.Build.OutputDirectory.Value);
        Assert.Equal(DetectionStatus.UserSet, site.Build.OutputDirectory.Status);
        Assert.Equal("npm exec -- ng build backoffice", site.Build.BuildCommand.Value);
        Assert.DoesNotContain(detection.Result.Ambiguities, a => a.Field == SpecOverrideFields.AngularProject);

        using var body = JsonDocument.Parse(await (await client.GetAsync($"/api/projects/{projectId}/spec-overrides")).Content.ReadAsStringAsync());
        var item = Assert.Single(body.RootElement.GetProperty("overrides").EnumerateArray());
        Assert.True(item.GetProperty("stillApplies").GetBoolean());
        Assert.False(item.GetProperty("repositoryChangedSinceChosen").GetBoolean());
    }

    [Fact]
    public async Task PuttingAnAngularProjectThatIsNotACandidate_IsABadRequest_NamingTheCandidates()
    {
        var (client, projectId, _) = await SeedAsync(_app, FakeDetection.AngularRepo);

        var put = await client.PutAsJsonAsync($"/api/projects/{projectId}/spec-overrides",
            new { unitPath = "", field = "angularProject", value = "shared" });

        Assert.Equal(HttpStatusCode.BadRequest, put.StatusCode);
        using var body = JsonDocument.Parse(await put.Content.ReadAsStringAsync());
        Assert.Equal("invalid_override", body.RootElement.GetProperty("error").GetProperty("code").GetString());
        Assert.Contains("storefront", body.RootElement.GetProperty("error").GetProperty("message").GetString());
    }

    [Fact]
    public async Task PuttingForAUnitDetectionDoesNotKnow_IsNotFound()
    {
        var (client, projectId, _) = await SeedAsync();

        var put = await client.PutAsJsonAsync($"/api/projects/{projectId}/spec-overrides",
            new { unitPath = "nowhere", field = "port", value = "8080" });

        Assert.Equal(HttpStatusCode.NotFound, put.StatusCode);
        using var body = JsonDocument.Parse(await put.Content.ReadAsStringAsync());
        Assert.Equal("unit_not_found", body.RootElement.GetProperty("error").GetProperty("code").GetString());
    }

    /// <summary>
    /// The settings panel (plan item 2.16) sends what the user typed. A health path without its slash
    /// is refused with the reason the panel shows under the field, and nothing is stored.
    /// </summary>
    [Fact]
    public async Task PuttingAHealthPathWithoutItsSlash_IsABadRequest_AndStoresNothing()
    {
        var (client, projectId, _) = await SeedAsync();

        var put = await client.PutAsJsonAsync($"/api/projects/{projectId}/spec-overrides",
            new { unitPath = "api", field = "healthPath", value = "healthz" });

        Assert.Equal(HttpStatusCode.BadRequest, put.StatusCode);
        using var body = JsonDocument.Parse(await put.Content.ReadAsStringAsync());
        Assert.Equal("invalid_override", body.RootElement.GetProperty("error").GetProperty("code").GetString());
        Assert.Contains("start it with /, like /healthz", body.RootElement.GetProperty("error").GetProperty("message").GetString());
        using var scope = _app.Services.CreateScope();
        Assert.False(await scope.ServiceProvider.GetRequiredService<DeployAIDbContext>().SpecOverrides.AnyAsync(o => o.ProjectId == projectId));
    }

    [Fact]
    public async Task PuttingAReleaseCommand_ThenGet_ListsIt_AndDeleteRemovesIt()
    {
        var (client, projectId, _) = await SeedAsync();

        var put = await client.PutAsJsonAsync($"/api/projects/{projectId}/spec-overrides",
            new { unitPath = "api", field = "releaseCommand", value = "npx prisma migrate deploy" });
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);

        using (var body = JsonDocument.Parse(await (await client.GetAsync($"/api/projects/{projectId}/spec-overrides")).Content.ReadAsStringAsync()))
        {
            var item = Assert.Single(body.RootElement.GetProperty("overrides").EnumerateArray());
            Assert.Equal("api", item.GetProperty("unitPath").GetString());
            Assert.Equal("releaseCommand", item.GetProperty("field").GetString());
            Assert.Equal("npx prisma migrate deploy", item.GetProperty("value").GetString());
            Assert.True(item.GetProperty("stillApplies").GetBoolean());
        }

        var delete = await client.DeleteAsync($"/api/projects/{projectId}/spec-overrides?unitPath=api&field=releaseCommand");
        Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);
        using var after = JsonDocument.Parse(await (await client.GetAsync($"/api/projects/{projectId}/spec-overrides")).Content.ReadAsStringAsync());
        Assert.Empty(after.RootElement.GetProperty("overrides").EnumerateArray());
    }

    /// <summary>
    /// Owner decision D-F over HTTP: changing a unit to a website clears the private kind the user set
    /// on its server, the PUT answers with why, and Settings' services list carries the same words.
    /// </summary>
    [Fact]
    public async Task PuttingTheRoleWebsite_ClearsAPrivateKind_AndSettingsSaysSo()
    {
        var (client, projectId, _) = await SeedAsync();
        var serviceId = await AddPrivateServiceAsync(projectId);

        var put = await client.PutAsJsonAsync($"/api/projects/{projectId}/spec-overrides",
            new { unitPath = "api", field = "role", value = "website" });

        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        string notice;
        using (var body = JsonDocument.Parse(await put.Content.ReadAsStringAsync()))
            notice = body.RootElement.GetProperty("notice").GetString()!;
        Assert.Contains("private", notice);

        using var services = JsonDocument.Parse(await (await client.GetAsync($"/api/projects/{projectId}/app-services")).Content.ReadAsStringAsync());
        var api = services.RootElement.GetProperty("services").EnumerateArray().Single(s => s.GetProperty("id").GetString() == serviceId.ToString());
        Assert.Equal(notice, api.GetProperty("kindNotice").GetString());
        Assert.Equal("detected", api.GetProperty("kindSetBy").GetString());
    }

    [Fact]
    public async Task PuttingTheRoleServer_KeepsAPrivateKind_AndSaysNothing()
    {
        var (client, projectId, _) = await SeedAsync();
        var serviceId = await AddPrivateServiceAsync(projectId);

        var put = await client.PutAsJsonAsync($"/api/projects/{projectId}/spec-overrides",
            new { unitPath = "api", field = "role", value = "server" });

        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        using (var body = JsonDocument.Parse(await put.Content.ReadAsStringAsync()))
            Assert.Equal(JsonValueKind.Null, body.RootElement.GetProperty("notice").ValueKind);
        using var scope = _app.Services.CreateScope();
        var stored = await scope.ServiceProvider.GetRequiredService<DeployAIDbContext>().Services.AsNoTracking().SingleAsync(s => s.Id == serviceId);
        Assert.Equal("private", stored.UserKind);
        Assert.Null(stored.KindNotice);
    }

    private async Task<Guid> AddPrivateServiceAsync(Guid projectId)
    {
        var id = Guid.NewGuid();
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
        db.Services.Add(new Service
        {
            Id = id,
            ProjectId = projectId,
            Name = "api",
            Kind = "private",
            UserKind = "private",
            UnitPath = "api",
            Origin = Service.Origins.Target,
            ConfirmedAt = DateTimeOffset.UtcNow,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();
        return id;
    }

    private Task<(HttpClient Client, Guid ProjectId, Guid UserId)> SeedAsync() => SeedAsync(_app);

    private static async Task<(HttpClient Client, Guid ProjectId, Guid UserId)> SeedAsync(
        WebApplicationFactory<Program> app, string repository = "acme/shop")
    {
        var userId = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        using (var scope = app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DeployAIDbContext>();
            db.Users.Add(new User
            {
                Id = userId,
                GitHubId = Random.Shared.NextInt64(1, long.MaxValue),
                GitHubLogin = $"user-{userId:N}",
                GitHubTokenEncrypted = [1, 2, 3],
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            });
            db.Projects.Add(new Project
            {
                Id = projectId,
                UserId = userId,
                Name = "Shop",
                GitHubRepoFullName = repository,
                DefaultBranch = "main",
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        string accessToken;
        using (var scope = app.Services.CreateScope())
        {
            accessToken = scope.ServiceProvider.GetRequiredService<IJwtTokenService>()
                .CreateTokenPair(userId, $"user-{userId:N}").AccessToken;
        }

        var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return (client, projectId, userId);
    }

    /// <summary>
    /// Holds the first two spec-override inserts until both have arrived, so two requests that each
    /// looked and found nothing are guaranteed to insert together. Later saves pass straight through.
    /// </summary>
    private sealed class InsertRendezvous : SaveChangesInterceptor
    {
        private readonly TaskCompletionSource _both = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _arrived;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var inserting = eventData.Context!.ChangeTracker.Entries<ProjectSpecOverride>().Any(e => e.State == EntityState.Added);
            if (inserting)
            {
                var arrived = Interlocked.Increment(ref _arrived);
                if (arrived == 2)
                    _both.TrySetResult();
                if (arrived <= 2)
                    await _both.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            }

            return result;
        }
    }

    /// <summary>
    /// Behaves as <see cref="DetectionService"/> does for one fixed repository: the raw result with the
    /// project's stored overrides applied on the way out.
    /// </summary>
    private sealed class FakeDetection(DeployAIDbContext db) : IDetectionService
    {
        /// <summary>The repository detected by the real pipeline, as fixture 7.</summary>
        public const string AngularRepo = "acme/angular";

        private static readonly DetectionResult AngularRaw =
            new DeployAI.Infrastructure.Detection.DetectionPipeline().Detect(NodeFrameworkDetectorTests.Fixture7(), []);

        private static Evidence Ev(string path, string fact) => new(path, fact, "test", EvidenceTiers.OwnManifest);

        public static DetectionResult Raw { get; } = new(
            SnapshotFixture.DefaultSha,
            PipelineVersion: 1,
            Workspaces: [],
            Units: [new Unit("api", "api", Ecosystem.Node, "api/package.json", null, UnitKind.Application, [], false, true)],
            Deployables:
            [
                new DeployableUnit(
                    "api",
                    UnitRole.Server,
                    DetectedValue<string>.Detected("express", 0.9, Ev("api/package.json", "depends on express@4")),
                    DetectedValue<string>.Defaulted("20", "no engines field"),
                    new DetectedBuild(
                        DetectedValue<Builder>.Detected(Builder.Static, 0.9, Ev("api/package.json", "node")),
                        DetectedValue<string>.Detected("api", 0.8, Ev("api/package.json", "app root")),
                        DetectedValue<string>.Detected("api", 0.8, Ev("api/package.json", "app root")),
                        DetectedValue<string>.Detected("npm ci", 0.8, Ev("api/package-lock.json", "npm lockfile")),
                        DetectedValue<string>.Detected("npm run build", 0.8, Ev("api/package.json", "scripts.build")),
                        DetectedValue<string>.NotApplicable("a server has no static output"),
                        DetectedValue<string>.NotApplicable("no Dockerfile")),
                    new DetectedRun(
                        DetectedValue<string>.Detected("node server.js", 0.8, Ev("api/package.json", "scripts.start")),
                        DetectedValue<int>.Detected(3000, 0.8, Ev("api/server.js", "listen(3000)")),
                        DetectedValue<string>.Defaulted("/", "no health route found")),
                    0.9),
            ],
            Ambiguities: [],
            OverridesApplied: [],
            IsInconclusive: false,
            InconclusiveReasons: []);

        public async Task<ProjectDetection> DetectAsync(Project project, string gitRef, CancellationToken ct)
        {
            var overrides = await db.SpecOverrides.AsNoTracking()
                .Where(o => o.ProjectId == project.Id)
                .Select(o => new SpecOverride(o.UnitPath, o.Field, o.Value, o.EvidenceFingerprint, o.SetBy, o.SetAt))
                .ToListAsync(ct);
            var raw = project.GitHubRepoFullName == AngularRepo ? AngularRaw : Raw;
            return new ProjectDetection(null, DetectionOverrides.Apply(raw, overrides), null, raw);
        }

        public Task<TargetDetection> DetectForTargetAsync(Project project, DeployTarget target, string gitRef, CancellationToken ct) =>
            throw new NotSupportedException("The spec-override endpoints detect per project, not per target.");

        public Task<ProjectDetection> DetectRepositoryAsync(string githubToken, string owner, string repo, string gitRef, CancellationToken ct) =>
            throw new NotSupportedException("The spec-override endpoints detect for a project that exists.");
    }
}
