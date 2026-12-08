namespace DeployAI.Core.Detection;

/// <summary>
/// Caches snapshots and detection results by commit. A commit's contents never change, so a cached
/// snapshot never goes stale; a cached detection result does when the pipeline changes, which is why
/// it is keyed by pipeline version too.
/// </summary>
public interface IRepositorySnapshotStore
{
    /// <summary>The stored snapshot for the commit, or <c>null</c> (also when the stored copy cannot be read).</summary>
    Task<RepositorySnapshot?> FindAsync(string owner, string repo, string commitSha, CancellationToken ct);

    /// <summary>Stores a snapshot, replacing any for the same commit.</summary>
    Task SaveAsync(RepositorySnapshot snapshot, CancellationToken ct);

    /// <summary>
    /// The stored detection result for the commit from <paramref name="pipelineVersion"/>, or <c>null</c>.
    /// </summary>
    Task<DetectionResult?> FindDetectionAsync(
        string owner, string repo, string commitSha, int pipelineVersion, CancellationToken ct);

    /// <summary>Stores a detection result against the commit.</summary>
    Task SaveDetectionAsync(string owner, string repo, string commitSha, DetectionResult result, CancellationToken ct);
}
