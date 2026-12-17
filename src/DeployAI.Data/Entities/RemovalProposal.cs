namespace DeployAI.Data.Entities;

/// <summary>
/// A removal DeployAt proposed and what the user decided about it (doc 14 DD-7, plan item 3.21).
/// DD-7 lets the reconciler delete only with consent shown in the plan; this row is that consent.
/// </summary>
/// <remarks>
/// <see cref="Kind"/> and <see cref="Status"/> are plain strings holding <c>RemovalKindValues</c> and
/// <c>RemovalStatusValues</c>, so Data does not depend on Core's enums (as <see cref="Service.Kind"/>).
/// A row is never deleted when its situation changes: it becomes <c>withdrawn</c>, so what the user
/// agreed to and when stays readable.
/// </remarks>
public class RemovalProposal
{
    public Guid Id { get; set; }
    public Guid ProjectId { get; set; }

    /// <summary>The deploy target the removal belongs to; null for a project-wide removal.</summary>
    public Guid? DeployTargetId { get; set; }

    /// <summary>The service the removal belongs to, when there is one.</summary>
    public Guid? ServiceId { get; set; }

    /// <summary>A <c>RemovalKindValues</c> string.</summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>Provider application id or env key name. Never a value.</summary>
    public string Subject { get; set; } = string.Empty;

    /// <summary>Why the plan proposes it, in plain words; refreshed each time the plan proposes it again.</summary>
    public string Reason { get; set; } = string.Empty;

    /// <summary>A <c>RemovalStatusValues</c> string.</summary>
    public string Status { get; set; } = string.Empty;

    /// <summary>When the plan first proposed this removal.</summary>
    public DateTimeOffset ProposedAt { get; set; }

    /// <summary>When the latest plan last showed this removal.</summary>
    public DateTimeOffset LastProposedAt { get; set; }

    /// <summary>When the user approved or dismissed it.</summary>
    public DateTimeOffset? DecidedAt { get; set; }

    public Guid? DecidedByUserId { get; set; }

    /// <summary>When the removal was applied or its attempt failed.</summary>
    public DateTimeOffset? AppliedAt { get; set; }

    /// <summary>What applying it did, in plain words; null until it was tried.</summary>
    public string? Outcome { get; set; }

    public Project Project { get; set; } = null!;
    public DeployTarget? DeployTarget { get; set; }
    public Service? Service { get; set; }
    public User? DecidedByUser { get; set; }
}
