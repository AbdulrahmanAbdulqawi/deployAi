using DeployAI.Api.Services;

namespace DeployAI.Tests.Services;

public class LoopbackRedirectTests
{
    [Theory]
    [InlineData("http://127.0.0.1:53123/cb")]
    [InlineData("http://127.0.0.1:53123/deployai/3f2a")]
    [InlineData("http://localhost:8765/")]
    [InlineData("http://[::1]:53123/cb")]
    public void Accepts_a_bare_loopback_address_with_a_port(string value)
    {
        Assert.True(LoopbackRedirect.TryParse(value, out var uri));
        Assert.NotNull(uri);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("/relative/path")]
    [InlineData("https://127.0.0.1:53123/cb")]
    [InlineData("http://127.0.0.1/cb")]
    [InlineData("http://localhost/cb")]
    [InlineData("http://[::1]/cb")]
    [InlineData("http://10.0.0.5:53123/cb")]
    [InlineData("http://localhost.evil.example:53123/cb")]
    [InlineData("http://127.0.0.1.nip.io:53123/cb")]
    [InlineData("http://evil.example@127.0.0.1:53123/cb")]
    [InlineData("http://127.0.0.1:53123/cb?x=1")]
    [InlineData("http://127.0.0.1:53123/cb#x")]
    [InlineData("file:///etc/passwd")]
    public void Refuses_everything_else(string? value)
    {
        Assert.False(LoopbackRedirect.TryParse(value, out var uri));
        Assert.Null(uri);
    }
}
