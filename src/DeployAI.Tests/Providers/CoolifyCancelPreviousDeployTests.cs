using System.Net;
using System.Text.Json;
using DeployAI.Core.Providers;
using DeployAI.Providers.Coolify;
using RichardSzalay.MockHttp;

namespace DeployAI.Tests.Providers;

/// <summary>
/// Plan item 4.32: a deploy DeployAt's pipeline queues asks Coolify (v4.7+) to cancel an older deploy
/// of the same application that is still waiting in Coolify's queue, so the newest commit does not
/// wait behind one DeployAt has already superseded. Asserted at the request boundary: the parameter
/// is <c>cancel_previous=queued</c> on the <c>POST /deploy</c> query string, it goes only to an
/// instance whose version says it understands it, and a deploy that did not ask for it (a restore,
/// a rollback, a settings redeploy) sends exactly the request it always did.
/// </summary>
public class CoolifyCancelPreviousDeployTests
{
    private const string InstanceUrl = "https://coolify.example.com";
    private const string Api = InstanceUrl + "/api/v1";

    private static readonly ProviderCredentials Credentials =
        new(CoolifyCredentialStorage.Serialize(InstanceUrl, "coolify-token"));

    private static readonly IReadOnlyDictionary<string, string> Superseding =
        new Dictionary<string, string> { [DeploymentTriggerHints.SupersedeQueuedDeployments] = "true" };

    private sealed class Harness
    {
        public MockHttpMessageHandler Handler { get; } = new();

        public List<Uri> Deploys { get; } = [];

        public List<string> DeployBodies { get; } = [];

        public int VersionReads { get; private set; }

        public Harness(HttpStatusCode versionStatus, string versionBody)
        {
            Handler.When(HttpMethod.Get, $"{Api}/version").Respond(_ =>
            {
                VersionReads++;
                return new HttpResponseMessage(versionStatus) { Content = new StringContent(versionBody) };
            });
            Handler.When(HttpMethod.Post, $"{Api}/deploy").Respond(async request =>
            {
                Deploys.Add(request.RequestUri!);
                DeployBodies.Add(await request.Content!.ReadAsStringAsync());
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"deployments":[{"deployment_uuid":"dep-1","message":"queued"}]}""",
                        System.Text.Encoding.UTF8,
                        "application/json")
                };
            });
            Handler.When(HttpMethod.Get, $"{Api}/applications/app-1")
                .Respond(HttpStatusCode.OK, "application/json", """{ "uuid": "app-1", "fqdn": "https://app.example.com" }""");
            Handler.Fallback.Respond(request =>
                throw new InvalidOperationException($"Unexpected request {request.Method} {request.RequestUri}"));
        }

        public CoolifyProvider Provider => new(Handler.ToHttpClient());

        public Task<DeploymentResponse> DeployAsync(IReadOnlyDictionary<string, string> environment) =>
            Provider.TriggerDeploymentAsync(Credentials, "app-1", "main", environment, CancellationToken.None);
    }

    [Theory]
    [InlineData("4.7.0")]
    [InlineData("4.7.10")]
    [InlineData("v4.8.1")]
    public async Task OnFourSevenOrLater_ASupersedingDeployAsksCoolifyToCancelQueuedOnes(string version)
    {
        var harness = new Harness(HttpStatusCode.OK, version);

        var response = await harness.DeployAsync(Superseding);

        Assert.Equal("dep-1", response.DeploymentId);
        var deploy = Assert.Single(harness.Deploys);
        Assert.Equal("?cancel_previous=queued", deploy.Query);
        // The body is the request it always was: the uuid, and the hint is never forwarded.
        var body = JsonDocument.Parse(Assert.Single(harness.DeployBodies)).RootElement;
        Assert.Equal("app-1", body.GetProperty("uuid").GetString());
        Assert.Single(body.EnumerateObject());
    }

    [Theory]
    [InlineData("4.6.9")]
    [InlineData("4.0.0-beta.420")]
    public async Task BeforeFourSeven_ASupersedingDeploySendsTheOldRequestUnchanged(string version)
    {
        var harness = new Harness(HttpStatusCode.OK, version);

        await harness.DeployAsync(Superseding);

        var deploy = Assert.Single(harness.Deploys);
        Assert.Equal(string.Empty, deploy.Query);
        Assert.Equal(1, harness.VersionReads);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, """{"message":"not found"}""")]
    [InlineData(HttpStatusCode.OK, "not a version")]
    public async Task WhenTheVersionCannotBeRead_TheDeployStillGoesOut_WithoutTheParameter(HttpStatusCode status, string body)
    {
        var harness = new Harness(status, body);

        var response = await harness.DeployAsync(Superseding);

        Assert.Equal("dep-1", response.DeploymentId);
        Assert.Equal(string.Empty, Assert.Single(harness.Deploys).Query);
    }

    [Fact]
    public async Task ADeployThatDidNotAskToSupersede_NeverCancelsAndNeverReadsTheVersion()
    {
        // A restore or a release rollback rebuilds an older commit on purpose; Coolify's
        // cancel_previous cancels older API deployments, so sending it there could cancel a queued
        // push deploy the user is also waiting for.
        var harness = new Harness(HttpStatusCode.OK, "4.7.10");

        await harness.DeployAsync(new Dictionary<string, string>());

        Assert.Equal(string.Empty, Assert.Single(harness.Deploys).Query);
        Assert.Equal(0, harness.VersionReads);
    }

    [Fact]
    public async Task ASupersedeHintThatIsNotTrue_IsIgnored()
    {
        var harness = new Harness(HttpStatusCode.OK, "4.7.10");

        await harness.DeployAsync(new Dictionary<string, string> { [DeploymentTriggerHints.SupersedeQueuedDeployments] = "false" });

        Assert.Equal(string.Empty, Assert.Single(harness.Deploys).Query);
    }

    [Fact]
    public async Task ASettingsRedeploy_OnFourSeven_SendsTheOldRequestUnchanged()
    {
        var harness = new Harness(HttpStatusCode.OK, "4.7.10");

        await ((IProviderServiceOperations)harness.Provider)
            .RedeployServiceAsync(Credentials, "app-1", CancellationToken.None);

        Assert.Equal(string.Empty, Assert.Single(harness.Deploys).Query);
        Assert.Equal(0, harness.VersionReads);
    }
}
