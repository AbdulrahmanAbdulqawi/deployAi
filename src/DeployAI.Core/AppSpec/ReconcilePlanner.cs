using DeployAI.Core.Providers;

namespace DeployAI.Core.AppSpec;

/// <summary>
/// Decides what has to change on the provider for its applications to match an app's spec (doc 14
/// §2.5): pure, with no I/O, from the request and the live state read for it. It runs on every
/// deploy, so an instance deleted by hand or set up as the wrong kind is put right the next time,
/// not only when it was first created.
/// </summary>
/// <remarks>
/// Two things it never does. It never plans a create on a blind read: an application the provider
/// did not answer for may well exist, and creating it again would leave the user with two copies of
/// one service. And it never plans a delete for anything but a service the spec no longer declares,
/// always behind the user's go-ahead — an unread application, an unconfirmed service or a cron
/// service is never grounds for removing what the user is running.
/// </remarks>
public static class ReconcilePlanner
{
    /// <summary>Why a worker gets no health check when it has no allowed command of its own.</summary>
    public const string WorkerHealthOffReason =
        "a worker listens on nothing, so there is nothing to check; DeployAt reads its runtime log after the deploy instead";

    /// <summary>Plans the actions: the environment first, then each instance in request order.</summary>
    public static ReconcilePlan Plan(ReconcileRequest request, ProviderLiveState live)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(live);

        var actions = new List<ReconcileAction>();
        var liveById = new Dictionary<string, LiveApplication>(StringComparer.Ordinal);
        foreach (var app in live.Applications)
        {
            liveById.TryAdd(app.Id, app);
        }

        PlanEnvironment(request, actions);

        foreach (var instance in request.Instances)
        {
            PlanInstance(instance, liveById, actions);
        }

        return new ReconcilePlan(actions);
    }

    private static void PlanEnvironment(ReconcileRequest request, List<ReconcileAction> actions)
    {
        if (request.Placement is not null)
        {
            actions.Add(new ReconcileAction.EnsureEnvironment(request.Placement.ProjectUuid, request.EnvironmentName));
            return;
        }

        // With a template, a created application takes its sibling's placement, so the environment
        // already exists wherever it is copied to. Without one there is nothing to place anything by.
        if (request.Instances.Any(i => !i.Orphaned && i.TemplateApplicationId is not null))
        {
            return;
        }

        actions.Add(new ReconcileAction.Note(
            $"Cannot make sure the environment '{request.EnvironmentName}' exists, because no project is known for this app yet and there is no existing application to copy one from."));
    }

    private static void PlanInstance(
        DesiredInstance instance,
        IReadOnlyDictionary<string, LiveApplication> liveById,
        List<ReconcileAction> actions)
    {
        var name = instance.ServiceName;

        // A cron service is a scheduled task on its unit's application (IProviderScheduledTasks),
        // never an instance of its own. Checked before the orphan rule: any application id a cron
        // carries is its unit's, and deleting it for a dropped schedule would take the unit down.
        if (instance.Kind == ServiceKind.Cron)
        {
            return;
        }

        if (instance.Orphaned)
        {
            if (instance.ApplicationId is null)
            {
                return;
            }

            // Never read: the delete would be aimed at an application nobody looked at, so say so
            // instead of proposing it. (Consent would still gate it; the note is just more honest.)
            if (!liveById.TryGetValue(instance.ApplicationId, out var orphanApp))
            {
                actions.Add(new ReconcileAction.Note(
                    $"'{name}' is no longer declared, but its application was not read; nothing is proposed for removal until it can be."));
                return;
            }

            // Already gone from the provider: nothing left to remove.
            if (orphanApp.State != LiveReadState.NotFound)
            {
                actions.Add(new ReconcileAction.DeleteApplication(
                    name, instance.ApplicationId, "no longer declared", RequiresConsent: true));
            }

            return;
        }

        if (!instance.Confirmed)
        {
            actions.Add(new ReconcileAction.Note(
                $"'{name}' is declared but not confirmed; confirm it in Settings to run it"));
            return;
        }

        if (instance.ApplicationId is null)
        {
            PlanCreate(instance, "it has no application yet", actions);
            return;
        }

        if (!liveById.TryGetValue(instance.ApplicationId, out var app))
        {
            actions.Add(new ReconcileAction.Note(
                $"Cannot check '{name}', because its application was not read; nothing is created for it until it can be."));
            return;
        }

        switch (app.State)
        {
            case LiveReadState.Found:
                actions.Add(KindSettings(instance, app.Id));
                break;
            case LiveReadState.NotFound:
                PlanCreate(instance, "its application is gone from the provider", actions);
                break;
            default:
                actions.Add(new ReconcileAction.Note(
                    $"Cannot check '{name}', because the provider did not answer ({app.Reason ?? "no reason given"}); nothing is created for it until it does."));
                break;
        }
    }

    private static void PlanCreate(DesiredInstance instance, string why, List<ReconcileAction> actions)
    {
        if (instance.Kind == ServiceKind.Static)
        {
            actions.Add(new ReconcileAction.Note(
                $"Cannot create '{instance.ServiceName}' because {why}, and a static site is created when the website is deployed, not from the spec."));
            return;
        }

        if (instance.TemplateApplicationId is null)
        {
            actions.Add(new ReconcileAction.Note(
                $"Cannot create '{instance.ServiceName}' because {why}, and there is no application on the same code to copy its build from."));
            return;
        }

        actions.Add(new ReconcileAction.CreateApplication(
            instance.ServiceName, instance.Kind, instance.TemplateApplicationId, instance.StartCommand));
    }

    private static ReconcileAction.ApplyKindSettings KindSettings(DesiredInstance instance, string applicationId)
    {
        var removeDomains = instance.Kind is ServiceKind.Private or ServiceKind.Worker;

        // Web, static and private health belongs to the runner's ReleaseHealthGate, which decides it
        // every deploy from what the build is; writing it here as well would give it two owners.
        KindHealth health = instance.Kind != ServiceKind.Worker
            ? new KindHealth.Unchanged()
            : CommandHealthCheck.IsAllowed(instance.HealthCommand)
                ? new KindHealth.Command(instance.HealthCommand!)
                : new KindHealth.Off(WorkerHealthOffReason);

        return new ReconcileAction.ApplyKindSettings(
            instance.ServiceName, applicationId, instance.Kind, removeDomains, health);
    }
}

/// <summary>
/// Which commands may be used as a container health check. The command runs inside the user's
/// container on every check, so only one plain command is allowed: nothing that chains, pipes,
/// redirects or substitutes, which keeps a value read from a repository from becoming a script.
/// </summary>
public static class CommandHealthCheck
{
    /// <summary>The longest command accepted.</summary>
    public const int MaxLength = 255;

    private static readonly string[] Forbidden = [";", "&", "|", ">", "<", "`", "$(", "\n", "\r"];

    /// <summary>
    /// True when <paramref name="command"/> is non-blank, at most <see cref="MaxLength"/> characters,
    /// and contains none of <c>; &amp; | &gt; &lt; ` $(</c> or a line break.
    /// </summary>
    public static bool IsAllowed(string? command) =>
        !string.IsNullOrWhiteSpace(command)
        && command.Length <= MaxLength
        && !Forbidden.Any(token => command.Contains(token, StringComparison.Ordinal));
}
