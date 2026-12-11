using DeployAI.Api.Services;
using DeployAI.Api.Services.Platform;
using DeployAI.Core.Domains;
using DeployAI.Core.Providers;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.Options;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace DeployAI.Tests.Services.Platform;

/// <summary>
/// The reconciler's tick and a deploy's <c>EnsureOnDeployAsync</c> can both find a target with no address
/// and both allocate one. The unique index keeps one (plan item 6.6), but the loser's Added row used to
/// stay tracked in the deploy's scoped DbContext, so the orchestrator's next <c>SaveChangesAsync</c>
/// rethrew the same violation and failed a deploy job that had otherwise succeeded. Real SQLite, because
/// only a real unique index produces the exception.
/// </summary>
public class PlatformDomainAllocationRaceTests : IAsyncLifetime
{
    private const string SharedServer = "server-1";
    private const string SharedAddress = "203.0.113.10";

    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private Guid _targetId;
    private Guid _userId;

    public async Task InitializeAsync()
    {
        await _connection.OpenAsync();
        await using var db = NewContext();
        await db.Database.EnsureCreatedAsync();

        _userId = Guid.NewGuid();
        var credential = new ProviderCredential
        {
            Id = Guid.NewGuid(), UserId = _userId, ProviderName = "coolify", TokenEncrypted = [], IsPlatform = true
        };
        var project = new Project
        {
            Id = Guid.NewGuid(), UserId = _userId, Name = "Shop", GitHubRepoFullName = "owner/shop", DefaultBranch = "main"
        };
        _targetId = Guid.NewGuid();
        db.Users.Add(new User { Id = _userId, GitHubLogin = "me", Email = "me@example.com" });
        db.ProviderCredentials.Add(credential);
        db.Projects.Add(project);
        db.DeployTargets.Add(new DeployTarget
        {
            Id = _targetId, ProjectId = project.Id, CredentialId = credential.Id, ProviderName = "coolify",
            ProviderProjectId = "app-uuid-1", ConfigJson = """{"role":"website"}"""
        });
        await db.SaveChangesAsync();
    }

    public async Task DisposeAsync() => await _connection.DisposeAsync();

    private DeployAIDbContext NewContext(params IInterceptor[] interceptors) =>
        new(new DbContextOptionsBuilder<DeployAIDbContext>()
            .UseSqlite(_connection)
            .AddInterceptors(interceptors)
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options);

    /// <summary>Just before the deploy's context saves its new record, the reconciler's tick saves one for the same target.</summary>
    private sealed class ConcurrentAllocation(Func<DeployAIDbContext> other, Guid targetId, Guid userId) : SaveChangesInterceptor
    {
        public bool Fired { get; private set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!Fired && eventData.Context!.ChangeTracker.Entries<PlatformDnsRecord>().Any(e => e.State == EntityState.Added))
            {
                Fired = true;
                await using var tick = other();
                tick.PlatformDnsRecords.Add(new PlatformDnsRecord
                {
                    Id = Guid.NewGuid(), DeployTargetId = targetId, UserId = userId, Label = "shop-winner",
                    Hostname = "shop-winner.deployat.com", CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
                });
                await tick.SaveChangesAsync(cancellationToken);
            }

            return result;
        }
    }

    private PlatformDomainService Service(DeployAIDbContext db)
    {
        var options = new PlatformOptions
        {
            CoolifyUrl = "https://coolify.deployat.com", CoolifyToken = "operator-token", ServerUuid = SharedServer,
            DnsProvider = "cloudflare",
        };
        options.DnsCredentials["token"] = "operator-dns-token";

        var dns = new Mock<IDnsZoneProvider>();
        dns.SetupGet(p => p.ProviderName).Returns("cloudflare");
        dns.Setup(p => p.PackCredential(It.IsAny<IReadOnlyDictionary<string, string>>()))
            .Returns((IReadOnlyDictionary<string, string> fields) => new ProviderCredentials(fields["token"]));
        dns.Setup(p => p.ListZonesAsync(It.IsAny<ProviderCredentials>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new DnsZone("zone-deployat", "deployat.com", true, DnsZoneUsability.Ready, "Ready")]);
        dns.Setup(p => p.UpsertAddressRecordAsync(
                It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DnsRecordWrite("record-1", true));
        var dnsFactory = new Mock<IDnsZoneProviderFactory>();
        dnsFactory.Setup(f => f.GetZoneProvider("cloudflare")).Returns(dns.Object);

        var addresses = new Mock<IServerAddressProvider>();
        addresses.Setup(a => a.TryGetServerAddressAsync(It.IsAny<ProviderCredentials>(), SharedServer, It.IsAny<CancellationToken>()))
            .ReturnsAsync(SharedAddress);
        var addressFactory = new Mock<IServerAddressProviderFactory>();
        addressFactory.Setup(f => f.GetServerAddressProvider("coolify")).Returns(addresses.Object);

        var tokens = new Mock<IProviderCredentialTokenService>();
        tokens.Setup(t => t.GetTokenAsync(It.IsAny<ProviderCredential>(), It.IsAny<CancellationToken>())).ReturnsAsync("packed");

        return new PlatformDomainService(
            db, Microsoft.Extensions.Options.Options.Create(options), dnsFactory.Object, addressFactory.Object,
            tokens.Object, new Mock<IDomainReconciliationScheduler>().Object, TimeProvider.System,
            NullLogger<PlatformDomainService>.Instance);
    }

    [Fact]
    public async Task LosingTheAllocationRace_TakesTheWinnersAddress_AndLeavesTheContextSaveable()
    {
        var race = new ConcurrentAllocation(() => NewContext(), _targetId, _userId);
        await using var deploy = NewContext(race);

        var line = await Service(deploy).EnsureOnDeployAsync(_targetId, CancellationToken.None);

        Assert.True(race.Fired);
        Assert.Contains("shop-winner.deployat.com", line, StringComparison.Ordinal);

        // What the orchestrator does next with the same scoped context: it must not rethrow the violation.
        await deploy.SaveChangesAsync();

        await using var check = NewContext();
        var record = Assert.Single(await check.PlatformDnsRecords.Where(r => r.DeployTargetId == _targetId).ToListAsync());
        Assert.Equal("shop-winner.deployat.com", record.Hostname);
        Assert.Equal("record-1", record.RecordId);
    }
}
