using DeployAI.Core.AppSpec;
using DeployAI.Core.Deployments.Generation;
using DeployAI.Data.Entities;

namespace DeployAI.Api.Services.AppModel;

/// <summary>
/// The workers whose build stages belong in a server's generated Dockerfile (plan item 3.33): each
/// runs this server's code as its own application, built from its own stage of the server's image.
/// </summary>
/// <remarks>
/// The same workers <see cref="AppReconcileService"/> creates an application for, so a stage exists
/// for every worker that will be deployed and for no other: a worker (crons excluded -- Coolify runs
/// them inside the owning app's container, plan 3.14/3.18, so they need no image of their own), on
/// the server's unit (its <c>TemplateFor</c> copies a worker from the server whose service has the
/// same unit path), with a command (the reconcile skips a worker with none rather than run the
/// server's own start command a second time), and wanted: made from a target, or confirmed (the
/// planner notes an unconfirmed declared service and creates nothing for it).
/// </remarks>
public static class WorkerStages
{
    /// <summary>The worker stages for <paramref name="serverService"/>'s unit, ordered by name;
    /// empty when there is no server service or it has no unit.</summary>
    public static IReadOnlyList<DockerfileProcessStages.ProcessStage> For(Service? serverService, IReadOnlyList<Service> services)
    {
        ArgumentNullException.ThrowIfNull(services);
        if (serverService?.UnitPath is not { } unitPath)
        {
            return [];
        }

        return services
            .Where(s => s.Id != serverService.Id
                        && ServiceKindValues.TryParse(s.Kind, out var kind) && kind == ServiceKind.Worker
                        && !string.IsNullOrWhiteSpace(s.StartCommand)
                        && string.Equals(s.UnitPath, unitPath, StringComparison.Ordinal)
                        && (s.Origin == Service.Origins.Target || s.ConfirmedAt is not null))
            .OrderBy(s => s.Name, StringComparer.Ordinal)
            .Select(s => new DockerfileProcessStages.ProcessStage(s.Name, s.StartCommand!))
            .ToList();
    }
}
