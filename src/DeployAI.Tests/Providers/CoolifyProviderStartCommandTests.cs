using System.Net;
using DeployAI.Core.Providers;
using DeployAI.Providers.Coolify;
using RichardSzalay.MockHttp;

namespace DeployAI.Tests.Providers;

/// <summary>
/// Reading the start command a Coolify application holds (plan item 2.22), so a deploy can take back a
/// migration wrapper DeployAt wrote earlier. "Could not look" must never read as "holds none": the
/// deploy log names the two differently, and only a read that succeeded may lead to a clear.
/// </summary>
public class CoolifyProviderStartCommandTests
{
    private const string InstanceUrl = "https://coolify.example.com";
    private const string ApplicationUuid = "app-uuid-1";

    private static readonly ProviderCredentials Credentials =
        new(CoolifyCredentialStorage.Serialize(InstanceUrl, "coolify-token"));

    private static Task<ProviderStartCommandRead> ReadAsync(HttpStatusCode status, string body)
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/applications/{ApplicationUuid}")
            .Respond(status, "application/json", body);
        return new CoolifyProvider(handler.ToHttpClient())
            .GetStartCommandAsync(Credentials, ApplicationUuid, CancellationToken.None);
    }

    [Fact]
    public async Task AnApplicationWithAStartCommand_IsReadWithIt()
    {
        var read = await ReadAsync(HttpStatusCode.OK, """{"uuid":"app-uuid-1","start_command":"sh -c 'x'"}""");

        Assert.True(read.Read);
        Assert.Equal("sh -c 'x'", read.StartCommand);
        Assert.Null(read.Reason);
    }

    [Theory]
    [InlineData("""{"uuid":"app-uuid-1","start_command":null}""")]
    [InlineData("""{"uuid":"app-uuid-1"}""")]
    public async Task AnApplicationWithNoStartCommand_IsReadAsHoldingNone(string body)
    {
        var read = await ReadAsync(HttpStatusCode.OK, body);

        Assert.True(read.Read);
        Assert.Null(read.StartCommand);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.Unauthorized)]
    public async Task AFailedRead_IsCouldNotLook_WithTheReason(HttpStatusCode status)
    {
        var read = await ReadAsync(status, """{"message":"boom"}""");

        Assert.False(read.Read);
        Assert.Null(read.StartCommand);
        Assert.Contains(((int)status).ToString(), read.Reason);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("""{"start_command":42}""")]
    public async Task ABodyThatDoesNotParse_IsCouldNotLook(string body)
    {
        var read = await ReadAsync(HttpStatusCode.OK, body);

        Assert.False(read.Read);
        Assert.False(string.IsNullOrWhiteSpace(read.Reason));
    }

    [Fact]
    public async Task AConnectionThatNeverOpened_IsCouldNotLook()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"{InstanceUrl}/api/v1/applications/{ApplicationUuid}")
            .Throw(new HttpRequestException("connection refused"));

        var read = await new CoolifyProvider(handler.ToHttpClient())
            .GetStartCommandAsync(Credentials, ApplicationUuid, CancellationToken.None);

        Assert.False(read.Read);
        Assert.False(string.IsNullOrWhiteSpace(read.Reason));
    }
}
