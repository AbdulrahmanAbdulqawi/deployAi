namespace DeployAI.Data.Entities;

/// <summary>
/// One field of an app's spec that the user chose, pinned against re-detection (doc 14, DD-5).
/// </summary>
/// <remarks>
/// <para>
/// "Change how this deploys" replaced a target's stored config wholesale: one edit dropped the
/// compose, domain and port fields alongside it, and a folder pick set the root of every target on the
/// same provider. An override is therefore stored per <c>(project, unit path, field)</c> and written
/// field by field — changing the port touches the port row and nothing else.
/// </para>
/// <para>
/// Detection re-runs on every deploy. <see cref="EvidenceFingerprint"/> records what the repository
/// looked like when the choice was made, so that when the evidence moves the override is kept and the
/// user is told "your repository changed since you chose this", rather than the choice being silently
/// overwritten or silently trusted.
/// </para>
/// <para>
/// Named for the table rather than <c>SpecOverride</c> so it does not collide with the detection
/// pipeline's <c>SpecOverride</c> record in Core. The columns are plain strings so this table does not
/// depend on those types; the pipeline maps between the two.
/// </para>
/// </remarks>
public class ProjectSpecOverride
{
    public Guid Id { get; set; }

    public Guid ProjectId { get; set; }

    /// <summary>The deployable unit's path relative to the repository root; empty for the root itself.</summary>
    public string UnitPath { get; set; } = string.Empty;

    /// <summary>The spec field the user set, e.g. <c>port</c> or <c>builder</c>.</summary>
    public string Field { get; set; } = string.Empty;

    /// <summary>The chosen value, serialised as the detection pipeline expects it.</summary>
    public string Value { get; set; } = string.Empty;

    /// <summary>Fingerprint of the evidence detection had when the override was set.</summary>
    public string EvidenceFingerprint { get; set; } = string.Empty;

    /// <summary>Who set it — a user, or DeployAI acting on the user's behalf.</summary>
    public string SetBy { get; set; } = string.Empty;

    public DateTimeOffset SetAt { get; set; }

    public Project Project { get; set; } = null!;
}
