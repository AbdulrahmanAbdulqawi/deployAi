using DeployAI.Data;
using DeployAI.Data.Entities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace DeployAI.Tests.Data;

/// <summary>
/// The two keys the detection tables exist for, enforced by the database rather than by a caller
/// remembering to look first.
/// </summary>
/// <remarks>
/// A repository snapshot is cached by <c>(repo, sha)</c>: a commit's tree never changes, so two rows
/// for the same pair would be two answers to one question, and the cache would serve whichever it
/// found first. A spec override is one per <c>(project, unit path, field)</c> (doc 14 DD-5): two rows
/// for one field make "what did the user choose" ambiguous, which is the one thing an override must
/// never be.
/// </remarks>
public class DetectionPersistenceModelTests : IAsyncLifetime
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private DeployAIDbContext _db = null!;
    private Guid _projectId;

    public async Task InitializeAsync()
    {
        await _connection.OpenAsync();
        _db = NewContext();
        await _db.Database.EnsureCreatedAsync();

        var userId = Guid.NewGuid();
        _projectId = Guid.NewGuid();
        _db.Users.Add(new User
        {
            Id = userId,
            GitHubId = 1,
            GitHubLogin = "tester",
            GitHubTokenEncrypted = [1],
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
    public async Task Snapshot_SecondRowForTheSameRepoAndCommit_IsRejected()
    {
        _db.RepositorySnapshots.Add(Snapshot("tester/demo", "a1b2c3"));
        await _db.SaveChangesAsync();

        await using var second = NewContext();
        second.RepositorySnapshots.Add(Snapshot("tester/demo", "a1b2c3"));

        await Assert.ThrowsAsync<DbUpdateException>(() => second.SaveChangesAsync());
    }

    [Fact]
    public async Task Snapshot_RepoNameDifferingOnlyInCase_IsTheSameKey()
    {
        // GitHub resolves Tester/Demo and tester/demo to one repository; a cache keyed on the name as
        // typed would read it twice and hold two rows for one commit.
        _db.RepositorySnapshots.Add(Snapshot("Tester/Demo", "a1b2c3"));
        await _db.SaveChangesAsync();

        await using var second = NewContext();
        second.RepositorySnapshots.Add(Snapshot("tester/demo", "a1b2c3"));
        await Assert.ThrowsAsync<DbUpdateException>(() => second.SaveChangesAsync());

        await using var read = NewContext();
        Assert.Equal("tester/demo", (await read.RepositorySnapshots.SingleAsync()).RepoFullName);
        Assert.True(await read.RepositorySnapshots.AnyAsync(s => s.RepoFullName == "TESTER/demo"));
    }

    [Fact]
    public async Task Snapshot_SameCommitUnderAnotherRepo_IsAccepted()
    {
        _db.RepositorySnapshots.Add(Snapshot("tester/demo", "a1b2c3"));
        _db.RepositorySnapshots.Add(Snapshot("tester/fork", "a1b2c3"));
        await _db.SaveChangesAsync();

        await using var read = NewContext();
        Assert.Equal(2, await read.RepositorySnapshots.CountAsync(s => s.CommitSha == "a1b2c3"));
    }

    [Fact]
    public async Task Override_SecondRowForTheSameProjectUnitAndField_IsRejected()
    {
        _db.SpecOverrides.Add(Override("apps/api", "port", "8080"));
        await _db.SaveChangesAsync();

        await using var second = NewContext();
        second.SpecOverrides.Add(Override("apps/api", "port", "5000"));

        await Assert.ThrowsAsync<DbUpdateException>(() => second.SaveChangesAsync());
    }

    [Fact]
    public async Task Override_SameFieldOnAnotherUnit_IsAccepted()
    {
        _db.SpecOverrides.Add(Override("apps/api", "port", "8080"));
        _db.SpecOverrides.Add(Override("", "port", "3000"));
        await _db.SaveChangesAsync();

        await using var read = NewContext();
        Assert.Equal(2, await read.SpecOverrides.CountAsync(o => o.ProjectId == _projectId));
    }

    [Fact]
    public async Task DeletingAProject_DeletesItsOverrides()
    {
        _db.SpecOverrides.Add(Override("apps/api", "port", "8080"));
        _db.SpecOverrides.Add(Override("apps/api", "builder", "dockerfile"));
        await _db.SaveChangesAsync();

        // Deleted in the database, not through a tracked graph, so it is the foreign key's cascade
        // that is under test and not EF's client-side one.
        await using var delete = NewContext();
        await delete.Projects.Where(p => p.Id == _projectId).ExecuteDeleteAsync();

        await using var read = NewContext();
        Assert.Equal(0, await read.SpecOverrides.CountAsync());
    }

    private DeployAIDbContext NewContext() =>
        new(new DbContextOptionsBuilder<DeployAIDbContext>().UseSqlite(_connection).Options);

    private static RepositorySnapshotRecord Snapshot(string repo, string sha) => new()
    {
        Id = Guid.NewGuid(),
        RepoFullName = repo,
        CommitSha = sha,
        RequestedRef = "main",
        SnapshotJson = "{}",
        CreatedAt = DateTimeOffset.UtcNow,
        LastUsedAt = DateTimeOffset.UtcNow,
    };

    private ProjectSpecOverride Override(string unitPath, string field, string value) => new()
    {
        Id = Guid.NewGuid(),
        ProjectId = _projectId,
        UnitPath = unitPath,
        Field = field,
        Value = value,
        EvidenceFingerprint = "fp",
        SetBy = "user",
        SetAt = DateTimeOffset.UtcNow,
    };
}
