using DeployAI.Core.AppSpec;

namespace DeployAI.Core.Providers;

/// <summary>
/// What <see cref="ReconcilePlanner.Plan"/> is asked to reconcile: one environment of an app and
/// every service instance its spec declares or used to declare (doc 14 §2.5).
/// </summary>
/// <param name="EnvironmentName">The provider-side environment the instances belong in, e.g. <c>production</c>.</param>
/// <param name="Placement">The project and environment already known for this app; null when none is.</param>
/// <param name="Instances">One entry per service, declared or orphaned.</param>
public sealed record ReconcileRequest(
    string EnvironmentName,
    KnownPlacement? Placement,
    IReadOnlyList<DesiredInstance> Instances);

/// <summary>One service as the spec wants it, joined to what DeployAI remembers creating for it.</summary>
/// <param name="ServiceName">The service's name in the spec.</param>
/// <param name="Kind">What the service is.</param>
/// <param name="ApplicationId">The existing provider application, or null when the service has no instance yet.</param>
/// <param name="TemplateApplicationId">
/// A sibling application on the same unit to copy repository, build and placement from when the
/// instance has to be created; null when there is none.
/// </param>
/// <param name="StartCommand">The command the instance runs, when it differs from its unit's default.</param>
/// <param name="Confirmed">True once the user has confirmed the service should run.</param>
/// <param name="Orphaned">True when the spec no longer declares the service.</param>
/// <param name="HealthCommand">A worker's own liveness command, when the user or the repository gave one.</param>
public sealed record DesiredInstance(
    string ServiceName,
    ServiceKind Kind,
    string? ApplicationId,
    string? TemplateApplicationId,
    string? StartCommand,
    bool Confirmed,
    bool Orphaned,
    string? HealthCommand);

/// <summary>What happens to an instance's health check when its kind settings are applied.</summary>
public abstract record KindHealth
{
    private KindHealth()
    {
    }

    /// <summary>Leave the health check as it is; something else owns it (the runner's release health gate).</summary>
    public sealed record Unchanged : KindHealth;

    /// <summary>Turn the health check off.</summary>
    /// <param name="Reason">Why there is nothing to check, in words the user reads.</param>
    public sealed record Off(string Reason) : KindHealth;

    /// <summary>Check health by running a command inside the container.</summary>
    /// <param name="Text">The command; already accepted by <see cref="CommandHealthCheck.IsAllowed"/>.</param>
    public sealed record Command(string Text) : KindHealth;
}

/// <summary>One step of a <see cref="ReconcilePlan"/>.</summary>
public abstract record ReconcileAction
{
    private ReconcileAction()
    {
    }

    /// <summary>Make sure the named environment exists in the project.</summary>
    public sealed record EnsureEnvironment(string ProjectUuid, string Name) : ReconcileAction;

    /// <summary>Create an application for a service by copying a sibling's repository, build and placement.</summary>
    public sealed record CreateApplication(
        string ServiceName,
        ServiceKind Kind,
        string TemplateApplicationId,
        string? StartCommand) : ReconcileAction;

    /// <summary>Bring an existing application's settings in line with its kind.</summary>
    /// <param name="ServiceName">The service.</param>
    /// <param name="ApplicationId">The provider application.</param>
    /// <param name="Kind">The kind to apply.</param>
    /// <param name="RemoveDomains">True when the kind has no public address and any domain must go.</param>
    /// <param name="Health">What happens to the health check.</param>
    public sealed record ApplyKindSettings(
        string ServiceName,
        string ApplicationId,
        ServiceKind Kind,
        bool RemoveDomains,
        KindHealth Health) : ReconcileAction;

    /// <summary>Delete an application. Never applied without the user's go-ahead while <paramref name="RequiresConsent"/> is true.</summary>
    public sealed record DeleteApplication(
        string ServiceName,
        string ApplicationId,
        string Reason,
        bool RequiresConsent = true) : ReconcileAction;

    /// <summary>Something the plan cannot do, and why — said rather than silently skipped.</summary>
    public sealed record Note(string Text) : ReconcileAction;
}

/// <summary>The ordered steps that bring the provider in line with the spec.</summary>
public sealed record ReconcilePlan(IReadOnlyList<ReconcileAction> Actions)
{
    /// <summary>One plain line per action, in order, for the deploy log and the settings page.</summary>
    public IReadOnlyList<string> Describe() => Actions.Select(DescribeAction).ToList();

    /// <summary>
    /// One plain line for what happened to an action once the plan was applied. An applied action
    /// is worded as done ("Created 'worker'..."); every other status keeps the action's
    /// <see cref="Describe"/> line, so a delete still waiting for consent still says so. 3.16 logged
    /// the plan lines after applying them, so a worker DeployAI had just created read
    /// "Would create 'worker'...".
    /// </summary>
    /// <param name="outcome">The action and what happened to it.</param>
    public static string DescribeOutcome(ActionOutcome outcome)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        if (outcome.Status != ReconcileActionStatus.Applied)
        {
            return DescribeAction(outcome.Action);
        }

        return outcome.Action switch
        {
            ReconcileAction.EnsureEnvironment e =>
                $"Made sure the environment '{e.Name}' exists.",
            ReconcileAction.CreateApplication c =>
                $"Created '{c.ServiceName}' as a {ServiceKindValues.ToValue(c.Kind)} service, built the same way as its sibling."
                + (c.StartCommand is null ? string.Empty : $" It runs: {c.StartCommand}"),
            ReconcileAction.ApplyKindSettings a => DescribeAppliedKindSettings(a),
            ReconcileAction.DeleteApplication d =>
                $"Removed '{d.ServiceName}' ({d.Reason}), as you approved.",
            _ => DescribeAction(outcome.Action)
        };
    }

    private static string DescribeAction(ReconcileAction action) => action switch
    {
        ReconcileAction.EnsureEnvironment e =>
            $"Would make sure the environment '{e.Name}' exists.",
        ReconcileAction.CreateApplication c =>
            $"Would create '{c.ServiceName}' as a {ServiceKindValues.ToValue(c.Kind)} service, built the same way as its sibling."
            + (c.StartCommand is null ? string.Empty : $" It would run: {c.StartCommand}"),
        ReconcileAction.ApplyKindSettings a => DescribeKindSettings(a),
        ReconcileAction.DeleteApplication d => d.RequiresConsent
            ? $"Would remove '{d.ServiceName}' ({d.Reason}) — waiting for your go-ahead."
            : $"Would remove '{d.ServiceName}' ({d.Reason}).",
        ReconcileAction.Note n => n.Text,
        _ => throw new ArgumentOutOfRangeException(nameof(action), action, "Unknown reconcile action.")
    };

    private static string DescribeKindSettings(ReconcileAction.ApplyKindSettings a)
    {
        var parts = new List<string>();
        if (a.RemoveDomains)
        {
            parts.Add("remove any public address");
        }

        switch (a.Health)
        {
            case KindHealth.Off off:
                parts.Add($"turn its health check off ({off.Reason})");
                break;
            case KindHealth.Command command:
                parts.Add($"check its health by running: {command.Text}");
                break;
        }

        var kind = ServiceKindValues.ToValue(a.Kind);
        return parts.Count == 0
            ? $"Would keep '{a.ServiceName}' set up as a {kind} service."
            : $"Would set '{a.ServiceName}' up as a {kind} service: {string.Join("; ", parts)}.";
    }

    private static string DescribeAppliedKindSettings(ReconcileAction.ApplyKindSettings a)
    {
        var parts = new List<string>();
        if (a.RemoveDomains)
        {
            parts.Add("removed any public address");
        }

        switch (a.Health)
        {
            case KindHealth.Off off:
                parts.Add($"turned its health check off ({off.Reason})");
                break;
            case KindHealth.Command command:
                parts.Add($"checks its health by running: {command.Text}");
                break;
        }

        var kind = ServiceKindValues.ToValue(a.Kind);
        return parts.Count == 0
            ? $"Kept '{a.ServiceName}' set up as a {kind} service."
            : $"Set '{a.ServiceName}' up as a {kind} service: {string.Join("; ", parts)}.";
    }
}

/// <summary>
/// Optional capability for providers that can carry out a <see cref="ReconcilePlan"/>. Resolved by
/// cast, like <see cref="IProviderAppReconciler"/>.
/// </summary>
public interface IProviderReconcileApply
{
    /// <summary>
    /// Applies every action of <paramref name="plan"/> in order, one outcome per action. A
    /// <see cref="ReconcileAction.DeleteApplication"/> whose <c>RequiresConsent</c> is false carries
    /// the user's approval and is applied; one that still requires consent is never applied here and
    /// reports <see cref="ReconcileActionStatus.SkippedNeedsConsent"/>. Does not throw for one
    /// action that failed; that action reports <see cref="ReconcileActionStatus.Failed"/> with the reason.
    /// </summary>
    /// <param name="credentials">The connection to authenticate with.</param>
    /// <param name="plan">The plan to apply.</param>
    /// <param name="cancellationToken">Cancels the whole apply.</param>
    Task<ReconcileApplyResult> ApplyAsync(
        ProviderCredentials credentials,
        ReconcilePlan plan,
        CancellationToken cancellationToken);
}

/// <summary>What happened to one action of an applied plan.</summary>
public enum ReconcileActionStatus
{
    /// <summary>The provider was changed.</summary>
    Applied,

    /// <summary>The provider already matched; nothing was written.</summary>
    Unchanged,

    /// <summary>The provider declined the change.</summary>
    Refused,

    /// <summary>The action needs the user's go-ahead and was not attempted.</summary>
    SkippedNeedsConsent,

    /// <summary>The action was attempted and did not complete.</summary>
    Failed
}

/// <summary>The outcome of one action.</summary>
/// <param name="Action">The action.</param>
/// <param name="Status">What happened.</param>
/// <param name="Reason">Why it was refused, skipped or failed; null when there is nothing to say.</param>
/// <param name="CreatedApplicationId">The new application's id, for an applied <see cref="ReconcileAction.CreateApplication"/>.</param>
/// <param name="CreatedPlacement">Where the new application or environment lives, when the provider said.</param>
public sealed record ActionOutcome(
    ReconcileAction Action,
    ReconcileActionStatus Status,
    string? Reason = null,
    string? CreatedApplicationId = null,
    KnownPlacement? CreatedPlacement = null);

/// <summary>Every action's outcome, in plan order.</summary>
public sealed record ReconcileApplyResult(IReadOnlyList<ActionOutcome> Outcomes);
