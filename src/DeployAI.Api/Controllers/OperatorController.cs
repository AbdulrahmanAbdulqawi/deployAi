using DeployAI.Api.Services;
using DeployAI.Core.Deployments;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.Options;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace DeployAI.Api.Controllers;

/// <summary>
/// DeployAt's operator looking across every user's apps.
/// </summary>
/// <remarks>
/// Before this, "is anything broken anywhere" could only be answered by signing in as each user, so it
/// was not answered. Everything here is status: who owns an app (id and GitHub login), how its checks
/// stand, and what failed. It never returns another user's logs, settings, email or secrets — the
/// operator learns that something is wrong and whose it is, not what the user keeps. To anyone not in
/// <c>Platform__OperatorUserIds</c> these routes answer 404, as the dedicated-server ones do.
/// </remarks>
[ApiController]
[Authorize]
[Route("api/operator")]
public sealed class OperatorController : ControllerBase
{
    private readonly DeployAIDbContext _db;
    private readonly ICurrentUserService _currentUser;
    private readonly PlatformOptions _options;

    public OperatorController(DeployAIDbContext db, ICurrentUserService currentUser, IOptions<PlatformOptions> options)
    {
        _db = db;
        _currentUser = currentUser;
        _options = options.Value;
    }

    /// <summary>Every user's apps, failing first, with the checks that are not passing.</summary>
    [HttpGet("fleet")]
    public async Task<IActionResult> Fleet(CancellationToken cancellationToken)
    {
        if (!_options.IsOperator(_currentUser.UserId))
        {
            return NotFound();
        }

        var projects = await _db.Projects
            .AsNoTracking()
            .Select(p => new { p.Id, p.Name, p.UserId, OwnerLogin = p.User.GitHubLogin, p.HealthJson })
            .ToListAsync(cancellationToken);

        var states = (await _db.ProjectCheckStates.AsNoTracking().ToListAsync(cancellationToken))
            .ToLookup(s => s.ProjectId);

        var lastSweep = await _db.ProjectVerificationRuns
            .AsNoTracking()
            .OrderByDescending(r => r.CompletedAt)
            .Select(r => (DateTimeOffset?)r.CompletedAt)
            .FirstOrDefaultAsync(cancellationToken);

        var rows = projects
            .Select(p =>
            {
                var health = ProjectHealthState.Parse(p.HealthJson);
                var status = health?.Status ?? ProjectHealthStatus.Unknown;
                var checks = states[p.Id].ToList();
                return new
                {
                    Rank = Rank(status),
                    Row = new
                    {
                        projectId = p.Id,
                        name = p.Name,
                        owner = new { userId = p.UserId, gitHubLogin = p.OwnerLogin },
                        status = status.ToString().ToLowerInvariant(),
                        lastCheckedAt = health?.LastCheckedAt,
                        summary = health?.Summary,
                        passed = checks.Count(c => c.Status == VerificationCheckStatus.Passed),
                        failed = checks.Count(c => c.Status == VerificationCheckStatus.Failed),
                        warning = checks.Count(c => c.Status == VerificationCheckStatus.Warning),
                        inconclusive = checks.Count(c => c.Status == VerificationCheckStatus.Inconclusive),
                        skipped = checks.Count(c => c.Status == VerificationCheckStatus.Skipped),
                        problems = checks
                            .Where(c => c.Status is VerificationCheckStatus.Failed or VerificationCheckStatus.Warning
                                or VerificationCheckStatus.Inconclusive)
                            .OrderBy(c => ProblemRank(c.Status))
                            .ThenBy(c => c.Target)
                            .ThenBy(c => c.CheckId)
                            .Select(c => new
                            {
                                c.CheckId,
                                c.Target,
                                c.Label,
                                status = c.Status.ToString().ToLowerInvariant(),
                                c.Message,
                                since = c.FirstObservedAt,
                            }),
                    },
                };
            })
            .OrderBy(r => r.Rank)
            .ThenBy(r => r.Row.name, StringComparer.OrdinalIgnoreCase)
            .Select(r => r.Row);

        return Ok(new { lastSweepAt = lastSweep, projects = rows });
    }

    /// <summary>
    /// Every user's failed or partial deploys since <paramref name="since"/> (default: the last seven
    /// days), newest first, capped at 200. Each failing service carries its stage and DeployAI's
    /// classification of the failure — never the error excerpt or files it names, which are the user's
    /// build output.
    /// </summary>
    [HttpGet("deployments/failures")]
    public async Task<IActionResult> Failures([FromQuery] DateTimeOffset? since, CancellationToken cancellationToken)
    {
        if (!_options.IsOperator(_currentUser.UserId))
        {
            return NotFound();
        }

        var from = since ?? DateTimeOffset.UtcNow.AddDays(-7);
        var deployments = await _db.Deployments
            .AsNoTracking()
            .Where(d => (d.Status == DeploymentStatuses.Failed || d.Status == DeploymentStatuses.Partial) && d.CreatedAt >= from)
            .OrderByDescending(d => d.CreatedAt)
            .Take(200)
            .Select(d => new
            {
                d.Id,
                d.ProjectId,
                ProjectName = d.Project.Name,
                OwnerId = d.Project.UserId,
                OwnerLogin = d.Project.User.GitHubLogin,
                d.Status,
                d.Branch,
                d.GitCommitSha,
                d.TriggeredBy,
                d.CreatedAt,
                d.CompletedAt,
                Targets = d.Targets
                    .Where(t => t.Status == DeploymentStatuses.Failed)
                    .Select(t => new
                    {
                        t.Id,
                        t.ProviderName,
                        ConfigJson = t.DeployTarget.ConfigJson,
                        t.Stage,
                        t.FailureReason,
                        t.FailureAnalysisJson,
                    })
                    .ToList(),
            })
            .ToListAsync(cancellationToken);

        return Ok(new
        {
            since = from,
            deployments = deployments.Select(d => new
            {
                deploymentId = d.Id,
                projectId = d.ProjectId,
                projectName = d.ProjectName,
                owner = new { userId = d.OwnerId, gitHubLogin = d.OwnerLogin },
                status = d.Status,
                branch = d.Branch,
                commit = d.GitCommitSha,
                triggeredBy = d.TriggeredBy,
                createdAt = d.CreatedAt,
                completedAt = d.CompletedAt,
                targets = d.Targets.Select(t =>
                {
                    var analysis = DeploymentFailureAnalysisJson.Parse(t.FailureAnalysisJson);
                    return new
                    {
                        deploymentTargetId = t.Id,
                        providerName = t.ProviderName,
                        role = DeployTargetConfig.Parse(t.ConfigJson).Role,
                        stage = t.Stage,
                        failureReason = t.FailureReason,
                        category = analysis is null ? null : analysis.Category switch
                        {
                            DeploymentFailureCategory.CodeBuild => "code_build",
                            DeploymentFailureCategory.Infrastructure => "infrastructure",
                            _ => "unknown",
                        },
                        reason = ReleaseFailureReasonValues.ToValue(analysis?.Reason),
                        summary = analysis?.Summary,
                        errorCount = analysis?.ErrorCount,
                    };
                }),
            }),
        });
    }

    // Down before degraded before never-checked before healthy: what needs looking at comes first.
    private static int Rank(ProjectHealthStatus status) => status switch
    {
        ProjectHealthStatus.Down => 0,
        ProjectHealthStatus.Degraded => 1,
        ProjectHealthStatus.Healthy => 3,
        _ => 2,
    };

    private static int ProblemRank(VerificationCheckStatus status) => status switch
    {
        VerificationCheckStatus.Failed => 0,
        VerificationCheckStatus.Warning => 1,
        _ => 2,
    };
}
