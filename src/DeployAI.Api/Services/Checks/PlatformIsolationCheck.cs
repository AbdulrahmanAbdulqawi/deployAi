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
/// <para>
/// The probe runs inside the tenant's own container, so its answer is only as honest as that container. A
/// hostile tenant can read the target's name from the task command (learning another tenant's resource
/// uuid) and can forge the marker line to report a Pass. The check catches accidental breakage of the
/// separation, not a tenant lying about it. The proper fix — an operator-owned canary container on each
/// tenant's network, probed from outside any tenant's reach — is a recorded product question
/// (docs/gaps/verification-and-config-checks.md), not built here.
/// </para>
/// <para>
/// A project with no app on DeployAt's servers gets a Skipped row, the same convention
/// <c>runtime.exceptions</c> follows for a provider with no logs: the check is named and says why it did
/// not run rather than vanishing.
/// </para>
/// </remarks>
public sealed class PlatformIsolationCheck : IProjectCheckContributor
{
    public const string CheckId = "platform.isolation";

    private const string Label = "Kept apart from other users' apps";

    /// <summary>What stands in for the other resource's name in anything the user reads.</summary>
    private const string OtherResource = "the other app";

    private const string NoneOnTheSameServer =
        "DeployAt found no other user's app on the same server as this one, so there is nothing beside it to test the separation against.";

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

    /// <summary>The contributor's name; a throw is recorded under <c>contributor.isolation</c> from it.</summary>
    public const string ContributorName = "isolation";

    public string Name => ContributorName;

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

        // Containers on two different servers can never reach each other by name, so a canary on another
        // server turns "could not even find it" into a pass that proves nothing. Since plan 6.5 a user's
        // apps can be on a dedicated server, and the source itself may be on one; both ends must be on the
        // same server, and an app whose server is not recorded cannot be placed at all (review of 6.8).
        var sourceServer = source.CoolifyServerUuid?.Trim();
        if (string.IsNullOrEmpty(sourceServer))
        {
            return [Check(VerificationCheckStatus.Inconclusive, source,
                "DeployAt has no record of which of its servers this app is on, so it could not choose another user's app beside it to test against.")];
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

        // Where a resource is also a deploy target, its recorded server rules it in or out before anything
        // is read from Coolify. Resources with no target (databases) are placed by Coolify's answer below.
        var otherUuids = others.Select(o => o.ApplicationUuid).ToList();
        var recordedElsewhere = (await _db.DeployTargets
                .AsNoTracking()
                .Where(t => t.ProviderProjectId != null && otherUuids.Contains(t.ProviderProjectId) &&
                            t.CoolifyServerUuid != null && t.CoolifyServerUuid != sourceServer)
                .Select(t => t.ProviderProjectId!)
                .ToListAsync(cancellationToken))
            .ToHashSet(StringComparer.Ordinal);
        others = others.Where(o => !recordedElsewhere.Contains(o.ApplicationUuid)).ToList();

        if (others.Count == 0)
        {
            return [Check(VerificationCheckStatus.Skipped, source, NoneOnTheSameServer)];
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
        var anyOnTheSameServer = false;
        foreach (var candidate in candidates)
        {
            var read = await probe.ReadCanaryAsync(credentials, candidate.ApplicationUuid, cancellationToken);
            if (!string.Equals(read.ServerUuid?.Trim(), sourceServer, StringComparison.Ordinal))
            {
                // Unknown is not "the same": only a resource Coolify places beside the source can be a canary.
                unusable.Add(read.ServerUuid is null ? "its server is not known" : "it is on another server");
                continue;
            }

            anyOnTheSameServer = true;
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
            return anyOnTheSameServer
                ? [Check(VerificationCheckStatus.Inconclusive, source,
                    "None of the other apps DeployAt tried on the shared server was running, so there was nothing to aim the test at.")]
                : [Check(VerificationCheckStatus.Skipped, source, NoneOnTheSameServer)];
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
