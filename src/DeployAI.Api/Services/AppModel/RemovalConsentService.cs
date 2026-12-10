using DeployAI.Core.AppSpec;
using DeployAI.Data;
using DeployAI.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace DeployAI.Api.Services.AppModel;

/// <summary>How an approve or dismiss ended.</summary>
public enum RemovalDecisionOutcome
{
    /// <summary>The decision was recorded.</summary>
    Decided,

    /// <summary>No such proposal in that project.</summary>
    NotFound,

    /// <summary>The proposal is in a state that decision cannot be made from.</summary>
    Conflict
}

/// <summary>The result of <see cref="IRemovalConsentService.ApproveAsync"/> or <see cref="IRemovalConsentService.DismissAsync"/>.</summary>
public sealed record RemovalDecisionResult(RemovalDecisionOutcome Outcome, RemovalProposal? Proposal, string? Message);

/// <summary>
/// The consent store for removals (doc 14 DD-7, plan item 3.21). DD-7 lets the reconciler delete only
/// with the user's consent shown in the plan; this records what each plan proposed and what the user
/// said. It deletes nothing itself.
/// </summary>
public interface IRemovalConsentService
{
    /// <summary>
    /// Records the removals the latest plan shows for one scope — a (project, kind, target) triple,
    /// <paramref name="deployTargetId"/> null meaning project-wide. Every candidate must be of that
    /// scope. A new candidate is proposed; a dismissed one stays dismissed; an applied, failed or
    /// withdrawn one is proposed again and needs new consent; a proposed or approved one keeps its
    /// status with a refreshed reason. Any proposed or approved row of the scope the plan no longer
    /// shows is withdrawn, so an approval never applies to a situation the latest plan does not show.
    /// Returns the scope's rows for the candidates, keyed by subject.
    /// </summary>
    Task<IReadOnlyDictionary<string, RemovalProposal>> SyncAsync(Guid projectId, RemovalKind kind, Guid? deployTargetId,
        IReadOnlyList<RemovalCandidate> candidates, CancellationToken ct);

    /// <summary>The project's open proposals plus those closed in the last 30 days, newest first.</summary>
    Task<IReadOnlyList<RemovalProposal>> ListAsync(Guid projectId, CancellationToken ct);

    /// <summary>Approves a proposed or dismissed removal of the project; any other state is a conflict.</summary>
    Task<RemovalDecisionResult> ApproveAsync(Guid projectId, Guid id, Guid userId, CancellationToken ct);

    /// <summary>Dismisses a proposed removal of the project; any other state is a conflict.</summary>
    Task<RemovalDecisionResult> DismissAsync(Guid projectId, Guid id, Guid userId, CancellationToken ct);

    /// <summary>
    /// The approved removals of one scope: the only ones a deploy may apply. A dismissed removal can be
    /// approved after the plan stopped showing it, and a sync withdraws it only when it next runs, so a
    /// caller must <see cref="SyncAsync"/> that scope against the plan it is about to apply immediately
    /// before calling this; the rows that sync returns, not stale ones, are what the plan shows.
    /// </summary>
    Task<IReadOnlyList<RemovalProposal>> ApprovedAsync(Guid projectId, RemovalKind kind, Guid? deployTargetId, CancellationToken ct);

    /// <summary>
    /// Records what applying an approved removal did. Throws for a row that is not approved: a removal
    /// recorded as applied without consent is exactly what DD-7 forbids.
    /// </summary>
    Task RecordOutcomeAsync(Guid id, bool applied, string? outcome, CancellationToken ct);
}

/// <inheritdoc />
public sealed class RemovalConsentService(DeployAIDbContext db, TimeProvider clock) : IRemovalConsentService
{
    /// <summary>How long a closed proposal stays in the list.</summary>
    public static readonly TimeSpan ClosedVisibleFor = TimeSpan.FromDays(30);

    private const int MaxReasonLength = 2000;
    private const int MaxOutcomeLength = 2000;

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<string, RemovalProposal>> SyncAsync(Guid projectId, RemovalKind kind, Guid? deployTargetId,
        IReadOnlyList<RemovalCandidate> candidates, CancellationToken ct)
    {
        foreach (var candidate in candidates)
        {
            // A candidate of another scope would be written here and withdrawn by its own scope's next
            // sync, flapping forever; that is a caller bug, so it fails loudly.
            if (candidate.Kind != kind || candidate.DeployTargetId != deployTargetId)
                throw new ArgumentException($"Removal candidate '{candidate.Subject}' is not of the scope being synced.", nameof(candidates));
            if (string.IsNullOrWhiteSpace(candidate.Subject))
                throw new ArgumentException("A removal candidate needs a subject.", nameof(candidates));
        }

        var now = clock.GetUtcNow();
        var kindValue = RemovalKindValues.ToValue(kind);
        var existing = await db.RemovalProposals
            .Where(r => r.ProjectId == projectId && r.Kind == kindValue && r.DeployTargetId == deployTargetId)
            .ToListAsync(ct);
        // The unique index does not hold project-wide rows (NULL target, see DeployAIDbContext), so a
        // duplicate is tolerated here rather than thrown on: the oldest row is the one kept in use.
        var bySubject = existing
            .GroupBy(r => r.Subject, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.OrderBy(r => r.ProposedAt).First(), StringComparer.Ordinal);

        var result = new Dictionary<string, RemovalProposal>(StringComparer.Ordinal);
        foreach (var candidate in candidates)
        {
            if (result.ContainsKey(candidate.Subject))
                continue;

            var reason = Clip(candidate.Reason, MaxReasonLength);
            if (!bySubject.TryGetValue(candidate.Subject, out var row))
            {
                row = new RemovalProposal
                {
                    Id = Guid.NewGuid(),
                    ProjectId = projectId,
                    DeployTargetId = deployTargetId,
                    ServiceId = candidate.ServiceId,
                    Kind = kindValue,
                    Subject = candidate.Subject,
                    Reason = reason,
                    Status = RemovalStatusValues.Proposed,
                    ProposedAt = now,
                    LastProposedAt = now
                };
                db.RemovalProposals.Add(row);
            }
            else
            {
                row.Reason = reason;
                row.ServiceId = candidate.ServiceId ?? row.ServiceId;
                row.LastProposedAt = now;
                if (row.Status is RemovalStatusValues.Applied or RemovalStatusValues.Failed or RemovalStatusValues.Withdrawn)
                {
                    // The removal is back in the plan after it was carried out, failed, or dropped out:
                    // a new situation, so the earlier decision does not carry over.
                    row.Status = RemovalStatusValues.Proposed;
                    row.DecidedAt = null;
                    row.DecidedByUserId = null;
                    row.AppliedAt = null;
                    row.Outcome = null;
                }
            }

            result[candidate.Subject] = row;
        }

        foreach (var row in existing)
        {
            if (result.TryGetValue(row.Subject, out var kept) && ReferenceEquals(kept, row))
                continue;
            if (row.Status is RemovalStatusValues.Proposed or RemovalStatusValues.Approved)
                row.Status = RemovalStatusValues.Withdrawn;
        }

        await db.SaveChangesAsync(ct);
        return result;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<RemovalProposal>> ListAsync(Guid projectId, CancellationToken ct)
    {
        var cutoff = clock.GetUtcNow() - ClosedVisibleFor;
        var rows = await db.RemovalProposals.AsNoTracking()
            .Where(r => r.ProjectId == projectId)
            .ToListAsync(ct);
        return rows
            .Where(r => IsOpen(r) || LastActivity(r) >= cutoff)
            .OrderByDescending(LastActivity)
            .ThenBy(r => r.Subject, StringComparer.Ordinal)
            .ToList();
    }

    /// <inheritdoc />
    public Task<RemovalDecisionResult> ApproveAsync(Guid projectId, Guid id, Guid userId, CancellationToken ct) =>
        DecideAsync(projectId, id, userId, RemovalStatusValues.Approved,
            [RemovalStatusValues.Proposed, RemovalStatusValues.Dismissed], ct);

    /// <inheritdoc />
    public Task<RemovalDecisionResult> DismissAsync(Guid projectId, Guid id, Guid userId, CancellationToken ct) =>
        DecideAsync(projectId, id, userId, RemovalStatusValues.Dismissed,
            [RemovalStatusValues.Proposed], ct);

    /// <inheritdoc />
    public async Task<IReadOnlyList<RemovalProposal>> ApprovedAsync(Guid projectId, RemovalKind kind, Guid? deployTargetId, CancellationToken ct)
    {
        var kindValue = RemovalKindValues.ToValue(kind);
        return await db.RemovalProposals
            .Where(r => r.ProjectId == projectId && r.Kind == kindValue && r.DeployTargetId == deployTargetId &&
                        r.Status == RemovalStatusValues.Approved)
            .OrderBy(r => r.Subject)
            .ToListAsync(ct);
    }

    /// <inheritdoc />
    public async Task RecordOutcomeAsync(Guid id, bool applied, string? outcome, CancellationToken ct)
    {
        var row = await db.RemovalProposals.FirstOrDefaultAsync(r => r.Id == id, ct)
                  ?? throw new InvalidOperationException($"No removal proposal {id}.");
        if (row.Status != RemovalStatusValues.Approved)
            throw new InvalidOperationException(
                $"Removal proposal {id} is '{row.Status}', not approved; an outcome is recorded only for a removal the user approved.");

        row.Status = applied ? RemovalStatusValues.Applied : RemovalStatusValues.Failed;
        row.AppliedAt = clock.GetUtcNow();
        row.Outcome = outcome is null ? null : Clip(outcome, MaxOutcomeLength);
        await db.SaveChangesAsync(ct);
    }

    private async Task<RemovalDecisionResult> DecideAsync(Guid projectId, Guid id, Guid userId, string to,
        IReadOnlyCollection<string> from, CancellationToken ct)
    {
        var row = await db.RemovalProposals.FirstOrDefaultAsync(r => r.Id == id && r.ProjectId == projectId, ct);
        if (row is null)
            return new RemovalDecisionResult(RemovalDecisionOutcome.NotFound, null, null);
        if (!from.Contains(row.Status))
        {
            return new RemovalDecisionResult(RemovalDecisionOutcome.Conflict, row, row.Status switch
            {
                RemovalStatusValues.Withdrawn => "The latest plan no longer proposes this removal, so there is nothing to decide.",
                RemovalStatusValues.Applied => "This removal has already been carried out.",
                RemovalStatusValues.Failed => "This removal was already tried. It will be proposed again if the plan still shows it.",
                RemovalStatusValues.Approved => "You have already approved this removal.",
                RemovalStatusValues.Dismissed => "You have already dismissed this removal.",
                _ => "This removal cannot be decided in its current state."
            });
        }

        row.Status = to;
        row.DecidedAt = clock.GetUtcNow();
        row.DecidedByUserId = userId;
        await db.SaveChangesAsync(ct);
        return new RemovalDecisionResult(RemovalDecisionOutcome.Decided, row, null);
    }

    private static bool IsOpen(RemovalProposal r) =>
        r.Status is RemovalStatusValues.Proposed or RemovalStatusValues.Approved;

    // A withdrawn row has no decision or application time; the plan that last showed it is when it
    // last changed.
    private static DateTimeOffset LastActivity(RemovalProposal r) =>
        new[] { r.LastProposedAt, r.DecidedAt ?? DateTimeOffset.MinValue, r.AppliedAt ?? DateTimeOffset.MinValue }.Max();

    private static string Clip(string value, int max) => value.Length <= max ? value : value[..max];
}
