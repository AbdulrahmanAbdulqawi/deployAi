using DeployAI.Core.Deployments;
using DeployAI.Core.Exceptions;
using DeployAI.Core.Providers;
using DeployAI.Data;
using DeployAI.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace DeployAI.Api.Services;

/// <summary>Deletes a project and, best-effort, everything provisioned for it on each provider (app services, databases, webhooks) - not just the DeployAI database record.</summary>
public interface IProjectTeardownService
{
    /// <param name="force">Drop DeployAI's record even if provider resources could not be removed.
    /// Off by default: silently forgetting an app whose applications and databases are still
    /// running is how orphans accumulate, un-billed and untracked.</param>
    Task TeardownAsync(Guid projectId, Guid userId, bool force, CancellationToken cancellationToken);
}

public sealed class ProjectTeardownService : IProjectTeardownService
{
    private readonly DeployAIDbContext _db;
    private readonly IRailwayDatabaseProvisioningService _railwayDatabaseProvisioning;
    private readonly IProviderManagementFactory _managementFactory;
    private readonly IProviderServiceOperationsFactory _serviceOperationsFactory;
    private readonly IProviderCredentialTokenService _tokens;
    private readonly ILogger<ProjectTeardownService> _logger;
    private readonly List<string> _failures = [];
    private readonly Platform.IPlatformDomainService? _platformDomains;
    private readonly TimeSpan _emptyProjectWait;

    public ProjectTeardownService(
        DeployAIDbContext db,
        IRailwayDatabaseProvisioningService railwayDatabaseProvisioning,
        IProviderManagementFactory managementFactory,
        IProviderServiceOperationsFactory serviceOperationsFactory,
        IProviderCredentialTokenService tokens,
        ILogger<ProjectTeardownService> logger,
        Platform.IPlatformDomainService? platformDomains = null,
        TimeSpan? emptyProjectWait = null)
    {
        _emptyProjectWait = emptyProjectWait ?? TimeSpan.FromSeconds(3);
        _platformDomains = platformDomains;
        _db = db;
        _railwayDatabaseProvisioning = railwayDatabaseProvisioning;
        _managementFactory = managementFactory;
        _serviceOperationsFactory = serviceOperationsFactory;
        _tokens = tokens;
        _logger = logger;
    }

    public async Task TeardownAsync(Guid projectId, Guid userId, bool force, CancellationToken cancellationToken)
    {
        var project = await _db.Projects
            .Include(p => p.DeployTargets)
            .ThenInclude(t => t.Credential)
            .Include(p => p.Deployments)
            .ThenInclude(d => d.Targets)
            .FirstOrDefaultAsync(p => p.Id == projectId && p.UserId == userId, cancellationToken);

        if (project is null)
        {
            throw new DeployAIException("not_found", "We couldn't find that app.");
        }

        await CancelInFlightDeploymentsAsync(project, cancellationToken);
        await TeardownProviderResourcesAsync(project, cancellationToken);

        // Removing the record while its applications and databases are still up is what leaves
        // orphans on the server with nothing left in DeployAI pointing at them. Keep the app so the
        // delete can be retried, and say exactly what survived.
        if (_failures.Count > 0 && !force)
        {
            throw new DeployAIException(
                "teardown_incomplete",
                "These still exist on your server and were not removed: " +
                string.Join("; ", _failures) +
                ". Nothing was deleted from DeployAt, so you can try again once that is sorted.");
        }

        // Removed apps (D-G) are hidden from the load above, which also keeps the provider teardown to
        // the live ones, as before D-G when a removed target's row was already gone. Their rows are part
        // of the project's record and go with it, deleted here rather than left to a database cascade.
        var removedTargets = await _db.DeployTargets
            .IgnoreQueryFilters()
            .Where(t => t.ProjectId == project.Id && t.RemovedAt != null)
            .ToListAsync(cancellationToken);
        await ReleasePlatformAddressesAsync(
            project.DeployTargets.Select(t => t.Id).Concat(removedTargets.Select(t => t.Id)).Distinct().ToList(), cancellationToken);
        _db.DeployTargets.RemoveRange(removedTargets);
        _db.Projects.Remove(project);
        await _db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>
    /// Deletes each app's <c>&lt;app&gt;.deployat.com</c> record (plan item 6.6). Never blocks the delete: a
    /// record is not a running resource, and one that could not be deleted keeps its row, which outlives the
    /// project for exactly this, so the hourly sweep deletes it later.
    /// </summary>
    private async Task ReleasePlatformAddressesAsync(IReadOnlyCollection<Guid> targetIds, CancellationToken cancellationToken)
    {
        if (_platformDomains is null)
        {
            return;
        }

        try
        {
            await _platformDomains.ReleaseAsync(targetIds, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not release this app's platform addresses; the hourly sweep will retry.");
        }
    }

    private async Task CancelInFlightDeploymentsAsync(Project project, CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var changed = false;

        foreach (var deployment in project.Deployments)
        {
            foreach (var target in deployment.Targets)
            {
                if (target.Status is not DeploymentStatuses.Pending and not DeploymentStatuses.InProgress)
                {
                    continue;
                }

                target.Status = DeploymentStatuses.Cancelled;
                target.CompletedAt = now;
                changed = true;
            }

            if (deployment.Status is DeploymentStatuses.Pending or DeploymentStatuses.InProgress)
            {
                deployment.Status = DeploymentStatuses.Cancelled;
                deployment.CompletedAt = now;
                changed = true;
            }
        }

        if (changed)
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
    }

    private async Task TeardownProviderResourcesAsync(Project project, CancellationToken cancellationToken)
    {
        var railwayServerTarget = project.DeployTargets.FirstOrDefault(t =>
            string.Equals(t.ProviderName, "railway", StringComparison.OrdinalIgnoreCase) &&
            !DeployTargetConfig.Parse(t.ConfigJson).IsDatabaseTarget);

        var railwayDatabaseTargets = project.DeployTargets
            .Where(t =>
                string.Equals(t.ProviderName, "railway", StringComparison.OrdinalIgnoreCase) &&
                DeployTargetConfig.Parse(t.ConfigJson).IsDatabaseTarget)
            .ToList();

        foreach (var databaseTarget in railwayDatabaseTargets)
        {
            await TryProviderStepAsync(
                $"Railway database service {databaseTarget.Id}",
                () => _railwayDatabaseProvisioning.TeardownDatabaseServiceOnProviderAsync(
                    project,
                    databaseTarget,
                    cancellationToken));
        }

        if (railwayServerTarget is not null &&
            !string.IsNullOrWhiteSpace(railwayServerTarget.ProviderProjectId))
        {
            await TryProviderStepAsync(
                $"Railway server service {railwayServerTarget.ProviderProjectId}",
                async () =>
                {
                    var credentials = await GetCredentialsAsync(railwayServerTarget, cancellationToken);
                    var serviceOperations = _serviceOperationsFactory.GetServiceOperations(railwayServerTarget.ProviderName);
                    if (serviceOperations is null)
                    {
                        return;
                    }

                    await serviceOperations.DeleteServiceAsync(
                        credentials,
                        railwayServerTarget.ProviderProjectId,
                        cancellationToken);
                });
        }

        var railwayProjectId = ResolveRailwayProjectId(project, railwayServerTarget, railwayDatabaseTargets);
        if (!string.IsNullOrWhiteSpace(railwayProjectId) && railwayServerTarget is not null)
        {
            await TryProviderStepAsync(
                $"Railway project {railwayProjectId}",
                async () =>
                {
                    var credentials = await GetCredentialsAsync(railwayServerTarget, cancellationToken);
                    var management = _managementFactory.GetManagement(railwayServerTarget.ProviderName);
                    await management.DeleteProjectAsync(credentials, railwayProjectId, cancellationToken);
                });
        }

        var vercelTarget = project.DeployTargets.FirstOrDefault(t =>
            string.Equals(t.ProviderName, "vercel", StringComparison.OrdinalIgnoreCase));

        if (vercelTarget is not null &&
            !string.IsNullOrWhiteSpace(vercelTarget.ProviderProjectId))
        {
            await TryProviderStepAsync(
                $"Vercel project {vercelTarget.ProviderProjectId}",
                async () =>
                {
                    var credentials = await GetCredentialsAsync(vercelTarget, cancellationToken);
                    var management = _managementFactory.GetManagement(vercelTarget.ProviderName);
                    await management.DeleteProjectAsync(
                        credentials,
                        vercelTarget.ProviderProjectId,
                        cancellationToken);
                });
        }

        var coolifyDatabaseTargets = project.DeployTargets
            .Where(t =>
                string.Equals(t.ProviderName, ProviderNameValues.Coolify, StringComparison.OrdinalIgnoreCase) &&
                DeployTargetConfig.Parse(t.ConfigJson).IsDatabaseTarget)
            .ToList();

        foreach (var databaseTarget in coolifyDatabaseTargets)
        {
            await TryProviderStepAsync(
                $"Coolify database {databaseTarget.ProviderProjectId}",
                () => _railwayDatabaseProvisioning.TeardownDatabaseServiceOnProviderAsync(
                    project,
                    databaseTarget,
                    cancellationToken));
        }

        var coolifyAppTargets = project.DeployTargets
            .Where(t =>
                string.Equals(t.ProviderName, ProviderNameValues.Coolify, StringComparison.OrdinalIgnoreCase) &&
                !DeployTargetConfig.Parse(t.ConfigJson).IsDatabaseTarget)
            .ToList();

        foreach (var appTarget in coolifyAppTargets)
        {
            if (string.IsNullOrWhiteSpace(appTarget.ProviderProjectId))
            {
                continue;
            }

            await TryProviderStepAsync(
                $"Coolify application {appTarget.ProviderProjectId}",
                async () =>
                {
                    var credentials = await GetCredentialsAsync(appTarget, cancellationToken);
                    var serviceOperations = _serviceOperationsFactory.GetServiceOperations(ProviderNameValues.Coolify);
                    if (serviceOperations is null)
                    {
                        return;
                    }

                    await serviceOperations.DeleteServiceAsync(
                        credentials,
                        appTarget.ProviderProjectId,
                        cancellationToken);
                });
        }

        await RemoveEmptyPlatformProjectsAsync(coolifyAppTargets, cancellationToken);
    }

    /// <summary>
    /// The notes test app (2026-12-15): deleting it would have removed its apps and database and left their
    /// Coolify project behind, empty, for someone to delete in Coolify. On DeployAt's own servers every project
    /// is one DeployAt made for the user's apps, so once it holds nothing it goes too. On a Coolify the user
    /// brought, DeployAt cannot tell a project it made from one the user picked, so it never removes one there.
    /// Never blocks the delete: an empty project costs nothing running.
    /// </summary>
    private async Task RemoveEmptyPlatformProjectsAsync(
        IReadOnlyList<DeployTarget> coolifyAppTargets,
        CancellationToken cancellationToken)
    {
        if (_failures.Count > 0 ||
            _serviceOperationsFactory.GetServiceOperations(ProviderNameValues.Coolify) is not IProviderProjectRemoval removal)
        {
            return;
        }

        var projects = coolifyAppTargets
            .Where(t => t.Credential?.IsPlatform == true && !string.IsNullOrWhiteSpace(t.CoolifyProjectUuid))
            .GroupBy(t => (t.CredentialId, Project: t.CoolifyProjectUuid!))
            .Select(g => g.First());

        foreach (var target in projects)
        {
            try
            {
                var credentials = await GetCredentialsAsync(target, cancellationToken);
                // Coolify queues the deletes just sent, so the project can still list them for a moment.
                var outcome = ProviderProjectRemovalOutcome.NotEmpty;
                for (var attempt = 0; attempt < 5 && outcome == ProviderProjectRemovalOutcome.NotEmpty; attempt++)
                {
                    if (attempt > 0)
                    {
                        await Task.Delay(_emptyProjectWait, cancellationToken);
                    }

                    outcome = await removal.RemoveProjectIfEmptyAsync(credentials, target.CoolifyProjectUuid!, cancellationToken);
                }

                if (outcome != ProviderProjectRemovalOutcome.Removed)
                {
                    _logger.LogWarning(
                        "Left Coolify project {Project} after deleting its apps: {Outcome}.", target.CoolifyProjectUuid, outcome);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Could not remove Coolify project {Project} after deleting its apps.", target.CoolifyProjectUuid);
            }
        }
    }

    private static string? ResolveRailwayProjectId(
        Project project,
        DeployTarget? railwayServerTarget,
        IReadOnlyList<DeployTarget> railwayDatabaseTargets)
    {
        if (railwayServerTarget is not null)
        {
            var serverConfig = DeployTargetConfig.Parse(railwayServerTarget.ConfigJson);
            if (!string.IsNullOrWhiteSpace(serverConfig.RailwayProjectId))
            {
                return serverConfig.RailwayProjectId;
            }
        }

        foreach (var databaseTarget in railwayDatabaseTargets)
        {
            var config = DeployTargetConfig.Parse(databaseTarget.ConfigJson);
            if (!string.IsNullOrWhiteSpace(config.RailwayProjectId))
            {
                return config.RailwayProjectId;
            }
        }

        return null;
    }

    private async Task<ProviderCredentials> GetCredentialsAsync(
        DeployTarget target,
        CancellationToken cancellationToken)
    {
        var token = await _tokens.GetTokenAsync(target.Credential, cancellationToken);
        return new ProviderCredentials(token);
    }

    /// <summary>
    /// Every resource is attempted even when an earlier one fails — stopping at the first error
    /// would strand the rest — but failures are collected so the caller can refuse to forget an
    /// app whose resources are still running.
    /// </summary>
    private async Task TryProviderStepAsync(string description, Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Provider teardown step failed: {Description}", description);
            _failures.Add($"{description} ({ex.Message})");
        }
    }
}
