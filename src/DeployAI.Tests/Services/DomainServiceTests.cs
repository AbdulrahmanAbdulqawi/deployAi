using DeployAI.Api.Services;
using DeployAI.Api.Services.Platform;
using DeployAI.Core.Deployments;
using DeployAI.Core.Domains;
using DeployAI.Core.Exceptions;
using DeployAI.Core.Providers;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace DeployAI.Tests.Services;

/// <summary>
/// The gate this whole feature exists for: a domain is never written to the provider with an
/// https:// scheme until DNS has been shown to reach the server. Writing it early makes the proxy
/// start a certificate challenge that cannot succeed, which spends one of Let's Encrypt's five
/// failed validations an hour and leaves a self-signed certificate serving behind a deploy that
/// reported success.
/// </summary>
public class DomainServiceTests
{
    private const string ServerIp = "46.225.80.188";
    private const string Hostname = "app.example.com";

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Harness
    {
        public required DeployAIDbContext Db { get; init; }
        public required DomainService Service { get; init; }
        public required Mock<IDnsResolver> Dns { get; init; }
        public required Mock<ICertificateInspector> Certificates { get; init; }
        public required Mock<IApplicationDomainAssignment> Assignment { get; init; }
        public required Mock<IDeploymentOrchestrator> Orchestrator { get; init; }
        public required FixedClock Clock { get; init; }
        public required Guid DomainId { get; init; }

        public ProjectDomain Domain => Db.ProjectDomains.AsTracking().First(d => d.Id == DomainId);
    }

    private static Harness CreateHarness(
        DomainStatus status,
        string? expectedAddress = ServerIp,
        Mock<IDnsZoneProvider>? zoneProvider = null,
        DomainSource source = DomainSource.UserProvided,
        string hostname = Hostname,
        Mock<IDnsZoneProvider>? secondZoneProvider = null,
        Mock<IPlatformDomainService>? platformDomains = null,
        AppOptions? app = null,
        string? platformRecordHostname = null)
    {
        var db = new DeployAIDbContext(new DbContextOptionsBuilder<DeployAIDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);

        var userId = Guid.NewGuid();
        var credential = new ProviderCredential
        {
            Id = Guid.NewGuid(), UserId = userId, ProviderName = "coolify", TokenEncrypted = [],
            IsPlatform = platformRecordHostname is not null
        };
        var project = new Project
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            Name = "breeze",
            GitHubRepoFullName = "owner/breeze",
            DefaultBranch = "main"
        };
        var target = new DeployTarget
        {
            Id = Guid.NewGuid(),
            ProjectId = project.Id,
            CredentialId = credential.Id,
            ProviderName = "coolify",
            ProviderProjectId = "app-compose",
            ConfigJson = """{"role":"website","composeFileLocation":"docker-compose.coolify.yml","domainServiceName":"web"}"""
        };
        var domain = new ProjectDomain
        {
            Id = Guid.NewGuid(),
            ProjectId = project.Id,
            DeployTargetId = target.Id,
            Hostname = hostname,
            DisplayHostname = hostname,
            Status = status,
            Source = source,
            ExpectedAddress = expectedAddress,
            StatusMessage = "seeded"
        };

        db.ProviderCredentials.Add(credential);

        // Only seeded when a test supplies a zone provider, so every existing test keeps the
        // no-DNS-account path it was written against.
        if (zoneProvider is not null)
        {
            db.ProviderCredentials.Add(new ProviderCredential
            {
                Id = Guid.NewGuid(),
                UserId = userId,
                ProviderName = "porkbun",
                Kind = CredentialKind.Dns,
                Label = "Default",
                TokenEncrypted = [],
                IsValid = true
            });
        }

        if (secondZoneProvider is not null)
        {
            db.ProviderCredentials.Add(new ProviderCredential
            {
                Id = Guid.NewGuid(),
                UserId = userId,
                ProviderName = "cloudflare",
                Kind = CredentialKind.Dns,
                Label = "Default",
                TokenEncrypted = [],
                IsValid = true
            });
        }

        db.Projects.Add(project);
        db.DeployTargets.Add(target);
        db.ProjectDomains.Add(domain);
        if (platformRecordHostname is not null)
        {
            // The address 6.6 gave this target: only a domain with exactly this name is DeployAt's to manage.
            db.PlatformDnsRecords.Add(new PlatformDnsRecord
            {
                Id = Guid.NewGuid(), DeployTargetId = target.Id, UserId = userId,
                Label = platformRecordHostname.Split('.')[0], Hostname = platformRecordHostname
            });
        }

        db.SaveChanges();

        var dns = new Mock<IDnsResolver>();
        var certificates = new Mock<ICertificateInspector>();
        var assignment = new Mock<IApplicationDomainAssignment>();
        assignment.SetupGet(a => a.ProviderName).Returns("coolify");
        assignment
            .Setup(a => a.ReadAssignedDomainsAsync(
                It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(AssignedDomainRead.Unavailable);

        var assignments = new Mock<IApplicationDomainAssignmentFactory>();
        assignments.Setup(f => f.GetDomainAssignment("coolify")).Returns(assignment.Object);

        var addresses = new Mock<IServerAddressProvider>();
        addresses
            .Setup(a => a.TryGetServerAddressAsync(
                It.IsAny<ProviderCredentials>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ServerIp);
        var addressFactory = new Mock<IServerAddressProviderFactory>();
        addressFactory.Setup(f => f.GetServerAddressProvider("coolify")).Returns(addresses.Object);

        var tokens = new Mock<IProviderCredentialTokenService>();
        tokens
            .Setup(t => t.GetTokenAsync(It.IsAny<ProviderCredential>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("token");

        var orchestrator = new Mock<IDeploymentOrchestrator>();
        var clock = new FixedClock(DateTimeOffset.Parse("2026-08-16T12:00:00Z"));

        var zoneFactory = new Mock<IDnsZoneProviderFactory>();
        if (zoneProvider is not null)
        {
            zoneProvider.SetupGet(p => p.ProviderName).Returns("porkbun");
            zoneFactory.Setup(f => f.GetZoneProvider("porkbun")).Returns(zoneProvider.Object);
        }

        if (secondZoneProvider is not null)
        {
            secondZoneProvider.SetupGet(p => p.ProviderName).Returns("cloudflare");
            zoneFactory.Setup(f => f.GetZoneProvider("cloudflare")).Returns(secondZoneProvider.Object);
        }

        return new Harness
        {
            Db = db,
            Dns = dns,
            Certificates = certificates,
            Assignment = assignment,
            Orchestrator = orchestrator,
            Clock = clock,
            DomainId = domain.Id,
            Service = new DomainService(
                db,
                dns.Object,
                certificates.Object,
                addressFactory.Object,
                assignments.Object,
                zoneFactory.Object,
                tokens.Object,
                orchestrator.Object,
                Mock.Of<IDomainReconciliationScheduler>(),
                Microsoft.Extensions.Options.Options.Create(app ?? new AppOptions()),
                clock,
                NullLogger<DomainService>.Instance,
                platformDomains?.Object)
        };
    }

    private static DnsCheckResult DnsPointingAt(string address) =>
        DnsObservationCombiner.Combine(
            Hostname, ServerIp, [new DnsObservation("1.1.1.1", true, [address])]);

    private static DnsCheckResult DnsUnanswered() =>
        DnsObservationCombiner.Combine(
            Hostname, ServerIp, [DnsObservation.Unreachable("1.1.1.1", "timed out")]);

    private static CertificateInspection Certificate(CertificateOutcome outcome) =>
        new(Hostname, outcome, "issuer", "subject", null, DateTimeOffset.UtcNow.AddDays(89), [], ["finding"]);

    private static Mock<IDnsZoneProvider> ZoneProviderHolding(string zoneName)
    {
        var provider = new Mock<IDnsZoneProvider>();
        provider
            .Setup(p => p.ListZonesAsync(It.IsAny<ProviderCredentials>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new DnsZone(zoneName, zoneName, true, DnsZoneUsability.Ready, "Ready.")]);
        provider
            .Setup(p => p.UpsertAddressRecordAsync(
                It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DnsRecordWrite("rec-1", true));
        return provider;
    }

    // Found by buying a domain through the UI and watching it wait for a record DeployAI was
    // supposed to write. The zone listing had not caught up with the registration when the first
    // tick ran, so the one write attempt found nothing and the domain sat in DnsPending until its
    // deadline -- on the very path that sells the user the domain. Buying and attaching are
    // seconds apart, so this race is the normal case there, not an unlucky one.
    [Fact]
    public async Task ReconcileOnceAsync_WritesTheRecordOnALaterTick_WhenTheZoneWasNotListableYet()
    {
        var zones = ZoneProviderHolding("example.com");
        var harness = CreateHarness(DomainStatus.DnsPending, zoneProvider: zones);
        harness.Dns
            .Setup(d => d.CheckAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(DnsUnanswered());

        await harness.Service.ReconcileOnceAsync(harness.DomainId, CancellationToken.None);

        var domain = harness.Domain;
        Assert.Equal(DomainSource.ManagedZone, domain.Source);
        Assert.Equal("example.com", domain.ZoneId);
        Assert.Equal("rec-1", domain.ManagedRecordId);
    }

    // Once the record is DeployAI's own it carries a short TTL, so the hour meant for someone
    // editing DNS by hand would spend fifty minutes past the point it became a provider problem.
    [Fact]
    public async Task ReconcileOnceAsync_ShortensTheDeadline_OnceItHasWrittenTheRecordItself()
    {
        var zones = ZoneProviderHolding("example.com");
        var harness = CreateHarness(DomainStatus.DnsPending, zoneProvider: zones);
        harness.Domain.DeadlineAt = harness.Clock.Now.AddMinutes(55);
        harness.Db.SaveChanges();
        harness.Dns
            .Setup(d => d.CheckAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(DnsUnanswered());

        await harness.Service.ReconcileOnceAsync(harness.DomainId, CancellationToken.None);

        Assert.Equal(
            harness.Clock.Now.Add(DomainReconciliation.ManagedDnsDeadline), harness.Domain.DeadlineAt);
    }

    // Retrying must not mean re-listing every tick forever. Porkbun rate-limits, and once the
    // record is ours there is nothing left to discover.
    [Fact]
    public async Task ReconcileOnceAsync_StopsLookingForAZone_OnceTheRecordIsAlreadyManaged()
    {
        var zones = ZoneProviderHolding("example.com");
        var harness = CreateHarness(
            DomainStatus.DnsPending, zoneProvider: zones, source: DomainSource.ManagedZone);
        harness.Dns
            .Setup(d => d.CheckAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(DnsUnanswered());

        await harness.Service.ReconcileOnceAsync(harness.DomainId, CancellationToken.None);

        zones.Verify(
            p => p.ListZonesAsync(It.IsAny<ProviderCredentials>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    // Two connected accounts could each cover the hostname, and the loop took whichever the
    // database happened to return first — an order nothing pins down, so the same setup could
    // write into a different account between runs. The more specific zone is the one that is
    // actually serving the name, so it wins regardless of which account holds it.
    [Fact]
    public async Task ReconcileOnceAsync_PrefersTheMoreSpecificZone_AcrossTwoConnectedAccounts()
    {
        var broad = ZoneProviderHolding("example.com");
        var specific = ZoneProviderHolding("sub.example.com");
        var harness = CreateHarness(
            DomainStatus.DnsPending, hostname: "app.sub.example.com",
            zoneProvider: broad, secondZoneProvider: specific);
        harness.Dns
            .Setup(d => d.CheckAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(DnsUnanswered());

        await harness.Service.ReconcileOnceAsync(harness.DomainId, CancellationToken.None);

        Assert.Equal("sub.example.com", harness.Domain.ZoneId);
        broad.Verify(
            p => p.UpsertAddressRecordAsync(
                It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    // The single most important assertion in this feature.
    [Theory]
    [InlineData("203.0.113.10")]
    [InlineData("104.16.132.229")]
    public async Task ReconcileOnceAsync_NeverAssignsTheDomain_WhileDnsPointsElsewhere(string observed)
    {
        var harness = CreateHarness(DomainStatus.DnsPending);
        harness.Dns
            .Setup(d => d.CheckAsync(Hostname, ServerIp, It.IsAny<CancellationToken>()))
            .ReturnsAsync(DnsPointingAt(observed));

        await harness.Service.ReconcileOnceAsync(harness.DomainId, CancellationToken.None);

        harness.Assignment.Verify(a => a.AssignApplicationDomainAsync(
                It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Never);
        Assert.Equal(DomainStatus.DnsPending, harness.Domain.Status);
    }

    [Fact]
    public async Task ReconcileOnceAsync_NeverAssignsTheDomain_WhenDnsCouldNotBeChecked()
    {
        var harness = CreateHarness(DomainStatus.DnsPending);
        harness.Dns
            .Setup(d => d.CheckAsync(Hostname, ServerIp, It.IsAny<CancellationToken>()))
            .ReturnsAsync(DnsUnanswered());

        await harness.Service.ReconcileOnceAsync(harness.DomainId, CancellationToken.None);

        harness.Assignment.Verify(a => a.AssignApplicationDomainAsync(
                It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ReconcileOnceAsync_AdvancesToVerified_WhenDnsReachesTheServer()
    {
        var harness = CreateHarness(DomainStatus.DnsPending);
        harness.Dns
            .Setup(d => d.CheckAsync(Hostname, ServerIp, It.IsAny<CancellationToken>()))
            .ReturnsAsync(DnsPointingAt(ServerIp));

        var result = await harness.Service.ReconcileOnceAsync(harness.DomainId, CancellationToken.None);

        Assert.Equal(DomainStatus.DnsVerified, result.Status);
        Assert.True(result.ShouldContinue);
    }

    // The scheme is the request for a certificate, so it is only ever written once DNS has earned
    // it -- and it must be https, or the certificate is never requested at all.
    [Fact]
    public async Task ReconcileOnceAsync_WritesTheHttpsScheme_OnceDnsIsVerified()
    {
        var harness = CreateHarness(DomainStatus.DnsVerified);

        await harness.Service.ReconcileOnceAsync(harness.DomainId, CancellationToken.None);

        harness.Assignment.Verify(a => a.AssignApplicationDomainAsync(
                It.IsAny<ProviderCredentials>(),
                "app-compose",
                $"https://{Hostname}",
                "web",
                true,
                It.IsAny<CancellationToken>()),
            Times.Once);
        Assert.Equal(DomainStatus.Assigned, harness.Domain.Status);
    }

    // Coolify has shipped a version where this PATCH returned success without persisting.
    [Fact]
    public async Task ReconcileOnceAsync_StaysUnassigned_WhenTheReadBackShowsTheDomainDidNotStick()
    {
        var harness = CreateHarness(DomainStatus.DnsVerified);
        harness.Assignment
            .Setup(a => a.ReadAssignedDomainsAsync(
                It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AssignedDomainRead(true, []));

        var result = await harness.Service.ReconcileOnceAsync(harness.DomainId, CancellationToken.None);

        Assert.Equal(DomainStatus.DnsVerified, result.Status);
        Assert.True(result.ShouldContinue);
    }

    // A read-back that could not run is not a read-back that found nothing. Treating the two the
    // same would stall every domain on a provider whose response shape we cannot parse.
    [Fact]
    public async Task ReconcileOnceAsync_ProceedsAnyway_WhenTheReadBackCouldNotHappen()
    {
        var harness = CreateHarness(DomainStatus.DnsVerified);
        harness.Assignment
            .Setup(a => a.ReadAssignedDomainsAsync(
                It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(AssignedDomainRead.Unavailable);

        var result = await harness.Service.ReconcileOnceAsync(harness.DomainId, CancellationToken.None);

        Assert.Equal(DomainStatus.Assigned, result.Status);
    }

    // The proxy only routes a newly attached domain after a deploy, and that deploy re-runs the
    // post-deploy assignment -- which would wake this reconciler into triggering another.
    [Fact]
    public async Task ReconcileOnceAsync_TriggersTheRoutingDeployOnlyOnce()
    {
        var harness = CreateHarness(DomainStatus.Assigned);

        await harness.Service.ReconcileOnceAsync(harness.DomainId, CancellationToken.None);

        var domain = harness.Domain;
        domain.Status = DomainStatus.Assigned;
        harness.Db.SaveChanges();

        await harness.Service.ReconcileOnceAsync(harness.DomainId, CancellationToken.None);

        harness.Orchestrator.Verify(o => o.TriggerTargetAsync(
                It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<string>(),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task ReconcileOnceAsync_GoesActive_WhenARealCertificateIsServed()
    {
        var harness = CreateHarness(DomainStatus.CertificatePending);
        harness.Certificates
            .Setup(c => c.InspectAsync(Hostname, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Certificate(CertificateOutcome.Valid));

        var result = await harness.Service.ReconcileOnceAsync(harness.DomainId, CancellationToken.None);

        Assert.Equal(DomainStatus.Active, result.Status);
        Assert.False(result.ShouldContinue);
    }

    [Fact]
    public async Task ReconcileOnceAsync_KeepsWaiting_WhileTheProxyStillServesItsFallbackCertificate()
    {
        var harness = CreateHarness(DomainStatus.CertificatePending);
        harness.Certificates
            .Setup(c => c.InspectAsync(Hostname, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Certificate(CertificateOutcome.ProxyDefault));

        var result = await harness.Service.ReconcileOnceAsync(harness.DomainId, CancellationToken.None);

        Assert.Equal(DomainStatus.CertificatePending, result.Status);
        Assert.True(result.ShouldContinue);
    }

    // A step that threw is a step that did not happen. Failing the domain on it would report a
    // transient provider error as the user's DNS being wrong.
    [Fact]
    public async Task ReconcileOnceAsync_KeepsTheDomainAlive_WhenACheckThrows()
    {
        var harness = CreateHarness(DomainStatus.DnsPending);
        harness.Dns
            .Setup(d => d.CheckAsync(Hostname, ServerIp, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("resolver exploded"));

        var result = await harness.Service.ReconcileOnceAsync(harness.DomainId, CancellationToken.None);

        Assert.Equal(DomainStatus.DnsPending, result.Status);
        Assert.True(result.ShouldContinue);
        Assert.DoesNotContain("exploded", harness.Domain.StatusMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ReconcileOnceAsync_ReadsTheServerAddress_BeforeAskingWhereTheDomainPoints()
    {
        var harness = CreateHarness(DomainStatus.Pending, expectedAddress: null);

        var result = await harness.Service.ReconcileOnceAsync(harness.DomainId, CancellationToken.None);

        Assert.Equal(DomainStatus.DnsPending, result.Status);
        Assert.Equal(ServerIp, harness.Domain.ExpectedAddress);
        Assert.NotNull(harness.Domain.DeadlineAt);
    }

    [Fact]
    public async Task ReconcileOnceAsync_DoesNothing_ForADomainThatHasAlreadyFinished()
    {
        var harness = CreateHarness(DomainStatus.Active);

        var result = await harness.Service.ReconcileOnceAsync(harness.DomainId, CancellationToken.None);

        Assert.False(result.ShouldContinue);
        harness.Dns.Verify(d => d.CheckAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AttachAsync_RejectsADomainThatCouldNeverWork()
    {
        var harness = CreateHarness(DomainStatus.Pending);
        var target = harness.Db.DeployTargets.First();

        var ex = await Assert.ThrowsAsync<DeployAIException>(() => harness.Service.AttachAsync(
            harness.Db.Projects.First().UserId, target.ProjectId, target.Id, "*.example.com",
            CancellationToken.None));

        Assert.Equal("domain_invalid", ex.ErrorCode);
    }

    [Fact]
    public async Task AttachAsync_StoresTheNormalizedNameAndWhatTheUserTyped()
    {
        var harness = CreateHarness(DomainStatus.Pending);
        var target = harness.Db.DeployTargets.First();

        var view = await harness.Service.AttachAsync(
            harness.Db.Projects.First().UserId, target.ProjectId, target.Id,
            "  HTTPS://Shop.Example.COM/cart  ", CancellationToken.None);

        Assert.Equal("shop.example.com", view.Hostname);
        Assert.Equal("HTTPS://Shop.Example.COM/cart", view.DisplayHostname);
        Assert.Equal(DomainStatus.Pending, view.Status);
    }

    // ---- Plan item 6.6: an address on DeployAt's own domain ----

    private const string PlatformHost = "breeze-k3x9q2.deployat.com";

    private static Mock<IPlatformDomainService> PlatformDomains(PlatformRecordOutcome? write = null, bool writtenAt = false)
    {
        var platform = new Mock<IPlatformDomainService>();
        platform.Setup(p => p.IsPlatformHostname(It.IsAny<string>()))
            .Returns((string host) => host.EndsWith(".deployat.com", StringComparison.OrdinalIgnoreCase));
        platform.Setup(p => p.WriteRecordAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(write ?? new PlatformRecordOutcome(PlatformHost, ServerIp, true, "written"));
        platform.Setup(p => p.IsWrittenAtAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(writtenAt);
        return platform;
    }

    // On DeployAt's shared servers every app's record points at the same machine, so a name under
    // deployat.com attached by hand to one user's app would pass the DNS check and could be routed to it
    // before the app the name was given to claimed it. Only DeployAt gives those names out.
    [Fact]
    public async Task AttachAsync_RefusesANameUnderThePlatformDomain()
    {
        var harness = CreateHarness(DomainStatus.Pending, platformDomains: PlatformDomains());
        var target = harness.Db.DeployTargets.First();

        var ex = await Assert.ThrowsAsync<DeployAIException>(() => harness.Service.AttachAsync(
            harness.Db.Projects.First().UserId, target.ProjectId, target.Id, "someone-else-abc123.deployat.com",
            CancellationToken.None));

        Assert.Equal("domain_reserved", ex.ErrorCode);
    }

    [Fact]
    public async Task APlatformDomain_IsWrittenThroughDeployAtsOwnDns_AndWaitsOnlyTheShortDeadline()
    {
        var platform = PlatformDomains();
        var harness = CreateHarness(
            DomainStatus.Pending, expectedAddress: null, source: DomainSource.PlatformSubdomain,
            hostname: PlatformHost, platformRecordHostname: PlatformHost, platformDomains: platform);

        await harness.Service.ReconcileOnceAsync(harness.DomainId, CancellationToken.None);

        var domain = harness.Domain;
        platform.Verify(p => p.WriteRecordAsync(domain.DeployTargetId, It.IsAny<CancellationToken>()), Times.Once());
        Assert.Equal(DomainStatus.DnsPending, domain.Status);
        Assert.Equal(ServerIp, domain.ExpectedAddress);
        Assert.Equal(DomainSource.PlatformSubdomain, domain.Source);
        Assert.Equal(harness.Clock.Now.Add(DomainReconciliation.ManagedDnsDeadline), domain.DeadlineAt);
    }

    [Fact]
    public async Task APlatformDomainWithNoServerAddress_StopsAsUnverifiable_RatherThanGuessing()
    {
        var platform = PlatformDomains(new PlatformRecordOutcome(PlatformHost, null, false, "no address"));
        var harness = CreateHarness(
            DomainStatus.Pending, expectedAddress: null, source: DomainSource.PlatformSubdomain,
            hostname: PlatformHost, platformRecordHostname: PlatformHost, platformDomains: platform);

        await harness.Service.ReconcileOnceAsync(harness.DomainId, CancellationToken.None);

        Assert.Equal(DomainStatus.DnsUnverifiable, harness.Domain.Status);
    }

    // The buy-a-domain incident, for DeployAt's own zone: a write tried only once, in Pending, left the
    // domain waiting out its deadline for a record DeployAt owed it. Every DnsPending tick retries until
    // the record stands at the address being checked.
    [Fact]
    public async Task APlatformRecordNotYetWritten_IsRetriedOnEveryDnsTick()
    {
        var platform = PlatformDomains(writtenAt: false);
        var harness = CreateHarness(
            DomainStatus.DnsPending, source: DomainSource.PlatformSubdomain, hostname: PlatformHost, platformRecordHostname: PlatformHost, platformDomains: platform);
        harness.Dns
            .Setup(d => d.CheckAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(DnsUnanswered());

        await harness.Service.ReconcileOnceAsync(harness.DomainId, CancellationToken.None);

        platform.Verify(p => p.WriteRecordAsync(harness.Domain.DeployTargetId, It.IsAny<CancellationToken>()), Times.Once());
    }

    [Fact]
    public async Task APlatformRecordAlreadyStanding_IsNotRewrittenOnEveryTick()
    {
        var platform = PlatformDomains(writtenAt: true);
        var harness = CreateHarness(
            DomainStatus.DnsPending, source: DomainSource.PlatformSubdomain, hostname: PlatformHost, platformRecordHostname: PlatformHost, platformDomains: platform);
        harness.Dns
            .Setup(d => d.CheckAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(DnsUnanswered());

        await harness.Service.ReconcileOnceAsync(harness.DomainId, CancellationToken.None);

        platform.Verify(p => p.WriteRecordAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never());
    }

    [Fact]
    public async Task APlatformDomain_CannotBeRemovedByHand()
    {
        var harness = CreateHarness(
            DomainStatus.Active, source: DomainSource.PlatformSubdomain, hostname: PlatformHost, platformRecordHostname: PlatformHost, platformDomains: PlatformDomains());

        var ex = await Assert.ThrowsAsync<DeployAIException>(() => harness.Service.RemoveAsync(
            harness.Db.Projects.First().UserId, harness.DomainId, CancellationToken.None));

        Assert.Equal("domain_platform_managed", ex.ErrorCode);
        Assert.NotNull(harness.Db.ProjectDomains.FirstOrDefault(d => d.Id == harness.DomainId));
    }

    // Names under the platform domain existed before 6.6: the old wildcard flow gave them out with the same
    // PlatformSubdomain source, possibly on a user's own Coolify. Treating every such name as 6.6's made it
    // unremovable, sent its Pending tick to write the record of a different hostname (or none), and left it
    // stuck DnsUnverifiable. Only the exact name 6.6 recorded for the target, on DeployAt's servers, is managed.
    private const string WildcardHost = "breeze.deployat.com";

    [Theory]
    [InlineData(null)]
    [InlineData(PlatformHost)]
    public async Task AnOlderNameUnderThePlatformDomain_IsReconciledAsBefore6_6(string? recordedForTheTarget)
    {
        var platform = PlatformDomains();
        var harness = CreateHarness(
            DomainStatus.Pending, expectedAddress: null, source: DomainSource.PlatformSubdomain,
            hostname: WildcardHost, platformRecordHostname: recordedForTheTarget, platformDomains: platform);

        await harness.Service.ReconcileOnceAsync(harness.DomainId, CancellationToken.None);

        platform.Verify(p => p.WriteRecordAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never());
        Assert.Equal(DomainStatus.DnsPending, harness.Domain.Status);
        Assert.Equal(ServerIp, harness.Domain.ExpectedAddress);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(PlatformHost)]
    public async Task AnOlderNameUnderThePlatformDomain_CanStillBeRemoved(string? recordedForTheTarget)
    {
        var harness = CreateHarness(
            DomainStatus.Active, source: DomainSource.PlatformSubdomain, hostname: WildcardHost,
            platformRecordHostname: recordedForTheTarget, platformDomains: PlatformDomains());

        await harness.Service.RemoveAsync(harness.Db.Projects.First().UserId, harness.DomainId, CancellationToken.None);

        Assert.Null(harness.Db.ProjectDomains.FirstOrDefault(d => d.Id == harness.DomainId));
    }

    // The old wildcard suggestion (App__PlatformDomain) on the same zone DeployAt now writes per app would
    // offer a name that attaching then refuses. Per-app records replace the wildcard there.
    [Fact]
    public async Task TheWildcardSuggestion_IsNotOffered_ForTheZoneDeployAtNowWritesPerApp()
    {
        var harness = CreateHarness(
            DomainStatus.Pending, platformDomains: PlatformDomains(), app: new AppOptions { PlatformDomain = "deployat.com" });

        var suggestion = await harness.Service.SuggestPlatformSubdomainAsync(
            harness.Db.Projects.First().UserId, harness.Db.Projects.First().Id, CancellationToken.None);

        Assert.Null(suggestion);
    }

    [Fact]
    public async Task TheWildcardSuggestion_IsStillOffered_ForAnotherZone()
    {
        var harness = CreateHarness(
            DomainStatus.Pending, platformDomains: PlatformDomains(), app: new AppOptions { PlatformDomain = "apps.example.net" });

        var suggestion = await harness.Service.SuggestPlatformSubdomainAsync(
            harness.Db.Projects.First().UserId, harness.Db.Projects.First().Id, CancellationToken.None);

        Assert.Equal("breeze.apps.example.net", suggestion);
    }
}
