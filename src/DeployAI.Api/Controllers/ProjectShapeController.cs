using DeployAI.Api.Services;
using DeployAI.Core.Exceptions;
using DeployAI.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace DeployAI.Api.Controllers;

/// <summary>
/// Whether a project's site and API run as one Coolify compose app or as two apps (plan item 4.17, D-M).
/// Detection picks the shape; this, behind Settings' "Change how this deploys", is the only way to change it.
/// </summary>
[ApiController]
[Authorize]
[Route("api/projects/{projectId:guid}/shape")]
public sealed class ProjectShapeController(
    DeployAIDbContext db,
    ICurrentUserService currentUser,
    IProjectShapeService shapes) : ControllerBase
{
    /// <summary>
    /// Switches the project to <c>coolify-fullstack</c> (two apps) or <c>coolify-compose</c> (one app).
    /// Going to two apps creates the API's Coolify application; no application is deleted, only proposed
    /// for removal in Removals.
    /// </summary>
    [HttpPost]
    public async Task<IActionResult> Change(Guid projectId, [FromBody] ChangeProjectShapeRequest request, CancellationToken ct)
    {
        var userId = currentUser.UserId ?? throw new DeployAIException("unauthorized", "Sign in to continue.");
        if (!await db.Projects.AnyAsync(p => p.Id == projectId && p.UserId == userId, ct))
        {
            throw new DeployAIException("not_found", "We couldn't find that app.");
        }

        var result = await shapes.ChangeAsync(projectId, userId, request.PlanKind ?? string.Empty, ct);
        return Ok(new
        {
            planKind = result.PlanKind,
            changed = result.Outcome == ShapeChangeOutcome.Changed,
            changes = result.Changes,
            stillNeedsYou = result.StillNeedsYou
        });
    }
}

/// <summary>The shape asked for, as a <c>DeploymentPlanKindValues</c> string.</summary>
public sealed record ChangeProjectShapeRequest(string? PlanKind);
