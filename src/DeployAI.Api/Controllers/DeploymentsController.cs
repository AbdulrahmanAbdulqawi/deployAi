using DeployAI.Api.Services;
using DeployAI.Api.Services.Releases;
using DeployAI.Core.Deployments;
using DeployAI.Core.Exceptions;
using DeployAI.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.Timeouts;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json;

namespace DeployAI.Api.Controllers;

/// <summary>
/// Triggers and inspects deployments: starting a full or single-target deploy, listing history,
/// reading logs, post-deploy verification, Claude-generated fixes for failed/unverified targets,
/// and restoring a project's previous working deployment.
/// </summary>
[ApiController]
[Authorize]
[Route("api")]
public sealed class DeploymentsController : ControllerBase
{
    private readonly DeployAIDbContext _db;
    private readonly ICurrentUserService _currentUser;
    private readonly IDeploymentOrchestrator _orchestrator;
    private readonly IDeploymentFixService _fixService;
    private readonly IDeploymentVerificationService _deploymentVerification;
    private readonly IPublishService _publish;

    public DeploymentsController(
        DeployAIDbContext db,
        ICurrentUserService currentUser,
        IDeploymentOrchestrator orchestrator,
        IDeploymentFixService fixService,
        IDeploymentVerificationService deploymentVerification,
        IPublishService publish)
    {
        _db = db;
        _publish = publish;
        _currentUser = currentUser;
        _orchestrator = orchestrator;
        _fixService = fixService;
        _deploymentVerification = deploymentVerification;
    }

    /// <summary>
    /// Publish in one step (plan item 4.21): deploys, or answers which files DeployAt has to add first;
    /// sent again with <c>approveSetupFiles</c>, adds them through its own setup pull request, merges it and
    /// deploys. What DeployAt cannot write is the only thing that stops it.
    /// </summary>
    [HttpPost("projects/{projectId:guid}/publish")]
    public async Task<ActionResult<PublishResult>> Publish(Guid projectId, [FromBody] PublishRequest request, CancellationToken cancellationToken) =>
        Ok(await _publish.PublishAsync(projectId, RequireUserId(), request.ApproveSetupFiles, cancellationToken));

    /// <summary>
    /// What publishing this project now would deploy, compared with the repository's default branch, or with
    /// the version live now when it is the default branch (plan item 5.2). Asked before Publish, so the user
    /// reads it in the confirm step; deploys nothing. "Could not compare" is an answer, never an error.
    /// </summary>
    [HttpGet("projects/{projectId:guid}/publish/branch-check")]
    public async Task<ActionResult<BranchDivergence>> CheckPublishBranch(Guid projectId, CancellationToken cancellationToken) =>
        Ok(await _publish.CheckBranchAsync(projectId, RequireUserId(), cancellationToken));

    /// <summary>
    /// Triggers a deployment of every deploy target on a project. Returns immediately (202) with
    /// the deployment's initial status - the actual deploy runs asynchronously in the background.
    /// </summary>
    /// <param name="projectId">The project to deploy.</param>
    /// <param name="request">
    /// Branch to deploy (the project's default branch if omitted), and whether the user chose "Deploy anyway".
    /// </param>
    [HttpPost("projects/{projectId:guid}/deployments")]
    public async Task<IActionResult> Trigger(Guid projectId, [FromBody] TriggerDeploymentRequest request, CancellationToken cancellationToken)
    {
        var userId = RequireUserId();
        var project = await _db.Projects.FirstOrDefaultAsync(p => p.Id == projectId && p.UserId == userId, cancellationToken);
        if (project is null)
        {
            return NotFound(new { error = new { code = "not_found", message = "We couldn't find that app." } });
        }

        var branch = string.IsNullOrWhiteSpace(request.Branch) ? project.DefaultBranch : request.Branch;
        var result = await _orchestrator.TriggerAsync(
            projectId, userId, branch, null, DeploymentTriggeredBy.User, request.DeployAnyway, cancellationToken);

        return Accepted(new
        {
            deploymentId = result.DeploymentId,
            status = result.Status,
            targets = result.Targets.Select(t => new { providerName = t.ProviderName, status = t.Status })
        });
    }

    /// <summary>
    /// Triggers a deployment of a single deploy target only (e.g. redeploy just the server after a
    /// backend-only change), rather than every target on the project like <see cref="Trigger"/>.
    /// </summary>
    /// <param name="projectId">The project the target belongs to.</param>
    /// <param name="deployTargetId">The single deploy target to deploy.</param>
    /// <param name="request">Branch to deploy; defaults to the project's default branch if omitted.</param>
    [HttpPost("projects/{projectId:guid}/deployments/targets/{deployTargetId:guid}")]
    public async Task<IActionResult> TriggerTarget(
        Guid projectId,
        Guid deployTargetId,
        [FromBody] TriggerDeploymentRequest request,
        CancellationToken cancellationToken)
    {
        var userId = RequireUserId();
        var project = await _db.Projects.FirstOrDefaultAsync(p => p.Id == projectId && p.UserId == userId, cancellationToken);
        if (project is null)
        {
            return NotFound(new { error = new { code = "not_found", message = "We couldn't find that app." } });
        }

        var branch = string.IsNullOrWhiteSpace(request.Branch) ? project.DefaultBranch : request.Branch;
        var result = await _orchestrator.TriggerTargetAsync(projectId, userId, deployTargetId, branch, cancellationToken);

        return Accepted(new
        {
            deploymentId = result.DeploymentId,
            status = result.Status,
            targets = result.Targets.Select(t => new { providerName = t.ProviderName, status = t.Status })
        });
    }

    /// <summary>Lists a project's deployment history, newest first.</summary>
    /// <param name="projectId">The project to list deployments for.</param>
    /// <param name="page">1-based page number.</param>
    /// <param name="perPage">Page size.</param>
    [HttpGet("projects/{projectId:guid}/deployments")]
    public async Task<IActionResult> ListForProject(Guid projectId, [FromQuery] int page = 1, [FromQuery] int perPage = 20, CancellationToken cancellationToken = default)
    {
        var userId = RequireUserId();
        var projectExists = await _db.Projects.AnyAsync(p => p.Id == projectId && p.UserId == userId, cancellationToken);
        if (!projectExists)
        {
            return NotFound(new { error = new { code = "not_found", message = "We couldn't find that app." } });
        }

        var query = _db.Deployments
            .Where(d => d.ProjectId == projectId)
            .Include(d => d.Targets)
                .ThenInclude(t => t.DeployTarget)
            // History keeps a removed target's runs (D-G): the filter would drop them from the join.
            .IgnoreQueryFilters()
            .OrderByDescending(d => d.CreatedAt);

        var total = await query.CountAsync(cancellationToken);
        var deployments = await query
            .Skip((page - 1) * perPage)
            .Take(perPage)
            .ToListAsync(cancellationToken);

        return Ok(new
        {
            deployments = deployments.Select(MapDeploymentSummary),
            page,
            hasMore = page * perPage < total
        });
    }

    /// <summary>Gets a single deployment's detail, including per-target status.</summary>
    /// <param name="id">The deployment to fetch.</param>
    [HttpGet("deployments/{id:guid}")]
    public async Task<IActionResult> Get(Guid id, CancellationToken cancellationToken)
    {
        var userId = RequireUserId();
        var deployment = await _db.Deployments
            .Include(d => d.Targets)
                .ThenInclude(t => t.DeployTarget)
            // History keeps a removed target's runs (D-G): the filter would drop them from the join.
            .IgnoreQueryFilters()
            .Include(d => d.Project)
            .FirstOrDefaultAsync(d => d.Id == id && d.Project.UserId == userId, cancellationToken);

        if (deployment is null)
        {
            return NotFound(new { error = new { code = "not_found", message = "We couldn't find that update." } });
        }

        return Ok(MapDeploymentDetail(deployment));
    }

    /// <summary>
    /// Runs live post-deploy verification checks (reachability, CORS, split-origin wiring, health)
    /// against a deployment's actual URLs, for one side or both.
    /// </summary>
    /// <param name="id">The deployment to verify.</param>
    /// <param name="scope">"website", "server", or "both" (default).</param>
    [HttpPost("deployments/{id:guid}/verify")]
    public async Task<IActionResult> Verify(
        Guid id,
        [FromQuery] string scope = "both",
        CancellationToken cancellationToken = default)
    {
        var userId = RequireUserId();
        var deployment = await _db.Deployments
            .Include(d => d.Project)
            .FirstOrDefaultAsync(d => d.Id == id && d.Project.UserId == userId, cancellationToken);

        if (deployment is null)
        {
            return NotFound(new { error = new { code = "not_found", message = "We couldn't find that update." } });
        }

        if (!Enum.TryParse<DeploymentVerificationScope>(scope, ignoreCase: true, out var parsedScope))
        {
            return BadRequest(new { error = new { code = "invalid_scope", message = "Scope must be website, server, or both." } });
        }

        var result = await _deploymentVerification.VerifyAsync(id, parsedScope, cancellationToken);
        return Ok(new
        {
            success = result.Success,
            scope = result.Scope,
            completedAt = result.CompletedAt,
            checks = result.Checks.Select(check => new
            {
                id = check.Id,
                target = check.Target,
                label = check.Label,
                status = check.Status,
                message = check.Message,
                url = check.Url,
                suggestedAction = check.SuggestedAction,
                canRequestClaudeFix = check.CanRequestClaudeFix,
                referencedFiles = check.ReferencedFiles
            })
        });
    }

    /// <summary>Gets a deployment's build/deploy logs, in order, optionally filtered to one target.</summary>
    /// <param name="id">The deployment to read logs for.</param>
    /// <param name="target">Optional deployment target id to restrict logs to.</param>
    [HttpGet("deployments/{id:guid}/logs")]
    public async Task<IActionResult> GetLogs(Guid id, [FromQuery] Guid? target, CancellationToken cancellationToken)
    {
        var userId = RequireUserId();
        var deployment = await _db.Deployments
            .Include(d => d.Targets)
                .ThenInclude(t => t.DeployTarget)
            // History keeps a removed target's runs (D-G): the filter would drop them from the join.
            .IgnoreQueryFilters()
            .Include(d => d.Project)
            .FirstOrDefaultAsync(d => d.Id == id && d.Project.UserId == userId, cancellationToken);

        if (deployment is null)
        {
            return NotFound(new { error = new { code = "not_found", message = "We couldn't find that update." } });
        }

        var targetIds = deployment.Targets.Select(t => t.Id).ToList();
        if (target is not null)
        {
            targetIds = targetIds.Where(tid => tid == target.Value).ToList();
        }

        var logs = await _db.DeploymentLogs
            .Where(l => targetIds.Contains(l.DeploymentTargetId))
            .OrderBy(l => l.Sequence)
            .Join(_db.DeploymentTargets, l => l.DeploymentTargetId, t => t.Id, (l, t) => new
            {
                targetId = t.Id,
                providerName = t.ProviderName,
                sequence = l.Sequence,
                line = l.Line,
                loggedAt = l.LoggedAt
            })
            .ToListAsync(cancellationToken);

        return Ok(new { logs });
    }

    /// <summary>
    /// Uses Claude to analyze a failed deploy target and generate a fix pull request, streaming
    /// progress as newline-delimited JSON (<c>started</c>/<c>log</c>/<c>complete</c>/<c>error</c>
    /// events) since generation can take minutes.
    /// </summary>
    /// <param name="id">The deployment containing the failed target.</param>
    /// <param name="targetId">The failed deployment target to generate a fix for.</param>
    [HttpPost("deployments/{id:guid}/targets/{targetId:guid}/fix")]
    [RequestTimeout("claude-agent")]
    public async Task GenerateFix(
        Guid id,
        Guid targetId,
        CancellationToken cancellationToken)
    {
        var userId = RequireUserId();
        Response.ContentType = "application/x-ndjson; charset=utf-8";
        Response.Headers.CacheControl = "no-cache";
        var startedAt = DateTimeOffset.UtcNow;
        await WriteStreamEventAsync(new { type = "started", startedAt }, cancellationToken);

        async Task ReportActivity(string message)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            await WriteStreamEventAsync(new { type = "log", message }, cancellationToken);
        }

        try
        {
            var result = await _fixService.GenerateFixPullRequestAsync(
                userId,
                id,
                targetId,
                ReportActivity,
                cancellationToken);

            var durationSeconds = (int)Math.Max(0, (DateTimeOffset.UtcNow - startedAt).TotalSeconds);
            await WriteStreamEventAsync(
                new
                {
                    type = "complete",
                    branchName = result.BranchName,
                    pullRequestNumber = result.PullRequestNumber,
                    pullRequestUrl = result.PullRequestUrl,
                    committedFiles = result.CommittedFiles,
                    durationSeconds
                },
                cancellationToken);
        }
        catch (DeployAIException ex)
        {
            await WriteStreamEventAsync(new { type = "error", code = ex.ErrorCode, message = ex.Message }, CancellationToken.None);
        }
        catch (OperationCanceledException)
        {
            await WriteStreamEventAsync(
                new
                {
                    type = "error",
                    code = "claude_request_timeout",
                    message = "The request was canceled or timed out. Try again — large repositories can take several minutes."
                },
                CancellationToken.None);
        }
    }

    /// <summary>
    /// Uses Claude to fix a specific failed <see cref="Verify"/> check (e.g. missing split-origin
    /// wiring) rather than a fully failed deploy target, streaming progress the same way as
    /// <see cref="GenerateFix"/>.
    /// </summary>
    /// <param name="id">The verified deployment.</param>
    /// <param name="request">Which failed check and target to generate a fix for.</param>
    [HttpPost("deployments/{id:guid}/verification-fix")]
    [RequestTimeout("claude-agent")]
    public async Task GenerateVerificationFix(
        Guid id,
        [FromBody] VerificationFixRequest request,
        CancellationToken cancellationToken)
    {
        var userId = RequireUserId();
        Response.ContentType = "application/x-ndjson; charset=utf-8";
        Response.Headers.CacheControl = "no-cache";
        var startedAt = DateTimeOffset.UtcNow;
        await WriteStreamEventAsync(new { type = "started", startedAt }, cancellationToken);

        async Task ReportActivity(string message)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

            await WriteStreamEventAsync(new { type = "log", message }, cancellationToken);
        }

        try
        {
            var result = await _fixService.GenerateVerificationFixPullRequestAsync(
                userId,
                id,
                request.CheckId,
                request.TargetId,
                ReportActivity,
                cancellationToken);

            var durationSeconds = (int)Math.Max(0, (DateTimeOffset.UtcNow - startedAt).TotalSeconds);
            await WriteStreamEventAsync(
                new
                {
                    type = "complete",
                    branchName = result.BranchName,
                    pullRequestNumber = result.PullRequestNumber,
                    pullRequestUrl = result.PullRequestUrl,
                    committedFiles = result.CommittedFiles,
                    durationSeconds
                },
                cancellationToken);
        }
        catch (DeployAIException ex)
        {
            await WriteStreamEventAsync(new { type = "error", code = ex.ErrorCode, message = ex.Message }, CancellationToken.None);
        }
        catch (OperationCanceledException)
        {
            await WriteStreamEventAsync(
                new
                {
                    type = "error",
                    code = "claude_request_timeout",
                    message = "The request was canceled or timed out. Try again — large repositories can take several minutes."
                },
                CancellationToken.None);
        }
    }

    private async Task WriteStreamEventAsync(object payload, CancellationToken cancellationToken)
    {
        var line = JsonSerializer.Serialize(payload) + "\n";
        await Response.WriteAsync(line, cancellationToken);
        await Response.Body.FlushAsync(cancellationToken);
    }

    /// <summary>
    /// Re-triggers the project's most recent previously-successful deployment as a way to roll
    /// back after a bad deploy at <paramref name="id"/>. A Coolify target whose earlier release the
    /// ledger recorded goes back through the release rollback instead (plan item 4.39) and reports
    /// <c>going_back</c>.
    /// </summary>
    /// <param name="id">The (typically failed) deployment to roll back from.</param>
    [HttpPost("deployments/{id:guid}/restore")]
    public async Task<IActionResult> Restore(Guid id, CancellationToken cancellationToken)
    {
        var userId = RequireUserId();
        var restoreService = HttpContext.RequestServices.GetRequiredService<IDeploymentRestoreService>();
        var result = await restoreService.RestorePreviousAsync(id, userId, cancellationToken);

        return Ok(new
        {
            deploymentId = result.DeploymentId,
            status = result.Status,
            targets = result.Targets.Select(t => new
            {
                providerName = t.ProviderName,
                status = t.Status,
                message = t.Message
            })
        });
    }

    /// <summary>
    /// The last live releases of each deployable service, newest first, with how going back to each would
    /// work (plan item 4.7): <c>instant</c> from the image the provider kept, <c>rebuild</c>, <c>unknown</c>
    /// when the kept images could not be read, <c>unavailable</c> with the reason.
    /// </summary>
    [HttpGet("projects/{projectId:guid}/releases")]
    public async Task<IActionResult> ListReleases(Guid projectId, CancellationToken cancellationToken)
    {
        var userId = RequireUserId();
        var rollback = HttpContext.RequestServices.GetRequiredService<IReleaseRollbackService>();
        var releases = await rollback.ListReleasesAsync(projectId, userId, cancellationToken);

        return Ok(new
        {
            projectId = releases.ProjectId,
            autoDeployPausedByRollback = releases.AutoDeployPausedByRollback,
            autoDeployPausedAt = releases.AutoDeployPausedAt,
            services = releases.Services.Select(s => new
            {
                deployTargetId = s.DeployTargetId,
                role = s.Role,
                providerName = s.ProviderName,
                releases = s.Releases.Select(r => new
                {
                    deploymentId = r.DeploymentId,
                    deploymentTargetId = r.DeploymentTargetId,
                    commitSha = r.CommitSha,
                    commitMessage = r.CommitMessage,
                    createdAt = r.CreatedAt,
                    isCurrent = r.IsCurrent,
                    hasEnvSnapshot = r.HasEnvSnapshot,
                    restoreKind = ReleaseRestoreKindValues.ToValue(r.RestoreKind),
                    restoreReason = r.RestoreReason
                })
            })
        });
    }

    /// <summary>
    /// Goes back to the release <paramref name="deploymentTargetId"/> names and holds automatic deploys
    /// until they are resumed. 409 when a deploy of the app is running: nothing was changed. 502 when the
    /// rollback was recorded but could not be started: the version that was live stays live.
    /// </summary>
    [HttpPost("releases/{deploymentTargetId:guid}/rollback")]
    public async Task<IActionResult> Rollback(Guid deploymentTargetId, CancellationToken cancellationToken)
    {
        var userId = RequireUserId();
        var rollback = HttpContext.RequestServices.GetRequiredService<IReleaseRollbackService>();
        var outcome = await rollback.RollbackAsync(deploymentTargetId, userId, cancellationToken);
        if (!outcome.Started)
        {
            return Conflict(new { error = new { code = "deploy_running", message = outcome.Message } });
        }

        if (outcome.CouldNotStart)
        {
            // Recorded, but nothing was started: not a success the caller should show as "going back".
            return StatusCode(StatusCodes.Status502BadGateway, new
            {
                error = new { code = "rollback_not_started", message = outcome.Message },
                deploymentId = outcome.DeploymentId,
                deploymentTargetId = outcome.DeploymentTargetId
            });
        }

        return Ok(new
        {
            deploymentId = outcome.DeploymentId,
            deploymentTargetId = outcome.DeploymentTargetId,
            restoreKind = outcome.RestoreKind is { } kind ? ReleaseRestoreKindValues.ToValue(kind) : null,
            message = outcome.Message
        });
    }

    /// <summary>Lets pushes deploy again after a rollback held them.</summary>
    [HttpPost("projects/{projectId:guid}/auto-deploy/resume")]
    public async Task<IActionResult> ResumeAutoDeploy(Guid projectId, CancellationToken cancellationToken)
    {
        var userId = RequireUserId();
        var rollback = HttpContext.RequestServices.GetRequiredService<IReleaseRollbackService>();
        await rollback.ResumeAutoDeployAsync(projectId, userId, cancellationToken);
        return Ok(new { autoDeployPausedByRollback = false });
    }

    private Guid RequireUserId()
    {
        return _currentUser.UserId ?? throw new DeployAIException("unauthorized", "Sign in to continue.");
    }

    private static object MapDeploymentSummary(Data.Entities.Deployment deployment)
    {
        var duration = deployment.CompletedAt.HasValue && deployment.StartedAt.HasValue
            ? (int?)(deployment.CompletedAt.Value - deployment.StartedAt.Value).TotalSeconds
            : null;

        return new
        {
            id = deployment.Id,
            branch = deployment.Branch,
            gitCommitSha = deployment.GitCommitSha,
            gitCommitMessage = deployment.GitCommitMessage,
            status = deployment.Status,
            triggeredBy = deployment.TriggeredBy,
            durationSeconds = duration,
            startedAt = deployment.StartedAt,
            completedAt = deployment.CompletedAt,
            targets = deployment.Targets.Select(t => new
            {
                providerName = t.ProviderName,
                // Role, not provider, is what the UI needs to tell two targets apart: a
                // full-stack app on one server has both halves under the same provider name.
                role = ResolveTargetRole(t),
                status = t.Status,
                deployUrl = t.DeployUrl,
                stage = t.Stage,
                failureReason = t.FailureReason,
                isCurrent = IsCurrentRelease(t),
                imageTag = t.ImageTag,
                skipReason = t.SkipReason,
                actionUrl = t.ActionUrl,
                removed = IsRemoved(t)
            })
        };
    }

    /// <summary>
    /// Whether this service release is the one its deploy target runs now (plan item 4.4, DD-8). The
    /// release's environment snapshot is deliberately never mapped: it holds the app's secrets.
    /// </summary>
    private static bool IsCurrentRelease(Data.Entities.DeploymentTarget target) =>
        target.DeployTarget?.CurrentReleaseId == target.Id;

    /// <summary>Whether the app this run deployed has since been removed (owner decision D-G); false when the target was not loaded.</summary>
    private static bool IsRemoved(Data.Entities.DeploymentTarget target) =>
        target.DeployTarget?.RemovedAt is not null;

    /// <summary>
    /// The role lives in the linked DeployTarget's config rather than on the deployment target
    /// row. Null when the config predates roles being recorded — callers fall back to matching
    /// on provider name, which is only ambiguous once two targets share a provider.
    /// </summary>
    private static string? ResolveTargetRole(Data.Entities.DeploymentTarget target) =>
        target.DeployTarget is null
            ? null
            : DeployTargetConfig.Parse(target.DeployTarget.ConfigJson).Role;

    private static object MapDeploymentDetail(Data.Entities.Deployment deployment)
    {
        var duration = deployment.CompletedAt.HasValue && deployment.StartedAt.HasValue
            ? (int?)(deployment.CompletedAt.Value - deployment.StartedAt.Value).TotalSeconds
            : null;

        return new
        {
            id = deployment.Id,
            projectId = deployment.ProjectId,
            branch = deployment.Branch,
            gitCommitSha = deployment.GitCommitSha,
            gitCommitMessage = deployment.GitCommitMessage,
            status = deployment.Status,
            triggeredBy = deployment.TriggeredBy,
            startedAt = deployment.StartedAt,
            completedAt = deployment.CompletedAt,
            durationSeconds = duration,
            targets = deployment.Targets.Select(t =>
            {
                var analysis = DeploymentFailureAnalysisJson.Parse(t.FailureAnalysisJson);
                return new
                {
                    id = t.Id,
                    deployTargetId = t.DeployTargetId,
                    providerName = t.ProviderName,
                    role = ResolveTargetRole(t),
                    status = t.Status,
                    deployUrl = t.DeployUrl,
                    startedAt = t.StartedAt,
                    completedAt = t.CompletedAt,
                    stage = t.Stage,
                    failureReason = t.FailureReason,
                    isCurrent = IsCurrentRelease(t),
                    imageTag = t.ImageTag,
                    skipReason = t.SkipReason,
                    actionUrl = t.ActionUrl,
                    removed = IsRemoved(t),
                    failureAnalysis = analysis is null
                        ? null
                        : new
                        {
                            category = analysis.Category switch
                            {
                                DeploymentFailureCategory.CodeBuild => "code_build",
                                DeploymentFailureCategory.Infrastructure => "infrastructure",
                                _ => "unknown"
                            },
                            // Null for an analysis stored before reasons existed (plan item 2.1).
                            reason = ReleaseFailureReasonValues.ToValue(analysis.Reason),
                            summary = analysis.Summary,
                            errorExcerpt = analysis.ErrorExcerpt,
                            referencedFiles = analysis.ReferencedFiles,
                            errorCount = analysis.ErrorCount,
                            canRequestClaudeFix = analysis.CanRequestClaudeFix
                        }
                };
            })
        };
    }

    /// <param name="Branch">Branch to deploy; the project's default branch when omitted.</param>
    /// <param name="DeployAnyway">
    /// The user chose "Deploy anyway" over a deploy DeployAt stopped as certain to fail (owner decision D-I):
    /// kept on the deployment, which builds past such a finding and says so in its log. Ignored by the
    /// single-target redeploy.
    /// </param>
    public sealed record TriggerDeploymentRequest(string? Branch, bool DeployAnyway = false);

    public sealed record PublishRequest(bool ApproveSetupFiles);

    public sealed record VerificationFixRequest(string CheckId, Guid? TargetId);
}
