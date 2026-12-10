using DeployAI.Api.Services;
using DeployAI.Api.Services.AppModel;
using DeployAI.Core.AppSpec;
using DeployAI.Core.Deployments;
using DeployAI.Core.Exceptions;
using DeployAI.Data;
using DeployAI.Data.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace DeployAI.Api.Controllers;

/// <summary>
/// A project's services on the app model (doc 14 §3.7, plan item 3.12): what each one is, whether the
/// user has confirmed it, and the one kind change a user may make — a public server made private.
/// </summary>
/// <remarks>
/// Separate from <see cref="ProjectServicesController"/>, whose "services" are provider resources
/// (deploy targets and databases). A declared worker or cron job is recorded by the app-model sync
/// but runs only once confirmed here: a Procfile line is not consent to start a process on someone's
/// server. Nothing here deletes anything.
/// </remarks>
[ApiController]
[Authorize]
[Route("api/projects/{projectId:guid}/app-services")]
public sealed class ProjectAppServicesController(DeployAIDbContext db, ICurrentUserService currentUser) : ControllerBase
{
    /// <summary>Lists the project's services.</summary>
    [HttpGet]
    public async Task<IActionResult> List(Guid projectId, CancellationToken ct)
    {
        await RequireOwnedProjectAsync(projectId, ct);
        var services = await db.Services.AsNoTracking()
            .Where(s => s.ProjectId == projectId)
            .OrderBy(s => s.Name)
            .ToListAsync(ct);
        var targets = await TargetsOfAsync(projectId, ct);
        return Ok(new { services = services.Select(s => Map(s, targets)).ToList() });
    }

    /// <summary>Confirms a service, so DeployAt runs it.</summary>
    [HttpPost("{serviceId:guid}/confirm")]
    public async Task<IActionResult> Confirm(Guid projectId, Guid serviceId, CancellationToken ct)
    {
        var service = await GetOwnedServiceAsync(projectId, serviceId, ct);
        if (service.ConfirmedAt is null)
        {
            var now = DateTimeOffset.UtcNow;
            service.ConfirmedAt = now;
            service.UpdatedAt = now;
            await db.SaveChangesAsync(ct);
        }

        return Ok(Map(service, await TargetsOfAsync(projectId, ct)));
    }

    /// <summary>Withdraws a declared service's confirmation. The service and everything it has are kept.</summary>
    [HttpPost("{serviceId:guid}/unconfirm")]
    public async Task<IActionResult> Unconfirm(Guid projectId, Guid serviceId, CancellationToken ct)
    {
        var service = await GetOwnedServiceAsync(projectId, serviceId, ct);
        if (service.Origin == Service.Origins.Target)
        {
            // The app-model sync confirms every target-made service on every deploy, so clearing it
            // here would be undone silently by the next deploy: refused rather than pretended.
            throw new DeployAIException("service_not_declared",
                $"'{service.Name}' is the app you deploy, so it always runs. Only a worker or cron job declared in your repository can be unconfirmed.");
        }

        if (service.ConfirmedAt is not null)
        {
            service.ConfirmedAt = null;
            service.UpdatedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(ct);
        }

        return Ok(new
        {
            service = Map(service, await TargetsOfAsync(projectId, ct)),
            message = $"DeployAt will not run '{service.Name}' until you confirm it again. Nothing was deleted: " +
                      "the service and its settings are kept."
        });
    }

    /// <summary>
    /// Sets a server's kind: <c>web</c> (public) or <c>private</c> (reachable only inside its
    /// environment). Choosing the kind detection gives it clears the user's choice.
    /// </summary>
    [HttpPut("{serviceId:guid}/kind")]
    public async Task<IActionResult> SetKind(Guid projectId, Guid serviceId, [FromBody] SetAppServiceKindRequest request, CancellationToken ct)
    {
        var service = await GetOwnedServiceAsync(projectId, serviceId, ct);
        var targets = await TargetsOfAsync(projectId, ct);

        if (service.Origin != Service.Origins.Target)
        {
            var what = service.Kind == ServiceKindValues.Cron ? "A cron job" : "A worker";
            throw new DeployAIException("service_kind_not_settable",
                $"{what}'s kind comes from its declaration in your repository (such as your Procfile), so change it there.");
        }

        var target = targets.FirstOrDefault(t => t.ServiceId == service.Id);
        var config = target is null ? null : DeployTargetConfig.Parse(target.ConfigJson);
        if (config is null ||
            config.IsComposeTarget ||
            !string.Equals(config.Role, DeploymentPartRoles.Server, StringComparison.OrdinalIgnoreCase))
        {
            throw new DeployAIException("service_kind_not_settable",
                config is not null && string.Equals(config.Role, DeploymentPartRoles.Website, StringComparison.OrdinalIgnoreCase)
                    ? "A website's kind follows how it is built; only a server can be made private."
                    : "Only a server can be made private.");
        }

        if (!ServiceKindValues.TryParse(request.Kind, out var requested) ||
            requested is not (ServiceKind.Web or ServiceKind.Private))
        {
            throw new DeployAIException("invalid_service_kind",
                "A server can be public or private: send kind 'web' or 'private'.");
        }

        var detected = ServiceKindValues.ToValue(AppModelService.KindOf(config));
        var chosen = ServiceKindValues.ToValue(requested);
        var userKind = chosen == detected ? null : chosen;
        if (service.Kind != chosen || service.UserKind != userKind)
        {
            service.Kind = chosen;
            service.UserKind = userKind;
            service.UpdatedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(ct);
        }

        return Ok(Map(service, targets));
    }

    private static AppServiceResponse Map(Service service, IReadOnlyList<DeployTarget> targets) => new(
        service.Id,
        service.Name,
        service.Kind,
        service.UserKind is null ? KindSetByValues.Detected : KindSetByValues.User,
        service.Origin,
        service.ProcessName,
        service.StartCommand,
        service.CronSchedule,
        service.UnitPath,
        service.ConfirmedAt is not null,
        targets.Where(t => t.ServiceId == service.Id).OrderBy(t => t.CreatedAt).Select(t => (Guid?)t.Id).FirstOrDefault());

    private Task<List<DeployTarget>> TargetsOfAsync(Guid projectId, CancellationToken ct) =>
        db.DeployTargets.AsNoTracking()
            .Where(t => t.ProjectId == projectId && t.ServiceId != null)
            .ToListAsync(ct);

    private async Task<Service> GetOwnedServiceAsync(Guid projectId, Guid serviceId, CancellationToken ct)
    {
        await RequireOwnedProjectAsync(projectId, ct);
        return await db.Services.FirstOrDefaultAsync(s => s.Id == serviceId && s.ProjectId == projectId, ct)
               ?? throw new DeployAIException("not_found", "We couldn't find that service.");
    }

    private async Task RequireOwnedProjectAsync(Guid projectId, CancellationToken ct)
    {
        var userId = currentUser.UserId ?? throw new DeployAIException("unauthorized", "Sign in to continue.");
        if (!await db.Projects.AnyAsync(p => p.Id == projectId && p.UserId == userId, ct))
            throw new DeployAIException("not_found", "We couldn't find that app.");
    }
}

/// <summary>The body of <c>PUT app-services/{id}/kind</c>: a <c>ServiceKindValues</c> string.</summary>
public sealed record SetAppServiceKindRequest(string? Kind);

/// <summary>One service as the app-services API returns it.</summary>
public sealed record AppServiceResponse(
    Guid Id,
    string Name,
    string Kind,
    string KindSetBy,
    string Origin,
    string? ProcessName,
    string? StartCommand,
    string? CronSchedule,
    string? UnitPath,
    bool Confirmed,
    Guid? InstanceTargetId);

/// <summary>Who decided a service's kind, as sent on the wire.</summary>
public static class KindSetByValues
{
    public const string Detected = "detected";
    public const string User = "user";
}
