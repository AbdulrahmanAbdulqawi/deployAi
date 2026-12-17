using System.Net;
using System.Text.Json;
using DeployAI.Api.Services;
using DeployAI.Core.Deployments;
using DeployAI.Core.Deployments.Generation;
using DeployAI.Core.Detection;
using DeployAI.Core.Providers;
using DeployAI.Providers.Coolify;
using RichardSzalay.MockHttp;

namespace DeployAI.Tests.Services;

/// <summary>
/// Plan item 2.17 at the Coolify boundary: the health-gate decision for a user's own Dockerfile,
/// carried through the config sync the way the orchestrator carries it, into the PATCH Coolify reads.
/// </summary>
/// <remarks>
/// A Dockerfile HEALTHCHECK gates a Coolify release only while Coolify's own check is off: with it
/// on, Coolify 4.5.1 and later replace the Dockerfile's check with theirs
/// (docs/research/coolify-api.md, Health row and section 4). So "gated by your HEALTHCHECK" must
/// reach Coolify as <c>health_check_enabled: false</c> -- sent, not omitted, because omitting leaves
/// whatever an earlier sync or a person turned on.
/// </remarks>
public class ReleaseHealthGateSyncTests
{
    private const string InstanceUrl = "https://coolify.example.com";
    private static readonly ProviderCredentials Credentials =
        new(CoolifyCredentialStorage.Serialize(InstanceUrl, "coolify-token"));

    private static readonly DeployTargetConfig Website = new()
    {
        Role = "website",
        BuildContextDirectory = "/web",
        DockerfilePath = "/Dockerfile",
        ExposedPort = "4000"
    };

    private static ServerDockerfileResult UsersOwn(DockerfileHealthcheck healthcheck) =>
        new("web", "/Dockerfile", 4000, DockerfileProvisionOutcome.UserOwned, Healthcheck: healthcheck);

    private static async Task<JsonElement> SyncAsync(ReleaseHealthGateDecision decision)
    {
        var handler = new MockHttpMessageHandler();
        string? body = null;
        handler.When(HttpMethod.Patch, $"{InstanceUrl}/api/v1/applications/app-user-df")
            .Respond(request =>
            {
                body = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{ "uuid": "app-user-df" }""", System.Text.Encoding.UTF8, "application/json")
                };
            });

        // What the orchestrator sends: the target's build, with the decision's check riding on it.
        await new CoolifyProvider(handler.ToHttpClient()).UpdateApplicationConfigAsync(
            Credentials,
            "app-user-df",
            new UpdateProviderApplicationConfigRequest(
                Framework: "next",
                RootDirectory: "web",
                DockerfilePath: "/Dockerfile",
                ExposedPort: "4000",
                BuildContextDirectory: "/web",
                HealthCheck: decision.HealthCheck),
            CancellationToken.None);

        Assert.NotNull(body);
        return JsonDocument.Parse(body!).RootElement.Clone();
    }

    [Fact]
    public async Task AUsersDockerfileHealthcheck_GatesTheRelease_WithCoolifysOwnCheckSentOff()
    {
        var decision = ReleaseHealthGate.Decide(Website, UsersOwn(DockerfileHealthcheck.Declared));
        Assert.StartsWith("Health-gated release by your Dockerfile's HEALTHCHECK", decision.LogLine);

        var patch = await SyncAsync(decision);

        Assert.False(patch.GetProperty("health_check_enabled").GetBoolean());
        Assert.False(patch.TryGetProperty("health_check_path", out _));
        Assert.Equal("/Dockerfile", patch.GetProperty("dockerfile_location").GetString());
    }

    [Fact]
    public async Task APathTheUserSet_TurnsCoolifysCheckOn_OverTheirDockerfileHealthcheck()
    {
        var decision = ReleaseHealthGate.Decide(
            Website, UsersOwn(DockerfileHealthcheck.Declared),
            unit: ReleaseHealthGateTests.Unit(Builder.UserDockerfile, ReleaseHealthGateTests.SetByTheUser("/ready")));
        Assert.Contains("Coolify's check replaces your Dockerfile's HEALTHCHECK", decision.LogLine);

        var patch = await SyncAsync(decision);

        Assert.True(patch.GetProperty("health_check_enabled").GetBoolean());
        Assert.Equal("/ready", patch.GetProperty("health_check_path").GetString());
        Assert.Equal("4000", patch.GetProperty("health_check_port").GetString());
    }
}
