namespace DeployAI.Core.Detection;

/// <summary>
/// Turns a <see cref="RepositorySnapshot"/> into the one <see cref="DetectionResult"/> every consumer
/// reads (DD-2). Pure: no I/O, so the same snapshot and overrides always give the same result.
/// </summary>
/// <remarks>
/// <para>
/// <b>Contract:</b> <c>Detect(snapshot, overrides)</c> equals
/// <c>DetectionOverrides.Apply(Detect(snapshot, []), overrides)</c>. Detection proper never reads
/// overrides; they are applied afterwards, by <see cref="DetectionOverrides"/>, to the override-free
/// result.
/// </para>
/// <para>
/// Only the override-free result is cached (<see cref="IRepositorySnapshotStore.SaveDetectionAsync"/>
/// refuses anything else). Overrides belong to one project while the cache is keyed by
/// <c>(repo, sha, Version)</c> and shared by every project on that repository; a result shaped by one
/// project's choices must never be served to another.
/// </para>
/// </remarks>
public interface IDetectionPipeline
{
    /// <summary>
    /// This pipeline's version, stored as <see cref="DetectionResult.PipelineVersion"/> and part of
    /// the cache key. Raise it whenever a change to detection could change a result for a commit
    /// already cached: a cached result from another version is stale and is re-detected.
    /// </summary>
    int Version { get; }

    /// <summary>
    /// Detects workspaces, units and deployables in <paramref name="snapshot"/>, then applies
    /// <paramref name="overrides"/> field by field (DD-5) through
    /// <see cref="DetectionOverrides.Apply"/>.
    /// </summary>
    DetectionResult Detect(RepositorySnapshot snapshot, IReadOnlyList<SpecOverride> overrides);
}
