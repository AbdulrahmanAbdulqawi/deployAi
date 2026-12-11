using DeployAI.Api.Services.Checks;
using DeployAI.Api.Services.Platform;
using DeployAI.Core.Deployments;
using DeployAI.Core.Domains;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Moq;

namespace DeployAI.Tests.Services.Platform;

/// <summary>
/// The hourly sweep re-checks a live <c>&lt;app&gt;.deployat.com</c> like any other domain, and because the
/// record is DeployAt's own, a record found pointing elsewhere is rewritten rather than only reported
/// (plan item 6.6). A user's own domain is still only reported: its zone is theirs.
/// </summary>
public class PlatformDomainHealthCheckTests
{
    private const string ServerIp = "203.0.113.10";

    private static (DomainHealthCheck Check, Mock<IPlatformDomainService> Platform, ProjectCheckContext Context) Create(
        DomainSource source, string resolvesTo, PlatformRecordOutcome? rewrite = null)
    {
        var db = new DeployAIDbContext(new DbContextOptionsBuilder<DeployAIDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options);
        var project = new Project { Id = Guid.NewGuid(), UserId = Guid.NewGuid(), Name = "Shop", GitHubRepoFullName = "o/shop" };
        var targetId = Guid.NewGuid();
        var hostname = source == DomainSource.PlatformSubdomain ? "shop-k3x9q2.deployat.com" : "shop.example.com";
        db.Projects.Add(project);
        db.ProjectDomains.Add(new ProjectDomain
        {
            Id = Guid.NewGuid(), ProjectId = project.Id, DeployTargetId = targetId, Hostname = hostname,
            DisplayHostname = hostname, Source = source, Status = DomainStatus.Active, ExpectedAddress = ServerIp
        });
        db.SaveChanges();

        var certificates = new Mock<ICertificateInspector>();
        certificates.Setup(c => c.InspectAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string host, CancellationToken _) =>
                new CertificateInspection(host, CertificateOutcome.Valid, "R3", host, null, DateTimeOffset.UtcNow.AddDays(60), [host], []));

        var dns = new Mock<IDnsResolver>();
        dns.Setup(d => d.CheckAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string host, string expected, CancellationToken _) =>
                DnsObservationCombiner.Combine(host, expected, [new DnsObservation("1.1.1.1", true, [resolvesTo])]));

        var platform = new Mock<IPlatformDomainService>();
        platform.Setup(p => p.IsPlatformHostname(It.IsAny<string>()))
            .Returns((string host) => host.EndsWith(".deployat.com", StringComparison.OrdinalIgnoreCase));
        platform.Setup(p => p.WriteRecordAsync(targetId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(rewrite ?? new PlatformRecordOutcome(hostname, ServerIp, true, "written"));

        var check = new DomainHealthCheck(
            db, certificates.Object, dns.Object, Options.Create(new FleetVerificationOptions()), platform.Object);
        return (check, platform, new ProjectCheckContext(project, [], null));
    }

    private static ProjectVerificationCheck DnsCheck(IEnumerable<ProjectVerificationCheck> checks) =>
        Assert.Single(checks, c => c.CheckId.StartsWith("domain.dns:", StringComparison.Ordinal));

    [Fact]
    public async Task APlatformRecordPointingElsewhere_IsRewritten_AndSaysSo()
    {
        var (check, platform, context) = Create(DomainSource.PlatformSubdomain, resolvesTo: "192.0.2.99");

        var dnsCheck = DnsCheck(await check.ContributeAsync(context, CancellationToken.None));

        platform.Verify(p => p.WriteRecordAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Once());
        Assert.Equal(VerificationCheckStatus.Warning, dnsCheck.Status);
        Assert.Contains("rewrote", dnsCheck.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task APlatformRecordThatCouldNotBeRewritten_StillFails()
    {
        var (check, _, context) = Create(
            DomainSource.PlatformSubdomain, resolvesTo: "192.0.2.99",
            rewrite: new PlatformRecordOutcome("shop-k3x9q2.deployat.com", ServerIp, false, "zone missing"));

        Assert.Equal(VerificationCheckStatus.Failed, DnsCheck(await check.ContributeAsync(context, CancellationToken.None)).Status);
    }

    [Fact]
    public async Task AHealthyPlatformRecord_IsNotTouched()
    {
        var (check, platform, context) = Create(DomainSource.PlatformSubdomain, resolvesTo: ServerIp);

        Assert.Equal(VerificationCheckStatus.Passed, DnsCheck(await check.ContributeAsync(context, CancellationToken.None)).Status);
        platform.Verify(p => p.WriteRecordAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never());
    }

    [Fact]
    public async Task AUsersOwnDomain_IsOnlyReported_NeverRewritten()
    {
        var (check, platform, context) = Create(DomainSource.UserProvided, resolvesTo: "192.0.2.99");

        Assert.Equal(VerificationCheckStatus.Failed, DnsCheck(await check.ContributeAsync(context, CancellationToken.None)).Status);
        platform.Verify(p => p.WriteRecordAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never());
    }
}
