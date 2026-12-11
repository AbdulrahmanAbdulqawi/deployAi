using System.Net;
using DeployAI.Infrastructure.GitHub;
using RichardSzalay.MockHttp;

namespace DeployAI.Tests.GitHub;

/// <summary>
/// Plan item 5.3, the GitHub boundary: reading a commit's checks asks both the combined-status and the
/// check-runs endpoints, and a refusal from either comes back as null — "could not look" — never as an
/// empty list, which the gate would read as "no checks, deploy".
/// </summary>
public class GitHubCommitChecksTests
{
    private const string Sha = "0123456789abcdef0123456789abcdef01234567";

    private static GitHubService CreateService(MockHttpMessageHandler handler) =>
        new(
            handler.ToHttpClient(),
            Microsoft.Extensions.Options.Options.Create(new DeployAI.Infrastructure.Options.GitHubOptions
            {
                ClientId = "id",
                ClientSecret = "secret",
                CallbackPath = "/callback"
            }),
            Microsoft.Extensions.Options.Options.Create(new DeployAI.Infrastructure.Options.AppOptions()));

    [Fact]
    public async Task ReadsTheCombinedStatusAndTheCheckRuns_WithTheUsersToken()
    {
        var handler = new MockHttpMessageHandler();
        HttpRequestMessage? statusRequest = null;
        handler.Expect(HttpMethod.Get, $"https://api.github.com/repos/acme/shop/commits/{Sha}/status")
            .With(r => { statusRequest = r; return true; })
            .Respond("application/json", """
                { "state": "failure", "statuses": [ { "context": "ci/circleci", "state": "failure", "description": "x" } ] }
                """);
        handler.Expect(HttpMethod.Get, $"https://api.github.com/repos/acme/shop/commits/{Sha}/check-runs")
            .WithQueryString("per_page", "100")
            .Respond("application/json", """
                { "total_count": 2, "check_runs": [
                  { "name": "build", "status": "completed", "conclusion": "success" },
                  { "name": "test", "status": "in_progress", "conclusion": null } ] }
                """);

        var checks = await CreateService(handler).GetCommitChecksAsync("token", "acme", "shop", Sha, CancellationToken.None);

        handler.VerifyNoOutstandingExpectation();
        Assert.NotNull(checks);
        Assert.Equal([new GitHubCommitStatusEntry("ci/circleci", "failure")], checks!.Statuses);
        Assert.Equal(
            [new GitHubCheckRunEntry("build", "completed", "success"), new GitHubCheckRunEntry("test", "in_progress", null)],
            checks.CheckRuns);
        Assert.Equal("Bearer", statusRequest!.Headers.Authorization!.Scheme);
        Assert.Equal("token", statusRequest.Headers.Authorization.Parameter);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task ARefusedCheckRunsRead_IsNull_NotAnEmptyList(HttpStatusCode status)
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"https://api.github.com/repos/acme/shop/commits/{Sha}/status")
            .Respond("application/json", """{ "state": "pending", "statuses": [] }""");
        handler.When(HttpMethod.Get, $"https://api.github.com/repos/acme/shop/commits/{Sha}/check-runs*")
            .Respond(status, "application/json", """{ "message": "nope" }""");

        Assert.Null(await CreateService(handler).GetCommitChecksAsync("token", "acme", "shop", Sha, CancellationToken.None));
    }

    [Fact]
    public async Task AnUnreachableGitHub_IsNull()
    {
        var handler = new MockHttpMessageHandler();
        handler.When("*").Throw(new HttpRequestException("down"));

        Assert.Null(await CreateService(handler).GetCommitChecksAsync("token", "acme", "shop", Sha, CancellationToken.None));
    }
}
