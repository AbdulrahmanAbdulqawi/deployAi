using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DeployAI.Core.Providers;

namespace DeployAI.Providers.Coolify;

/// <summary>
/// Corrects the port in an application's saved Coolify proxy labels (<c>custom_labels</c>) when it no
/// longer matches <c>ports_exposes</c>.
/// </summary>
/// <remarks>
/// Coolify saves an app's Traefik and Caddy labels and keeps using them after its port changes. The notes
/// test app (2026-12-15) was created on the static pack's 80, moved by its first deploy onto a Dockerfile on
/// 3000, and answered 502 while running healthy. Only the port lines are rewritten, every other line kept
/// byte for byte: writing an empty set to make Coolify regenerate them once left two apps with no router
/// labels at all (see the note in <see cref="UpdateApplicationConfigAsync"/>). Unverified against a live
/// Coolify until the notes app's redeploy: that a PATCH of <c>custom_labels</c> is used by the deploy that
/// follows it.
/// </remarks>
public sealed partial class CoolifyProvider : IProviderProxyPortRepair
{
    private static readonly Regex TraefikPortLine = new(
        @"^(traefik\.http\.services\.[^=\s]+\.loadbalancer\.server\.port=)(\d+)(\s*)$",
        RegexOptions.Multiline | RegexOptions.CultureInvariant);

    private static readonly Regex CaddyPortLine = new(
        // Coolify writes both caddy_0.reverse_proxy and caddy_0.handle_path.0_reverse_proxy; the second form
        // was missed on the notes app's first live repair.
        @"^(caddy_\d+\.[^=\s]*reverse_proxy=\{\{upstreams )(\d+)(\}\}\s*)$",
        RegexOptions.Multiline | RegexOptions.CultureInvariant);

    public async Task<ProxyPortRepairResult> RepairProxyPortAsync(
        ProviderCredentials credentials,
        string providerProjectId,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(providerProjectId))
            return CouldNot("this app has no Coolify application recorded against it yet");

        try
        {
            var session = CoolifyApiSupport.ParseSession(credentials);
            var path = $"applications/{providerProjectId.Trim()}";

            string? ports;
            string? savedLabels;
            using (var request = CreateRequest(HttpMethod.Get, session, path))
            {
                using var response = await _httpClient.SendAsync(request, ct);
                if (!response.IsSuccessStatusCode)
                    return CouldNot($"Coolify answered {(int)response.StatusCode} when DeployAt read the app");

                using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
                ports = ReadString(document.RootElement, "ports_exposes");
                savedLabels = ReadString(document.RootElement, "custom_labels");
            }

            if (string.IsNullOrWhiteSpace(savedLabels))
                return new ProxyPortRepairResult(ProxyPortRepairOutcome.NoSavedLabels);

            var exposed = (ports ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (exposed.Length != 1 || !int.TryParse(exposed[0], out _))
                return CouldNot($"the app exposes \"{ports}\", not one port, so DeployAt cannot tell which one visitors should reach");

            var port = exposed[0];
            string labels;
            try
            {
                labels = Encoding.UTF8.GetString(Convert.FromBase64String(savedLabels));
            }
            catch (FormatException)
            {
                // Moments after an app is created Coolify answers its labels as plain text and encodes them
                // only during the deploy; the notes app's second creation gave up here and answered 502.
                labels = savedLabels;
            }

            string? stale = null;
            string Correct(Match m)
            {
                if (m.Groups[2].Value == port)
                    return m.Value;
                stale ??= m.Groups[2].Value;
                return m.Groups[1].Value + port + m.Groups[3].Value;
            }

            var corrected = CaddyPortLine.Replace(TraefikPortLine.Replace(labels, Correct), Correct);
            if (stale is null)
                return new ProxyPortRepairResult(ProxyPortRepairOutcome.Matched, ToPort: port);

            using (var patch = CreateRequest(HttpMethod.Patch, session, path))
            {
                patch.Content = JsonContent.Create(new Dictionary<string, string>
                {
                    ["custom_labels"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(corrected)),
                });
                using var response = await _httpClient.SendAsync(patch, ct);
                if (!response.IsSuccessStatusCode)
                    return CouldNot($"Coolify answered {(int)response.StatusCode} when DeployAt corrected the port");
            }

            return new ProxyPortRepairResult(ProxyPortRepairOutcome.Repaired, stale, port);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return CouldNot($"DeployAt could not read the app from Coolify ({ex.GetType().Name})");
        }
    }

    private static ProxyPortRepairResult CouldNot(string reason) =>
        new(ProxyPortRepairOutcome.CouldNotCheck, Reason: reason);
}
