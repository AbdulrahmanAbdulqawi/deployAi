using DeployAI.Data;
using DeployAI.Data.Entities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace DeployAI.Tests.Data;

/// <summary>
/// The keys and delete rules of the app model's tables (doc 14 §3.7, plan 3.2), enforced by the
/// database rather than by a caller remembering to look first.
/// </summary>
/// <remarks>
/// A service's name is what references resolve against, so two services of one project with the same
/// name would make a reference ambiguous; the same goes for two environments called
/// <c>production</c>. A deploy target outlives its service row: deleting a service must leave the
/// target (and the app it points at on the provider) in place, unlinked, rather than delete it or
/// refuse the delete.
/// </remarks>
public class AppModelPersistenceTests : IAsyncLifetime
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private DeployAIDbContext _db = null!;
    private Guid _projectId;
    private Guid _credentialId;

    public async Task InitializeAsync()
    {
        await _connection.OpenAsync();
        _db = NewContext();
        await _db.Database.EnsureCreatedAsync();

        var userId = Guid.NewGuid();
        _projectId = Guid.NewGuid();
        _credentialId = Guid.NewGuid();
        _db.Users.Add(new User
        {
            Id = userId,
            GitHubId = 1,
            GitHubLogin = "tester",
            GitHubTokenEncrypted = [1],
            CreatedAt = DateTimeOffset.UtcNow,
        });
        _db.ProviderCredentials.Add(new ProviderCredential
        {
            Id = _credentialId,
            UserId = userId,
            ProviderName = "coolify",
            TokenEncrypted = [1],
            CreatedAt = DateTimeOffset.UtcNow,
        });
        _db.Projects.Add(new Project
        {
            Id = _projectId,
            UserId = userId,
            Name = "Demo",
            GitHubRepoFullName = "tester/demo",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        });
        await _db.SaveChangesAsync();
    }

    public async Task DisposeAsync()
    {
        await _db.DisposeAsync();
        await _connection.DisposeAsync();
    }

    [Fact]
    public async Task ProjectWithEnvironmentServiceAndLinkedTarget_RoundTrips()
    {
        var environment = Environment("production");
        var service = Service("api", unitPath: "apps/api");
        service.ProcessName = "web";
        service.StartCommand = "dotnet Api.dll";
        service.EnvBindingsJson = """[{"key":"DATABASE_URL"}]""";
        var target = Target();
        target.ServiceId = service.Id;
        target.EnvironmentId = environment.Id;
        target.CoolifyProjectUuid = "proj-uuid";
        target.CoolifyEnvironmentUuid = "env-uuid";
        target.CoolifyServerUuid = "server-uuid";
        target.CoolifyDestinationUuid = "dest-uuid";
        _db.Environments.Add(environment);
        _db.Services.Add(service);
        _db.DeployTargets.Add(target);
        await _db.SaveChangesAsync();

        await using var read = NewContext();
        var project = await read.Projects
            .Include(p => p.Services)
            .Include(p => p.Environments)
            .Include(p => p.DeployTargets).ThenInclude(t => t.Service)
            .Include(p => p.DeployTargets).ThenInclude(t => t.Environment)
            .SingleAsync(p => p.Id == _projectId);

        var readService = Assert.Single(project.Services);
        Assert.Equal("api", readService.Name);
        Assert.Equal("web", readService.Kind);
        Assert.Equal("apps/api", readService.UnitPath);
        Assert.Equal(DeployAI.Data.Entities.Service.Origins.Target, readService.Origin);
        Assert.Equal("web", readService.ProcessName);
        Assert.Equal("dotnet Api.dll", readService.StartCommand);
        Assert.Equal("""[{"key":"DATABASE_URL"}]""", readService.EnvBindingsJson);

        var readEnvironment = Assert.Single(project.Environments);
        Assert.Equal("production", readEnvironment.Name);
        Assert.Equal("active", readEnvironment.State);

        var readTarget = Assert.Single(project.DeployTargets);
        Assert.Equal(service.Id, readTarget.Service!.Id);
        Assert.Equal(environment.Id, readTarget.Environment!.Id);
        Assert.Equal("proj-uuid", readTarget.CoolifyProjectUuid);
        Assert.Equal("env-uuid", readTarget.CoolifyEnvironmentUuid);
        Assert.Equal("server-uuid", readTarget.CoolifyServerUuid);
        Assert.Equal("dest-uuid", readTarget.CoolifyDestinationUuid);
    }

    /// <summary>Plan item 3.12: the confirmation and the user's kind choice are stored, not derived.</summary>
    [Fact]
    public async Task ServiceConfirmationAndUserKind_RoundTrip()
    {
        var confirmedAt = new DateTimeOffset(2026, 12, 10, 8, 30, 0, TimeSpan.Zero);
        var confirmed = Service("api");
        confirmed.ConfirmedAt = confirmedAt;
        confirmed.UserKind = "private";
        _db.Services.Add(confirmed);
        _db.Services.Add(Service("worker"));
        await _db.SaveChangesAsync();

        await using var read = NewContext();
        var api = await read.Services.SingleAsync(s => s.Name == "api");
        Assert.Equal(confirmedAt, api.ConfirmedAt);
        Assert.Equal("private", api.UserKind);
        var worker = await read.Services.SingleAsync(s => s.Name == "worker");
        Assert.Null(worker.ConfirmedAt);
        Assert.Null(worker.UserKind);
    }

    [Fact]
    public async Task ServiceWithoutBindings_StoresAnEmptyList()
    {
        _db.Services.Add(Service("api"));
        await _db.SaveChangesAsync();

        await using var read = NewContext();
        Assert.Equal("[]", (await read.Services.SingleAsync()).EnvBindingsJson);
    }

    [Fact]
    public async Task TargetWithoutServiceOrEnvironment_IsStillValid()
    {
        // Every target that exists before 3.5 runs has neither; the columns must not demand them.
        _db.DeployTargets.Add(Target());
        await _db.SaveChangesAsync();

        await using var read = NewContext();
        var target = await read.DeployTargets.SingleAsync();
        Assert.Null(target.ServiceId);
        Assert.Null(target.EnvironmentId);
    }

    [Fact]
    public async Task Service_SecondWithTheSameNameInAProject_IsRejected()
    {
        _db.Services.Add(Service("api"));
        await _db.SaveChangesAsync();

        await using var second = NewContext();
        second.Services.Add(Service("api"));

        await Assert.ThrowsAsync<DbUpdateException>(() => second.SaveChangesAsync());
    }

    [Fact]
    public async Task Environment_SecondWithTheSameNameInAProject_IsRejected()
    {
        _db.Environments.Add(Environment("production"));
        await _db.SaveChangesAsync();

        await using var second = NewContext();
        second.Environments.Add(Environment("production"));

        await Assert.ThrowsAsync<DbUpdateException>(() => second.SaveChangesAsync());
    }

    [Fact]
    public async Task DeletingAService_UnlinksItsTargetsAndKeepsThem()
    {
        var service = Service("api");
        var target = Target();
        target.ServiceId = service.Id;
        _db.Services.Add(service);
        _db.DeployTargets.Add(target);
        await _db.SaveChangesAsync();

        // Deleted in the database, not through a tracked graph, so it is the foreign key's rule that
        // is under test and not EF's client-side fix-up.
        await using var delete = NewContext();
        await delete.Services.Where(s => s.Id == service.Id).ExecuteDeleteAsync();

        await using var read = NewContext();
        var kept = await read.DeployTargets.SingleAsync();
        Assert.Equal(target.Id, kept.Id);
        Assert.Null(kept.ServiceId);
    }

    [Fact]
    public async Task DeletingAnEnvironment_UnlinksItsTargetsAndKeepsThem()
    {
        var environment = Environment("production");
        var target = Target();
        target.EnvironmentId = environment.Id;
        _db.Environments.Add(environment);
        _db.DeployTargets.Add(target);
        await _db.SaveChangesAsync();

        await using var delete = NewContext();
        await delete.Environments.Where(e => e.Id == environment.Id).ExecuteDeleteAsync();

        await using var read = NewContext();
        var kept = await read.DeployTargets.SingleAsync();
        Assert.Null(kept.EnvironmentId);
    }

    [Fact]
    public async Task DeletingAProject_DeletesItsServicesAndEnvironments()
    {
        // A linked target is included so the delete reaches deploy_targets by two paths at once:
        // cascading from the project and SET NULL from the service and environment being deleted.
        var api = Service("api");
        var production = Environment("production");
        var target = Target();
        target.ServiceId = api.Id;
        target.EnvironmentId = production.Id;
        _db.Services.Add(api);
        _db.Services.Add(Service("web"));
        _db.Environments.Add(production);
        _db.DeployTargets.Add(target);
        await _db.SaveChangesAsync();

        await using var delete = NewContext();
        await delete.Projects.Where(p => p.Id == _projectId).ExecuteDeleteAsync();

        await using var read = NewContext();
        Assert.Equal(0, await read.Services.CountAsync());
        Assert.Equal(0, await read.Environments.CountAsync());
        Assert.Equal(0, await read.DeployTargets.CountAsync());
    }

    private DeployAIDbContext NewContext() =>
        new(new DbContextOptionsBuilder<DeployAIDbContext>().UseSqlite(_connection).Options);

    private Service Service(string name, string? unitPath = "") => new()
    {
        Id = Guid.NewGuid(),
        ProjectId = _projectId,
        Name = name,
        Kind = "web",
        UnitPath = unitPath,
        Origin = DeployAI.Data.Entities.Service.Origins.Target,
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow,
    };

    private DeployEnvironment Environment(string name) => new()
    {
        Id = Guid.NewGuid(),
        ProjectId = _projectId,
        Name = name,
        Kind = "production",
        CreatedAt = DateTimeOffset.UtcNow,
    };

    private DeployTarget Target() => new()
    {
        Id = Guid.NewGuid(),
        ProjectId = _projectId,
        ProviderName = "coolify",
        CredentialId = _credentialId,
        ProviderProjectId = "app-uuid",
        ConfigJson = "{}",
        CreatedAt = DateTimeOffset.UtcNow,
    };
}
