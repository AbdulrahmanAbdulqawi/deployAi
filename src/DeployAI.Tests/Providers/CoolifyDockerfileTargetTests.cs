using System.Net;
using System.Text.Json;
using DeployAI.Core.Providers;
using DeployAI.Providers.Coolify;
using RichardSzalay.MockHttp;

namespace DeployAI.Tests.Providers;

/// <summary>
/// Setting the Dockerfile stage a Coolify application builds (plan item 3.32), asserted at the
/// request boundary. <c>dockerfile_target_build</c> arrived in Coolify v4.6, so the version is read
/// first and an instance that is too old, or whose version cannot be read, is sent no PATCH at all.
/// </summary>
public class CoolifyDockerfileTargetTests
{
    private const string InstanceUrl = "https://coolify.example.com";
    private const string Api = InstanceUrl + "/api/v1";

    private static readonly ProviderCredentials Credentials =
        new(CoolifyCredentialStorage.Serialize(InstanceUrl, "coolify-token"));

    private sealed class Harness
    {
        public MockHttpMessageHandler Handler { get; } = new();

        public List<string> Unmatched { get; } = [];

        public List<string> Patches { get; } = [];

        public Harness(HttpStatusCode versionStatus, string versionBody, HttpStatusCode patchStatus = HttpStatusCode.OK, string patchBody = """{ "uuid": "app-1" }""")
        {
            Handler.When(HttpMethod.Get, $"{Api}/version")
                .Respond(versionStatus, "text/plain", versionBody);
            Handler.When(HttpMethod.Patch, $"{Api}/applications/app-1").Respond(async request =>
            {
                Patches.Add(await request.Content!.ReadAsStringAsync());
                return new HttpResponseMessage(patchStatus)
                {
                    Content = new StringContent(patchBody, System.Text.Encoding.UTF8, "application/json")
                };
            });
            Handler.Fallback.Respond(request =>
            {
                Unmatched.Add($"{request.Method} {request.RequestUri}");
                throw new InvalidOperationException($"Unexpected request {request.Method} {request.RequestUri}");
            });
        }

        public Task<DockerfileTargetResult> SetAsync(string? stage) =>
            ((IProviderDockerfileTarget)new CoolifyProvider(Handler.ToHttpClient()))
                .SetDockerfileTargetAsync(Credentials, "app-1", stage, CancellationToken.None);
    }

    [Fact]
    public async Task OnFourSix_PatchesTheStage()
    {
        var harness = new Harness(HttpStatusCode.OK, "4.6.0");

        var result = await harness.SetAsync("deployat-worker-mailer");

        Assert.Equal(DockerfileTargetStatus.Applied, result.Status);
        Assert.Equal("4.6.0", result.PlatformVersion);
        var body = JsonDocument.Parse(Assert.Single(harness.Patches)).RootElement;
        Assert.Equal("deployat-worker-mailer", body.GetProperty("dockerfile_target_build").GetString());
        Assert.Single(body.EnumerateObject());
        Assert.Empty(harness.Unmatched);
    }

    [Fact]
    public async Task OnFourFive_SendsNoPatch_AndIsUnsupportedNamingTheVersion()
    {
        var harness = new Harness(HttpStatusCode.OK, "4.5.2");

        var result = await harness.SetAsync("deployat-worker-mailer");

        Assert.Equal(DockerfileTargetStatus.Unsupported, result.Status);
        Assert.Equal("4.5.2", result.PlatformVersion);
        Assert.Contains("Coolify 4.5.2", result.Reason);
        Assert.Contains("v4.6", result.Reason);
        Assert.Empty(harness.Patches);
        Assert.Empty(harness.Unmatched);
    }

    [Fact]
    public async Task WhenTheVersionCannotBeRead_SendsNoPatch_AndCouldNotCheck()
    {
        var harness = new Harness(HttpStatusCode.InternalServerError, "oops");

        var result = await harness.SetAsync("deployat-worker-mailer");

        Assert.Equal(DockerfileTargetStatus.CouldNotCheck, result.Status);
        Assert.Null(result.PlatformVersion);
        Assert.Contains("could not tell which Coolify version", result.Reason);
        Assert.Contains("500", result.Reason);
        Assert.Empty(harness.Patches);
        Assert.Empty(harness.Unmatched);
    }

    [Fact]
    public async Task WhenTheVersionBodyIsNotAVersion_SendsNoPatch_AndCouldNotCheck()
    {
        var harness = new Harness(HttpStatusCode.OK, "<html>login</html>");

        var result = await harness.SetAsync("deployat-worker-mailer");

        Assert.Equal(DockerfileTargetStatus.CouldNotCheck, result.Status);
        Assert.Empty(harness.Patches);
    }

    [Fact]
    public async Task ANullStage_SendsAnExplicitJsonNull()
    {
        var harness = new Harness(HttpStatusCode.OK, "v4.7.10");

        var result = await harness.SetAsync(null);

        Assert.Equal(DockerfileTargetStatus.Applied, result.Status);
        var body = JsonDocument.Parse(Assert.Single(harness.Patches)).RootElement;
        Assert.True(body.TryGetProperty("dockerfile_target_build", out var target));
        Assert.Equal(JsonValueKind.Null, target.ValueKind);
    }

    [Fact]
    public async Task ARejectedPatch_FailsWithCoolifysMessage()
    {
        var harness = new Harness(
            HttpStatusCode.OK, "4.6.0",
            HttpStatusCode.UnprocessableEntity,
            """{ "message": "Validation failed.", "errors": { "dockerfile_target_build": ["This field is not allowed."] } }""");

        var result = await harness.SetAsync("deployat-worker-mailer");

        Assert.Equal(DockerfileTargetStatus.Failed, result.Status);
        Assert.Contains("dockerfile_target_build", result.Reason);
        Assert.Single(harness.Patches);
    }
}
