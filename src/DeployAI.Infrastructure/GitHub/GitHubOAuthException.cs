namespace DeployAI.Infrastructure.GitHub;

/// <summary>
/// GitHub refused to exchange a sign-in code for a token. It says so with HTTP 200 and an
/// <c>error</c> field (<c>incorrect_client_credentials</c>, <c>bad_verification_code</c>,
/// <c>redirect_uri_mismatch</c>…), never with an error status.
/// </summary>
/// <remarks>
/// app.deployat.com (2026-12-17): the first production sign-in answered a bare 500. The exchange
/// threw "GitHub did not return an access token" and discarded GitHub's reason, so neither the
/// screen nor the log could say whether the client secret was wrong or the code had been spent —
/// and the one is an operator's misconfiguration, the other a user pressing back.
/// </remarks>
public sealed class GitHubOAuthException(string error, string? description)
    : Exception($"GitHub refused the sign-in code: {error}{(description is null ? "" : $" ({description})")}")
{
    /// <summary>GitHub's own error code, e.g. <c>incorrect_client_credentials</c>.</summary>
    public string Error { get; } = error;

    /// <summary>GitHub's human-readable explanation, when it sent one.</summary>
    public string? Description { get; } = description;
}
