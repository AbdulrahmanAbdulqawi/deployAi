using DeployAI.Data;
using DeployAI.Data.Entities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace DeployAI.Tests.Data;

/// <summary>
/// The release model's columns (doc 14 §2.4/§3.7, plan 4.2) on the existing tables: a deployment is
/// a release, a deployment target is one service release, and a deploy target points at the service
/// release production runs (DD-8).
/// </summary>
/// <remarks>
/// The pointer must never take its deploy target down with it: deleting the release it points at
/// unlinks the target (and the app it stands for on the provider) rather than deleting it or refusing
/// the delete.
/// </remarks>
public class ReleaseModelPersistenceTests : IAsyncLifetime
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
    public async Task ServiceRelease_RoundTripsEveryReleaseField()
    {
        var target = Target();
        var deployment = Deployment();
        var release = Release(deployment, target);
        release.Stage = "live";
        release.ImageTag = "registry.example/app:abc123";
        release.SettingsHash = "settings-hash";
        release.EnvHash = "env-hash";
        release.ProvenanceJson = """{"commit":"abc123"}""";
        release.FailureReason = "build_failed";
        release.SkipReason = "unchanged";
        release.EnvSnapshotEncrypted = [9, 8, 7];
        _db.AddRange(target, deployment, release);
        await _db.SaveChangesAsync();

        await using var read = NewContext();
        var stored = await read.DeploymentTargets.SingleAsync(t => t.Id == release.Id);
        Assert.Equal("live", stored.Stage);
        Assert.Equal("registry.example/app:abc123", stored.ImageTag);
        Assert.Equal("settings-hash", stored.SettingsHash);
        Assert.Equal("env-hash", stored.EnvHash);
        Assert.Equal("""{"commit":"abc123"}""", stored.ProvenanceJson);
        Assert.Equal("build_failed", stored.FailureReason);
        Assert.Equal("unchanged", stored.SkipReason);
        Assert.Equal(new byte[] { 9, 8, 7 }, stored.EnvSnapshotEncrypted);
    }

    [Fact]
    public async Task ServiceReleaseRecordedBeforePhaseFour_HasNoStage()
    {
        // Every deployment target written before Phase 4 has none of these; the columns must not demand them.
        var target = Target();
        var deployment = Deployment();
        var release = Release(deployment, target);
        _db.AddRange(target, deployment, release);
        await _db.SaveChangesAsync();

        await using var read = NewContext();
        var stored = await read.DeploymentTargets.SingleAsync(t => t.Id == release.Id);
        Assert.Null(stored.Stage);
        Assert.Null(stored.EnvSnapshotEncrypted);
        Assert.Null((await read.DeployTargets.SingleAsync(t => t.Id == target.Id)).CurrentReleaseId);
    }

    [Fact]
    public async Task DeployTarget_PointsAtItsCurrentRelease()
    {
        var target = Target();
        var deployment = Deployment();
        var release = Release(deployment, target);
        _db.AddRange(target, deployment, release);
        await _db.SaveChangesAsync();
        target.CurrentReleaseId = release.Id;
        await _db.SaveChangesAsync();

        await using var read = NewContext();
        var stored = await read.DeployTargets.Include(t => t.CurrentRelease).SingleAsync(t => t.Id == target.Id);
        Assert.Equal(release.Id, stored.CurrentReleaseId);
        Assert.NotNull(stored.CurrentRelease);
        Assert.Equal(release.Id, stored.CurrentRelease!.Id);
    }

    [Fact]
    public async Task DeletingTheCurrentRelease_UnlinksTheTargetRatherThanDeletingIt()
    {
        var target = Target();
        var deployment = Deployment();
        var release = Release(deployment, target);
        _db.AddRange(target, deployment, release);
        await _db.SaveChangesAsync();
        target.CurrentReleaseId = release.Id;
        await _db.SaveChangesAsync();

        await using (var check = NewContext())
        {
            Assert.Equal(release.Id, (await check.DeployTargets.SingleAsync(t => t.Id == target.Id)).CurrentReleaseId);
        }

        // A context that never loaded the deploy target: the database itself must null the pointer.
        await using (var delete = NewContext())
        {
            delete.DeploymentTargets.Remove(await delete.DeploymentTargets.SingleAsync(t => t.Id == release.Id));
            await delete.SaveChangesAsync();
        }

        await using var read = NewContext();
        var stored = await read.DeployTargets.SingleOrDefaultAsync(t => t.Id == target.Id);
        Assert.NotNull(stored);
        Assert.Null(stored!.CurrentReleaseId);
    }

    [Fact]
    public async Task DeletingAProjectWithItsReleaseGraphLoaded_SucceedsWhileATargetPointsAtARelease()
    {
        // The pointer closes a loop: a deploy target owns its service releases, and points back at one.
        // Deleting both ends in one save left EF unable to order the deletes ("circular dependency"),
        // and project teardown loads exactly this graph before removing the project.
        await SeedTargetPointingAtItsReleaseAsync();

        await using (var delete = NewContext())
        {
            var project = await delete.Projects
                .Include(p => p.DeployTargets).ThenInclude(t => t.DeploymentTargets)
                .Include(p => p.Deployments).ThenInclude(d => d.Targets)
                .SingleAsync(p => p.Id == _projectId);
            delete.Projects.Remove(project);
            await delete.SaveChangesAsync();
        }

        await using var read = NewContext();
        Assert.False(await read.Projects.AnyAsync(p => p.Id == _projectId));
        Assert.False(await read.DeployTargets.AnyAsync());
        Assert.False(await read.DeploymentTargets.AnyAsync());
    }

    [Fact]
    public async Task DeletingADeployTargetWithItsReleasesLoaded_SucceedsWhileItPointsAtOne()
    {
        // The shape of removing one target from a project (reconcile's forget, the settings page).
        var (target, release) = await SeedTargetPointingAtItsReleaseAsync();

        await using (var delete = NewContext())
        {
            var loaded = await delete.DeployTargets
                .Include(t => t.DeploymentTargets)
                .SingleAsync(t => t.Id == target.Id);
            delete.DeployTargets.Remove(loaded);
            await delete.SaveChangesAsync();
        }

        await using var read = NewContext();
        Assert.False(await read.DeployTargets.AnyAsync(t => t.Id == target.Id));
        Assert.False(await read.DeploymentTargets.AnyAsync(t => t.Id == release.Id));
        Assert.True(await read.Projects.AnyAsync(p => p.Id == _projectId));
    }

    [Fact]
    public async Task ProjectRollbackPause_RoundTrips()
    {
        var pausedAt = new DateTimeOffset(2026, 12, 10, 9, 30, 0, TimeSpan.Zero);
        var project = await _db.Projects.SingleAsync(p => p.Id == _projectId);
        project.AutoDeployPausedByRollback = true;
        project.AutoDeployPausedAt = pausedAt;
        await _db.SaveChangesAsync();

        await using var read = NewContext();
        var stored = await read.Projects.SingleAsync(p => p.Id == _projectId);
        Assert.True(stored.AutoDeployPausedByRollback);
        Assert.Equal(pausedAt, stored.AutoDeployPausedAt);
    }

    private async Task<(DeployTarget Target, DeploymentTarget Release)> SeedTargetPointingAtItsReleaseAsync()
    {
        var target = Target();
        var deployment = Deployment();
        var release = Release(deployment, target);
        _db.AddRange(target, deployment, release);
        await _db.SaveChangesAsync();
        target.CurrentReleaseId = release.Id;
        await _db.SaveChangesAsync();
        return (target, release);
    }

    private DeployAIDbContext NewContext() =>
        new(new DbContextOptionsBuilder<DeployAIDbContext>()
            .UseSqlite(_connection)
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options);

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

    private Deployment Deployment() => new()
    {
        Id = Guid.NewGuid(),
        ProjectId = _projectId,
        Branch = "main",
        CreatedAt = DateTimeOffset.UtcNow,
    };

    private static DeploymentTarget Release(Deployment deployment, DeployTarget target) => new()
    {
        Id = Guid.NewGuid(),
        DeploymentId = deployment.Id,
        DeployTargetId = target.Id,
        ProviderName = "coolify",
    };
}
