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

    // Plan item 6.3 (D-T): 1 CPU and 1 GB per container unless the operator says otherwise.

    [Fact]
    public void TheContainerLimitsDefaultToOneCpuAndOneGigabyte()
    {
        var options = new PlatformOptions();

        Assert.Equal("1", options.DefaultCpus);
        Assert.Equal("1g", options.DefaultMemory);
    }

    [Fact]
    public void ThePlatformConnection_CarriesTheConfiguredLimits()
    {
        var options = Options("https://coolify.deployat.com", Token, "server-1");
        options.DefaultCpus = "2";
        options.DefaultMemory = "2048m";

        var limits = DeployAI.Core.Providers.CoolifyCredentialStorage.PlatformLimitsOf(options.SerializedCoolifyCredentials());

        Assert.Equal(new DeployAI.Core.Providers.ContainerLimits("2", "2048m"), limits);
    }

    [Theory]
    [InlineData("one", "1g", "Platform__DefaultCpus")]
    [InlineData("-1", "1g", "Platform__DefaultCpus")]
    [InlineData("1", "1 GB", "Platform__DefaultMemory")]
    [InlineData("1", "", "Platform__DefaultMemory")]
    public void ALimitDockerCannotRead_FailsStartup_NamingItsKey(string cpus, string memory, string key)
    {
        // Coolify writes these straight into the container's compose; a value Docker cannot parse would
        // fail every platform deploy at container start, far from the setting that caused it.
        var options = Options("https://coolify.deployat.com", Token, "server-1");
        options.DefaultCpus = cpus;
        options.DefaultMemory = memory;

        var result = new PlatformOptionsValidator().Validate(null, options);

        Assert.True(result.Failed);
        Assert.Contains(key, result.FailureMessage);
    }

    [Theory]
    [InlineData("0.5", "512m")]
    [InlineData("0", "0")]
    [InlineData("4", "8G")]
    public void ALimitDockerReads_IsValid(string cpus, string memory)
    {
        var options = Options("https://coolify.deployat.com", Token, "server-1");
        options.DefaultCpus = cpus;
        options.DefaultMemory = memory;

        Assert.True(new PlatformOptionsValidator().Validate(null, options).Succeeded);
    }

    // Plan item 6.6: the operator's DNS account for deployat.com, from Platform__DnsProvider and
    // Platform__DnsCredentials__<field>. Same rule as the Coolify keys: both or neither, and a half
    // configuration fails at boot naming the key, never a value.
    [Fact]
    public void NoDnsKeys_DnsIsOff_AndValid()
    {
        var options = Options("https://coolify.deployat.com", Token, "server-1");

        Assert.False(options.DnsConfigured);
        Assert.True(new PlatformOptionsValidator().Validate(null, options).Succeeded);
    }

    [Fact]
    public void ADnsProviderAndItsCredentials_TurnDnsOn()
    {
        var options = Options("https://coolify.deployat.com", Token, "server-1");
        options.DnsProvider = "cloudflare";
        options.DnsCredentials["token"] = "dns-secret";

        Assert.True(options.DnsConfigured);
        Assert.True(new PlatformOptionsValidator().Validate(null, options).Succeeded);
    }

    [Fact]
    public void ADnsProviderWithoutCredentials_FailsNamingTheCredentialsKey()
    {
        var options = Options("https://coolify.deployat.com", Token, "server-1");
        options.DnsProvider = "cloudflare";

        var result = new PlatformOptionsValidator().Validate(null, options);

        Assert.False(options.DnsConfigured);
        Assert.True(result.Failed);
        Assert.Contains("Platform__DnsCredentials__", result.FailureMessage);
    }

    [Fact]
    public void DnsCredentialsWithoutAProvider_FailNamingTheProviderKey_AndNeverTheValue()
    {
        var options = Options("https://coolify.deployat.com", Token, "server-1");
        options.DnsCredentials["token"] = "dns-secret";

        var result = new PlatformOptionsValidator().Validate(null, options);

        Assert.True(result.Failed);
        Assert.Contains("Platform__DnsProvider", result.FailureMessage);
        Assert.DoesNotContain("dns-secret", result.FailureMessage);
    }

    [Fact]
    public void TheDomainIsNormalised_ForComparisonAndForNames()
    {
        var options = new PlatformOptions { Domain = " DeployAt.com. " };

        Assert.Equal("deployat.com", options.NormalizedDomain);
    }
}
