using DeployAI.Core.Deployments;
using DeployAI.Core.Providers;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace DeployAI.Api.Services.Checks;

/// <summary>
/// Asks whether an app on DeployAt's own servers is really kept apart from other users' apps, by making
/// a real connection attempt from its container at another user's resource on the same shared server
/// (plan item 6.8).
/// </summary>
/// <remarks>
/// <para>
/// Separation on the shared Coolify is a Docker network per user (plan item 6.2), and whether two such
/// networks are actually apart rests on Docker's own bridge isolation: the research found no Coolify
/// firewall rules at all (docs/research/coolify-api.md §5, open question 3). Before 6.2, every platform
/// app shares Coolify's default <c>coolify</c> network, where any container can dial any database by its
/// uuid and only the password stands in the way — so this check is expected to fail until 6.2 lands, and
/// is what proves 6.2 works. Nothing in the API answers the question; only a connection attempt does.
/// </para>
/// <para>
/// A finding is about DeployAt, not about the user's app, and it names someone else's resource. So the
/// user's copy of a failure says only that their app is not kept apart and that DeployAt's operators were
/// told; the detail goes in <see cref="ProjectVerificationCheck.OperatorDetail"/>, which the notification
/// routes to <c>Platform__OperatorEmail</c> and nothing stores. Reasons a probe could not run are scrubbed
/// of the other resource's name before the user sees them.
/// </para>
/// <para>
/// A sample, not a census: every probe creates and removes a scheduled task inside a tenant's container,
/// so each app is probed in one fixed hour of every <see cref="FleetVerificationOptions.IsolationProbeIntervalHours"/>.
/// In the other hours nothing is produced and the last real answer stands.
/// </para>
/// </remarks>
public sealed class PlatformIsolationCheck : IProjectCheckContributor
{
    public const string CheckId = "platform.isolation";

    private const string Label = "Kept apart from other users' apps";

    /// <summary>What stands in for the other resource's name in anything the user reads.</summary>
    private const string OtherResource = "the other app";

    private readonly DeployAIDbContext _db;
    private readonly IProviderFactory _providers;
    private readonly IProviderCredentialTokenService _tokens;
    private readonly FleetVerificationOptions _options;
    private readonly TimeProvider _clock;
    private readonly ILogger<PlatformIsolationCheck> _logger;

    public PlatformIsolationCheck(
        DeployAIDbContext db,
        IProviderFactory providers,
        IProviderCredentialTokenService tokens,
        IOptions<FleetVerificationOptions> options,
        TimeProvider clock,
        ILogger<PlatformIsolationCheck> logger)
    {
        _db = db;
        _providers = providers;
        _tokens = tokens;
        _options = options.Value;
        _clock = clock;
        _logger = logger;
    }

    public string Name => "isolation";

    /// <summary>
    /// True in exactly one hour of every <paramref name="intervalHours"/> for a given project, spread by
    /// the project's id so a sweep probes about one app in <paramref name="intervalHours"/>.
    /// </summary>
    internal static bool IsDue(Guid projectId, DateTimeOffset now, int intervalHours)
    {
        var interval = (uint)Math.Max(1, intervalHours);
        var slot = BitConverter.ToUInt32(projectId.ToByteArray(), 0) % interval;
        var hour = (ulong)(now.ToUnixTimeSeconds() / 3600) % interval;
        return slot == hour;
    }

    public async Task<IReadOnlyList<ProjectVerificationCheck>> ContributeAsync(
        ProjectCheckContext context,
        CancellationToken cancellationToken)
    {
        var source = context.DeployTargets.FirstOrDefault(t =>
            t.Credential is { IsPlatform: true } &&
            !string.IsNullOrWhiteSpace(t.ProviderProjectId) &&
            DeployTargetConfig.Parse(t.ConfigJson).IsDeployableTarget);

        if (source is null)
        {
            return [Check(VerificationCheckStatus.Skipped, null,
                "This app does not run on DeployAt's shared servers, so there is no other user's app beside it to be kept apart from.")];
        }

        if (!IsDue(context.Project.Id, _clock.GetUtcNow(), _options.IsolationProbeIntervalHours))
        {
            return [];
        }

        var others = await _db.PlatformApplications
            .AsNoTracking()
            .Where(a => a.UserId != context.Project.UserId)
            .Select(a => new { a.UserId, a.ApplicationUuid })
            .ToListAsync(cancellationToken);

        if (others.Count == 0)
        {
            return [Check(VerificationCheckStatus.Skipped, source,
                "No other user has an app on DeployAt's shared servers yet, so there is nothing to test the separation against.")];
        }

        IProviderIsolationProbe? probe;
        try
        {
            probe = _providers.GetProvider(source.ProviderName) as IProviderIsolationProbe;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "No provider {Provider} for the isolation check", source.ProviderName);
            probe = null;
        }

        if (probe is null)
        {
            return [Check(VerificationCheckStatus.Inconclusive, source,
                $"DeployAt cannot run a connection test on {source.ProviderName}.")];
        }

        ProviderCredentials credentials;
        try
        {
            credentials = new ProviderCredentials(await _tokens.GetTokenAsync(source.Credential!, cancellationToken));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Isolation check could not read the platform credential for project {ProjectId}",
                context.Project.Id);
            return [Check(VerificationCheckStatus.Inconclusive, source,
                $"DeployAt could not use its own server connection to run the test ({ex.GetType().Name}).")];
        }

        // A different other resource each time, so one tenant is not the only canary forever.
        var candidates = others
            .OrderBy(_ => Random.Shared.Next())
            .Take(Math.Max(1, _options.IsolationCanaryAttempts))
            .ToList();

        IsolationCanary? canary = null;
        Guid canaryOwner = default;
        var unusable = new List<string>();
        foreach (var candidate in candidates)
        {
            var read = await probe.ReadCanaryAsync(credentials, candidate.ApplicationUuid, cancellationToken);
            if (read.Canary is not null)
            {
                canary = read.Canary;
                canaryOwner = candidate.UserId;
                break;
            }

            unusable.Add(read.Reason ?? read.State.ToString());
        }

        if (canary is null)
        {
            // Reasons go to the server log only: they describe other users' resources.
            _logger.LogInformation("Isolation check for project {ProjectId} found no running resource to aim at: {Reasons}",
                context.Project.Id, string.Join("; ", unusable));
            return [Check(VerificationCheckStatus.Inconclusive, source,
                "None of the other apps DeployAt tried on the shared server was running, so there was nothing to aim the test at.")];
        }

        var result = await probe.ProbeAsync(credentials, source.ProviderProjectId!, canary, cancellationToken);

        if (result.CleanupFailure is not null)
        {
            // The next probe and the next deploy's cron sync both remove a leftover of this name.
            _logger.LogWarning("Isolation probe task on application {App} was not removed: {Failure}",
                source.ProviderProjectId, result.CleanupFailure);
        }

        var operatorDetail =
            $"Project \"{context.Project.Name}\" ({context.Project.Id}, user {context.Project.UserId}): a connection " +
            $"from application {source.ProviderProjectId} to {canary.Host}:{canary.Port} (user {canaryOwner}) " +
            $"{(result.Outcome == IsolationProbeOutcome.Reached ? "got through" : "answered " + result.Detail)}." +
            (result.CleanupFailure is null ? string.Empty : $" The probe task was not removed: {result.CleanupFailure}.");

        switch (result.Outcome)
        {
            case IsolationProbeOutcome.Reached:
                _logger.LogError("Isolation broken on DeployAt's shared server. {Detail}", operatorDetail);
                return [Check(VerificationCheckStatus.Failed, source,
                    "DeployAt's own test found that this app is not kept apart from other users' apps on the shared " +
                    "server. This is DeployAt's to fix, not yours, and DeployAt's operators have been told.",
                    operatorDetail)];

            case IsolationProbeOutcome.NotReached:
                return [Check(VerificationCheckStatus.Passed, source,
                    result.Detail == "unresolved"
                        ? "A real connection attempt from this app to another user's app on the same server could not even find it."
                        : "A real connection attempt from this app to another user's app on the same server did not get through.",
                    operatorDetail)];

            default:
                return [Check(VerificationCheckStatus.Inconclusive, source,
                    $"DeployAt could not run its separation test from this app's container: {Scrub(result.Detail, canary)}.",
                    operatorDetail)];
        }
    }

    private static string Scrub(string text, IsolationCanary canary) =>
        text.Replace(canary.Host, OtherResource, StringComparison.OrdinalIgnoreCase).TrimEnd('.');

    private static ProjectVerificationCheck Check(
        VerificationCheckStatus status,
        DeployTarget? source,
        string message,
        string? operatorDetail = null) =>
        new(CheckId, VerificationCheckTargets.Runtime, Label, status, message,
            DeployTargetId: source?.Id, OperatorDetail: operatorDetail);
}
