namespace DeployAI.Core.Providers;

/// <summary>
/// Optional capability for providers that can report the live state of the resources an app is
/// made of — its applications and its datastores — so references in its spec (a service's private
/// host, a datastore's internal URL) resolve against what the provider actually has on every
/// deploy, rather than against what DeployAI remembers writing (doc 14 §2.5).
/// </summary>
/// <remarks>
/// This interface is the read side (plan item 3.8). Planning is pure and provider-independent
/// (<see cref="DeployAI.Core.AppSpec.ReconcilePlanner"/>), and carrying a plan out — creating
/// missing resources, changing a resource's kind, deleting with the user's consent — is the
/// separate <see cref="IProviderReconcileApply"/> capability (plan item 3.11), so a provider can
/// read without being able to write. Resolved by cast (<c>provider as IProviderAppReconciler</c>), like
/// <see cref="IProviderCommitPinning"/>; a provider that does not implement it has nothing to read.
/// <para>
/// Every resource carries its own <see cref="LiveReadState"/>: one resource that could not be read
/// never fails the others, and "the provider says it is gone" (<see cref="LiveReadState.NotFound"/>)
/// is never reported for "the provider did not answer" (<see cref="LiveReadState.CouldNotRead"/>).
/// </para>
/// </remarks>
public interface IProviderAppReconciler
{
    /// <summary>
    /// Reads the live state of every application and database named in <paramref name="request"/>.
    /// Does not throw for a resource that could not be read; that resource reports
    /// <see cref="LiveReadState.CouldNotRead"/> with the reason.
    /// </summary>
    /// <param name="credentials">The connection to authenticate with.</param>
    /// <param name="request">The provider-side ids to read, with any placement already known.</param>
    /// <param name="cancellationToken">Cancels the whole read.</param>
    Task<ProviderLiveState> ReadLiveStateAsync(
        ProviderCredentials credentials,
        LiveStateRequest request,
        CancellationToken cancellationToken);
}
