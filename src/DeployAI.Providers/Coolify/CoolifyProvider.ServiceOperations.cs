using System.Net.Http.Json;
using System.Text.Json;
using DeployAI.Core.Exceptions;
using DeployAI.Core.Providers;

namespace DeployAI.Providers.Coolify;

public sealed partial class CoolifyProvider : IProviderServiceOperations, IProviderLifecycleOperations, IProviderRuntimeLogs
{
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

        return status.Trim().ToLowerInvariant() switch
        {
            "running" or "started" or "active" or "finished" => "running",
            "exited" or "stopped" or "failed" or "error" => "failed",
            "building" or "deploying" or "in_progress" or "queued" => "deploying",
            _ => string.IsNullOrWhiteSpace(deployUrl) ? "unknown" : "running"
        };
    }
}
