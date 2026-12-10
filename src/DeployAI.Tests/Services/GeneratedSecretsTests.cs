using DeployAI.Api.Services;

namespace DeployAI.Tests.Services;

/// <summary>
/// DeployAt's own settings step, the first time it was deployed through itself, arrived with
/// GitHub__ClientSecret, Anthropic__ApiKey and two other providers' client secrets already filled
/// with 48 random characters. Each would have been accepted, stored, and failed every real call —
/// a container that starts, passes /health, and cannot sign anyone in. Generating is honest only
/// for a value the app itself signs or checks with; anything another service issued has exactly
/// one right value, and it is not one DeployAt can invent.
/// </summary>
public class GeneratedSecretsTests
{
    [Theory]
    [InlineData("GitHub__ClientSecret")]
    [InlineData("GITHUB_CLIENT_SECRET")]
    [InlineData("Anthropic__ApiKey")]
    [InlineData("STRIPE_API_KEY")]
    [InlineData("AWS_SECRET_ACCESS_KEY")]
    [InlineData("Storage__AccessKey")]
    [InlineData("COOLIFY_TOKEN")]
    [InlineData("Telegram__BotToken")]
    [InlineData("GITHUB_APP_PRIVATE_KEY")]
    public void CanGenerate_IsFalse_ForACredentialAnotherServiceIssues(string name) =>
        Assert.False(GeneratedSecrets.CanGenerate(name));

    [Theory]
    [InlineData("Jwt__Secret")]
    [InlineData("JWT_SECRET")]
    [InlineData("Encryption__Key")]
    [InlineData("SECRET_KEY")]
    [InlineData("GitHub__WebhookSecret")]
    [InlineData("Admin__Password")]
    [InlineData("SESSION_SECRET")]
    public void CanGenerate_IsTrue_ForAValueTheAppSignsOrChecksWith(string name) =>
        Assert.True(GeneratedSecrets.CanGenerate(name));
}
