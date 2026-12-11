using DeployAI.Infrastructure.Options;

namespace DeployAI.Tests.Services.Platform;

/// <summary>
/// DeployAt's own Coolify is configured by three environment variables, all or none (plan item 6.1,
/// D-S). Options here used to bind with no validation at all, so a blank secret surfaced at first use
/// inside a feature instead of at boot (docs/gaps/operator-credentials.md); a partly configured
/// platform now fails startup and says which key is missing.
/// </summary>
public class PlatformOptionsTests
{
    private const string Token = "operator-token-value";

    private static PlatformOptions Options(string? url = null, string? token = null, string? server = null) =>
        new() { CoolifyUrl = url, CoolifyToken = token, ServerUuid = server };

    [Fact]
    public void NothingSet_IsOff_AndValid()
    {
        var options = Options();

        Assert.False(options.Enabled);
        Assert.Empty(options.MissingKeys());
        Assert.True(new PlatformOptionsValidator().Validate(null, options).Succeeded);
    }

    [Fact]
    public void AllThreeSet_IsOn_AndValid()
    {
        var options = Options("https://coolify.deployat.com", Token, "server-1");

        Assert.True(options.Enabled);
        Assert.True(new PlatformOptionsValidator().Validate(null, options).Succeeded);
    }

    [Fact]
    public void TheDomainDefaultsToDeployAtCom()
    {
        Assert.Equal("deployat.com", new PlatformOptions().Domain);
    }

    [Fact]
    public void AUrlWithoutAToken_FailsNamingTheTokenKey_AndIsNotOn()
    {
        var options = Options(url: "https://coolify.deployat.com", server: "server-1");

        var result = new PlatformOptionsValidator().Validate(null, options);

        Assert.False(options.Enabled);
        Assert.True(result.Failed);
        Assert.Equal(["Platform__CoolifyToken"], options.MissingKeys());
        Assert.StartsWith("DeployAt's own servers are partly configured: Platform__CoolifyToken is not set.", result.FailureMessage);
    }

    [Fact]
    public void ATokenAlone_NamesBothMissingKeys_AndNeverTheTokenValue()
    {
        var options = Options(token: Token);

        var result = new PlatformOptionsValidator().Validate(null, options);

        Assert.True(result.Failed);
        Assert.Equal(["Platform__CoolifyUrl", "Platform__ServerUuid"], options.MissingKeys());
        Assert.DoesNotContain(Token, result.FailureMessage);
    }

    [Fact]
    public void AUrlThatIsNotHttp_Fails()
    {
        var result = new PlatformOptionsValidator().Validate(null, Options("ftp://coolify", Token, "server-1"));

        Assert.True(result.Failed);
        Assert.Contains("Platform__CoolifyUrl", result.FailureMessage);
    }
}
