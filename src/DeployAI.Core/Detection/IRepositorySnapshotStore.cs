namespace DeployAI.Core.Detection;

/// <summary>
/// Caches snapshots and detection results by commit. A commit's contents never change, so a cached
/// snapshot never goes stale; a cached detection result does when the pipeline changes, which is why
/// it is keyed by pipeline version too. The key is <c>(repo, sha, pipeline version)</c> and nothing
/// else, so only results that no project's overrides have shaped are stored.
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

    /// <summary>
    /// Stores the override-free detection result against the commit. Throws
    /// <see cref="ArgumentException"/>, storing nothing, when <paramref name="result"/> has any
    /// <see cref="DetectionResult.OverridesApplied"/>: overrides are per project, this cache is per
    /// <c>(repo, sha)</c> and shared by every project on the repository, and a result shaped by one
    /// project's choices must never be served to another. Cache <c>Detect(snapshot, [])</c> and apply
    /// overrides on the way out (<see cref="DetectionOverrides.Apply"/>).
    /// </summary>
    Task SaveDetectionAsync(string owner, string repo, string commitSha, DetectionResult result, CancellationToken ct);

    /// <summary>
    /// Deletes every stored snapshot (and the detection result beside it) whose last use was before
    /// <paramref name="unusedSince"/>, and returns how many were deleted. A pruned row is only a cache
    /// miss: the next scan of that commit re-reads the same SHA from GitHub and stores it again, so no
    /// data is lost, only the requests the cache would have saved.
    /// </summary>
    Task<int> PruneAsync(DateTimeOffset unusedSince, CancellationToken ct);
}
