using System.Net.Http.Json;
using DeployAI.Core.Providers;

namespace DeployAI.Providers.Coolify;

public sealed partial class CoolifyProvider : IProviderDockerfileTarget
{
    /// <summary>
    /// Sets (or with a null stage clears) the Dockerfile stage a Coolify application builds, through
    /// <c>dockerfile_target_build</c> (plan item 3.32).
    /// </summary>
    /// <remarks>
    /// The field arrived in Coolify v4.6, so the instance's version is read first and an older or
    /// unreadable one is sent nothing: an instance that silently dropped the field would go on
    /// building the web server as the worker and DeployAt would have reported it applied.
    /// </remarks>
    public async Task<DockerfileTargetResult> SetDockerfileTargetAsync(
        ProviderCredentials credentials,
        string providerProjectId,
        string? stage,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(providerProjectId))
        {
            return new DockerfileTargetResult(DockerfileTargetStatus.Failed, null,
                "This app has no Coolify application recorded against it yet.");
        }

        CoolifyApiSupport.CoolifySession session;
        try
        {
            session = CoolifyApiSupport.ParseSession(credentials);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new DockerfileTargetResult(DockerfileTargetStatus.Failed, null,
                $"The Coolify connection could not be read ({ex.GetType().Name}).");
        }

        var (version, versionReason) = await ReadInstanceVersionAsync(session, ct);
        if (version is null)
        {
            return new DockerfileTargetResult(DockerfileTargetStatus.CouldNotCheck, null,
                $"DeployAt could not tell which Coolify version this is ({versionReason}), so it did not ask Coolify to build one stage of the Dockerfile.");
        }

        var shown = version.ToString(3);
        if (version < CoolifyVersion.DockerfileTargetBuild)
        {
            return new DockerfileTargetResult(DockerfileTargetStatus.Unsupported, shown,
                $"Coolify {shown} cannot build a single stage of a Dockerfile (that arrived in v4.6), so DeployAt did not ask it to; update Coolify to build this app's own stage.");
        }

        var (ok, reason) = await PatchDockerfileTargetAsync(session, providerProjectId.Trim(), stage, ct);
        return ok
            ? new DockerfileTargetResult(DockerfileTargetStatus.Applied, shown, null)
            : new DockerfileTargetResult(DockerfileTargetStatus.Failed, shown, reason);
    }

    /// <summary>
    /// <c>GET version</c>. A non-2xx answer, an unreachable instance or a body that is not a version
    /// is a reason, never a guessed version.
    /// </summary>
    private async Task<(Version? Version, string? Reason)> ReadInstanceVersionAsync(
        CoolifyApiSupport.CoolifySession session,
        CancellationToken ct)
    {
        string body;
        try
        {
            using var request = CreateRequest(HttpMethod.Get, session, "version");
            using var response = await _httpClient.SendAsync(request, ct);
            body = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
            {
                return (null, $"Coolify answered {(int)response.StatusCode} when asked for its version");
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return (null, $"Coolify could not be reached ({ex.GetType().Name})");
        }

        return CoolifyVersion.TryParse(body, out var version)
            ? (version, null)
            : (null, "its answer was not a version number");
    }

    /// <summary>
    /// <c>PATCH applications/{uuid}</c> with only <c>dockerfile_target_build</c>; a null stage goes out
    /// as an explicit JSON null so Coolify clears the target rather than leaving it as it was.
    /// </summary>
    private async Task<(bool Ok, string? Reason)> PatchDockerfileTargetAsync(
        CoolifyApiSupport.CoolifySession session,
        string applicationUuid,
        string? stage,
        CancellationToken ct)
    {
        try
        {
            using var request = CreateRequest(HttpMethod.Patch, session, $"applications/{applicationUuid}");
            request.Content = JsonContent.Create(new Dictionary<string, object?>
            {
                ["dockerfile_target_build"] = string.IsNullOrWhiteSpace(stage) ? null : stage.Trim()
            });
            using var response = await _httpClient.SendAsync(request, ct);
            if (response.IsSuccessStatusCode)
            {
                return (true, null);
            }

            var body = await response.Content.ReadAsStringAsync(ct);
            return (false, CoolifyApiSupport.ParseErrorMessage(body)
                ?? $"Coolify answered {(int)response.StatusCode} when asked to build one stage of the Dockerfile.");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return (false, $"DeployAt could not reach Coolify ({ex.GetType().Name}).");
        }
    }
}
