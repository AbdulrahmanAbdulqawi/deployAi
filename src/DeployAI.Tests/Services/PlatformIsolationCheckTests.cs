using DeployAI.Api.Services;
using DeployAI.Api.Services.Checks;
using DeployAI.Core.Deployments;
using DeployAI.Core.Providers;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace DeployAI.Tests.Services;

/// <summary>
/// The sweep's isolation check for apps on DeployAt's own servers (plan item 6.8): one real connection
/// attempt from this user's container at another user's resource on the same shared Coolify.
/// </summary>
/// <remarks>
/// Three lines these hold. "Could not run the probe" is inconclusive, never a pass — a check that passes
/// whenever it cannot look is the confident negative CLAUDE.md's absence rule forbids. A failure never
/// names the other tenant in anything the user can read; the detail rides only to the operator. And the
/// probe is a sample: a project is tested once per interval, not on every hourly sweep.
/// </remarks>
public class PlatformIsolationCheckTests
{
    private static readonly Guid Me = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid Them = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000002");
    private const string MyApp = "app-mine";
    private const string TheirDb = "db-theirs";
    private const string TheirProjectName = "their-secret-shop";
    private const string TheirEmail = "them@example.com";
    private const string SharedServer = "srv-shared";

    [Fact]
    public async Task AnAppOnTheUsersOwnServer_IsSkipped_AndNothingIsProbed()
    {
        var setup = new Setup { Platform = false };

        var check = Assert.Single(await setup.RunAsync());

        Assert.Equal(PlatformIsolationCheck.CheckId, check.CheckId);
        Assert.Equal(VerificationCheckStatus.Skipped, check.Status);
        setup.Probe.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task NoOtherUserOnTheSharedServer_IsSkipped_AndSaysWhy()
    {
        var setup = new Setup { OtherTenant = false };

        var check = Assert.Single(await setup.RunAsync());

        Assert.Equal(VerificationCheckStatus.Skipped, check.Status);
        Assert.Contains("other user", check.Message, StringComparison.OrdinalIgnoreCase);
        setup.Probe.Verify(p => p.ProbeAsync(
            It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<IsolationCanary>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AConnectionThatGetsThrough_Fails_WithoutNamingTheOtherTenant()
    {
        var setup = new Setup { Outcome = new IsolationProbeResult(IsolationProbeOutcome.Reached, "connected") };

        var check = Assert.Single(await setup.RunAsync());

        Assert.Equal(VerificationCheckStatus.Failed, check.Status);
        foreach (var leaked in new[] { TheirDb, Them.ToString(), TheirProjectName, TheirEmail })
        {
            Assert.DoesNotContain(leaked, check.Message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(leaked, check.Label, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(leaked, check.SuggestedAction ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        }

        // The operator is told exactly what reached what.
        Assert.NotNull(check.OperatorDetail);
        Assert.Contains(TheirDb, check.OperatorDetail, StringComparison.Ordinal);
        Assert.Contains(MyApp, check.OperatorDetail, StringComparison.Ordinal);

        setup.Probe.Verify(p => p.ProbeAsync(
            It.IsAny<ProviderCredentials>(), MyApp, new IsolationCanary(TheirDb, 5432),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData("unresolved")]
    [InlineData("unreached")]
    public async Task AnAttemptThatDoesNotGetThrough_Passes(string how)
    {
        var setup = new Setup { Outcome = new IsolationProbeResult(IsolationProbeOutcome.NotReached, how) };

        var check = Assert.Single(await setup.RunAsync());

        Assert.Equal(VerificationCheckStatus.Passed, check.Status);
        Assert.DoesNotContain(TheirDb, check.Message, StringComparison.Ordinal);
    }

    /// <summary>A provider's reason can quote the host it was aimed at; the user's copy must not.</summary>
    [Fact]
    public async Task AProbeThatCouldNotRun_IsInconclusive_AndScrubsTheOtherTenantsName()
    {
        var setup = new Setup
        {
            Outcome = new IsolationProbeResult(IsolationProbeOutcome.CouldNotRun, $"nc: bad address '{TheirDb}'")
        };

        var check = Assert.Single(await setup.RunAsync());

        Assert.Equal(VerificationCheckStatus.Inconclusive, check.Status);
        Assert.DoesNotContain(TheirDb, check.Message, StringComparison.Ordinal);
        Assert.Contains("nc: bad address", check.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NoRunningResourceToAimAt_IsInconclusive_NotAPass()
    {
        var setup = new Setup { CanaryRunning = false };

        var check = Assert.Single(await setup.RunAsync());

        Assert.Equal(VerificationCheckStatus.Inconclusive, check.Status);
        setup.Probe.Verify(p => p.ProbeAsync(
            It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<IsolationCanary>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ACredentialThatCannotBeRead_IsInconclusive()
    {
        var setup = new Setup { TokenThrows = true };

        var check = Assert.Single(await setup.RunAsync());

        Assert.Equal(VerificationCheckStatus.Inconclusive, check.Status);
    }

    /// <summary>The user's own other apps are never the target: reaching them is not a breach.</summary>
    [Fact]
    public async Task TheUsersOwnResources_AreNeverAimedAt()
    {
        var setup = new Setup { ExtraOwnResources = ["my-db-1", "my-db-2"] };

        await setup.RunAsync();

        setup.Probe.Verify(p => p.ReadCanaryAsync(It.IsAny<ProviderCredentials>(), It.Is<string>(id => id.StartsWith("my-")),
            It.IsAny<CancellationToken>()), Times.Never);
        setup.Probe.Verify(p => p.ReadCanaryAsync(It.IsAny<ProviderCredentials>(), MyApp,
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task OnlyAFewOtherResourcesAreRead_LookingForARunningOne()
    {
        var setup = new Setup { CanaryRunning = false, ExtraOtherResources = ["o1", "o2", "o3", "o4", "o5"] };

        await setup.RunAsync();

        setup.Probe.Verify(p => p.ReadCanaryAsync(It.IsAny<ProviderCredentials>(), It.IsAny<string>(),
            It.IsAny<CancellationToken>()), Times.Exactly(3));
    }

    /// <summary>
    /// Not due this sweep: nothing is produced, so the check's last real answer stands in the current
    /// picture rather than being replaced by a "not tested this hour" that would reset its ledger.
    /// </summary>
    [Fact]
    public async Task AnAppNotDueThisSweep_ProducesNothing_AndProbesNothing()
    {
        var setup = new Setup { Due = false };

        var checks = await setup.RunAsync();

        Assert.Empty(checks);
        setup.Probe.VerifyNoOtherCalls();
    }

    /// <summary>
    /// Two containers on different servers can never reach each other by name, so a "could not even find
    /// it" from across servers is a pass that proves nothing about separation (review of 6.8 with 6.5).
    /// </summary>
    [Fact]
    public async Task AnAppOnItsOwnDedicatedServer_IsNotPassedByACanaryOnTheSharedOne()
    {
        var setup = new Setup { SourceServer = "srv-dedicated-mine" };

        var check = Assert.Single(await setup.RunAsync());

        Assert.Equal(VerificationCheckStatus.Skipped, check.Status);
        Assert.Contains("same server", check.Message, StringComparison.OrdinalIgnoreCase);
        setup.Probe.Verify(p => p.ProbeAsync(
            It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<IsolationCanary>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AnotherTenantsResourceRecordedOnAnotherServer_IsNeverRead()
    {
        var setup = new Setup { OtherTargetServer = "srv-dedicated-theirs" };

        var check = Assert.Single(await setup.RunAsync());

        Assert.Equal(VerificationCheckStatus.Skipped, check.Status);
        setup.Probe.Verify(p => p.ReadCanaryAsync(It.IsAny<ProviderCredentials>(), TheirDb,
            It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>Coolify not saying where the other resource runs is not "the same server".</summary>
    [Fact]
    public async Task ACanaryWhoseServerCoolifyDoesNotName_IsNotAimedAt()
    {
        var setup = new Setup { CanaryServer = null };

        var check = Assert.Single(await setup.RunAsync());

        Assert.NotEqual(VerificationCheckStatus.Passed, check.Status);
        setup.Probe.Verify(p => p.ProbeAsync(
            It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<IsolationCanary>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AnAppWhoseServerIsNotRecorded_IsInconclusive_NotProbed()
    {
        var setup = new Setup { SourceServer = null };

        var check = Assert.Single(await setup.RunAsync());

        Assert.Equal(VerificationCheckStatus.Inconclusive, check.Status);
        setup.Probe.Verify(p => p.ProbeAsync(
            It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<IsolationCanary>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public void EachApp_IsDueInExactlyOneHourOfEachInterval()
    {
        var start = new DateTimeOffset(2026, 12, 11, 0, 0, 0, TimeSpan.Zero);
        foreach (var project in Enumerable.Range(0, 20).Select(_ => Guid.NewGuid()))
        {
            var due = Enumerable.Range(0, 24)
                .Count(h => PlatformIsolationCheck.IsDue(project, start.AddHours(h).AddMinutes(17), 24));
            Assert.Equal(1, due);
        }
    }

    // ---- setup ---------------------------------------------------------------------------------

    private sealed class Setup
    {
        public bool Platform { get; init; } = true;
        public bool OtherTenant { get; init; } = true;
        public bool CanaryRunning { get; init; } = true;
        public bool TokenThrows { get; init; }
        public bool Due { get; init; } = true;
        public string[] ExtraOwnResources { get; init; } = [];
        public string[] ExtraOtherResources { get; init; } = [];
        public IsolationProbeResult Outcome { get; init; } = new(IsolationProbeOutcome.NotReached, "unresolved");

        /// <summary>The Coolify server this user's app is recorded on.</summary>
        public string? SourceServer { get; init; } = SharedServer;

        /// <summary>The server Coolify says the other tenant's resource is on; null when it does not say.</summary>
        public string? CanaryServer { get; init; } = SharedServer;

        /// <summary>When set, the other tenant's resource is also one of their deploy targets, recorded on this server.</summary>
        public string? OtherTargetServer { get; init; }

        public Mock<IProviderIsolationProbe> Probe { get; private set; } = null!;

        public async Task<IReadOnlyList<ProjectVerificationCheck>> RunAsync()
        {
            var db = new DeployAIDbContext(new DbContextOptionsBuilder<DeployAIDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .Options);

            db.Users.Add(new User { Id = Me, GitHubLogin = "me", Email = "me@example.com" });
            db.Users.Add(new User { Id = Them, GitHubLogin = "them", Email = TheirEmail });

            var credential = new ProviderCredential
            {
                Id = Guid.NewGuid(), UserId = Me, ProviderName = "coolify", Label = "DeployAt", IsPlatform = Platform
            };
            db.ProviderCredentials.Add(credential);

            var project = new Project { Id = Guid.NewGuid(), UserId = Me, Name = "mine", GitHubRepoFullName = "me/mine" };
            db.Projects.Add(project);
            var theirs = new Project { Id = Guid.NewGuid(), UserId = Them, Name = TheirProjectName, GitHubRepoFullName = "them/x" };
            db.Projects.Add(theirs);
            if (OtherTargetServer is not null)
            {
                var theirCredential = new ProviderCredential
                {
                    Id = Guid.NewGuid(), UserId = Them, ProviderName = "coolify", Label = "DeployAt", IsPlatform = true
                };
                db.ProviderCredentials.Add(theirCredential);
                db.DeployTargets.Add(new DeployTarget
                {
                    Id = Guid.NewGuid(), ProjectId = theirs.Id, ProviderName = "coolify", CredentialId = theirCredential.Id,
                    ProviderProjectId = TheirDb, CoolifyServerUuid = OtherTargetServer, ConfigJson = """{"role":"server"}"""
                });
            }

            var target = new DeployTarget
            {
                Id = Guid.NewGuid(),
                ProjectId = project.Id,
                ProviderName = "coolify",
                CredentialId = credential.Id,
                Credential = credential,
                ProviderProjectId = MyApp,
                CoolifyServerUuid = SourceServer,
                ConfigJson = """{"role":"server"}"""
            };
            db.DeployTargets.Add(target);

            if (Platform)
            {
                Own(db, Me, MyApp);
            }

            foreach (var own in ExtraOwnResources)
            {
                Own(db, Me, own);
            }

            if (OtherTenant)
            {
                Own(db, Them, TheirDb);
                foreach (var other in ExtraOtherResources)
                {
                    Own(db, Them, other);
                }
            }

            await db.SaveChangesAsync();

            Probe = new Mock<IProviderIsolationProbe>();
            Probe.Setup(p => p.ReadCanaryAsync(It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((ProviderCredentials _, string id, CancellationToken _) => CanaryRunning
                    ? new IsolationCanaryRead(LiveReadState.Found, null, new IsolationCanary(id, 5432), CanaryServer)
                    : new IsolationCanaryRead(LiveReadState.Found, "it is not running", null, CanaryServer));
            Probe.Setup(p => p.ProbeAsync(It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<IsolationCanary>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(Outcome);

            var provider = Probe.As<IDeploymentProvider>();
            var factory = new Mock<IProviderFactory>();
            factory.Setup(f => f.GetProvider("coolify")).Returns(provider.Object);

            var tokens = new Mock<IProviderCredentialTokenService>();
            var token = tokens.Setup(t => t.GetTokenAsync(It.IsAny<ProviderCredential>(), It.IsAny<CancellationToken>()));
            if (TokenThrows)
            {
                token.ThrowsAsync(new InvalidOperationException("no secret"));
            }
            else
            {
                token.ReturnsAsync("token");
            }

            var options = new FleetVerificationOptions();
            var now = FindHour(project.Id, options.IsolationProbeIntervalHours, Due);

            var check = new PlatformIsolationCheck(
                db, factory.Object, tokens.Object, Options.Create(options), new FixedClock(now),
                NullLogger<PlatformIsolationCheck>.Instance);

            return await check.ContributeAsync(
                new ProjectCheckContext(project, [target], null), CancellationToken.None);
        }

        private static void Own(DeployAIDbContext db, Guid user, string uuid) =>
            db.PlatformApplications.Add(new PlatformApplication
            {
                Id = Guid.NewGuid(), UserId = user, ApplicationUuid = uuid, CreatedAt = DateTimeOffset.UtcNow
            });

        private static DateTimeOffset FindHour(Guid projectId, int interval, bool due)
        {
            var start = new DateTimeOffset(2026, 12, 11, 0, 30, 0, TimeSpan.Zero);
            for (var h = 0; h < interval * 2; h++)
            {
                var at = start.AddHours(h);
                if (PlatformIsolationCheck.IsDue(projectId, at, interval) == due)
                {
                    return at;
                }
            }

            // Only reached while IsDue is unimplemented; the "due" tests then fail on their assertions.
            return start;
        }
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
