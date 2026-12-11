using DeployAI.Api.Controllers;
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

    /// <summary>
    /// The production environment this sync ensured; null when the sync failed, and a deployment that
    /// records null deployed to production all the same.
    /// </summary>
    public Guid? EnvironmentId { get; init; }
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
                CreatedAt = now,
                UpdatedAt = now
            };
            db.Environments.Add(production);
        }

        MapToCoolify(production, targets, now);

        var services = await db.Services
            .Where(s => s.ProjectId == project.Id)
            .ToListAsync(ct);
        var taken = new HashSet<string>(services.Select(s => s.Name), StringComparer.OrdinalIgnoreCase);

        var attached = 0;
        foreach (var target in targets.OrderBy(t => t.CreatedAt).ThenBy(t => t.Id))
        {
            var changed = false;

            // Databases and buckets live in the environment too, but get no service: a database gets a
            // datastore row instead (plan item 3.30, below).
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
        {
            var own = targets.FirstOrDefault(t => t.ServiceId == service.Id);
            ApplyTargetServiceRules(service, own is null ? null : DeployTargetConfig.Parse(own.ConfigJson), now);
        }

        // Services and datastores share one namespace in the spec: a reference names either.
        var datastores = await db.Datastores
            .Where(d => d.ProjectId == project.Id)
            .ToListAsync(ct);
        var datastoreNames = new HashSet<string>(taken.Concat(datastores.Select(d => d.Name)), StringComparer.OrdinalIgnoreCase);
        SyncTargetDatastores(project, targets, datastores, datastoreNames, now);

        if (db.ChangeTracker.HasChanges())
            await db.SaveChangesAsync(ct);

        var (declarationsRead, detected) = await SyncDeclaredProcessesAsync(project, gitRef, services, taken, created, notes, noLongerDeclared, now, ct);
        if (detected is not null)
        {
            SyncDeclaredDatastores(project, detected, datastores, datastoreNames, taken, notes, now);
            var volumes = await db.Volumes
                .Where(v => v.ProjectId == project.Id)
                .ToListAsync(ct);
            SyncDeclaredVolumes(project, detected, targets, services, volumes, notes, now);
        }

        if (db.ChangeTracker.HasChanges())
            await db.SaveChangesAsync(ct);

        return new AppModelSyncResult(created, attached, notes, noLongerDeclared)
        {
            DeclarationsRead = declarationsRead,
            EnvironmentId = production.Id
        };
    }

    /// <summary>
    /// Records which Coolify environment production maps to (DD-11, plan item 5.1): by name, the one
    /// the reconcile ensures (<see cref="ProductionName"/>), and by uuid, the one the project's Coolify
    /// targets have recorded — only when they agree, because two answers recorded as one is a guess.
    /// </summary>
    /// <remarks>
    /// Runs every deploy, so a production the migration made before any target had recorded its
    /// placement is completed once one has, on the same row. Touches <c>UpdatedAt</c> only when something
    /// changed, so a deploy with nothing new writes nothing.
    /// </remarks>
    private static void MapToCoolify(DeployEnvironment production, IReadOnlyList<DeployTarget> targets, DateTimeOffset now)
    {
        var coolify = targets
            .Where(t => string.Equals(t.ProviderName, ProviderNameValues.Coolify, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (coolify.Count == 0)
            return;

        var changed = false;
        if (production.CoolifyEnvironmentName is null)
        {
            production.CoolifyEnvironmentName = ProductionName;
            changed = true;
        }

        var recorded = coolify
            .Select(t => t.CoolifyEnvironmentUuid)
            .Where(uuid => !string.IsNullOrWhiteSpace(uuid))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (recorded.Count == 1 && !string.Equals(production.CoolifyEnvironmentUuid, recorded[0], StringComparison.Ordinal))
        {
            production.CoolifyEnvironmentUuid = recorded[0];
            changed = true;
        }

        if (changed)
            production.UpdatedAt = now;
    }

    /// <summary>
    /// Adopts the workers and cron jobs the repository declares as services of their own. Only an
    /// explicit declaration is adopted: a Go binary whose role is inferred from its directory name
    /// (<c>cmd/migrate</c>) is a guess, and a guessed service would be run on a schedule nobody chose.
    /// </summary>
    private async Task<(bool Read, DetectionResult? Result)> SyncDeclaredProcessesAsync(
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
        DetectionResult result;
        IReadOnlyList<DeclaredProcess>? processes;
        bool partial;
        try
        {
            var detected = await detection.DetectAsync(project, gitRef, ct);
            if (detected.Result is null)
            {
                notes.Add(CouldNotLookNote + Reason(detected.FailureReason));
                return (false, null);
            }

            result = detected.Result;
            processes = result.Processes;
            partial = detected.Result.IsInconclusive;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Detection failed during the app model sync for project {ProjectId}", project.Id);
            notes.Add(CouldNotLookNote + ".");
            return (false, null);
        }

        if (processes is null)
        {
            // A stored result from a pipeline that never looked for declared processes: "none found"
            // would be a confident answer to a question nobody asked the repository.
            notes.Add("DeployAt's reading of this repository predates declared workers and cron jobs, so they were not checked.");
            return (false, result);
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
            return (false, result);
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

        return (true, result);
    }

    /// <summary>
    /// Gives every database target a datastore row, named once at insert with the engine-order rule the
    /// writer used to apply on every deploy (<c>postgres</c>, then <c>postgres-2</c>). Never renames a row:
    /// when the older Postgres was deleted, that rule renamed the younger one to <c>postgres</c> on the next
    /// deploy and every <c>${{postgres-2.*}}</c> reference moved with it (plan item 3.30). A row whose target
    /// is gone keeps its name, so the next database of that engine cannot take over references to it.
    /// </summary>
    private void SyncTargetDatastores(
        Project project,
        IReadOnlyList<DeployTarget> targets,
        List<Datastore> datastores,
        HashSet<string> names,
        DateTimeOffset now)
    {
        foreach (var target in targets.OrderBy(t => t.CreatedAt).ThenBy(t => t.Id))
        {
            var config = DeployTargetConfig.Parse(target.ConfigJson);
            if (!config.IsDatabaseTarget || !DatastoreEngineValues.TryParse(config.DatabaseEngine, out var engine))
                continue;

            var existing = datastores.FirstOrDefault(d => d.DeployTargetId == target.Id);
            if (existing is not null)
            {
                if (existing.EnvironmentId is null && target.EnvironmentId is not null)
                {
                    existing.EnvironmentId = target.EnvironmentId;
                    existing.UpdatedAt = now;
                }

                continue;
            }

            var row = new Datastore
            {
                Id = Guid.NewGuid(),
                ProjectId = project.Id,
                EnvironmentId = target.EnvironmentId,
                Name = ServiceNaming.Suggest(DatastoreEngineValues.ToValue(engine), null, names),
                Engine = DatastoreEngineValues.ToValue(engine),
                DeployTargetId = target.Id,
                Origin = DatastoreOriginValues.Target,
                CreatedAt = now,
                UpdatedAt = now
            };
            db.Datastores.Add(row);
            datastores.Add(row);
            names.Add(row.Name);
        }
    }

    /// <summary>
    /// Records each datastore the repository declares (a compose <c>db: image: postgres:16</c>, a
    /// <c>render.yaml</c> database) as a row with no target, so it can be offered for provisioning without
    /// reading the repository again. The declaration is the source of its version; its name, once stored,
    /// never changes. A row whose declaration disappeared is kept and named in a note, and only after the
    /// repository was read in full: deleting it needs the user's consent (DD-7), and a declaration missing
    /// from a partial read may only be unseen.
    /// </summary>
    private void SyncDeclaredDatastores(
        Project project,
        DetectionResult detected,
        List<Datastore> datastores,
        HashSet<string> names,
        HashSet<string> serviceNames,
        List<string> notes,
        DateTimeOffset now)
    {
        // A service adopted after the target rows were named shares the namespace too.
        names.UnionWith(serviceNames);
        var declared = datastores.Where(d => d.Origin == DatastoreOriginValues.Declared).ToList();
        if (detected.Datastores is null)
        {
            // A stored result from a pipeline that never looked for declared datastores.
            if (declared.Count > 0)
                notes.Add("DeployAt's reading of this repository predates declared databases, so they were not checked.");
            return;
        }

        var matched = new HashSet<Datastore>();
        foreach (var declaration in detected.Datastores)
        {
            if (!DatastoreEngineValues.TryParse(declaration.Engine, out var parsed))
                continue;

            var engine = DatastoreEngineValues.ToValue(parsed);
            var slug = ServiceNaming.Slug(declaration.Name);
            var unmatched = declared.Where(d => !matched.Contains(d)).ToList();
            var row = unmatched.FirstOrDefault(d => IsRowOf(d, declaration.SourcePath, engine, slug, exact: true))
                ?? unmatched.FirstOrDefault(d => IsRowOf(d, declaration.SourcePath, engine, slug, exact: false));
            if (row is null)
            {
                row = NewDeclaredRow(project.Id, engine, slug, declaration.Version, declaration.SourcePath, names, now);
                db.Datastores.Add(row);
                datastores.Add(row);
                declared.Add(row);
                names.Add(row.Name);
            }
            else if (row.Version != Truncate(declaration.Version, 64))
            {
                row.Version = Truncate(declaration.Version, 64);
                row.UpdatedAt = now;
            }

            matched.Add(row);
        }

        if (detected.IsInconclusive)
            return;

        foreach (var orphan in declared.Where(d => !matched.Contains(d) && d.DeployTargetId is null))
        {
            notes.Add(
                $"The database '{orphan.Name}' ({orphan.Engine}) is no longer declared in {orphan.DeclaredIn ?? "the repository"}. " +
                "DeployAt has kept its record; removing it needs your go-ahead.");
        }
    }

    /// <summary>
    /// Records each persistent volume the repository declares for a server or worker (plan item 3.43) as a
    /// confirmed row on that part's service, so the deploy-time volume sync creates it (owner decision D-A,
    /// plan item 4.12): creating a volume destroys nothing, and holding it for a confirmation left the app
    /// running without the storage its own repository asks for. A declared row an older build left
    /// unconfirmed is confirmed here too, so the change reaches rows recorded before it. The declaration is
    /// the source of a declared row's name and file; a user's row at the same path is never touched. A
    /// declared row whose declaration is gone is marked removed, so the deploy-time volume sync can offer
    /// its data for deletion behind consent rather than delete it: removal stays consent-gated.
    /// </summary>
    /// <remarks>
    /// Only after a full read: a declaration missing from a partial or older reading may only be unseen, and
    /// marking it removed would put a user's data up for deletion on the strength of a blind spot. A compose
    /// plan is left alone: Coolify reads its volumes from the compose file itself.
    /// </remarks>
    private void SyncDeclaredVolumes(
        Project project,
        DetectionResult detected,
        IReadOnlyList<DeployTarget> targets,
        IReadOnlyList<Service> services,
        List<Volume> volumes,
        List<string> notes,
        DateTimeOffset now)
    {
        var configs = targets.Select(t => (Target: t, Config: DeployTargetConfig.Parse(t.ConfigJson))).ToList();
        if (detected.PlanShape == DeploymentPlanKind.CoolifyCompose || configs.Any(c => c.Config.IsComposeTarget))
            return;

        if (detected.Volumes is null || detected.IsInconclusive)
        {
            notes.Add(detected.Volumes is null
                ? "DeployAt could not check the volumes this repository declares: its reading of the repository predates them."
                : "DeployAt could not read all of the repository, so the volumes it declares were not checked this time.");
            return;
        }

        var websites = configs
            .Where(c => c.Target.ServiceId is not null && DeploymentPartRoles.Is(c.Config.Role, DeploymentPartRoles.Website))
            .Select(c => c.Target.ServiceId!.Value)
            .ToHashSet();

        var matched = new HashSet<Volume>();
        var confirmedAny = false;
        foreach (var declaration in detected.Volumes)
        {
            // A null unit path means the build context did not resolve inside the repository, not that the
            // part lives at the root: matching it to the root service would put state on the wrong server.
            var owner = declaration.UnitPath is null ? null : VolumeOwnerOf(declaration.UnitPath, services, websites);
            if (owner is null)
            {
                notes.Add(
                    $"Your {declaration.SourcePath} declares a volume for a part DeployAt does not deploy " +
                    $"('{declaration.ServiceName}', at {declaration.MountPath}), so it was not recorded.");
                continue;
            }

            // The same rules a user's own volume passes: '/app/data/' is the row at '/app/data', and a path
            // DeployAt would refuse (relative, a colon, '..', /proc, /sys, /dev) is a note, never a
            // confirmable row.
            var mountPath = ProjectVolumesController.NormalizeMountPath(declaration.MountPath);
            if (mountPath is null)
            {
                notes.Add(
                    $"Your {declaration.SourcePath} declares a volume at '{declaration.MountPath}' for " +
                    $"'{declaration.ServiceName}', which is not a path DeployAt will mount, so it was not recorded.");
                continue;
            }

            var name = Truncate(declaration.Name, 100)!;
            var declaredIn = Truncate(declaration.SourcePath, 512);
            var row = volumes.FirstOrDefault(v => v.ServiceId == owner.Id && string.Equals(v.MountPath, mountPath, StringComparison.Ordinal));
            if (row is null)
            {
                row = new Volume
                {
                    Id = Guid.NewGuid(),
                    ProjectId = project.Id,
                    ServiceId = owner.Id,
                    Name = name,
                    MountPath = mountPath,
                    Origin = VolumeOriginValues.Declared,
                    DeclaredIn = declaredIn,
                    CreatedAt = now,
                    UpdatedAt = now
                };
                db.Volumes.Add(row);
                volumes.Add(row);
            }
            else if (row.Origin != VolumeOriginValues.Declared || matched.Contains(row))
            {
                // The user's own volume at this path is theirs, whatever the repository says. A second
                // declaration of one path for one service (two compose services built from one unit) is the
                // same volume; refreshing the row from each in turn would rewrite it on every sync.
                continue;
            }
            else if (row.Name != name || row.DeclaredIn != declaredIn)
            {
                row.Name = name;
                row.DeclaredIn = declaredIn;
                row.UpdatedAt = now;
            }

            // A row marked removed stays removed when its declaration comes back: the user may have removed
            // it themselves, and only they can say they want that data again. Otherwise a declaration is the
            // go-ahead (D-A), and that holds for a row recorded unconfirmed before D-A as much as a new one.
            matched.Add(row);
            if (row.ConfirmedAt is null && row.RemovedAt is null)
            {
                row.ConfirmedAt = now;
                row.UpdatedAt = now;
                confirmedAny = true;
                notes.Add(
                    $"Your {declaration.SourcePath} declares a volume '{row.Name}' at {row.MountPath} for {owner.Name}. " +
                    "DeployAt creates it on this deploy.");
            }
        }

        if (confirmedAny)
            notes.Add(VolumeWarnings.ZeroDowntime);

        foreach (var orphan in volumes.Where(v =>
                     v.Origin == VolumeOriginValues.Declared && v.RemovedAt is null && !matched.Contains(v)))
        {
            orphan.RemovedAt = now;
            orphan.UpdatedAt = now;
            var serviceName = services.FirstOrDefault(s => s.Id == orphan.ServiceId)?.Name ?? "a service that no longer exists";
            notes.Add(
                $"{orphan.DeclaredIn ?? "The repository"} no longer declares the volume at {orphan.MountPath} for {serviceName}. " +
                (orphan.ProviderStorageId is null
                    ? "DeployAt will not create it."
                    : "DeployAt has kept its data; removing it needs your go-ahead."));
        }
    }

    /// <summary>
    /// The service a volume declared in <paramref name="unitPath"/> belongs to: the web or private service
    /// in that unit, else a worker there; never a website, whose files are rebuilt on every deploy, and
    /// never a cron job. Null when the unit holds none of those.
    /// </summary>
    private static Service? VolumeOwnerOf(string? unitPath, IReadOnlyList<Service> services, IReadOnlySet<Guid> websites)
    {
        var inUnit = services
            .Where(s => CronTaskSync.SameUnit(s.UnitPath, unitPath) && !websites.Contains(s.Id))
            .OrderBy(s => s.CreatedAt)
            .ThenBy(s => s.Name, StringComparer.Ordinal)
            .ToList();
        return inUnit.FirstOrDefault(s => s.Kind is ServiceKindValues.Web or ServiceKindValues.Private)
               ?? inUnit.FirstOrDefault(s => s.Kind == ServiceKindValues.Worker);
    }

    /// <summary>
    /// The row recorded for a declaration no row yet matches. The one place a declared row is built, so the
    /// sync and a create-from-plan request (plan item 3.37) cannot drift apart and leave
    /// <see cref="IsRowOf"/> unable to find the row either wrote.
    /// </summary>
    internal static Datastore NewDeclaredRow(
        Guid projectId,
        string engine,
        string slug,
        string? version,
        string sourcePath,
        IReadOnlySet<string> takenNames,
        DateTimeOffset now) => new()
    {
        Id = Guid.NewGuid(),
        ProjectId = projectId,
        Name = ServiceNaming.Suggest(slug.Length > 0 ? slug : engine, null, takenNames),
        Engine = engine,
        Version = Truncate(version, 64),
        Origin = DatastoreOriginValues.Declared,
        DeclaredIn = Truncate(sourcePath, 512),
        CreatedAt = now,
        UpdatedAt = now
    };

    /// <summary>
    /// Whether a declared row is the one recorded for a declaration: same file, same engine, and the name
    /// the declaration was given, or that name made unique (<c>postgres-2</c> beside a provisioned
    /// <c>postgres</c>) when it was taken at insert.
    /// </summary>
    /// <remarks>Also how <c>ProjectsController</c> finds the row a create-from-plan request names (plan item 3.37).</remarks>
    internal static bool IsRowOf(Datastore row, string sourcePath, string engine, string slug, bool exact)
    {
        if (!string.Equals(row.DeclaredIn, Truncate(sourcePath, 512), StringComparison.Ordinal) ||
            !string.Equals(row.Engine, engine, StringComparison.Ordinal))
            return false;

        var stem = slug.Length > 0 ? slug : engine;
        if (exact)
            return string.Equals(row.Name, stem, StringComparison.OrdinalIgnoreCase);

        var dash = row.Name.LastIndexOf('-');
        return dash > 0 &&
               dash < row.Name.Length - 1 &&
               row.Name[(dash + 1)..].All(char.IsAsciiDigit) &&
               string.Equals(row.Name[..dash], stem, StringComparison.OrdinalIgnoreCase);
    }

    private static string? Truncate(string? value, int max) =>
        value is null || value.Length <= max ? value : value[..max];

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
                case Service or DeployEnvironment or Datastore or Volume when entry.State == EntityState.Added:
                    entry.State = EntityState.Detached;
                    break;
                case Service or DeployEnvironment or Datastore or Volume when entry.State == EntityState.Modified:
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
    /// confirmed; a kind the user chose is what it is; and otherwise its kind follows its target's build.
    /// Applied to every such service on every sync rather than at creation: migration 17 adds the
    /// confirmation with no backfill, so a service stored before it is confirmed here, on its project's
    /// next deploy; and every Angular or Vite site stored as Web before plan item 3.43 is corrected here
    /// too, where a fix to <see cref="KindOf"/> alone would have reached only projects made after it.
    /// </summary>
    private static void ApplyTargetServiceRules(Service service, DeployTargetConfig? config, DateTimeOffset now)
    {
        var changed = false;
        if (service.ConfirmedAt is null)
        {
            service.ConfirmedAt = now;
            changed = true;
        }

        if (service.UserKind is { } userKind)
        {
            if (service.Kind != userKind)
            {
                service.Kind = userKind;
                changed = true;
            }
        }
        else if (config is { IsDeployableTarget: true })
        {
            var derived = ServiceKindValues.ToValue(KindOf(config));
            if (service.Kind != derived)
            {
                service.Kind = derived;
                changed = true;
            }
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
    /// build pack; an output directory with no start command; or a start command that is only a static
    /// file server (<c>npx serve -s dist</c>) — the last two only from a framework that does not render on
    /// a server. Everything else that deploys listens on a port.
    /// </summary>
    /// <remarks>
    /// This used to ask <see cref="SsrFrontendFrameworks.Inlines"/>, which is about build-time env, not
    /// rendering: every Angular and Vite site with an output directory was labelled Web (plan item 3.43).
    /// </remarks>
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

        var start = config.StartCommand;
        var servesFiles = IsStaticFileServer(start);
        if (SsrFrontendFrameworks.RendersOnServer(config.Framework, servesFiles ? null : start))
            return ServiceKind.Web;

        return servesFiles || (string.IsNullOrWhiteSpace(start) && !string.IsNullOrWhiteSpace(config.OutputDirectory))
            ? ServiceKind.Static
            : ServiceKind.Web;
    }

    private static readonly HashSet<string> StaticFileServers = new(StringComparer.OrdinalIgnoreCase)
    {
        "serve", "http-server", "nginx"
    };

    /// <summary>
    /// Whether a start command only serves files: <c>serve</c>, <c>http-server</c> or <c>nginx</c>, run
    /// directly or through <c>npx</c>, <c>bunx</c>, <c>pnpm dlx</c> or <c>yarn dlx</c>.
    /// </summary>
    private static bool IsStaticFileServer(string? startCommand)
    {
        if (string.IsNullOrWhiteSpace(startCommand))
            return false;

        var words = startCommand.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var i = 0;
        if (words[0] is "npx" or "bunx")
            i = 1;
        else if (words.Length > 1 && words[0] is "pnpm" or "yarn" && words[1] == "dlx")
            i = 2;
        while (i < words.Length && words[i].StartsWith('-'))
            i++;

        return i < words.Length && StaticFileServers.Contains(words[i]);
    }

    private static string Reason(string? reason) =>
        string.IsNullOrWhiteSpace(reason) ? "." : $": {reason.Trim().TrimEnd('.')}.";
}
