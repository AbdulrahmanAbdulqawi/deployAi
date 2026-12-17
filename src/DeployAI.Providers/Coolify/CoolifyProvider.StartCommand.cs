using System.Text.Json;
using DeployAI.Core.Providers;

namespace DeployAI.Providers.Coolify;

public sealed partial class CoolifyProvider : IProviderApplicationStartCommand
{
    /// <summary>
    /// Reads the <c>start_command</c> a Coolify application holds (plan item 2.22).
    /// </summary>
    /// <remarks>
    /// Every way of not getting an answer -- a non-2xx, a connection that never opened, a body that is
    /// not an application -- is <c>Read = false</c> with the reason, never "holds none". Deliberately not
    /// built on <c>TryGetApplicationAsync</c>, which returns null for every failure.
    /// </remarks>
    public async Task<ProviderStartCommandRead> GetStartCommandAsync(
        ProviderCredentials credentials,
        string providerProjectId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(providerProjectId))
        {
            return new ProviderStartCommandRead(false, null, "this app has no Coolify application recorded against it yet.");
        }

        HttpResponseMessage response;
        string body;
        try
        {
            var session = CoolifyApiSupport.ParseSession(credentials);
            using var request = CreateRequest(HttpMethod.Get, session, $"applications/{providerProjectId}");
            response = await _httpClient.SendAsync(request, cancellationToken);
            body = await response.Content.ReadAsStringAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new ProviderStartCommandRead(false, null, $"DeployAt could not reach Coolify ({ex.GetType().Name}).");
        }

        if (!response.IsSuccessStatusCode)
        {
            return new ProviderStartCommandRead(false, null, $"Coolify answered {(int)response.StatusCode} when asked for this app's settings.");
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return new ProviderStartCommandRead(false, null, "Coolify's answer was not an application.");
            }

            if (!document.RootElement.TryGetProperty("start_command", out var start) ||
                start.ValueKind == JsonValueKind.Null)
            {
                return new ProviderStartCommandRead(true, null, null);
            }

            return start.ValueKind == JsonValueKind.String
                ? new ProviderStartCommandRead(true, start.GetString(), null)
                : new ProviderStartCommandRead(false, null, "Coolify's answer held a start command that is not text.");
        }
        catch (JsonException)
        {
            return new ProviderStartCommandRead(false, null, "Coolify's answer could not be read as JSON.");
        }
    }
}
