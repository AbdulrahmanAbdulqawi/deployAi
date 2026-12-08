using System.Net;
using DeployAI.Core.Exceptions;

namespace DeployAI.Infrastructure.GitHub;

/// <summary>
/// One mapping from a failed GitHub response to the error the user reads, shared by every GitHub
/// client so the same status cannot mean two things in two places.
/// </summary>
internal static class GitHubErrors
{
    internal const string RateLimitedMessage = "GitHub is busy right now. Wait a moment and try again.";
    internal const string AuthExpiredMessage = "Your GitHub connection expired. Sign in again.";
    internal const string UnavailableMessage = "We couldn't reach GitHub right now. Try again in a moment.";
    internal const string AccessDeniedMessage = "DeployAt can't access this repository. Check that your GitHub account still has access.";

    public static void EnsureSuccess(HttpResponseMessage response)
    {
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            throw RateLimited();
        }

        if (response.StatusCode is HttpStatusCode.BadGateway
            or HttpStatusCode.ServiceUnavailable
            or HttpStatusCode.GatewayTimeout)
        {
            throw Unavailable();
        }

        EnsureAuthorized(response);

        if (!response.IsSuccessStatusCode)
        {
            throw Unavailable();
        }
    }

    public static void EnsureAuthorized(HttpResponseMessage response)
    {
        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            throw new DeployAIException(GitHubErrorCodes.AuthExpired, AuthExpiredMessage);
        }

        // Checked before the plain 403: GitHub's primary rate limit answers 403, not 429. Mapping
        // every 403 to access-denied told a throttled scan to "check that your account still has
        // access" — a permissions hunt for something that clears on its own within the hour
        // (docs/research/deployat-current-detection.md §4).
        if (IsRateLimited(response))
        {
            throw RateLimited();
        }

        if (response.StatusCode == HttpStatusCode.Forbidden)
        {
            throw AccessDenied();
        }
    }

    /// <summary>
    /// True for a 403 or 429 that GitHub sent because of a rate limit: the primary limit carries
    /// <c>x-ratelimit-remaining: 0</c>, the secondary limit a <c>retry-after</c> header.
    /// </summary>
    public static bool IsRateLimited(HttpResponseMessage response)
    {
        if (response.StatusCode is not (HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests))
        {
            return false;
        }

        if (response.Headers.RetryAfter is not null || response.Headers.Contains("retry-after"))
        {
            return true;
        }

        return response.Headers.TryGetValues("x-ratelimit-remaining", out var values)
            && values.Any(value => value.Trim() == "0");
    }

    internal static DeployAIException RateLimited() => new(GitHubErrorCodes.RateLimited, RateLimitedMessage);

    internal static DeployAIException Unavailable() => new(GitHubErrorCodes.Unavailable, UnavailableMessage);

    internal static DeployAIException AccessDenied() => new(GitHubErrorCodes.AccessDenied, AccessDeniedMessage);

    /// <summary>
    /// GitHub answers the same way for a repository that does not exist and for a private one the
    /// token cannot see, so the message names both rather than guessing.
    /// </summary>
    internal static DeployAIException RepositoryNotFound() => new(
        GitHubErrorCodes.RepositoryNotFound,
        "DeployAt can't find this repository. It may have been renamed or deleted, or your GitHub account may no longer have access to it.");
}
