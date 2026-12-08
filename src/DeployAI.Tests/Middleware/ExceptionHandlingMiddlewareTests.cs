using DeployAI.Api.Middleware;
using DeployAI.Core.Exceptions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;

namespace DeployAI.Tests.Middleware;

/// <summary>
/// The status an error code is answered with. A GitHub rate limit used to fall through to 400,
/// which tells the client it asked for something wrong and invites an immediate retry straight
/// back into a longer lockout — the same mistake the DNS codes were already mapped away from.
/// </summary>
public class ExceptionHandlingMiddlewareTests
{
    [Theory]
    [InlineData("github_rate_limited", StatusCodes.Status429TooManyRequests)]
    [InlineData("github_unavailable", StatusCodes.Status503ServiceUnavailable)]
    [InlineData("github_repository_not_found", StatusCodes.Status404NotFound)]
    [InlineData("github_tree_not_found", StatusCodes.Status404NotFound)]
    [InlineData("github_ref_not_found", StatusCodes.Status404NotFound)]
    [InlineData("github_auth_expired", StatusCodes.Status401Unauthorized)]
    [InlineData("github_access_denied", StatusCodes.Status400BadRequest)]
    public async Task GitHubErrorCodes_AreAnsweredWithAStatusThatMeansWhatHappened(string code, int expectedStatus)
    {
        var middleware = new ExceptionHandlingMiddleware(
            _ => throw new DeployAIException(code, "message"),
            NullLogger<ExceptionHandlingMiddleware>.Instance);
        var context = new DefaultHttpContext();
        context.Response.Body = new MemoryStream();

        await middleware.InvokeAsync(context);

        Assert.Equal(expectedStatus, context.Response.StatusCode);
    }
}
