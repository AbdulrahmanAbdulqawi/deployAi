namespace DeployAI.Core.Providers;

/// <summary>The names DeployAI gives the scheduled tasks it owns.</summary>
public static class ScheduledTaskNames
{
    /// <summary>
    /// Every task DeployAI writes starts with this. A task without it was made by someone else and is
    /// never updated or removed by a sync.
    /// </summary>
    public const string Prefix = "deployat-";

    /// <summary>True when <paramref name="name"/> is one DeployAI owns.</summary>
    public static bool IsOwned(string? name) =>
        name is not null && name.StartsWith(Prefix, StringComparison.Ordinal);
}

/// <summary>A scheduled task as the spec wants it on an application.</summary>
/// <param name="Name">The task's name; starts with <see cref="ScheduledTaskNames.Prefix"/>.</param>
/// <param name="Command">The command to run inside the application's container, usually wrapped by <c>CronCommandWrapper</c>.</param>
/// <param name="Frequency">A five-field cron expression.</param>
/// <param name="TimeoutSeconds">How long one run may take before the provider stops it.</param>
public sealed record ScheduledTaskSpec(string Name, string Command, string Frequency, int TimeoutSeconds = 300);

/// <summary>What a sync did to one task.</summary>
public enum ScheduledTaskChange
{
    /// <summary>The task did not exist and was created.</summary>
    Created,

    /// <summary>The task existed with different settings and was updated.</summary>
    Updated,

    /// <summary>The task already matched.</summary>
    Unchanged,

    /// <summary>The task is owned by DeployAI, no longer desired, and was removed.</summary>
    Removed,

    /// <summary>The change was attempted and did not complete.</summary>
    Failed
}

/// <summary>One entry per task a sync touched or tried to touch.</summary>
public sealed record ScheduledTaskSyncResult(
    IReadOnlyList<(string Name, ScheduledTaskChange Change, string? Reason)> Tasks);

/// <summary>One run of a scheduled task, as the provider recorded it.</summary>
/// <param name="StartedAt">When it started, when the provider says.</param>
/// <param name="FinishedAt">When it finished; null while running or when the provider does not say.</param>
/// <param name="Status">The provider's own status word.</param>
/// <param name="Message">The run's output or error, when the provider keeps one.</param>
public sealed record ScheduledTaskRun(
    DateTimeOffset? StartedAt,
    DateTimeOffset? FinishedAt,
    string Status,
    string? Message);

/// <summary>
/// The recent runs of one task, with whether they could be read — "no runs yet" and "could not ask"
/// are different answers.
/// </summary>
public sealed record ScheduledTaskRunsRead(
    LiveReadState State,
    string? Reason,
    IReadOnlyList<ScheduledTaskRun> Runs);

/// <summary>
/// Optional capability for providers that run scheduled tasks on an application — how a
/// <c>cron</c> service runs (doc 14 §2.2): never an instance of its own, a task on its unit's app.
/// Resolved by cast.
/// </summary>
public interface IProviderScheduledTasks
{
    /// <summary>
    /// Reconciles the application's tasks by name against <paramref name="desired"/>: creates the
    /// missing, updates the changed, removes the undesired. Touches only tasks whose names start with
    /// <see cref="ScheduledTaskNames.Prefix"/>; a task someone else made is left alone. Runs every
    /// deploy and writes nothing when everything already matches.
    /// </summary>
    Task<ScheduledTaskSyncResult> SyncAsync(
        ProviderCredentials credentials,
        string applicationId,
        IReadOnlyList<ScheduledTaskSpec> desired,
        CancellationToken cancellationToken);

    /// <summary>Reads the most recent <paramref name="take"/> runs of one task, newest first.</summary>
    Task<ScheduledTaskRunsRead> ReadRunsAsync(
        ProviderCredentials credentials,
        string applicationId,
        string taskName,
        int take,
        CancellationToken cancellationToken);
}
