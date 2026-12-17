using System.Net;
using System.Net.Http.Json;
using DeployAI.Core.Exceptions;
using DeployAI.Core.Providers;
using Microsoft.Extensions.Logging;

namespace DeployAI.Providers.Coolify;

public sealed partial class CoolifyProvider : IProviderWriteAccessProbe
{
    /// <summary>The prefix of every probe project, so an operator who finds one left behind knows what made it.</summary>
    public const string WriteCheckProjectPrefix = "deployat-write-check-";

    /// <summary>
    /// Creates a project named <c>deployat-write-check-&lt;8 hex&gt;</c> and deletes it again: the same
    /// <c>POST /projects</c> a first deploy makes, so a token that passes here does not fail there.
    /// </summary>
    /// <remarks>
    /// A project rather than an application: it needs no server, repository or build, it has no
    /// domain and runs nothing, so a probe left behind costs an empty folder in Coolify's UI. Each
    /// refused write counts toward Coolify's per-token failed-request lockout (30 a minute,
    /// docs/research/coolify-api.md §2.9), which is why callers cache the answer rather than probing
    /// per request.
    /// </remarks>
    public async Task<WriteAccessProbeResult> ProveWriteAccessAsync(
        ProviderCredentials credentials,
        CancellationToken cancellationToken)
    {
        var name = WriteCheckProjectPrefix + Guid.NewGuid().ToString("N")[..8];
        CoolifyApiSupport.CoolifySession session;
        try
        {
            session = CoolifyApiSupport.ParseSession(credentials);
        }
        catch (DeployAIException)
        {
            return new WriteAccessProbeResult(WriteAccessOutcome.Rejected, "The Coolify connection is missing its URL or token.");
        }

        string? uuid;
        try
        {
            using var create = CreateRequest(HttpMethod.Post, session, "projects");
            create.Content = JsonContent.Create(new
            {
                name,
                description = "Created by DeployAt to prove its token can write, and deleted straight away. Safe to delete."
            });
            using var response = await _httpClient.SendAsync(create, cancellationToken);
            switch (response.StatusCode)
            {
                case HttpStatusCode.Unauthorized:
                    return new WriteAccessProbeResult(WriteAccessOutcome.Rejected,
                        "Coolify did not accept the token (401): it is revoked, expired or mistyped.");
                case HttpStatusCode.Forbidden:
                    return new WriteAccessProbeResult(WriteAccessOutcome.ReadOnly,
                        "Coolify accepted the token but refused to create a project (403): the token is read-only. " +
                        "Give it the write ability in Coolify (Keys & Tokens).");
            }

            if (!response.IsSuccessStatusCode)
            {
                return new WriteAccessProbeResult(WriteAccessOutcome.Unreachable,
                    $"Coolify answered {(int)response.StatusCode} when asked to create a project, which says nothing about the token.");
            }

            uuid = (await response.Content.ReadFromJsonAsync<CoolifyUuidResponse>(cancellationToken))?.Uuid;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Text.Json.JsonException
                                   && !cancellationToken.IsCancellationRequested)
        {
            // The exception's own message can name internal hosts; the type is enough to say "not reached".
            return new WriteAccessProbeResult(WriteAccessOutcome.Unreachable, $"DeployAt could not reach Coolify ({ex.GetType().Name}).");
        }

        if (string.IsNullOrWhiteSpace(uuid))
        {
            return new WriteAccessProbeResult(WriteAccessOutcome.Writable,
                $"Coolify created the check project but returned no id, so it could not be deleted.", name);
        }

        try
        {
            using var delete = CreateRequest(HttpMethod.Delete, session, $"projects/{uuid}");
            using var deleted = await _httpClient.SendAsync(delete, cancellationToken);
            if (deleted.IsSuccessStatusCode)
            {
                return new WriteAccessProbeResult(WriteAccessOutcome.Writable, "Coolify accepted a write and its removal.");
            }

            _logger.LogWarning(
                "The Coolify write check created project {Name} ({Uuid}) but could not delete it ({Status}); delete it in Coolify.",
                name, uuid, (int)deleted.StatusCode);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(
                "The Coolify write check created project {Name} ({Uuid}) but could not reach Coolify to delete it ({Error}).",
                name, uuid, ex.GetType().Name);
        }

        return new WriteAccessProbeResult(WriteAccessOutcome.Writable,
            $"Coolify accepted a write, but the check project {name} could not be deleted; delete it in Coolify.", name);
    }
}
