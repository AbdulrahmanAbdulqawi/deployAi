namespace DeployAI.Core.Detection;

/// <summary>
/// A value detection produced, with how it was reached and what it rests on (DD-4).
/// </summary>
/// <remarks>
/// Build one through the static factories rather than the constructor: they refuse the two shapes
/// that would let an absence pass as an answer — a <see cref="DetectionStatus.Detected"/> value with
/// no evidence behind it, and an <see cref="DetectionStatus.Inconclusive"/> one with no reason the
/// user can be shown.
/// </remarks>
/// <typeparam name="T">The value's type.</typeparam>
/// <param name="Value">The value; <c>default</c> when inconclusive or not applicable.</param>
/// <param name="Status">How the value was reached.</param>
/// <param name="Confidence">0 to 1; how sure detection is of a detected value.</param>
/// <param name="Evidence">The facts the value rests on.</param>
/// <param name="Reason">Why a value was defaulted, inconclusive or not applicable.</param>
/// <param name="RepositoryChangedSinceChosen">
/// For a <see cref="DetectionStatus.UserSet"/> value: the evidence changed since the user chose it.
/// The choice is kept and the user is told (DD-5).
/// </param>
public sealed record DetectedValue<T>(
    T? Value,
    DetectionStatus Status,
    double Confidence,
    IReadOnlyList<Evidence> Evidence,
    string? Reason,
    bool RepositoryChangedSinceChosen)
{
    /// <summary>A value evidence in the repository produced. Throws when no evidence is given.</summary>
    public static DetectedValue<T> Detected(T value, double confidence, params Evidence[] evidence)
    {
        if (evidence is null || evidence.Length == 0)
            throw new ArgumentException(
                "A detected value needs the evidence that produced it; use Defaulted or Inconclusive when there is none.",
                nameof(evidence));
        if (double.IsNaN(confidence) || confidence < 0 || confidence > 1)
            throw new ArgumentOutOfRangeException(nameof(confidence), confidence, "Confidence is between 0 and 1.");
        return new(value, DetectionStatus.Detected, confidence, evidence.ToArray(), null, false);
    }

    /// <summary>A default used because nothing pointed at a value; <paramref name="reason"/> says why.</summary>
    public static DetectedValue<T> Defaulted(T value, string reason, params Evidence[] evidence) =>
        new(value, DetectionStatus.Defaulted, 0, (evidence ?? []).ToArray(), RequireReason(reason), false);

    /// <summary>No value to trust: detection could not look, or what it found conflicted.</summary>
    public static DetectedValue<T> Inconclusive(string reason, params Evidence[] evidence) =>
        new(default, DetectionStatus.Inconclusive, 0, (evidence ?? []).ToArray(), RequireReason(reason), false);

    /// <summary>The field does not apply to this unit.</summary>
    public static DetectedValue<T> NotApplicable(string reason) =>
        new(default, DetectionStatus.NotApplicable, 0, Array.Empty<Evidence>(), RequireReason(reason), false);

    /// <summary>
    /// A value the user chose, carrying the evidence detection found this time so the screen can still
    /// show what the repository says.
    /// </summary>
    public static DetectedValue<T> UserSet(T value, IReadOnlyList<Evidence> evidence, bool changedSinceChosen) =>
        new(value, DetectionStatus.UserSet, 1, (evidence ?? []).ToArray(), null, changedSinceChosen);

    /// <summary>The <see cref="EvidenceFingerprint"/> of this value's evidence.</summary>
    public string Fingerprint() => EvidenceFingerprint.Compute(Evidence ?? []);

    private static string RequireReason(string reason)
    {
        if (string.IsNullOrWhiteSpace(reason))
            throw new ArgumentException("Say why: this reason is what the user is shown.", nameof(reason));
        return reason;
    }
}
