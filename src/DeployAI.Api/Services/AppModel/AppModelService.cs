using DeployAI.Api.Services.Detection;
using DeployAI.Core.AppSpec;
using DeployAI.Core.Deployments;
using DeployAI.Core.Detection;
using DeployAI.Core.Providers;
using DeployAI.Data;
using DeployAI.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace DeployAI.Api.Services.AppModel;

/// <summary>What one app-model sync did.</summary>
/// <param name="CreatedServices">The names of the services this sync created.</param>
/// <param name="TargetsAttached">How many deploy targets this sync gave an environment or a service.</param>
/// <param name="Notes">What the user should read, in words, for the deploy log.</param>
/// <param name="NoLongerDeclared">
/// The names of the declared services the repository was read in full and no longer declares; empty when
/// none is, and also when the repository could not be read in full (a declaration missing from a partial
/// read may only be unseen, so it is never reported as gone).
/// </param>
public sealed record AppModelSyncResult(
    IReadOnlyList<string> CreatedServices,
    int TargetsAttached,
    IReadOnlyList<string> Notes,
    IReadOnlyList<string>? NoLongerDeclared = null)
{
    /// <inheritdoc cref="AppModelSyncResult" path="/param[@name='NoLongerDeclared']"/>
    public IReadOnlyList<string> NoLongerDeclared { get; init; } = NoLongerDeclared ?? [];

    /// <summary>
    /// True only when the repository's declared workers and cron jobs were read in full, so
    /// <see cref="NoLongerDeclared"/> is an answer; false when they could not be (or were not) looked
    /// at, and an empty <see cref="NoLongerDeclared"/> then means "could not look", not "nothing gone".
    /// </summary>
    public bool DeclarationsRead { get; init; }
}

/// <summary>
/// Puts a project on the service/environment model (doc 14 §3.7, plan item 3.5): one
/// <c>production</c> environment, a service per deployable target, and a service per worker or cron
/// job the repository declares.
/// </summary>
public interface IAppModelService
{
    /// <summary>
    /// Brings <paramref name="project"/>'s environments and services up to date with its targets and
    /// with what the repository declares at <paramref name="gitRef"/>. Idempotent: a second call with
    /// nothing changed writes nothing. Advisory: never throws for a failure of its own; the failure is
    /// logged and returned as a note.
    /// </summary>
    Task<AppModelSyncResult> EnsureAsync(Project project, string gitRef, CancellationToken ct);
}

/// <inheritdoc cref="IAppModelService"/>
/// <remarks>
/// <para>
/// Runs on every deploy, not once at creation. A one-shot backfill reaches only the projects that
/// existed when it ran; the standing rule's five same-day incidents were all an operation that ran at
/// creation and never again. Here a project made before the app model gets it on its next deploy, and
/// a target added later gets its service then.
/// </para>
/// <para>
/// Nothing is ever deleted or renamed. A declared service whose declaration disappeared is kept with a
/// note: deleting a service needs the user's consent (DD-7), and a service's name is what references
/// resolve against.
/// </para>
/// </remarks>
public sealed class AppModelService(
    DeployAIDbContext db,
    IDetectionService detection,
    ILogger<AppModelService> logger) : IAppModelService
{
    /// <summary>The name of the environment every project has.</summary>
    public const string ProductionName = "production";

    /// <summary>The state every environment this phase creates is in.</summary>
    public const string ActiveState = "active";

    internal const string CouldNotLookNote =
        "DeployAt could not read the repository, so declared workers and cron jobs were not checked";

    public async Task<AppModelSyncResult> EnsureAsync(Project project, string gitRef, CancellationToken ct)
    {
        try
        {
            try
            {
                return await SyncAsync(project, gitRef, ct);
            }
            catch (DbUpdateException ex)
            {
                // Two triggers of one project at once (a double click, a push webhook beside a manual
                // deploy) both found no production environment and both inserted one; the unique index
                // refused the second. The winner's rows are there now, so the loser drops what it added,
                // re-reads, and finds them: retried once, as SpecOverrideService does (plan item 1.30).
                logger.LogInformation(ex, "App model sync for project {ProjectId} lost a race; retrying once", project.Id);
                await DiscardPendingAsync(project.Id, readStoredTargets: true, ct);
                return await SyncAsync(project, gitRef, ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Advisory: the app model is not yet what a deploy reads, so failing to record it must not
            // stop a deploy that would otherwise succeed. What it left pending is dropped, or the
            // caller's next save (the deployment row) would try to write it again and fail with it.
            logger.LogWarning(ex, "App model sync failed for project {ProjectId}", project.Id);
            try
            {
                await DiscardPendingAsync(project.Id, readStoredTargets: false, ct);
            }
            catch (Exception discardFailure) when (discardFailure is not OperationCanceledException)
            {
                logger.LogWarning(discardFailure, "Could not discard the app model sync's pending changes for project {ProjectId}", project.Id);
            }

            return new AppModelSyncResult([], 0,
            [
                "DeployAt could not record this app's services and environment this time; the deploy goes ahead without it."
            ]);
        }
    }

    private async Task<AppModelSyncResult> SyncAsync(Project project, string gitRef, CancellationToken ct)
    {
        var notes = new List<string>();
        var created = new List<string>();
        var noLongerDeclared = new List<string>();
        var now = DateTimeOffset.UtcNow;

        // Read from the store rather than the project's navigation: a caller may have loaded the
        // project without its targets, and identity resolution hands back the instances it tracks.
        var targets = await db.DeployTargets
            .Where(t => t.ProjectId == project.Id)
            .ToListAsync(ct);

        var production = await db.Environments
            .FirstOrDefaultAsync(e => e.ProjectId == project.Id && e.Name == ProductionName, ct);
        if (production is null)
        {
            production = new DeployEnvironment
            {
                Id = Guid.NewGuid(),
                ProjectId = project.Id,
                Name = ProductionName,
                Kind = EnvironmentKindValues.Production,
                State = ActiveState,
                CreatedAt = now
            };
            db.Environments.Add(production);
        }

        var services = await db.Services
            .Where(s => s.ProjectId == project.Id)
            .ToListAsync(ct);
        var taken = new HashSet<string>(services.Select(s => s.Name), StringComparer.OrdinalIgnoreCase);

        var attached = 0;
        foreach (var target in targets.OrderBy(t => t.CreatedAt).ThenBy(t => t.Id))
        {
            var changed = false;

            // Databases and buckets live in the environment too, but get no service: until the
            // datastore table lands they are named by engine (plan item 3.9).
            if (target.EnvironmentId is null)
            {
                target.EnvironmentId = production.Id;
                changed = true;
            }

            var config = DeployTargetConfig.Parse(target.ConfigJson);
            if (config.IsDeployableTarget && target.ServiceId is null)
            {
                var service = new Service
                {
                    Id = Guid.NewGuid(),
                    ProjectId = project.Id,
                    Name = ServiceNaming.Suggest(BaseName(config), config.DetectionUnitPath, taken),
                    Kind = ServiceKindValues.ToValue(KindOf(config)),
                    UnitPath = config.DetectionUnitPath,
                    Origin = Service.Origins.Target,
                    ConfirmedAt = now,
                    CreatedAt = now,
                    UpdatedAt = now
                };
                db.Services.Add(service);
                services.Add(service);
                taken.Add(service.Name);
                created.Add(service.Name);
                target.ServiceId = service.Id;
                changed = true;
            }

            if (changed)
                attached++;
        }

        foreach (var service in services.Where(s => s.Origin == Service.Origins.Target))
            ApplyTargetServiceRules(service, now);

        if (db.ChangeTracker.HasChanges())
            await db.SaveChangesAsync(ct);

        var declarationsRead = await SyncDeclaredProcessesAsync(project, gitRef, services, taken, created, notes, noLongerDeclared, now, ct);

        if (db.ChangeTracker.HasChanges())
            await db.SaveChangesAsync(ct);

        return new AppModelSyncResult(created, attached, notes, noLongerDeclared) { DeclarationsRead = declarationsRead };
    }

    /// <summary>
    /// Adopts the workers and cron jobs the repository declares as services of their own. Only an
    /// explicit declaration is adopted: a Go binary whose role is inferred from its directory name
    /// (<c>cmd/migrate</c>) is a guess, and a guessed service would be run on a schedule nobody chose.
    /// </summary>
    private async Task<bool> SyncDeclaredProcessesAsync(
        Project project,
        string gitRef,
        List<Service> services,
        HashSet<string> taken,
        List<string> created,
        List<string> notes,
        List<string> noLongerDeclared,
        DateTimeOffset now,
        CancellationToken ct)
    {
        IReadOnlyList<DeclaredProcess>? processes;
        bool partial;
        try
        {
            var detected = await detection.DetectAsync(project, gitRef, ct);
            if (detected.Result is null)
            {
                notes.Add(CouldNotLookNote + Reason(detected.FailureReason));
                return false;
            }

            processes = detected.Result.Processes;
            partial = detected.Result.IsInconclusive;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Detection failed during the app model sync for project {ProjectId}", project.Id);
            notes.Add(CouldNotLookNote + ".");
            return false;
        }

        if (processes is null)
        {
            // A stored result from a pipeline that never looked for declared processes: "none found"
            // would be a confident answer to a question nobody asked the repository.
            notes.Add("DeployAt's reading of this repository predates declared workers and cron jobs, so they were not checked.");
            return false;
        }

        var stillDeclared = new HashSet<(string Unit, string Name)>();
        foreach (var process in processes)
        {
            var declaration = process.Evidence
                .Where(e => e.Tier >= EvidenceTiers.ExplicitConfig)
                .Select(e => e.Path)
                .FirstOrDefault();
            if (declaration is null || process.Role is not (UnitRole.Worker or UnitRole.Job))
                continue;

            stillDeclared.Add((process.UnitPath ?? string.Empty, process.Name));

            string? schedule = null;
            if (process.Role == UnitRole.Job)
            {
                schedule = process.Schedule is { Status: DetectionStatus.Detected, Value: { } value } && !string.IsNullOrWhiteSpace(value)
                    ? value
                    : null;
                if (schedule is null)
                {
                    notes.Add(
                        $"Your {declaration} declares a job '{process.Name}' ({process.Command}) with no schedule, so DeployAt " +
                        $"has not recorded it. Give it a schedule in {declaration} to have it recorded as a cron job.");
                    continue;
                }
            }

            var kind = ServiceKindValues.ToValue(process.Role == UnitRole.Job ? ServiceKind.Cron : ServiceKind.Worker);
            var existing = services.FirstOrDefault(s =>
                string.Equals(s.UnitPath ?? string.Empty, process.UnitPath ?? string.Empty, StringComparison.Ordinal) &&
                string.Equals(s.ProcessName, process.Name, StringComparison.Ordinal));
            var service = existing;
            if (service is null)
            {
                // Recorded unconfirmed: a declaration in the repository is not the user's consent to
                // start a process on their server (plan item 3.12).
                service = new Service
                {
                    Id = Guid.NewGuid(),
                    ProjectId = project.Id,
                    Name = ServiceNaming.Suggest(process.Name, process.UnitPath, taken),
                    Kind = kind,
                    UnitPath = process.UnitPath,
                    Origin = Service.Origins.Declared,
                    ProcessName = process.Name,
                    StartCommand = process.Command,
                    CronSchedule = schedule,
                    CreatedAt = now,
                    UpdatedAt = now
                };
                db.Services.Add(service);
                services.Add(service);
                taken.Add(service.Name);
                created.Add(service.Name);
            }
            else if (existing.Origin == Service.Origins.Declared)
            {
                // The declaration is the source of a declared service's command and schedule; a
                // changed Procfile line changes what is recorded. The name never changes, a kind the
                // user chose is never overwritten, and the confirmation stays: the user agreed to run
                // this process, and a new flag on its command is not a new process.
                var effectiveKind = existing.UserKind ?? kind;
                if (existing.Kind != effectiveKind || existing.StartCommand != process.Command || existing.CronSchedule != schedule)
                {
                    existing.Kind = effectiveKind;
                    existing.StartCommand = process.Command;
                    existing.CronSchedule = schedule;
                    existing.UpdatedAt = now;
                }
            }

            var confirmed = service.ConfirmedAt is not null;
            notes.Add(schedule is null
                ? $"Your {declaration} declares a worker '{process.Name}' ({process.Command})" + (confirmed
                    ? $", which will run as worker '{service.Name}'."
                    : ". DeployAt has recorded it. Confirm it in Settings → Services to run it.")
                : $"Your {declaration} declares a cron job '{process.Name}' ({process.Command}) on the schedule '{schedule}'" + (confirmed
                    ? $", which is scheduled as '{service.Name}'."
                    : ". DeployAt has recorded it. Confirm it in Settings → Services to schedule it."));
        }

        if (partial)
        {
            // Part of the repository could not be read, so a declaration missing from this result may
            // only be unseen. Saying "no longer declared" would turn a blind spot into a confident answer.
            notes.Add("DeployAt could not read all of the repository, so the declared workers and cron jobs above may be incomplete.");
            return false;
        }

        foreach (var orphan in services.Where(s =>
                     s.Origin == Service.Origins.Declared &&
                     s.ProcessName is not null &&
                     !stillDeclared.Contains((s.UnitPath ?? string.Empty, s.ProcessName))))
        {
            // The reconcile (plan item 3.16) offers its application for removal behind consent; it reads
            // the orphan from here, so "no longer declared" has one answer, given only after a full read.
            noLongerDeclared.Add(orphan.Name);
            notes.Add(
                $"The {(orphan.Kind == ServiceKindValues.Cron ? "cron job" : "worker")} '{orphan.Name}' is no longer declared in " +
                $"the repository{(string.IsNullOrEmpty(orphan.UnitPath) ? "" : $" under {orphan.UnitPath}")}. DeployAt has kept it; " +
                "removing a service needs your go-ahead.");
        }

        return true;
    }

    /// <summary>
    /// Drops what this sync added and puts the targets' two links back: to what the store holds when
    /// retrying a lost race (the winner's links), or to what they were before when giving up.
    /// </summary>
    private async Task DiscardPendingAsync(Guid projectId, bool readStoredTargets, CancellationToken ct)
    {
        foreach (var entry in db.ChangeTracker.Entries().ToList())
        {
            switch (entry.Entity)
            {
                case Service or DeployEnvironment when entry.State == EntityState.Added:
                    entry.State = EntityState.Detached;
                    break;
                case Service when entry.State == EntityState.Modified:
                    if (readStoredTargets)
                        await entry.ReloadAsync(ct);
                    else
                        entry.State = EntityState.Unchanged;
                    break;
                case DeployTarget target when target.ProjectId == projectId && entry.State != EntityState.Added:
                    var stored = readStoredTargets ? await entry.GetDatabaseValuesAsync(ct) : null;
                    foreach (var name in new[] { nameof(DeployTarget.ServiceId), nameof(DeployTarget.EnvironmentId) })
                    {
                        var property = entry.Property(name);
                        var value = stored is null ? property.OriginalValue : stored[name];
                        property.CurrentValue = value;
                        property.OriginalValue = value;
                        property.IsModified = false;
                    }

                    break;
            }
        }
    }

    /// <summary>
    /// A service made from a deploy target is the app the user already chose to deploy, so it is
    /// confirmed; and a kind the user chose is what it is. Applied to every such service on every sync
    /// rather than at creation: migration 17 adds the confirmation with no backfill, so a service stored
    /// before it is confirmed here, on its project's next deploy.
    /// </summary>
    private static void ApplyTargetServiceRules(Service service, DateTimeOffset now)
    {
        var changed = false;
        if (service.ConfirmedAt is null)
        {
            service.ConfirmedAt = now;
            changed = true;
        }

        if (service.UserKind is { } userKind && service.Kind != userKind)
        {
            service.Kind = userKind;
            changed = true;
        }

        if (changed)
            service.UpdatedAt = now;
    }

    private static string BaseName(DeployTargetConfig config)
    {
        if (config.IsComposeTarget)
            return ServiceNaming.Compose;
        if (string.Equals(config.Role, DeploymentPartRoles.Server, StringComparison.OrdinalIgnoreCase))
            return ServiceNaming.Server;
        if (string.Equals(config.Role, DeploymentPartRoles.Website, StringComparison.OrdinalIgnoreCase))
            return ServiceNaming.Website;
        return ServiceNaming.Compose;
    }

    /// <summary>
    /// A website is <see cref="ServiceKind.Static"/> when it is served as built files: Coolify's static
    /// build pack, or an output directory with no start command from a framework the shared list does
    /// not call server-rendered. Everything else that deploys listens on a port.
    /// </summary>
    internal static ServiceKind KindOf(DeployTargetConfig config)
    {
        if (config.IsComposeTarget)
            return ServiceKind.Web;
        if (!string.Equals(config.Role, DeploymentPartRoles.Website, StringComparison.OrdinalIgnoreCase))
            return ServiceKind.Web;

        if (config.AdditionalProperties is { } extra &&
            extra.TryGetValue("coolifyBuildPack", out var buildPack) &&
            buildPack.ValueKind == System.Text.Json.JsonValueKind.String &&
            string.Equals(buildPack.GetString(), CoolifyBuildPackValues.Static, StringComparison.OrdinalIgnoreCase))
        {
            return ServiceKind.Static;
        }

        return !string.IsNullOrWhiteSpace(config.OutputDirectory) &&
               string.IsNullOrWhiteSpace(config.StartCommand) &&
               !SsrFrontendFrameworks.Inlines(config.Framework)
            ? ServiceKind.Static
            : ServiceKind.Web;
    }

    private static string Reason(string? reason) =>
        string.IsNullOrWhiteSpace(reason) ? "." : $": {reason.Trim().TrimEnd('.')}.";
}
