using DeployAI.Api.Services;
using DeployAI.Core.Deployments;
using DeployAI.Data;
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
