using DeployAI.Core.AppSpec;
using DeployAI.Core.Deployments;
using DeployAI.Core.Exceptions;
using DeployAI.Core.Providers;
using DeployAI.Data;
using DeployAI.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace DeployAI.Api.Services.AppModel;

/// <summary>What a cron sync did, as deploy-log lines: one per change, unchanged jobs in one line.</summary>
public sealed record CronSyncResult(IReadOnlyList<string> LogLines);

/// <summary>
/// Puts a project's cron services on the app that runs their code as scheduled tasks (doc 14 §2.2,
/// plan item 3.15): a cron job never gets an instance of its own.
/// </summary>
public interface ICronTaskSync
{
    /// <summary>
    /// Reconciles <paramref name="owner"/>'s DeployAt-made tasks against the project's confirmed cron
    /// services in the owner's unit. Idempotent, meant for every deploy; never throws for a provider failure.
    /// <paramref name="owner"/> must be the target <see cref="CronTaskSync.FindOwnerAsync"/> picks for the unit
    /// (its first deployable server): a caller that passes each server of a unit would schedule one cron on all of them.
    /// </summary>
    Task<CronSyncResult> SyncAsync(Project project, DeployTarget owner, ProviderCredentials credentials, CancellationToken ct);
}

/// <inheritdoc />
/// <remarks>
/// An unconfirmed cron job is not desired, so a task DeployAt made for it before its confirmation was
/// withdrawn is removed — withdrawing consent has to stop the runs, not just the next creation. Tasks
/// someone else made are never touched: the provider only reconciles names under
/// <see cref="ScheduledTaskNames.Prefix"/>.
/// </remarks>
public sealed class CronTaskSync(DeployAIDbContext db, IProviderFactory providers, ILogger<CronTaskSync> logger) : ICronTaskSync
{
    /// <summary>How long one run may take before the provider stops it.</summary>
    public const int TimeoutSeconds = 300;

    /// <summary>The scheduled task's name for the cron service <paramref name="serviceName"/>.</summary>
    public static string TaskName(string serviceName) => ScheduledTaskNames.Prefix + serviceName;

    /// <summary>Null and <c>""</c> both mean the repository root.</summary>
    public static bool SameUnit(string? a, string? b) =>
        string.Equals(a ?? string.Empty, b ?? string.Empty, StringComparison.Ordinal);

    /// <summary>
    /// The deploy target whose app runs <paramref name="cron"/>'s code: a deployable server of the same
    /// project whose service sits in the same unit, oldest first. Null when there is none.
    /// </summary>
    public static async Task<DeployTarget?> FindOwnerAsync(DeployAIDbContext db, Service cron, CancellationToken ct)
    {
        var candidates = await db.DeployTargets
            .Include(t => t.Credential)
            .Include(t => t.Service)
            .Where(t => t.ProjectId == cron.ProjectId && t.ServiceId != null)
            .ToListAsync(ct);

        return OwnerOf(candidates, t => t.Service, cron.UnitPath);
    }

    /// <summary>
    /// <see cref="FindOwnerAsync"/> over targets already loaded: the oldest deployable server whose
    /// service (<paramref name="serviceOf"/>) sits in <paramref name="unitPath"/>. Ordered in memory, so
    /// the deploy path and the controller pick the same owner from the same rows.
    /// </summary>
    public static DeployTarget? OwnerOf(IEnumerable<DeployTarget> targets, Func<DeployTarget, Service?> serviceOf, string? unitPath) =>
        targets
            .OrderBy(t => t.CreatedAt)
            .FirstOrDefault(t =>
            {
                var service = serviceOf(t);
                if (service is null || !SameUnit(service.UnitPath, unitPath))
                    return false;
                var config = DeployTargetConfig.Parse(t.ConfigJson);
                return config.IsDeployableTarget && DeploymentPartRoles.Is(config.Role, DeploymentPartRoles.Server);
            });

    public async Task<CronSyncResult> SyncAsync(Project project, DeployTarget owner, ProviderCredentials credentials, CancellationToken ct)
    {
        var lines = new List<string>();
        List<Service> crons;
        string? ownerUnit;
        try
        {
            var services = await db.Services.AsNoTracking().Where(s => s.ProjectId == project.Id).ToListAsync(ct);
            var ownerService = services.FirstOrDefault(s => s.Id == owner.ServiceId);
            crons = services.Where(s => string.Equals(s.Kind, ServiceKindValues.Cron, StringComparison.Ordinal))
                .OrderBy(s => s.Name, StringComparer.Ordinal)
                .ToList();
            if (ownerService is null && crons.Count > 0)
            {
                // Without the owner's unit the desired set is unknowable, and syncing an empty one would
                // remove every task DeployAt made: say so instead. With no cron service at all the desired
                // set is empty whatever the unit is, so the sync below still removes what is left over.
                return new CronSyncResult([CouldNotLine("DeployAt does not know which part of your repository this app runs")]);
            }

            ownerUnit = ownerService?.UnitPath;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not read the cron services of project {ProjectId}", project.Id);
            return new CronSyncResult([CouldNotLine(Describe(ex))]);
        }

        var inUnit = crons.Where(s => SameUnit(s.UnitPath, ownerUnit)).ToList();
        var desired = new List<ScheduledTaskSpec>();
        foreach (var cron in inUnit.Where(s => s.ConfirmedAt is not null))
        {
            if (string.IsNullOrWhiteSpace(cron.StartCommand))
            {
                lines.Add($"Cron job '{cron.Name}' was not scheduled: it has no command to run.");
                continue;
            }

            if (string.IsNullOrWhiteSpace(cron.CronSchedule))
            {
                lines.Add($"Cron job '{cron.Name}' was not scheduled: it has no schedule.");
                continue;
            }

            if (!EnvReference.IsValidName(cron.Name))
            {
                lines.Add($"Cron job '{cron.Name}' was not scheduled: its name cannot be used as a task name.");
                continue;
            }

            desired.Add(new ScheduledTaskSpec(
                TaskName(cron.Name),
                CronCommandWrapper.Wrap(cron.Name, cron.StartCommand, TimeoutSeconds),
                cron.CronSchedule.Trim(),
                TimeoutSeconds));
        }

        IProviderScheduledTasks? scheduler;
        try
        {
            scheduler = providers.GetProvider(owner.ProviderName) as IProviderScheduledTasks;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "No provider {Provider} for cron sync of target {TargetId}", owner.ProviderName, owner.Id);
            scheduler = null;
        }

        if (scheduler is null)
        {
            // Nothing to remove there either: DeployAt never made a task on a provider that has none.
            lines.AddRange(desired.Select(d =>
                $"Cron job '{NameOf(d.Name)}' was not scheduled: cron jobs run only on Coolify so far."));
            return new CronSyncResult(lines);
        }

        if (string.IsNullOrWhiteSpace(owner.ProviderProjectId))
        {
            if (desired.Count > 0)
                lines.Add(CouldNotLine("the app that runs them has not been created yet"));
            return new CronSyncResult(lines);
        }

        ScheduledTaskSyncResult result;
        try
        {
            result = await scheduler.SyncAsync(credentials, owner.ProviderProjectId, desired, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // The exception text stays in the server log: a provider's response can carry a token.
            logger.LogWarning(ex, "Could not sync scheduled tasks on target {TargetId}", owner.Id);
            lines.Add(CouldNotLine(Describe(ex)));
            return new CronSyncResult(lines);
        }

        var byTask = desired.ToDictionary(d => d.Name, StringComparer.Ordinal);
        var unconfirmed = inUnit.Where(s => s.ConfirmedAt is null).Select(s => TaskName(s.Name)).ToHashSet(StringComparer.Ordinal);
        var skipped = inUnit.Where(s => s.ConfirmedAt is not null && !byTask.ContainsKey(TaskName(s.Name)))
            .Select(s => TaskName(s.Name)).ToHashSet(StringComparer.Ordinal);
        var unchanged = new List<string>();
        foreach (var (name, change, reason) in result.Tasks)
        {
            var cron = NameOf(name);
            var schedule = byTask.TryGetValue(name, out var spec) ? $" ({spec.Frequency})" : string.Empty;
            switch (change)
            {
                case ScheduledTaskChange.Created:
                    lines.Add($"Scheduled cron job '{cron}'{schedule}");
                    break;
                case ScheduledTaskChange.Updated:
                    lines.Add($"Updated cron job '{cron}'{schedule}");
                    break;
                case ScheduledTaskChange.Unchanged:
                    unchanged.Add($"'{cron}'");
                    break;
                case ScheduledTaskChange.Removed:
                    lines.Add(unconfirmed.Contains(name)
                        ? $"Removed cron job '{cron}': it is unconfirmed, so DeployAt no longer runs it."
                        : skipped.Contains(name)
                            ? $"Removed cron job '{cron}' until it can be scheduled again."
                            : $"Removed cron job '{cron}': it is no longer declared for this app.");
                    break;
                case ScheduledTaskChange.Failed:
                    lines.Add($"Could not schedule cron job '{cron}': {(string.IsNullOrWhiteSpace(reason) ? "the provider did not say why" : reason)}.");
                    break;
            }
        }

        if (unchanged.Count > 0)
        {
            lines.Add(unchanged.Count == 1
                ? $"Cron job {unchanged[0]} unchanged."
                : $"Cron jobs {string.Join(", ", unchanged)} unchanged.");
        }

        return new CronSyncResult(lines);
    }

    private static string NameOf(string taskName) =>
        ScheduledTaskNames.IsOwned(taskName) ? taskName[ScheduledTaskNames.Prefix.Length..] : taskName;

    private static string CouldNotLine(string reason) => $"Could not schedule cron jobs: {reason}.";

    /// <summary>A failure in words for a user; never the exception's own text, which can carry a provider response.</summary>
    internal static string Describe(Exception ex) => ex switch
    {
        DeployAIException d => d.Message.TrimEnd('.'),
        HttpRequestException => "the provider could not be reached",
        TaskCanceledException or TimeoutException => "a request to the provider timed out",
        _ => $"an unexpected {ex.GetType().Name}"
    };
}
