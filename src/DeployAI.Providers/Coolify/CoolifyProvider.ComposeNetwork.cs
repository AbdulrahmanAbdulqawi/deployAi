using System.Net.Http.Json;
using DeployAI.Core.Providers;

namespace DeployAI.Providers.Coolify;

/// <summary>
/// Turns on Coolify's <c>connect_to_docker_network</c> ("Connect to Predefined Network") for a compose app.
/// </summary>
/// <remarks>
/// Coolify gives every compose app a network named after its uuid and joins the server's network (the
/// destination, where DeployAt's databases are created) only when this setting is on
/// (docs/research/coolify-api.md, networking). It was off on every compose app DeployAt made, so none could
/// reach a database DeployAt provisioned for it. The cost, recorded rather than hidden: on the shared
/// network a compose service's name is also visible to the destination's other containers, so two compose
/// apps on one network that both name a service <c>db</c> can answer for each other.
/// </remarks>
public sealed partial class CoolifyProvider : IProviderComposeNetwork
{
    public async Task<string?> ConnectComposeToServerNetworkAsync(
        ProviderCredentials credentials,
        string providerProjectId,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(providerProjectId))
            return "this app has no Coolify application recorded against it yet";

        try
        {
            var session = CoolifyApiSupport.ParseSession(credentials);
            using var request = CreateRequest(HttpMethod.Patch, session, $"applications/{providerProjectId.Trim()}");
            request.Content = JsonContent.Create(new Dictionary<string, object?> { ["connect_to_docker_network"] = true });
            using var response = await _httpClient.SendAsync(request, ct);
            if (response.IsSuccessStatusCode)
                return null;

            var body = await response.Content.ReadAsStringAsync(ct);
            return CoolifyApiSupport.ParseErrorMessage(body) ?? $"Coolify answered {(int)response.StatusCode}";
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return $"Coolify could not be reached ({ex.GetType().Name})";
        }
    }
}
