using DeployAI.Core.Providers;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.Options;
using Microsoft.Extensions.Options;

namespace DeployAI.Api.Services.Platform;

/// <summary>
/// On every deploy of an app on DeployAt's servers: says when the app still builds from a source other
/// than DeployAt's one GitHub App (plan item 6.7).
/// </summary>
/// <remarks>
/// 6.7 forces the source at create only, so an app made on the platform before it keeps the source it was
/// made with, and nothing moved it. Coolify's application PATCH takes no source field
/// (docs/research/coolify-api.md §2.1), so DeployAt cannot move it either; the gap is recorded in
/// docs/gaps/provisioning-and-env-vars.md, and the deploy log names the old source each time rather
/// than leaving the user's builds quietly on it.
/// </remarks>
public interface IPlatformGithubSourceCheck
{
    /// <summary>The deploy log line, or null when there is nothing to say. Never throws for a provider answer.</summary>
    Task<string?> CheckOnDeployAsync(ProviderCredential credential, string? applicationUuid, CancellationToken cancellationToken);
}

public sealed class PlatformGithubSourceCheck : IPlatformGithubSourceCheck
{
    private readonly IProviderFactory _providers;
    private readonly IProviderCredentialTokenService _tokens;
    private readonly PlatformOptions _options;

    public PlatformGithubSourceCheck(
        IProviderFactory providers,
        IProviderCredentialTokenService tokens,
        IOptions<PlatformOptions> options)
    {
        _providers = providers;
        _tokens = tokens;
        _options = options.Value;
    }

    public async Task<string?> CheckOnDeployAsync(
        ProviderCredential credential,
        string? applicationUuid,
        CancellationToken cancellationToken)
    {
        if (!credential.IsPlatform ||
            string.IsNullOrWhiteSpace(applicationUuid) ||
            string.IsNullOrWhiteSpace(_options.GithubAppUuid) ||
            _providers.GetProvider(credential.ProviderName) is not IGithubAppSourceReader reader)
        {
            return null;
        }

        var credentials = new ProviderCredentials(await _tokens.GetTokenAsync(credential, cancellationToken));
        var read = await reader.ReadApplicationSourceAsync(
            credentials, applicationUuid.Trim(), _options.GithubAppUuid.Trim(), cancellationToken);

        return read.Match switch
        {
            ApplicationSourceMatch.Elsewhere =>
                $"This app was set up before DeployAt built every app through its own GitHub App, and it is still built from {read.Source}. " +
                "DeployAt cannot move it to the new source automatically yet.",
            ApplicationSourceMatch.Unknown =>
                "DeployAt could not check which GitHub source this app is built from.",
            _ => null,
        };
    }
}
