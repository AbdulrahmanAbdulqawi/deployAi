namespace DeployAI.Core.Detection;

/// <summary>What to snapshot, and with which credential.</summary>
/// <param name="AccessToken">The user's token for the repository host.</param>
/// <param name="Owner">Repository owner.</param>
/// <param name="Repo">Repository name.</param>
/// <param name="GitRef">Branch, tag or SHA; resolved to a commit SHA once, at the start (DD-1).</param>
public sealed record RepositorySnapshotRequest(string AccessToken, string Owner, string Repo, string GitRef);

/// <summary>
/// Takes a <see cref="RepositorySnapshot"/> from the repository host. The only component in detection
/// that reads the repository (DD-2).
/// </summary>
public interface IRepositorySnapshotSource
{
    /// <summary>
    /// Resolves <see cref="RepositorySnapshotRequest.GitRef"/> to a commit and reads the tree and
    /// manifests at it. What could not be listed or read is recorded on the snapshot rather than thrown.
    /// </summary>
    Task<RepositorySnapshot> GetAsync(RepositorySnapshotRequest request, CancellationToken ct);
}
