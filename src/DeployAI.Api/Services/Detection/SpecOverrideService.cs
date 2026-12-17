using DeployAI.Api.Services.AppModel;
using DeployAI.Core.Detection;
using DeployAI.Core.Exceptions;
using DeployAI.Data;
using DeployAI.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace DeployAI.Api.Services.Detection;

/// <summary>One stored choice, read against a detection.</summary>
/// <param name="UnitPath">The unit's app root, in <see cref="RepositoryPath"/> form.</param>
/// <param name="Field">One of <see cref="SpecOverrideFields"/>.</param>
/// <param name="Value">The chosen value.</param>
/// <param name="SetBy">Who chose it.</param>
/// <param name="SetAt">When.</param>
/// <param name="RepositoryChangedSinceChosen">
/// The evidence the field rests on moved since the choice. <c>null</c> when it could not be checked:
/// the repository could not be read, or the choice no longer applies. "Could not look" is not "unchanged".
/// </param>
/// <param name="Status">The field's status in the applied detection; <c>null</c> when it did not apply.</param>
/// <param name="Evidence">The facts the field rests on in this detection.</param>
/// <param name="StillApplies">
/// The choice took effect. <c>false</c> when detection turned it into a question (see
/// <paramref name="NotAppliedReason"/>); <c>null</c> when the repository could not be read.
/// </param>
/// <param name="NotAppliedReason">Why the choice did not take effect, in words a user can read.</param>
/// <param name="DetectionUnavailableReason">Why the repository could not be read, when it could not.</param>
/// <param name="Notice">
/// What else this choice changed, in words for Settings; set only by a save. A role changed to website
/// clears a private kind the user set (owner decision D-F), and this says so.
/// </param>
public sealed record SpecOverrideItem(
    string UnitPath,
    string Field,
    string Value,
    string SetBy,
    DateTimeOffset SetAt,
    bool? RepositoryChangedSinceChosen,
    DetectionStatus? Status,
    IReadOnlyList<Evidence> Evidence,
    bool? StillApplies,
    string? NotAppliedReason,
    string? DetectionUnavailableReason,
    string? Notice = null);

/// <summary>
/// Reads and writes a project's choices, one field of one unit at a time (doc 14 DD-5, plan item 1.24).
/// </summary>
public interface ISpecOverrideService
{
    /// <summary>
    /// Every stored choice, read against the detection at <paramref name="gitRef"/> (the project's
    /// default branch when <c>null</c>).
    /// </summary>
    Task<IReadOnlyList<SpecOverrideItem>> ListAsync(Project project, string? gitRef, CancellationToken ct);

    /// <summary>
    /// Stores <paramref name="value"/> for <paramref name="field"/> of the unit at
    /// <paramref name="unitPath"/>, with the fingerprint of the evidence detection has for it at
    /// <paramref name="gitRef"/> now. Replaces that one row when it exists; touches no other.
    /// </summary>
    /// <exception cref="DeployAIException">
    /// <c>invalid_override</c> for a value or field <see cref="DetectionOverrides.TryValidate"/> refuses
    /// or a path that leaves the repository; <c>unit_not_found</c> for a unit detection does not know;
    /// <c>detection_unavailable</c> when the repository could not be read.
    /// </exception>
    Task<SpecOverrideItem> SetAsync(
        Project project, string? unitPath, string? field, string? value, string setBy, string? gitRef, CancellationToken ct);

    /// <summary>Removes one stored choice.</summary>
    /// <exception cref="DeployAIException"><c>override_not_found</c> when there is none.</exception>
    Task DeleteAsync(Project project, string? unitPath, string? field, CancellationToken ct);
}

/// <inheritdoc cref="ISpecOverrideService"/>
/// <remarks>
/// <para>
/// "Change how this deploys" used to replace a target's stored config wholesale, so one edit dropped the
/// compose, domain and port fields alongside the one the user changed. Every write here is one
/// <c>(project, unit, field)</c> row.
/// </para>
/// <para>
/// The fingerprint is the reason this goes through detection at all: it is how a later deploy can say
/// "your repository changed since you chose this" instead of silently trusting or silently dropping the
/// choice. A fingerprint computed from nothing, because the repository could not be read, would read as
/// "changed" the first time it could, so that write is refused rather than stored.
/// </para>
/// <para>
/// The fingerprint is taken from the raw detection (<see cref="ProjectDetection.RawResult"/>), what the
/// repository says before any choice is applied. It was first taken from the applied result, where a unit
/// the user chose not to deploy has no deployable: a port chosen for it was fingerprinted against nothing,
/// and read "your repository changed" the moment the unit deployed again although nothing had moved.
/// </para>
/// <para>
/// Listing reads every choice against the applied result, and an inconclusive run is never allowed to
/// say a unit is gone or no longer deploys: Set already refused to call that "unit not found", and the
/// list once told a user their app was "no longer in the repository" when DeployAI simply could not see
/// it. "Could not look" is reported as unavailable, never as an answer.
/// </para>
/// <para>
/// Two concurrent PUTs creating the same (project, unit, field) both insert, and the second fails on
/// the unique index. That loser becomes an update of the winner's row (last writer wins) rather than
/// the 500 it used to be; see <see cref="SetAsync"/>.
/// </para>
/// </remarks>
public sealed class SpecOverrideService : ISpecOverrideService
{
    private readonly DeployAIDbContext _db;
    private readonly IDetectionService _detection;
    private readonly TimeProvider _time;

    public SpecOverrideService(DeployAIDbContext db, IDetectionService detection, TimeProvider time)
    {
        _db = db;
        _detection = detection;
        _time = time;
    }

    public async Task<IReadOnlyList<SpecOverrideItem>> ListAsync(Project project, string? gitRef, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(project);
        var rows = await _db.SpecOverrides.AsNoTracking()
            .Where(o => o.ProjectId == project.Id)
            .ToListAsync(ct);
        if (rows.Count == 0)
            return [];

        var detection = await _detection.DetectAsync(project, RefOf(project, gitRef), ct);
        return rows
            .OrderBy(r => r.UnitPath, StringComparer.Ordinal)
            .ThenBy(r => r.Field, StringComparer.Ordinal)
            .Select(r => Read(r, detection))
            .ToList();
    }

    public async Task<SpecOverrideItem> SetAsync(
        Project project, string? unitPath, string? field, string? value, string setBy, string? gitRef, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentException.ThrowIfNullOrWhiteSpace(setBy);

        var unit = RepositoryPath.Normalize(unitPath)
            ?? throw new DeployAIException("invalid_override", $"'{unitPath}' leaves the repository; choose a folder inside it.");
        field = field?.Trim() ?? string.Empty;
        value = value?.Trim() ?? string.Empty;
        if (!DetectionOverrides.TryValidate(field, value, out var error))
            throw new DeployAIException("invalid_override", error!);

        var at = RefOf(project, gitRef);
        var detection = await _detection.DetectAsync(project, at, ct);
        if (detection.Result is not { } result)
            throw new DeployAIException("detection_unavailable",
                $"Your choice was not saved: DeployAI needs to read the repository to remember what it looked like when you chose. "
                + (detection.FailureReason ?? $"Could not read the repository at {at}."));

        var raw = detection.RawResult ?? result;

        // A solution or angularProject choice answers a question, and must be one of its candidates; the
        // overlapping-solution question sits on the folder the solutions share, which need not be a unit.
        var question = SpecOverrideFields.IsQuestionField(field) ? Question(raw, unit, field) : null;
        if (question is not null && DetectionOverrides.CandidateNamed(question, value) is null)
            throw new DeployAIException("invalid_override",
                $"'{value}' is not one of the choices for {field} at '{UnitName(unit)}': choose one of "
                + string.Join(", ", question.Candidates.Select(c => $"'{c}'")) + ".");

        // Units are the same in the raw and the applied result: choices never add or remove one.
        if (question is null && !result.Units.Any(u => RepositoryPath.Normalize(u.AppRoot) == unit))
        {
            if (result.IsInconclusive)
                throw new DeployAIException("detection_unavailable",
                    $"Your choice was not saved: DeployAI could not read enough of the repository at {at} to find '{UnitName(unit)}'. "
                    + string.Join(" ", result.InconclusiveReasons));
            throw new DeployAIException("unit_not_found",
                $"There is no app at '{UnitName(unit)}' in the repository at {at}.");
        }

        var deployable = Deployable(raw, unit);
        var evidence = question is not null ? DetectionOverrides.EvidenceFor(question, value)
            : deployable is null ? Array.Empty<Evidence>()
            : DetectionOverrides.EvidenceFor(deployable, field);
        var fingerprint = EvidenceFingerprint.Compute(evidence);

        var row = await FindAsync(project.Id, unit, field, ct);
        var inserting = row is null;
        if (row is null)
        {
            row = new ProjectSpecOverride { Id = Guid.NewGuid(), ProjectId = project.Id, UnitPath = unit, Field = field };
            _db.SpecOverrides.Add(row);
        }

        Write(row, value, fingerprint, setBy);

        // Saved with the choice, so a kind cleared by it cannot outlive a choice that failed to save.
        string? notice = null;
        if (field == SpecOverrideFields.Role)
        {
            var services = await _db.Services.Where(s => s.ProjectId == project.Id).ToListAsync(ct);
            notice = RoleChangeKindRule.Apply(services, unit, value, _time.GetUtcNow());
        }

        try
        {
            await _db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException) when (inserting)
        {
            // Two first saves of one field (a double click, two tabs) both looked, both found nothing
            // and both inserted; the unique index refused the second, and the user got a 500 for a
            // choice that was valid (plan item 1.30). The other writer's row is there now, so this
            // save becomes an update of it: last writer wins, exactly as two sequential saves would.
            // Retried once; a failure no competing row explains is not this race and is rethrown.
            _db.Entry(row).State = EntityState.Detached;
            var winner = await FindAsync(project.Id, unit, field, ct);
            if (winner is null)
                throw;

            row = winner;
            Write(row, value, fingerprint, setBy);
            await _db.SaveChangesAsync(ct);
        }

        // Whether it takes effect is the next detection's answer (a list, a deploy), not this one's: the
        // detection above was taken before the choice existed.
        return new SpecOverrideItem(
            row.UnitPath, row.Field, row.Value, row.SetBy, row.SetAt,
            RepositoryChangedSinceChosen: false, Status: null, evidence.ToArray(),
            StillApplies: null, NotAppliedReason: null, DetectionUnavailableReason: null, Notice: notice);
    }

    public async Task DeleteAsync(Project project, string? unitPath, string? field, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(project);
        var unit = RepositoryPath.Normalize(unitPath);
        field = field?.Trim() ?? string.Empty;
        var row = unit is null
            ? null
            : await _db.SpecOverrides.FirstOrDefaultAsync(
                o => o.ProjectId == project.Id && o.UnitPath == unit && o.Field == field, ct);
        if (row is null)
            throw new DeployAIException("override_not_found",
                $"There is no saved choice for {field} on '{UnitName(unit ?? unitPath ?? string.Empty)}'.");

        _db.SpecOverrides.Remove(row);
        await _db.SaveChangesAsync(ct);
    }

    private Task<ProjectSpecOverride?> FindAsync(Guid projectId, string unit, string field, CancellationToken ct) =>
        _db.SpecOverrides.FirstOrDefaultAsync(o => o.ProjectId == projectId && o.UnitPath == unit && o.Field == field, ct);

    private void Write(ProjectSpecOverride row, string value, string fingerprint, string setBy)
    {
        row.Value = value;
        row.EvidenceFingerprint = fingerprint;
        row.SetBy = setBy;
        row.SetAt = _time.GetUtcNow();
    }

    private static SpecOverrideItem Read(ProjectSpecOverride row, ProjectDetection detection)
    {
        if (detection.Result is not { } result)
            return Item(row, changed: null, status: null, [], stillApplies: null, notApplied: null,
                detection.FailureReason ?? "The repository could not be read.");

        var unit = RepositoryPath.Normalize(row.UnitPath) ?? row.UnitPath;
        if (SpecOverrideFields.IsQuestionField(row.Field))
            return ReadAnswer(row, detection, result, unit);

        var deployable = Deployable(result, unit);
        var state = deployable is null || !IsKnownField(row.Field) ? null : DetectionOverrides.FieldState(deployable, row.Field);
        var evidence = state?.Evidence ?? [];

        var applied = result.OverridesApplied.Any(o =>
            RepositoryPath.Normalize(o.UnitPath) == unit && string.Equals(o.Field, row.Field, StringComparison.Ordinal));
        if (!applied && deployable is null)
        {
            // Present, not deployable, and the user said not to deploy it: Apply accepts this silently
            // because the result already agrees, so it took effect. Compared against the same (empty)
            // evidence ApplyDeploy compares a deploy choice against.
            if (IsNotToDeploy(row) && result.Units.Any(u => RepositoryPath.Normalize(u.AppRoot) == unit))
                return Item(row,
                    changed: !string.Equals(row.EvidenceFingerprint, EvidenceFingerprint.Compute([]), StringComparison.Ordinal),
                    DetectionStatus.UserSet, evidence, stillApplies: true, null, null);

            // An inconclusive run that did not see the unit, or did not see it deploy, could not look.
            if (result.IsInconclusive)
                return Item(row, changed: null, status: null, evidence, stillApplies: null, notApplied: null,
                    $"DeployAI could not read enough of the repository at {result.CommitSha} to check this choice. "
                    + string.Join(" ", result.InconclusiveReasons));
        }

        if (!applied)
            return Item(row, changed: null, status: null, evidence, stillApplies: false, NotAppliedReason(result, unit, row), null);

        // A detected value carries its own flag. Role and deploy are not detected values, so the stored
        // fingerprint is compared against the same evidence Apply compared it against.
        var changed = state?.RepositoryChangedSinceChosen
            ?? !string.Equals(row.EvidenceFingerprint, EvidenceFingerprint.Compute(evidence), StringComparison.Ordinal);
        return Item(row, changed, state?.Status ?? DetectionStatus.UserSet, evidence, stillApplies: true, null, null);
    }

    /// <summary>
    /// A solution or angularProject choice, read against the question it answers: it rests on that
    /// question's evidence in the raw result (the applied result has closed the question), not on any
    /// one field of the unit.
    /// </summary>
    private static SpecOverrideItem ReadAnswer(ProjectSpecOverride row, ProjectDetection detection, DetectionResult result, string unit)
    {
        var applied = result.OverridesApplied.Any(o =>
            RepositoryPath.Normalize(o.UnitPath) == unit && string.Equals(o.Field, row.Field, StringComparison.Ordinal));
        if (!applied)
        {
            if (result.IsInconclusive && Question(result, unit, row.Field) is null)
                return Item(row, changed: null, status: null, [], stillApplies: null, notApplied: null,
                    $"DeployAI could not read enough of the repository at {result.CommitSha} to check this choice. "
                    + string.Join(" ", result.InconclusiveReasons));
            return Item(row, changed: null, status: null, [], stillApplies: false, NotAppliedReason(result, unit, row), null);
        }

        // Without the raw result the question is gone from view, and "could not check" is not "changed".
        var question = detection.RawResult is { } raw ? Question(raw, unit, row.Field) : null;
        var evidence = question is null ? Array.Empty<Evidence>() : DetectionOverrides.EvidenceFor(question, row.Value);
        bool? changed = question is null
            ? null
            : !string.Equals(row.EvidenceFingerprint, EvidenceFingerprint.Compute(evidence), StringComparison.Ordinal);
        return Item(row, changed, DetectionStatus.UserSet, evidence, stillApplies: true, null, null);
    }

    private static Ambiguity? Question(DetectionResult result, string unit, string field) =>
        result.Ambiguities.FirstOrDefault(a =>
            string.Equals(a.Field, field, StringComparison.Ordinal) && RepositoryPath.Normalize(a.UnitPath) == unit);

    private static string NotAppliedReason(DetectionResult result, string unit, ProjectSpecOverride row)
    {
        var question = result.Ambiguities.FirstOrDefault(a =>
            string.Equals(a.Field, row.Field, StringComparison.Ordinal) && RepositoryPath.Normalize(a.UnitPath) == unit);
        if (question is not null)
            return question.Reason;

        var notDeployed = result.OverridesApplied.Any(o =>
            RepositoryPath.Normalize(o.UnitPath) == unit
            && o.Field == SpecOverrideFields.Deploy
            && string.Equals(o.Value?.Trim(), SpecOverrideFields.DeployFalse, StringComparison.OrdinalIgnoreCase));
        return notDeployed
            ? $"You chose not to deploy '{UnitName(unit)}'; this choice waits until it deploys again."
            : $"This choice did not take effect at commit {result.CommitSha}.";
    }

    private static bool IsNotToDeploy(ProjectSpecOverride row) =>
        row.Field == SpecOverrideFields.Deploy
        && string.Equals(row.Value?.Trim(), SpecOverrideFields.DeployFalse, StringComparison.OrdinalIgnoreCase);

    private static SpecOverrideItem Item(
        ProjectSpecOverride row, bool? changed, DetectionStatus? status, IReadOnlyList<Evidence> evidence,
        bool? stillApplies, string? notApplied, string? unavailable) =>
        new(row.UnitPath, row.Field, row.Value, row.SetBy, row.SetAt, changed, status, evidence.ToArray(),
            stillApplies, notApplied, unavailable);

    private static DeployableUnit? Deployable(DetectionResult result, string unit) =>
        result.Deployables.FirstOrDefault(d => RepositoryPath.Normalize(d.AppRoot) == unit);

    private static bool IsKnownField(string field) => SpecOverrideFields.All.Contains(field, StringComparer.Ordinal);

    private static string RefOf(Project project, string? gitRef) =>
        string.IsNullOrWhiteSpace(gitRef) ? project.DefaultBranch : gitRef.Trim();

    private static string UnitName(string unit) => unit.Length == 0 ? "the repository root" : unit;
}
