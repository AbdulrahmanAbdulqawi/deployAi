using DeployAI.Core.Deployments;
using DeployAI.Core.Security;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.GitHub;
using Hangfire;
using Microsoft.EntityFrameworkCore;

namespace DeployAI.Api.Services.Releases;

/// <summary>Where GitHub's checks for a commit got to, once DeployAt's own are left out.</summary>
public enum CommitChecksOutcome
{
    /// <summary>Every check finished and none failed.</summary>
    Passed,

    /// <summary>At least one check failed; whether others are still running does not matter.</summary>
    Failed,

    /// <summary>None failed yet, and at least one has not finished.</summary>
    Running,

    /// <summary>GitHub reports no checks at all for the commit.</summary>
    None
}

/// <summary>The outcome, and the checks it names: the failed ones when failed, the running ones when running, every one when passed.</summary>
public sealed record CommitChecksVerdict(CommitChecksOutcome Outcome, IReadOnlyList<string> Names)
{
    /// <summary>DeployAt's own commit statuses and checks (<c>deployat/production</c>, ...).</summary>
    public const string OwnContextPrefix = "deployat/";

    // A completed run that ended in any of these did not pass. action_required is not here: it waits on
    // a person (approving a workflow), so it is still running until the hour runs out.
    private static readonly HashSet<string> FailedConclusions = new(StringComparer.OrdinalIgnoreCase)
    {
        "failure", "timed_out", "cancelled", "startup_failure", "stale"
    };

    private static readonly HashSet<string> PassedConclusions = new(StringComparer.OrdinalIgnoreCase)
    {
        "success", "neutral", "skipped"
    };

    /// <summary>
    /// Folds a commit's statuses and check runs into one answer, ignoring DeployAt's own: a release DeployAt
    /// reported as failed would otherwise block every push after it, and a pending one would wait on itself.
    /// </summary>
    public static CommitChecksVerdict Evaluate(GitHubCommitChecks checks)
    {
        var failed = new List<string>();
        var running = new List<string>();
        var all = new List<string>();

        foreach (var status in checks.Statuses.Where(s => !IsOwn(s.Context)))
        {
            all.Add(status.Context);
            switch (status.State.ToLowerInvariant())
            {
                case "failure" or "error":
                    failed.Add(status.Context);
                    break;
                case "success":
                    break;
                default:
                    running.Add(status.Context);
                    break;
            }
        }

        foreach (var run in checks.CheckRuns.Where(r => !IsOwn(r.Name)))
        {
            all.Add(run.Name);
            if (!string.Equals(run.Status, "completed", StringComparison.OrdinalIgnoreCase))
            {
                running.Add(run.Name);
            }
            else if (run.Conclusion is { } conclusion && FailedConclusions.Contains(conclusion))
            {
                failed.Add(run.Name);
            }
            else if (run.Conclusion is null || !PassedConclusions.Contains(run.Conclusion))
            {
                running.Add(run.Name);
            }
        }

        if (failed.Count > 0)
        {
            return new(CommitChecksOutcome.Failed, Distinct(failed));
        }

        if (running.Count > 0)
        {
            return new(CommitChecksOutcome.Running, Distinct(running));
        }

        return all.Count == 0
            ? new(CommitChecksOutcome.None, [])
            : new(CommitChecksOutcome.Passed, Distinct(all));
    }

    private static bool IsOwn(string name) => name.StartsWith(OwnContextPrefix, StringComparison.OrdinalIgnoreCase);

    private static IReadOnlyList<string> Distinct(List<string> names) => names.Distinct(StringComparer.Ordinal).ToList();
}

/// <summary>
/// Plan item 5.3: holds a push's deployment until GitHub's checks for its commit have finished. The
/// orchestrator leaves a push to a project that asked to wait as a pending deployment with no jobs and
/// schedules this; green or no checks starts it, a failure or an hour of waiting records it as skipped
/// with the reason, and anything else asks again later.
/// </summary>
/// <remarks>
/// The held push is an ordinary pending deployment so that plan 4.5 applies to it unchanged: a newer push
/// supersedes it (and deploys what it would have), and this job then finds it cancelled and does nothing.
/// The run gate only waits on targets in progress, so a held deployment never blocks a deploy from the UI.
/// </remarks>
public sealed class CommitChecksGateJob(
    DeployAIDbContext db,
    IGitHubService gitHub,
    IEncryptionService encryption,
    IBackgroundJobClient jobs,
    TimeProvider time,
    ILogger<CommitChecksGateJob> logger)
{
    /// <summary>
    /// The first look waits this long: GitHub registers a push's checks a few seconds after the push, and
    /// asking at once would read "no checks" and deploy without waiting for any.
    /// </summary>
    public static readonly TimeSpan FirstCheckAfter = TimeSpan.FromSeconds(30);

    /// <summary>How long a push waits for its checks, counted from when it was held, before it is given up.</summary>
    public static readonly TimeSpan MaxWait = TimeSpan.FromMinutes(60);

    /// <summary>The longest gap between two looks.</summary>
    public static readonly TimeSpan MaxInterval = TimeSpan.FromMinutes(5);

    /// <summary>The first log line of a held deployment.</summary>
    public static string WaitingLine(string? commitSha) =>
        $"Waiting for your GitHub checks on {Short(commitSha)} to finish before deploying.";

    /// <summary>How long to wait before look number <paramref name="attempt"/>: doubling from 30 seconds, at most 5 minutes.</summary>
    public static TimeSpan DelayBefore(int attempt)
    {
        var seconds = FirstCheckAfter.TotalSeconds * Math.Pow(2, Math.Min(attempt, 10));
        return TimeSpan.FromSeconds(Math.Min(seconds, MaxInterval.TotalSeconds));
    }

    [AutomaticRetry(Attempts = 0)]
    public async Task RunAsync(Guid deploymentId, int attempt, CancellationToken cancellationToken)
    {
        var deployment = await db.Deployments
            .Include(d => d.Targets)
            .Include(d => d.Project).ThenInclude(p => p.User)
            .Include(d => d.Project).ThenInclude(p => p.DeployTargets)
            .FirstOrDefaultAsync(d => d.Id == deploymentId, cancellationToken);
        var held = deployment?.Targets.Where(t => t.Status != DeploymentStatuses.Skipped).ToList() ?? [];
        if (deployment is null || deployment.Status != DeploymentStatuses.Pending ||
            held.Count == 0 || held.Any(t => t.Status != DeploymentStatuses.Pending))
        {
            // Superseded by a newer push, cancelled by the user, or already decided: not this job's any more.
            logger.LogInformation("Deployment {DeploymentId} is no longer waiting for checks; nothing to do.", deploymentId);
            return;
        }

        var sha = deployment.GitCommitSha;
        var repo = deployment.Project.GitHubRepoFullName.Split('/', 2, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (string.IsNullOrWhiteSpace(sha) || repo.Length != 2)
        {
            await SkipAsync(deployment, held, "Not deployed: DeployAt could not tell which commit's checks to wait for", cancellationToken);
            return;
        }

        var token = encryption.Decrypt(deployment.Project.User.GitHubTokenEncrypted);
        var checks = await gitHub.GetCommitChecksAsync(token, repo[0], repo[1], sha, cancellationToken);
        var verdict = checks is null ? null : CommitChecksVerdict.Evaluate(checks);

        switch (verdict?.Outcome)
        {
            case CommitChecksOutcome.Passed:
                await ReleaseAsync(deployment, held,
                    $"Your GitHub checks for {Short(sha)} passed ({string.Join(", ", verdict.Names)}); deploying.", cancellationToken);
                return;
            case CommitChecksOutcome.None:
                await ReleaseAsync(deployment, held,
                    $"GitHub reports no checks for {Short(sha)}, so there was nothing to wait for; deploying.", cancellationToken);
                return;
            case CommitChecksOutcome.Failed:
                await SkipAsync(deployment, held,
                    $"Not deployed: the checks for {Short(sha)} failed ({string.Join(", ", verdict.Names)})", cancellationToken);
                return;
        }

        // Still running, or GitHub could not be read: an unread answer is never taken as "no checks".
        var now = time.GetUtcNow();
        var deadline = deployment.CreatedAt + MaxWait;
        if (now >= deadline)
        {
            var reason = verdict is null
                ? $"Not deployed: DeployAt could not read the checks for {Short(sha)} from GitHub for {MaxWait.TotalMinutes:0} minutes"
                : $"Not deployed: the checks for {Short(sha)} were still running after {MaxWait.TotalMinutes:0} minutes ({string.Join(", ", verdict.Names)})";
            await SkipAsync(deployment, held, reason, cancellationToken);
            return;
        }

        var next = attempt + 1;
        var delay = DelayBefore(next);
        var at = now + delay > deadline ? deadline : now + delay;
        jobs.Schedule<CommitChecksGateJob>(job => job.RunAsync(deploymentId, next, CancellationToken.None), at);
    }

    /// <summary>Starts the held targets in the run order the orchestrator would have used.</summary>
    private async Task ReleaseAsync(Deployment deployment, IReadOnlyList<DeploymentTarget> held, string line, CancellationToken cancellationToken)
    {
        var services = await db.Services.Where(s => s.ProjectId == deployment.ProjectId).ToListAsync(cancellationToken);
        var ordered = DeploymentOrchestrator.OrderDeploymentTargetIds(
            deployment, deployment.Project, held.Select(t => t.Id).ToList(), services);
        await AppendLineAsync(ordered[0], line, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        DeploymentOrchestrator.EnqueueRun(jobs, ordered);
    }

    /// <summary>
    /// Records the held deployment as skipped, with <paramref name="reason"/> on every held row and its log.
    /// Conditional on the rows still being pending, as the coalescer's writes are: a newer push may be
    /// superseding the same deployment at this moment, and its cancel must not be overwritten.
    /// </summary>
    private async Task SkipAsync(Deployment deployment, IReadOnlyList<DeploymentTarget> held, string reason, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var skipped = await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE deployment_targets
            SET "Status" = {DeploymentStatuses.Skipped}, "Stage" = {ServiceReleaseStageValues.Skipped}, "SkipReason" = {reason}, "CompletedAt" = {now}
            WHERE "DeploymentId" = {deployment.Id} AND "Status" = {DeploymentStatuses.Pending}
            """,
            cancellationToken);
        var closed = await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            UPDATE deployments
            SET "Status" = {DeploymentStatuses.Skipped}, "CompletedAt" = {now}
            WHERE "Id" = {deployment.Id} AND "Status" = {DeploymentStatuses.Pending}
            """,
            cancellationToken);
        if (skipped != held.Count || closed == 0)
        {
            await transaction.RollbackAsync(cancellationToken);
            logger.LogInformation("Deployment {DeploymentId} changed while its checks were read; leaving it.", deployment.Id);
            return;
        }

        foreach (var row in held)
        {
            await AppendLineAsync(row.Id, reason, cancellationToken);
        }

        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        logger.LogInformation("Deployment {DeploymentId} not deployed: {Reason}", deployment.Id, reason);
    }

    private async Task AppendLineAsync(Guid deploymentTargetId, string line, CancellationToken cancellationToken)
    {
        var last = await db.DeploymentLogs
            .Where(l => l.DeploymentTargetId == deploymentTargetId)
            .Select(l => (int?)l.Sequence)
            .MaxAsync(cancellationToken);
        db.DeploymentLogs.Add(new DeploymentLog
        {
            DeploymentTargetId = deploymentTargetId,
            Sequence = (last ?? -1) + 1,
            Line = line,
            LoggedAt = time.GetUtcNow()
        });
    }

    private static string Short(string? sha) =>
        string.IsNullOrWhiteSpace(sha) ? "this push" : sha[..Math.Min(7, sha.Length)];
}
