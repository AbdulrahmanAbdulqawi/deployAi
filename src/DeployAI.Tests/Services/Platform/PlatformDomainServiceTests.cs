using DeployAI.Api.Services;
using DeployAI.Api.Services.Platform;
using DeployAI.Core.Domains;
using DeployAI.Core.Providers;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace DeployAI.Tests.Services.Platform;

/// <summary>
/// Every app on DeployAt's servers gets <c>&lt;app&gt;.deployat.com</c> (plan item 6.6, D-R): an A record
/// DeployAt writes through the operator's own DNS account, pointed at the server the app actually runs
/// on, on every deploy rather than once. The single wildcard this replaces could point at one server only
/// (docs/gaps/domains-and-certificates.md), and a record written only at creation is the shape that left a
/// bought domain waiting out its deadline for a record DeployAt owed it.
/// </summary>
public class PlatformDomainServiceTests
{
    private const string SharedServer = "server-1";
    private const string SharedAddress = "203.0.113.10";
    private const string OperatorPacked = "operator-coolify-packed";

    private sealed class Harness
    {
        public required DeployAIDbContext Db { get; init; }
        public required PlatformDomainService Service { get; init; }
        public required Mock<IDnsZoneProvider> Dns { get; init; }
        public required Mock<IServerAddressProvider> Addresses { get; init; }
        public required Mock<IDomainReconciliationScheduler> Scheduler { get; init; }
        public required DeployTarget Target { get; init; }
        public required Guid UserId { get; init; }

        public PlatformDnsRecord? Record => Db.PlatformDnsRecords.AsNoTracking().SingleOrDefault(r => r.DeployTargetId == Target.Id);

        public List<ProjectDomain> Domains => Db.ProjectDomains.AsNoTracking().Where(d => d.DeployTargetId == Target.Id).ToList();
    }

    private static Harness Create(
        bool platform = true,
        bool dnsConfigured = true,
        string role = "website",
        string? targetServer = null,
        IReadOnlyList<DnsZone>? zones = null)
    {
        var db = new DeployAIDbContext(new DbContextOptionsBuilder<DeployAIDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);

        var userId = Guid.NewGuid();
        var credential = new ProviderCredential
        {
            Id = Guid.NewGuid(), UserId = userId, ProviderName = "coolify", TokenEncrypted = [], IsPlatform = platform
        };
        var project = new Project
        {
            Id = Guid.NewGuid(), UserId = userId, Name = "Shop", GitHubRepoFullName = "owner/shop", DefaultBranch = "main"
        };
        var target = new DeployTarget
        {
            Id = Guid.NewGuid(),
            ProjectId = project.Id,
            CredentialId = credential.Id,
            ProviderName = "coolify",
            ProviderProjectId = "app-uuid-1",
            CoolifyServerUuid = targetServer,
            ConfigJson = $$"""{"role":"{{role}}"}"""
        };
        db.ProviderCredentials.Add(credential);
        db.Projects.Add(project);
        db.DeployTargets.Add(target);
        db.SaveChanges();

        var options = new PlatformOptions
        {
            CoolifyUrl = "https://coolify.deployat.com", CoolifyToken = "operator-token", ServerUuid = SharedServer
        };
        if (dnsConfigured)
        {
            options.DnsProvider = "cloudflare";
            options.DnsCredentials["token"] = "operator-dns-token";
        }

        var dns = new Mock<IDnsZoneProvider>();
        dns.SetupGet(p => p.ProviderName).Returns("cloudflare");
        dns.Setup(p => p.PackCredential(It.IsAny<IReadOnlyDictionary<string, string>>()))
            .Returns((IReadOnlyDictionary<string, string> fields) => new ProviderCredentials(fields["token"]));
        dns.Setup(p => p.ListZonesAsync(It.IsAny<ProviderCredentials>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(zones ?? [new DnsZone("zone-deployat", "deployat.com", true, DnsZoneUsability.Ready, "Ready")]);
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
        tokens.Setup(t => t.GetTokenAsync(It.IsAny<ProviderCredential>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(OperatorPacked);

        var scheduler = new Mock<IDomainReconciliationScheduler>();

        var service = new PlatformDomainService(
            db,
            Microsoft.Extensions.Options.Options.Create(options),
            dnsFactory.Object,
            addressFactory.Object,
            tokens.Object,
            scheduler.Object,
            TimeProvider.System,
            NullLogger<PlatformDomainService>.Instance);

        return new Harness
        {
            Db = db, Service = service, Dns = dns, Addresses = addresses, Scheduler = scheduler, Target = target, UserId = userId
        };
    }

    private static void VerifyUpsert(Harness h, string address, Times times) =>
        h.Dns.Verify(p => p.UpsertAddressRecordAsync(
            It.Is<ProviderCredentials>(c => c.Token == "operator-dns-token"),
            "zone-deployat",
            It.Is<string>(host => host.EndsWith(".deployat.com")),
            address,
            It.IsAny<CancellationToken>()), times);

    [Fact]
    public async Task APlatformApp_GetsItsOwnAddress_WrittenAtItsServer_AndADomainOnItsWayToHttps()
    {
        var h = Create();

        var line = await h.Service.EnsureOnDeployAsync(h.Target.Id, CancellationToken.None);

        var record = Assert.IsType<PlatformDnsRecord>(h.Record);
        Assert.Matches("^shop-[a-z2-7]{6}$", record.Label);
        Assert.Equal($"{record.Label}.deployat.com", record.Hostname);
        Assert.Equal("zone-deployat", record.ZoneId);
        Assert.Equal("record-1", record.RecordId);
        Assert.Equal(SharedAddress, record.Address);
        VerifyUpsert(h, SharedAddress, Times.Once());

        var domain = Assert.Single(h.Domains);
        Assert.Equal(record.Hostname, domain.Hostname);
        Assert.Equal(DomainSource.PlatformSubdomain, domain.Source);
        // Pending: the https:// FQDN waits for the reconciler's DNS proof, like every other domain.
        Assert.Equal(DomainStatus.Pending, domain.Status);
        h.Scheduler.Verify(s => s.Start(domain.Id), Times.Once());

        Assert.NotNull(line);
        Assert.Contains(record.Hostname, line);
    }

    [Fact]
    public async Task EveryDeploy_RewritesTheRecord_KeepsTheLabel_AndDoesNotStartASecondReconciler()
    {
        var h = Create();

        await h.Service.EnsureOnDeployAsync(h.Target.Id, CancellationToken.None);
        var label = h.Record!.Label;
        await h.Service.EnsureOnDeployAsync(h.Target.Id, CancellationToken.None);

        Assert.Equal(label, h.Record!.Label);
        VerifyUpsert(h, SharedAddress, Times.Exactly(2));
        Assert.Single(h.Domains);
        h.Scheduler.Verify(s => s.Start(It.IsAny<Guid>()), Times.Once());
    }

    [Fact]
    public async Task AnAppOnTheUsersOwnCoolify_IsLeftAlone()
    {
        var h = Create(platform: false);

        var line = await h.Service.EnsureOnDeployAsync(h.Target.Id, CancellationToken.None);

        Assert.Null(line);
        Assert.Null(h.Record);
        Assert.Empty(h.Domains);
        h.Dns.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("database")]
    [InlineData("worker")]
    public async Task APartThatServesNoWebTraffic_GetsNoAddress(string role)
    {
        var h = Create(role: role);

        Assert.Null(await h.Service.EnsureOnDeployAsync(h.Target.Id, CancellationToken.None));
        Assert.Null(h.Record);
    }

    [Fact]
    public async Task WithoutTheOperatorsDns_TheDeployLogSaysSo_AndNothingIsAllocated()
    {
        var h = Create(dnsConfigured: false);

        var line = await h.Service.EnsureOnDeployAsync(h.Target.Id, CancellationToken.None);

        Assert.NotNull(line);
        Assert.Contains("Platform__DnsProvider", line);
        Assert.Null(h.Record);
        Assert.Empty(h.Domains);
        Assert.False(h.Service.IsConfigured);
    }

    [Fact]
    public async Task TheRecordPointsAtTheServerTheTargetRunsOn_NotTheSharedOne()
    {
        // A dedicated server (plan item 6.5) has its own address; keying off a constant would send the
        // app's name to the shared box, where nothing answers for it.
        var h = Create(targetServer: "dedicated-9");
        h.Addresses.Setup(a => a.TryGetServerAddressAsync(It.IsAny<ProviderCredentials>(), "dedicated-9", It.IsAny<CancellationToken>()))
            .ReturnsAsync("198.51.100.7");

        await h.Service.EnsureOnDeployAsync(h.Target.Id, CancellationToken.None);

        VerifyUpsert(h, "198.51.100.7", Times.Once());
        Assert.Equal("198.51.100.7", h.Record!.Address);
    }

    [Fact]
    public async Task AnAppThatMovedServer_IsProvenAgain_BeforeItsCertificateIsTrusted()
    {
        var h = Create();
        await h.Service.EnsureOnDeployAsync(h.Target.Id, CancellationToken.None);
        var seeded = h.Db.ProjectDomains.Single();
        seeded.Status = DomainStatus.Active;
        seeded.ExpectedAddress = "192.0.2.50";
        h.Db.SaveChanges();

        await h.Service.EnsureOnDeployAsync(h.Target.Id, CancellationToken.None);

        var domain = Assert.Single(h.Domains);
        Assert.Equal(DomainStatus.Pending, domain.Status);
        h.Scheduler.Verify(s => s.Start(domain.Id), Times.Exactly(2));
    }

    [Theory]
    [InlineData(DomainStatus.DnsFailed)]
    [InlineData(DomainStatus.DnsUnverifiable)]
    [InlineData(DomainStatus.CertificateFailed)]
    public async Task ADomainThatGaveUp_IsTriedAgainOnTheNextDeploy(DomainStatus gaveUp)
    {
        var h = Create();
        await h.Service.EnsureOnDeployAsync(h.Target.Id, CancellationToken.None);
        var seeded = h.Db.ProjectDomains.Single();
        seeded.Status = gaveUp;
        seeded.ExpectedAddress = SharedAddress;
        seeded.DeadlineAt = DateTimeOffset.UtcNow.AddHours(-1);
        h.Db.SaveChanges();

        await h.Service.EnsureOnDeployAsync(h.Target.Id, CancellationToken.None);

        var domain = Assert.Single(h.Domains);
        Assert.Equal(DomainStatus.Pending, domain.Status);
        Assert.Null(domain.DeadlineAt);
    }

    [Fact]
    public async Task AHealthyLiveDomain_IsLeftAlone()
    {
        var h = Create();
        await h.Service.EnsureOnDeployAsync(h.Target.Id, CancellationToken.None);
        var seeded = h.Db.ProjectDomains.Single();
        seeded.Status = DomainStatus.Active;
        seeded.ExpectedAddress = SharedAddress;
        h.Db.SaveChanges();

        await h.Service.EnsureOnDeployAsync(h.Target.Id, CancellationToken.None);

        Assert.Equal(DomainStatus.Active, Assert.Single(h.Domains).Status);
    }

    [Fact]
    public async Task ALabelAlreadyGivenToAnotherApp_IsNeverGivenAgain()
    {
        var h = Create();
        var taken = PlatformAppLabel.Build("Shop", h.Target.Id, "website");
        h.Db.PlatformDnsRecords.Add(new PlatformDnsRecord
        {
            Id = Guid.NewGuid(), DeployTargetId = Guid.NewGuid(), UserId = Guid.NewGuid(),
            Label = taken, Hostname = $"{taken}.deployat.com"
        });
        h.Db.SaveChanges();

        await h.Service.EnsureOnDeployAsync(h.Target.Id, CancellationToken.None);

        Assert.NotEqual(taken, h.Record!.Label);
        Assert.StartsWith(taken, h.Record!.Label);
    }

    [Fact]
    public async Task WhenTheOperatorsAccountDoesNotServeTheDomain_NothingIsWritten_AndNoDomainWaitsOnIt()
    {
        var h = Create(zones: [new DnsZone("zone-other", "example.org", true, DnsZoneUsability.Ready, "Ready")]);

        var line = await h.Service.EnsureOnDeployAsync(h.Target.Id, CancellationToken.None);

        Assert.Contains("deployat.com", line);
        h.Dns.Verify(p => p.UpsertAddressRecordAsync(
            It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never());
        Assert.Null(h.Record!.RecordId);
        Assert.Empty(h.Domains);
    }

    [Fact]
    public async Task AWriteThatFails_IsReported_NotThrown()
    {
        var h = Create();
        h.Dns.Setup(p => p.UpsertAddressRecordAsync(
                It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("boom"));

        var line = await h.Service.EnsureOnDeployAsync(h.Target.Id, CancellationToken.None);

        Assert.NotNull(line);
        Assert.Contains("could not", line, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(h.Domains);
    }

    [Fact]
    public async Task IsWrittenAt_IsTrueOnlyForTheAddressLastWritten()
    {
        var h = Create();
        await h.Service.EnsureOnDeployAsync(h.Target.Id, CancellationToken.None);

        Assert.True(await h.Service.IsWrittenAtAsync(h.Target.Id, SharedAddress, CancellationToken.None));
        Assert.False(await h.Service.IsWrittenAtAsync(h.Target.Id, "192.0.2.1", CancellationToken.None));
    }

    [Fact]
    public async Task Release_DeletesTheRecord_AndForgetsIt()
    {
        var h = Create();
        await h.Service.EnsureOnDeployAsync(h.Target.Id, CancellationToken.None);
        h.Dns.Setup(p => p.DeleteRecordAsync(It.IsAny<ProviderCredentials>(), "zone-deployat", "record-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        await h.Service.ReleaseAsync([h.Target.Id], CancellationToken.None);

        h.Dns.Verify(p => p.DeleteRecordAsync(
            It.Is<ProviderCredentials>(c => c.Token == "operator-dns-token"), "zone-deployat", "record-1", It.IsAny<CancellationToken>()), Times.Once());
        Assert.Null(h.Record);
    }

    [Fact]
    public async Task AReleaseThatFails_KeepsTheRow_SoTheSweepTriesAgain()
    {
        var h = Create();
        await h.Service.EnsureOnDeployAsync(h.Target.Id, CancellationToken.None);
        h.Dns.Setup(p => p.DeleteRecordAsync(It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("down"));

        await h.Service.ReleaseAsync([h.Target.Id], CancellationToken.None);

        Assert.NotNull(h.Record);
    }

    [Fact]
    public async Task TheSweep_ReleasesTheRecordsOfAppsThatAreGone_AndOnlyThose()
    {
        var h = Create();
        await h.Service.EnsureOnDeployAsync(h.Target.Id, CancellationToken.None);
        var removedTarget = new DeployTarget
        {
            Id = Guid.NewGuid(), ProjectId = h.Target.ProjectId, CredentialId = h.Target.CredentialId,
            ProviderName = "coolify", ProviderProjectId = "app-uuid-2", RemovedAt = DateTimeOffset.UtcNow
        };
        h.Db.DeployTargets.Add(removedTarget);
        h.Db.PlatformDnsRecords.AddRange(
            new PlatformDnsRecord
            {
                Id = Guid.NewGuid(), DeployTargetId = removedTarget.Id, Label = "gone-aaaaaa", Hostname = "gone-aaaaaa.deployat.com",
                ZoneId = "zone-deployat", RecordId = "record-removed"
            },
            new PlatformDnsRecord
            {
                Id = Guid.NewGuid(), DeployTargetId = Guid.NewGuid(), Label = "deleted-bbbbbb", Hostname = "deleted-bbbbbb.deployat.com",
                ZoneId = "zone-deployat", RecordId = "record-deleted"
            });
        h.Db.SaveChanges();
        h.Dns.Setup(p => p.DeleteRecordAsync(It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var released = await h.Service.ReleaseOrphansAsync(CancellationToken.None);

        Assert.Equal(2, released);
        h.Dns.Verify(p => p.DeleteRecordAsync(It.IsAny<ProviderCredentials>(), "zone-deployat", "record-removed", It.IsAny<CancellationToken>()), Times.Once());
        h.Dns.Verify(p => p.DeleteRecordAsync(It.IsAny<ProviderCredentials>(), "zone-deployat", "record-deleted", It.IsAny<CancellationToken>()), Times.Once());
        h.Dns.Verify(p => p.DeleteRecordAsync(It.IsAny<ProviderCredentials>(), It.IsAny<string>(), "record-1", It.IsAny<CancellationToken>()), Times.Never());
        Assert.Equal(1, h.Db.PlatformDnsRecords.Count());
    }

    [Fact]
    public void ANameUnderThePlatformDomain_IsAPlatformName_OnlyOnceDeployAtWritesThatZone()
    {
        Assert.True(Create().Service.IsPlatformHostname("anything.deployat.com"));
        Assert.False(Create().Service.IsPlatformHostname("shop.example.com"));
        Assert.False(Create(dnsConfigured: false).Service.IsPlatformHostname("anything.deployat.com"));
    }
}
