namespace DeployAI.Core.Exceptions;

/// <summary>
/// The error codes a failed GitHub read raises. Shared constants because the API edge has to
/// recognise them to answer 401, 404, 429 and 503 rather than a 400 that blames the caller.
/// </summary>
public static class GitHubErrorCodes
{
    /// <summary>The token was rejected: the user has to sign in again. Answered as 401.</summary>
    public const string AuthExpired = "github_auth_expired";

    /// <summary>The token is valid but may not read this repository.</summary>
    public const string AccessDenied = "github_access_denied";

    /// <summary>GitHub is throttling the token. Says nothing about access; clears on its own. Answered as 429.</summary>
    public const string RateLimited = "github_rate_limited";

    /// <summary>GitHub could not be reached or failed on its side. Answered as 503.</summary>
    public const string Unavailable = "github_unavailable";

    /// <summary>
    /// The repository could not be resolved. GitHub gives the same answer for a repository that does
    /// not exist and for a private one the token cannot see. Answered as 404.
    /// </summary>
    public const string RepositoryNotFound = "github_repository_not_found";

    /// <summary>The tree or commit asked for could not be found. Answered as 404.</summary>
    public const string TreeNotFound = "github_tree_not_found";

    /// <summary>
    /// The branch, tag or SHA asked for did not resolve to a commit. GitHub answers a private
    /// repository the token cannot see the same way. Answered as 404.
    /// </summary>
    public const string RefNotFound = "github_ref_not_found";
}
