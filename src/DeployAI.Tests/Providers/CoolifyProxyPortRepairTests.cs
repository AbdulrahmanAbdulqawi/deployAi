using System.Net;
using System.Text;
using System.Text.Json;
using DeployAI.Core.Providers;
using DeployAI.Providers.Coolify;
using RichardSzalay.MockHttp;

namespace DeployAI.Tests.Providers;

/// <summary>
/// 2026-12-15, the notes test app: Coolify saved the site's proxy labels when it was created on the static
/// pack (port 80). The first deploy moved it onto a Dockerfile serving on 3000, Coolify kept the labels, and
/// the healthy site answered 502 to every visitor. Before every deploy the port in the saved labels is put
/// right -- only the port: an earlier attempt to make Coolify regenerate the labels by writing an empty set
/// left two apps routed by nothing.
/// </summary>
public class CoolifyProxyPortRepairTests
{
    private const string InstanceUrl = "https://coolify.example.com";
    private static readonly ProviderCredentials Credentials = new(CoolifyCredentialStorage.Serialize(InstanceUrl, "token"));

    private const string StaleLabels = """
        traefik.enable=true
        traefik.http.routers.http-0-app1.entryPoints=http
        traefik.http.routers.http-0-app1.rule=Host(`app1.example.com`) && PathPrefix(`/`)
        traefik.http.services.http-0-app1.loadbalancer.server.port=80
        caddy_0.reverse_proxy={{upstreams 80}}
        caddy_0.handle_path.0_reverse_proxy={{upstreams 80}}
        caddy_ingress_network=coolify
        """;

    private static string B64(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text));

    private static (MockHttpMessageHandler Handler, Func<string?> Sent) Coolify(string? labels, string ports = "3000", HttpStatusCode patch = HttpStatusCode.OK, bool plainText = false)
    {
        var handler = new MockHttpMessageHandler();
        var app = new Dictionary<string, object?>
        {
            ["uuid"] = "app1",
            ["ports_exposes"] = ports,
            ["build_pack"] = "dockerfile",
            ["custom_labels"] = labels is null ? null : plainText ? labels : B64(labels),
        };
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/applications/app1")
            .Respond(HttpStatusCode.OK, "application/json", JsonSerializer.Serialize(app));
        string? sent = null;
        handler.When(HttpMethod.Patch, $"{InstanceUrl}/api/v1/applications/app1")
            .With(request => { sent = request.Content!.ReadAsStringAsync().Result; return true; })
            .Respond(patch, "application/json", "{}");
        return (handler, () => sent);
    }

    private static string SentLabels(string? body)
    {
        Assert.NotNull(body);
        using var document = JsonDocument.Parse(body);
        Assert.Single(document.RootElement.EnumerateObject());
        return Encoding.UTF8.GetString(Convert.FromBase64String(document.RootElement.GetProperty("custom_labels").GetString()!));
    }

    [Fact]
    public async Task AStalePort_IsCorrected_AndNothingElseInTheLabelsChanges()
    {
        var (handler, sent) = Coolify(StaleLabels);

        var result = await new CoolifyProvider(handler.ToHttpClient()).RepairProxyPortAsync(Credentials, "app1", CancellationToken.None);

        Assert.Equal(ProxyPortRepairOutcome.Repaired, result.Outcome);
        Assert.Equal("80", result.FromPort);
        Assert.Equal("3000", result.ToPort);
        Assert.Equal(
            StaleLabels.Replace("server.port=80", "server.port=3000").Replace("{{upstreams 80}}", "{{upstreams 3000}}"),
            SentLabels(sent()));
    }

    /// <summary>
    /// The notes app's second creation (2026-12-15): moments after the app was created, Coolify answered its
    /// labels as plain text, not base64, and only encoded them during the deploy. The repair gave up as
    /// could-not-check, and the new site answered 502.
    /// </summary>
    [Fact]
    public async Task PlainTextLabels_AreCorrectedToo()
    {
        var (handler, sent) = Coolify(StaleLabels, plainText: true);

        var result = await new CoolifyProvider(handler.ToHttpClient()).RepairProxyPortAsync(Credentials, "app1", CancellationToken.None);

        Assert.Equal(ProxyPortRepairOutcome.Repaired, result.Outcome);
        Assert.Equal(
            StaleLabels.Replace("server.port=80", "server.port=3000").Replace("{{upstreams 80}}", "{{upstreams 3000}}"),
            SentLabels(sent()));
    }

    [Fact]
    public async Task LabelsAlreadyOnTheAppsPort_AreLeftAlone()
    {
        var (handler, sent) = Coolify(StaleLabels.Replace("80", "3000"));

        var result = await new CoolifyProvider(handler.ToHttpClient()).RepairProxyPortAsync(Credentials, "app1", CancellationToken.None);

        Assert.Equal(ProxyPortRepairOutcome.Matched, result.Outcome);
        Assert.Null(sent());
    }

    [Fact]
    public async Task NoSavedLabels_AreNeverWritten()
    {
        // Coolify generates labels from the port on every deploy when none are saved: the healthy state.
        var (handler, sent) = Coolify(labels: null);

        var result = await new CoolifyProvider(handler.ToHttpClient()).RepairProxyPortAsync(Credentials, "app1", CancellationToken.None);

        Assert.Equal(ProxyPortRepairOutcome.NoSavedLabels, result.Outcome);
        Assert.Null(sent());
    }

    [Fact]
    public async Task AnAppWithSeveralPorts_IsNotGuessedAt()
    {
        var (handler, sent) = Coolify(StaleLabels, ports: "3000,9000");

        var result = await new CoolifyProvider(handler.ToHttpClient()).RepairProxyPortAsync(Credentials, "app1", CancellationToken.None);

        Assert.Equal(ProxyPortRepairOutcome.CouldNotCheck, result.Outcome);
        Assert.Null(sent());
    }

    [Fact]
    public async Task ARefusedWrite_SaysSo_AndDoesNotThrow()
    {
        var (handler, _) = Coolify(StaleLabels, patch: HttpStatusCode.UnprocessableEntity);

        var result = await new CoolifyProvider(handler.ToHttpClient()).RepairProxyPortAsync(Credentials, "app1", CancellationToken.None);

        Assert.Equal(ProxyPortRepairOutcome.CouldNotCheck, result.Outcome);
        Assert.Contains("422", result.Reason);
    }
}
