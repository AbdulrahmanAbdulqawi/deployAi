using Microsoft.Extensions.Logging;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DeployAI.Core.Exceptions;
using DeployAI.Core.Providers;

namespace DeployAI.Providers.Coolify;

/// <summary>
/// Destinations (Docker networks) on a Coolify server, for one network per user on DeployAt's shared
/// server (plan item 6.2). <c>GET/POST /servers/{uuid}/destinations</c> per docs/research/coolify-api.md
/// §2.8 (v4.2); neither the list's shape nor the create's response is yet confirmed on a live instance,
/// so both are read tolerantly and an unexpected answer is "could not check", never "there is none".
/// </summary>
public sealed partial class CoolifyProvider : IProviderNetworkDestinations
{
    public async Task<ProviderDestination> EnsureDestinationAsync(
        ProviderCredentials credentials,
        string serverId,
        string networkName,
        CancellationToken cancellationToken)
    {
        var session = CoolifyApiSupport.ParseSession(credentials);
        var server = serverId.Trim();
        var network = networkName.Trim();

        var existing = await FindDestinationAsync(session, server, network, cancellationToken);
        if (existing is not null)
        {
            return new ProviderDestination(existing, network, Created: false);
        }

        HttpStatusCode status;
        string body;
        using (var request = CreateRequest(HttpMethod.Post, session, $"servers/{Uri.EscapeDataString(server)}/destinations"))
        {
            // standalone, never swarm: Coolify's Swarm support is deprecated and new teams cannot enable it.
            request.Content = JsonContent.Create(new Dictionary<string, object?>
            {
                ["network"] = network,
                ["name"] = network,
                ["type"] = "standalone",
            });
            using var response = await _httpClient.SendAsync(request, cancellationToken);
            status = response.StatusCode;
            body = await response.Content.ReadAsStringAsync(cancellationToken);
        }

        var succeeded = (int)status is >= 200 and <= 299;
        if (succeeded && ReadUuid(body) is { } created)
        {
            return new ProviderDestination(created, network, Created: true);
        }

        // Coolify refuses a network name that exists. Two first deploys of one user at once both found
        // none and both asked; the one refused takes the other's rather than failing its deploy. A 2xx
        // with no uuid is read back the same way. Either way it is adopted by name, not proven made by this
        // call, so Created is false (review of 6.2).
        var after = await FindDestinationAsync(session, server, network, cancellationToken);
        if (after is not null)
        {
            return new ProviderDestination(after, network, Created: false);
        }

        throw new DeployAIException(
            ProviderDestinationErrorCodes.Unavailable,
            CoolifyApiSupport.ParseErrorMessage(body) is { } message
                ? $"Coolify would not make the network {network}: {message}"
                : $"Coolify answered {(int)status} when asked to make the network {network}.");
    }

    public async Task<ApplicationDestinationRead> ReadApplicationDestinationAsync(
        ProviderCredentials credentials,
        string applicationId,
        CancellationToken cancellationToken)
    {
        var session = CoolifyApiSupport.ParseSession(credentials);
        HttpStatusCode status;
        string body;
        try
        {
            using var request = CreateRequest(HttpMethod.Get, session, $"applications/{Uri.EscapeDataString(applicationId.Trim())}");
            using var response = await _httpClient.SendAsync(request, cancellationToken);
            status = response.StatusCode;
            body = await response.Content.ReadAsStringAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return new ApplicationDestinationRead(LiveReadState.CouldNotRead, null, $"Coolify could not be reached ({ex.GetType().Name}).");
        }

        if (status == HttpStatusCode.NotFound)
        {
            return new ApplicationDestinationRead(LiveReadState.NotFound, null, "Coolify has no such application.");
        }

        if ((int)status is < 200 or > 299)
        {
            return new ApplicationDestinationRead(LiveReadState.CouldNotRead, null, $"Coolify answered {(int)status}.");
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return new ApplicationDestinationRead(LiveReadState.CouldNotRead, null, "Coolify described the application in a form DeployAt could not read.");
            }

            var live = LiveApplicationPayload.From(document.RootElement);
            return live.DestinationUuid is null
                ? new ApplicationDestinationRead(LiveReadState.Found, null, "Coolify did not say which network the application is on.", live.ServerUuid)
                : new ApplicationDestinationRead(LiveReadState.Found, live.DestinationUuid, null, live.ServerUuid);
        }
        catch (JsonException)
        {
            return new ApplicationDestinationRead(LiveReadState.CouldNotRead, null, "Coolify described the application in a form DeployAt could not read.");
        }
    }

    /// <summary>
    /// The destination of the existing resource a new one is created beside, on DeployAt's shared Coolify:
    /// the nested <c>destination.uuid</c> when Coolify sent it, else its <c>destination_id</c> looked up in
    /// <c>GET servers/{uuid}/destinations</c> of the server it runs on.
    /// Refuses the create when neither answers. On a Coolify the user brought it returns <paramref name="knownUuid"/> unchanged.
    /// </summary>
    /// <remarks>
    /// The nesting is unverified live. When it was missing, the create fell back to the user's own network,
    /// and for an app made before 6.2 (still on <c>coolify</c>) that put its new database, worker or preview
    /// copy where the app can never reach it by name: the app breaks, silently (review of 6.2).
    /// </remarks>
    private async Task<string?> DestinationBesideAsync(
        CoolifyApiSupport.CoolifySession session,
        string? knownUuid,
        long? destinationId,
        string? serverUuid,
        string what,
        CancellationToken cancellationToken)
    {
        if (!session.Shared || !string.IsNullOrWhiteSpace(knownUuid))
        {
            return string.IsNullOrWhiteSpace(knownUuid) ? null : knownUuid.Trim();
        }

        if (destinationId is { } id && !string.IsNullOrWhiteSpace(serverUuid))
        {
            try
            {
                using var request = CreateRequest(HttpMethod.Get, session, $"servers/{Uri.EscapeDataString(serverUuid.Trim())}/destinations");
                using var response = await _httpClient.SendAsync(request, cancellationToken);
                if (response.IsSuccessStatusCode)
                {
                    using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
                    foreach (var destination in DestinationObjects(document.RootElement))
                    {
                        if (ReadLong(destination, "id") == id &&
                            destination.TryGetProperty("uuid", out var uuid) &&
                            uuid.ValueKind == JsonValueKind.String &&
                            !string.IsNullOrWhiteSpace(uuid.GetString()))
                        {
                            return uuid.GetString()!.Trim();
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException ||
                                       (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))
            {
                // Falls through to the refusal: could not look is not "use the user's own network".
            }
        }

        throw new DeployAIException(
            ProviderDestinationErrorCodes.SiblingUnknown,
            $"DeployAt could not tell which private network your app is on, so it did not create {what}: anywhere else, " +
            "your app could not reach it. Nothing was changed; try again in a few minutes.");
    }

    private static long? ReadLong(JsonElement item, string property) =>
        item.TryGetProperty(property, out var value)
            ? value.ValueKind switch
            {
                JsonValueKind.Number when value.TryGetInt64(out var number) => number,
                JsonValueKind.String when long.TryParse(value.GetString(), out var parsed) => parsed,
                _ => null,
            }
            : null;

    /// <summary>The uuid of the destination on <paramref name="server"/> whose network is <paramref name="network"/>; null when the server lists none. Throws when the list cannot be read.</summary>
    private async Task<string?> FindDestinationAsync(
        CoolifyApiSupport.CoolifySession session,
        string server,
        string network,
        CancellationToken cancellationToken)
    {
        using var request = CreateRequest(HttpMethod.Get, session, $"servers/{Uri.EscapeDataString(server)}/destinations");
        using var response = await _httpClient.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            // Not "none": creating on an unread list would make a second network per failed read.
            throw new DeployAIException(
                ProviderDestinationErrorCodes.Unavailable,
                $"Coolify answered {(int)response.StatusCode} when DeployAt read the networks on its server.");
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            foreach (var destination in DestinationObjects(document.RootElement))
            {
                if (destination.TryGetProperty("network", out var name) &&
                    name.ValueKind == JsonValueKind.String &&
                    string.Equals(name.GetString(), network, StringComparison.Ordinal) &&
                    destination.TryGetProperty("uuid", out var uuid) &&
                    uuid.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(uuid.GetString()))
                {
                    return uuid.GetString()!.Trim();
                }
            }

            return null;
        }
        catch (JsonException)
        {
            throw new DeployAIException(
                ProviderDestinationErrorCodes.Unavailable,
                "Coolify listed the networks on its server in a form DeployAt could not read.");
        }
    }


    /// <summary>
    /// The destination an app on a Coolify the user brought goes on when none was chosen: none when the
    /// server has at most one network (Coolify places it itself), else Coolify's own default network.
    /// </summary>
    /// <remarks>
    /// The notes test app, 2026-12-15: the server also carried a DeployAt per-user network, so it had two,
    /// and Coolify refused the create: "Server has multiple destinations and you do not set destination_uuid".
    /// A DeployAt tenant network is never picked here. With several and no default, nothing is created and
    /// the networks are named, rather than guessing one an app's database may not be on.
    /// </remarks>
    private async Task<string?> DefaultDestinationAsync(
        CoolifyApiSupport.CoolifySession session,
        string serverUuid,
        CancellationToken cancellationToken)
    {
        // A list that cannot be read sends none, as before this read existed: Coolify then places the app
        // itself or refuses with its own reason, and never puts it on a network DeployAt guessed.
        List<(string Uuid, string Network)> found = [];
        try
        {
            using var request = CreateRequest(HttpMethod.Get, session, $"servers/{Uri.EscapeDataString(serverUuid)}/destinations");
            using var response = await _httpClient.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            foreach (var destination in DestinationObjects(document.RootElement))
            {
                if (destination.TryGetProperty("uuid", out var uuid) && uuid.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(uuid.GetString()))
                {
                    var network = destination.TryGetProperty("network", out var name) && name.ValueKind == JsonValueKind.String
                        ? name.GetString() ?? ""
                        : "";
                    found.Add((uuid.GetString()!.Trim(), network));
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogInformation(ex, "Could not read the networks on Coolify server {Server}; creating without naming one.", serverUuid);
            return null;
        }

        if (found.Count <= 1)
        {
            return null;
        }

        var coolifyDefault = found.FirstOrDefault(d => string.Equals(d.Network, "coolify", StringComparison.Ordinal));
        if (coolifyDefault.Uuid is not null)
        {
            return coolifyDefault.Uuid;
        }

        var ownNetworks = found.Where(d => !d.Network.StartsWith("deployat-", StringComparison.Ordinal)).ToList();
        if (ownNetworks.Count == 1)
        {
            return ownNetworks[0].Uuid;
        }

        throw new DeployAIException(
            "coolify_destination_ambiguous",
            "Your Coolify server has more than one network and none is Coolify's default, so DeployAt did not create anything. " +
            "Networks: " + string.Join(", ", found.Select(d => string.IsNullOrEmpty(d.Network) ? d.Uuid : d.Network)) + ".");
    }
    /// <summary>
    /// Every destination object in the list: a plain array, or an object holding arrays (Coolify keeps
    /// standalone and swarm destinations apart, and may answer with both).
    /// </summary>
    private static IEnumerable<JsonElement> DestinationObjects(JsonElement root)
    {
        var lists = root.ValueKind switch
        {
            JsonValueKind.Array => new List<JsonElement> { root },
            JsonValueKind.Object => root.EnumerateObject().Select(p => p.Value).Where(v => v.ValueKind == JsonValueKind.Array).ToList(),
            _ => new List<JsonElement>(),
        };

        return lists.SelectMany(list => list.EnumerateArray()).Where(item => item.ValueKind == JsonValueKind.Object);
    }
}
