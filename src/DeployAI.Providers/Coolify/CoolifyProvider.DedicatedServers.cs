using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DeployAI.Core.Exceptions;
using DeployAI.Core.Providers;

namespace DeployAI.Providers.Coolify;

/// <summary>
/// A dedicated server for one user through Coolify's built-in Hetzner integration (plan item 6.5,
/// docs/research/coolify-api.md §2.8 and §6). Coolify uploads the key, creates the VM and validates it;
/// DeployAt only asks, and then asks again whether it is usable yet.
/// </summary>
/// <remarks>
/// Unverified against a live Coolify: the <c>POST /servers/hetzner</c> response is read for <c>uuid</c>
/// only, and readiness from <c>is_usable</c> at the top level of <c>GET /servers/{uuid}</c> or under its
/// <c>settings</c>, since the spec puts it on <c>ServerSetting</c> and the endpoints have answered both ways.
/// </remarks>
public sealed partial class CoolifyProvider : IDedicatedServerProvisioning
{
    public async Task<DedicatedServerLookup> FindServerByNameAsync(
        ProviderCredentials credentials,
        string name,
        CancellationToken cancellationToken)
    {
        try
        {
            var session = CoolifyApiSupport.ParseSession(credentials);
            var servers = await ListCoolifyServersAsync(session, cancellationToken);
            var match = servers.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.Ordinal));
            return new DedicatedServerLookup(true, match?.Uuid,
                match is null ? $"Coolify lists no server named {name}." : $"Coolify already has {name} ({match.Uuid}).");
        }
        catch (Exception ex) when (ex is DeployAIException or HttpRequestException or JsonException or NotSupportedException
                                   or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            // Never "there is none": the step after that answer is buying a server.
            return new DedicatedServerLookup(false, null, $"DeployAt could not list Coolify's servers ({ex.GetType().Name}).");
        }
    }

    public async Task<DedicatedServerCreateResult> CreateHetznerServerAsync(
        ProviderCredentials credentials,
        DedicatedServerRequest request,
        CancellationToken cancellationToken)
    {
        CoolifyApiSupport.CoolifySession session;
        try
        {
            session = CoolifyApiSupport.ParseSession(credentials);
        }
        catch (DeployAIException)
        {
            return new DedicatedServerCreateResult(DedicatedServerCreateOutcome.Refused, null, "The Coolify connection is missing its URL or token.");
        }

        var body = new Dictionary<string, object?>
        {
            ["cloud_provider_token_uuid"] = request.CloudProviderTokenUuid,
            ["location"] = request.Location,
            ["server_type"] = request.ServerType,
            ["image"] = request.ImageId,
            ["private_key_uuid"] = request.PrivateKeyUuid,
            ["name"] = request.Name,
            ["enable_ipv4"] = true,
            ["enable_ipv6"] = true,
            ["cloud_init_script"] = request.CloudInitScript,
            // Coolify validates the server and installs Docker as soon as it exists; without it the server
            // would wait for someone to press Validate in Coolify's UI.
            ["instant_validate"] = true,
        };
        if (request.FirewallIds.Count > 0)
        {
            body["hetzner_firewall_ids"] = request.FirewallIds;
        }

        try
        {
            using var create = CreateRequest(HttpMethod.Post, session, "servers/hetzner");
            create.Content = JsonContent.Create(body);
            using var response = await _httpClient.SendAsync(create, cancellationToken);
            var text = await response.Content.ReadAsStringAsync(cancellationToken);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                return new DedicatedServerCreateResult(DedicatedServerCreateOutcome.Refused, null,
                    $"Coolify refused the operator token ({(int)response.StatusCode}); it needs the write and deploy abilities to create servers.");
            }

            if ((int)response.StatusCode is >= 400 and < 500)
            {
                // 404 here is a cloud token or key uuid Coolify does not have; 422 names the field.
                return new DedicatedServerCreateResult(DedicatedServerCreateOutcome.Refused, null,
                    $"Coolify refused to create the server ({(int)response.StatusCode}): {CoolifyApiSupport.ParseErrorMessage(text) ?? "no reason given"}.");
            }

            if (!response.IsSuccessStatusCode)
            {
                return new DedicatedServerCreateResult(DedicatedServerCreateOutcome.Unreachable, null,
                    $"Coolify answered {(int)response.StatusCode} to the server create; the server may or may not exist.");
            }

            var uuid = TryReadString(text, "uuid");
            return string.IsNullOrWhiteSpace(uuid)
                ? new DedicatedServerCreateResult(DedicatedServerCreateOutcome.Unreachable, null,
                    "Coolify accepted the server create but named no server; the next run looks it up by name.")
                : new DedicatedServerCreateResult(DedicatedServerCreateOutcome.Created, uuid, $"Coolify created server {uuid}.");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return new DedicatedServerCreateResult(DedicatedServerCreateOutcome.Unreachable, null,
                $"DeployAt lost Coolify during the server create ({ex.GetType().Name}); the server may or may not exist.");
        }
    }

    public async Task<DedicatedServerCheck> CheckServerAsync(
        ProviderCredentials credentials,
        string serverUuid,
        CancellationToken cancellationToken)
    {
        try
        {
            var session = CoolifyApiSupport.ParseSession(credentials);
            using var request = CreateRequest(HttpMethod.Get, session, $"servers/{serverUuid}");
            using var response = await _httpClient.SendAsync(request, cancellationToken);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return new DedicatedServerCheck(DedicatedServerReadiness.Missing, $"Coolify has no server {serverUuid}.");
            }

            if (!response.IsSuccessStatusCode)
            {
                return new DedicatedServerCheck(DedicatedServerReadiness.Unreachable, $"Coolify answered {(int)response.StatusCode} about server {serverUuid}.");
            }

            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            var usable = ReadFlag(document.RootElement, "is_usable");
            var reachable = ReadFlag(document.RootElement, "is_reachable");
            return usable == true
                ? new DedicatedServerCheck(DedicatedServerReadiness.Usable, $"Coolify validated server {serverUuid}.")
                : new DedicatedServerCheck(DedicatedServerReadiness.NotYet,
                    reachable == true
                        ? $"Coolify reaches server {serverUuid} and is still installing it."
                        : $"Coolify cannot reach server {serverUuid} yet.");
        }
        catch (Exception ex) when (ex is DeployAIException or HttpRequestException or JsonException
                                   or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return new DedicatedServerCheck(DedicatedServerReadiness.Unreachable, $"DeployAt could not ask Coolify about server {serverUuid} ({ex.GetType().Name}).");
        }
    }

    private static bool? ReadFlag(JsonElement server, string name)
    {
        if (server.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (server.TryGetProperty(name, out var top) && top.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            return top.GetBoolean();
        }

        return server.TryGetProperty("settings", out var settings) &&
               settings.ValueKind == JsonValueKind.Object &&
               settings.TryGetProperty(name, out var nested) &&
               nested.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? nested.GetBoolean()
            : null;
    }

    private static string? TryReadString(string json, string name)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                   document.RootElement.TryGetProperty(name, out var value) &&
                   value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
