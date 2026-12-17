namespace DeployAI.Core.Providers;

/// <summary>What became of a provider-side project DeployAt asked to remove.</summary>
public enum ProviderProjectRemovalOutcome
{
    /// <summary>The project held nothing and is gone.</summary>
    Removed,

    /// <summary>Something still lives in it, so it was left. A queued delete may still be finishing.</summary>
    NotEmpty,

    /// <summary>Its contents could not be read, or the delete was refused; it was left.</summary>
    CouldNotCheck,
}

/// <summary>
/// Removes a provider-side project (a Coolify project) that holds nothing, once an app's resources in it
/// are deleted.
/// </summary>
/// <remarks>
/// Deleting the notes test app (2026-12-15) would have removed its two Coolify applications and its
/// database and left their Coolify project behind, empty, for someone to delete in Coolify's UI. Only an
/// empty project is ever removed: anything still in it means it is not only this app's. Resolved by cast,
/// like <see cref="IProviderComposeNetwork"/>.
/// </remarks>
public interface IProviderProjectRemoval
{
    /// <summary>Deletes the project when it is empty. Never throws for a provider answer.</summary>
    Task<ProviderProjectRemovalOutcome> RemoveProjectIfEmptyAsync(
        ProviderCredentials credentials,
        string projectId,
        CancellationToken ct);
}
