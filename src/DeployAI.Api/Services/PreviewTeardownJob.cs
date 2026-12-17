using DeployAI.Core.AppSpec;
using DeployAI.Core.Providers;
using DeployAI.Data;
using DeployAI.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace DeployAI.Api.Services;

/// <summary>
/// Tears down preview environments that are due (plan item 5.7, doc 14 DD-11 and §3.6): everything Coolify
/// lists in the preview's environment is deleted with its volumes, then the environment, and the preview
/// is marked removed only once a fresh listing shows nothing left.
/// </summary>
/// <remarks>
/// <para>
/// Hourly, and once on demand: the pull-request-closed path enqueues
/// <see cref="RunForEnvironmentAsync(Guid)"/>; the sweep (<see cref="RunAsync"/>) picks up every preview
/// whose <see cref="DeployEnvironment.ExpiresAt"/> has passed (owner decision D-O: PR closed or merged,
/// or 7 days after its last push — whoever sets the expiry decides which). A teardown that only ran when
/// the PR closed would never run again after one failed delete, which is the "fix lands only at creation"
/// shape CLAUDE.md records six times; the sweep is what makes a partial teardown converge.
/// </para>
/// <para>
/// Only <see cref="EnvironmentKindValues.Preview"/> rows are ever torn down, and only through a Coolify
/// environment named exactly <c>pr-&lt;n&gt;</c> for the preview's own pull request. A row whose recorded
/// Coolify name is anything else — <c>production</c> above all — is refused and says so, because the
/// listing deletes whatever it finds, including things DeployAt never recorded.
/// </para>
/// <para>
/// Every attempt writes <see cref="DeployEnvironment.TeardownNote"/>, which the project's environments
/// list returns: what was deleted, what is still there by name, or what stopped DeployAt looking.
/// </para>
/// </remarks>
public sealed class PreviewTeardownJob
{
    internal const string RemovedState = "removed";
    private const int NoteMaxLength = 2000;
    private const int ProjectMissingRunsBeforeRemoved = 3;

    private readonly DeployAIDbContext _db;
    private readonly IProviderFactory _providerFactory;
    private readonly IProviderCredentialTokenService _tokens;
    private readonly TimeProvider _clock;
    private readonly ILogger<PreviewTeardownJob> _logger;

    public PreviewTeardownJob(
        DeployAIDbContext db,
        IProviderFactory providerFactory,
        IProviderCredentialTokenService tokens,
        TimeProvider clock,
        ILogger<PreviewTeardownJob> logger)
    {
        _db = db;
        _providerFactory = providerFactory;
        _tokens = tokens;
        _clock = clock;
        _logger = logger;
    }

    /// <summary>Hourly entry point: tears down every due preview. One failing preview never stops the others.</summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var now = _clock.GetUtcNow();
        // Expiry is filtered in memory: the candidate set is previews only, and SQLite cannot compare
        // DateTimeOffset in a query.
        var due = (await _db.Environments.AsNoTracking()
                .Where(e => e.Kind == EnvironmentKindValues.Preview && e.RemovedAt == null)
                .Select(e => new { e.Id, e.ExpiresAt })
                .ToListAsync(cancellationToken))
            .Where(e => e.ExpiresAt is { } expiresAt && expiresAt <= now)
            .Select(e => e.Id)
            .ToList();

        foreach (var environmentId in due)
        {
            await RunForEnvironmentAsync(environmentId, cancellationToken);
        }
    }

    /// <summary>Tears one preview down now, whatever its expiry. For Hangfire's expression (no optional arguments).</summary>
    public Task RunForEnvironmentAsync(Guid environmentId) => RunForEnvironmentAsync(environmentId, CancellationToken.None);

    /// <summary>
    /// Tears one preview down now, whatever its expiry. A no-op for a removed preview and for anything that
    /// is not a preview. Never throws for a provider or credential failure: it records it on the preview and
    /// the hourly sweep tries again.
    /// </summary>
    public async Task RunForEnvironmentAsync(Guid environmentId, CancellationToken cancellationToken)
    {
        try
        {
            await TeardownAsync(environmentId, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Tearing down preview environment {EnvironmentId} failed; the next hourly run retries", environmentId);
            await TryRecordAsync(environmentId,
                $"Could not check: the teardown stopped on an error ({ex.GetType().Name}). Nothing was marked removed; the next hourly run tries again.",
                cancellationToken);
        }
    }

    private async Task TeardownAsync(Guid environmentId, CancellationToken cancellationToken)
    {
        var environment = await _db.Environments.FirstOrDefaultAsync(e => e.Id == environmentId, cancellationToken);
        if (environment is null || environment.RemovedAt is not null)
        {
            return;
        }

        if (!string.Equals(environment.Kind, EnvironmentKindValues.Preview, StringComparison.Ordinal))
        {
            // Production and staging are never torn down, whatever their expiry says — and nothing is
            // written to them either.
            _logger.LogWarning(
                "Refused to tear down environment {EnvironmentId}: it is a {Kind} environment, not a preview",
                environmentId, environment.Kind);
            return;
        }

        if (RefusalReason(environment) is { } refusal)
        {
            _logger.LogWarning("Refused to tear down preview {EnvironmentId}: {Reason}", environmentId, refusal);
            await SaveNoteAsync(environment, $"Refused: {refusal}", cancellationToken);
            return;
        }

        var environmentName = ExpectedName(environment.PullRequestNumber!.Value);

        var placement = await ResolvePlacementAsync(environment, cancellationToken);
        if (placement.Error is { } placementError)
        {
            await SaveNoteAsync(environment, $"Could not check {environmentName}: {placementError} The next hourly run tries again.", cancellationToken);
            return;
        }

        if (_providerFactory.GetProvider(ProviderNameValues.Coolify) is not IProviderEnvironmentTeardown teardown)
        {
            await SaveNoteAsync(environment, $"Could not check {environmentName}: this Coolify provider cannot tear environments down.", cancellationToken);
            return;
        }

        var credential = await _db.ProviderCredentials.FirstAsync(c => c.Id == placement.CredentialId, cancellationToken);
        var credentials = new ProviderCredentials(await _tokens.GetTokenAsync(credential, cancellationToken));
        var projectUuid = placement.CoolifyProjectUuid!;

        var before = await teardown.ListEnvironmentResourcesAsync(credentials, projectUuid, environmentName, cancellationToken);
        if (before.Outcome == ProviderEnvironmentListingOutcome.ProjectAbsent)
        {
            // Owner decision D-P: with the whole Coolify project gone there is nothing left to clean up, and
            // without this the preview was retried every hour forever. One 404 could be a passing fault, so
            // only the third run in a row is believed.
            environment.TeardownProjectMissingRuns++;
            if (environment.TeardownProjectMissingRuns >= ProjectMissingRunsBeforeRemoved)
            {
                await MarkRemovedAsync(environment,
                    $"Removed: the Coolify project holding {environmentName} is gone. {before.Detail} Coolify has not found it on {ProjectMissingRunsBeforeRemoved} runs in a row, so nothing is left on Coolify to clean up.",
                    cancellationToken);
                return;
            }

            await SaveNoteAsync(environment,
                $"Could not check {environmentName}: {before.Detail} ({environment.TeardownProjectMissingRuns} of {ProjectMissingRunsBeforeRemoved} runs in a row before the preview is marked removed.)",
                cancellationToken);
            return;
        }

        environment.TeardownProjectMissingRuns = 0;
        if (before.Outcome == ProviderEnvironmentListingOutcome.CouldNotCheck)
        {
            await SaveNoteAsync(environment,
                $"Could not check {environmentName}: {before.Detail} Nothing was deleted or marked removed; the next hourly run tries again.",
                cancellationToken);
            return;
        }

        var deleted = new List<string>();
        var failed = new List<string>();
        if (before.Outcome == ProviderEnvironmentListingOutcome.Listed)
        {
            foreach (var resource in before.Resources)
            {
                var step = await teardown.DeleteEnvironmentResourceAsync(credentials, resource, cancellationToken);
                (step.Succeeded ? deleted : failed).Add(step.Succeeded ? resource.Name : step.Detail);
            }

            var environmentStep = await teardown.DeleteEnvironmentAsync(credentials, projectUuid, environmentName, cancellationToken);
            if (!environmentStep.Succeeded)
            {
                failed.Add(environmentStep.Detail);
            }
        }

        // Verified by listing: a delete Coolify accepted is not proof the thing is gone.
        var after = await teardown.ListEnvironmentResourcesAsync(credentials, projectUuid, environmentName, cancellationToken);
        var did = deleted.Count == 0 ? "" : $"Deleted {string.Join(", ", deleted)}. ";
        var problems = failed.Count == 0 ? "" : $"{string.Join(" ", failed)} ";

        switch (after.Outcome)
        {
            case ProviderEnvironmentListingOutcome.EnvironmentAbsent:
                await MarkRemovedAsync(environment,
                    before.Outcome == ProviderEnvironmentListingOutcome.EnvironmentAbsent
                        ? $"Removed: Coolify already lists no environment {environmentName}, so nothing was left to delete."
                        : $"Removed: {did}Environment {environmentName} deleted, and Coolify lists nothing left.",
                    cancellationToken);
                return;

            case ProviderEnvironmentListingOutcome.CouldNotCheck:
            case ProviderEnvironmentListingOutcome.ProjectAbsent:
                await SaveNoteAsync(environment,
                    $"{did}{problems}Could not check whether anything is left: {after.Detail} Not marked removed; the next hourly run tries again.",
                    cancellationToken);
                return;

            default:
                var left = after.Resources.Count == 0
                    ? $"environment {environmentName} itself is still listed"
                    : $"still in {environmentName}: {string.Join(", ", after.Resources.Select(r => $"{r.Name} ({r.Kind.ToString().ToLowerInvariant()})"))}";
                await SaveNoteAsync(environment,
                    $"Not finished: {left}. {did}{problems}The next hourly run tries again.",
                    cancellationToken);
                return;
        }
    }

    /// <summary>
    /// Why this preview must not be torn down through its recorded Coolify environment, or null. The listing
    /// deletes everything it finds, so the name it lists must be this preview's own and nothing else.
    /// </summary>
    internal static string? RefusalReason(DeployEnvironment environment)
    {
        if (environment.PullRequestNumber is not { } pr)
        {
            return "this preview has no pull request number, so its Coolify environment cannot be named with certainty.";
        }

        var expected = ExpectedName(pr);
        var recorded = environment.CoolifyEnvironmentName ?? expected;
        if (string.Equals(recorded, "production", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(recorded, expected, StringComparison.Ordinal))
        {
            return $"the recorded Coolify environment '{recorded}' is not this preview's own '{expected}', so nothing in it was deleted.";
        }

        return null;
    }

    private static string ExpectedName(int pullRequestNumber) => $"pr-{pullRequestNumber}";

    private sealed record Placement(Guid CredentialId, string? CoolifyProjectUuid, string? Error);

    /// <summary>
    /// The Coolify connection and project the preview lives in: from its own targets (removed ones too, so a
    /// retry after a half-finished run still finds them), else from the project's other Coolify targets —
    /// one Coolify project holds all of a project's environments (DD-11).
    /// </summary>
    private async Task<Placement> ResolvePlacementAsync(DeployEnvironment environment, CancellationToken cancellationToken)
    {
        var coolify = _db.DeployTargets.IgnoreQueryFilters()
            .Where(t => t.ProjectId == environment.ProjectId &&
                        t.ProviderName == ProviderNameValues.Coolify &&
                        t.CoolifyProjectUuid != null);

        var candidates = await coolify.Where(t => t.EnvironmentId == environment.Id)
            .Select(t => new { t.CredentialId, t.CoolifyProjectUuid })
            .Distinct()
            .ToListAsync(cancellationToken);
        if (candidates.Count == 0)
        {
            candidates = await coolify.Where(t => t.RemovedAt == null)
                .Select(t => new { t.CredentialId, t.CoolifyProjectUuid })
                .Distinct()
                .ToListAsync(cancellationToken);
        }

        return candidates.Count switch
        {
            0 => new Placement(Guid.Empty, null, "no Coolify project is recorded for this app."),
            1 => new Placement(candidates[0].CredentialId, candidates[0].CoolifyProjectUuid, null),
            _ => new Placement(Guid.Empty, null, "this app's targets name more than one Coolify project or connection, so which one holds the preview is not certain.")
        };
    }

    private async Task MarkRemovedAsync(DeployEnvironment environment, string note, CancellationToken cancellationToken)
    {
        var now = _clock.GetUtcNow();
        environment.RemovedAt = now;
        environment.State = RemovedState;

        // Soft-removed (owner decision D-G): never deployed again, but their runs stay in history.
        // Read past the query filter: since plan 5.4 every preview target is hidden from normal reads, so an
        // Include of the project's targets returned none of them and a torn-down preview kept live targets.
        var project = await _db.Projects.FirstAsync(p => p.Id == environment.ProjectId, cancellationToken);
        var previewTargets = await _db.DeployTargets.IgnoreQueryFilters()
            .Where(t => t.EnvironmentId == environment.Id && t.RemovedAt == null)
            .ToListAsync(cancellationToken);
        foreach (var target in previewTargets)
        {
            await _db.SoftRemoveTargetAsync(project, target, now, cancellationToken);
        }

        // The preview's own databases (plan item 5.5) went with its Coolify environment; a row kept would
        // name a database that no longer exists. Their targets above stay, soft-removed, for the history.
        _db.Datastores.RemoveRange(await _db.Datastores.IgnoreQueryFilters()
            .Where(d => d.EnvironmentId == environment.Id)
            .ToListAsync(cancellationToken));

        await SaveNoteAsync(environment, note, cancellationToken);
        _logger.LogInformation("Preview environment {EnvironmentId} torn down", environment.Id);
    }

    private async Task SaveNoteAsync(DeployEnvironment environment, string note, CancellationToken cancellationToken)
    {
        var now = _clock.GetUtcNow();
        environment.TeardownNote = note.Length > NoteMaxLength ? note[..(NoteMaxLength - 1)] + "…" : note;
        environment.TeardownAttemptedAt = now;
        environment.UpdatedAt = now;
        await _db.SaveChangesAsync(cancellationToken);
    }

    private async Task TryRecordAsync(Guid environmentId, string note, CancellationToken cancellationToken)
    {
        try
        {
            _db.ChangeTracker.Clear();
            var environment = await _db.Environments.FirstOrDefaultAsync(e => e.Id == environmentId, cancellationToken);
            if (environment is { RemovedAt: null, Kind: EnvironmentKindValues.Preview })
            {
                await SaveNoteAsync(environment, note, cancellationToken);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not record the teardown failure on preview environment {EnvironmentId}", environmentId);
        }
    }
}
