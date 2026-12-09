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

    /// <summary>
    /// <see cref="DetectedRun.ReleaseCommand"/>. Two of the repository's own files can name different
    /// ones (a Procfile's <c>release:</c> and Railway's <c>preDeployCommand</c>), and a contradiction
    /// must be a question the user can answer, not a silent pick.
    /// </summary>
    public const string ReleaseCommand = "releaseCommand";

    /// <summary><see cref="DeployableUnit.Role"/>.</summary>
    public const string Role = "role";

    /// <summary>
    /// Which .NET solution groups the projects, when two solutions overlap and neither contains the
    /// other. The value is the solution's path; choosing it moves each shared project's workspace (and
    /// any build context that came from it) to that solution's directory.
    /// </summary>
    public const string Solution = "solution";

    /// <summary>
    /// Whether a detected unit deploys: the staged-service confirmation (research §6.1 step 11).
    /// <see cref="DeployTrue"/> confirms a deployable detection proposed; <see cref="DeployFalse"/>
    /// keeps the unit out of the deployables while leaving it in the result's units.
    /// </summary>
    public const string Deploy = "deploy";

    /// <summary>
    /// Which application of an Angular workspace with more than one deploys. The value is the project's
    /// name in <c>angular.json</c>; choosing it sets the unit's output directory and build command.
    /// </summary>
    public const string AngularProject = "angularProject";

    /// <summary>The <see cref="Deploy"/> value that confirms a unit deploys.</summary>
    public const string DeployTrue = "true";

    /// <summary>The <see cref="Deploy"/> value that keeps a unit from deploying.</summary>
    public const string DeployFalse = "false";

    /// <summary>Every field, for validating a stored override.</summary>
    public static IReadOnlyList<string> All { get; } =
    [
        Framework, BuildContext, WorkingDirectory, InstallCommand, BuildCommand, OutputDirectory,
        DockerfilePath, StartCommand, Port, HealthPath, ReleaseCommand, Role, Solution, Deploy, AngularProject,
    ];

    /// <summary>
    /// The fields whose answer is not a value of the unit but a choice between candidates, each of which
    /// sets other fields: applied through <see cref="Ambiguity.Alternatives"/>.
    /// </summary>
    public static bool IsQuestionField(string? field) => field is Solution or AngularProject;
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
    /// <remarks>
    /// A stored value <paramref name="parse"/> refuses — a port that is no longer a number, a role that
    /// no longer exists — gives <see cref="DetectionStatus.Inconclusive"/> with a reason that names the
    /// value and the field and asks the user to choose again. It never throws, which would fail the
    /// whole detection over one stale field, and it never returns <paramref name="detected"/>, which
    /// would drop the user's choice without telling them (research §6.1 step 12). Only the exceptions
    /// parsers raise for a bad value are caught; anything else is a bug and is thrown.
    /// </remarks>
    public static DetectedValue<T> Apply<T>(DetectedValue<T> detected, SpecOverride? ov, Func<string, T> parse)
    {
        ArgumentNullException.ThrowIfNull(detected);
        ArgumentNullException.ThrowIfNull(parse);
        if (ov is null)
            return detected;

        T value;
        try
        {
            value = parse(ov.Value);
        }
        catch (Exception ex) when (ex is FormatException or OverflowException or ArgumentException or InvalidOperationException)
        {
            return DetectedValue<T>.Inconclusive(
                $"Your saved choice '{ov.Value}' for {ov.Field} can no longer be used ({ex.Message}); choose again.",
                (detected.Evidence ?? []).ToArray());
        }

        var changed = !string.Equals(ov.EvidenceFingerprint, detected.Fingerprint(), StringComparison.Ordinal);
        return DetectedValue<T>.UserSet(value, detected.Evidence, changed);
    }
}
