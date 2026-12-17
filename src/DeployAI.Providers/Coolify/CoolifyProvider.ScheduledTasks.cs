using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using DeployAI.Core.Providers;
using Microsoft.Extensions.Logging;

namespace DeployAI.Providers.Coolify;

/// <summary>
/// A <c>cron</c> service on Coolify: one scheduled task per cron on its unit's application
/// (<c>docker exec</c> into the running container, docs/research/coolify-api.md §2.5), reconciled
/// by name on every deploy, and its run history read back from the executions endpoint.
/// </summary>
/// <remarks>
/// Field names and the executions shape are source/spec-derived and unverified against a live
/// Coolify v4.3+.
/// </remarks>
public sealed partial class CoolifyProvider : IProviderScheduledTasks
{
    /// <summary>Coolify's own default when a task is created without a timeout.</summary>
    private const int CoolifyDefaultTaskTimeoutSeconds = 300;

    private sealed record CoolifyScheduledTask(
        string Uuid, string Name, string? Command, string? Frequency, int? Timeout, bool? Enabled);

    public async Task<ScheduledTaskSyncResult> SyncAsync(
        ProviderCredentials credentials,
        string applicationId,
        IReadOnlyList<ScheduledTaskSpec> desired,
        CancellationToken cancellationToken)
    {
        var results = new List<(string Name, ScheduledTaskChange Change, string? Reason)>();

        CoolifyApiSupport.CoolifySession session;
        IReadOnlyList<CoolifyScheduledTask> existing;
        try
        {
            session = CoolifyApiSupport.ParseSession(credentials);
            var (tasks, failure) = await ListScheduledTasksAsync(session, applicationId, cancellationToken);
            if (tasks is null)
            {
                return AllFailed(desired, failure);
            }

            existing = tasks;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return AllFailed(desired, ex.GetType().Name);
        }

        // Only DeployAt's own tasks take part. Reading a user's "backup" task as existing would let
        // a stale-task sweep delete it; it is never matched, patched or removed.
        var owned = existing.Where(task => ScheduledTaskNames.IsOwned(task.Name)).ToList();
        var matched = new HashSet<string>(StringComparer.Ordinal);

        var seen = new Dictionary<string, ScheduledTaskSpec>(StringComparer.Ordinal);
        foreach (var spec in desired)
        {
            if (seen.TryGetValue(spec.Name, out var first))
            {
                // The same name twice with the same settings is harmless; with different settings one
                // of them would silently never run, so it is reported rather than dropped.
                if (first != spec)
                {
                    results.Add((spec.Name, ScheduledTaskChange.Failed,
                        $"another task with the name \"{spec.Name}\" but different settings was also requested; only the first was applied"));
                }

                continue;
            }

            seen[spec.Name] = spec;
            if (!ScheduledTaskNames.IsOwned(spec.Name))
            {
                // Written without the prefix, the next sync could not recognise it as ours and would
                // create it again on every deploy.
                results.Add((spec.Name, ScheduledTaskChange.Failed,
                    $"a task DeployAt manages must be named with the \"{ScheduledTaskNames.Prefix}\" prefix"));
                continue;
            }

            var current = owned.FirstOrDefault(task => string.Equals(task.Name, spec.Name, StringComparison.Ordinal));
            if (current is not null)
            {
                matched.Add(current.Uuid);
            }

            results.Add(await SyncOneAsync(session, applicationId, spec, current, cancellationToken));
        }

        // Owned tasks nobody wants any more — including a second task with a desired name, which
        // would otherwise run the same cron twice. Safe without consent: DeployAt made them, and the
        // caller omits a cron only when its service was removed or unconfirmed.
        foreach (var stale in owned.Where(task => !matched.Contains(task.Uuid)))
        {
            results.Add(await DeleteScheduledTaskAsync(session, applicationId, stale, cancellationToken));
        }

        return new ScheduledTaskSyncResult(results);
    }

    public async Task<ScheduledTaskRunsRead> ReadRunsAsync(
        ProviderCredentials credentials,
        string applicationId,
        string taskName,
        int take,
        CancellationToken cancellationToken)
    {
        try
        {
            var session = CoolifyApiSupport.ParseSession(credentials);
            var (tasks, failure) = await ListScheduledTasksAsync(session, applicationId, cancellationToken);
            if (tasks is null)
            {
                return new ScheduledTaskRunsRead(LiveReadState.CouldNotRead,
                    $"Could not read the app's scheduled tasks: {failure}", []);
            }

            var task = tasks.FirstOrDefault(t => string.Equals(t.Name, taskName, StringComparison.Ordinal));
            if (task is null)
            {
                return new ScheduledTaskRunsRead(LiveReadState.NotFound,
                    $"The app has no scheduled task named \"{taskName}\".", []);
            }

            using var request = CreateRequest(HttpMethod.Get, session,
                $"applications/{applicationId}/scheduled-tasks/{task.Uuid}/executions");
            using var response = await _httpClient.SendAsync(request, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return new ScheduledTaskRunsRead(LiveReadState.CouldNotRead,
                    $"Coolify answered {(int)response.StatusCode} when asked for the task's runs: " +
                    (CoolifyApiSupport.ParseErrorMessage(body) ?? "no detail"), []);
            }

            var runs = ParseExecutions(body);
            if (runs is null)
            {
                return new ScheduledTaskRunsRead(LiveReadState.CouldNotRead,
                    "Coolify's list of the task's runs did not parse.", []);
            }

            // An empty list here means only "ran never"; every way of not knowing returned above.
            var newestFirst = runs
                .OrderByDescending(run => run.StartedAt ?? run.FinishedAt ?? DateTimeOffset.MinValue)
                .Take(Math.Max(0, take))
                .ToList();
            return new ScheduledTaskRunsRead(LiveReadState.Found, null, newestFirst);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new ScheduledTaskRunsRead(LiveReadState.CouldNotRead,
                $"DeployAt could not reach Coolify to read the task's runs ({ex.GetType().Name}).", []);
        }
    }

    private async Task<(string Name, ScheduledTaskChange Change, string? Reason)> SyncOneAsync(
        CoolifyApiSupport.CoolifySession session,
        string applicationId,
        ScheduledTaskSpec spec,
        CoolifyScheduledTask? current,
        CancellationToken cancellationToken)
    {
        try
        {
            if (current is null)
            {
                var create = new Dictionary<string, object?>
                {
                    ["name"] = spec.Name,
                    ["command"] = spec.Command,
                    ["frequency"] = spec.Frequency,
                    ["timeout"] = spec.TimeoutSeconds,
                    // The command is wrapped (CronCommandWrapper) with quoting and `&&`, which only
                    // a shell understands; without it Coolify exec's the words as one argv.
                    ["use_shell"] = true,
                    ["enabled"] = true
                };
                var failure = await SendTaskWriteAsync(HttpMethod.Post, session,
                    $"applications/{applicationId}/scheduled-tasks", create, cancellationToken);
                return failure is null
                    ? (spec.Name, ScheduledTaskChange.Created, null)
                    : (spec.Name, ScheduledTaskChange.Failed, failure);
            }

            var patch = new Dictionary<string, object?>();
            if (!string.Equals(current.Command, spec.Command, StringComparison.Ordinal))
            {
                patch["command"] = spec.Command;
            }

            if (!string.Equals(current.Frequency?.Trim(), spec.Frequency.Trim(), StringComparison.Ordinal))
            {
                patch["frequency"] = spec.Frequency;
            }

            if ((current.Timeout ?? CoolifyDefaultTaskTimeoutSeconds) != spec.TimeoutSeconds)
            {
                patch["timeout"] = spec.TimeoutSeconds;
            }

            // Coolify disables a task after repeated failures (`disabled_reason`); a deploy that
            // still wants the cron turns it back on rather than leaving it silently off.
            if (patch.Count == 0 && current.Enabled != false)
            {
                return (spec.Name, ScheduledTaskChange.Unchanged, null);
            }

            patch["enabled"] = true;
            var patchFailure = await SendTaskWriteAsync(HttpMethod.Patch, session,
                $"applications/{applicationId}/scheduled-tasks/{current.Uuid}", patch, cancellationToken);
            return patchFailure is null
                ? (spec.Name, ScheduledTaskChange.Updated, null)
                : (spec.Name, ScheduledTaskChange.Failed, patchFailure);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Coolify scheduled task {Task} sync failed for {App}", spec.Name, applicationId);
            return (spec.Name, ScheduledTaskChange.Failed, $"could not reach Coolify ({ex.GetType().Name})");
        }
    }

    private async Task<(string Name, ScheduledTaskChange Change, string? Reason)> DeleteScheduledTaskAsync(
        CoolifyApiSupport.CoolifySession session,
        string applicationId,
        CoolifyScheduledTask task,
        CancellationToken cancellationToken)
    {
        try
        {
            var failure = await SendTaskWriteAsync(HttpMethod.Delete, session,
                $"applications/{applicationId}/scheduled-tasks/{task.Uuid}", null, cancellationToken);
            return failure is null
                ? (task.Name, ScheduledTaskChange.Removed, null)
                : (task.Name, ScheduledTaskChange.Failed, failure);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Coolify scheduled task {Task} removal failed for {App}", task.Name, applicationId);
            return (task.Name, ScheduledTaskChange.Failed, $"could not reach Coolify ({ex.GetType().Name})");
        }
    }

    /// <summary>Sends one write; null on success, otherwise the reason Coolify gave.</summary>
    private async Task<string?> SendTaskWriteAsync(
        HttpMethod method,
        CoolifyApiSupport.CoolifySession session,
        string path,
        Dictionary<string, object?>? body,
        CancellationToken cancellationToken)
    {
        using var request = CreateRequest(method, session, path);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        using var response = await _httpClient.SendAsync(request, cancellationToken);
        if (response.IsSuccessStatusCode)
        {
            return null;
        }

        var text = await response.Content.ReadAsStringAsync(cancellationToken);
        return $"Coolify answered {(int)response.StatusCode}: " +
               (CoolifyApiSupport.ParseErrorMessage(text) ?? "no detail");
    }

    /// <summary>The app's tasks, or null with the reason when they could not be read.</summary>
    private async Task<(IReadOnlyList<CoolifyScheduledTask>? Tasks, string Failure)> ListScheduledTasksAsync(
        CoolifyApiSupport.CoolifySession session,
        string applicationId,
        CancellationToken cancellationToken)
    {
        using var request = CreateRequest(HttpMethod.Get, session, $"applications/{applicationId}/scheduled-tasks");
        using var response = await _httpClient.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            return (null, $"Coolify answered {(int)response.StatusCode}: " +
                          (CoolifyApiSupport.ParseErrorMessage(body) ?? "no detail"));
        }

        var tasks = ParseScheduledTasks(body);
        return tasks is null ? (null, "Coolify's answer did not parse") : (tasks, string.Empty);
    }

    private static ScheduledTaskSyncResult AllFailed(IReadOnlyList<ScheduledTaskSpec> desired, string? detail) =>
        new(desired
            .DistinctBy(spec => spec.Name, StringComparer.Ordinal)
            .Select(spec => (spec.Name, ScheduledTaskChange.Failed,
                (string?)$"could not read the app's scheduled tasks ({detail}); nothing was written"))
            .ToList());

    /// <summary>Null when the body is not a list of tasks; unknown fields are ignored.</summary>
    private static IReadOnlyList<CoolifyScheduledTask>? ParseScheduledTasks(string body)
    {
        var items = ReadTaskArray(body);
        if (items is null)
        {
            return null;
        }

        var tasks = new List<CoolifyScheduledTask>();
        foreach (var item in items)
        {
            var uuid = ReadTaskString(item, "uuid");
            var name = ReadTaskString(item, "name");
            if (uuid is null || name is null)
            {
                // A task without its uuid can be neither patched nor deleted; without its name it can
                // be nobody's. Treating the list as unreadable would block every cron for one bad row.
                continue;
            }

            tasks.Add(new CoolifyScheduledTask(
                uuid,
                name,
                ReadTaskString(item, "command"),
                ReadTaskString(item, "frequency"),
                ReadTaskInt(item, "timeout"),
                ReadTaskBool(item, "enabled")));
        }

        return tasks;
    }

    private static IReadOnlyList<ScheduledTaskRun>? ParseExecutions(string body)
    {
        var items = ReadTaskArray(body);
        return items?.Select(item => new ScheduledTaskRun(
                ReadTaskTimestamp(item, "started_at") ?? ReadTaskTimestamp(item, "created_at"),
                ReadTaskTimestamp(item, "finished_at"),
                ReadTaskString(item, "status") ?? "unknown",
                ReadTaskString(item, "message")))
            .ToList();
    }

    /// <summary>A top-level array, or one wrapped in <c>data</c>; null when neither.</summary>
    private static List<JsonElement>? ReadTaskArray(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "null" : body);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("data", out var data))
            {
                root = data;
            }

            return root.ValueKind == JsonValueKind.Array
                ? root.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object).Select(e => e.Clone()).ToList()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? ReadTaskString(JsonElement item, string property) =>
        item.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static int? ReadTaskInt(JsonElement item, string property)
    {
        if (!item.TryGetProperty(property, out var value))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number))
        {
            return number;
        }

        return value.ValueKind == JsonValueKind.String &&
               int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : null;
    }

    private static bool? ReadTaskBool(JsonElement item, string property)
    {
        if (!item.TryGetProperty(property, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number when value.TryGetInt32(out var number) => number != 0,
            _ => null
        };
    }

    private static DateTimeOffset? ReadTaskTimestamp(JsonElement item, string property) =>
        ReadTaskString(item, property) is { } text &&
        DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
            ? parsed
            : null;
}
