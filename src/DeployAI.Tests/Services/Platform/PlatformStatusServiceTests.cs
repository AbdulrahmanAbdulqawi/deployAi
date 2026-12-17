using DeployAI.Api.Services.Platform;
using DeployAI.Core.Providers;
using DeployAI.Infrastructure.Options;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace DeployAI.Tests.Services.Platform;

/// <summary>
/// Whether DeployAt's own Coolify can take a new app right now, answered by proving a write (D-S) and
/// kept apart for each way it can fail: not configured, read-only, rejected, unreachable.
/// </summary>
/// <remarks>
/// The answer feeds the wizard's offer of "DeployAt's servers". A read-only token reported as healthy
/// is the 2026-09-22 incident moved from a user's connection to the operator's, where it would fail
/// every user's first deploy at once.
/// </remarks>
public class PlatformStatusServiceTests
{
    private const string OperatorToken = "operator-token-never-logged";

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<string> Lines { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Add(formatter(state, exception) + (exception?.ToString() ?? string.Empty));
    }

    private const string PlatformGithubApp = "gh-deployat";
    private const string DerivedInstallUrl = "https://github.com/apps/deployat/installations/new";

    private static PlatformOptions Configured() =>
        new()
        {
            CoolifyUrl = "https://coolify.deployat.com", CoolifyToken = OperatorToken, ServerUuid = "server-1",
            GithubAppUuid = PlatformGithubApp,
        };

    private static GithubAppSourceResult Listed() =>
        new(GithubAppSourceLookup.Listed, new GithubAppSource(PlatformGithubApp, "DeployAt", DerivedInstallUrl), "listed");

    private static (PlatformStatusService Service, Mock<IProviderWriteAccessProbe> Probe, ManualClock Clock, CapturingLogger<PlatformStatusService> Log) Create(
        PlatformOptions options, WriteAccessProbeResult? answer = null, Exception? throws = null, GithubAppSourceResult? githubApp = null)
    {
        var (service, probe, _, clock, log) = CreateWithApps(options, answer, throws, githubApp);
        return (service, probe, clock, log);
    }

    private static (PlatformStatusService Service, Mock<IProviderWriteAccessProbe> Probe, Mock<IGithubAppSourceReader> Apps, ManualClock Clock, CapturingLogger<PlatformStatusService> Log) CreateWithApps(
        PlatformOptions options, WriteAccessProbeResult? answer = null, Exception? throws = null, GithubAppSourceResult? githubApp = null)
    {
        var apps = new Mock<IGithubAppSourceReader>();
        apps.Setup(a => a.FindGithubAppAsync(It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(githubApp ?? Listed());

        var probe = new Mock<IProviderWriteAccessProbe>();
        var setup = probe.Setup(p => p.ProveWriteAccessAsync(It.IsAny<ProviderCredentials>(), It.IsAny<CancellationToken>()));
        if (throws is not null)
        {
            setup.ThrowsAsync(throws);
        }
        else
        {
            setup.ReturnsAsync(answer ?? new WriteAccessProbeResult(WriteAccessOutcome.Writable, "ok"));
        }

        var clock = new ManualClock(new DateTimeOffset(2026, 12, 11, 9, 0, 0, TimeSpan.Zero));
        var log = new CapturingLogger<PlatformStatusService>();
        return (new PlatformStatusService(Options.Create(options), probe.Object, apps.Object, clock, log), probe, apps, clock, log);
    }

    /// <summary>
    /// Plan item 6.7: every app on DeployAt's servers builds through one GitHub App. With none named, a
    /// proven write still builds nothing, so the servers are not offered and the operator is told which
    /// setting to set — not a generic "unavailable" that sends them to read the token again.
    /// </summary>
    [Fact]
    public async Task WithNoGithubAppUuid_IsUnavailable_AndNamesTheSettingToSet()
    {
        var options = Configured();
        options.GithubAppUuid = "  ";
        var (service, _, apps, _, _) = CreateWithApps(options);

        var report = await service.EnsureCheckedAsync(CancellationToken.None);

        Assert.Equal(PlatformHealth.GithubAppNotConfigured, report.Health);
        Assert.False(report.IsAvailable);
        Assert.Contains("Platform__GithubAppUuid", report.Message);
        Assert.Contains("docs/platform-operator-setup.md", report.Message);
        apps.VerifyNoOtherCalls();
    }

    /// <summary>A uuid Coolify does not list — mistyped, or the app was removed from Coolify — fails every build at clone.</summary>
    [Fact]
    public async Task AGithubAppCoolifyDoesNotList_IsUnavailable_AndSaysSo()
    {
        var (service, _, apps, _, _) = CreateWithApps(Configured(),
            githubApp: new GithubAppSourceResult(GithubAppSourceLookup.NotListed, null, "Coolify lists no GitHub App with that uuid."));

        var report = await service.EnsureCheckedAsync(CancellationToken.None);

        Assert.Equal(PlatformHealth.GithubAppNotListed, report.Health);
        Assert.False(report.IsAvailable);
        Assert.Contains("Platform__GithubAppUuid", report.Message);
        apps.Verify(a => a.FindGithubAppAsync(
            It.Is<ProviderCredentials>(c => CoolifyCredentialStorage.TryParse(c.Token)!.ApiToken == OperatorToken),
            PlatformGithubApp, It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>Could not list the apps is Coolify being unreachable, not the app being missing.</summary>
    [Fact]
    public async Task AGithubAppListingCoolifyWillNotGive_IsUnreachable_NotNotListed()
    {
        var (service, _, _, _, _) = CreateWithApps(Configured(),
            githubApp: new GithubAppSourceResult(GithubAppSourceLookup.Unreadable, null, "Coolify would not list its GitHub Apps (500)."));

        var report = await service.EnsureCheckedAsync(CancellationToken.None);

        Assert.Equal(PlatformHealth.Unreachable, report.Health);
    }

    [Fact]
    public async Task AListedGithubApp_IsHealthy_AndCarriesWhereUsersInstallIt()
    {
        var (service, _, _, _, _) = CreateWithApps(Configured());

        var report = await service.EnsureCheckedAsync(CancellationToken.None);

        Assert.Equal(PlatformHealth.Healthy, report.Health);
        Assert.Equal(DerivedInstallUrl, report.GithubAppInstallUrl);
    }

    /// <summary>The operator's own install URL wins: Coolify's name for the app need not be its name on GitHub.</summary>
    [Fact]
    public async Task TheOperatorsInstallUrl_WinsOverTheDerivedOne()
    {
        var options = Configured();
        options.GithubAppInstallUrl = "https://github.com/apps/deployat-builds/installations/new";
        var (service, _, _, _, _) = CreateWithApps(options);

        var report = await service.EnsureCheckedAsync(CancellationToken.None);

        Assert.Equal("https://github.com/apps/deployat-builds/installations/new", report.GithubAppInstallUrl);
    }

    [Fact]
    public async Task NotConfigured_IsReportedSo_AndNothingIsCalled()
    {
        var (service, probe, _, _) = Create(new PlatformOptions());

        var report = await service.EnsureCheckedAsync(CancellationToken.None);

        Assert.Equal(PlatformHealth.NotConfigured, report.Health);
        Assert.False(report.IsAvailable);
        probe.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task AProvenWrite_IsHealthy_AndUsesTheOperatorsCredentials()
    {
        var (service, probe, _, _) = Create(Configured());

        var report = await service.EnsureCheckedAsync(CancellationToken.None);

        Assert.Equal(PlatformHealth.Healthy, report.Health);
        Assert.True(report.IsAvailable);
        probe.Verify(p => p.ProveWriteAccessAsync(
            It.Is<ProviderCredentials>(c => CoolifyCredentialStorage.TryParse(c.Token)!.ApiToken == OperatorToken),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>The incident shape: authenticates, cannot write. Never "connected".</summary>
    [Fact]
    public async Task AReadOnlyToken_IsReadOnly_NotAvailable_AndTheLogSaysSoWithoutTheToken()
    {
        var (service, _, _, log) = Create(Configured(),
            new WriteAccessProbeResult(WriteAccessOutcome.ReadOnly, "Coolify accepted the token but refused to create a project: it is read-only."));

        var report = await service.EnsureCheckedAsync(CancellationToken.None);

        Assert.Equal(PlatformHealth.ReadOnly, report.Health);
        Assert.False(report.IsAvailable);
        Assert.Contains(log.Lines, line => line.Contains("read-only", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(log.Lines, line => line.Contains(OperatorToken, StringComparison.Ordinal));
        Assert.DoesNotContain(OperatorToken, report.Message);
    }

    [Fact]
    public async Task AProbeThatThrows_IsUnreachable_NotAnException()
    {
        var (service, _, _, log) = Create(Configured(), throws: new InvalidOperationException($"boom {OperatorToken}"));

        var report = await service.EnsureCheckedAsync(CancellationToken.None);

        Assert.Equal(PlatformHealth.Unreachable, report.Health);
        Assert.DoesNotContain(OperatorToken, report.Message);
    }

    [Fact]
    public async Task ARejectedToken_IsRejected()
    {
        var (service, _, _, _) = Create(Configured(), new WriteAccessProbeResult(WriteAccessOutcome.Rejected, "401"));

        Assert.Equal(PlatformHealth.Rejected, (await service.EnsureCheckedAsync(CancellationToken.None)).Health);
    }

    /// <summary>
    /// Each refused write counts toward Coolify's 30-a-minute failed-request lockout for the token
    /// (docs/research/coolify-api.md §2.9), so a failing answer is reused for a few minutes rather than
    /// re-probed on every wizard load; a healthy one is reused longer.
    /// </summary>
    [Fact]
    public async Task AFreshAnswerIsReused_AndAStaleFailureIsCheckedAgain()
    {
        var (service, probe, clock, _) = Create(Configured(),
            new WriteAccessProbeResult(WriteAccessOutcome.ReadOnly, "read-only"));

        await service.EnsureCheckedAsync(CancellationToken.None);
        clock.Now = clock.Now.AddMinutes(1);
        await service.EnsureCheckedAsync(CancellationToken.None);
        probe.Verify(p => p.ProveWriteAccessAsync(It.IsAny<ProviderCredentials>(), It.IsAny<CancellationToken>()), Times.Once);

        clock.Now = clock.Now.AddMinutes(10);
        await service.EnsureCheckedAsync(CancellationToken.None);
        probe.Verify(p => p.ProveWriteAccessAsync(It.IsAny<ProviderCredentials>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    /// <summary>Startup must not fail because Coolify is down; the rest of DeployAt keeps serving.</summary>
    [Fact]
    public async Task TheStartupCheck_SurvivesAProbeThatThrows()
    {
        var (service, _, _, _) = Create(Configured(), throws: new HttpRequestException("down"));
        var hosted = new PlatformWriteCheckHostedService(service, NullLogger<PlatformWriteCheckHostedService>.Instance);

        await hosted.StartAsync(CancellationToken.None);
        await hosted.ExecuteTask!;
        await hosted.StopAsync(CancellationToken.None);

        Assert.Equal(PlatformHealth.Unreachable, service.Current.Health);
    }
}
