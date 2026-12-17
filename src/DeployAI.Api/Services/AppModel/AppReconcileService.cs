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
/// A service the repository no longer declares is never deleted on the plan's say-so (doc 14 DD-7, plan
/// item 3.23). Every run first plans every group, then records the deletes those plans show in the
/// removal consent store, once and project-wide, and only a delete whose row the user approved reaches
/// the provider with its consent flag cleared. A run that could not see everything (a group it could not
/// read, or a repository whose declarations it could not read in full) records nothing: syncing a blind
/// plan would withdraw an approval only because the removal went unseen.
/// </para>
/// <para>
/// Once Coolify confirms the delete (or says the application was already gone), the orphan's deploy
/// target and service row go too. Left behind, the target would be deployed on every later run against an
/// application that no longer exists, failing each time.
/// </para>
/// </remarks>
public sealed class AppReconcileService(
    DeployAIDbContext db,
    IProviderFactory providers,
    IProviderCredentialTokenService tokens,
    IRemovalConsentService consent,
    ILogger<AppReconcileService> logger) : IAppReconcileService
{
    /// <summary>One provider connection and placement; each is reconciled with its own read and apply.</summary>
    private sealed record GroupKey(Guid CredentialId, string? ProjectUuid, string? EnvironmentUuid);

    /// <summary>A service to reconcile, with the targets it is joined to.</summary>
    private sealed record Member(Service Service, ServiceKind Kind, DeployTarget? Own, DeployTarget? Template);

    /// <summary>One group's plan, ready to apply with the connection it was read with.</summary>
    private sealed record GroupPlan(
        IReadOnlyList<Member> Members,
        ProviderCredentials Credentials,
        IProviderReconcileApply Applier,
        ReconcilePlan Plan);

    /// <summary>
    /// What planning one group produced. <paramref name="Seen"/> is false when the group could not be
    /// looked at in full, so a removal missing from its plan may only be unseen.
    /// </summary>
    private sealed record GroupPlanResult(GroupPlan? Plan, bool Seen);

    /// <summary>The removal rows of this run: what the sync returned, and the approved ones among them.</summary>
    private sealed record RemovalRows(
        IReadOnlyDictionary<string, RemovalProposal> Synced,
        IReadOnlyDictionary<string, RemovalProposal> Approved)
    {
        public static readonly RemovalRows None = new(
            new Dictionary<string, RemovalProposal>(), new Dictionary<string, RemovalProposal>());
    }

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

            // A worker confirmed in the wizard is stored with no command; the app model sync fills it from
            // the repository (plan item 3.26). Until it has, a create would copy the server and run the
            // server's own start command a second time, as a "worker".
            if (own is null && kind == ServiceKind.Worker && string.IsNullOrWhiteSpace(service.StartCommand))
            {
                lines.Add(
                    $"The worker '{service.Name}' has no command yet: DeployAt could not read it from the repository, " +
                    "so it was not created. It will be on a deploy where the repository can be read.");
                continue;
            }

            // Only a worker is copied from its server here. A web or private service is a target the user
            // made, with a domain or a port of its own; a domainless copy of a sibling would not replace it.
            var template = kind == ServiceKind.Worker ? TemplateFor(service, own, coolify, servicesById) : null;
            var key = own is not null ? KeyOf(own) : template is not null ? KeyOf(template) : groups.Keys.First();
            groups[key].Add(new Member(service, kind, own, template));
        }

        // Plan every group before applying any: the removals all the plans show are recorded for consent
        // in one sync, and only after that may an approval reach a plan.
        var plans = new List<GroupPlan>();
        var blind = !appModel.DeclarationsRead;
        foreach (var (key, members) in groups)
        {
            if (members.Count == 0)
            {
                continue;
            }

            try
            {
                var planned = await PlanGroupAsync(key, members, coolify, noLongerDeclared, lines, ct);
                blind |= !planned.Seen;
                if (planned.Plan is { } plan)
                {
                    plans.Add(plan);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Planning a group of Coolify applications of project {ProjectId} failed", project.Id);
                lines.Add(CouldNotLine(ex));
                blind = true;
            }
        }

        var (consented, rows) = await RecordRemovalsAsync(project.Id, plans, blind, lines, ct);
        foreach (var plan in consented)
        {
            await ApplyGroupAsync(project, plan, rows, lines, created, ct);
        }

        if (db.ChangeTracker.Entries<DeployTarget>().Any(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
            || db.ChangeTracker.Entries<Service>().Any(e => e.State == EntityState.Deleted))
        {
            await db.SaveChangesAsync(ct);
        }
    }

    /// <summary>
    /// Records the application removals the plans show for consent and hands back the plans with every
    /// approved delete's consent flag cleared. Skipped, and said, when any part of the run was blind.
    /// </summary>
    private async Task<(IReadOnlyList<GroupPlan> Plans, RemovalRows Rows)> RecordRemovalsAsync(
        Guid projectId,
        IReadOnlyList<GroupPlan> plans,
        bool blind,
        List<string> lines,
        CancellationToken ct)
    {
        if (blind)
        {
            // Syncing would withdraw every approval whose removal this run could not see; applying an
            // approval would rely on a sync that did not run. Neither: the rows stay as they are.
            if (await db.RemovalProposals.AnyAsync(r => r.ProjectId == projectId
                    && r.Kind == RemovalKindValues.Application
                    && (r.Status == RemovalStatusValues.Proposed || r.Status == RemovalStatusValues.Approved), ct))
            {
                lines.Add("DeployAt left the removals in Settings, Removals as they were: it could not check every service this time, so it neither carried out nor withdrew any of them.");
            }

            return (plans, RemovalRows.None);
        }

        var candidates = plans
            .SelectMany(p => p.Plan.Actions.OfType<ReconcileAction.DeleteApplication>().Select(d => new RemovalCandidate(
                RemovalKind.Application,
                // Project-wide, never the orphan's own target: target-scoped rows cascade-delete with the
                // target (DeployAIDbContext), and the target is exactly what an applied removal deletes.
                DeployTargetId: null,
                ServiceId: p.Members.FirstOrDefault(m => m.Service.Name == d.ServiceName)?.Service.Id,
                Subject: d.ApplicationId,
                Reason: $"'{d.ServiceName}' is no longer declared in your repository; removing it deletes its Coolify application and container (its volumes are kept)")))
            .ToList();

        // Called with an empty list too: a service declared again must withdraw the approval it had.
        var synced = await consent.SyncAsync(projectId, RemovalKind.Application, null, candidates, ct);
        var approved = (await consent.ApprovedAsync(projectId, RemovalKind.Application, null, ct))
            .ToDictionary(r => r.Subject, StringComparer.Ordinal);
        if (approved.Count == 0)
        {
            return (plans, new RemovalRows(synced, approved));
        }

        var consented = plans
            .Select(p => p with
            {
                Plan = new ReconcilePlan(p.Plan.Actions
                    .Select(a => a is ReconcileAction.DeleteApplication d && approved.ContainsKey(d.ApplicationId)
                        ? d with { RequiresConsent = false }
                        : a)
                    .ToList())
            })
            .ToList();
        return (consented, new RemovalRows(synced, approved));
    }

    private async Task<GroupPlanResult> PlanGroupAsync(
        GroupKey key,
        IReadOnlyList<Member> members,
        IReadOnlyList<DeployTarget> coolify,
        IReadOnlySet<string> noLongerDeclared,
        List<string> lines,
        CancellationToken ct)
    {
        var credential = coolify.First(t => KeyOf(t) == key).Credential;
        if (credential is null)
        {
            lines.Add("DeployAt could not check this app's services on Coolify: its Coolify connection is missing. The deploy goes ahead with what it has.");
            return new GroupPlanResult(null, Seen: false);
        }

        var provider = providers.GetProvider(ProviderNameValues.Coolify);
        if (provider is not IProviderAppReconciler reader || provider is not IProviderReconcileApply applier)
        {
            return new GroupPlanResult(null, Seen: false);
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

        // An orphan whose application the provider left out of its answer gets a note, not a delete;
        // its removal is unseen rather than gone, so this group cannot speak for consent.
        var answered = live.Applications.Select(a => a.Id).ToHashSet(StringComparer.Ordinal);
        var seen = instances.All(i => !i.Orphaned || i.ApplicationId is null || answered.Contains(i.ApplicationId));

        return new GroupPlanResult(
            plan.Actions.Count == 0 ? null : new GroupPlan(members, credentials, applier, plan),
            seen);
    }

    private async Task ApplyGroupAsync(
        Project project,
        GroupPlan group,
        RemovalRows rows,
        List<string> lines,
        List<DeployTarget> created,
        CancellationToken ct)
    {
        var members = group.Members;

        // Said only once the apply answered: a plan that never reached Coolify is one "could not" line,
        // not a list of things DeployAt would have done.
        var applied = await group.Applier.ApplyAsync(group.Credentials, group.Plan, ct);

        foreach (var outcome in applied.Outcomes)
        {
            if (outcome.Action is ReconcileAction.DeleteApplication delete)
            {
                await SettleRemovalAsync(project, members, delete, outcome, rows, lines, ct);
                continue;
            }

            // The plan's own line only for what changed or is still open: a setting that already matched
            // is not a line in every deploy log, and a refusal or failure has its own wording below.
            // DescribeOutcome, not Describe: 3.16 logged the plan's lines after applying them, so a
            // worker DeployAt had just created read "Would create 'worker'".
            if (outcome.Status == ReconcileActionStatus.Applied || outcome.Action is ReconcileAction.Note)
            {
                lines.Add(ReconcilePlan.DescribeOutcome(outcome));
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
    /// What one delete came to: still waiting (said, with where to decide), or carried out with the
    /// user's approval (recorded on the row, and the orphan's target and service forgotten), or failed
    /// (recorded; the target is kept, and the next plan proposes the removal afresh).
    /// </summary>
    private async Task SettleRemovalAsync(
        Project project,
        IReadOnlyList<Member> members,
        ReconcileAction.DeleteApplication delete,
        ActionOutcome outcome,
        RemovalRows rows,
        List<string> lines,
        CancellationToken ct)
    {
        var name = delete.ServiceName;
        if (delete.RequiresConsent)
        {
            rows.Synced.TryGetValue(delete.ApplicationId, out var waiting);
            if (waiting?.Status == RemovalStatusValues.Dismissed)
            {
                lines.Add($"'{name}' is no longer declared in your repository; you chose to keep it, so it keeps running. You can still approve its removal in Settings, Removals.");
                return;
            }

            lines.Add(ReconcilePlan.DescribeOutcome(outcome));
            lines.Add(waiting is null
                ? $"'{name}' was not removed: removing a running service needs your go-ahead."
                : $"'{name}' was not removed: removing a running service needs your go-ahead. Approve or dismiss it in Settings, Removals.");
            return;
        }

        // A delete reaches here without consent only from an approved row (RecordRemovalsAsync); the
        // store refuses an outcome for any other, which is the DD-7 guard holding.
        var row = rows.Approved[delete.ApplicationId];
        if (row.Status != RemovalStatusValues.Approved)
        {
            // Two services pointing at one application plan two deletes of it; the first settled the row.
            return;
        }

        var reason = string.IsNullOrWhiteSpace(outcome.Reason) ? null : outcome.Reason.Trim();
        if (outcome.Status is ReconcileActionStatus.Applied or ReconcileActionStatus.Unchanged)
        {
            var line = outcome.Status == ReconcileActionStatus.Applied
                ? ReconcilePlan.DescribeOutcome(outcome)
                : $"'{name}' was already gone from Coolify, so there was nothing left to remove; DeployAt has stopped deploying it.";
            await ForgetAsync(project, members.FirstOrDefault(m => m.Service.Name == name), ct);

            // One save for both: the row says applied only together with the target and service gone.
            await consent.RecordOutcomeAsync(row.Id, applied: true, line, ct);
            lines.Add(line);
            return;
        }

        var why = reason ?? "Coolify gave no reason";
        await consent.RecordOutcomeAsync(row.Id, applied: false, why, ct);
        lines.Add($"'{name}' could not be removed this time: {why}. It keeps running, and its removal will be offered again for your go-ahead.");
    }

    /// <summary>
    /// Retires the deploy target and drops the service row of a service whose application is gone. The
    /// target is soft-removed, not deleted (owner decision D-G): it is never deployed again, but its runs
    /// and their logs stay in the project's history. Until D-G the target was deleted and the cascade took
    /// that history with it, so an app the user approved removing vanished from Activity as if it had never
    /// run. Live, the target would be deployed on every later run against an application that no longer
    /// exists, and fail each time.
    /// </summary>
    private async Task ForgetAsync(Project project, Member? member, CancellationToken ct)
    {
        if (member is null)
        {
            return;
        }

        if (member.Own is { } target)
        {
            // The service row goes below; a removed target must not point at it.
            target.ServiceId = null;
            target.Service = null;
            // Out of the caller's navigation too: the orchestrator makes this run's targets from it next.
            await db.SoftRemoveTargetAsync(project, target, DateTimeOffset.UtcNow, ct);
        }

        db.Services.Remove(member.Service);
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

        // On DeployAt's servers the worker's application is this user's from here on (plan item 6.1).
        await Platform.PlatformOwnership.RecordIfPlatformAsync(db, template.CredentialId, applicationId, ct);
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
            ReconcileAction.EnsureEnvironment e => $"environment {e.Name}",
            _ => null
        };
        var reason = string.IsNullOrWhiteSpace(outcome.Reason) ? null : outcome.Reason.Trim();

        return outcome.Status switch
        {
            ReconcileActionStatus.Refused => $"'{name}' was not set up: {reason ?? "Coolify declined the change."}",
            ReconcileActionStatus.Failed => $"'{name}' could not be set up this time: {reason ?? "no reason was given."} The next deploy tries again.",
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
