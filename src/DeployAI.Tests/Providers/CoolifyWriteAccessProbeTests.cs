using System.Net;
using System.Text;
using System.Text.Json;
using DeployAI.Core.Providers;
using DeployAI.Providers.Coolify;
using RichardSzalay.MockHttp;

namespace DeployAI.Tests.Providers;

/// <summary>
/// Proving a Coolify token can write by writing: create a throwaway project, then delete it.
/// </summary>
/// <remarks>
/// Validation used to be <c>GET /health</c> and <c>GET /applications</c>, both reads. A read-only token
/// passed both on 2026-09-22, the connection card said CONNECTED, and the first deploy stopped at
/// Coolify's <c>403 Missing required permissions: write</c> on <c>POST /projects</c> — the very write
/// this probe now makes first (docs/gaps/operator-credentials.md). Asserted at the boundary: the
/// requests built and the answers read.
/// </remarks>
public class CoolifyWriteAccessProbeTests
{
    private const string InstanceUrl = "https://coolify.example.com";
    private const string Token = "operator-token";

    private static readonly ProviderCredentials Credentials =
        new(CoolifyCredentialStorage.Serialize(InstanceUrl, Token));

    private static Task<WriteAccessProbeResult> ProbeAsync(MockHttpMessageHandler handler) =>
        new CoolifyProvider(handler.ToHttpClient()).ProveWriteAccessAsync(Credentials, CancellationToken.None);

    [Fact]
    public async Task ACreateAndDeleteThatBothSucceed_IsWritable_AndTheProjectIsRemoved()
    {
        string? createdName = null;
        string? authorization = null;
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Post, $"{InstanceUrl}/api/v1/projects")
            .Respond(async request =>
            {
                authorization = request.Headers.Authorization?.ToString();
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
                createdName = body.RootElement.GetProperty("name").GetString();
                return Json(HttpStatusCode.Created, """{ "uuid": "check-1" }""");
            });
        var delete = handler.When(HttpMethod.Delete, $"{InstanceUrl}/api/v1/projects/check-1")
            .Respond("application/json", """{ "message": "Project deleted." }""");

        var result = await ProbeAsync(handler);

        Assert.Equal(WriteAccessOutcome.Writable, result.Outcome);
        Assert.True(result.CanWrite);
        Assert.Null(result.LeftBehind);
        Assert.Equal(1, handler.GetMatchCount(delete));
        Assert.Equal($"Bearer {Token}", authorization);
        Assert.Matches("^deployat-write-check-[0-9a-f]{8}$", createdName);
    }

    /// <summary>The 2026-09-22 token: it reads fine and Coolify refuses the write.</summary>
    [Fact]
    public async Task AForbiddenCreate_IsReadOnly_NotWritable()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Post, $"{InstanceUrl}/api/v1/projects")
            .Respond(HttpStatusCode.Forbidden, "application/json", """{ "message": "Missing required permissions: write" }""");

        var result = await ProbeAsync(handler);

        Assert.Equal(WriteAccessOutcome.ReadOnly, result.Outcome);
        Assert.False(result.CanWrite);
        Assert.Contains("read-only", result.Detail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AnUnauthorizedCreate_IsRejected()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Post, $"{InstanceUrl}/api/v1/projects")
            .Respond(HttpStatusCode.Unauthorized, "application/json", """{ "message": "Unauthenticated." }""");

        var result = await ProbeAsync(handler);

        Assert.Equal(WriteAccessOutcome.Rejected, result.Outcome);
    }

    [Fact]
    public async Task ACoolifyThatCannotBeReached_IsUnreachable_AndDoesNotThrow()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Post, $"{InstanceUrl}/api/v1/projects")
            .Throw(new HttpRequestException("No such host is known."));

        var result = await ProbeAsync(handler);

        Assert.Equal(WriteAccessOutcome.Unreachable, result.Outcome);
        Assert.DoesNotContain(Token, result.Detail);
    }

    [Fact]
    public async Task AServerErrorOnCreate_IsUnreachable_NotReadOnly()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Post, $"{InstanceUrl}/api/v1/projects")
            .Respond(HttpStatusCode.BadGateway);

        var result = await ProbeAsync(handler);

        Assert.Equal(WriteAccessOutcome.Unreachable, result.Outcome);
        Assert.Contains("502", result.Detail);
    }

    /// <summary>
    /// The write was proven, so the token is writable; the project that could not be removed is named
    /// so an operator can delete it, rather than accumulating unseen one per restart.
    /// </summary>
    [Fact]
    public async Task ACreateThatWorksButADeleteThatDoesNot_IsWritable_AndNamesTheLeftover()
    {
        string? createdName = null;
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Post, $"{InstanceUrl}/api/v1/projects")
            .Respond(async request =>
            {
                using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
                createdName = body.RootElement.GetProperty("name").GetString();
                return Json(HttpStatusCode.Created, """{ "uuid": "check-2" }""");
            });
        handler.When(HttpMethod.Delete, $"{InstanceUrl}/api/v1/projects/check-2")
            .Respond(HttpStatusCode.Forbidden, "application/json", """{ "message": "Missing required permissions: delete" }""");

        var result = await ProbeAsync(handler);

        Assert.Equal(WriteAccessOutcome.Writable, result.Outcome);
        Assert.Equal(createdName, result.LeftBehind);
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
}
