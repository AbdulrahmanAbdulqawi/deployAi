using System.Net.Http.Json;
using DeployAI.Core.Exceptions;
using DeployAI.Core.Providers;

namespace DeployAI.Providers.Coolify;

/// <summary>
/// Exact-commit deploys. Coolify's <c>POST /deploy</c> takes no commit: it queues
/// <c>$commit ?: ($application-&gt;git_commit_sha ?: 'HEAD')</c>, so the only way to build a given
/// commit through it is to set <c>git_commit_sha</c> on the application first
/// (docs/research/coolify-api.md §2.3).
/// </summary>
/// <remarks>
/// DeployAI never set it, and set <c>git_branch</c> only when the application was created. Every
/// deploy therefore built HEAD of the creation branch: a deploy of another branch built the wrong
/// branch, and a restore "to the previous version" rebuilt today's HEAD — the code that had just
/// failed. The commit is persistent application state, so a pin that is never released freezes
/// every deploy Coolify starts on its own (a manual redeploy, a restart) at that commit; see
/// <see cref="IProviderCommitPinning"/> for the caller's half of the contract.
/// </remarks>
public sealed partial class CoolifyProvider : IProviderCommitPinning
{
    /// <summary>Coolify's own value for "build the branch head".</summary>
    internal const string HeadCommit = "HEAD";

    public Task PinCommitAsync(
        ProviderCredentials credentials,
        string providerProjectId,
        string branch,
        string? commitSha,
        CancellationToken cancellationToken)
    {
        var body = new Dictionary<string, string>
        {
            ["git_commit_sha"] = string.IsNullOrWhiteSpace(commitSha) ? HeadCommit : commitSha.Trim()
        };

        if (!string.IsNullOrWhiteSpace(branch))
        {
            body["git_branch"] = branch.Trim();
        }

        return PatchGitStateAsync(credentials, providerProjectId, body, "pin the commit to deploy", cancellationToken);
    }

    public Task ReleaseCommitPinAsync(
        ProviderCredentials credentials,
        string providerProjectId,
        CancellationToken cancellationToken) =>
        PatchGitStateAsync(
            credentials,
            providerProjectId,
            new Dictionary<string, string> { ["git_commit_sha"] = HeadCommit },
            "release the pinned commit",
            cancellationToken);

    private async Task PatchGitStateAsync(
        ProviderCredentials credentials,
        string applicationUuid,
        Dictionary<string, string> body,
        string purpose,
        CancellationToken cancellationToken)
    {
        var session = CoolifyApiSupport.ParseSession(credentials);
        using var request = CreateRequest(HttpMethod.Patch, session, $"applications/{applicationUuid}");
        request.Content = JsonContent.Create(body);
        var response = await _httpClient.SendAsync(request, cancellationToken);
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
        throw new DeployAIException(
            "coolify_api_error",
            CoolifyApiSupport.ParseErrorMessage(responseBody)
                ?? $"Could not {purpose} on Coolify ({(int)response.StatusCode}).");
    }
}
