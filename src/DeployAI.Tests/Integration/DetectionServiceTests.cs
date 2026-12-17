using System.Data.Common;
using DeployAI.Api.Services.Detection;
using DeployAI.Core.Deployments;
using DeployAI.Core.Detection;
using DeployAI.Core.Exceptions;
using DeployAI.Core.Security;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.Detection;
using DeployAI.Infrastructure.GitHub;
using DeployAI.Tests.Detection;
using DeployAI.Tests.Services;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using RichardSzalay.MockHttp;

namespace DeployAI.Tests.Integration;

/// <summary>
/// The one entry point deploy-time consumers call for detection (plan item 1.14): a project's
/// detection at a ref, with its overrides, over the real snapshot store and a relational database,
/// with only GitHub and the pipeline faked.
/// </summary>
/// <remarks>
/// <para>
/// The cache holds only the override-free result, because it is keyed by <c>(repo, sha, version)</c>
/// and shared by every project on the repository; a result shaped by one project's choices, stored
/// there, would be served to the next project as what the repository says.
/// </para>
/// <para>
/// The unit binding runs on every deploy so targets created before it existed get bound too: an
/// operation that runs only at creation never reaches the resources that already exist.
/// </para>
/// </remarks>
public class DetectionServiceTests : IAsyncLifetime
{
    private const string Sha = SnapshotFixture.DefaultSha;
    private const string Token = "gh-token";
    private static readonly Guid UserId = Guid.NewGuid();

    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly CountingTargetUpdates _updates = new();
    private readonly FakeSnapshotSource _source = new();
    private readonly FakePipeline _pipeline = new();

    public async Task InitializeAsync()
    {
        await _connection.OpenAsync();
        await using var db = NewContext();
        await db.Database.EnsureCreatedAsync();

        db.Users.Add(new User
        {
            Id = UserId,
            GitHubId = 1,
            GitHubLogin = "tester",
            GitHubTokenEncrypted = [1, 2, 3],
            CreatedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();

        // The snapshot source caches the snapshot row; the detection result is cached beside it.
        await Store().SaveAsync(_source.Snapshot, CancellationToken.None);
    }

    public async Task DisposeAsync() => await _connection.DisposeAsync();

    // ---- the raw result and its cache ----------------------------------------------------------

    [Fact]
    public async Task ACacheMiss_SavesTheRawResultOnce_AndTheNextDeployHitsTheCache()
    {
        var project = await SeedProjectAsync();

        var first = await NewService().DetectAsync(project, Sha, CancellationToken.None);
        var second = await NewService().DetectAsync(project, Sha, CancellationToken.None);

        Assert.Null(first.FailureReason);
        Assert.NotNull(first.Result);
        Assert.Equal(1, _pipeline.Calls);
        Assert.Equal(first.Result!.Deployables.Select(d => d.AppRoot), second.Result!.Deployables.Select(d => d.AppRoot));
        Assert.NotNull(await Store().FindDetectionAsync("acme", "shop", Sha, _pipeline.Version, CancellationToken.None));

        // Detection proper never sees overrides; only Detect(snapshot, []) is cached.
        Assert.All(_pipeline.OverridesSeen, o => Assert.Empty(o));
    }

    [Fact]
    public async Task OneScope_DetectsOnce_ForTheOrchestratorAndTheProvisioner()
    {
        var project = await SeedProjectAsync();
        var service = NewService();

        await service.DetectAsync(project, Sha, CancellationToken.None);
        await service.DetectForTargetAsync(project, project.DeployTargets.First(), Sha, CancellationToken.None);

        Assert.Single(_source.Requests);
    }

    [Fact]
    public async Task Overrides_AreAppliedToTheReturnedResult_AndNeverToTheStoredOne()
    {
        var project = await SeedProjectAsync();
        await using (var db = NewContext())
        {
            db.SpecOverrides.Add(new ProjectSpecOverride
            {
                Id = Guid.NewGuid(),
                ProjectId = project.Id,
                UnitPath = "web",
                Field = SpecOverrideFields.Port,
                Value = "8080",
                EvidenceFingerprint = "",
                SetBy = "user",
                SetAt = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        var detection = await NewService().DetectAsync(project, Sha, CancellationToken.None);

        var applied = Assert.Single(detection.Result!.OverridesApplied);
        Assert.Equal(SpecOverrideFields.Port, applied.Field);
        Assert.Equal(8080, detection.Result.Deployables.Single(d => d.AppRoot == "web").Run.Port.Value);

        // The raw result travels alongside, untouched: a choice is fingerprinted against what the
        // repository says, not against what the project's other choices made of it.
        Assert.NotNull(detection.RawResult);
        Assert.Empty(detection.RawResult!.OverridesApplied);
        Assert.Equal(3000, detection.RawResult.Deployables.Single(d => d.AppRoot == "web").Run.Port.Value);

        var stored = await Store().FindDetectionAsync("acme", "shop", Sha, _pipeline.Version, CancellationToken.None);
        Assert.NotNull(stored);
        Assert.Empty(stored!.OverridesApplied);
        Assert.Equal(3000, stored.Deployables.Single(d => d.AppRoot == "web").Run.Port.Value);
    }

    [Fact]
    public async Task TheGitRef_IsPassedThroughUnchanged_WithTheOwnersToken()
    {
        var project = await SeedProjectAsync();

        await NewService().DetectAsync(project, Sha, CancellationToken.None);

        var request = Assert.Single(_source.Requests);
        Assert.Equal(Sha, request.GitRef);
        Assert.Equal("acme", request.Owner);
        Assert.Equal("shop", request.Repo);
        Assert.Equal(Token, request.AccessToken);
    }

    // ---- could not look -------------------------------------------------------------------------

    [Fact]
    public async Task AccessDenied_IsAFailureReason_NotAThrow()
    {
        var project = await SeedProjectAsync(stored: "web");
        _source.Throw = new DeployAIException(GitHubErrorCodes.AccessDenied, "DeployAt can't access this repository.");

        var detection = await NewService().DetectAsync(project, Sha, CancellationToken.None);
        var forTarget = await NewService().DetectForTargetAsync(project, project.DeployTargets.First(), Sha, CancellationToken.None);

        Assert.Null(detection.Result);
        Assert.NotNull(detection.FailureReason);
        Assert.Contains(Sha, detection.FailureReason);
        Assert.Contains("DeployAt can't access this repository.", detection.FailureReason);

        Assert.Null(forTarget.Unit);
        Assert.False(forTarget.BindingChanged);
        Assert.NotNull(forTarget.Reason);
        Assert.Equal(0, _updates.Count);
        Assert.Equal("web", await StoredUnitPathAsync(project.DeployTargets.First().Id));
    }

    [Fact]
    public async Task AnHttpFailure_IsAFailureReason_NotAThrow()
    {
        var project = await SeedProjectAsync();
        _source.Throw = new HttpRequestException("connection reset");

        var detection = await NewService().DetectAsync(project, Sha, CancellationToken.None);

        Assert.Null(detection.Result);
        Assert.Contains("connection reset", detection.FailureReason);
    }

    [Fact]
    public async Task Cancellation_Propagates()
    {
        var project = await SeedProjectAsync();
        _source.Throw = new OperationCanceledException();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => NewService().DetectAsync(project, Sha, CancellationToken.None));
    }

    // ---- the persisted unit reference -----------------------------------------------------------

    [Fact]
    public async Task TheBinding_IsPersisted_AndASecondDeployWritesNothing()
    {
        var project = await SeedProjectAsync();
        var target = project.DeployTargets.First();

        var first = await NewService().DetectForTargetAsync(project, target, Sha, CancellationToken.None);

        Assert.Equal("web", first.Unit?.AppRoot);
        Assert.True(first.BindingChanged);
        Assert.Equal("web", await StoredUnitPathAsync(target.Id));
        Assert.Equal("web", DeployTargetConfig.Parse(target.ConfigJson).DetectionUnitPath);
        Assert.Equal(1, _updates.Count);

        // The next deploy, in a fresh scope, reads the target as it is now stored.
        var reloaded = await LoadProjectAsync(project.Id);
        var second = await NewService().DetectForTargetAsync(reloaded, reloaded.DeployTargets.First(), Sha, CancellationToken.None);

        Assert.Equal("web", second.Unit?.AppRoot);
        Assert.False(second.BindingChanged);
        Assert.Equal(1, _updates.Count);
    }

    [Fact]
    public async Task AnExistingTarget_KeepsItsOtherSettings_WhenItIsBound()
    {
        var project = await SeedProjectAsync(extraJson: ""","customDomain":"app.example.com","coolifyGitBranch":"main" """);
        var target = project.DeployTargets.First();

        await NewService().DetectForTargetAsync(project, target, Sha, CancellationToken.None);

        await using var db = NewContext();
        var json = (await db.DeployTargets.AsNoTracking().SingleAsync(t => t.Id == target.Id)).ConfigJson;
        Assert.Contains("app.example.com", json);
        Assert.Contains("coolifyGitBranch", json);
        Assert.Equal("client", DeployTargetConfig.Parse(json).RootDirectory);
    }

    [Fact]
    public async Task AnInconclusiveRun_NeverClearsAStoredBinding()
    {
        var project = await SeedProjectAsync(stored: "old/web");
        _pipeline.Produce = snapshot => DetectionUnitBindingTests.Result(
                DetectionUnitBindingTests.Deployable("frontend", UnitRole.Website)) with
        {
            CommitSha = snapshot.CommitSha,
            PipelineVersion = _pipeline.Version,
            IsInconclusive = true,
            InconclusiveReasons = ["the tree listing was truncated"],
        };

        var detection = await NewService().DetectForTargetAsync(project, project.DeployTargets.First(), Sha, CancellationToken.None);

        Assert.Null(detection.Unit);
        Assert.False(detection.BindingChanged);
        Assert.NotNull(detection.Reason);
        Assert.Equal(0, _updates.Count);
        Assert.Equal("old/web", await StoredUnitPathAsync(project.DeployTargets.First().Id));
    }

    // ---- a repository no project exists for yet (plan item 1.27) --------------------------------

    [Fact]
    public async Task DetectRepository_ReadsGitHubWithTheGivenToken_AndCachesTheRawResult()
    {
        var github = new MockHttpMessageHandler();
        var commits = github.When(HttpMethod.Get, "https://api.github.com/repos/acme/fresh/commits/main")
            .WithHeaders("Authorization", "Bearer wizard-token")
            .Respond("application/vnd.github.sha", Sha);
        var tree = github.When(HttpMethod.Get, $"https://api.github.com/repos/acme/fresh/git/trees/{Sha}")
            .WithExactQueryString("recursive=1")
            .Respond("application/json", $$"""
                {"sha":"{{Sha}}","truncated":false,"tree":[{"path":"README.md","mode":"100644","type":"blob","sha":"b1","size":12}]}
                """);
        var anythingElse = github.When("*").Respond(System.Net.HttpStatusCode.InternalServerError);
        // As the application wires it: the snapshot cache in front of the GitHub reader.
        var reader = new GitHubTreeReader(github.ToHttpClient());
        var source = new CachingRepositorySnapshotSource(
            new RepositorySnapshotService(reader), reader, Store(), NullLogger<CachingRepositorySnapshotSource>.Instance);

        var first = await NewService(source).DetectRepositoryAsync("wizard-token", "acme", "fresh", "main", CancellationToken.None);
        var second = await NewService(source).DetectRepositoryAsync("wizard-token", "acme", "fresh", "main", CancellationToken.None);

        Assert.Null(first.FailureReason);
        Assert.NotNull(first.Snapshot);
        Assert.NotNull(first.Result);
        Assert.Equal(Sha, first.Result!.CommitSha);
        // No project, so no overrides: what is returned is what the repository says on its own.
        Assert.Same(first.Result, first.RawResult);
        Assert.Empty(first.Result.OverridesApplied);
        Assert.Equal(0, github.GetMatchCount(anythingElse));
        // The ref is resolved each time (a branch moves); the tree at its commit is read once.
        Assert.Equal(2, github.GetMatchCount(commits));
        Assert.Equal(1, github.GetMatchCount(tree));

        // The second wizard run is served from the store deploys use; detection proper ran once.
        Assert.Equal(1, _pipeline.Calls);
        Assert.NotNull(await Store().FindDetectionAsync("acme", "fresh", Sha, _pipeline.Version, CancellationToken.None));
        Assert.Equal(first.Result.Deployables.Select(d => d.AppRoot), second.Result!.Deployables.Select(d => d.AppRoot));
    }

    [Fact]
    public async Task DetectRepository_ARepositoryGitHubAnswers404For_IsAFailureReason_NotAThrow()
    {
        var github = new MockHttpMessageHandler();
        github.When(HttpMethod.Get, "https://api.github.com/repos/acme/gone/commits/main")
            .Respond(System.Net.HttpStatusCode.NotFound, "application/json", """{"message":"Not Found"}""");
        var source = new RepositorySnapshotService(new GitHubTreeReader(github.ToHttpClient()));

        var detection = await NewService(source).DetectRepositoryAsync("wizard-token", "acme", "gone", "main", CancellationToken.None);

        Assert.Null(detection.Snapshot);
        Assert.Null(detection.Result);
        Assert.NotNull(detection.FailureReason);
        Assert.Contains("main", detection.FailureReason);
        Assert.Equal(0, _pipeline.Calls);
    }

    // ---- plumbing -------------------------------------------------------------------------------

    private DbContextOptions<DeployAIDbContext> Options(params IInterceptor[] interceptors) =>
        new DbContextOptionsBuilder<DeployAIDbContext>().UseSqlite(_connection).AddInterceptors(interceptors).Options;

    private DeployAIDbContext NewContext() => new(Options());

    private EfRepositorySnapshotStore Store() => new(Options(), NullLogger<EfRepositorySnapshotStore>.Instance);

    /// <summary>A service as one Hangfire job's scope would build it.</summary>
    private DetectionService NewService() => NewService(_source);

    private DetectionService NewService(IRepositorySnapshotSource source)
    {
        var encryption = new Mock<IEncryptionService>();
        encryption.Setup(e => e.Decrypt(It.IsAny<byte[]>())).Returns(Token);
        return new DetectionService(
            new DeployAIDbContext(Options(_updates)),
            encryption.Object,
            source,
            Store(),
            _pipeline,
            NullLogger<DetectionService>.Instance);
    }

    /// <summary>A project on <c>acme/shop</c> with one Coolify website target at <c>client</c>.</summary>
    private async Task<Project> SeedProjectAsync(string? stored = null, string extraJson = "")
    {
        var project = new Project
        {
            Id = Guid.NewGuid(),
            UserId = UserId,
            Name = "Shop",
            GitHubRepoFullName = "acme/shop",
            DefaultBranch = "main",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        };
        var credential = new ProviderCredential
        {
            Id = Guid.NewGuid(),
            UserId = UserId,
            ProviderName = "coolify",
            Kind = CredentialKind.Deployment,
            TokenEncrypted = [1],
            CreatedAt = DateTimeOffset.UtcNow,
        };
        var storedJson = stored is null ? "" : $""","detectionUnitPath":"{stored}" """;
        project.DeployTargets.Add(new DeployTarget
        {
            Id = Guid.NewGuid(),
            ProjectId = project.Id,
            CredentialId = credential.Id,
            ProviderName = "coolify",
            ProviderProjectId = "app-uuid",
            ConfigJson = """{"role":"website","rootDirectory":"client" """ + storedJson + extraJson + "}",
            CreatedAt = DateTimeOffset.UtcNow,
        });

        await using var db = NewContext();
        db.ProviderCredentials.Add(credential);
        db.Projects.Add(project);
        await db.SaveChangesAsync();
        return await LoadProjectAsync(project.Id);
    }

    private async Task<Project> LoadProjectAsync(Guid id)
    {
        await using var db = NewContext();
        return await db.Projects.AsNoTracking()
            .Include(p => p.DeployTargets)
            .SingleAsync(p => p.Id == id);
    }

    private async Task<string?> StoredUnitPathAsync(Guid targetId)
    {
        await using var db = NewContext();
        var target = await db.DeployTargets.AsNoTracking().SingleAsync(t => t.Id == targetId);
        return DeployTargetConfig.Parse(target.ConfigJson).DetectionUnitPath;
    }

    private sealed class FakeSnapshotSource : IRepositorySnapshotSource
    {
        public RepositorySnapshot Snapshot { get; } = SnapshotFixture.Repo("acme/shop")
            .At(Sha)
            .File("web/package.json", """{"name":"web"}""")
            .File("api/package.json", """{"name":"api"}""")
            .Build();

        public List<RepositorySnapshotRequest> Requests { get; } = [];

        public Exception? Throw { get; set; }

        public Task<RepositorySnapshot> GetAsync(RepositorySnapshotRequest request, CancellationToken ct)
        {
            Requests.Add(request);
            if (Throw is not null)
                throw Throw;
            return Task.FromResult(Snapshot with { RequestedRef = request.GitRef });
        }
    }

    /// <summary>
    /// Honours the pipeline contract: detection proper, then the overrides through
    /// <see cref="DetectionOverrides.Apply"/>.
    /// </summary>
    private sealed class FakePipeline : IDetectionPipeline
    {
        public int Version => 7;

        public int Calls { get; private set; }

        public List<IReadOnlyList<SpecOverride>> OverridesSeen { get; } = [];

        public Func<RepositorySnapshot, DetectionResult>? Produce { get; set; }

        public DetectionResult Detect(RepositorySnapshot snapshot, IReadOnlyList<SpecOverride> overrides)
        {
            Calls++;
            OverridesSeen.Add(overrides);
            var raw = Produce?.Invoke(snapshot)
                ?? DetectionUnitBindingTests.Result(
                    DetectionUnitBindingTests.Deployable("web", UnitRole.Website),
                    DetectionUnitBindingTests.Deployable("api", UnitRole.Server)) with
                {
                    CommitSha = snapshot.CommitSha,
                    PipelineVersion = Version,
                };
            return DetectionOverrides.Apply(raw, overrides);
        }
    }

    /// <summary>Counts writes to <c>deploy_targets</c>: the binding must write only when it changed.</summary>
    private sealed class CountingTargetUpdates : DbCommandInterceptor
    {
        private int _count;

        public int Count => _count;

        public override InterceptionResult<int> NonQueryExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
        {
            Record(command);
            return base.NonQueryExecuting(command, eventData, result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Record(command);
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
        {
            Record(command);
            return base.ReaderExecuting(command, eventData, result);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Record(command);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        private void Record(DbCommand command)
        {
            if (command.CommandText.Contains("UPDATE", StringComparison.OrdinalIgnoreCase)
                && command.CommandText.Contains("deploy_targets", StringComparison.OrdinalIgnoreCase))
                Interlocked.Increment(ref _count);
        }
    }
}

/// <summary>
/// <see cref="IDetectionService"/> as the application wires it, with the real container and the real
/// pipeline (the fake is only a fallback, added with TryAdd). The derived factory is disposed here:
/// an extra host left running until class cleanup made other integration classes' teardown flaky.
/// </summary>
public class DetectionServiceWiringTests : IClassFixture<DeployAIWebApplicationFactory>
{
    private readonly DeployAIWebApplicationFactory _factory;

    public DetectionServiceWiringTests(DeployAIWebApplicationFactory factory) => _factory = factory;

    [Fact]
    public void DetectionService_ResolvesScoped_WithEveryDependencyItNeeds()
    {
        using var app = _factory.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.TryAddSingleton<IDetectionPipeline>(new Mock<IDetectionPipeline>().Object);
        }));

        using var scope = app.Services.CreateScope();
        var first = scope.ServiceProvider.GetRequiredService<IDetectionService>();
        var again = scope.ServiceProvider.GetRequiredService<IDetectionService>();
        using var other = app.Services.CreateScope();

        Assert.IsType<DetectionService>(first);
        Assert.Same(first, again);
        Assert.NotSame(first, other.ServiceProvider.GetRequiredService<IDetectionService>());
    }
}
