using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using DeployAI.Core.Providers;
using Microsoft.Extensions.Logging;

namespace DeployAI.Providers.Coolify;

/// <summary>
/// One real connection attempt from inside a tenant's running container at another tenant's resource on
/// the same shared Coolify (plan item 6.8), run as a short-lived scheduled task: create, execute, read the
/// execution's output, delete.
/// </summary>
/// <remarks>
/// <para>
/// A scheduled task is <c>docker exec</c> into the running container (docs/research/coolify-api.md §2.5),
/// which is the only way the Coolify API offers to run anything from a tenant's network position. The
/// task is named with DeployAt's prefix so a deploy's cron sync also removes one a crashed probe left, and
/// every probe removes a leftover of its own name before creating another.
/// </para>
/// <para>
/// The command carries a positive control: the same attempt at <c>coolify-proxy</c>, which Coolify joins
/// to every destination network (§5 item 3). Only when the control connects does a failed attempt at the
/// target mean the networks are apart; a container whose <c>nc</c> is broken, or a command Coolify's
/// quoting mangled, would otherwise read as perfectly isolated.
/// </para>
/// <para>
/// Unverified against a live Coolify: the <c>execute</c> endpoint (v4.3+), that an execution's
/// <c>message</c> holds the command's output, that a database answers on its uuid and an application on
/// its uuid (applications may be named <c>uuid-&lt;timestamp&gt;</c>), and that Coolify's shell wrapping
/// leaves a command with no single quotes intact.
/// </para>
/// </remarks>
public sealed partial class CoolifyProvider : IProviderIsolationProbe
{
    /// <summary>The probe task's name. Fixed, so a leftover is found and removed by the next probe.</summary>
    public const string IsolationProbeTaskName = ScheduledTaskNames.Prefix + "isolation-probe";

    /// <summary>The proxy container every destination network is connected to: the probe's positive control.</summary>
    internal const string IsolationControlHost = "coolify-proxy";

    internal const int IsolationControlPort = 80;

    /// <summary>The marker the command prints, so output from anything else in the container cannot be misread.</summary>
    private const string IsolationMarker = "deployat-isolation";

    /// <summary>Coolify kills the task after this long; the command itself spends at most ~6 s.</summary>
    private const int IsolationProbeTimeoutSeconds = 30;

    /// <summary>Never fires in practice — the task is deleted within seconds — and only once a year if a delete failed.</summary>
    private const string IsolationProbeFrequency = "0 0 1 1 *";

    internal TimeSpan IsolationProbePollInterval { get; set; } = TimeSpan.FromSeconds(2);

    internal int IsolationProbeMaxPolls { get; set; } = 10;

    private static readonly Regex SafeHost = new("^[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?$", RegexOptions.CultureInvariant);

    private static readonly Regex MarkerLine = new(
        $@"{IsolationMarker} control=(?<control>[a-z]+) target=(?<target>[a-z]+)", RegexOptions.CultureInvariant);

    public async Task<IsolationCanaryRead> ReadCanaryAsync(
        ProviderCredentials credentials,
        string resourceId,
        CancellationToken cancellationToken)
    {
        try
        {
            var session = CoolifyApiSupport.ParseSession(credentials);
            var uuid = resourceId.Trim();

            var database = await ReadResourceAsync(session, $"databases/{uuid}", cancellationToken);
            if (database.Status == HttpStatusCode.OK && database.Body is { } db)
            {
                return CanaryFrom(uuid, db, DatabasePort(ReadTaskString(db, "database_type")), "database");
            }

            if (database.Status != HttpStatusCode.NotFound)
            {
                return new IsolationCanaryRead(LiveReadState.CouldNotRead,
                    $"Coolify answered {(int)database.Status} when asked for the resource.", null);
            }

            var application = await ReadResourceAsync(session, $"applications/{uuid}", cancellationToken);
            if (application.Status == HttpStatusCode.OK && application.Body is { } app)
            {
                return CanaryFrom(uuid, app, FirstExposedPort(ReadTaskString(app, "ports_exposes")), "app");
            }

            return application.Status == HttpStatusCode.NotFound
                ? new IsolationCanaryRead(LiveReadState.NotFound, "Coolify has no database or app with that id.", null)
                : new IsolationCanaryRead(LiveReadState.CouldNotRead,
                    $"Coolify answered {(int)application.Status} when asked for the resource.", null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new IsolationCanaryRead(LiveReadState.CouldNotRead,
                $"DeployAt could not reach Coolify ({ex.GetType().Name}).", null);
        }
    }

    public async Task<IsolationProbeResult> ProbeAsync(
        ProviderCredentials credentials,
        string sourceApplicationId,
        IsolationCanary canary,
        CancellationToken cancellationToken)
    {
        // The host and port are written into a shell command; anything but a plain container name is
        // refused before a single write rather than quoted and hoped about.
        if (!SafeHost.IsMatch(canary.Host ?? string.Empty) || canary.Port is < 1 or > 65535)
        {
            return new IsolationProbeResult(IsolationProbeOutcome.CouldNotRun,
                "the resource to aim at has a name or port DeployAt will not put into a command");
        }

        CoolifyApiSupport.CoolifySession session;
        try
        {
            session = CoolifyApiSupport.ParseSession(credentials);
            var (tasks, failure) = await ListScheduledTasksAsync(session, sourceApplicationId, cancellationToken);
            if (tasks is null)
            {
                return new IsolationProbeResult(IsolationProbeOutcome.CouldNotRun,
                    $"could not read the app's scheduled tasks ({failure})");
            }

            foreach (var leftover in tasks.Where(t => t.Name == IsolationProbeTaskName))
            {
                await SendTaskWriteAsync(HttpMethod.Delete, session,
                    $"applications/{sourceApplicationId}/scheduled-tasks/{leftover.Uuid}", null, cancellationToken);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new IsolationProbeResult(IsolationProbeOutcome.CouldNotRun,
                $"could not reach Coolify ({ex.GetType().Name})");
        }

        string? taskUuid = null;
        string? cleanupFailure = null;
        IsolationProbeResult result;
        try
        {
            (taskUuid, var createFailure) = await CreateProbeTaskAsync(
                session, sourceApplicationId, IsolationProbeCommand(canary), cancellationToken);
            result = taskUuid is null
                ? new IsolationProbeResult(IsolationProbeOutcome.CouldNotRun,
                    $"Coolify would not create the probe task ({createFailure})")
                : await ExecuteAndReadAsync(session, sourceApplicationId, taskUuid, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Isolation probe failed on application {App}", sourceApplicationId);
            result = new IsolationProbeResult(IsolationProbeOutcome.CouldNotRun,
                $"could not reach Coolify ({ex.GetType().Name})");
        }
        finally
        {
            // Removed whatever happened, including a cancelled sweep: the task lives in a tenant's app.
            if (taskUuid is not null)
            {
                cleanupFailure = await RemoveProbeTaskAsync(session, sourceApplicationId, taskUuid);
            }
        }

        return cleanupFailure is null ? result : result with { CleanupFailure = cleanupFailure };
    }

    /// <summary>
    /// The command run in the tenant's container. POSIX sh, no single quotes (Coolify wraps the command for
    /// its own shell), stderr discarded so a tool's error text — which can quote the host — never reaches
    /// the output. Tries <c>nc</c>, then bash's <c>/dev/tcp</c>; prints <c>notool</c> when neither exists.
    /// </summary>
    internal static string IsolationProbeCommand(IsolationCanary canary) =>
        "p() { h=$1; q=$2; " +
        "if command -v getent >/dev/null 2>&1 && ! getent hosts \"$h\" >/dev/null 2>&1; then echo unresolved; return; fi; " +
        "if command -v nc >/dev/null 2>&1; then if nc -z -w 3 \"$h\" \"$q\" >/dev/null 2>&1; then echo connected; else echo unreached; fi; return; fi; " +
        "if command -v bash >/dev/null 2>&1; then if timeout 3 bash -c \"exec 3<>/dev/tcp/$h/$q\" >/dev/null 2>&1; then echo connected; else echo unreached; fi; return; fi; " +
        "echo notool; }; " +
        $"echo \"{IsolationMarker} control=$(p {IsolationControlHost} {IsolationControlPort}) target=$(p {canary.Host} {canary.Port})\"";

    /// <summary>Reads the marker line; anything else is "could not run", never a pass.</summary>
    internal static IsolationProbeResult InterpretIsolationOutput(string? output, string? status)
    {
        var match = MarkerLine.Match(output ?? string.Empty);
        if (!match.Success)
        {
            return new IsolationProbeResult(IsolationProbeOutcome.CouldNotRun,
                $"the command did not run in the app's container (Coolify recorded the run as \"{status ?? "unknown"}\")");
        }

        var control = match.Groups["control"].Value;
        var target = match.Groups["target"].Value;

        if (control == "notool")
        {
            return new IsolationProbeResult(IsolationProbeOutcome.CouldNotRun,
                "the app's container has no tool to open a connection with (nc or bash)");
        }

        if (control != "connected")
        {
            return new IsolationProbeResult(IsolationProbeOutcome.CouldNotRun,
                "the probe could not reach DeployAt's own proxy from the app's container, so a failed attempt would prove nothing");
        }

        return target switch
        {
            "connected" => new IsolationProbeResult(IsolationProbeOutcome.Reached, "connected"),
            "unresolved" or "unreached" => new IsolationProbeResult(IsolationProbeOutcome.NotReached, target),
            _ => new IsolationProbeResult(IsolationProbeOutcome.CouldNotRun, $"the probe answered \"{target}\"")
        };
    }

    private async Task<(string? Uuid, string Failure)> CreateProbeTaskAsync(
        CoolifyApiSupport.CoolifySession session,
        string applicationId,
        string command,
        CancellationToken cancellationToken)
    {
        using var request = CreateRequest(HttpMethod.Post, session, $"applications/{applicationId}/scheduled-tasks");
        request.Content = JsonContent.Create(new Dictionary<string, object?>
        {
            ["name"] = IsolationProbeTaskName,
            ["command"] = command,
            ["frequency"] = IsolationProbeFrequency,
            ["timeout"] = IsolationProbeTimeoutSeconds,
            ["use_shell"] = true,
            ["enabled"] = true
        });

        using var response = await _httpClient.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            return (null, $"Coolify answered {(int)response.StatusCode}: " +
                          (CoolifyApiSupport.ParseErrorMessage(body) ?? "no detail"));
        }

        if (ReadUuid(body) is { } uuid)
        {
            return (uuid, string.Empty);
        }

        // The create answered without the uuid: find it by name rather than leave a task nothing removes.
        var (tasks, failure) = await ListScheduledTasksAsync(session, applicationId, cancellationToken);
        var created = tasks?.FirstOrDefault(t => t.Name == IsolationProbeTaskName);
        return created is null
            ? (null, tasks is null ? failure : "the created task could not be found")
            : (created.Uuid, string.Empty);
    }

    private async Task<IsolationProbeResult> ExecuteAndReadAsync(
        CoolifyApiSupport.CoolifySession session,
        string applicationId,
        string taskUuid,
        CancellationToken cancellationToken)
    {
        var taskPath = $"applications/{applicationId}/scheduled-tasks/{taskUuid}";
        var executeFailure = await SendTaskWriteAsync(HttpMethod.Post, session, $"{taskPath}/execute", null, cancellationToken);
        if (executeFailure is not null)
        {
            return new IsolationProbeResult(IsolationProbeOutcome.CouldNotRun,
                $"Coolify would not run the probe ({executeFailure}); running a task on demand needs Coolify 4.3 or later");
        }

        for (var poll = 0; poll < Math.Max(1, IsolationProbeMaxPolls); poll++)
        {
            if (poll > 0 && IsolationProbePollInterval > TimeSpan.Zero)
            {
                await Task.Delay(IsolationProbePollInterval, cancellationToken);
            }

            using var request = CreateRequest(HttpMethod.Get, session, $"{taskPath}/executions");
            using var response = await _httpClient.SendAsync(request, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                continue;
            }

            var finished = ReadTaskArray(body)?
                .Select(e => (Status: ReadTaskString(e, "status"), Message: ReadTaskString(e, "message")))
                .FirstOrDefault(e => e.Status is not null && !IsStillRunning(e.Status));
            if (finished is { Status: not null } run)
            {
                return InterpretIsolationOutput(run.Message, run.Status);
            }
        }

        return new IsolationProbeResult(IsolationProbeOutcome.CouldNotRun,
            "Coolify did not report the probe as finished in time");
    }

    /// <summary>Null when removed; otherwise why not. Uses no caller token: cleanup runs even when the sweep is stopping.</summary>
    private async Task<string?> RemoveProbeTaskAsync(
        CoolifyApiSupport.CoolifySession session, string applicationId, string taskUuid)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var failure = await SendTaskWriteAsync(HttpMethod.Delete, session,
                $"applications/{applicationId}/scheduled-tasks/{taskUuid}", null, timeout.Token);
            if (failure is not null)
            {
                _logger.LogWarning("Isolation probe task {Task} on {App} was not removed: {Failure}",
                    taskUuid, applicationId, failure);
            }

            return failure;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Isolation probe task {Task} on {App} was not removed", taskUuid, applicationId);
            return $"could not reach Coolify ({ex.GetType().Name})";
        }
    }

    private static bool IsStillRunning(string status) =>
        status.Equals("running", StringComparison.OrdinalIgnoreCase) ||
        status.Equals("queued", StringComparison.OrdinalIgnoreCase) ||
        status.Equals("pending", StringComparison.OrdinalIgnoreCase);

    private async Task<(HttpStatusCode Status, JsonElement? Body)> ReadResourceAsync(
        CoolifyApiSupport.CoolifySession session, string path, CancellationToken cancellationToken)
    {
        using var request = CreateRequest(HttpMethod.Get, session, path);
        using var response = await _httpClient.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            return (response.StatusCode, null);
        }

        var text = await response.Content.ReadAsStringAsync(cancellationToken);
        try
        {
            using var document = JsonDocument.Parse(text);
            return document.RootElement.ValueKind == JsonValueKind.Object
                ? (HttpStatusCode.OK, document.RootElement.Clone())
                : (HttpStatusCode.UnprocessableEntity, null);
        }
        catch (JsonException)
        {
            return (HttpStatusCode.UnprocessableEntity, null);
        }
    }

    /// <summary>
    /// Only a running resource is a canary: Docker drops a stopped container's name from its network, so
    /// "did not resolve" would pass for the wrong reason.
    /// </summary>
    private static IsolationCanaryRead CanaryFrom(string uuid, JsonElement resource, int? port, string kind)
    {
        var server = ServerOf(resource);
        var status = ReadTaskString(resource, "status") ?? string.Empty;
        if (!status.StartsWith("running", StringComparison.OrdinalIgnoreCase))
        {
            return new IsolationCanaryRead(LiveReadState.Found, $"the {kind} is not running", null, server);
        }

        return port is null
            ? new IsolationCanaryRead(LiveReadState.Found, $"the {kind}'s port is not known", null, server)
            : new IsolationCanaryRead(LiveReadState.Found, null, new IsolationCanary(uuid, port.Value), server);
    }

    /// <summary>
    /// <c>destination.server.uuid</c>, the same (live-unverified) nesting the application read uses; null
    /// when absent, never filled from a server list.
    /// </summary>
    private static string? ServerOf(JsonElement resource) =>
        resource.ValueKind == JsonValueKind.Object &&
        resource.TryGetProperty("destination", out var destination) && destination.ValueKind == JsonValueKind.Object &&
        destination.TryGetProperty("server", out var server) && server.ValueKind == JsonValueKind.Object
            ? ReadTaskString(server, "uuid")
            : null;

    private static int? DatabasePort(string? databaseType) => databaseType?.ToLowerInvariant() switch
    {
        "standalone-postgresql" => 5432,
        "standalone-redis" or "standalone-keydb" or "standalone-dragonfly" => 6379,
        "standalone-mysql" or "standalone-mariadb" => 3306,
        "standalone-mongodb" => 27017,
        "standalone-clickhouse" => 9000,
        _ => null
    };

    private static int? FirstExposedPort(string? portsExposes)
    {
        var first = portsExposes?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault();
        return int.TryParse(first, out var port) && port is > 0 and < 65536 ? port : null;
    }

    private static string? ReadUuid(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "null" : body);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var data) &&
                data.ValueKind == JsonValueKind.Object)
            {
                root = data;
            }

            return root.ValueKind == JsonValueKind.Object ? ReadTaskString(root, "uuid") : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
