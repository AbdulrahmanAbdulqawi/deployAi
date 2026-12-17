using System.Net;
using DeployAI.Data;
using DeployAI.Infrastructure.GitHub;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;

namespace DeployAI.Tests.Integration;

/// <summary>
/// Sign-in for a tool running on the user's own machine (the DeployAI MCP server), with nothing
/// pasted. The only way to sign the MCP in used to be copying tokens, or a redirect URL carrying
/// them, out of the browser — the standing rule says no credential is ever typed or pasted. The
/// tool now names a loopback address on login and receives the tokens there, the way native apps
/// do OAuth (RFC 8252).
/// </summary>
public class GitHubLoopbackSignInTests : IClassFixture<GitHubLoopbackWebApplicationFactory>
{
    private readonly HttpClient _client;

    public GitHubLoopbackSignInTests(GitHubLoopbackWebApplicationFactory factory)
    {
        _client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
    }

    [Fact]
    public async Task A_loopback_login_sends_the_tokens_to_that_loopback_address()
    {
        var state = await StartLoginAsync("http://127.0.0.1:53123/deployai/abc");

        var callback = await _client.GetAsync($"/api/auth/github/callback?code=code&state={state}");

        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        var location = callback.Headers.Location!;
        Assert.Equal("http://127.0.0.1:53123/deployai/abc", location.GetLeftPart(UriPartial.Path));
        Assert.Contains("accessToken=", location.Query);
        Assert.Contains("refreshToken=", location.Query);
    }

    [Fact]
    public async Task A_login_without_a_loopback_still_returns_to_the_web_app()
    {
        var login = await _client.GetAsync("/api/auth/github/login");
        var state = StateFrom(login);

        var callback = await _client.GetAsync($"/api/auth/github/callback?code=code&state={state}");

        Assert.StartsWith("http://localhost:4200/auth/callback?accessToken=", callback.Headers.Location!.ToString());
    }

    [Theory]
    [InlineData("https://evil.example/cb")]
    [InlineData("http://evil.example:53123/cb")]
    [InlineData("http://127.0.0.1.evil.example:53123/cb")]
    [InlineData("http://user@127.0.0.1:53123/cb")]
    [InlineData("http://127.0.0.1/cb")]
    [InlineData("http://127.0.0.1:53123/cb?next=https://evil.example")]
    [InlineData("javascript:alert(1)")]
    public async Task A_login_naming_anything_but_a_bare_loopback_address_is_refused(string loopback)
    {
        var login = await _client.GetAsync($"/api/auth/github/login?loopback={Uri.EscapeDataString(loopback)}");

        Assert.Equal(HttpStatusCode.BadRequest, login.StatusCode);
        Assert.Contains("invalid_loopback", await login.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_bad_state_never_reaches_a_loopback_address()
    {
        var callback = await _client.GetAsync("/api/auth/github/callback?code=code&state=forged");

        Assert.StartsWith("http://localhost:4200/auth/callback?error=invalid_state", callback.Headers.Location!.ToString());
    }

    private async Task<string> StartLoginAsync(string loopback)
    {
        var login = await _client.GetAsync($"/api/auth/github/login?loopback={Uri.EscapeDataString(loopback)}");
        Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
        return StateFrom(login);
    }

    private static string StateFrom(HttpResponseMessage login)
    {
        var query = System.Web.HttpUtility.ParseQueryString(login.Headers.Location!.Query);
        return query["state"]!;
    }
}

public sealed class GitHubLoopbackWebApplicationFactory : WebApplicationFactory<Program>
{
    private readonly string _databaseName = $"DeployAI_GitHubLoopback_{Guid.NewGuid():N}";

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureServices(services =>
        {
            services.RemoveAll(typeof(DbContextOptions<DeployAIDbContext>));
            services.AddDbContext<DeployAIDbContext>(options =>
                DeployAIWebApplicationFactory.IgnoreOneProviderPerHost(
                    options.UseInMemoryDatabase(_databaseName)));

            var gitHub = new Mock<IGitHubService>();
            gitHub.Setup(g => g.BuildAuthorizationUrl(It.IsAny<string>()))
                .Returns((string state) => $"https://github.com/login/oauth/authorize?state={state}");
            gitHub.Setup(g => g.ExchangeCodeForTokenAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync("github-token");
            gitHub.Setup(g => g.GetUserProfileAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new GitHubUserProfile(4242, "loopback-user", null));

            services.RemoveAll<IGitHubService>();
            services.AddSingleton(gitHub.Object);
        });
    }
}
