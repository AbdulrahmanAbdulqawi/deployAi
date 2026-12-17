using DeployAI.Data;
using DeployAI.Data.Entities;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace DeployAI.Tests.Data;

/// <summary>
/// Two apps can never be given one <c>&lt;app&gt;.deployat.com</c> address (plan item 6.6). Every user shares
/// the zone, so the guarantee is the database's, not the allocator's: two first deploys racing for the same
/// label, or an allocator bug, end in a refused insert rather than one user's name routing to another's app.
/// </summary>
public class PlatformDnsRecordPersistenceTests : IAsyncLifetime
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");

    public async Task InitializeAsync()
    {
        await _connection.OpenAsync();
        await using var db = NewContext();
        await db.Database.EnsureCreatedAsync();
    }

    public async Task DisposeAsync() => await _connection.DisposeAsync();

    private DeployAIDbContext NewContext() =>
        new(new DbContextOptionsBuilder<DeployAIDbContext>()
            .UseSqlite(_connection)
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options);

    private static PlatformDnsRecord Record(string label, Guid? targetId = null) => new()
    {
        Id = Guid.NewGuid(),
        DeployTargetId = targetId ?? Guid.NewGuid(),
        UserId = Guid.NewGuid(),
        Label = label,
        Hostname = $"{label}.deployat.com",
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow,
    };

    [Fact]
    public async Task ALabelGivenOnce_CannotBeGivenToASecondApp()
    {
        await using (var first = NewContext())
        {
            first.PlatformDnsRecords.Add(Record("shop-k3x9q2"));
            await first.SaveChangesAsync();
        }

        await using var second = NewContext();
        second.PlatformDnsRecords.Add(Record("shop-k3x9q2"));

        await Assert.ThrowsAsync<DbUpdateException>(() => second.SaveChangesAsync());
    }

    [Fact]
    public async Task OneAppHasOneAddress()
    {
        var target = Guid.NewGuid();
        await using (var first = NewContext())
        {
            first.PlatformDnsRecords.Add(Record("shop-k3x9q2", target));
            await first.SaveChangesAsync();
        }

        await using var second = NewContext();
        second.PlatformDnsRecords.Add(Record("shop-zzzzzz", target));

        await Assert.ThrowsAsync<DbUpdateException>(() => second.SaveChangesAsync());
    }

    // No foreign key: the row has to outlive its target and project until the record is deleted.
    [Fact]
    public async Task ARecordWhoseAppNoLongerExists_StaysUntilItIsReleased()
    {
        await using var db = NewContext();
        db.PlatformDnsRecords.Add(Record("orphan-aaaaaa"));

        await db.SaveChangesAsync();

        Assert.Equal(1, await db.PlatformDnsRecords.CountAsync());
    }
}
