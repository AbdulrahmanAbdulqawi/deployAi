using System.Net;
using DeployAI.Api.Services;
using DeployAI.Infrastructure.GitHub;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;

namespace DeployAI.Tests.Integration;

/// <summary>
/// The GitHub sign-in callback over HTTP. When GitHub refuses the code exchange, the browser (or the
/// MCP's loopback listener) is sent back with GitHub's reason — the first production sign-in on
/// app.deployat.com (2026-12-17) instead answered a bare 500 that nobody could act on.
/// </summary>
public class GitHubSignInCallbackTests : IClassFixture<DeployAIWebApplicationFactory>
{
    private readonly DeployAIWebApplicationFactory _factory;

    public GitHubSignInCallbackTests(DeployAIWebApplicationFactory factory) => _factory = factory;

    private (HttpClient Client, IOAuthStateStore States) Host(Exception refusal)
    {
        var gitHub = new Mock<IGitHubService>();
        gitHub.Setup(g => g.ExchangeCodeForTokenAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(refusal);
        var app = _factory.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.RemoveAll<IGitHubService>();
            services.AddSingleton(gitHub.Object);
        }));
        var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        return (client, app.Services.GetRequiredService<IOAuthStateStore>());
    }

    [Fact]
    public async Task ARefusedExchange_RedirectsToTheAppWithGitHubsReason_NotA500()
    {
        var (client, states) = Host(new GitHubOAuthException("incorrect_client_credentials", "The client_id and/or client_secret passed are incorrect."));
        var state = states.CreateState();

        var response = await client.GetAsync($"/api/auth/github/callback?code=abc&state={state}");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var location = response.Headers.Location!.ToString();
        Assert.EndsWith("/auth/callback?error=github_incorrect_client_credentials", location);
    }

    [Fact]
    public async Task ARefusedExchange_FromTheMcp_GoesBackToItsLoopbackWithTheReason()
    {
        var (client, states) = Host(new GitHubOAuthException("bad_verification_code", null));
        var state = states.CreateState(new OAuthStatePayload(LoopbackRedirect: "http://127.0.0.1:53123/callback"));

        var response = await client.GetAsync($"/api/auth/github/callback?code=abc&state={state}");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("http://127.0.0.1:53123/callback?error=github_bad_verification_code", response.Headers.Location!.ToString());
    }

    [Fact]
    public async Task AnErrorCodeGitHubDidNotDocument_IsNotEchoedIntoTheUrl()
    {
        var (client, states) = Host(new GitHubOAuthException("<script>&x=1", null));
        var state = states.CreateState();

        var response = await client.GetAsync($"/api/auth/github/callback?code=abc&state={state}");

        Assert.EndsWith("/auth/callback?error=github_refused", response.Headers.Location!.ToString());
    }

    /// <summary>
    /// Pressing Cancel on GitHub's page comes back with <c>error</c> and no <c>code</c>. A required
    /// <c>code</c> answered that with a page of validation JSON instead of a way back.
    /// </summary>
    [Theory]
    [InlineData(null, "/auth/callback?error=github_access_denied")]
    [InlineData("http://127.0.0.1:53123/callback", "http://127.0.0.1:53123/callback?error=github_access_denied")]
    public async Task CancellingAtGitHub_GoesBackToWhereSignInStarted(string? loopback, string expectedEnd)
    {
        var (client, states) = Host(new InvalidOperationException("There is no code to exchange."));
        var state = states.CreateState(new OAuthStatePayload(LoopbackRedirect: loopback));

        var response = await client.GetAsync(
            $"/api/auth/github/callback?error=access_denied&error_description=The+user+has+denied+access&state={state}");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.EndsWith(expectedEnd, response.Headers.Location!.ToString());
    }

    [Fact]
    public async Task AVisitWithNothingInIt_GoesBackToSignIn()
    {
        var (client, _) = Host(new InvalidOperationException("There is no code to exchange."));

        var response = await client.GetAsync("/api/auth/github/callback");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.EndsWith("/auth/callback?error=invalid_state", response.Headers.Location!.ToString());
    }
}
