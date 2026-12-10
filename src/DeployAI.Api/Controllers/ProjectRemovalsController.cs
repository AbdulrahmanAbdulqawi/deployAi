using DeployAI.Api.Services;
using DeployAI.Api.Services.AppModel;
using DeployAI.Core.Exceptions;
using DeployAI.Data;
using DeployAI.Data.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace DeployAI.Api.Controllers;

/// <summary>
/// The removals DeployAt has proposed for a project and the user's answer to each (doc 14 DD-7, plan
/// item 3.21): deletions happen only with consent shown in the plan, and this is where it is given.
/// </summary>
/// <remarks>
/// Approving records consent and nothing else: no endpoint here deletes anything. A removal is applied
/// later, by a deploy, and only while the latest plan still shows it.
/// </remarks>
[ApiController]
[Authorize]
[Route("api/projects/{projectId:guid}/removals")]
public sealed class ProjectRemovalsController(
    DeployAIDbContext db,
    ICurrentUserService currentUser,
    IRemovalConsentService consent) : ControllerBase
{
    /// <summary>Lists the open proposals and those decided in the last 30 days, newest first.</summary>
    [HttpGet]
    public async Task<IActionResult> List(Guid projectId, CancellationToken ct)
    {
        await RequireOwnedProjectAsync(projectId, ct);
        var rows = await consent.ListAsync(projectId, ct);
        return Ok(new { removals = rows.Select(Map).ToList() });
    }

    /// <summary>Approves a proposed (or earlier dismissed) removal.</summary>
    [HttpPost("{id:guid}/approve")]
    public async Task<IActionResult> Approve(Guid projectId, Guid id, CancellationToken ct)
    {
        var userId = await RequireOwnedProjectAsync(projectId, ct);
        return Respond(await consent.ApproveAsync(projectId, id, userId, ct));
    }

    /// <summary>Dismisses a proposed removal; the same removal is not asked about again.</summary>
    [HttpPost("{id:guid}/dismiss")]
    public async Task<IActionResult> Dismiss(Guid projectId, Guid id, CancellationToken ct)
    {
        var userId = await RequireOwnedProjectAsync(projectId, ct);
        return Respond(await consent.DismissAsync(projectId, id, userId, ct));
    }

    private IActionResult Respond(RemovalDecisionResult result) => result.Outcome switch
    {
        RemovalDecisionOutcome.Decided => Ok(Map(result.Proposal!)),
        RemovalDecisionOutcome.Conflict => Conflict(new { error = "removal_not_decidable", message = result.Message }),
        _ => throw new DeployAIException("not_found", "We couldn't find that proposed removal.")
    };

    // Kind and status go out as their RemovalKindValues / RemovalStatusValues strings, exactly as
    // stored: the global JsonStringEnumConverter would write the enum member names ("EnvKey"), which
    // are not the wire values ("env-key") the constants exist to fix.
    private static object Map(RemovalProposal p) => new
    {
        id = p.Id,
        kind = p.Kind,
        status = p.Status,
        deployTargetId = p.DeployTargetId,
        serviceId = p.ServiceId,
        subject = p.Subject,
        reason = p.Reason,
        proposedAt = p.ProposedAt,
        lastProposedAt = p.LastProposedAt,
        decidedAt = p.DecidedAt,
        appliedAt = p.AppliedAt,
        outcome = p.Outcome
    };

    private async Task<Guid> RequireOwnedProjectAsync(Guid projectId, CancellationToken ct)
    {
        var userId = currentUser.UserId ?? throw new DeployAIException("unauthorized", "Sign in to continue.");
        if (!await db.Projects.AnyAsync(p => p.Id == projectId && p.UserId == userId, ct))
            throw new DeployAIException("not_found", "We couldn't find that app.");
        return userId;
    }
}
