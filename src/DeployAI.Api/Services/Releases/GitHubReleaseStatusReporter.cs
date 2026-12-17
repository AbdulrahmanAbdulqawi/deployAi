using DeployAI.Core.Deployments;
using DeployAI.Core.Security;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.GitHub;
using DeployAI.Infrastructure.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace DeployAI.Api.Services.Releases;

/// <summary>
/// Tells GitHub that a commit is being released and where it went live (doc 14 §3.2, last step), so
/// the user sees it on the commit and in the repository's Environments panel without opening DeployAt.
/// </summary>
/// <remarks>
/// Advisory, like every pre- and post-provider step of a deploy: nothing here throws except for
/// cancellation, and nothing a GitHub refusal does can change how the release itself ends. The
/// GitHub deployment id is returned to the caller rather than stored, so the deploy run (plan 4.9)
/// carries it from start to finish.
/// </remarks>
public interface IGitHubReleaseStatusReporter
{
    /// <summary>
    /// Creates one GitHub deployment of the release's commit to <c>production</c>. Null when the
    /// release has no commit, the repository or token cannot be used, or GitHub refused it.
    /// </summary>
    Task<long?> ReportStartedAsync(Guid deploymentId, CancellationToken cancellationToken);

    /// <summary>
    /// Records how the release ended: a status on the GitHub deployment (when there is one) and a
    /// <c>deployat/production</c> commit status in plain words. Nothing is sent for a release that
    /// has not finished or has no commit.
    /// </summary>
    Task ReportFinishedAsync(Guid deploymentId, long? gitHubDeploymentId, CancellationToken cancellationToken);
}

public sealed class GitHubReleaseStatusReporter : IGitHubReleaseStatusReporter
{
    /// <summary>The GitHub environment every release is recorded under until DeployAt has more than one (DD-14).</summary>
    public const string EnvironmentName = "production";

    /// <summary>The commit-status context; a re-run of the same commit replaces its status rather than adding one.</summary>
    public const string CommitStatusContext = "deployat/production";

    /// <summary>
    /// The commit-status context of a pull request's preview (plan item 5.8). Its own, so a preview never
    /// overwrites what production's status says about the same commit after a merge.
    /// </summary>
    public const string PreviewCommitStatusContext = "deployat/preview";

    private const string NeverHealthySentence = "The new version never became healthy; the old one is still serving";
    private const string PartialSentence = "Some services did not go live";
    private const string NeedsSettingsSentence = "Needs settings: add the settings the app named in DeployAt, then publish again";
    private const string WaitingForYouSentence = "Waiting for you: merge the pull request DeployAt opened, then redeploy";

    private readonly DeployAIDbContext _db;
    private readonly IGitHubService _gitHub;
    private readonly IEncryptionService _encryption;
    private readonly AppOptions _appOptions;
    private readonly ILogger<GitHubReleaseStatusReporter> _logger;

    public GitHubReleaseStatusReporter(
        DeployAIDbContext db,
        IGitHubService gitHub,
        IEncryptionService encryption,
        IOptions<AppOptions> appOptions,
        ILogger<GitHubReleaseStatusReporter> logger)
    {
        _db = db;
        _gitHub = gitHub;
        _encryption = encryption;
        _appOptions = appOptions.Value;
        _logger = logger;
    }

    public async Task<long?> ReportStartedAsync(Guid deploymentId, CancellationToken cancellationToken)
    {
        try
        {
            var release = await LoadAsync(deploymentId, cancellationToken);
            if (release is null)
            {
                return null;
            }

            if (IsPreview(release.Deployment))
            {
                // A transient environment named after the pull request: GitHub shows it on the pull request,
                // and never lists a preview as the repository's production.
                return await _gitHub.CreatePreviewDeploymentAsync(
                    release.Token,
                    release.Owner,
                    release.Repo,
                    release.Sha,
                    release.Deployment.Environment!.Name,
                    $"DeployAt is building a preview of {ShortSha(release.Sha)}",
                    cancellationToken);
            }

            var isRollback = IsRollback(release.Deployment);
            var description = isRollback
                ? $"Rolling back to {ShortSha(release.Sha)}"
                : $"DeployAt is releasing {ShortSha(release.Sha)}";
            var gitHubDeploymentId = await _gitHub.CreateDeploymentAsync(
                release.Token,
                release.Owner,
                release.Repo,
                release.Sha,
                EnvironmentName,
                description,
                cancellationToken);

            // Plan item 4.38: a rollback says it is under way. Kept apart so a refused status never loses
            // the deployment id the job needs to finish it.
            if (isRollback && gitHubDeploymentId is { } id)
            {
                try
                {
                    await _gitHub.CreateDeploymentStatusAsync(
                        release.Token,
                        release.Owner,
                        release.Repo,
                        id,
                        "in_progress",
                        null,
                        BuildLogUrl(release.Deployment),
                        description,
                        cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    _logger.LogWarning(ex, "Could not tell GitHub that rollback {DeploymentId} is in progress.", deploymentId);
                }
            }

            return gitHubDeploymentId;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Could not tell GitHub that deployment {DeploymentId} started.", deploymentId);
            return null;
        }
    }

    public async Task ReportFinishedAsync(Guid deploymentId, long? gitHubDeploymentId, CancellationToken cancellationToken)
    {
        try
        {
            var release = await LoadAsync(deploymentId, cancellationToken);
            if (release is null)
            {
                return;
            }

            // A skipped release deployed nothing, so its own rows carry no URL; the live version is
            // whatever the last successful release put up. So does one that only waits on the user (D-C).
            var previousUrl = release.Deployment.Status is DeploymentStatuses.Skipped or DeploymentStatuses.WaitingForYou
                ? await FindPreviousLiveUrlAsync(release.Deployment, cancellationToken)
                : null;
            var preview = IsPreview(release.Deployment);
            var outcome = preview
                ? DescribePreviewOutcome(release.Deployment)
                : DescribeOutcome(release.Deployment, previousUrl);
            if (outcome is null)
            {
                _logger.LogWarning(
                    "Deployment {DeploymentId} is still {Status}; GitHub is told only how a release ended.",
                    deploymentId,
                    release.Deployment.Status);
                return;
            }

            var logUrl = BuildLogUrl(release.Deployment);
            if (gitHubDeploymentId is { } id)
            {
                await _gitHub.CreateDeploymentStatusAsync(
                    release.Token,
                    release.Owner,
                    release.Repo,
                    id,
                    outcome.DeploymentState,
                    outcome.LiveUrl,
                    logUrl,
                    outcome.Description,
                    cancellationToken);
            }

            // Sent even without a GitHub deployment: GitHub refuses to create one for some refs (a
            // 409/422), and the commit should still say where it went live.
            await _gitHub.CreateCommitStatusAsync(
                release.Token,
                release.Owner,
                release.Repo,
                release.Sha,
                outcome.CommitState,
                outcome.LiveUrl ?? logUrl,
                outcome.Description,
                preview ? PreviewCommitStatusContext : CommitStatusContext,
                cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Could not tell GitHub how deployment {DeploymentId} ended.", deploymentId);
        }
    }

    private sealed record ReleaseContext(Deployment Deployment, string Token, string Owner, string Repo, string Sha);

    private sealed record ReleaseOutcome(string DeploymentState, string CommitState, string? LiveUrl, string Description);

    private async Task<ReleaseContext?> LoadAsync(Guid deploymentId, CancellationToken cancellationToken)
    {
        var deployment = await _db.Deployments
            .AsNoTracking()
            .Include(d => d.Project)
            .Include(d => d.Environment)
            .Include(d => d.Targets)
            .ThenInclude(t => t.DeployTarget)
            // What this release did, including a run of an app removed since (D-G).
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(d => d.Id == deploymentId, cancellationToken);
        if (deployment is null)
        {
            _logger.LogWarning("Deployment {DeploymentId} not found; nothing reported to GitHub.", deploymentId);
            return null;
        }

        var sha = deployment.GitCommitSha?.Trim();
        if (string.IsNullOrEmpty(sha))
        {
            // Not a warning: a release with no pinned commit has nothing GitHub could attach a status to.
            _logger.LogDebug("Deployment {DeploymentId} has no commit; nothing reported to GitHub.", deploymentId);
            return null;
        }

        var parts = deployment.Project.GitHubRepoFullName.Split(
            '/', 2, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2)
        {
            _logger.LogWarning(
                "Deployment {DeploymentId}: repository name {Repository} is not owner/name; nothing reported to GitHub.",
                deploymentId,
                deployment.Project.GitHubRepoFullName);
            return null;
        }

        var token = await ReadTokenAsync(deployment.Project.UserId, cancellationToken);
        if (token is null)
        {
            _logger.LogWarning(
                "Deployment {DeploymentId}: the project owner has no usable GitHub token; nothing reported to GitHub.",
                deploymentId);
            return null;
        }

        return new ReleaseContext(deployment, token, parts[0], parts[1], sha);
    }

    private async Task<string?> ReadTokenAsync(Guid userId, CancellationToken cancellationToken)
    {
        var encrypted = await _db.Users
            .AsNoTracking()
            .Where(u => u.Id == userId)
            .Select(u => u.GitHubTokenEncrypted)
            .FirstOrDefaultAsync(cancellationToken);
        if (encrypted is not { Length: > 0 })
        {
            return null;
        }

        try
        {
            var token = _encryption.Decrypt(encrypted);
            return string.IsNullOrWhiteSpace(token) ? null : token;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "The GitHub token of user {UserId} could not be decrypted.", userId);
            return null;
        }
    }

    private static bool IsPreview(Deployment deployment) =>
        deployment.Environment is { Kind: DeployEnvironment.PreviewKind };

    /// <summary>
    /// How a pull request's preview ended (plan item 5.8). Its address is the preview's own, never production's,
    /// and nothing of production is said to be "still serving": a preview replaces nothing.
    /// </summary>
    private static ReleaseOutcome? DescribePreviewOutcome(Deployment deployment)
    {
        var url = deployment.Environment?.PreviewUrl ?? FindLiveUrl(deployment);
        return deployment.Status switch
        {
            DeploymentStatuses.Success => new ReleaseOutcome(
                "success", "success", url, url is null ? "The preview is live" : $"Preview live at {url}"),
            DeploymentStatuses.Partial => new ReleaseOutcome(
                "error", "error", url, "Some services of this preview did not go live"),
            DeploymentStatuses.Failed => new ReleaseOutcome(
                "failure", "failure", null, "The preview did not go live; open DeployAt for the build log"),
            DeploymentStatuses.Cancelled => new ReleaseOutcome(
                "error", "error", null, "The preview was replaced by a newer push before it finished"),
            _ => null
        };
    }

    private static bool IsRollback(Deployment deployment) =>
        string.Equals(deployment.TriggeredBy, DeploymentTriggeredByValues.Rollback, StringComparison.OrdinalIgnoreCase);

    private static ReleaseOutcome? DescribeOutcome(Deployment deployment, string? previousLiveUrl)
    {
        var liveUrl = FindLiveUrl(deployment) ?? previousLiveUrl;
        if (IsRollback(deployment))
        {
            return DescribeRollbackOutcome(deployment, liveUrl);
        }

        switch (deployment.Status)
        {
            case DeploymentStatuses.Success:
                return new ReleaseOutcome(
                    "success",
                    "success",
                    liveUrl,
                    liveUrl is null ? "The new version is live" : $"Live at {liveUrl}");
            case DeploymentStatuses.Skipped:
                // The push changed nothing any service builds from, so what is serving is already
                // this commit's code.
                return new ReleaseOutcome(
                    "success",
                    "success",
                    liveUrl,
                    liveUrl is null
                        ? "Nothing in this change needed a new release; the live version already has it"
                        : $"Nothing new to release; live at {liveUrl}");
            case DeploymentStatuses.WaitingForYou:
                // Plan item 4.30 (owner decision D-C): every service that ran waits on the user's merge.
                // Not a failure, and not done: pending is GitHub's word for that. Told nothing before.
                return new ReleaseOutcome("pending", "pending", liveUrl, WaitingForYouSentence);
            case DeploymentStatuses.NeedsSettings:
                // The release built and started, then stopped for settings the app named. Nothing in the
                // commit is at fault, so it is not a failure; it is not done either.
                return new ReleaseOutcome("pending", "pending", liveUrl, NeedsSettingsSentence);
            case DeploymentStatuses.Failed:
                return new ReleaseOutcome("failure", "failure", liveUrl, DescribeFailure(deployment));
            case DeploymentStatuses.Partial:
                return new ReleaseOutcome("error", "error", liveUrl, PartialSentence);
            case DeploymentStatuses.Cancelled:
                return new ReleaseOutcome("error", "error", liveUrl, "The release was cancelled; the old version is still serving");
            default:
                return null;
        }
    }

    /// <summary>
    /// How going back to an earlier release ended (plan items 4.7, 4.38). "Failure" is the provider saying
    /// the rollback did not work; "error" is DeployAt being unable to start it or to watch it finish
    /// (<see cref="ReleaseFailureReason.ProviderError"/>, <see cref="ReleaseFailureReason.Inconclusive"/>):
    /// a GitHub deployment left in_progress would claim a rollback is still running when none is.
    /// </summary>
    private static ReleaseOutcome? DescribeRollbackOutcome(Deployment deployment, string? liveUrl)
    {
        var shortSha = ShortSha(deployment.GitCommitSha!.Trim());
        switch (deployment.Status)
        {
            case DeploymentStatuses.Success:
                return new ReleaseOutcome(
                    "success",
                    "success",
                    liveUrl,
                    liveUrl is null ? $"Back on {shortSha}" : $"Back on {shortSha}, live at {liveUrl}");
            case DeploymentStatuses.Failed:
                var reason = OrderedTargets(deployment)
                    .Select(t => ReleaseFailureReasonValues.Parse(t.FailureReason))
                    .FirstOrDefault(r => r is not null);
                return reason switch
                {
                    ReleaseFailureReason.ProviderError => new ReleaseOutcome(
                        "error", "error", null,
                        $"DeployAt could not start going back to {shortSha}; the version that was live stays live"),
                    ReleaseFailureReason.Inconclusive => new ReleaseOutcome(
                        "error", "error", null,
                        $"DeployAt could not tell whether going back to {shortSha} finished; check the site"),
                    _ => new ReleaseOutcome(
                        "failure", "failure", null,
                        $"Going back to {shortSha} did not finish; the version that was live stays live")
                };
            case DeploymentStatuses.Cancelled:
                return new ReleaseOutcome("error", "error", null, $"Going back to {shortSha} was cancelled; the version that was live stays live");
            default:
                return null;
        }
    }

    /// <summary>
    /// The URL a user would open: the first live website (two parts can share a provider, so this
    /// keys off role, never provider name), else the first live part of any other deployable role.
    /// </summary>
    private static string? FindLiveUrl(Deployment deployment) => PickLiveUrl(OrderedTargets(deployment));

    /// <summary>
    /// The URL of the most recent successful release of each of the project's targets, chosen the
    /// same way. Ordered in memory: SQLite cannot order a DateTimeOffset, and only a skipped release
    /// asks.
    /// </summary>
    private async Task<string?> FindPreviousLiveUrlAsync(Deployment current, CancellationToken cancellationToken)
    {
        var candidates = await _db.DeploymentTargets
            .AsNoTracking()
            .Include(t => t.DeployTarget)
            .Where(t => t.DeployTarget.ProjectId == current.ProjectId
                        && t.DeploymentId != current.Id
                        && t.Status == DeploymentStatuses.Success
                        && t.DeployUrl != null)
            .ToListAsync(cancellationToken);

        var latestPerTarget = candidates
            .GroupBy(t => t.DeployTargetId)
            .Select(g => g.OrderByDescending(t => t.CompletedAt ?? t.StartedAt ?? DateTimeOffset.MinValue).First());
        return PickLiveUrl(latestPerTarget.OrderBy(t => t.DeployTarget?.CreatedAt ?? DateTimeOffset.MaxValue).ThenBy(t => t.Id));
    }

    private static string? PickLiveUrl(IEnumerable<DeploymentTarget> targets)
    {
        var live = targets
            .Where(t => t.Status == DeploymentStatuses.Success && !string.IsNullOrWhiteSpace(t.DeployUrl))
            .Select(t => (Target: t, Config: DeployTargetConfig.Parse(t.DeployTarget?.ConfigJson)))
            .Where(x => x.Config.IsDeployableTarget)
            .ToList();

        var website = live.FirstOrDefault(x =>
            string.Equals(x.Config.Role, DeploymentPartRoles.Website, StringComparison.OrdinalIgnoreCase));
        return (website.Target ?? live.FirstOrDefault().Target)?.DeployUrl?.Trim();
    }

    private static string DescribeFailure(Deployment deployment)
    {
        var reason = OrderedTargets(deployment)
            .Where(t => t.Status == DeploymentStatuses.Failed)
            .Select(t => ReleaseFailureReasonValues.Parse(t.FailureReason))
            .FirstOrDefault(r => r is not null);

        return reason switch
        {
            ReleaseFailureReason.NeverHealthy => NeverHealthySentence,
            ReleaseFailureReason.CodeBuild => "The app's code did not build; the old version is still serving",
            ReleaseFailureReason.ImageBuild => "The image could not be built; the old version is still serving",
            ReleaseFailureReason.MigrationFailed => "The database migrations failed; the old version is still serving",
            ReleaseFailureReason.PortMismatch => "The app listens on a different port than traffic is sent to",
            ReleaseFailureReason.OomKilled => "The new version ran out of memory",
            ReleaseFailureReason.EarlyExit or ReleaseFailureReason.CrashLoop => "The new version kept stopping after it started",
            ReleaseFailureReason.ProviderError => "The hosting provider failed during the release",
            ReleaseFailureReason.PreflightBlocked => "DeployAt stopped this release before building because it was certain to fail",
            _ => "The release failed"
        };
    }

    private static IEnumerable<DeploymentTarget> OrderedTargets(Deployment deployment) =>
        deployment.Targets
            .OrderBy(t => t.DeployTarget?.CreatedAt ?? DateTimeOffset.MaxValue)
            .ThenBy(t => t.Id);

    private string? BuildLogUrl(Deployment deployment)
    {
        var frontend = _appOptions.FrontendUrl?.Trim().TrimEnd('/');
        return string.IsNullOrEmpty(frontend)
            ? null
            : $"{frontend}/projects/{deployment.ProjectId}/deploy/{deployment.Id}";
    }

    private static string ShortSha(string sha) => sha.Length > 7 ? sha[..7] : sha;
}
