using DeployAI.Api.Services;

namespace DeployAI.Tests.Services;

/// <summary>
/// The values DeployAI offers for a missing secret. A value the app then rejects is worse than none: the
/// user accepted DeployAI's suggestion and still has a crash-loop.
/// </summary>
public class GeneratedSecretsTests
{
    [Fact]
    public void SecretKeyBase_IsAtLeast64Characters_BecausePlugsCookieStoreRefusesLess()
    {
        // Phoenix's generated config/runtime.exs hands SECRET_KEY_BASE to Plug's cookie session store, which
        // raises on a secret_key_base shorter than 64 bytes. The 48-character default would boot-loop the app.
        var value = GeneratedSecrets.For("SECRET_KEY_BASE");

        Assert.True(value.Length >= 64, $"{value.Length} characters");
        Assert.All(value, c => Assert.True(char.IsAsciiLetterOrDigit(c)));
    }

    [Theory]
    [InlineData("Jwt__SigningKey", 48)]
    [InlineData("SESSION_SECRET", 48)]
    [InlineData("APP_KEY", 48)]
    [InlineData("SECRET_KEY_BASE_EXTRA", 48)]
    public void OtherSecrets_KeepTheirLength(string key, int length)
    {
        Assert.Equal(length, GeneratedSecrets.For(key).Length);
    }

    [Fact]
    public void Passwords_KeepTheirLength()
    {
        Assert.Equal(20, GeneratedSecrets.For("DB_PASSWORD").Length);
    }
}
