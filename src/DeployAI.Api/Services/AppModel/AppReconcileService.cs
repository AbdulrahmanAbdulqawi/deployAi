using DeployAI.Core.AppSpec;
using DeployAI.Core.Deployments;
using DeployAI.Core.Providers;
using DeployAI.Data;
using DeployAI.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace DeployAI.Api.Services.AppModel;

/// <summary>What one reconcile of an app's provider applications did.</summary>
/// <param name="LogLines">What the user reads in the deploy log, in order.</param>
/// <param name="CreatedTargetIds">The deploy targets inserted for instances created this run.</param>
public sealed record AppReconcileResult(IReadOnlyList<string> LogLines, IReadOnlyList<Guid> CreatedTargetIds);

/// <summary>
/// Brings an app's Coolify applications in line with its services on every deploy (plan item 3.16,
/// doc 14 §2.5): reads what Coolify has (<see cref="IProviderAppReconciler"/>), plans
/// (<see cref="ReconcilePlanner"/>), applies (<see cref="IProviderReconcileApply"/>), and records a
/// deploy target for every instance it created, so that instance is deployed in the same run.
/// </summary>
public interface IAppReconcileService
{
    /// <summary>
    /// Reconciles <paramref name="project"/>'s Coolify applications. Advisory: never throws for a failure
    /// of its own (only for the caller's cancellation); the failure is logged and returned as a line. A
    /// project with nothing on Coolify calls nothing and returns no line.
    /// </summary>
    /// <param name="project">The project; its targets are read from the store.</param>
    /// <param name="appModel">This trigger's app-model sync, for the services it found no longer declared.</param>
    /// <param name="ct">Cancels the reconcile.</param>
    Task<AppReconcileResult> ReconcileAsync(Project project, AppModelSyncResult appModel, CancellationToken ct);
}

/// <inheritdoc cref="IAppReconcileService"/>
/// <remarks>
/// <para>
/// Runs on every deploy, not once when a worker is confirmed: an operation that runs only at a moment of
/// change never reaches the instance deleted by hand afterwards, or the one confirmed before this code
/// existed. A second run with nothing changed reads the instance it made and creates nothing.
/// </para>
/// <para>
/// Before this, a Procfile worker the user confirmed in Settings was recorded and never run: the app
/// model knew it, nothing gave it an application, and the deploy said nothing about it.
/// </para>
/// <para>
/// Nothing is deleted here. A service the repository no longer declares is shown as "would remove …
/// waiting for your go-ahead"; carrying that go-ahead to the provider is a later item.
/// </para>
/// </remarks>
public sealed class AppReconcileService(
    DeployAIDbContext db,
    IProviderFactory providers,
    IProviderCredentialTokenService tokens,
    ILogger<AppReconcileService> logger) : IAppReconcileService
{
    /// <summary>One provider connection and placement; each is reconciled with its own read and apply.</summary>
    private sealed record GroupKey(Guid CredentialId, string? ProjectUuid, string? EnvironmentUuid);

    /// <summary>A service to reconcile, with the targets it is joined to.</summary>
    private sealed record Member(Service Service, ServiceKind Kind, DeployTarget? Own, DeployTarget? Template);

    public async Task<AppReconcileResult> ReconcileAsync(Project project, AppModelSyncResult appModel, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(appModel);

        var lines = new List<string>();
        var created = new List<DeployTarget>();
        try
        {
            await ReconcileCoreAsync(project, appModel, lines, created, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Advisory: an app whose workers could not be checked still deploys what it has. Targets this
            // run added and could not save are dropped, or the caller's next save would write them anyway.
            logger.LogWarning(ex, "Reconciling the Coolify applications of project {ProjectId} failed", project.Id);
            Discard(project.Id);
            created.Clear();
            lines.Add(CouldNotLine(ex));
        }

        return new AppReconcileResult(lines, created.Select(t => t.Id).ToList());
    }

    private async Task ReconcileCoreAsync(
        Project project,
        AppModelSyncResult appModel,
        List<string> lines,
        List<DeployTarget> created,
        CancellationToken ct)
    {
        var targets = (await db.DeployTargets
                .Include(t => t.Credential)
                .Where(t => t.ProjectId == project.Id)
                .ToListAsync(ct))
            .OrderBy(t => t.CreatedAt)
            .ThenBy(t => t.Id)
            .ToList();
        var coolify = targets
            .Where(t => IsCoolify(t) && DeployTargetConfig.Parse(t.ConfigJson).IsDeployableTarget)
            .ToList();
        if (coolify.Count == 0)
        {
            return;
        }

        var services = (await db.Services
                .Where(s => s.ProjectId == project.Id)
                .ToListAsync(ct))
            .OrderBy(s => s.CreatedAt)
            .ThenBy(s => s.Name, StringComparer.Ordinal)
            .ToList();
        var servicesById = services.ToDictionary(s => s.Id);
        var noLongerDeclared = new HashSet<string>(appModel.NoLongerDeclared, StringComparer.Ordinal);

        var groups = new Dictionary<GroupKey, List<Member>>();
        foreach (var target in coolify)
        {
            groups.TryAdd(KeyOf(target), []);
        }

        foreach (var service in services)
        {
            if (!ServiceKindValues.TryParse(service.Kind, out var kind)
                || kind is not (ServiceKind.Web or ServiceKind.Private or ServiceKind.Worker))
            {
                continue;
            }

            var own = targets.FirstOrDefault(t => t.ServiceId == service.Id && DeployTargetConfig.Parse(t.ConfigJson).IsDeployableTarget);

            // A service that already runs elsewhere is not Coolify's to reconcile; and a target's own app is
            // created by the wizard, so a service made from a target that has no application yet is left
            // alone rather than planned for a create from the spec.
            if (own is not null && (!IsCoolify(own) || string.IsNullOrWhiteSpace(own.ProviderProjectId)))
            {
                continue;
            }

            if (own is null && service.Origin != Service.Origins.Declared)
            {
                continue;
            }

            // Only a worker is copied from its server here. A web or private service is a target the user
            // made, with a domain or a port of its own; a domainless copy of a sibling would not replace it.
            var template = kind == ServiceKind.Worker ? TemplateFor(service, own, coolify, servicesById) : null;
            var key = own is not null ? KeyOf(own) : template is not null ? KeyOf(template) : groups.Keys.First();
            groups[key].Add(new Member(service, kind, own, template));
        }

        foreach (var (key, members) in groups)
        {
            if (members.Count == 0)
            {
                continue;
            }

            await ReconcileGroupAsync(key, members, coolify, noLongerDeclared, lines, created, ct);
        }

        if (db.ChangeTracker.Entries<DeployTarget>().Any(e => e.State is EntityState.Added or EntityState.Modified))
        {
            await db.SaveChangesAsync(ct);
        }
    }

    private async Task ReconcileGroupAsync(
        GroupKey key,
        IReadOnlyList<Member> members,
        IReadOnlyList<DeployTarget> coolify,
        IReadOnlySet<string> noLongerDeclared,
        List<string> lines,
        List<DeployTarget> created,
        CancellationToken ct)
    {
        var credential = coolify.First(t => KeyOf(t) == key).Credential;
        if (credential is null)
        {
            lines.Add("DeployAt could not check this app's services on Coolify: its Coolify connection is missing. The deploy goes ahead with what it has.");
            return;
        }

        var provider = providers.GetProvider(ProviderNameValues.Coolify);
        if (provider is not IProviderAppReconciler reader || provider is not IProviderReconcileApply applier)
        {
            return;
        }

        var placement = key is { ProjectUuid: { Length: > 0 } projectUuid, EnvironmentUuid: { Length: > 0 } environmentUuid }
            ? new KnownPlacement(projectUuid, environmentUuid)
            : null;

        var instances = members.Select(m => new DesiredInstance(
                m.Service.Name,
                m.Kind,
                ApplicationId: m.Own?.ProviderProjectId,
                TemplateApplicationId: m.Template?.ProviderProjectId,
                StartCommand: string.IsNullOrWhiteSpace(m.Service.StartCommand) ? null : m.Service.StartCommand,
                Confirmed: m.Service.ConfirmedAt is not null,
                Orphaned: m.Service.Origin == Service.Origins.Declared && noLongerDeclared.Contains(m.Service.Name),
                HealthCommand: null))
            .ToList();
        var request = new ReconcileRequest(AppModelService.ProductionName, placement, instances);

        var credentials = new ProviderCredentials(await tokens.GetTokenAsync(credential, ct));
        var reads = members
            .Where(m => m.Own is not null)
            .Select(m => new LiveApplicationRequest(m.Own!.ProviderProjectId, PlacementOf(m.Own)))
            .DistinctBy(r => r.Id)
            .ToList();
        var live = reads.Count == 0
            ? new ProviderLiveState([], [])
            : await reader.ReadLiveStateAsync(credentials, new LiveStateRequest(reads, []), ct);

        // A known placement carries the environment's own uuid, so the environment exists: planning an
        // EnsureEnvironment for it would make the apply list (and, for a target living in an environment
        // not named 'production', create) one on every deploy of every Coolify project.
        var planned = ReconcilePlanner.Plan(request, live);
        var plan = new ReconcilePlan(planned.Actions.Where(a => a is not ReconcileAction.EnsureEnvironment).ToList());
        if (plan.Actions.Count == 0)
        {
            return;
        }

        // Said only once the apply answered: a plan that never reached Coolify is one "could not" line,
        // not a list of things DeployAt would have done.
        var applied = await applier.ApplyAsync(credentials, plan, ct);

        foreach (var outcome in applied.Outcomes)
        {
            // The plan's own line only for what changed or is still open: a setting that already matched
            // is not a line in every deploy log, and a refusal or failure has its own wording below.
            if (outcome.Status == ReconcileActionStatus.Applied
                || outcome.Action is ReconcileAction.Note or ReconcileAction.DeleteApplication)
            {
                lines.Add(new ReconcilePlan([outcome.Action]).Describe()[0]);
            }

            if (OutcomeLine(outcome) is { } line)
            {
                lines.Add(line);
            }

            if (outcome is { Action: ReconcileAction.CreateApplication create, Status: ReconcileActionStatus.Applied or ReconcileActionStatus.Unchanged, CreatedApplicationId: { Length: > 0 } appId }
                && members.FirstOrDefault(m => m.Service.Name == create.ServiceName) is { Template: not null } member)
            {
                await RecordInstanceAsync(member, appId, created, ct);
            }
        }
    }

    /// <summary>
    /// The target that deploys a created instance: the template's placement and connection, the service's
    /// own command, role <see cref="DeploymentPartRoles.Worker"/>, and none of the template's domain or port
    /// records. A service whose old application is gone keeps its target, pointed at the new one, so it
    /// never ends up with two.
    /// </summary>
    private async Task RecordInstanceAsync(Member member, string applicationId, List<DeployTarget> created, CancellationToken ct)
    {
        // Two triggers at once both plan the create; Coolify's reuse check hands the second the first's
        // application, and the first may already have saved a target for it. One application, one target.
        if (member.Own is null && await db.DeployTargets.AnyAsync(
                t => t.ProjectId == member.Template!.ProjectId && t.ProviderProjectId == applicationId, ct))
        {
            return;
        }

        var template = member.Template!;
        var target = member.Own;

        // An existing worker target keeps what the user set on it (its start, build and directory
        // settings); only the pointer to the new application changes. Copying the template's config over
        // it would have thrown those settings away every time an application was recreated.
        DeployTargetConfig config;
        if (target is null)
        {
            config = DeployTargetConfig.Parse(template.ConfigJson);
            config.StartCommand = member.Service.StartCommand;
            config.CustomDomain = null;
            config.DomainServiceName = null;
            config.ManagedPort = null;
            config.ManagedPreDeployCommand = null;
        }
        else
        {
            config = DeployTargetConfig.Parse(target.ConfigJson);
            config.StartCommand = string.IsNullOrWhiteSpace(config.StartCommand) ? member.Service.StartCommand : config.StartCommand;
        }

        config.Role = DeploymentPartRoles.Worker;

        if (target is null)
        {
            target = new DeployTarget
            {
                Id = Guid.NewGuid(),
                ProjectId = template.ProjectId,
                ProviderName = ProviderNameValues.Coolify,
                ServiceId = member.Service.Id,
                CreatedAt = DateTimeOffset.UtcNow
            };
            db.DeployTargets.Add(target);
            created.Add(target);
        }

        target.ProviderProjectId = applicationId;
        target.CredentialId = template.CredentialId;
        target.EnvironmentId = template.EnvironmentId;
        target.CoolifyProjectUuid = template.CoolifyProjectUuid;
        target.CoolifyEnvironmentUuid = template.CoolifyEnvironmentUuid;
        target.CoolifyServerUuid = template.CoolifyServerUuid;
        target.CoolifyDestinationUuid = template.CoolifyDestinationUuid;
        target.ConfigJson = config.ToJson();
    }

    /// <summary>
    /// The server on the same code a service's instance is copied from: a Coolify server-role target whose
    /// service has the same unit. Never the service's own target: copying an application that is gone from
    /// itself would only fail.
    /// </summary>
    private static DeployTarget? TemplateFor(
        Service service,
        DeployTarget? own,
        IReadOnlyList<DeployTarget> coolify,
        IReadOnlyDictionary<Guid, Service> servicesById) =>
        coolify.FirstOrDefault(t =>
            !ReferenceEquals(t, own)
            && !string.IsNullOrWhiteSpace(t.ProviderProjectId)
            && DeploymentPartRoles.Is(DeployTargetConfig.Parse(t.ConfigJson).Role, DeploymentPartRoles.Server)
            && t.ServiceId is { } id
            && servicesById.TryGetValue(id, out var sibling)
            && sibling.Id != service.Id
            && string.Equals(sibling.UnitPath ?? string.Empty, service.UnitPath ?? string.Empty, StringComparison.Ordinal));

    /// <summary>What the user reads about an outcome the plan's own line does not already say.</summary>
    private static string? OutcomeLine(ActionOutcome outcome)
    {
        var name = outcome.Action switch
        {
            ReconcileAction.CreateApplication c => c.ServiceName,
            ReconcileAction.ApplyKindSettings a => a.ServiceName,
            ReconcileAction.DeleteApplication d => d.ServiceName,
            ReconcileAction.EnsureEnvironment e => $"environment {e.Name}",
            _ => null
        };
        var reason = string.IsNullOrWhiteSpace(outcome.Reason) ? null : outcome.Reason.Trim();

        return outcome.Status switch
        {
            ReconcileActionStatus.Refused => $"'{name}' was not set up: {reason ?? "Coolify declined the change."}",
            ReconcileActionStatus.Failed => $"'{name}' could not be set up this time: {reason ?? "no reason was given."} The next deploy tries again.",
            ReconcileActionStatus.SkippedNeedsConsent => $"'{name}' was not removed: removing a running service needs your go-ahead.",
            ReconcileActionStatus.Unchanged when reason is not null => $"'{name}': {reason}",
            _ => null
        };
    }

    private static string CouldNotLine(Exception ex) =>
        $"DeployAt could not check this app's services on Coolify this time ({ex.GetType().Name}); the deploy goes ahead with what it has.";

    /// <summary>Drops the targets this run added to <paramref name="projectId"/> and puts back any it changed.</summary>
    private void Discard(Guid projectId)
    {
        foreach (var entry in db.ChangeTracker.Entries<DeployTarget>().Where(e => e.Entity.ProjectId == projectId).ToList())
        {
            switch (entry.State)
            {
                case EntityState.Added:
                    entry.State = EntityState.Detached;
                    break;
                case EntityState.Modified:
                    entry.CurrentValues.SetValues(entry.OriginalValues);
                    entry.State = EntityState.Unchanged;
                    break;
            }
        }
    }

    private static bool IsCoolify(DeployTarget target) =>
        string.Equals(target.ProviderName, ProviderNameValues.Coolify, StringComparison.OrdinalIgnoreCase);

    private static GroupKey KeyOf(DeployTarget target) =>
        new(target.CredentialId, Blank(target.CoolifyProjectUuid), Blank(target.CoolifyEnvironmentUuid));

    private static KnownPlacement? PlacementOf(DeployTarget target) =>
        Blank(target.CoolifyProjectUuid) is { } project && Blank(target.CoolifyEnvironmentUuid) is { } environment
            ? new KnownPlacement(project, environment)
            : null;

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
