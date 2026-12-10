using DeployAI.Api.Services.Releases;
using DeployAI.Core.Deployments;
using DeployAI.Data;
using DeployAI.Data.Entities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace DeployAI.Tests.Services.Releases;

/// <summary>
/// Plan item 4.4: every deploy is an immutable service release, and the deploy target's pointer moves
/// only when a release went live (DD-8). Against SQLite, because every write is a targeted UPDATE and
/// the in-memory provider does not run them.
/// </summary>
public class ReleaseLedgerTests : IAsyncLifetime
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private DeployAIDbContext _db = null!;
    private Guid _projectId;
    private Guid _credentialId;
    private DeployTarget _target = null!;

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
        _target = new DeployTarget
        {
            Id = Guid.NewGuid(),
            ProjectId = _projectId,
            ProviderName = "coolify",
            CredentialId = _credentialId,
            ProviderProjectId = "app-uuid",
            ConfigJson = "{}",
            CreatedAt = DateTimeOffset.UtcNow,
        };
        _db.DeployTargets.Add(_target);
        await _db.SaveChangesAsync();
    }

    public async Task DisposeAsync()
    {
        await _db.DisposeAsync();
        await _connection.DisposeAsync();
    }

    [Fact]
    public async Task Promote_SetsThePointer_AndReplacesThePreviousRelease()
    {
        var first = await AddReleaseAsync();
        var second = await AddReleaseAsync();
        var ledger = new ReleaseLedger(_db);

        await ledger.PromoteAsync(first, CancellationToken.None);
        Assert.Equal(first, await PointerAsync());
        Assert.Equal(ServiceReleaseStageValues.Live, await StageAsync(first));

        await ledger.PromoteAsync(second, CancellationToken.None);

        Assert.Equal(second, await PointerAsync());
        Assert.Equal(ServiceReleaseStageValues.Live, await StageAsync(second));
        Assert.Equal(ServiceReleaseStageValues.Replaced, await StageAsync(first));
    }

    [Fact]
    public async Task PromotingTheCurrentReleaseTwice_ChangesNothing()
    {
        var release = await AddReleaseAsync();
        var ledger = new ReleaseLedger(_db);

        await ledger.PromoteAsync(release, CancellationToken.None);
        await ledger.PromoteAsync(release, CancellationToken.None);

        Assert.Equal(release, await PointerAsync());
        Assert.Equal(ServiceReleaseStageValues.Live, await StageAsync(release));
    }

    [Fact]
    public async Task AFailedRelease_DoesNotMoveThePointer()
    {
        var live = await AddReleaseAsync();
        var failing = await AddReleaseAsync();
        var ledger = new ReleaseLedger(_db);
        await ledger.PromoteAsync(live, CancellationToken.None);

        await ledger.MarkStageAsync(failing, ServiceReleaseStage.Building, CancellationToken.None);
        await ledger.MarkStageAsync(failing, ServiceReleaseStage.Failed, CancellationToken.None);
        await ledger.RecordFailureReasonAsync(failing, ReleaseFailureReason.NeverHealthy, CancellationToken.None);

        Assert.Equal(live, await PointerAsync());
        Assert.Equal(ServiceReleaseStageValues.Live, await StageAsync(live));
        Assert.Equal(ServiceReleaseStageValues.Failed, await StageAsync(failing));
        await using var read = NewContext();
        Assert.Equal(ReleaseFailureReasonValues.NeverHealthy,
            (await read.DeploymentTargets.SingleAsync(t => t.Id == failing)).FailureReason);
    }

    [Fact]
    public async Task Fingerprint_AndSkip_AreWrittenToTheRow()
    {
        var release = await AddReleaseAsync();
        var skipped = await AddReleaseAsync();
        var ledger = new ReleaseLedger(_db);

        await ledger.RecordFingerprintAsync(release, "sha256:s", "sha256:e", [7, 8], "app-uuid:abc", CancellationToken.None);
        await ledger.RecordSkippedAsync(skipped, "nothing under api/ changed", CancellationToken.None);

        await using var read = NewContext();
        var stored = await read.DeploymentTargets.SingleAsync(t => t.Id == release);
        Assert.Equal("sha256:s", stored.SettingsHash);
        Assert.Equal("sha256:e", stored.EnvHash);
        Assert.Equal(new byte[] { 7, 8 }, stored.EnvSnapshotEncrypted);
        Assert.Equal("app-uuid:abc", stored.ImageTag);
        var skip = await read.DeploymentTargets.SingleAsync(t => t.Id == skipped);
        Assert.Equal(ServiceReleaseStageValues.Skipped, skip.Stage);
        Assert.Equal("nothing under api/ changed", skip.SkipReason);
    }

    [Fact]
    public async Task UpdatesOnAMissingRow_AreANoOp()
    {
        var ledger = new ReleaseLedger(_db);
        var missing = Guid.NewGuid();

        await ledger.MarkStageAsync(missing, ServiceReleaseStage.Building, CancellationToken.None);
        await ledger.PromoteAsync(missing, CancellationToken.None);

        Assert.Null(await PointerAsync());
        await using var read = NewContext();
        Assert.False(await read.DeploymentTargets.AnyAsync());
    }

    private async Task<Guid> AddReleaseAsync()
    {
        var deployment = new Deployment
        {
            Id = Guid.NewGuid(),
            ProjectId = _projectId,
            Branch = "main",
            CreatedAt = DateTimeOffset.UtcNow,
        };
        var release = new DeploymentTarget
        {
            Id = Guid.NewGuid(),
            DeploymentId = deployment.Id,
            DeployTargetId = _target.Id,
            ProviderName = "coolify",
            Stage = ServiceReleaseStageValues.Queued,
        };
        _db.AddRange(deployment, release);
        await _db.SaveChangesAsync();
        return release.Id;
    }

    private async Task<Guid?> PointerAsync()
    {
        await using var read = NewContext();
        return (await read.DeployTargets.SingleAsync(t => t.Id == _target.Id)).CurrentReleaseId;
    }

    private async Task<string?> StageAsync(Guid releaseId)
    {
        await using var read = NewContext();
        return (await read.DeploymentTargets.SingleAsync(t => t.Id == releaseId)).Stage;
    }

    private DeployAIDbContext NewContext() =>
        new(new DbContextOptionsBuilder<DeployAIDbContext>()
            .UseSqlite(_connection)
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options);
}
