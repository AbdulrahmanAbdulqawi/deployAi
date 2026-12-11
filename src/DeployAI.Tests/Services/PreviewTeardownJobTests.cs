using System.Net;
using System.Text;
using System.Text.Json;
using DeployAI.Api.Services;
using DeployAI.Core.AppSpec;
using DeployAI.Core.Providers;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Providers.Coolify;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using RichardSzalay.MockHttp;

namespace DeployAI.Tests.Services;

/// <summary>
/// Plan item 5.7: a preview is torn down when it is due, by deleting everything Coolify lists in its
/// environment — including things DeployAt never recorded — and is only believed gone when a fresh listing
/// shows nothing left. Production and staging are never touched, whatever their expiry says.
/// </summary>
/// <remarks>
/// The Coolify side is a small stateful fake behind the real <see cref="CoolifyProvider"/>, so each test
/// asserts what was actually sent over HTTP (and with which cleanup flags), not what a mock was told.
/// </remarks>
public class PreviewTeardownJobTests : IAsyncLifetime
{
    private const string InstanceUrl = "https://coolify.example.com";
    private const string CoolifyProjectUuid = "proj-uuid";

    private static readonly DateTimeOffset Now = new(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);

    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly FakeCoolify _coolify = new();
    private readonly HashSet<Guid> _brokenCredentials = [];
    private DeployAIDbContext _db = null!;
    private Guid _userId;

    public async Task InitializeAsync()
    {
        await _connection.OpenAsync();
        _db = NewContext();
        await _db.Database.EnsureCreatedAsync();
        _userId = Guid.NewGuid();
        _db.Users.Add(new User
        {
            Id = _userId,
            GitHubId = 1,
            GitHubLogin = "tester",
            GitHubTokenEncrypted = [1],
            CreatedAt = Now,
        });
        await _db.SaveChangesAsync();
    }

    public async Task DisposeAsync()
    {
        await _db.DisposeAsync();
        await _connection.DisposeAsync();
    }

    [Fact]
    public async Task RunAsync_TearsDownADuePreviewAndLeavesOneThatIsNotDueYet()
    {
        var project = await SeedProjectAsync();
        var due = await SeedPreviewAsync(project, 12, expiresAt: Now.AddMinutes(-1));
        var notDue = await SeedPreviewAsync(project, 13, expiresAt: Now.AddDays(1));
        _coolify.AddEnvironment(12, "pr-12");
        _coolify.AddEnvironment(13, "pr-13");
        _coolify.AddResource("applications", "app-12", "web-pr-12", environmentId: 12);
        _coolify.AddResource("applications", "app-13", "web-pr-13", environmentId: 13);

        await NewJob().RunAsync(CancellationToken.None);

        await using var read = NewContext();
        var dueRow = await read.Environments.SingleAsync(e => e.Id == due.Id);
        var notDueRow = await read.Environments.SingleAsync(e => e.Id == notDue.Id);
        Assert.NotNull(dueRow.RemovedAt);
        Assert.Equal("removed", dueRow.State);
        Assert.Null(notDueRow.RemovedAt);
        Assert.Equal("active", notDueRow.State);
        Assert.DoesNotContain(_coolify.Requests, r => r.Contains("app-13") || r.Contains("pr-13"));
        Assert.True(_coolify.HasEnvironment("pr-13"));
    }

    [Fact]
    public async Task ProductionAndStagingAreNeverTornDown_WhateverTheirExpiry()
    {
        var project = await SeedProjectAsync();
        var production = await SeedEnvironmentAsync(project, "production", EnvironmentKindValues.Production, null, "production", Now.AddDays(-30));
        var staging = await SeedEnvironmentAsync(project, "staging", EnvironmentKindValues.Staging, null, "staging", Now.AddDays(-30));
        var preview = await SeedPreviewAsync(project, 7, expiresAt: Now.AddMinutes(-5));
        _coolify.AddEnvironment(1, "production");
        _coolify.AddEnvironment(2, "staging");
        _coolify.AddEnvironment(7, "pr-7");
        _coolify.AddResource("applications", "app-prod", "web", environmentId: 1);
        _coolify.AddResource("databases", "db-staging", "postgres", environmentId: 2);

        var job = NewJob();
        await job.RunAsync(CancellationToken.None);
        await job.RunForEnvironmentAsync(production.Id, CancellationToken.None);
        await job.RunForEnvironmentAsync(staging.Id, CancellationToken.None);

        await using var read = NewContext();
        Assert.Null((await read.Environments.SingleAsync(e => e.Id == production.Id)).RemovedAt);
        Assert.Null((await read.Environments.SingleAsync(e => e.Id == staging.Id)).RemovedAt);
        Assert.NotNull((await read.Environments.SingleAsync(e => e.Id == preview.Id)).RemovedAt);
        Assert.DoesNotContain(_coolify.Requests, r => r.StartsWith("DELETE") && (r.Contains("app-prod") || r.Contains("db-staging") || r.EndsWith("/production") || r.EndsWith("/staging")));
        Assert.True(_coolify.HasEnvironment("production"));
        Assert.True(_coolify.HasEnvironment("staging"));
    }

    [Fact]
    public async Task Teardown_ForgetsThePreviewsOwnDatastores_AndKeepsProductions()
    {
        // Plan item 5.5: a preview's database is recorded as a datastore row of the preview environment. Coolify
        // deletes the database with the environment; a row left behind would name a database that is gone.
        var project = await SeedProjectAsync();
        var preview = await SeedPreviewAsync(project, 42, expiresAt: Now.AddHours(-1));
        await SeedTargetAsync(project, preview, "app-recorded");
        _db.Datastores.Add(new Datastore
        {
            Id = Guid.NewGuid(), ProjectId = project.Project.Id, Name = "postgres", Engine = "postgres", CreatedAt = Now, UpdatedAt = Now
        });
        _db.Datastores.Add(new Datastore
        {
            Id = Guid.NewGuid(), ProjectId = project.Project.Id, EnvironmentId = preview.Id, Name = "pr-42:postgres", Engine = "postgres",
            CreatedAt = Now, UpdatedAt = Now
        });
        await _db.SaveChangesAsync();
        _coolify.AddEnvironment(42, "pr-42");
        _coolify.AddResource("applications", "app-recorded", "web-pr-42", environmentId: 42);
        _coolify.AddResource("databases", "db-pr-42", "pr-42-postgres", environmentId: 42);

        await NewJob().RunForEnvironmentAsync(preview.Id, CancellationToken.None);

        await using var read = NewContext();
        Assert.Equal(["postgres"], await read.Datastores.IgnoreQueryFilters().Where(d => d.ProjectId == project.Project.Id).Select(d => d.Name).ToListAsync());
    }

    [Fact]
    public async Task Teardown_DeletesEverythingListedInTheEnvironment_IncludingWhatDeployAtNeverRecorded()
    {
        var project = await SeedProjectAsync();
        var preview = await SeedPreviewAsync(project, 42, expiresAt: Now.AddHours(-1));
        var target = await SeedTargetAsync(project, preview, "app-recorded");
        _coolify.AddEnvironment(42, "pr-42");
        _coolify.AddEnvironment(1, "production");
        _coolify.AddResource("applications", "app-recorded", "web-pr-42", environmentId: 42);
        _coolify.AddResource("applications", "app-stray", "made-by-hand", environmentId: 42);
        _coolify.AddResource("databases", "db-pr-42", "postgres-pr-42", environmentId: 42);
        _coolify.AddResource("services", "svc-pr-42", "redis-pr-42", environmentId: 42);
        _coolify.AddResource("applications", "app-prod", "web", environmentId: 1);

        await NewJob().RunForEnvironmentAsync(preview.Id, CancellationToken.None);

        var deletes = _coolify.Requests.Where(r => r.StartsWith("DELETE")).ToList();
        foreach (var path in new[] { "applications/app-recorded", "applications/app-stray", "databases/db-pr-42", "services/svc-pr-42" })
        {
            var delete = Assert.Single(deletes, r => r.Contains(path));
            Assert.Contains("delete_volumes=true", delete);
        }

        Assert.Contains(deletes, r => r.Contains("projects/proj-uuid/environments/pr-42"));
        Assert.DoesNotContain(deletes, r => r.Contains("app-prod"));
        Assert.False(_coolify.HasEnvironment("pr-42"));

        await using var read = NewContext();
        var row = await read.Environments.SingleAsync(e => e.Id == preview.Id);
        Assert.NotNull(row.RemovedAt);
        Assert.Equal("removed", row.State);
        Assert.Contains("made-by-hand", row.TeardownNote);

        // Soft-removed (D-G): hidden from live queries, but the row and its history stay.
        Assert.False(await read.DeployTargets.AnyAsync(t => t.Id == target.Id));
        var kept = await read.DeployTargets.IgnoreQueryFilters().SingleAsync(t => t.Id == target.Id);
        Assert.NotNull(kept.RemovedAt);
    }

    [Fact]
    public async Task Teardown_LeavesTheStateAlone_AndNamesWhatIsLeft_WhenTheListingStillShowsSomething()
    {
        var project = await SeedProjectAsync();
        var preview = await SeedPreviewAsync(project, 5, expiresAt: Now.AddHours(-1));
        var target = await SeedTargetAsync(project, preview, "app-5");
        _coolify.AddEnvironment(5, "pr-5");
        _coolify.AddResource("applications", "app-5", "web-pr-5", environmentId: 5);
        _coolify.AddResource("databases", "db-stuck", "stuck-postgres", environmentId: 5);
        _coolify.Undeletable.Add("db-stuck");

        await NewJob().RunAsync(CancellationToken.None);

        await using var read = NewContext();
        var row = await read.Environments.SingleAsync(e => e.Id == preview.Id);
        Assert.Null(row.RemovedAt);
        Assert.Equal("active", row.State);
        Assert.Contains("stuck-postgres", row.TeardownNote);
        Assert.Equal(Now, row.TeardownAttemptedAt);
        Assert.Null((await read.DeployTargets.IgnoreQueryFilters().SingleAsync(t => t.Id == target.Id)).RemovedAt);
        Assert.True(_coolify.HasEnvironment("pr-5"));
    }

    [Fact]
    public async Task Teardown_ReadFailure_IsCouldNotCheck_NeverGone()
    {
        var project = await SeedProjectAsync();
        var preview = await SeedPreviewAsync(project, 9, expiresAt: Now.AddHours(-1));
        _coolify.AddEnvironment(9, "pr-9");
        _coolify.AddResource("applications", "app-9", "web-pr-9", environmentId: 9);
        _coolify.FailEnvironmentReads = true;

        await NewJob().RunForEnvironmentAsync(preview.Id, CancellationToken.None);

        await using var read = NewContext();
        var row = await read.Environments.SingleAsync(e => e.Id == preview.Id);
        Assert.Null(row.RemovedAt);
        Assert.Equal("active", row.State);
        Assert.Contains("could not check", row.TeardownNote, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(_coolify.Requests, r => r.StartsWith("DELETE"));
    }

    [Fact]
    public async Task Teardown_ConfirmingReadFailure_LeavesThePreviewForTheNextRun()
    {
        var project = await SeedProjectAsync();
        var preview = await SeedPreviewAsync(project, 10, expiresAt: Now.AddHours(-1));
        _coolify.AddEnvironment(10, "pr-10");
        _coolify.AddResource("applications", "app-10", "web-pr-10", environmentId: 10);
        _coolify.FailEnvironmentReadsAfterFirst = true;

        await NewJob().RunForEnvironmentAsync(preview.Id, CancellationToken.None);

        await using var read = NewContext();
        var row = await read.Environments.SingleAsync(e => e.Id == preview.Id);
        Assert.Null(row.RemovedAt);
        Assert.Contains("could not check", row.TeardownNote, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("production")]
    [InlineData("pr-99")]
    [InlineData("staging")]
    public async Task Teardown_RefusesAnEnvironmentWhoseNameIsNotThePreviewsOwn(string recordedName)
    {
        var project = await SeedProjectAsync();
        var preview = await SeedEnvironmentAsync(project, "pr-3", EnvironmentKindValues.Preview, 3, recordedName, Now.AddHours(-1));
        _coolify.AddEnvironment(1, recordedName);
        _coolify.AddResource("applications", "app-other", "web", environmentId: 1);

        await NewJob().RunAsync(CancellationToken.None);

        Assert.DoesNotContain(_coolify.Requests, r => r.StartsWith("DELETE"));
        Assert.True(_coolify.HasEnvironment(recordedName));
        await using var read = NewContext();
        var row = await read.Environments.SingleAsync(e => e.Id == preview.Id);
        Assert.Null(row.RemovedAt);
        Assert.Contains("refused", row.TeardownNote, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Teardown_IsIdempotent_ASecondRunChangesNothingAndSendsNoDeletes()
    {
        var project = await SeedProjectAsync();
        var preview = await SeedPreviewAsync(project, 21, expiresAt: Now.AddHours(-1));
        _coolify.AddEnvironment(21, "pr-21");
        _coolify.AddResource("applications", "app-21", "web-pr-21", environmentId: 21);

        await NewJob().RunAsync(CancellationToken.None);
        DateTimeOffset? firstRemovedAt;
        await using (var first = NewContext())
        {
            firstRemovedAt = (await first.Environments.SingleAsync(e => e.Id == preview.Id)).RemovedAt;
        }

        _coolify.Requests.Clear();
        await NewJob().RunAsync(CancellationToken.None);
        await NewJob().RunForEnvironmentAsync(preview.Id, CancellationToken.None);

        Assert.NotNull(firstRemovedAt);
        Assert.DoesNotContain(_coolify.Requests, r => r.StartsWith("DELETE"));
        await using var read = NewContext();
        Assert.Equal(firstRemovedAt, (await read.Environments.SingleAsync(e => e.Id == preview.Id)).RemovedAt);
    }

    [Fact]
    public async Task Teardown_OfAnEnvironmentAlreadyGoneFromCoolify_MarksItRemovedWithoutDeleting()
    {
        // A half-finished earlier run (or a user) already deleted pr-30; the listing is the proof.
        var project = await SeedProjectAsync();
        var preview = await SeedPreviewAsync(project, 30, expiresAt: Now.AddHours(-1));
        _coolify.AddEnvironment(1, "production");

        await NewJob().RunAsync(CancellationToken.None);

        Assert.DoesNotContain(_coolify.Requests, r => r.StartsWith("DELETE"));
        await using var read = NewContext();
        Assert.NotNull((await read.Environments.SingleAsync(e => e.Id == preview.Id)).RemovedAt);
    }

    [Fact]
    public async Task ACoolifyProjectGoneOnThreeRunsInARow_MarksThePreviewRemoved_NotBefore()
    {
        // Owner decision D-P: a 404 on the whole Coolify project means nothing is left to clean up, but one
        // 404 could be a passing fault, so it takes three hourly runs in a row.
        var project = await SeedProjectAsync();
        var preview = await SeedPreviewAsync(project, 40, expiresAt: Now.AddHours(-1));
        _coolify.ProjectGone = true;

        for (var run = 1; run <= 2; run++)
        {
            await NewJob().RunAsync(CancellationToken.None);
            await using var read = NewContext();
            var row = await read.Environments.SingleAsync(e => e.Id == preview.Id);
            Assert.Null(row.RemovedAt);
            Assert.Contains($"{run} of 3", row.TeardownNote);
        }

        await NewJob().RunAsync(CancellationToken.None);

        Assert.DoesNotContain(_coolify.Requests, r => r.StartsWith("DELETE"));
        await using var final = NewContext();
        var removed = await final.Environments.SingleAsync(e => e.Id == preview.Id);
        Assert.NotNull(removed.RemovedAt);
        Assert.Contains("Coolify project", removed.TeardownNote);
    }

    [Fact]
    public async Task AnyOtherAnswerBetweenProjectNotFoundRuns_StartsTheCountAgain()
    {
        var project = await SeedProjectAsync();
        var preview = await SeedPreviewAsync(project, 41, expiresAt: Now.AddHours(-1));
        _coolify.AddEnvironment(41, "pr-41");
        _coolify.AddResource("databases", "db-41", "stuck-41", environmentId: 41);
        _coolify.Undeletable.Add("db-41");

        _coolify.ProjectGone = true;
        await NewJob().RunAsync(CancellationToken.None);
        await NewJob().RunAsync(CancellationToken.None);
        _coolify.ProjectGone = false;
        await NewJob().RunAsync(CancellationToken.None);
        _coolify.ProjectGone = true;
        await NewJob().RunAsync(CancellationToken.None);

        await using var read = NewContext();
        var row = await read.Environments.SingleAsync(e => e.Id == preview.Id);
        Assert.Null(row.RemovedAt);
        Assert.Contains("1 of 3", row.TeardownNote);
    }

    [Fact]
    public async Task RunAsync_OnePreviewFailing_DoesNotStopTheOthers()
    {
        var broken = await SeedProjectAsync();
        _brokenCredentials.Add(broken.CredentialId);
        var brokenPreview = await SeedPreviewAsync(broken.Project, 1, expiresAt: Now.AddHours(-2));
        var healthy = await SeedProjectAsync();
        var healthyPreview = await SeedPreviewAsync(healthy.Project, 2, expiresAt: Now.AddHours(-1));
        _coolify.AddEnvironment(2, "pr-2");
        _coolify.AddResource("applications", "app-2", "web-pr-2", environmentId: 2);

        await NewJob().RunAsync(CancellationToken.None);

        await using var read = NewContext();
        Assert.Null((await read.Environments.SingleAsync(e => e.Id == brokenPreview.Id)).RemovedAt);
        Assert.NotNull((await read.Environments.SingleAsync(e => e.Id == healthyPreview.Id)).RemovedAt);
    }

    private PreviewTeardownJob NewJob()
    {
        var providers = new Mock<IProviderFactory>();
        providers.Setup(f => f.GetProvider(ProviderNameValues.Coolify))
            .Returns(new CoolifyProvider(_coolify.Handler().ToHttpClient()));
        var tokens = new Mock<IProviderCredentialTokenService>();
        tokens.Setup(t => t.GetTokenAsync(It.IsAny<ProviderCredential>(), It.IsAny<CancellationToken>()))
            .Returns((ProviderCredential credential, CancellationToken _) => _brokenCredentials.Contains(credential.Id)
                ? throw new InvalidOperationException("token could not be decrypted")
                : Task.FromResult(CoolifyCredentialStorage.Serialize(InstanceUrl, "coolify-token")));

        return new PreviewTeardownJob(NewContext(), providers.Object, tokens.Object, new FixedClock(Now), NullLogger<PreviewTeardownJob>.Instance);
    }

    private DeployAIDbContext NewContext() =>
        new(new DbContextOptionsBuilder<DeployAIDbContext>()
            .UseSqlite(_connection)
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options);

    private async Task<(Project Project, Guid CredentialId)> SeedProjectAsync()
    {
        var credentialId = Guid.NewGuid();
        var project = new Project
        {
            Id = Guid.NewGuid(),
            UserId = _userId,
            Name = "Demo",
            GitHubRepoFullName = "tester/demo",
            CreatedAt = Now,
            UpdatedAt = Now,
        };
        _db.ProviderCredentials.Add(new ProviderCredential
        {
            Id = credentialId,
            UserId = _userId,
            ProviderName = ProviderNameValues.Coolify,
            Label = $"coolify-{credentialId:N}",
            TokenEncrypted = [1],
            CreatedAt = Now,
        });
        _db.Projects.Add(project);
        // Production's target is where the Coolify project and connection are recorded.
        _db.DeployTargets.Add(new DeployTarget
        {
            Id = Guid.NewGuid(),
            ProjectId = project.Id,
            ProviderName = ProviderNameValues.Coolify,
            CredentialId = credentialId,
            ProviderProjectId = "app-prod",
            CoolifyProjectUuid = CoolifyProjectUuid,
            CreatedAt = Now,
        });
        await _db.SaveChangesAsync();
        return (project, credentialId);
    }

    private Task<DeployEnvironment> SeedPreviewAsync((Project Project, Guid CredentialId) project, int pr, DateTimeOffset expiresAt) =>
        SeedPreviewAsync(project.Project, pr, expiresAt);

    private Task<DeployEnvironment> SeedPreviewAsync(Project project, int pr, DateTimeOffset expiresAt) =>
        SeedEnvironmentAsync(project, $"pr-{pr}", EnvironmentKindValues.Preview, pr, $"pr-{pr}", expiresAt);

    private Task<DeployEnvironment> SeedEnvironmentAsync(
        (Project Project, Guid CredentialId) project, string name, string kind, int? pr, string coolifyName, DateTimeOffset? expiresAt) =>
        SeedEnvironmentAsync(project.Project, name, kind, pr, coolifyName, expiresAt);

    private async Task<DeployEnvironment> SeedEnvironmentAsync(
        Project project, string name, string kind, int? pr, string coolifyName, DateTimeOffset? expiresAt)
    {
        var environment = new DeployEnvironment
        {
            Id = Guid.NewGuid(),
            ProjectId = project.Id,
            Name = name,
            Kind = kind,
            State = "active",
            CoolifyEnvironmentName = coolifyName,
            PullRequestNumber = pr,
            ExpiresAt = expiresAt,
            CreatedAt = Now.AddDays(-10),
            UpdatedAt = Now.AddDays(-10),
        };
        _db.Environments.Add(environment);
        await _db.SaveChangesAsync();
        return environment;
    }

    private async Task<DeployTarget> SeedTargetAsync((Project Project, Guid CredentialId) project, DeployEnvironment environment, string applicationUuid)
    {
        var target = new DeployTarget
        {
            Id = Guid.NewGuid(),
            ProjectId = project.Project.Id,
            ProviderName = ProviderNameValues.Coolify,
            CredentialId = project.CredentialId,
            ProviderProjectId = applicationUuid,
            CoolifyProjectUuid = CoolifyProjectUuid,
            EnvironmentId = environment.Id,
            CreatedAt = Now,
        };
        _db.DeployTargets.Add(target);
        await _db.SaveChangesAsync();
        return target;
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    /// <summary>
    /// Just enough of Coolify: one project's environments, and the applications, databases and services
    /// placed in them by <c>environment_id</c> — the same shape the inventory read relies on.
    /// </summary>
    private sealed class FakeCoolify
    {
        private readonly List<(int Id, string Name)> _environments = [];
        private readonly List<(string Collection, string Uuid, string Name, int EnvironmentId)> _resources = [];
        private int _environmentReads;

        public List<string> Requests { get; } = [];
        public HashSet<string> Undeletable { get; } = [];
        public bool FailEnvironmentReads { get; set; }
        public bool FailEnvironmentReadsAfterFirst { get; set; }
        public bool ProjectGone { get; set; }

        public void AddEnvironment(int id, string name) => _environments.Add((id, name));

        public void AddResource(string collection, string uuid, string name, int environmentId) =>
            _resources.Add((collection, uuid, name, environmentId));

        public bool HasEnvironment(string name) => _environments.Any(e => e.Name == name);

        public MockHttpMessageHandler Handler()
        {
            var handler = new MockHttpMessageHandler();
            handler.Fallback.Respond(request =>
            {
                var path = request.RequestUri!.AbsolutePath;
                var relative = path[(path.IndexOf("/api/v1/", StringComparison.Ordinal) + "/api/v1/".Length)..];
                Requests.Add($"{request.Method} {relative}{request.RequestUri.Query}");
                var segments = relative.Split('/');

                if (request.Method == HttpMethod.Get && segments is ["projects", CoolifyProjectUuid, "environments"])
                {
                    _environmentReads++;
                    if (ProjectGone)
                    {
                        return Json(HttpStatusCode.NotFound, """{"message":"Project not found."}""");
                    }

                    if (FailEnvironmentReads || (FailEnvironmentReadsAfterFirst && _environmentReads > 1))
                    {
                        return Json(HttpStatusCode.InternalServerError, """{"message":"Server Error"}""");
                    }

                    return Json(HttpStatusCode.OK, JsonSerializer.Serialize(
                        _environments.Select(e => new { id = e.Id, uuid = $"env-{e.Id}", name = e.Name })));
                }

                if (request.Method == HttpMethod.Get && segments is [var collection] && collection is "applications" or "databases" or "services")
                {
                    return Json(HttpStatusCode.OK, JsonSerializer.Serialize(
                        _resources.Where(r => r.Collection == collection)
                            .Select(r => new { uuid = r.Uuid, name = r.Name, environment_id = r.EnvironmentId })));
                }

                if (request.Method == HttpMethod.Delete && segments is [var kind, var uuid] && kind is "applications" or "databases" or "services")
                {
                    if (Undeletable.Contains(uuid))
                    {
                        return Json(HttpStatusCode.InternalServerError, """{"message":"Server Error"}""");
                    }

                    return _resources.RemoveAll(r => r.Collection == kind && r.Uuid == uuid) > 0
                        ? Json(HttpStatusCode.OK, """{"message":"Deletion request queued."}""")
                        : Json(HttpStatusCode.NotFound, """{"message":"Resource not found."}""");
                }

                if (request.Method == HttpMethod.Delete && segments is ["projects", CoolifyProjectUuid, "environments", var name])
                {
                    var environment = _environments.FirstOrDefault(e => e.Name == name);
                    if (environment == default)
                    {
                        return Json(HttpStatusCode.NotFound, """{"message":"Environment not found."}""");
                    }

                    if (_resources.Any(r => r.EnvironmentId == environment.Id))
                    {
                        return Json(HttpStatusCode.BadRequest, """{"message":"Environment has resources, so it cannot be deleted."}""");
                    }

                    _environments.Remove(environment);
                    return Json(HttpStatusCode.OK, """{"message":"Environment deleted."}""");
                }

                return Json(HttpStatusCode.NotFound, """{"message":"Not found."}""");
            });
            return handler;
        }

        private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
            new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
}
