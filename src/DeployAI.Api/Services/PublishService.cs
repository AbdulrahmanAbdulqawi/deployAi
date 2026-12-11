using DeployAI.Api.Services.DeploymentTemplates;
using DeployAI.Core.Deployments;
using DeployAI.Core.Exceptions;
using DeployAI.Data;
using Microsoft.EntityFrameworkCore;

namespace DeployAI.Api.Services;

/// <summary>Publish in one step: deploy, or add DeployAt's own files after one approval and then deploy.</summary>
public interface IPublishService
{
    /// <summary>
    /// Deploys the project. When readiness stops it only for files DeployAt writes itself, returns
    /// <see cref="PublishStatus.NeedsApproval"/> naming them; called again with
    /// <paramref name="approveSetupFiles"/>, opens (or reuses) the setup pull request, merges it and deploys.
    /// </summary>
    Task<PublishResult> PublishAsync(Guid projectId, Guid userId, bool approveSetupFiles, CancellationToken cancellationToken);

    /// <summary>
    /// What the branch comparison says about publishing this project now (plan item 5.2), asked before Publish so
    /// the user reads it in the confirm step. Read-only: deploys nothing.
    /// </summary>
    Task<BranchDivergence> CheckBranchAsync(Guid projectId, Guid userId, CancellationToken cancellationToken);
}

/// <inheritdoc cref="IPublishService"/>
/// <remarks>
/// Plan item 4.21. A first deploy used to be four steps for files DeployAt writes anyway: a readiness
/// score ("required fixes, 33%"), "Fix setup", a pull request to merge on GitHub, then Publish again. A
/// non-technical user stopped at the second. Now the only thing listed for the user is what DeployAt cannot
/// write: a file no template covers. Owner decision D-K: DeployAt merges its own setup PR — still a PR,
/// never a direct push to the default branch.
/// </remarks>
internal sealed class PublishService(
    DeployAIDbContext db,
    IDeploymentOrchestrator orchestrator,
    IDeploymentReadinessService readiness,
    IDeploymentSetupService setup,
    DeploymentTemplateResolver templates,
    IBranchDivergenceCheck? divergence = null) : IPublishService
{
    public async Task<PublishResult> PublishAsync(Guid projectId, Guid userId, bool approveSetupFiles, CancellationToken cancellationToken)
    {
        var project = await db.Projects
            .Include(p => p.DeployTargets)
            .FirstOrDefaultAsync(p => p.Id == projectId && p.UserId == userId, cancellationToken)
            ?? throw new DeployAIException("project_not_found", "We couldn't find that app.");
        var branch = string.IsNullOrWhiteSpace(project.DefaultBranch) ? "main" : project.DefaultBranch;

        // Triggering first, rather than scanning first, keeps one readiness rule: the orchestrator's. It
        // also runs the shape repair (4.19) before readiness, so the scan below reads the repaired project.
        var started = await TryTriggerAsync(projectId, userId, branch, cancellationToken);
        if (started is not null)
        {
            return new PublishResult(PublishStatus.Started, started.DeploymentId, [], [], BranchWarning: started.BranchWarning);
        }

        var scan = await readiness.ScanProjectAsync(projectId, branch, cancellationToken);
        var parts = DeployTargetPlanParts.FromTargets(project.DeployTargets.Where(t => t.RemovedAt is null));
        var generatable = scan.MissingFiles
            .Where(file => file.Severity is DeploymentFileSeverity.Blocking or DeploymentFileSeverity.Recommended)
            .ToList();
        // A file readiness already corrected (a generated Dockerfile left on an older .NET) is DeployAt's to
        // write as surely as one a template covers, and setup commits it as it is.
        var written = templates.ResolveForGaps(parts, generatable)
            .Select(template => template.TargetPath)
            .Concat(generatable.Where(file => file.Replacement is not null).Select(file => file.Path))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        // One line per file: two findings about one file read as two files to a user approving them.
        var filesToAdd = generatable
            .Where(file => written.Contains(file.Path))
            .Select(file => file.Path)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var filesToFix = scan.MissingFiles
            .Where(file => file.Severity == DeploymentFileSeverity.Blocking && !written.Contains(file.Path))
            .ToList();

        if (filesToFix.Count > 0 || filesToAdd.Count == 0)
        {
            return new PublishResult(
                PublishStatus.Blocked, null, filesToAdd, filesToFix,
                DeploymentOrchestrator.BuildNotReadyMessage(scan with { MissingFiles = filesToFix }),
                BranchWarning: await BranchWarningAsync(projectId, userId, cancellationToken));
        }

        if (!approveSetupFiles)
        {
            return new PublishResult(
                PublishStatus.NeedsApproval, null, filesToAdd, [],
                "DeployAt needs to add these files to your repository before it can publish.",
                BranchWarning: await BranchWarningAsync(projectId, userId, cancellationToken));
        }

        var repo = project.GitHubRepoFullName.Split('/', 2, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (repo.Length != 2)
        {
            throw new DeployAIException("invalid_repository", "This app is not linked to a GitHub repository.");
        }

        // An open setup PR is DeployAt's own earlier answer to the same gap: merge it rather than open a second.
        var pending = await setup.FindPendingSetupAsync(userId, repo[0], repo[1], branch, cancellationToken);
        var (number, url) = pending is not null
            ? (pending.PullRequestNumber, pending.PullRequestUrl)
            : await OpenSetupAsync(userId, repo[0], repo[1], branch, parts, projectId, cancellationToken);

        await setup.MergeSetupPullRequestAsync(userId, repo[0], repo[1], number, projectId, cancellationToken);

        var deployment = await orchestrator.TriggerAsync(projectId, userId, branch, cancellationToken);
        return new PublishResult(
            PublishStatus.Started, deployment.DeploymentId, filesToAdd, [], PullRequestUrl: url, BranchWarning: deployment.BranchWarning);
    }

    public async Task<BranchDivergence> CheckBranchAsync(Guid projectId, Guid userId, CancellationToken cancellationToken) =>
        divergence is null
            ? BranchDivergence.None
            : await divergence.CheckProjectAsync(projectId, userId, cancellationToken) ?? BranchDivergence.None;

    /// <summary>
    /// The branch sentence for a Publish that did not start a deploy, so the approval the user is asked for
    /// shows it too. A started deploy carries the orchestrator's own, which is also its first log line.
    /// </summary>
    private async Task<string?> BranchWarningAsync(Guid projectId, Guid userId, CancellationToken cancellationToken) =>
        (await CheckBranchAsync(projectId, userId, cancellationToken)).Warning;

    private async Task<(int Number, string Url)> OpenSetupAsync(
        Guid userId, string owner, string repo, string branch, IReadOnlyList<DeploymentPlanPart> parts, Guid projectId, CancellationToken cancellationToken)
    {
        var opened = await setup.GenerateSetupBranchAsync(
            userId, owner, repo, new DeploymentSetupRequest(branch, parts, projectId), null, cancellationToken);
        return (opened.PullRequestNumber, opened.PullRequestUrl);
    }

    private async Task<TriggerDeploymentResult?> TryTriggerAsync(Guid projectId, Guid userId, string branch, CancellationToken cancellationToken)
    {
        try
        {
            return await orchestrator.TriggerAsync(projectId, userId, branch, cancellationToken);
        }
        catch (DeployAIException ex) when (ex.ErrorCode == "deployment_not_ready")
        {
            return null;
        }
    }
}
