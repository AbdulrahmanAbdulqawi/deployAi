using DeployAI.Core.Providers;
using DeployAI.Infrastructure.Options;
using Microsoft.Extensions.Options;

namespace DeployAI.Api.Services.Platform;

/// <summary>
/// Whether DeployAt's own Coolify can take a new app (plan item 6.1). Every failure keeps its own
/// name: a read-only token is not "unreachable", and neither is "connected".
/// </summary>
public enum PlatformHealth
{
    /// <summary>No <c>Platform__*</c> keys are set: platform mode is off.</summary>
    NotConfigured = 0,

    /// <summary>Configured, and no write has been tried yet.</summary>
    Unchecked = 1,

    /// <summary>The operator token created and removed a project.</summary>
    Healthy = 2,

    /// <summary>The operator token authenticates and cannot write.</summary>
    ReadOnly = 3,

    /// <summary>Coolify did not accept the operator token at all.</summary>
    Rejected = 4,

    /// <summary>Coolify could not be asked. Says nothing about the token.</summary>
    Unreachable = 5,

    /// <summary>
    /// <c>Platform__GithubAppUuid</c> is not set: there is no GitHub App for DeployAt's servers to build
    /// through (plan item 6.7), so nothing can be built there whatever the token can do.
    /// </summary>
    GithubAppNotConfigured = 6,

    /// <summary>The operator Coolify lists no usable GitHub App with the uuid in <c>Platform__GithubAppUuid</c>.</summary>
    GithubAppNotListed = 7
}

/// <param name="Message">An operator-facing sentence. Never carries the URL or the token.</param>
/// <param name="GithubAppInstallUrl">
/// Where a user installs DeployAt's GitHub App on their repositories (plan item 6.7): the operator's
/// <c>Platform__GithubAppInstallUrl</c>, else derived from the app Coolify lists. Null until a check found the app.
/// </param>
public sealed record PlatformStatusReport(
    PlatformHealth Health,
    DateTimeOffset? CheckedAt,
    string Message,
    string? GithubAppInstallUrl = null)
{
    /// <summary>Only a proven write makes DeployAt's servers something to offer.</summary>
    public bool IsAvailable => Health is PlatformHealth.Healthy;
}

/// <summary>The last answer about DeployAt's own Coolify, and the means to ask again.</summary>
public interface IPlatformStatus
{
    PlatformStatusReport Current { get; }

    /// <summary>
    /// The last answer, at once; when it is stale, a fresh check is started in the background for the
    /// next caller. What a request reads: a request never waits on Coolify for this.
    /// </summary>
    PlatformStatusReport Snapshot();

    /// <summary>
    /// Returns the last answer while it is fresh, and waits for a new check once it is not. The token
    /// only stops the wait; the check itself always runs to the end.
    /// </summary>
    Task<PlatformStatusReport> EnsureCheckedAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Proves a write now (or joins the check already running). Never throws for a Coolify answer; the
    /// token only stops the wait.
    /// </summary>
    Task<PlatformStatusReport> CheckNowAsync(CancellationToken cancellationToken);
}

/// <summary>Error codes for the platform paths, mapped to statuses in <c>ExceptionHandlingMiddleware</c>.</summary>
public static class PlatformErrorCodes
{
    /// <summary>Platform mode is off or partly removed while something still needs it (503).</summary>
    public const string Unavailable = "platform_unavailable";

    /// <summary>
    /// An application id this user did not create on the shared Coolify (404, not 403: another
    /// tenant's app must not even be confirmed to exist).
    /// </summary>
    public const string NotFound = "platform_application_not_found";

    /// <summary>A whole-instance operation that would show or touch other tenants' resources.</summary>
    public const string NotSupported = "platform_not_supported";

    /// <summary>
    /// The user's own GitHub token cannot read the repository they asked to build on DeployAt's servers,
    /// which build through the operator's GitHub App (404).
    /// </summary>
    public const string RepositoryNotReadable = "platform_repository_not_readable";

    /// <summary>
    /// DeployAt's GitHub App is not installed on the repository, so DeployAt's servers could not fetch
    /// the code to build it (plan item 6.7, 409: the user can fix it by installing the app).
    /// </summary>
    public const string GithubAppNotInstalled = "platform_github_app_not_installed";
}

/// <summary>
/// Holds the answer to "can DeployAt's Coolify take a write" and re-asks it when it goes stale.
/// Singleton: one answer per process, shared by every request.
/// </summary>
public sealed class PlatformStatusService : IPlatformStatus
{
    /// <summary>
    /// A healthy answer is trusted for an hour. A failing one for five minutes: each refused write counts
    /// toward Coolify's per-token failed-request lockout (30 a minute), and re-probing on every wizard
    /// load would walk a read-only token straight into it.
    /// </summary>
    internal static readonly TimeSpan HealthyFor = TimeSpan.FromHours(1);
    internal static readonly TimeSpan FailingFor = TimeSpan.FromMinutes(5);

    private readonly PlatformOptions _options;
    private readonly IProviderWriteAccessProbe _probe;
    private readonly IGithubAppSourceReader _githubApps;
    private readonly TimeProvider _clock;
    private readonly ILogger<PlatformStatusService> _logger;
    private readonly object _gate = new();
    private Task<PlatformStatusReport>? _inFlight;
    private PlatformStatusReport _current;

    public PlatformStatusService(
        IOptions<PlatformOptions> options,
        IProviderWriteAccessProbe probe,
        IGithubAppSourceReader githubApps,
        TimeProvider clock,
        ILogger<PlatformStatusService> logger)
    {
        _options = options.Value;
        _probe = probe;
        _githubApps = githubApps;
        _clock = clock;
        _logger = logger;
        _current = _options.Enabled
            ? new PlatformStatusReport(PlatformHealth.Unchecked, null, "DeployAt's servers have not been checked yet.")
            : new PlatformStatusReport(PlatformHealth.NotConfigured, null, "Platform mode is off: no Platform__* settings are set.");
    }

    public PlatformStatusReport Current => Volatile.Read(ref _current);

    public PlatformStatusReport Snapshot()
    {
        if (_options.Enabled)
        {
            _ = Check(force: false);
        }

        return Current;
    }

    public Task<PlatformStatusReport> EnsureCheckedAsync(CancellationToken cancellationToken) =>
        _options.Enabled ? Check(force: false).WaitAsync(cancellationToken) : Task.FromResult(Current);

    public Task<PlatformStatusReport> CheckNowAsync(CancellationToken cancellationToken) =>
        _options.Enabled ? Check(force: true).WaitAsync(cancellationToken) : Task.FromResult(Current);

    /// <summary>
    /// The check running now, or a new one when the answer is stale (or <paramref name="force"/>d).
    /// </summary>
    /// <remarks>
    /// One check at a time, and never cancelled by whoever asked: the probe creates a Coolify project and
    /// then deletes it, and the credentials list used to pass its request token in. A user leaving the
    /// wizard between the two left a <c>deployat-write-check-*</c> project on the operator's Coolify, and a
    /// slow Coolify held every wizard load behind the probe.
    /// </remarks>
    private Task<PlatformStatusReport> Check(bool force)
    {
        lock (_gate)
        {
            if (_inFlight is { IsCompleted: false } running)
            {
                return running;
            }

            var current = Current;
            if (!force && IsFresh(current))
            {
                return Task.FromResult(current);
            }

            _inFlight = Task.Run(ProbeAsync);
            return _inFlight;
        }
    }

    private bool IsFresh(PlatformStatusReport report) =>
        report.CheckedAt is { } at &&
        _clock.GetUtcNow() - at < (report.IsAvailable ? HealthyFor : FailingFor);

    private async Task<PlatformStatusReport> ProbeAsync()
    {
        var report = await AskAsync();
        Volatile.Write(ref _current, report);

        if (report.IsAvailable)
        {
            _logger.LogInformation("DeployAt's own Coolify proved a write and lists its GitHub App: {Detail}", report.Message);
        }
        else
        {
            _logger.LogWarning(
                "DeployAt's own servers are not offered to users ({Health}): {Detail}", report.Health, report.Message);
        }

        return report;
    }

    /// <summary>
    /// A write, then the GitHub App every platform app builds through (plan item 6.7). The app comes
    /// second, so a token that cannot write is still reported as that and not as a missing app.
    /// </summary>
    private async Task<PlatformStatusReport> AskAsync()
    {
        var githubAppUuid = _options.GithubAppUuid?.Trim();
        if (string.IsNullOrEmpty(githubAppUuid))
        {
            // Asked before Coolify is: no write, however healthy, makes a platform with no build source usable.
            return new PlatformStatusReport(PlatformHealth.GithubAppNotConfigured, _clock.GetUtcNow(),
                $"{PlatformOptions.SectionName}__{nameof(PlatformOptions.GithubAppUuid)} is not set, so DeployAt's servers " +
                "have no GitHub App to fetch code through. Register DeployAt's GitHub App in the operator Coolify and set " +
                "its uuid (docs/platform-operator-setup.md).");
        }

        var credentials = new ProviderCredentials(_options.SerializedCoolifyCredentials());
        WriteAccessProbeResult result;
        try
        {
            result = await _probe.ProveWriteAccessAsync(credentials, CancellationToken.None);
        }
        catch (Exception ex)
        {
            // Only the type: a message can carry a URL, and this line is read by whoever reads the logs.
            result = new WriteAccessProbeResult(WriteAccessOutcome.Unreachable,
                $"The write check failed before Coolify answered ({ex.GetType().Name}).");
        }

        var health = result.Outcome switch
        {
            WriteAccessOutcome.Writable => PlatformHealth.Healthy,
            WriteAccessOutcome.ReadOnly => PlatformHealth.ReadOnly,
            WriteAccessOutcome.Rejected => PlatformHealth.Rejected,
            _ => PlatformHealth.Unreachable,
        };
        if (health is not PlatformHealth.Healthy)
        {
            return new PlatformStatusReport(health, _clock.GetUtcNow(), result.Detail);
        }

        GithubAppSourceResult app;
        try
        {
            app = await _githubApps.FindGithubAppAsync(credentials, githubAppUuid, CancellationToken.None);
        }
        catch (Exception ex)
        {
            app = new GithubAppSourceResult(GithubAppSourceLookup.Unreadable, null,
                $"The GitHub App check failed before Coolify answered ({ex.GetType().Name}).");
        }

        return app.Lookup switch
        {
            GithubAppSourceLookup.Listed => new PlatformStatusReport(
                PlatformHealth.Healthy, _clock.GetUtcNow(), $"{result.Detail} {app.Detail}",
                InstallUrl(app.App)),
            GithubAppSourceLookup.NotListed => new PlatformStatusReport(
                PlatformHealth.GithubAppNotListed, _clock.GetUtcNow(),
                $"{PlatformOptions.SectionName}__{nameof(PlatformOptions.GithubAppUuid)} names no usable GitHub App on the " +
                $"operator Coolify: {app.Detail} Check the uuid against Coolify's Sources page (docs/platform-operator-setup.md)."),
            // Could not look is Coolify being unreachable, never "the app is missing".
            _ => new PlatformStatusReport(PlatformHealth.Unreachable, _clock.GetUtcNow(), app.Detail),
        };
    }

    private string? InstallUrl(GithubAppSource? app) =>
        string.IsNullOrWhiteSpace(_options.GithubAppInstallUrl) ? app?.InstallUrl : _options.GithubAppInstallUrl.Trim();
}

/// <summary>
/// Proves the operator token can write once at startup, in the background (D-S).
/// </summary>
/// <remarks>
/// In the background and never fatal: an unreachable Coolify must not take the dashboard, the API
/// and every user's own-Coolify deploys down with it. It marks DeployAt's servers unavailable and
/// says why in the log; the next wizard load re-asks once the answer is stale.
/// </remarks>
public sealed class PlatformWriteCheckHostedService(
    IPlatformStatus status,
    ILogger<PlatformWriteCheckHostedService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await status.CheckNowAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            logger.LogWarning("The startup write check of DeployAt's own Coolify did not finish ({Error}).", ex.GetType().Name);
        }
    }
}
