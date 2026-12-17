using DeployAI.Api.Services;

namespace DeployAI.Tests.Services;

/// <summary>
/// The values DeployAI offers for a missing secret. A value the app then rejects is worse than none: the
/// user accepted DeployAI's suggestion and still has a crash-loop.
/// </summary>
public class GeneratedSecretsTests
{
    /// <summary>
    /// Publishing DeployAt itself (2026-12-17): the wizard prefilled Anthropic__ApiKey,
    /// GitHub__ClientSecret, Railway__ClientSecret and Vercel__ClientSecret with random strings. A random
    /// API key makes the app believe Claude is configured and fail at first call instead of using its
    /// fallback; a random client secret breaks sign-in with an error that names nothing. Only the service
    /// that issues these can supply them.
    /// </summary>
    [Theory]
    [InlineData("Anthropic__ApiKey")]
    [InlineData("OPENAI_API_KEY")]
    [InlineData("GitHub__ClientSecret")]
    [InlineData("GOOGLE_CLIENT_SECRET")]
    [InlineData("AWS_SECRET_ACCESS_KEY")]
    [InlineData("S3_ACCESS_KEY_ID")]
    [InlineData("TWILIO_AUTH_TOKEN")]
    [InlineData("GITHUB_APP_PRIVATE_KEY")]
    public void ACredentialAnotherServiceIssues_IsNeverGenerated(string name)
    {
        Assert.True(GeneratedSecrets.IsIssuedElsewhere(name), name);
    }

    [Theory]
    [InlineData("Jwt__Secret")]
    [InlineData("Encryption__Key")]
    [InlineData("GitHub__WebhookSecret")]
    [InlineData("SESSION_SECRET")]
    [InlineData("APP_KEY")]
    [InlineData("SECRET_KEY_BASE")]
    // Django's own key. A vendor's *_SECRET_KEY reads the same, so that shape stays generated.
    [InlineData("SECRET_KEY")]
    [InlineData("DJANGO_SECRET_KEY")]
    [InlineData("NEXTAUTH_SECRET")]
    [InlineData("DB_PASSWORD")]
    public void ASecretTheAppOnlyKeepsToItself_IsStillGenerated(string name)
    {
        Assert.False(GeneratedSecrets.IsIssuedElsewhere(name), name);
    }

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
