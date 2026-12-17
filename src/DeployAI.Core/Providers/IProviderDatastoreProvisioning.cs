using DeployAI.Core.AppSpec;

namespace DeployAI.Core.Providers;

/// <summary>
/// Optional capability for providers that can create any <see cref="DatastoreEngine"/> beside an
/// app — Postgres, Redis, MySQL, MariaDB, MongoDB — through one entry point (plan item 3.27).
/// </summary>
/// <remarks>
/// Resolved by cast from the provider <c>IProviderFactory</c> returns
/// (<c>provider as IProviderDatastoreProvisioning</c>), like <see cref="IProviderAppReconciler"/>;
/// a provider that does not implement it cannot create these engines. Postgres and Redis delegate
/// to <see cref="IProviderDatabaseProvisioning"/>'s existing paths, so a caller never has to know
/// which engines were added later.
/// <para>
/// Idempotent by contract: a datastore with the same name and engine already beside the app is
/// returned rather than created again. A retried deploy must never leave a second database
/// holding nothing while the app still points at the first.
/// </para>
/// </remarks>
public interface IProviderDatastoreProvisioning
{
    /// <summary>
    /// Creates a datastore of <paramref name="engine"/> in the same project, environment and server
    /// as the app, or returns the one that already exists there with the same name and engine.
    /// </summary>
    /// <param name="credentials">The connection to authenticate with.</param>
    /// <param name="appProviderProjectId">The app the datastore is placed beside.</param>
    /// <param name="engine">Which engine to create.</param>
    /// <param name="preferredName">The resource name to use; <c>null</c> derives one from the app.</param>
    /// <param name="version">An image tag (<c>8.4</c>); <c>null</c>, or anything that is not a plain
    /// tag, leaves the provider's default image.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>
    /// The datastore, with <see cref="ProvisionedDatabaseService.ServiceId"/> the provider's id and
    /// <see cref="ProvisionedDatabaseService.EnvironmentId"/> its environment — the same shape the
    /// Postgres path returns, so callers store <c>{ServiceId}|{EnvironmentId}</c> for every engine.
    /// <c>null</c> when the app's placement could not be resolved, as for Postgres.
    /// </returns>
    /// <exception cref="ArgumentOutOfRangeException">The engine is not one this provider supports.</exception>
    Task<ProvisionedDatabaseService?> EnsureDatastoreAsync(
        ProviderCredentials credentials,
        string appProviderProjectId,
        DatastoreEngine engine,
        string? preferredName,
        string? version,
        CancellationToken cancellationToken);
}
