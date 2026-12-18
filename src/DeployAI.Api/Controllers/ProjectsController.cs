using DeployAI.Api.Services;
using DeployAI.Api.Services.AppModel;
using DeployAI.Api.Services.Uploads;
using DeployAI.Core.AppSpec;
using DeployAI.Core.Deployments;
using DeployAI.Core.Detection;
using DeployAI.Core.Exceptions;
using DeployAI.Core.Providers;
using DeployAI.Core.Uploads;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.Uploads;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace DeployAI.Api.Controllers;

/// <summary>
/// Manages a user's deploy projects: creation (from explicit targets or a classified deployment
/// plan), reading, updating deploy target config, health, Railway database provisioning, branch
/// switching, and teardown.
/// </summary>
[ApiController]
[Authorize]
[Route("api/projects")]
public sealed class ProjectsController : ControllerBase
{
    private readonly DeployAIDbContext _db;
    private readonly ICurrentUserService _currentUser;
    private readonly IRailwayDatabaseProvisioningService _railwayDatabaseProvisioning;
    private readonly IProjectTeardownService _projectTeardown;
    private readonly IProjectBranchDeployService _branchDeployService;
    private readonly IGitHubWebhookRegistrationService _webhookRegistration;
    private readonly IAppModelService _appModel;
    private readonly IDatastoreProvisioningService _datastores;
    private readonly DeployAI.Api.Services.Platform.IPlatformConnectionService _platform;
    private readonly UploadRepository _uploads;
    private readonly ILogger<ProjectsController> _logger;

    public ProjectsController(
        DeployAIDbContext db,
        ICurrentUserService currentUser,
        IRailwayDatabaseProvisioningService railwayDatabaseProvisioning,
        IProjectTeardownService projectTeardown,
        IProjectBranchDeployService branchDeployService,
        IGitHubWebhookRegistrationService webhookRegistration,
        IAppModelService appModel,
        IDatastoreProvisioningService datastores,
        DeployAI.Api.Services.Platform.IPlatformConnectionService platform,
        UploadRepository uploads,
        ILogger<ProjectsController> logger)
    {
        _uploads = uploads;
        _platform = platform;
        _db = db;
        _currentUser = currentUser;
        _railwayDatabaseProvisioning = railwayDatabaseProvisioning;
        _projectTeardown = projectTeardown;
        _branchDeployService = branchDeployService;
        _webhookRegistration = webhookRegistration;
        _appModel = appModel;
        _datastores = datastores;
        _logger = logger;
    }

    /// <summary>Lists the current user's projects with each one's latest deployment status.</summary>
    [HttpGet]
    public async Task<IActionResult> List(CancellationToken cancellationToken)
    {
        var userId = RequireUserId();
        var projects = await _db.Projects
            .Where(p => p.UserId == userId)
            .Include(p => p.DeployTargets)
            .OrderByDescending(p => p.UpdatedAt)
            .ToListAsync(cancellationToken);

        var projectIds = projects.Select(p => p.Id).ToList();
        // A skipped push (plan item 3.46) published nothing, so it says nothing about what is running: as the
        // latest it would hide a failed deploy, and the fix offered with it, behind "Skipped" after any docs commit.
        var latestDeployments = await _db.Deployments
            .Where(d => projectIds.Contains(d.ProjectId) && d.Status != DeploymentStatuses.Skipped)
            .GroupBy(d => d.ProjectId)
            .Select(g => g.OrderByDescending(d => d.CreatedAt).First())
            .ToListAsync(cancellationToken);

        var latestByProject = latestDeployments.ToDictionary(d => d.ProjectId);

        var latestDeploymentIds = latestDeployments.Select(d => d.Id).ToList();
        var latestTargets = latestDeploymentIds.Count == 0
            ? []
            : await _db.DeploymentTargets
                .Where(t => latestDeploymentIds.Contains(t.DeploymentId))
                .ToListAsync(cancellationToken);

        var targetsByDeployment = latestTargets
            .GroupBy(t => t.DeploymentId)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<Data.Entities.DeploymentTarget>)g.ToList());

        return Ok(new
        {
            projects = projects.Select(p => new
            {
                id = p.Id,
                name = p.Name,
                logoKey = p.LogoKey,
                githubRepoFullName = p.GitHubRepoFullName,
                defaultBranch = p.DefaultBranch,
                targets = p.DeployTargets
                    .Where(t => DeployTargetConfig.Parse(t.ConfigJson).IsDeployableTarget)
                    .GroupBy(t => t.ProviderName, StringComparer.OrdinalIgnoreCase)
                    .Select(g => new { providerName = g.Key }),
                latestDeployment = latestByProject.TryGetValue(p.Id, out var latest)
                    ? MapLatestDeployment(latest, targetsByDeployment)
                    : null
            })
        });
    }

    private static object MapLatestDeployment(
        Data.Entities.Deployment latest,
        IReadOnlyDictionary<Guid, IReadOnlyList<Data.Entities.DeploymentTarget>> targetsByDeployment)
    {
        var (canRequestClaudeFix, fixTargetId) = targetsByDeployment.TryGetValue(latest.Id, out var targets)
            ? GetFixInfo(targets)
            : (false, (Guid?)null);

        return new
        {
            id = latest.Id,
            status = latest.Status,
            completedAt = latest.CompletedAt,
            canRequestClaudeFix,
            fixTargetId
        };
    }

    private static (bool CanRequestClaudeFix, Guid? FixTargetId) GetFixInfo(
        IReadOnlyList<Data.Entities.DeploymentTarget> targets)
    {
        foreach (var target in targets)
        {
            if (!string.Equals(target.Status, DeploymentStatuses.Failed, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var analysis = DeploymentFailureAnalysisJson.Parse(target.FailureAnalysisJson);
            if (analysis?.CanRequestClaudeFix == true)
            {
                return (true, target.Id);
            }
        }

        return (false, null);
    }

    /// <summary>
    /// Creates a project from explicit deploy targets (already-created provider projects/apps).
    /// Fails with <c>project_already_exists</c> if the user already has a project for this repo.
    /// If a Railway/Coolify server target is included, also detects and provisions any databases
    /// the repo needs as a side effect.
    /// </summary>
    /// <param name="request">Name, repo, default branch, and the deploy targets to attach.</param>
    [HttpPost]
    public async Task<IActionResult> Create([FromBody] CreateProjectRequest request, CancellationToken cancellationToken)
    {
        var project = await CreateProjectAsync(request, [], cancellationToken);
        return Created($"/api/projects/{project.Id}", await MapProjectAsync(project.Id, cancellationToken));
    }

    /// <summary>
    /// Creates the project and its targets, builds its app model, records the declared processes the
    /// user confirmed (<paramref name="confirmedProcesses"/>, already validated), and provisions the
    /// databases a server target's repository needs.
    /// </summary>
    private async Task<Project> CreateProjectAsync(
        CreateProjectRequest request,
        IReadOnlyList<ConfirmedProcess> confirmedProcesses,
        CancellationToken cancellationToken)
    {
        var userId = RequireUserId();
        if (request.Targets.Count == 0)
        {
            throw new DeployAIException("no_targets", "Choose where this app should live before continuing.");
        }

        var credentialIds = request.Targets.Select(t => t.CredentialId).Distinct().ToList();
        var credentials = await _db.ProviderCredentials
            .Where(c => c.UserId == userId && credentialIds.Contains(c.Id))
            .ToListAsync(cancellationToken);

        if (credentials.Count != credentialIds.Count)
        {
            throw new DeployAIException("invalid_credential", "One of your hosting connections is missing. Reconnect it in settings.");
        }

        var normalizedRepo = request.GitHubRepoFullName.Trim();
        // A GitHub repository is read with the owner's own token, so naming someone else's gains nothing. An
        // upload is read by background jobs that have no user to check: this row is what they trust.
        if (UploadRepositoryName.IsUploadOwner(normalizedRepo.Split('/')[0])
            && (!UploadRepositoryName.TryParse(normalizedRepo, out var uploadId)
                || await _uploads.FindAsync(uploadId, cancellationToken) is not { } upload
                || upload.UserId != userId))
        {
            throw new DeployAIException(UploadErrorCodes.NotFound, "We couldn't find that uploaded project.");
        }

        var existingProject = await _db.Projects
            .AsNoTracking()
            .FirstOrDefaultAsync(
                p => p.UserId == userId &&
                     p.GitHubRepoFullName == normalizedRepo,
                cancellationToken);
        if (existingProject is not null)
        {
            throw new DeployAIException(
                "project_already_exists",
                "You already have an app for this GitHub repo. Open the existing app instead of creating another one.");
        }

        var project = new Project
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            Name = request.Name,
            LogoKey = NormalizeLogoKey(request.LogoKey),
            GitHubRepoFullName = normalizedRepo,
            DefaultBranch = request.DefaultBranch,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };

        foreach (var target in request.Targets)
        {
            project.DeployTargets.Add(new DeployTarget
            {
                Id = Guid.NewGuid(),
                ProjectId = project.Id,
                ProviderName = target.ProviderName,
                CredentialId = target.CredentialId,
                ProviderProjectId = target.ProviderProjectId,
                ConfigJson = target.Config ?? "{}",
                CreatedAt = DateTimeOffset.UtcNow
            });
        }

        // Every target, whatever its role: a database target binds a database uuid just as a server
        // binds an app, and both are read, wired and torn down with the operator's token.
        await EnsurePlatformTargetsAreOwnedAsync(userId, project.DeployTargets, NoBindingsBefore, cancellationToken);

        _db.Projects.Add(project);
        await _db.SaveChangesAsync(cancellationToken);

        // The app model is built here so a new project has its services from the start, and again on
        // every deploy so one made before it existed catches up. Advisory: it never fails a create.
        await _appModel.EnsureAsync(project, project.DefaultBranch, cancellationToken);
        if (confirmedProcesses.Count > 0)
        {
            await RecordConfirmedProcessesAsync(project.Id, confirmedProcesses, cancellationToken);
        }

        // The app's data owner: a server, or a website that renders on a server when there is none.
        var serverTarget = DatastoreOwner.Pick(
            project.DeployTargets.Where(t =>
                string.Equals(t.ProviderName, ProviderNameValues.Railway, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(t.ProviderName, ProviderNameValues.Coolify, StringComparison.OrdinalIgnoreCase)),
            t => DeployTargetConfig.Parse(t.ConfigJson));
        if (serverTarget is not null)
        {
            // The note is the could-not-look answer (plan 3.48): there is no deploy log yet, so it
            // goes to the server log, and the first deploy asks again and writes it where the user reads.
            var databaseNote = await _railwayDatabaseProvisioning.EnsureFromRepoAsync(
                project,
                serverTarget,
                project.DefaultBranch,
                cancellationToken);
            if (databaseNote is not null)
            {
                _logger.LogWarning("Database provisioning on project creation for {ProjectId}: {Note}", project.Id, databaseNote);
            }
        }

        await _db.SaveChangesAsync(cancellationToken);
        return project;
    }

    /// <summary>
    /// Records each process the user confirmed in the wizard as a confirmed declared service (plan item
    /// 3.26). Only which process and which kind come from the request: its command and schedule are
    /// filled from the repository by the app model sync, on this creation or the first deploy, so a
    /// client can never choose what runs on the user's server.
    /// </summary>
    /// <remarks>
    /// Runs after the creation's own sync, which may already have recorded the same process unconfirmed
    /// from the repository. That row is confirmed rather than a second service made beside it: the next
    /// sync matches the first row it finds, and a confirmed copy beside it would never be read. A cron
    /// job is confirmed only on such a row, since only the sync can give it the schedule it needs.
    /// </remarks>
    private async Task RecordConfirmedProcessesAsync(
        Guid projectId,
        IReadOnlyList<ConfirmedProcess> confirmedProcesses,
        CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var services = await _db.Services
            .Where(s => s.ProjectId == projectId)
            .ToListAsync(cancellationToken);
        var taken = new HashSet<string>(services.Select(s => s.Name), StringComparer.OrdinalIgnoreCase);

        foreach (var process in confirmedProcesses)
        {
            var existing = services.FirstOrDefault(s =>
                s.Origin == Service.Origins.Declared &&
                string.Equals(s.UnitPath ?? string.Empty, process.UnitPath, StringComparison.Ordinal) &&
                string.Equals(s.ProcessName, process.Name, StringComparison.Ordinal));
            if (existing is not null)
            {
                if (existing.ConfirmedAt is null)
                {
                    existing.ConfirmedAt = now;
                    existing.UpdatedAt = now;
                }

                continue;
            }

            // A cron job is valid only with a schedule, and the sync fills a schedule only for a job the
            // repository declares with one - which it has just recorded above if so. A confirmed cron made
            // here would stay scheduleless, and the reference wiring validates the whole app before it
            // writes: every later deploy refused the server's CORS and database wiring until someone
            // deleted the row. Such a job (listed as not schedulable, a stale plan, or a repository that
            // could not be read) is left for the first deploy's sync to record once it has a schedule.
            if (process.Kind == ServiceKind.Cron)
            {
                continue;
            }

            var unitPath = process.UnitPath.Length == 0 ? null : process.UnitPath;
            var service = new Service
            {
                Id = Guid.NewGuid(),
                ProjectId = projectId,
                Name = ServiceNaming.Suggest(process.Name, unitPath, taken),
                Kind = ServiceKindValues.ToValue(process.Kind),
                UnitPath = unitPath,
                Origin = Service.Origins.Declared,
                ProcessName = process.Name,
                ConfirmedAt = now,
                CreatedAt = now,
                UpdatedAt = now
            };
            _db.Services.Add(service);
            services.Add(service);
            taken.Add(service.Name);
        }

        await _db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>
    /// Creates a project from a classified deployment plan (as returned by
    /// <c>GitHubController.GetDeploymentPlan</c>) instead of explicit targets - convenience wrapper
    /// around <see cref="Create"/> that converts plan parts into deploy targets, dropping any
    /// database part (databases are provisioned separately, not passed as a target).
    /// </summary>
    /// <param name="request">The classified plan parts plus name/repo/branch and database inclusion flags.</param>
    [HttpPost("from-plan")]
    public async Task<IActionResult> CreateFromPlan(
        [FromBody] CreateProjectFromPlanRequest request,
        CancellationToken cancellationToken)
    {
        // Validated before anything is created, so a refused request leaves no half-made project.
        var confirmed = ParseConfirmedProcesses(request.ConfirmedProcesses);
        var requestedDatastores = ParseRequestedDatastores(request.RequestedDatastores);
        var hasCoolifyPart = request.Parts.Any(part =>
            !string.Equals(part.Role, DeploymentPartRoles.Database, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(part.ProviderName, ProviderNameValues.Coolify, StringComparison.OrdinalIgnoreCase));
        // Workers and cron jobs run only through the Coolify reconcile; on a plan with no Coolify part
        // nothing would ever start them, so nothing is recorded as agreed to run.
        if (!hasCoolifyPart)
        {
            confirmed = [];
        }

        // Unlike a process, a requested database is refused rather than dropped: the user asked for a
        // database the app may need to start, and a project created without it would look as if it had one.
        if (requestedDatastores.Count > 0 && !hasCoolifyPart)
        {
            throw new DeployAIException(
                "datastores_need_coolify",
                "Databases other than Postgres and Redis are created on Coolify; this app has no Coolify server.");
        }

        // A compose app is one application for every service its file names. Applyat (2026-12-10) was
        // created with a second, compose-less target on the same app, and the server steps rebuilt it as a
        // Dockerfile app; the wizard no longer sends that shape, and no client may.
        var deployableParts = request.Parts
            .Where(part => !string.Equals(part.Role, DeploymentPartRoles.Database, StringComparison.OrdinalIgnoreCase))
            .ToList();
        foreach (var compose in deployableParts.Where(part => !string.IsNullOrWhiteSpace(part.ComposeFileLocation)))
        {
            if (deployableParts.Any(other => !ReferenceEquals(other, compose)
                                             && other.CredentialId == compose.CredentialId
                                             && string.Equals(other.ProviderProjectId, compose.ProviderProjectId, StringComparison.Ordinal)))
            {
                throw new DeployAIException(
                    "compose_app_shared",
                    "This app deploys from a Docker Compose file, which runs the website and the API together; it cannot also be a separate part of the project.");
            }
        }

        var targets = deployableParts
            .Select(part => new ProjectTargetRequest(
                part.ProviderName,
                part.CredentialId,
                part.ProviderProjectId,
                BuildConfigFromPlanPart(part)))
            .ToList();

        var createRequest = new CreateProjectRequest(
            request.Name,
            request.GitHubRepoFullName,
            request.DefaultBranch,
            targets,
            request.IncludePostgres ?? false,
            request.IncludeRedis ?? false,
            request.LogoKey);

        var project = await CreateProjectAsync(createRequest, confirmed, cancellationToken);
        if (requestedDatastores.Count > 0)
        {
            await RecordRequestedDatastoresAsync(project, requestedDatastores, cancellationToken);
        }

        return Created($"/api/projects/{project.Id}", await MapProjectAsync(project.Id, cancellationToken));
    }

    /// <summary>The longest datastore name accepted; a declaring file never needs more.</summary>
    private const int MaxDatastoreNameLength = 100;

    /// <summary>
    /// The requested datastores, validated, with one sent twice (same file, name and engine) kept once.
    /// Throws for an engine DeployAt cannot run, an overlong name, or a declaring file outside the repository.
    /// </summary>
    private static IReadOnlyList<RequestedDatastore> ParseRequestedDatastores(List<RequestedDatastoreRequest>? requested)
    {
        if (requested is null || requested.Count == 0)
        {
            return [];
        }

        var parsed = new List<RequestedDatastore>();
        foreach (var datastore in requested)
        {
            if (datastore is null || !DatastoreEngineValues.TryParse(datastore.Engine, out var engine))
            {
                throw new DeployAIException(
                    "invalid_datastore",
                    "A database to run beside the app must be PostgreSQL, Redis, MySQL, MariaDB or MongoDB.");
            }

            var name = string.IsNullOrWhiteSpace(datastore.Name) ? null : datastore.Name.Trim();
            if (name is { Length: > MaxDatastoreNameLength })
            {
                throw new DeployAIException("invalid_datastore", "A database's name must be at most 100 characters.");
            }

            string? declaredIn = null;
            if (!string.IsNullOrWhiteSpace(datastore.DeclaredIn))
            {
                declaredIn = NormalizeDetectionUnitPath(datastore.DeclaredIn);
                if (string.IsNullOrEmpty(declaredIn))
                {
                    throw new DeployAIException(
                        "invalid_datastore",
                        "A declared database must name the file inside the repository that declares it.");
                }
            }

            var version = string.IsNullOrWhiteSpace(datastore.Version) ? null : datastore.Version.Trim();
            if (!parsed.Any(d => d.DeclaredIn == declaredIn && d.Engine == engine &&
                                 string.Equals(d.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                parsed.Add(new RequestedDatastore(engine, name, version, declaredIn));
            }
        }

        return parsed;
    }

    /// <summary>
    /// Records each datastore the user asked for in the wizard as requested (plan item 3.37). Nothing is
    /// provisioned here: the first deploy creates every requested datastore (3.36).
    /// </summary>
    /// <remarks>
    /// A declared one is recorded as the row the app model sync keeps for that declaration (origin
    /// declared, the declaring file, the declaration's name), because the sync finds its row by exactly
    /// those (<see cref="AppModelService.IsRowOf"/>). A row of any other shape would sit beside the one the
    /// next sync inserts: the database requested under one row and offered again, unrequested, under the
    /// other. When the creation's own sync already recorded the declaration, that row is requested instead.
    /// </remarks>
    private async Task RecordRequestedDatastoresAsync(
        Project project,
        IReadOnlyList<RequestedDatastore> requested,
        CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var rows = await _db.Datastores.Where(d => d.ProjectId == project.Id).ToListAsync(cancellationToken);
        var serviceNames = await _db.Services.Where(s => s.ProjectId == project.Id).Select(s => s.Name).ToListAsync(cancellationToken);
        var taken = new HashSet<string>(rows.Select(d => d.Name).Concat(serviceNames), StringComparer.OrdinalIgnoreCase);
        var undeclared = new List<RequestedDatastore>();
        var matched = new HashSet<Datastore>();

        foreach (var datastore in requested)
        {
            if (datastore.DeclaredIn is null)
            {
                undeclared.Add(datastore);
                continue;
            }

            var engine = DatastoreEngineValues.ToValue(datastore.Engine);
            var slug = ServiceNaming.Slug(datastore.Name);
            var candidates = rows.Where(d => d.Origin == DatastoreOriginValues.Declared && !matched.Contains(d)).ToList();
            var row = candidates.FirstOrDefault(d => AppModelService.IsRowOf(d, datastore.DeclaredIn, engine, slug, exact: true))
                ?? candidates.FirstOrDefault(d => AppModelService.IsRowOf(d, datastore.DeclaredIn, engine, slug, exact: false));
            if (row is null)
            {
                row = AppModelService.NewDeclaredRow(project.Id, engine, slug, datastore.Version, datastore.DeclaredIn, taken, now);
                _db.Datastores.Add(row);
                rows.Add(row);
                taken.Add(row.Name);
            }

            matched.Add(row);
            if (row.RequestedAt is null)
            {
                row.RequestedAt = now;
                row.UpdatedAt = now;
            }
        }

        await _db.SaveChangesAsync(cancellationToken);

        foreach (var datastore in undeclared)
        {
            await _datastores.AddAsync(project, datastore.Engine, datastore.Version, datastore.Name, cancellationToken);
        }
    }

    /// <summary>A validated <see cref="RequestedDatastoreRequest"/>; a null <c>DeclaredIn</c> is one no file declares.</summary>
    private sealed record RequestedDatastore(DatastoreEngine Engine, string? Name, string? Version, string? DeclaredIn);

    /// <summary>The longest process name accepted; a declaring file never needs more.</summary>
    private const int MaxProcessNameLength = 100;

    /// <summary>
    /// The confirmed processes, validated, with a process sent twice (same unit, same name) kept once.
    /// Throws for a kind that is not a worker or cron job, a blank or overlong name, or a unit path
    /// outside the repository.
    /// </summary>
    private static IReadOnlyList<ConfirmedProcess> ParseConfirmedProcesses(List<ConfirmedProcessRequest>? requested)
    {
        if (requested is null || requested.Count == 0)
        {
            return [];
        }

        var parsed = new List<ConfirmedProcess>();
        foreach (var process in requested)
        {
            if (process is null ||
                !ServiceKindValues.TryParse(process.Kind, out var kind) ||
                kind is not (ServiceKind.Worker or ServiceKind.Cron))
            {
                throw new DeployAIException(
                    "invalid_process_kind",
                    "A process to run beside the app must be a background worker or a scheduled job.");
            }

            if (string.IsNullOrWhiteSpace(process.Name) || process.Name.Length > MaxProcessNameLength)
            {
                throw new DeployAIException(
                    "invalid_process_name",
                    "A process to run beside the app needs the name its file gives it.");
            }

            var unitPath = string.IsNullOrEmpty(process.UnitPath) ? string.Empty : NormalizeDetectionUnitPath(process.UnitPath);
            if (unitPath is null)
            {
                throw new DeployAIException(
                    "invalid_process_unit",
                    "A process to run beside the app must belong to a folder inside the repository.");
            }

            if (!parsed.Any(p => p.UnitPath == unitPath && p.Name == process.Name))
            {
                parsed.Add(new ConfirmedProcess(unitPath, process.Name, kind));
            }
        }

        return parsed;
    }

    /// <summary>A validated <see cref="ConfirmedProcessRequest"/>; <c>""</c> is the repository root.</summary>
    private sealed record ConfirmedProcess(string UnitPath, string Name, ServiceKind Kind);

    /// <summary>Gets a single project, including its deploy targets and latest deployment.</summary>
    /// <param name="id">The project to fetch (must be owned by the current user).</param>
    [HttpGet("{id:guid}")]
    public async Task<IActionResult> Get(Guid id, CancellationToken cancellationToken)
    {
        var userId = RequireUserId();
        var exists = await _db.Projects.AnyAsync(p => p.Id == id && p.UserId == userId, cancellationToken);
        if (!exists)
        {
            return NotFound(new { error = new { code = "not_found", message = "We couldn't find that app." } });
        }

        return Ok(await MapProjectAsync(id, cancellationToken));
    }

    /// <summary>
    /// Updates project fields and/or deploy target config. Target config changes are saved to
    /// DeployAI's own record immediately, but for Coolify targets only take effect on the
    /// provider's side at the next deploy (pushed automatically then), not instantly here.
    /// </summary>
    /// <param name="id">The project to update.</param>
    /// <param name="request">Fields to change; omit a field/leave targets null to leave it as-is.</param>
    [HttpPut("{id:guid}")]
    public async Task<IActionResult> Update(Guid id, [FromBody] UpdateProjectRequest request, CancellationToken cancellationToken)
    {
        var userId = RequireUserId();
        var project = await _db.Projects
            .Include(p => p.DeployTargets)
            .FirstOrDefaultAsync(p => p.Id == id && p.UserId == userId, cancellationToken);

        if (project is null)
        {
            return NotFound(new { error = new { code = "not_found", message = "We couldn't find that app." } });
        }

        project.Name = request.Name ?? project.Name;
        if (request.LogoKey is not null)
        {
            project.LogoKey = NormalizeLogoKey(request.LogoKey);
        }
        project.DefaultBranch = request.DefaultBranch ?? project.DefaultBranch;
        project.UpdatedAt = DateTimeOffset.UtcNow;

        if (request.Targets is not null)
        {
            var before = project.DeployTargets.ToDictionary(t => t.Id, t => (t.CredentialId, t.ProviderProjectId));
            var removedTargets = ApplyTargetUpdates(project, request.Targets);
            // Checked on what the update produced, not on the request: a target named by id keeps its
            // stored role, so "role: database" in the request once skipped the check and rebound the
            // user's server to another tenant's app (review of 6.1).
            await EnsurePlatformTargetsAreOwnedAsync(userId, project.DeployTargets, before, cancellationToken);
            var removedAt = DateTimeOffset.UtcNow;
            foreach (var removed in removedTargets)
            {
                await _db.SoftRemoveTargetAsync(project, removed, removedAt, cancellationToken);
            }
        }

        if (request.WaitForChecksBeforeDeploy.HasValue)
        {
            project.WaitForChecksBeforeDeploy = request.WaitForChecksBeforeDeploy.Value;
        }

        if (request.AutoDeployEnabled.HasValue)
        {
            await _webhookRegistration.SetAutoDeployAsync(project, request.AutoDeployEnabled.Value, cancellationToken);
        }

        // After auto-deploy: each keeps the shared webhook while the other still needs it.
        if (request.PreviewsEnabled.HasValue)
        {
            await _webhookRegistration.SetPreviewsAsync(project, request.PreviewsEnabled.Value, cancellationToken);
        }

        project.UpdatedAt = DateTimeOffset.UtcNow;

        await _db.SaveChangesAsync(cancellationToken);
        return Ok(await MapProjectAsync(id, cancellationToken));
    }

    /// <summary>Gets the most recently recorded health-check summary for a project, if any has run.</summary>
    /// <param name="id">The project to check.</param>
    [HttpGet("{id:guid}/health")]
    public async Task<IActionResult> GetHealth(Guid id, CancellationToken cancellationToken)
    {
        var userId = RequireUserId();
        var project = await _db.Projects
            .AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == id && p.UserId == userId, cancellationToken);

        if (project is null)
        {
            return NotFound(new { error = new { code = "not_found", message = "We couldn't find that app." } });
        }

        var health = ProjectHealthState.Parse(project.HealthJson);
        if (health is null)
        {
            return Ok(new { hasHealthCheck = false });
        }

        return Ok(new
        {
            hasHealthCheck = true,
            lastCheckedAt = health.LastCheckedAt,
            status = health.Status.ToString().ToLowerInvariant(),
            passedChecks = health.PassedChecks,
            totalChecks = health.ApplicableChecks,
            summary = health.Summary,
            deploymentId = health.DeploymentId
        });
    }

    /// <summary>
    /// Explicitly provisions Postgres and/or Redis on a project's Railway server, wiring the
    /// resulting connection string(s) as env vars. Requires an existing Railway server target.
    /// </summary>
    /// <param name="id">The project to provision databases for.</param>
    /// <param name="request">Which database engines to provision.</param>
    [HttpPost("{id:guid}/railway-databases")]
    public async Task<IActionResult> ProvisionRailwayDatabases(
        Guid id,
        [FromBody] ProvisionRailwayDatabasesRequest request,
        CancellationToken cancellationToken)
    {
        var userId = RequireUserId();
        var project = await _db.Projects
            .Include(p => p.DeployTargets)
            .ThenInclude(t => t.Credential)
            .FirstOrDefaultAsync(p => p.Id == id && p.UserId == userId, cancellationToken);

        if (project is null)
        {
            return NotFound(new { error = new { code = "not_found", message = "We couldn't find that app." } });
        }

        var serverTarget = ResolveDatabaseHostServerTarget(project);

        if (serverTarget is null)
        {
            throw new DeployAIException("no_server_target", "Connect a server (Railway or Coolify) before adding databases.");
        }

        // Detected once, used for two different things: the app's own connection-string name is
        // what the wired env var must be keyed as, not just what the new database should be called.
        // This request built only the second and dropped the first, so a manual Add still wired
        // ConnectionStrings__Default while an app that reads ConnectionStrings__Postgres — Mirqab's
        // shape — crashed on the same missing-configuration exception after the database existed.
        var detected = await _railwayDatabaseProvisioning.DetectRequirementsAsync(
            project, serverTarget, project.DefaultBranch, cancellationToken);

        await _railwayDatabaseProvisioning.ProvisionAsync(
            project,
            serverTarget,
            new DatabaseProvisioningRequest(
                request.Postgres,
                request.Redis,
                detected.PostgresDatabaseName,
                detected.ConnectionStringKeys),
            cancellationToken);

        project.UpdatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(cancellationToken);
        return Ok(await MapProjectAsync(id, cancellationToken));
    }

    /// <summary>
    /// Detects which databases a project's repo needs (from docker-compose/appsettings/Prisma) and
    /// provisions exactly those on Railway automatically, rather than the caller choosing engines
    /// explicitly like <see cref="ProvisionRailwayDatabases"/>.
    /// </summary>
    /// <param name="id">The project to auto-provision databases for.</param>
    [HttpPost("{id:guid}/railway-databases/auto")]
    public async Task<IActionResult> AutoProvisionRailwayDatabases(Guid id, CancellationToken cancellationToken)
    {
        var userId = RequireUserId();
        var project = await _db.Projects
            .Include(p => p.DeployTargets)
            .ThenInclude(t => t.Credential)
            .FirstOrDefaultAsync(p => p.Id == id && p.UserId == userId, cancellationToken);

        if (project is null)
        {
            return NotFound(new { error = new { code = "not_found", message = "We couldn't find that app." } });
        }

        var serverTarget = ResolveDatabaseHostServerTarget(project);

        if (serverTarget is null)
        {
            throw new DeployAIException("no_server_target", "Connect a server (Railway or Coolify) before adding databases.");
        }

        var databaseNote = await _railwayDatabaseProvisioning.EnsureFromRepoAsync(
            project,
            serverTarget,
            project.DefaultBranch,
            cancellationToken);
        if (databaseNote is not null)
        {
            _logger.LogWarning("Auto database provisioning for project {ProjectId}: {Note}", project.Id, databaseNote);
        }

        project.UpdatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(cancellationToken);
        return Ok(await MapProjectAsync(id, cancellationToken));
    }

    private static string TargetKey(string providerName, string? role) =>
        $"{providerName.Trim().ToLowerInvariant()}|{role?.Trim().ToLowerInvariant()}";

    private static readonly IReadOnlyDictionary<Guid, (Guid CredentialId, string ProviderProjectId)> NoBindingsBefore =
        new Dictionary<Guid, (Guid, string)>();

    /// <summary>
    /// On DeployAt's servers (plan item 6.1) a deploy target may only point at a resource DeployAt created
    /// for this user. Binding is the step that hands every later endpoint (env vars, deploys, runtime logs,
    /// database info, teardown) the resource id, and on the shared Coolify the operator token acts on any
    /// tenant's.
    /// </summary>
    /// <remarks>
    /// Checked on the targets the change produced, every role included, and only where the binding
    /// changed: a binding that is the same as before is not a new claim, and re-checking it made apps
    /// DeployAt bound itself (the two-app switch, before every creation path recorded) unsaveable.
    /// </remarks>
    private async Task EnsurePlatformTargetsAreOwnedAsync(
        Guid userId,
        IEnumerable<DeployTarget> resulting,
        IReadOnlyDictionary<Guid, (Guid CredentialId, string ProviderProjectId)> before,
        CancellationToken cancellationToken)
    {
        var changed = resulting
            .Where(t => !before.TryGetValue(t.Id, out var was) ||
                        was.CredentialId != t.CredentialId ||
                        !string.Equals(was.ProviderProjectId, t.ProviderProjectId, StringComparison.Ordinal))
            .ToList();
        if (changed.Count == 0)
        {
            return;
        }

        var ids = changed.Select(t => t.CredentialId).Distinct().ToList();
        var platformConnections = await _db.ProviderCredentials
            .Where(c => ids.Contains(c.Id) && c.IsPlatform)
            .ToListAsync(cancellationToken);
        foreach (var target in changed)
        {
            var connection = platformConnections.FirstOrDefault(c => c.Id == target.CredentialId);
            if (connection is null)
            {
                continue;
            }

            if (connection.UserId != userId)
            {
                throw new DeployAIException("invalid_credential", "One of your hosting connections is missing. Reconnect it in settings.");
            }

            await _platform.EnsureMayUseApplicationAsync(connection, target.ProviderProjectId, cancellationToken);
        }
    }

    /// <summary>
    /// Applies the settings page's target list: an existing target is matched by its id when one is
    /// sent, otherwise by provider+role, and the sent config is merged into the stored one (see
    /// <see cref="DeployTargetConfig.MergeUpdate"/> for how a field is cleared); a sent target that
    /// matches nothing is added; an app target the list leaves out is soft-removed (owner decision D-G):
    /// never deployed again, but its runs stay in the project's history. It used to be deleted, and its
    /// runs and logs went with it. Sending the same provider+role again later makes a new target.
    /// Returns the targets left out, already taken out of <paramref name="project"/>'s collection; the
    /// caller marks them removed with <see cref="DeployAIDbContext.SoftRemoveTargetAsync"/>.
    /// </summary>
    private static List<DeployTarget> ApplyTargetUpdates(Project project, IReadOnlyList<ProjectTargetRequest> targets)
    {
        // Keyed by provider+role (not just provider) so a project can hold more than one
        // target per provider - e.g. a Coolify full-stack app has separate website and
        // server targets that both use providerName "coolify".
        var existingAppTargets = project.DeployTargets
            .Where(t => !DeployTargetConfig.Parse(t.ConfigJson).IsDatabaseTarget)
            .ToDictionary(t => TargetKey(t.ProviderName, DeployTargetConfig.Parse(t.ConfigJson).Role));
        var updatedKeys = new HashSet<string>();

        foreach (var target in targets)
        {
            var config = DeployTargetConfig.Parse(target.Config);
            string? keyById = null;
            if (target.Id is { } id)
            {
                keyById = existingAppTargets.FirstOrDefault(kvp => kvp.Value.Id == id).Key
                    ?? throw new DeployAIException(
                        "target_not_found",
                        "One of those settings belongs to a deployment target this app no longer has. Reload the page and try again.");
            }
            else if (config.IsDatabaseTarget)
            {
                continue;
            }

            var key = keyById ?? TargetKey(target.ProviderName, config.Role);
            updatedKeys.Add(key);
            if (existingAppTargets.TryGetValue(key, out var existing))
            {
                existing.CredentialId = target.CredentialId;
                existing.ProviderProjectId = target.ProviderProjectId;
                // Merged, never replaced: the page sends only what it can edit, and a replace
                // erased the compose file, custom domain and exposed port of every app it saved.
                existing.ConfigJson = DeployTargetConfig.Parse(existing.ConfigJson)
                    .MergeUpdate(target.Config)
                    .ToJson();
                continue;
            }

            project.DeployTargets.Add(new DeployTarget
            {
                Id = Guid.NewGuid(),
                ProjectId = project.Id,
                ProviderName = target.ProviderName,
                CredentialId = target.CredentialId,
                ProviderProjectId = target.ProviderProjectId,
                ConfigJson = target.Config ?? "{}",
                CreatedAt = DateTimeOffset.UtcNow
            });
        }

        var removed = existingAppTargets
            .Where(kvp => !updatedKeys.Contains(kvp.Key))
            .Select(kvp => kvp.Value)
            .ToList();
        foreach (var removable in removed)
        {
            project.DeployTargets.Remove(removable);
        }

        return removed;
    }

    /// <summary>
    /// Switches a project's default branch and, optionally, immediately triggers a deployment from it.
    /// </summary>
    /// <param name="id">The project to update.</param>
    /// <param name="request">The branch to switch to and whether to deploy it now.</param>
    [HttpPost("{id:guid}/use-branch-and-deploy")]
    public async Task<IActionResult> UseBranchAndDeploy(
        Guid id,
        [FromBody] UseBranchAndDeployRequest request,
        CancellationToken cancellationToken)
    {
        var userId = RequireUserId();
        var result = await _branchDeployService.UseBranchAndDeployAsync(
            userId,
            id,
            request.Branch,
            request.Deploy,
            cancellationToken);

        return Ok(new
        {
            branch = result.Branch,
            deploymentId = result.DeploymentId,
            message = result.Message
        });
    }

    /// <summary>
    /// Deletes a project and tears down its provider-side resources too (deploy targets,
    /// databases, webhooks) - not just the DeployAI record.
    /// </summary>
    /// <param name="id">The project to delete.</param>
    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(
        Guid id,
        CancellationToken cancellationToken,
        [FromQuery] bool force = false)
    {
        var userId = RequireUserId();
        await _projectTeardown.TeardownAsync(id, userId, force, cancellationToken);
        return NoContent();
    }

    // The app whose environment the provisioned databases wire into: the deployable server, on
    // either Railway or Coolify. Resolving by role (not by the "railway" provider name) is what
    // lets Coolify apps use the same database provisioning — the auto/manual endpoints were
    // Railway-only and silently failed for Coolify before.
    /// <summary>
    /// The target a database's connection string gets wired onto.
    /// </summary>
    /// <remarks>
    /// A split deploy has a dedicated server-role target, so matching on <c>role == "server"</c> was
    /// enough. A single-origin compose deploy has no such target: the server half is folded into the
    /// one target, which carries the website role because that is what faces the browser. Excluding
    /// it here is what "Add" for Mirqab's Postgres hit "Connect a server... before adding databases"
    /// against a project that plainly has one — the compose application is where the database has to
    /// attach, because it is the only Coolify resource that exists.
    /// </remarks>
    private static DeployTarget? ResolveDatabaseHostServerTarget(Project project) =>
        DatastoreOwner.Pick(
            project.DeployTargets.Where(t =>
                string.Equals(t.ProviderName, ProviderNameValues.Railway, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(t.ProviderName, ProviderNameValues.Coolify, StringComparison.OrdinalIgnoreCase)),
            t => DeployTargetConfig.Parse(t.ConfigJson));

    private async Task<object> MapProjectAsync(Guid projectId, CancellationToken cancellationToken)
    {
        var project = await _db.Projects
            .Include(p => p.DeployTargets)
            .FirstAsync(p => p.Id == projectId, cancellationToken);
        // Plan item 5.1: read-only. Production first, then by creation; a removed environment is history.
        var environments = (await _db.Environments.AsNoTracking()
                .Where(e => e.ProjectId == projectId && e.RemovedAt == null)
                .ToListAsync(cancellationToken))
            .OrderBy(e => e.Kind == EnvironmentKindValues.Production ? 0 : 1)
            .ThenBy(e => e.CreatedAt)
            .ToList();

        return new
        {
            id = project.Id,
            name = project.Name,
            logoKey = project.LogoKey,
            githubRepoFullName = project.GitHubRepoFullName,
            defaultBranch = project.DefaultBranch,
            autoDeployEnabled = project.AutoDeployEnabled,
            // Plan item 4.7: a rollback holds pushes until the user resumes; the screen has to say so.
            autoDeployPausedByRollback = project.AutoDeployPausedByRollback,
            autoDeployPausedAt = project.AutoDeployPausedAt,
            // Plan item 5.3: a push deploys only once its GitHub checks pass.
            waitForChecksBeforeDeploy = project.WaitForChecksBeforeDeploy,
            // Plan item 5.4: every pull request gets a preview of its own, when the user turned it on.
            previewsEnabled = project.PreviewsEnabled,
            health = MapHealth(project.HealthJson),
            environmentSync = MapEnvironmentSync(project.EnvironmentSyncJson),
            targets = project.DeployTargets.Select(t => new
            {
                id = t.Id,
                providerName = t.ProviderName,
                credentialId = t.CredentialId,
                providerProjectId = t.ProviderProjectId,
                config = t.ConfigJson
            }),
            environments = environments.Select(e => new
            {
                id = e.Id,
                name = e.Name,
                kind = e.Kind,
                state = e.State,
                coolifyEnvironmentName = e.CoolifyEnvironmentName,
                coolifyEnvironmentUuid = e.CoolifyEnvironmentUuid,
                pullRequestNumber = e.PullRequestNumber,
                headBranch = e.HeadBranch,
                headSha = e.HeadSha,
                expiresAt = e.ExpiresAt,
                // Plan item 5.7: what the last teardown attempt did or what is still left.
                teardownNote = e.TeardownNote,
                teardownAttemptedAt = e.TeardownAttemptedAt,
                // Plan item 5.8: where a preview is reached, and why one was not built.
                previewUrl = e.PreviewUrl,
                stateReason = e.StateReason,
                createdAt = e.CreatedAt,
                updatedAt = e.UpdatedAt
            })
        };
    }

    private static object? MapHealth(string? json)
    {
        var health = ProjectHealthState.Parse(json);
        if (health is null)
        {
            return null;
        }

        return new
        {
            lastCheckedAt = health.LastCheckedAt,
            status = health.Status.ToString().ToLowerInvariant(),
            passedChecks = health.PassedChecks,
            totalChecks = health.ApplicableChecks,
            summary = health.Summary,
            deploymentId = health.DeploymentId
        };
    }

    private static object? MapEnvironmentSync(string? json)
    {
        var state = ProjectEnvironmentSyncState.Parse(json);
        if (state is null)
        {
            return null;
        }

        return new
        {
            lastSyncedAt = state.LastSyncedAt,
            source = state.Source,
            success = state.Success,
            driftDetected = state.DriftDetected,
            resolvedWebsiteUrl = state.ResolvedWebsiteUrl,
            resolvedApiUrl = state.ResolvedApiUrl,
            verificationMessages = state.VerificationMessages,
            driftDetails = state.DriftDetails
        };
    }

    private Guid RequireUserId()
    {
        return _currentUser.UserId ?? throw new DeployAIException("unauthorized", "Sign in to continue.");
    }

    private static string BuildConfigFromPlanPart(PlanPartTargetRequest part)
    {
        if (string.Equals(part.Role, "website", StringComparison.OrdinalIgnoreCase))
        {
            var website = DeployTargetConfig.FromProfile(
                new FrontendBuildProfile(
                    part.RootDirectory ?? string.Empty,
                    part.BuildCommand ?? string.Empty,
                    part.InstallCommand ?? string.Empty,
                    part.OutputDirectory ?? string.Empty,
                    part.Framework),
                "website");

            // A single-origin compose plan sends its server half here too, on the website part,
            // because both deploy as one application and only one target is created. Dropping it
            // left the project reading as a lone SPA — see DeployTargetPlanParts.
            website.ComposeFileLocation = part.ComposeFileLocation;
            website.DomainServiceName = part.DomainServiceName;
            // Kept for the same reason as the service name beside it: a compose app's domain can
            // only be attached after its first deploy, so the value has to outlive this request.
            website.CustomDomain = part.CustomDomain;
            website.ComposeServerDirectory = part.ComposeServerDirectory;
            website.ComposeServerRootDirectory = part.ComposeServerRootDirectory;
            website.ComposeServerFramework = part.ComposeServerFramework;
            // A compose server half is bound by BoundUnitLayoutSource.ServerBinding; the config does
            // not model a second unit path, and this item adds no key for one.
            website.DetectionUnitPath = NormalizeDetectionUnitPath(part.DetectionUnitPath);
            return website.ToJson();
        }

        var server = DeployTargetConfig.FromServerProfile(
            new ServerBuildProfile(
                part.RootDirectory ?? string.Empty,
                part.BuildCommand,
                part.InstallCommand,
                part.StartCommand,
                part.Framework,
                part.DockerfilePath,
                part.ServiceDirectory ?? part.RootDirectory),
            "server");
        server.CustomDomain = part.CustomDomain;
        server.DetectionUnitPath = NormalizeDetectionUnitPath(part.DetectionUnitPath);
        return server.ToJson();
    }

    /// <summary>
    /// The unit the wizard planned a part from, in detection's path form, or <c>null</c> (unbound)
    /// when none was sent or the value is not a path inside the repository.
    /// </summary>
    /// <remarks>
    /// A wizard-created project used to be born unbound, so its first deploy guessed a binding from the
    /// stored folders — and the guess's fallback rules could settle on a different unit from the one
    /// the plan and the Coolify app's creation were built from, then outrank a later exact match (the
    /// open 1.14 finding). Unbound is always safe — the first deploy binds as before — so a value that
    /// is not usable is dropped rather than refused: the project is still created. <c>""</c> is the
    /// repository root and is kept.
    /// </remarks>
    private static string? NormalizeDetectionUnitPath(string? unitPath)
    {
        if (unitPath is null || unitPath.Any(char.IsControl) || unitPath.Contains(':'))
        {
            return null;
        }

        return RepositoryPath.Normalize(unitPath);
    }

    private static string? NormalizeLogoKey(string? logoKey)
    {
        if (string.IsNullOrWhiteSpace(logoKey))
        {
            return null;
        }

        var normalized = logoKey.Trim().ToLowerInvariant();
        return normalized.Length > 32 ? normalized[..32] : normalized;
    }

    public sealed record CreateProjectRequest(
        string Name,
        string GitHubRepoFullName,
        string DefaultBranch,
        List<ProjectTargetRequest> Targets,
        bool IncludePostgres = false,
        bool IncludeRedis = false,
        string? LogoKey = null);

    public sealed record CreateProjectFromPlanRequest(
        string Name,
        string GitHubRepoFullName,
        string DefaultBranch,
        List<PlanPartTargetRequest> Parts,
        bool? IncludePostgres = null,
        bool? IncludeRedis = null,
        string? LogoKey = null,
        List<ConfirmedProcessRequest>? ConfirmedProcesses = null,
        List<RequestedDatastoreRequest>? RequestedDatastores = null);

    /// <summary>A database the user asked, in the wizard, to run beside the app (plan item 3.37).</summary>
    /// <param name="Engine">A <c>DatastoreEngineValues</c> value (<c>mysql</c>).</param>
    /// <param name="Name">The plan's <c>declaredDatastores[].name</c>, or a name the user chose; at most 100 characters.</param>
    /// <param name="Version">An image tag (<c>8.4</c>); <c>null</c> leaves Coolify's default.</param>
    /// <param name="DeclaredIn">The plan's <c>declaredDatastores[].sourcePath</c>; <c>null</c> for one no file declares.</param>
    public sealed record RequestedDatastoreRequest(string Engine, string? Name, string? Version, string? DeclaredIn);

    /// <summary>A declared worker or cron job the user agreed, in the wizard, to run (plan item 3.26).</summary>
    /// <param name="UnitPath">The plan's <c>declaredProcesses[].unitPath</c>.</param>
    /// <param name="Name">The plan's <c>declaredProcesses[].name</c>.</param>
    /// <param name="Kind"><c>worker</c> or <c>cron</c>.</param>
    public sealed record ConfirmedProcessRequest(string UnitPath, string Name, string Kind);

    public sealed record PlanPartTargetRequest(
        string Role,
        string ProviderName,
        Guid CredentialId,
        string ProviderProjectId,
        string? RootDirectory = null,
        string? ServiceDirectory = null,
        string? BuildCommand = null,
        string? InstallCommand = null,
        string? StartCommand = null,
        string? OutputDirectory = null,
        string? Framework = null,
        string? DockerfilePath = null,
        string? ComposeFileLocation = null,
        string? DomainServiceName = null,
        string? CustomDomain = null,
        string? ComposeServerDirectory = null,
        string? ComposeServerRootDirectory = null,
        string? ComposeServerFramework = null,
        // The detected unit the wizard planned this part from (Detection.RepositoryPath form); stored
        // as the target's binding. Omitted by older clients: the first deploy binds as before.
        string? DetectionUnitPath = null);

    public sealed record UpdateProjectRequest(
        string? Name,
        string? DefaultBranch,
        List<ProjectTargetRequest>? Targets,
        string? LogoKey = null,
        bool? AutoDeployEnabled = null,
        bool? WaitForChecksBeforeDeploy = null,
        bool? PreviewsEnabled = null);

    /// <param name="Config">
    /// For an existing target, a partial update merged into its stored config: keys sent overwrite,
    /// keys left out are kept, a key sent as null or "" is cleared, and role is ignored.
    /// </param>
    /// <param name="Id">The existing target this entry updates; when omitted, matched by provider and role.</param>
    public sealed record ProjectTargetRequest(
        string ProviderName,
        Guid CredentialId,
        string ProviderProjectId,
        string? Config,
        Guid? Id = null);

    public sealed record ProvisionRailwayDatabasesRequest(bool Postgres, bool Redis);

    public sealed record UseBranchAndDeployRequest(string Branch, bool Deploy = true);
}
