using System.Net.Http.Json;
using System.Text.Json;
using DeployAI.Core.Exceptions;
using DeployAI.Core.Providers;

namespace DeployAI.Providers.Coolify;

public sealed partial class CoolifyProvider : IProviderServiceOperations, IProviderLifecycleOperations, IProviderRuntimeLogs, IProviderContainerHealth
{
    /// <summary>
    /// Reads <c>GET applications/{uuid}</c>'s status and restart fields (plan item 4.35). The restart
    /// fields arrived in v4.0.0-beta.443, <c>max_restart_count</c> in v4.2.0 and
    /// <c>restart_limit_reached</c> in v4.4.0; each is null here when this instance does not send it.
    /// </summary>
    /// <remarks>
    /// Each field is read leniently (a number, a numeric string, a 0/1 boolean), unverified against a
    /// live instance's exact JSON types: one oddly typed field must cost that field, not the whole
    /// reading or the deploy.
    /// </remarks>
    public async Task<ContainerHealthReading> ReadContainerHealthAsync(
        ProviderCredentials credentials,
        string providerProjectId,
        CancellationToken cancellationToken)
    {
        var session = CoolifyApiSupport.ParseSession(credentials);
        using var request = CreateRequest(HttpMethod.Get, session, $"applications/{providerProjectId}");
        using var response = await _httpClient.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var message = CoolifyApiSupport.ParseErrorMessage(body);
            return ContainerHealthReading.Unreadable(
                $"Coolify answered {(int)response.StatusCode}" + (string.IsNullOrWhiteSpace(message) ? string.Empty : $": {message}"));
        }

        JsonElement root;
        try
        {
            using var document = JsonDocument.Parse(body);
            root = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return ContainerHealthReading.Unreadable("Coolify's answer was not JSON");
        }

        if (root.ValueKind != JsonValueKind.Object)
        {
            return ContainerHealthReading.Unreadable("Coolify's answer was not an application");
        }

        var status = HealthReadString(root, "status");
        var restartCount = HealthReadInt(root, "restart_count");
        bool? lastRestartWasCrash = restartCount is null
            ? null
            : string.Equals(HealthReadString(root, "last_restart_type"), "crash", StringComparison.OrdinalIgnoreCase);
        return new ContainerHealthReading(
            true,
            null,
            CoolifyContainerStatus.Parse(status),
            status,
            restartCount,
            lastRestartWasCrash,
            HealthReadDate(root, "last_restart_at"),
            HealthReadInt(root, "max_restart_count"),
            HealthReadBool(root, "restart_limit_reached"));
    }

    private static string? HealthReadString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static int? HealthReadInt(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetInt32(out var number) => number,
            JsonValueKind.String when int.TryParse(value.GetString(), System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out var parsed) => parsed,
            _ => null
        };
    }

    private static bool? HealthReadBool(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number when value.TryGetInt32(out var number) => number != 0,
            JsonValueKind.String => value.GetString()?.Trim().ToLowerInvariant() switch
            {
                "true" or "1" => true,
                "false" or "0" => false,
                _ => null
            },
            _ => null
        };
    }

    private static DateTimeOffset? HealthReadDate(JsonElement root, string name) =>
        HealthReadString(root, name) is { } text &&
        DateTimeOffset.TryParse(text, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed
            : null;

    /// <summary>
    /// Container stdout via <c>GET applications/{uuid}/logs</c> — Coolify runs
    /// <c>docker logs</c> server-side. On Coolify v4.4+ it lists containers with
    /// <c>docker ps -a</c>, so a stopped or crash-looped container is read; older instances
    /// answer "Application is not running" instead. Sends no <c>service_name</c>, so a compose
    /// app yields only whichever container Coolify lists first — see
    /// <c>docs/gaps/runtime-diagnostics.md</c>.
    /// </summary>
    public async Task<string> GetRuntimeLogsAsync(
        ProviderCredentials credentials,
        string providerProjectId,
        int lines,
        CancellationToken cancellationToken)
    {
        var session = CoolifyApiSupport.ParseSession(credentials);
        using var request = CreateRequest(
            HttpMethod.Get,
            session,
            $"applications/{providerProjectId}/logs?lines={Math.Clamp(lines, 1, 1000)}");
        var response = await _httpClient.SendAsync(request, cancellationToken);
        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            throw new DeployAIException(
                "coolify_api_error",
                CoolifyApiSupport.ParseErrorMessage(responseBody)
                    ?? $"Could not read the Coolify application logs ({(int)response.StatusCode}).");
        }

        try
        {
            using var document = JsonDocument.Parse(responseBody);
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("logs", out var logs) &&
                logs.ValueKind == JsonValueKind.String)
            {
                return logs.GetString() ?? string.Empty;
            }
        }
        catch (JsonException)
        {
            // Fall through — some versions return the raw text body.
        }

        return responseBody;
    }

    public Task StartApplicationAsync(
        ProviderCredentials credentials,
        string providerProjectId,
        CancellationToken cancellationToken) =>
        SendLifecycleActionAsync(credentials, providerProjectId, "start", cancellationToken);

    public Task StopApplicationAsync(
        ProviderCredentials credentials,
        string providerProjectId,
        CancellationToken cancellationToken) =>
        SendLifecycleActionAsync(credentials, providerProjectId, "stop", cancellationToken);

    public Task RestartApplicationAsync(
        ProviderCredentials credentials,
        string providerProjectId,
        CancellationToken cancellationToken) =>
        SendLifecycleActionAsync(credentials, providerProjectId, "restart", cancellationToken);

    private async Task SendLifecycleActionAsync(
        ProviderCredentials credentials,
        string providerProjectId,
        string action,
        CancellationToken cancellationToken)
    {
        var session = CoolifyApiSupport.ParseSession(credentials);
        using var request = CreateRequest(
            HttpMethod.Get,
            session,
            $"applications/{providerProjectId}/{action}");
        var response = await _httpClient.SendAsync(request, cancellationToken);
        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            throw new DeployAIException(
                "coolify_api_error",
                CoolifyApiSupport.ParseErrorMessage(responseBody)
                    ?? $"Could not {action} the Coolify application ({(int)response.StatusCode}).");
        }
    }

    public async Task<ProviderServiceStatus> GetServiceStatusAsync(
        ProviderCredentials credentials,
        string providerProjectId,
        CancellationToken cancellationToken)
    {
        var session = CoolifyApiSupport.ParseSession(credentials);
        var application = await TryGetApplicationAsync(session, providerProjectId, cancellationToken);
        if (application is null)
        {
            return new ProviderServiceStatus("unknown", null, null);
        }

        var deployUrl = NormalizeUrl(application.Fqdn);
        var status = MapApplicationStatus(application.Status, deployUrl);
        return new ProviderServiceStatus(status, deployUrl, null);
    }

    /// <summary>
    /// Triggers a Coolify redeploy using whatever config the application already has - callers that
    /// need to push updated build/port/directory config first should call
    /// <see cref="UpdateApplicationConfigAsync"/> before this.
    /// </summary>
    public async Task RedeployServiceAsync(
        ProviderCredentials credentials,
        string providerProjectId,
        CancellationToken cancellationToken)
    {
        var session = CoolifyApiSupport.ParseSession(credentials);
        using var request = CreateRequest(HttpMethod.Post, session, "deploy");
        request.Content = JsonContent.Create(new Dictionary<string, string> { ["uuid"] = providerProjectId });
        var response = await _httpClient.SendAsync(request, cancellationToken);
        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            throw new DeployAIException(
                "coolify_api_error",
                CoolifyApiSupport.ParseErrorMessage(responseBody)
                    ?? $"Coolify redeploy failed ({(int)response.StatusCode}).");
        }
    }

    public Task DeleteServiceAsync(
        ProviderCredentials credentials,
        string providerProjectId,
        CancellationToken cancellationToken) =>
        DeleteProjectAsync(credentials, providerProjectId, cancellationToken);

    // Coolify v4.3+ can roll back: POST applications/{uuid}/rollback {commit} redeploys a
    // retained image for a previously successful commit (docs/research/coolify-api.md §2.2).
    // DeployAI does not call it yet — that is Phase 4 of docs/14-hosting-platform-design.md,
    // which also needs a release record holding the commit, since providerDeploymentId here is
    // a Coolify deployment uuid, not a SHA. This comment used to say Coolify had no rollback
    // API at all; the message below said the same to users, and both were wrong.
    public Task RollbackDeploymentAsync(
        ProviderCredentials credentials,
        string providerDeploymentId,
        CancellationToken cancellationToken) =>
        throw new DeployAIException(
            "unsupported_provider",
            "DeployAI can't roll a Coolify app back to a previous deployment yet. Redeploy the " +
            "commit you want, or stop the app while you sort the problem out.");

    /// <summary>Maps Coolify's raw application status string to DeployAI's coarse status vocabulary (running/failed/deploying/not_deployed/unknown).</summary>
    private static string MapApplicationStatus(string? status, string? deployUrl)
    {
        if (string.IsNullOrWhiteSpace(status))
        {
            return string.IsNullOrWhiteSpace(deployUrl) ? "not_deployed" : "running";
        }

        // Coolify v4 sends "state:health"; the state decides (CoolifyContainerStatus). A restarting,
        // degraded or paused app is not serving, whatever its URL says.
        return CoolifyContainerStatus.StateOf(status) switch
        {
            "running" or "started" or "active" or "finished" => "running",
            "exited" or "stopped" or "failed" or "error" or "restarting" or "degraded" or "paused" => "failed",
            "building" or "deploying" or "in_progress" or "queued" or "starting" => "deploying",
            _ => string.IsNullOrWhiteSpace(deployUrl) ? "unknown" : "running"
        };
    }
}
