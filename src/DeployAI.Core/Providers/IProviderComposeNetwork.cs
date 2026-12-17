namespace DeployAI.Core.Providers;

/// <summary>
/// Joins a compose application's containers to its server's network, where the databases DeployAt makes
/// for it live.
/// </summary>
/// <remarks>
/// Internhub (2026-12-15): a compose app's containers sit on a network of their own, while the PostgreSQL
/// DeployAt created for it sat on the server's. The API could not even resolve the database's name, so its
/// migrations failed and the container restarted forever. A capability of its own, resolved by cast like
/// <see cref="IProviderBuildNetworkIsolation"/>, and asked on every deploy so an app created before it is
/// put right by its next one.
/// </remarks>
public interface IProviderComposeNetwork
{
    /// <summary>
    /// Asks the provider to run the compose application's containers on the server's network too.
    /// Never throws for a provider answer.
    /// </summary>
    /// <returns><c>null</c> when the provider accepted it, otherwise why it did not happen.</returns>
    Task<string?> ConnectComposeToServerNetworkAsync(
        ProviderCredentials credentials,
        string providerProjectId,
        CancellationToken ct);
}
