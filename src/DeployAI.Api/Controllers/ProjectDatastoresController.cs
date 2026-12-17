using DeployAI.Api.Services;
using DeployAI.Api.Services.AppModel;
using DeployAI.Core.AppSpec;
using DeployAI.Core.Exceptions;
using DeployAI.Data;
using DeployAI.Data.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace DeployAI.Api.Controllers;

/// <summary>
/// The databases a project has, declares or was asked to run (plan item 3.37): listing them, adding one
/// no file declares, and asking for one to run. Coolify only — Railway's databases keep their own
/// endpoints.
/// </summary>
/// <remarks>
/// Asking for a datastore ensures it at once rather than waiting for the next deploy, so the user sees
/// whether it was created where they asked. Every deploy ensures it again (3.36): this is the first
/// run of that operation, never the only one.
/// </remarks>
[ApiController]
[Authorize]
[Route("api/projects/{projectId:guid}/datastores")]
public sealed class ProjectDatastoresController(
    DeployAIDbContext db,
    ICurrentUserService currentUser,
    IDatastoreProvisioningService datastores) : ControllerBase
{
    /// <summary>Why a project cannot have a datastore provisioned; shown beside the list.</summary>
    internal const string NoCoolifyServerReason = "This app has no server on Coolify.";

    /// <summary>Lists every datastore row of the project and whether one can be provisioned.</summary>
    [HttpGet]
    public async Task<IActionResult> List(Guid projectId, CancellationToken ct)
    {
        var project = await RequireOwnedProjectAsync(projectId, ct);
        var canProvision = await CanProvisionAsync(project.Id, ct);
        var rows = (await db.Datastores.AsNoTracking().Where(d => d.ProjectId == project.Id).ToListAsync(ct))
            .OrderBy(d => d.CreatedAt).ThenBy(d => d.Id)
            .Select(Map)
            .ToList();
        return Ok(new
        {
            canProvision,
            reason = canProvision ? null : NoCoolifyServerReason,
            datastores = rows
        });
    }

    /// <summary>Adds a datastore no file declares, already requested; the next deploy (or a request) creates it.</summary>
    [HttpPost]
    public async Task<IActionResult> Add(Guid projectId, [FromBody] AddDatastoreRequest request, CancellationToken ct)
    {
        var project = await RequireOwnedProjectAsync(projectId, ct);
        if (request is null || !DatastoreEngineValues.TryParse(request.Engine, out var engine))
        {
            throw new DeployAIException(
                "invalid_datastore",
                "A database to run beside the app must be PostgreSQL, Redis, MySQL, MariaDB or MongoDB.");
        }

        if (request.Name is { Length: > MaxNameLength })
            throw new DeployAIException("invalid_datastore", "A database's name must be at most 100 characters.");

        if (!await CanProvisionAsync(project.Id, ct))
            return Conflict(new { error = new { code = "datastores_need_coolify", message = NoCoolifyServerReason } });

        var row = await datastores.AddAsync(project, engine, request.Version, request.Name, ct);
        return Created($"/api/projects/{project.Id}/datastores/{row.Id}", Map(row));
    }

    /// <summary>
    /// Asks for a datastore to run and ensures every requested one at once, returning the deploy-log lines
    /// that ensure wrote.
    /// </summary>
    [HttpPost("{datastoreId:guid}/request")]
    public async Task<IActionResult> RequestDatastore(Guid projectId, Guid datastoreId, CancellationToken ct)
    {
        var project = await RequireOwnedProjectAsync(projectId, ct);
        // Refused as Add refuses it: a row marked requested with no Coolify server to run it would show
        // requested:true while nothing could ever act on it.
        if (!await CanProvisionAsync(project.Id, ct))
            return Conflict(new { error = new { code = "datastores_need_coolify", message = NoCoolifyServerReason } });

        await datastores.RequestAsync(project, datastoreId, ct);
        var lines = await datastores.EnsureRequestedAsync(project, ct);
        var row = await db.Datastores.AsNoTracking().SingleAsync(d => d.Id == datastoreId && d.ProjectId == project.Id, ct);
        return Ok(new { datastore = Map(row), lines });
    }

    /// <summary>The longest name accepted, as for create-from-plan.</summary>
    private const int MaxNameLength = 100;

    // Engine and origin go out as their stored DatastoreEngineValues / DatastoreOriginValues strings.
    private static object Map(Datastore d) => new
    {
        id = d.Id,
        name = d.Name,
        engine = d.Engine,
        version = d.Version,
        origin = d.Origin,
        declaredIn = d.DeclaredIn,
        requested = d.RequestedAt is not null,
        provisioned = d.DeployTargetId is not null,
        deployTargetId = d.DeployTargetId
    };

    /// <summary>
    /// Whether the project has a Coolify server to place a datastore beside: the same host rule
    /// <see cref="DatastoreProvisioningService"/> ensures against, so the two never disagree.
    /// </summary>
    private async Task<bool> CanProvisionAsync(Guid projectId, CancellationToken ct)
    {
        var targets = await db.DeployTargets.AsNoTracking().Where(t => t.ProjectId == projectId).ToListAsync(ct);
        return DatastoreProvisioningService.HostServer(targets) is not null;
    }

    private async Task<Project> RequireOwnedProjectAsync(Guid projectId, CancellationToken ct)
    {
        var userId = currentUser.UserId ?? throw new DeployAIException("unauthorized", "Sign in to continue.");
        return await db.Projects.FirstOrDefaultAsync(p => p.Id == projectId && p.UserId == userId, ct)
            ?? throw new DeployAIException("not_found", "We couldn't find that app.");
    }

    /// <summary>A datastore to add: a <c>DatastoreEngineValues</c> engine, and optionally a version and a name.</summary>
    public sealed record AddDatastoreRequest(string Engine, string? Version = null, string? Name = null);
}
