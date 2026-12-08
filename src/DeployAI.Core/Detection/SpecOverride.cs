namespace DeployAI.Core.Detection;

/// <summary>
/// A user's choice for one field of one unit, kept across re-detection (DD-5). Overrides are stored
/// and applied field by field, never as a wholesale replace of a unit's settings.
/// </summary>
/// <param name="UnitPath">The unit's app root, in <see cref="RepositoryPath"/> form.</param>
/// <param name="Field">Which field; one of <see cref="SpecOverrideFields"/>.</param>
/// <param name="Value">The chosen value, as text; the consumer parses it to the field's type.</param>
/// <param name="EvidenceFingerprint">
/// The <see cref="Detection.EvidenceFingerprint"/> of the field's evidence when the user chose.
/// </param>
/// <param name="SetBy">Who chose it.</param>
/// <param name="SetAt">When.</param>
public sealed record SpecOverride(
    string UnitPath,
    string Field,
    string Value,
    string EvidenceFingerprint,
    string SetBy,
    DateTimeOffset SetAt);

/// <summary>The field names a <see cref="SpecOverride"/> can target. Persisted: do not rename.</summary>
public static class SpecOverrideFields
{
    /// <summary><see cref="DeployableUnit.Framework"/>.</summary>
    public const string Framework = "framework";

    /// <summary><see cref="DetectedBuild.BuildContext"/>.</summary>
    public const string BuildContext = "buildContext";

    /// <summary><see cref="DetectedBuild.WorkingDirectory"/>.</summary>
    public const string WorkingDirectory = "workingDirectory";

    /// <summary><see cref="DetectedBuild.InstallCommand"/>.</summary>
    public const string InstallCommand = "installCommand";

    /// <summary><see cref="DetectedBuild.BuildCommand"/>.</summary>
    public const string BuildCommand = "buildCommand";

    /// <summary><see cref="DetectedBuild.OutputDirectory"/>.</summary>
    public const string OutputDirectory = "outputDirectory";

    /// <summary><see cref="DetectedBuild.DockerfilePath"/>.</summary>
    public const string DockerfilePath = "dockerfilePath";

    /// <summary><see cref="DetectedRun.StartCommand"/>.</summary>
    public const string StartCommand = "startCommand";

    /// <summary><see cref="DetectedRun.Port"/>.</summary>
    public const string Port = "port";

    /// <summary><see cref="DetectedRun.HealthPath"/>.</summary>
    public const string HealthPath = "healthPath";

    /// <summary><see cref="DeployableUnit.Role"/>.</summary>
    public const string Role = "role";

    /// <summary>
    /// Which .NET solution groups the projects, when two solutions overlap and neither contains the
    /// other. The value is the solution's path.
    /// </summary>
    public const string Solution = "solution";

    /// <summary>Every field, for validating a stored override.</summary>
    public static IReadOnlyList<string> All { get; } =
    [
        Framework, BuildContext, WorkingDirectory, InstallCommand, BuildCommand, OutputDirectory,
        DockerfilePath, StartCommand, Port, HealthPath, Role, Solution,
    ];
}

/// <summary>Applies a user's override to a freshly detected value (DD-5).</summary>
public static class OverrideApplication
{
    /// <summary>
    /// <paramref name="detected"/> unchanged when there is no override. Otherwise the user's value,
    /// marked <see cref="DetectionStatus.UserSet"/>, carrying this detection's evidence and flagged
    /// <see cref="DetectedValue{T}.RepositoryChangedSinceChosen"/> when that evidence's fingerprint
    /// differs from the one stored with the override. The override is kept either way: a changed
    /// repository is a thing to tell the user, not a reason to discard their choice.
    /// </summary>
    public static DetectedValue<T> Apply<T>(DetectedValue<T> detected, SpecOverride? ov, Func<string, T> parse)
    {
        ArgumentNullException.ThrowIfNull(detected);
        ArgumentNullException.ThrowIfNull(parse);
        if (ov is null)
            return detected;

        var changed = !string.Equals(ov.EvidenceFingerprint, detected.Fingerprint(), StringComparison.Ordinal);
        return DetectedValue<T>.UserSet(parse(ov.Value), detected.Evidence, changed);
    }
}
