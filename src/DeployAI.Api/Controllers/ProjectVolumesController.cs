using DeployAI.Api.Services;
using DeployAI.Core.AppSpec;
using DeployAI.Core.Exceptions;
using DeployAI.Data;
using DeployAI.Data.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace DeployAI.Api.Controllers;

/// <summary>
/// The persistent volumes a project's services have (plan item 3.42): listing them, adding one to a
/// server, and removing one. This API only records what the user wants; every deploy ensures the
/// not-removed rows on the provider, a declared one included without a confirmation (D-A, plan item 4.12).
/// </summary>
/// <remarks>
/// Removing a volume never deletes data here. A row the provider never created is just a record and goes
/// at once; a created one is marked removed, and its data is deleted only after the user approves the
/// removal DeployAt proposes in Removals (doc 14 DD-7).
/// </remarks>
[ApiController]
[Authorize]
[Route("api/projects/{projectId:guid}/volumes")]
public sealed class ProjectVolumesController(
    DeployAIDbContext db,
    ICurrentUserService currentUser,
    TimeProvider clock) : ControllerBase
{
    internal const string NeedsServerMessage =
        "Only a server or worker can have a volume; a website is rebuilt from your repository on every deploy.";

    internal const string RemovalPendingMessage =
        "The volume is marked for removal. Its files are kept until you agree to delete them in Removals, " +
        "which the next deploy will ask.";

    private const int MaxNameLength = 100;
    private const int MaxMountPathLength = 500;

    // Mounting over these would hide what the kernel and the container runtime put there.
    private static readonly string[] ReservedRoots = ["/proc", "/sys", "/dev"];

    /// <summary>Lists every volume row of the project, with the warning a volume always carries.</summary>
    [HttpGet]
    public async Task<IActionResult> List(Guid projectId, CancellationToken ct)
    {
        var project = await RequireOwnedProjectAsync(projectId, ct);
        var rows = await db.Volumes.AsNoTracking().Include(v => v.Service)
            .Where(v => v.ProjectId == project.Id)
            .ToListAsync(ct);
        return Ok(new
        {
            volumes = rows.OrderBy(v => v.CreatedAt).ThenBy(v => v.Id).Select(Map).ToList(),
            warning = VolumeWarnings.ZeroDowntime
        });
    }

    /// <summary>Adds a volume to a server or worker, already confirmed: the user asking for it is the consent.</summary>
    [HttpPost]
    public async Task<IActionResult> Add(Guid projectId, [FromBody] AddVolumeRequest request, CancellationToken ct)
    {
        var project = await RequireOwnedProjectAsync(projectId, ct);
        if (request is null)
            throw new DeployAIException("invalid_volume", "Say which service the volume is for, its name and where to mount it.");

        var service = await db.Services.AsNoTracking()
            .FirstOrDefaultAsync(s => s.Id == request.ServiceId && s.ProjectId == project.Id, ct)
            ?? throw new DeployAIException("not_found", "We couldn't find that service in this app.");

        if (!CanHaveVolume(service))
            throw new DeployAIException("volume_needs_server", NeedsServerMessage);

        var name = request.Name?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > MaxNameLength)
            throw new DeployAIException("invalid_volume", "A volume needs a name of at most 100 characters.");

        var mountPath = NormalizeMountPath(request.MountPath)
            ?? throw new DeployAIException(
                "invalid_mount_path",
                "Mount the volume at an absolute path inside the app, such as /app/data — not /, not a path " +
                "with .. or a colon, and not under /proc, /sys or /dev.");

        // The unique index says the same, but the in-memory provider and a race-free answer both want the
        // check here; a row being removed still holds its path until its data is gone.
        var existing = await db.Volumes.AsNoTracking()
            .FirstOrDefaultAsync(v => v.ProjectId == project.Id && v.ServiceId == service.Id && v.MountPath == mountPath, ct);
        if (existing is not null)
        {
            var message = existing.RemovedAt is null
                ? $"{service.Name} already has a volume at {mountPath}."
                : $"{service.Name}'s volume at {mountPath} is waiting to be removed; decide on it in Removals first.";
            return Conflict(new { error = new { code = "volume_exists", message } });
        }

        var now = clock.GetUtcNow();
        var row = new Volume
        {
            Id = Guid.NewGuid(),
            ProjectId = project.Id,
            ServiceId = service.Id,
            Name = name,
            MountPath = mountPath,
            Origin = VolumeOriginValues.User,
            ConfirmedAt = now,
            CreatedAt = now,
            UpdatedAt = now
        };
        db.Volumes.Add(row);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            // Two POSTs for one path both pass the check above; the loser meets the unique index. Answer it
            // as the 409 the check would have given, but only when the winner's row is really there, so a
            // different database failure still surfaces as one.
            db.Entry(row).State = EntityState.Detached;
            var raced = await db.Volumes.AsNoTracking()
                .AnyAsync(v => v.ProjectId == project.Id && v.ServiceId == service.Id && v.MountPath == mountPath, ct);
            if (!raced) throw;
            return Conflict(new
            {
                error = new { code = "volume_exists", message = $"{service.Name} already has a volume at {mountPath}." }
            });
        }
        row.Service = service;
        return Created($"/api/projects/{project.Id}/volumes/{row.Id}", Map(row));
    }

    /// <summary>
    /// Kept for clients built before owner decision D-A (plan item 4.12): a declared volume is now created on
    /// the next deploy without a confirmation, so this only answers with the volume. It still stamps a row
    /// that is not yet confirmed, which the next sync would do anyway, and refuses a removed one.
    /// </summary>
    [HttpPost("{volumeId:guid}/confirm")]
    public async Task<IActionResult> Confirm(Guid projectId, Guid volumeId, CancellationToken ct)
    {
        var project = await RequireOwnedProjectAsync(projectId, ct);
        var row = await RequireVolumeAsync(project.Id, volumeId, ct);
        if (row.RemovedAt is not null)
        {
            return Conflict(new
            {
                error = new { code = "volume_removed", message = "This volume is being removed; add it again instead." }
            });
        }

        if (row.ConfirmedAt is null)
        {
            row.ConfirmedAt = row.UpdatedAt = clock.GetUtcNow();
            await db.SaveChangesAsync(ct);
        }

        return Ok(Map(row));
    }

    /// <summary>
    /// Removes a volume without deleting any data: an uncreated row goes at once, a created one is marked
    /// removed and waits for consent in Removals.
    /// </summary>
    [HttpDelete("{volumeId:guid}")]
    public async Task<IActionResult> Remove(Guid projectId, Guid volumeId, CancellationToken ct)
    {
        var project = await RequireOwnedProjectAsync(projectId, ct);
        var row = await RequireVolumeAsync(project.Id, volumeId, ct);

        // Nothing exists on the provider without a stored storage id, so there is no data to protect.
        // A declared row goes the same way and is recorded again, confirmed, by the next sync while the
        // repository still declares it (D-A, plan 4.12): the declaration is the go-ahead, and the sync's
        // note names the file to edit. A tombstone would need VolumeSync to stop deleting uncreated removed rows.
        if (row.ProviderStorageId is null)
        {
            db.Volumes.Remove(row);
            await db.SaveChangesAsync(ct);
            return Ok(new { deleted = true, volume = (object?)null, message = "The volume was removed; nothing had been created yet." });
        }

        if (row.RemovedAt is null)
        {
            row.RemovedAt = row.UpdatedAt = clock.GetUtcNow();
            await db.SaveChangesAsync(ct);
        }

        return Ok(new { deleted = false, volume = Map(row), message = RemovalPendingMessage });
    }

    /// <summary>
    /// Whether a service may have a volume: only a long-running server or worker. A website is rebuilt from
    /// the repository on every deploy, and a cron run is a fresh container each time. The user's kind wins
    /// over detection's, as everywhere else.
    /// </summary>
    private static bool CanHaveVolume(Service service)
    {
        var kind = service.UserKind ?? service.Kind;
        return ServiceKindValues.TryParse(kind, out var parsed)
            && parsed is ServiceKind.Web or ServiceKind.Private or ServiceKind.Worker;
    }

    /// <summary>
    /// The mount path as stored, or null when it is not one DeployAt will mount: it must be absolute, must
    /// not be <c>/</c>, must not climb with <c>..</c>, must not hide <c>/proc</c>, <c>/sys</c> or <c>/dev</c>,
    /// and must carry no colon, so it can never be read as a <c>host:container</c> bind mount.
    /// </summary>
    internal static string? NormalizeMountPath(string? raw)
    {
        var path = raw?.Trim();
        if (string.IsNullOrEmpty(path) || path.Length > MaxMountPathLength || path[0] != '/')
            return null;
        if (path.Contains(':') || path.Contains('\\') || path.Any(char.IsControl))
            return null;

        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || segments.Any(s => s is ".." or "."))
            return null;

        var normalized = "/" + string.Join('/', segments);
        if (ReservedRoots.Any(root => normalized == root || normalized.StartsWith(root + "/", StringComparison.Ordinal)))
            return null;

        return normalized;
    }

    // Origin goes out as its stored VolumeOriginValues string. No host path exists to return.
    private static object Map(Volume v) => new
    {
        id = v.Id,
        serviceId = v.ServiceId,
        serviceName = v.Service?.Name,
        name = v.Name,
        mountPath = v.MountPath,
        origin = v.Origin,
        declaredIn = v.DeclaredIn,
        confirmed = v.ConfirmedAt is not null,
        removed = v.RemovedAt is not null,
        created = v.ProviderStorageId is not null
    };

    private async Task<Volume> RequireVolumeAsync(Guid projectId, Guid volumeId, CancellationToken ct) =>
        await db.Volumes.Include(v => v.Service).FirstOrDefaultAsync(v => v.Id == volumeId && v.ProjectId == projectId, ct)
        ?? throw new DeployAIException("not_found", "We couldn't find that volume.");

    private async Task<Project> RequireOwnedProjectAsync(Guid projectId, CancellationToken ct)
    {
        var userId = currentUser.UserId ?? throw new DeployAIException("unauthorized", "Sign in to continue.");
        return await db.Projects.FirstOrDefaultAsync(p => p.Id == projectId && p.UserId == userId, ct)
            ?? throw new DeployAIException("not_found", "We couldn't find that app.");
    }

    /// <summary>
    /// A volume to add: the service it mounts into, its name and the path inside the container. There is
    /// deliberately no host path: DeployAt only ever makes provider-managed volumes.
    /// </summary>
    public sealed record AddVolumeRequest(Guid ServiceId, string? Name, string? MountPath);
}
