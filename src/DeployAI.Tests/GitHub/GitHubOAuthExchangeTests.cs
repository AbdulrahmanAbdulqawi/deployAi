using DeployAI.Infrastructure.GitHub;
using RichardSzalay.MockHttp;

namespace DeployAI.Tests.GitHub;

/// <summary>
/// The sign-in code exchange at GitHub's boundary. GitHub refuses with HTTP 200 and an <c>error</c>
/// field; the first production sign-in on app.deployat.com (2026-12-17) turned that into a bare 500
/// because the exchange threw away which refusal it was.
/// </summary>
public class GitHubOAuthExchangeTests
{
    private const string TokenUrl = "https://github.com/login/oauth/access_token";

    private static GitHubService CreateService(MockHttpMessageHandler handler) =>
        new(
            handler.ToHttpClient(),
            Microsoft.Extensions.Options.Options.Create(new DeployAI.Infrastructure.Options.GitHubOptions
            {
                ClientId = "id",
                ClientSecret = "secret",
                CallbackPath = "/api/auth/github/callback"
            }),
            Microsoft.Extensions.Options.Options.Create(new DeployAI.Infrastructure.Options.AppOptions
            {
                ApiUrl = "https://app.example.com"
            }));

    [Fact]
    public async Task Exchange_ReadsTheAccessToken()
    {
        var handler = new MockHttpMessageHandler();
        handler.Expect(HttpMethod.Post, TokenUrl)
            .Respond("application/json", """{ "access_token": "gho_abc", "token_type": "bearer", "scope": "repo" }""");

        var token = await CreateService(handler).ExchangeCodeForTokenAsync("code", CancellationToken.None);

        Assert.Equal("gho_abc", token);
    }

    [Theory]
    [InlineData("incorrect_client_credentials", "The client_id and/or client_secret passed are incorrect.")]
    [InlineData("bad_verification_code", "The code passed is incorrect or expired.")]
    [InlineData("redirect_uri_mismatch", "The redirect_uri MUST match the registered callback URL for this application.")]
    public async Task Exchange_ReportsWhichRefusal_GitHubSentWithA200(string error, string description)
    {
        var handler = new MockHttpMessageHandler();
        handler.Expect(HttpMethod.Post, TokenUrl)
            .Respond("application/json", $$"""{ "error": "{{error}}", "error_description": "{{description}}", "error_uri": "https://docs.github.com" }""");

        var thrown = await Assert.ThrowsAsync<GitHubOAuthException>(
            () => CreateService(handler).ExchangeCodeForTokenAsync("code", CancellationToken.None));

        Assert.Equal(error, thrown.Error);
        Assert.Equal(description, thrown.Description);
    }

    [Fact]
    public async Task Exchange_WithNeitherTokenNorError_StillSaysSo()
    {
        var handler = new MockHttpMessageHandler();
        handler.Expect(HttpMethod.Post, TokenUrl).Respond("application/json", "{}");

        var thrown = await Assert.ThrowsAsync<GitHubOAuthException>(
            () => CreateService(handler).ExchangeCodeForTokenAsync("code", CancellationToken.None));

        Assert.Equal("no_access_token", thrown.Error);
    }
}
