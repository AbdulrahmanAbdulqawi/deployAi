using System.Net;
using DeployAI.Infrastructure.GitHub;
using RichardSzalay.MockHttp;

namespace DeployAI.Tests.GitHub;

/// <summary>
/// The compare boundary behind the divergence warning (plan item 5.2): the request sent, the two counts parsed,
/// and every way GitHub can fail to answer coming back as "could not compare" with its reason, never as an
/// exception and never as zero-and-zero — which would read as "up to date".
/// </summary>
public class GitHubCompareTests
{
    private const string CompareUrl = "https://api.github.com/repos/acme/shop/compare/main...feature-x?per_page=1";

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
    public async Task Compare_AsksTheCompareEndpoint_AndReadsAheadAndBehind()
    {
        HttpRequestMessage? sent = null;
        var handler = new MockHttpMessageHandler();
        handler.Expect(HttpMethod.Get, CompareUrl)
            .With(request =>
            {
                sent = request;
                return true;
            })
            .Respond("application/json", """{ "status": "diverged", "ahead_by": 5, "behind_by": 22, "total_commits": 5, "commits": [] }""");

        var result = await CreateService(handler).CompareCommitsAsync("token", "acme", "shop", "main", "feature-x", CancellationToken.None);

        handler.VerifyNoOutstandingExpectation();
        Assert.True(result.Compared);
        Assert.Equal(5, result.AheadBy);
        Assert.Equal(22, result.BehindBy);
        Assert.Equal("diverged", result.Status);
        Assert.Null(result.FailureReason);
        Assert.Equal("token", sent!.Headers.Authorization?.Parameter);
    }

    [Fact]
    public async Task Compare_ABranchGitHubCannotFind_IsCouldNotCompare_WithTheReason()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, CompareUrl).Respond(HttpStatusCode.NotFound, "application/json", """{ "message": "Not Found" }""");

        var result = await CreateService(handler).CompareCommitsAsync("token", "acme", "shop", "main", "feature-x", CancellationToken.None);

        Assert.False(result.Compared);
        Assert.Equal("GitHub could not find one of them (the branch may have been deleted)", result.FailureReason);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.Unauthorized)]
    public async Task Compare_NoAccess_IsCouldNotCompare_WithTheReason(HttpStatusCode status)
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, CompareUrl).Respond(status, "application/json", """{ "message": "Bad credentials" }""");

        var result = await CreateService(handler).CompareCommitsAsync("token", "acme", "shop", "main", "feature-x", CancellationToken.None);

        Assert.False(result.Compared);
        Assert.Equal("GitHub refused DeployAt access to this repository", result.FailureReason);
    }

    [Fact]
    public async Task Compare_GitHubUnreachable_IsCouldNotCompare_NotAnException()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, CompareUrl).Throw(new HttpRequestException("connection refused"));

        var result = await CreateService(handler).CompareCommitsAsync("token", "acme", "shop", "main", "feature-x", CancellationToken.None);

        Assert.False(result.Compared);
        Assert.Equal("GitHub could not be reached", result.FailureReason);
    }

    [Fact]
    public async Task Compare_AnAnswerWithoutTheCounts_IsCouldNotCompare_NotZeroAndZero()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, CompareUrl).Respond("application/json", """{ "status": "diverged" }""");

        var result = await CreateService(handler).CompareCommitsAsync("token", "acme", "shop", "main", "feature-x", CancellationToken.None);

        Assert.False(result.Compared);
        Assert.Equal("GitHub's answer did not say how far apart they are", result.FailureReason);
    }
}
