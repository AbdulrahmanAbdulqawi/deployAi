using System.Text;
using DeployAI.Api.Services;
using DeployAI.Api.Services.Platform;
using DeployAI.Core.Exceptions;
using DeployAI.Core.Providers;
using DeployAI.Core.Security;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.Options;
using DeployAI.Infrastructure.Railway;
using DeployAI.Tests.Integration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Moq;

namespace DeployAI.Tests.Services.Platform;

/// <summary>
/// The one place a stored connection becomes a URL and token (plan item 6.1). A platform connection
/// stores no secret; the operator's Coolify URL and token come from configuration at the moment of use.
/// </summary>
public class PlatformCredentialTokenTests
{
    private const string OperatorUrl = "https://coolify.deployat.com";
    private const string OperatorToken = "operator-token";

    private sealed class PassthroughEncryption : IEncryptionService
    {
        public byte[] Encrypt(string plainText) => Encoding.UTF8.GetBytes(plainText);
        public string Decrypt(byte[] cipherText) => Encoding.UTF8.GetString(cipherText);
    }

    private static ProviderCredentialTokenService Service(PlatformOptions platform)
    {
        var builder = new DbContextOptionsBuilder<DeployAIDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString());
        DeployAIWebApplicationFactory.IgnoreOneProviderPerHost(builder);
        var db = new DeployAIDbContext(builder.Options);
        return new ProviderCredentialTokenService(
            new PassthroughEncryption(), Mock.Of<IRailwayOAuthService>(), db, Microsoft.Extensions.Options.Options.Create(platform));
    }

    private static PlatformOptions Configured() =>
        new() { CoolifyUrl = OperatorUrl, CoolifyToken = OperatorToken, ServerUuid = "server-1" };

    private static ProviderCredential PlatformRow() => new()
    {
        Id = Guid.NewGuid(),
        UserId = Guid.NewGuid(),
        ProviderName = ProviderNameValues.Coolify,
        IsPlatform = true,
        TokenEncrypted = [],
        Label = PlatformConnectionService.ConnectionLabel,
    };

    [Fact]
    public async Task APlatformConnection_ResolvesToTheOperatorsCoolify_FromConfiguration()
    {
        var token = await Service(Configured()).GetTokenAsync(PlatformRow(), CancellationToken.None);

        var parsed = CoolifyCredentialStorage.TryParse(token);
        Assert.NotNull(parsed);
        Assert.Equal(OperatorUrl, parsed.InstanceUrl);
        Assert.Equal(OperatorToken, parsed.ApiToken);
    }

    /// <summary>
    /// The operator's environment is turned off or half-removed after apps were placed on it: the
    /// deploy must stop with a sentence, not decrypt an empty byte array into a crash.
    /// </summary>
    [Fact]
    public async Task APlatformConnection_WithPlatformModeOff_IsRefusedAsUnavailable()
    {
        var ex = await Assert.ThrowsAsync<DeployAIException>(() =>
            Service(new PlatformOptions()).GetTokenAsync(PlatformRow(), CancellationToken.None));

        Assert.Equal(PlatformErrorCodes.Unavailable, ex.ErrorCode);
        Assert.DoesNotContain(OperatorToken, ex.Message);
    }

    [Fact]
    public async Task AUsersOwnCoolifyConnection_StillResolvesToItsOwnStoredToken()
    {
        var own = new ProviderCredential
        {
            Id = Guid.NewGuid(),
            ProviderName = ProviderNameValues.Coolify,
            TokenEncrypted = Encoding.UTF8.GetBytes(CoolifyCredentialStorage.Serialize("https://mine.example.com", "my-token")),
        };

        var token = await Service(Configured()).GetTokenAsync(own, CancellationToken.None);

        Assert.Equal("my-token", CoolifyCredentialStorage.TryParse(token)!.ApiToken);
    }
}
