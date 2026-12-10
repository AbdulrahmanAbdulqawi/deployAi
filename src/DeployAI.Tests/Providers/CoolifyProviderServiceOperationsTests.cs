using System.Net;
using System.Net.Http.Json;
using DeployAI.Core.Providers;
using DeployAI.Providers.Coolify;
using RichardSzalay.MockHttp;

namespace DeployAI.Tests.Providers;

public class CoolifyProviderServiceOperationsTests
{
    private const string InstanceUrl = "https://coolify.example.com";
    private const string ApiToken = "coolify-token";
    private static readonly ProviderCredentials Credentials =
        new(CoolifyCredentialStorage.Serialize(InstanceUrl, ApiToken));

    private static CoolifyProvider CreateProvider(MockHttpMessageHandler handler)
    {
        var client = handler.ToHttpClient();
        return new CoolifyProvider(client);
    }

    // A default production target needs more than "redeploy and hope" — stopping a misbehaving
    // app is often the first thing you want.
    [Theory]
    [InlineData("start")]
    [InlineData("stop")]
    [InlineData("restart")]
    public async Task LifecycleActions_CallTheMatchingCoolifyEndpoint(string action)
    {
        var handler = new MockHttpMessageHandler();
        var called = handler.Expect(HttpMethod.Get, $"{InstanceUrl}/api/v1/applications/app-1/{action}")
            .Respond(HttpStatusCode.OK, "application/json", """{ "message": "ok" }""");

        IProviderLifecycleOperations provider = CreateProvider(handler);
        Task task = action switch
        {
            "start" => provider.StartApplicationAsync(Credentials, "app-1", CancellationToken.None),
            "stop" => provider.StopApplicationAsync(Credentials, "app-1", CancellationToken.None),
            _ => provider.RestartApplicationAsync(Credentials, "app-1", CancellationToken.None)
        };
        await task;

        handler.VerifyNoOutstandingExpectation();
        Assert.NotNull(called);
    }

    [Fact]
    public async Task LifecycleActions_SurfaceCoolifyErrors()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/applications/app-1/stop")
            .Respond(HttpStatusCode.InternalServerError, "application/json", """{ "message": "Server unreachable." }""");

        IProviderLifecycleOperations provider = CreateProvider(handler);
        var error = await Assert.ThrowsAsync<DeployAI.Core.Exceptions.DeployAIException>(
            () => provider.StopApplicationAsync(Credentials, "app-1", CancellationToken.None));

        Assert.Contains("Server unreachable.", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetServiceStatusAsync_ReturnsRunning_WhenApplicationHasFqdn()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/applications/app-1")
            .Respond(HttpStatusCode.OK, "application/json", """
            { "uuid": "app-1", "name": "web", "fqdn": "https://web.example.com", "status": "running" }
            """);

        var provider = CreateProvider(handler);
        var status = await provider.GetServiceStatusAsync(Credentials, "app-1", CancellationToken.None);

        Assert.Equal("running", status.Status);
        Assert.Equal("https://web.example.com", status.DeployUrl);
    }

    // Plan item 4.35. Coolify v4 sends status as "state:health" (ComplexStatus, v4.7.10). Matched as
    // whole strings, "restarting:unknown" and "degraded:unhealthy" fell through to the default and
    // read as running whenever the app had a URL: a crash-looping app reported as up.
    [Theory]
    [InlineData("restarting:unknown", "failed")]
    [InlineData("degraded:unhealthy", "failed")]
    [InlineData("exited", "failed")]
    [InlineData("exited:unhealthy", "failed")]
    [InlineData("paused:unknown", "failed")]
    [InlineData("starting:unknown", "deploying")]
    [InlineData("running:healthy", "running")]
    [InlineData("running:unhealthy", "running")]
    [InlineData("running:unknown", "running")]
    [InlineData("running", "running")]
    public async Task GetServiceStatusAsync_ReadsTheStateBeforeTheColon(string coolifyStatus, string expected)
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/applications/app-1")
            .Respond(HttpStatusCode.OK, "application/json", $$"""
            { "uuid": "app-1", "fqdn": "https://web.example.com", "status": "{{coolifyStatus}}" }
            """);

        var status = await CreateProvider(handler).GetServiceStatusAsync(Credentials, "app-1", CancellationToken.None);

        Assert.Equal(expected, status.Status);
    }

    [Fact]
    public async Task ReadContainerHealthAsync_ReadsTheRestartFields()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/applications/app-1")
            .Respond(HttpStatusCode.OK, "application/json", """
            {
              "uuid": "app-1", "fqdn": "https://web.example.com", "status": "restarting:unknown",
              "restart_count": 7, "last_restart_at": "2026-12-10T12:03:00.000000Z", "last_restart_type": "crash",
              "max_restart_count": 10, "restart_limit_reached": true
            }
            """);

        var reading = await CreateProvider(handler).ReadContainerHealthAsync(Credentials, "app-1", CancellationToken.None);

        Assert.True(reading.Readable);
        Assert.Equal(ContainerRunState.Restarting, reading.State);
        Assert.Equal("restarting:unknown", reading.RawStatus);
        Assert.Equal(7, reading.RestartCount);
        Assert.True(reading.LastRestartWasCrash);
        Assert.Equal(new DateTimeOffset(2026, 12, 10, 12, 3, 0, TimeSpan.Zero), reading.LastRestartAt);
        Assert.Equal(10, reading.MaxRestartCount);
        Assert.True(reading.RestartLimitReached);
    }

    // After a clean run Coolify sends the fields with null type and timestamp; that is "no crash".
    [Fact]
    public async Task ReadContainerHealthAsync_NullRestartType_IsNotACrash()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/applications/app-1")
            .Respond(HttpStatusCode.OK, "application/json", """
            { "uuid": "app-1", "status": "running:healthy", "restart_count": 0, "last_restart_at": null,
              "last_restart_type": null, "max_restart_count": 0, "restart_limit_reached": false }
            """);

        var reading = await CreateProvider(handler).ReadContainerHealthAsync(Credentials, "app-1", CancellationToken.None);

        Assert.Equal(ContainerRunState.Running, reading.State);
        Assert.Equal(0, reading.RestartCount);
        Assert.False(reading.LastRestartWasCrash);
        Assert.Null(reading.LastRestartAt);
        Assert.False(reading.RestartLimitReached);
    }

    // Older Coolify: no restart fields at all. "Could not check", never zero.
    [Fact]
    public async Task ReadContainerHealthAsync_WithoutRestartFields_LeavesThemNull()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/applications/app-1")
            .Respond(HttpStatusCode.OK, "application/json", """{ "uuid": "app-1", "status": "running" }""");

        var reading = await CreateProvider(handler).ReadContainerHealthAsync(Credentials, "app-1", CancellationToken.None);

        Assert.True(reading.Readable);
        Assert.Equal(ContainerRunState.Running, reading.State);
        Assert.False(reading.ReportsRestarts);
        Assert.Null(reading.LastRestartWasCrash);
        Assert.Null(reading.MaxRestartCount);
        Assert.Null(reading.RestartLimitReached);
    }

    // Laravel serialises an un-cast boolean column as 0/1; one odd field must not lose the reading.
    [Fact]
    public async Task ReadContainerHealthAsync_AcceptsNumericBooleans()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/applications/app-1")
            .Respond(HttpStatusCode.OK, "application/json", """
            { "uuid": "app-1", "status": "exited", "restart_count": "0", "max_restart_count": 10, "restart_limit_reached": 1 }
            """);

        var reading = await CreateProvider(handler).ReadContainerHealthAsync(Credentials, "app-1", CancellationToken.None);

        Assert.Equal(ContainerRunState.Exited, reading.State);
        Assert.Equal(0, reading.RestartCount);
        Assert.True(reading.RestartLimitReached);
    }

    [Fact]
    public async Task ReadContainerHealthAsync_WhenCoolifyFails_IsUnreadable_WithTheReason()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/applications/app-1")
            .Respond(HttpStatusCode.InternalServerError, "application/json", """{ "message": "Server unreachable." }""");

        var reading = await CreateProvider(handler).ReadContainerHealthAsync(Credentials, "app-1", CancellationToken.None);

        Assert.False(reading.Readable);
        Assert.Contains("500", reading.UnreadableReason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RedeployServiceAsync_PostsDeployRequest()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Post, $"{InstanceUrl}/api/v1/deploy")
            .Respond(HttpStatusCode.OK, "application/json", """
            { "deployments": [{ "deployment_uuid": "dep-1" }] }
            """);

        var provider = CreateProvider(handler);
        await provider.RedeployServiceAsync(Credentials, "app-1", CancellationToken.None);

        handler.VerifyNoOutstandingExpectation();
    }

    [Fact]
    public async Task DeleteServiceAsync_DeletesApplication()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Delete, $"{InstanceUrl}/api/v1/applications/app-1")
            .Respond(HttpStatusCode.NoContent);

        var provider = CreateProvider(handler);
        await provider.DeleteServiceAsync(Credentials, "app-1", CancellationToken.None);

        handler.VerifyNoOutstandingExpectation();
    }
}
