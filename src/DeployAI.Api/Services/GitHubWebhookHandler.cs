using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DeployAI.Api.Services.AppModel;
using DeployAI.Api.Services.Releases;
using DeployAI.Core.Deployments;
using DeployAI.Core.Exceptions;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace DeployAI.Api.Services;

/// <summary>Validates and processes GitHub push webhook deliveries, triggering auto-deploy for any project tracking the pushed branch.</summary>
public interface IGitHubWebhookHandler
{
    /// <summary>
    /// Verifies the payload's HMAC signature against the configured webhook secret, then, for each project
    /// tracking the pushed branch, deploys the services whose watched files the push changed (plan item 3.46)
    /// and records each skipped one with its reason; a push that does not say what changed deploys them all.
    /// A push replaces any deployment of the project that has not started (plan item 4.5, DD-14).
    /// </summary>
    Task HandlePushAsync(string payload, string? signatureHeader, CancellationToken cancellationToken);
}

public sealed class GitHubWebhookHandler : IGitHubWebhookHandler
{
    /// <summary>Why a push to a project a rollback paused is recorded rather than deployed (plan item 4.7).</summary>
    public const string HeldByRollbackReason =
        "Held because you went back to an earlier version; resume automatic deploys to publish new pushes.";

    private readonly DeployAIDbContext _db;
    private readonly IDeploymentOrchestrator _deploymentOrchestrator;
    private readonly IDeploymentCoalescer _coalescer;
    private readonly GitHubOptions _gitHubOptions;
    private readonly ILogger<GitHubWebhookHandler> _logger;

    public GitHubWebhookHandler(
        DeployAIDbContext db,
        IDeploymentOrchestrator deploymentOrchestrator,
        IDeploymentCoalescer coalescer,
        IOptions<GitHubOptions> gitHubOptions,
        ILogger<GitHubWebhookHandler> logger)
    {
        _db = db;
        _deploymentOrchestrator = deploymentOrchestrator;
        _coalescer = coalescer;
        _gitHubOptions = gitHubOptions.Value;
        _logger = logger;
    }

    public async Task HandlePushAsync(string payload, string? signatureHeader, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_gitHubOptions.WebhookSecret))
        {
            throw new DeployAIException("webhook_not_configured", "GitHub webhooks are not configured.");
        }

        if (!VerifySignature(payload, signatureHeader, _gitHubOptions.WebhookSecret))
        {
            throw new DeployAIException("invalid_signature", "Webhook signature verification failed.");
        }

        using var document = JsonDocument.Parse(payload);
        var root = document.RootElement;
        if (!root.TryGetProperty("ref", out var refElement) ||
            !root.TryGetProperty("repository", out var repositoryElement) ||
            !repositoryElement.TryGetProperty("full_name", out var fullNameElement))
        {
            return;
        }

        var gitRef = refElement.GetString();
        var repoFullName = fullNameElement.GetString();
        if (string.IsNullOrWhiteSpace(gitRef) || string.IsNullOrWhiteSpace(repoFullName))
        {
            return;
        }

        // A deleted branch has nothing to build; deploying it would rebuild the last commit of a branch
        // that no longer exists.
        if (IsTrue(root, "deleted"))
        {
            return;
        }

        var push = ReadChanges(root);

        var projects = await _db.Projects
            .AsNoTracking()
            .Where(p =>
                p.AutoDeployEnabled &&
                p.GitHubRepoFullName == repoFullName)
            .ToListAsync(cancellationToken);

        foreach (var project in projects)
        {
            var expectedRef = $"refs/heads/{project.DefaultBranch}";
            if (!string.Equals(gitRef, expectedRef, StringComparison.Ordinal))
            {
                continue;
            }

            try
            {
                // A rollback holds pushes (doc 14 DD-8): deploying this one would silently undo the version
                // the user just went back to. Recorded, not dropped, so the push is visible on the timeline.
                if (project.AutoDeployPausedByRollback)
                {
                    var held = await _db.DeployTargets
                        .AsNoTracking()
                        .Where(t => t.ProjectId == project.Id)
                        .Select(t => t.Id)
                        .ToListAsync(cancellationToken);
                    await _deploymentOrchestrator.RecordSkippedAsync(
                        project.Id,
                        project.DefaultBranch,
                        push.CommitSha,
                        held.ToDictionary(id => id, _ => HeldByRollbackReason),
                        cancellationToken);
                    continue;
                }

                var scope = await ScopeAsync(project.Id, push, cancellationToken);
                var pendingTargetIds = await PendingTargetIdsAsync(project.Id, cancellationToken);
                scope = WidenToPending(scope, pendingTargetIds);
                if (scope is { DeployTargetIds.Count: 0, SkipReasons.Count: > 0 })
                {
                    await _deploymentOrchestrator.RecordSkippedAsync(
                        project.Id,
                        project.DefaultBranch,
                        push.CommitSha,
                        scope.SkipReasons,
                        cancellationToken);
                    continue;
                }

                // Plan item 5.3: the user asked not to deploy a commit whose checks have not passed. The run
                // is created now (held), so a newer push still supersedes it as 4.5 does any pending one.
                if (project.WaitForChecksBeforeDeploy)
                {
                    scope = scope with { WaitForChecks = true };
                }

                var triggered = await _deploymentOrchestrator.TriggerAsync(
                    project.Id,
                    project.UserId,
                    project.DefaultBranch,
                    scope,
                    DeploymentTriggeredBy.Webhook,
                    cancellationToken);

                // Only now: superseding first cancelled an older deployment as "replaced" even when the
                // trigger then failed as not ready, and nothing had replaced it.
                if (pendingTargetIds.Count > 0)
                {
                    var superseded = await _coalescer.SupersedePendingAsync(
                        project.Id, push.CommitSha, triggered.DeploymentId, cancellationToken);
                    _logger.LogInformation(
                        "Push {CommitSha} to project {ProjectId} superseded {Superseded} deployment(s) that had not started.",
                        push.CommitSha,
                        project.Id,
                        superseded);
                }
            }
            catch (DeployAIException ex) when (ex.ErrorCode is "deployment_not_ready" or "no_targets")
            {
                _logger.LogWarning(
                    "Auto-deploy skipped for project {ProjectId}: {Message}",
                    project.Id,
                    ex.Message);
            }
        }
    }

    /// <summary>
    /// The targets of the project's deployments that have not started: what a push replaces (plan item
    /// 4.5, DD-14). Read before the trigger, because once cancelled they look like targets a user cancelled.
    /// </summary>
    private async Task<IReadOnlyList<Guid>> PendingTargetIdsAsync(Guid projectId, CancellationToken cancellationToken) =>
        await _db.DeploymentTargets
            .AsNoTracking()
            .Where(t => t.Deployment.ProjectId == projectId &&
                        t.Deployment.Status == DeploymentStatuses.Pending &&
                        t.Status == DeploymentStatuses.Pending)
            .Select(t => t.DeployTargetId)
            .Distinct()
            .ToListAsync(cancellationToken);

    /// <summary>
    /// Widens <paramref name="scope"/> to every target the pending deployments would have deployed.
    /// </summary>
    /// <remarks>
    /// This push used to be dropped while any deployment of the project was pending or running, so its
    /// commit never deployed until somebody pushed again. Now a running deployment is left to finish, the
    /// pending ones are cancelled as superseded once this push's deployment exists, and that deployment
    /// waits at the run gate behind the running one. A superseded deployment's targets deploy here even
    /// where this push did not touch what they watch: the change that queued them was never deployed, and
    /// this push's commit contains it. A deployment the run gate starts in between is not superseded, and
    /// its targets then deploy once more here, which costs a build and loses nothing. Manual deploys from
    /// the UI do not coalesce.
    /// </remarks>
    private static DeployScope WidenToPending(DeployScope scope, IReadOnlyList<Guid> pendingTargetIds)
    {
        var widened = pendingTargetIds.Where(scope.Skips).ToList();
        if (widened.Count == 0)
        {
            return scope;
        }

        var skipReasons = scope.SkipReasons
            .Where(r => !widened.Contains(r.Key))
            .ToDictionary(r => r.Key, r => r.Value);
        return new DeployScope(
            [.. scope.DeployTargetIds, .. widened],
            skipReasons,
            [.. scope.Notes, $"Also deploys {widened.Count} service(s) from a deployment this push replaced before it started."]);
    }

    /// <summary>GitHub lists at most this many commits in a push payload; a push of more is cut to it.</summary>
    internal const int GitHubCommitListLimit = 20;

    /// <summary>What a push changed, or why it cannot be told (<see cref="Unknown"/> non-null).</summary>
    private sealed record PushChanges(IReadOnlyCollection<string> Paths, string? Unknown, string? CommitSha);

    /// <summary>
    /// Which targets this push deploys (plan item 3.46). Every "could not tell" answer deploys every target
    /// with the reason in the first log; only a target that has deployed before and whose watched files the
    /// push provably did not touch is skipped.
    /// </summary>
    private async Task<DeployScope> ScopeAsync(Guid projectId, PushChanges push, CancellationToken cancellationToken)
    {
        if (push.Unknown is not null)
        {
            return DeployScope.All(push.Unknown);
        }

        var targets = await _db.DeployTargets
            .AsNoTracking()
            .Where(t => t.ProjectId == projectId)
            .ToListAsync(cancellationToken);
        var services = await _db.Services
            .AsNoTracking()
            .Where(s => s.ProjectId == projectId)
            .ToListAsync(cancellationToken);
        var targetIds = targets.Select(t => t.Id).ToList();
        var everDeployed = (await _db.DeploymentTargets
                .AsNoTracking()
                .Where(t => targetIds.Contains(t.DeployTargetId) && t.Status == DeploymentStatuses.Success)
                .Select(t => t.DeployTargetId)
                .Distinct()
                .ToListAsync(cancellationToken))
            .ToHashSet();
        var servicesById = services.ToDictionary(s => s.Id);

        var affected = new List<Guid>();
        var skipReasons = new Dictionary<Guid, string>();
        foreach (var target in targets)
        {
            var config = DeployTargetConfig.Parse(target.ConfigJson);
            if (!config.IsDeployableTarget)
            {
                continue;
            }

            // Never deployed: there is no running copy to keep, so "nothing it watches changed" is no reason
            // to leave it undeployed.
            if (!everDeployed.Contains(target.Id))
            {
                affected.Add(target.Id);
                continue;
            }

            var service = target.ServiceId is { } serviceId ? servicesById.GetValueOrDefault(serviceId) : null;
            var decision = WatchPaths.Affected(WatchPaths.For(config, service), push.Paths);
            if (decision.Affected)
            {
                affected.Add(target.Id);
            }
            else
            {
                skipReasons[target.Id] = decision.Reason;
            }
        }

        var withDependencies = WatchPaths.WithDependencies(affected, targets, services, everDeployed);
        foreach (var id in withDependencies)
        {
            skipReasons.Remove(id);
        }

        return new DeployScope(withDependencies, skipReasons, []);
    }

    /// <summary>
    /// The files a push changed: the union of every listed commit's added, modified and removed paths.
    /// A force-push, a new branch, an empty commit list or a list at GitHub's 20-commit cut-off does not
    /// say what changed relative to what is deployed, so those come back as unknown with the reason.
    /// </summary>
    private static PushChanges ReadChanges(JsonElement root)
    {
        var commitSha = root.TryGetProperty("after", out var after) && after.ValueKind == JsonValueKind.String
            ? after.GetString()
            : null;

        if (IsTrue(root, "forced"))
        {
            return new PushChanges([], "This push rewrote the branch's history, so DeployAt could not tell what changed and deployed every service.", commitSha);
        }

        if (IsTrue(root, "created"))
        {
            return new PushChanges([], "This push created the branch, so there is nothing to compare it with; DeployAt deployed every service.", commitSha);
        }

        if (!root.TryGetProperty("commits", out var commits) || commits.ValueKind != JsonValueKind.Array || commits.GetArrayLength() == 0)
        {
            return new PushChanges([], "GitHub did not list the commits in this push, so DeployAt could not tell what changed and deployed every service.", commitSha);
        }

        if (commits.GetArrayLength() >= GitHubCommitListLimit)
        {
            return new PushChanges([], $"This push has at least {GitHubCommitListLimit} commits, more than GitHub lists, so DeployAt could not tell what changed and deployed every service.", commitSha);
        }

        var paths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var commit in commits.EnumerateArray())
        {
            if (commit.ValueKind != JsonValueKind.Object)
            {
                return new PushChanges([], "GitHub sent a commit in this push without its file list, so DeployAt deployed every service.", commitSha);
            }

            var listed = 0;
            foreach (var field in new[] { "added", "modified", "removed" })
            {
                if (!commit.TryGetProperty(field, out var files))
                {
                    continue;
                }

                if (files.ValueKind != JsonValueKind.Array)
                {
                    return new PushChanges([], "GitHub sent a commit in this push without its file list, so DeployAt deployed every service.", commitSha);
                }

                foreach (var file in files.EnumerateArray())
                {
                    if (file.ValueKind == JsonValueKind.String && file.GetString() is { Length: > 0 } path)
                    {
                        paths.Add(path);
                        listed++;
                    }
                }
            }

            // A merge commit lists nothing when it only carries conflict resolutions, so its changes are
            // invisible to the union; skipping on the other commits' files alone could leave a changed
            // service undeployed. An empty commit takes the same path, which costs a redeploy, not a miss.
            if (listed == 0)
            {
                return new PushChanges([], "A commit in this push lists no changed files (a merge can carry changes it does not list), so DeployAt could not tell what changed and deployed every service.", commitSha);
            }
        }

        return new PushChanges(paths, null, commitSha);
    }

    private static bool IsTrue(JsonElement root, string property) =>
        root.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.True;

    internal static bool VerifySignature(string payload, string? signatureHeader, string secret)
    {
        if (string.IsNullOrWhiteSpace(signatureHeader) || !signatureHeader.StartsWith("sha256=", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var provided = signatureHeader["sha256=".Length..];
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        var hash = hmac.ComputeHash(Encoding.UTF8.GetBytes(payload));
        var expected = Convert.ToHexString(hash).ToLowerInvariant();

        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(expected),
            Encoding.UTF8.GetBytes(provided));
    }
}
