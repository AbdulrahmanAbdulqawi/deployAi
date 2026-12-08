namespace DeployAI.Core.Detection;

/// <summary>
/// Turns a <see cref="RepositorySnapshot"/> into the one <see cref="DetectionResult"/> every consumer
/// reads (DD-2). Pure: no I/O, so the same snapshot and overrides always give the same result.
/// </summary>
public interface IDetectionPipeline
{
    /// <summary>
    /// Detects workspaces, units and deployables in <paramref name="snapshot"/>, then applies
    /// <paramref name="overrides"/> field by field (DD-5).
    /// </summary>
    DetectionResult Detect(RepositorySnapshot snapshot, IReadOnlyList<SpecOverride> overrides);
}
