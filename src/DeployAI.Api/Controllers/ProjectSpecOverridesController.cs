using DeployAI.Api.Services;
using DeployAI.Api.Services.Detection;
using DeployAI.Core.Exceptions;
using DeployAI.Data;
using DeployAI.Data.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace DeployAI.Api.Controllers;

/// <summary>
/// The choices a user pinned against re-detection, one field of one unit at a time (doc 14 DD-5,
/// plan item 1.24).
/// </summary>
/// <remarks>
/// There is deliberately no "save the whole spec" endpoint. "Change how this deploys" used to replace a
/// target's stored config wholesale, and one edit dropped the compose, domain and port fields alongside
/// the one the user changed. A PUT here writes one row and a DELETE removes one row.
/// </remarks>
[ApiController]
[Authorize]
[Route("api/projects/{projectId:guid}/spec-overrides")]
public sealed class ProjectSpecOverridesController : ControllerBase
{
    private readonly DeployAIDbContext _db;
    private readonly ICurrentUserService _currentUser;
    private readonly ISpecOverrideService _overrides;

    public ProjectSpecOverridesController(DeployAIDbContext db, ICurrentUserService currentUser, ISpecOverrideService overrides)
    {
        _db = db;
        _currentUser = currentUser;
        _overrides = overrides;
    }

    /// <summary>
    /// Every stored choice, each read against the detection at <paramref name="gitRef"/> (the project's
    /// default branch when omitted): whether it still applies, and whether the repository changed since
    /// it was chosen.
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> List(Guid projectId, [FromQuery(Name = "ref")] string? gitRef, CancellationToken ct)
    {
        var project = await FindProjectAsync(projectId, ct);
        if (project is null)
            return ProjectNotFound();

        return Ok(new { overrides = await _overrides.ListAsync(project, gitRef, ct) });
    }

    /// <summary>Sets one field of one unit, fingerprinting the evidence detection has for it now.</summary>
    [HttpPut]
    public async Task<IActionResult> Set(Guid projectId, [FromBody] SetSpecOverrideRequest request, CancellationToken ct)
    {
        var userId = RequireUserId();
        var project = await FindProjectAsync(projectId, ct);
        if (project is null)
            return ProjectNotFound();

        var item = await _overrides.SetAsync(
            project, request.UnitPath, request.Field, request.Value, userId.ToString(), request.Ref, ct);
        return Ok(item);
    }

    /// <summary>Removes one choice, so the field goes back to what detection finds.</summary>
    [HttpDelete]
    public async Task<IActionResult> Delete(
        Guid projectId, [FromQuery] string? unitPath, [FromQuery] string? field, CancellationToken ct)
    {
        var project = await FindProjectAsync(projectId, ct);
        if (project is null)
            return ProjectNotFound();

        await _overrides.DeleteAsync(project, unitPath, field, ct);
        return NoContent();
    }

    private async Task<Project?> FindProjectAsync(Guid projectId, CancellationToken ct)
    {
        var userId = RequireUserId();
        return await _db.Projects
            .Include(p => p.User)
            .FirstOrDefaultAsync(p => p.Id == projectId && p.UserId == userId, ct);
    }

    private NotFoundObjectResult ProjectNotFound() =>
        NotFound(new { error = new { code = "not_found", message = "We couldn't find that app." } });

    private Guid RequireUserId() =>
        _currentUser.UserId ?? throw new DeployAIException("unauthorized", "Sign in to continue.");
}

/// <summary>The body of <c>PUT /api/projects/{id}/spec-overrides</c>: one field of one unit.</summary>
/// <param name="UnitPath">The unit's app root; empty or omitted for the repository root.</param>
/// <param name="Field">One of <see cref="Core.Detection.SpecOverrideFields"/>.</param>
/// <param name="Value">The chosen value, as text.</param>
/// <param name="Ref">The ref to fingerprint the evidence at; the project's default branch when omitted.</param>
public sealed record SetSpecOverrideRequest(string? UnitPath, string? Field, string? Value, string? Ref);
