using DeployAI.Api.Services.Detection;
using DeployAI.Core.AppSpec;
using DeployAI.Core.Deployments;
using DeployAI.Core.Providers;
using DeployAI.Core.Security;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.GitHub;
using Microsoft.EntityFrameworkCore;

namespace DeployAI.Api.Services.AppModel;

/// <summary>What one reference write did, and what the deploy log should say about it.</summary>
/// <param name="Wrote">True when the target's settings were written from references; false means the caller keeps the previous wiring.</param>
/// <param name="LogLines">Lines for the deploy log. Names keys and where their values come from, never a value.</param>
public sealed record ServiceEnvWriteResult(bool Wrote, IReadOnlyList<string> LogLines);

/// <summary>
/// Writes one service's settings, resolved from its references against what the provider has right now,
/// onto its app on every deploy (plan item 3.9; doc 14 §2.2, §2.5).
/// </summary>
public interface IServiceEnvironmentWriter
{
    /// <summary>
    /// Builds the app's spec, reads the live facts, resolves <paramref name="target"/>'s service and writes
    /// it in one batched call. Returns <c>Wrote = false</c> when this target is not one the writer handles
    /// (see <see cref="ServiceEnvironmentWriter.Applies"/>) or when the write could not be made; the caller
    /// then keeps the previous wiring. Never throws for a failure of its own.
    /// </summary>
    Task<ServiceEnvWriteResult> WriteAsync(
        Project project,
        DeployTarget target,
        Deployment deployment,
        ProviderCredentials credentials,
        CancellationToken cancellationToken);
}

/// <inheritdoc cref="IServiceEnvironmentWriter"/>
/// <remarks>
/// <para>
/// This replaces two guessed lists on Coolify. The server wiring wrote <c>Cors__Origins__0</c>,
/// <c>Cors__AllowedOrigins__0</c>, <c>App__BaseUrl</c> and <c>App__FrontendUrl</c> onto every .NET server
/// whatever it read, and was still the wrong guess for an API whose policy read a fifth name: its login
/// failed on CORS while the API logged nothing. The database link wrote six connection keys in URL form,
/// including into <c>ConnectionStrings__*</c>, which Npgsql does not accept. Here every key comes from what
/// the app was seen to read (plan item 3.7), and every value from what Coolify returned this deploy (3.8).
/// </para>
/// <para>
/// Runs on every deploy, so an app made before this existed gets it on its next deploy.
/// </para>
/// <para>
/// A key DeployAt bound before and no longer binds, or an expanded origin key left over when an app's origin
/// list shrank, is proposed for removal (plan item 3.24, <see cref="EnvKeyRemovals"/>) and deleted on a later
/// deploy only once the user has approved it: deleting a setting needs their consent (DD-7). Until 3.24 such
/// a key was named in the log and left on the app for good, and a dropped <c>Cors__AllowedOrigins__2</c> kept
/// letting a removed origin through CORS. Removal is advisory: it runs only after a write that went through,
/// so a failed write never withdraws or applies consent, and a failure of its own never fails the write.
/// </para>
/// </remarks>
public sealed class ServiceEnvironmentWriter(
    DeployAIDbContext db,
    IProviderFactory providers,
    IProviderManagementFactory managementFactory,
    IProviderCredentialTokenService tokens,
    IBoundUnitLayoutSource boundLayout,
    IRepositoryReader reader,
    IEnvVarDetector detector,
    IEncryptionService encryption,
    IRemovalConsentService consent,
    ILogger<ServiceEnvironmentWriter> logger) : IServiceEnvironmentWriter
{
    private static readonly AppServiceScan Unread = new([], IsInconclusive: true, []);

    /// <summary>The deploy-log line for a reference write that did not happen.</summary>
    public static string CouldNotWriteLine(string reason) =>
        $"Could not set settings from references ({reason}); used the previous wiring.";

    /// <summary>
    /// Whether this run writes <paramref name="target"/>'s settings from references: a Coolify website,
    /// server or worker (plan item 3.16) the app model has given a service, or a Coolify compose app (plan item
    /// 3.47), whose one target stands for both halves and is bound only the keys its compose file passes.
    /// </summary>
    public static bool Applies(DeployTarget target)
    {
        if (target.ServiceId is null
            || string.IsNullOrWhiteSpace(target.ProviderProjectId)
            || !string.Equals(target.ProviderName, ProviderNameValues.Coolify, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var config = DeployTargetConfig.Parse(target.ConfigJson);
        return config.IsDeployableTarget
            && (DeploymentPartRoles.Is(config.Role, DeploymentPartRoles.Website)
                || DeploymentPartRoles.Is(config.Role, DeploymentPartRoles.Server)
                || DeploymentPartRoles.Is(config.Role, DeploymentPartRoles.Worker));
    }

    public async Task<ServiceEnvWriteResult> WriteAsync(
        Project project,
        DeployTarget target,
        Deployment deployment,
        ProviderCredentials credentials,
        CancellationToken cancellationToken)
    {
        if (!Applies(target))
        {
            return new ServiceEnvWriteResult(false, []);
        }

        try
        {
            return await WriteCoreAsync(project, target, deployment, credentials, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // Advisory: the caller runs the previous wiring, so a failure here costs the deploy nothing it
            // had before. The exception text stays in the server log; it can carry a provider's response.
            logger.LogWarning(ex, "Could not write settings from references for target {TargetId}", target.Id);
            return new ServiceEnvWriteResult(false, [CouldNotWriteLine(Describe(ex))]);
        }
    }

    private async Task<ServiceEnvWriteResult> WriteCoreAsync(
        Project project,
        DeployTarget target,
        Deployment deployment,
        ProviderCredentials credentials,
        CancellationToken cancellationToken)
    {
        var gitRef = deployment.GitCommitSha ?? deployment.Branch;
        var targets = (await db.DeployTargets
                .Include(t => t.Credential)
                .Where(t => t.ProjectId == project.Id)
                .ToListAsync(cancellationToken))
            .OrderBy(t => t.CreatedAt)
            .ThenBy(t => t.Id)
            .ToList();
        var services = (await db.Services
                .Where(s => s.ProjectId == project.Id)
                .ToListAsync(cancellationToken))
            .OrderBy(s => s.CreatedAt)
            .ThenBy(s => s.Name, StringComparer.Ordinal)
            .ToList();
        var own = services.FirstOrDefault(s => s.Id == target.ServiceId)
            ?? throw new Refused("this app's service record is missing");

        // Live facts are read from Coolify only this run. A Coolify server paired with a Vercel website
        // would resolve its CORS key as "could not look", and the guessed write that did reach it would be
        // skipped: the server would lose an origin it has today. So the whole app stays on the previous
        // wiring until every part of it can be read.
        if (targets.FirstOrDefault(t => t.ServiceId is not null
                && DeployTargetConfig.Parse(t.ConfigJson).IsDeployableTarget
                && !string.Equals(t.ProviderName, ProviderNameValues.Coolify, StringComparison.OrdinalIgnoreCase)) is { } elsewhere)
        {
            return new ServiceEnvWriteResult(false,
            [
                $"Settings were not set from references: part of this app runs on {elsewhere.ProviderName}, and DeployAt "
                + "reads live addresses only from Coolify so far; used the previous wiring."
            ]);
        }

        // 1. What the spec is built from.
        var githubToken = await ReadGitHubTokenAsync(project, cancellationToken);
        var primaries = new Dictionary<Guid, DeployTarget>();
        var inputs = new List<AppServiceInput>();
        foreach (var service in services)
        {
            var primary = targets.FirstOrDefault(t => t.ServiceId == service.Id && DeployTargetConfig.Parse(t.ConfigJson).IsDeployableTarget);
            if (primary is not null)
            {
                primaries[service.Id] = primary;
            }

            var config = primary is null ? null : DeployTargetConfig.Parse(primary.ConfigJson);
            var role = config is null ? AppServiceRole.Declared
                : config.IsComposeTarget ? AppServiceRole.Compose
                : DeploymentPartRoles.Is(config.Role, DeploymentPartRoles.Website) ? AppServiceRole.Website
                : DeploymentPartRoles.Is(config.Role, DeploymentPartRoles.Server) ? AppServiceRole.Server
                : AppServiceRole.Declared;
            var kind = ServiceKindValues.TryParse(service.Kind, out var parsed) ? parsed
                : role == AppServiceRole.Website ? ServiceKind.Static : ServiceKind.Web;

            // A worker DeployAt created (plan item 3.16) stays a declared service, but it has a target on
            // its unit, so it is scanned from it like a server: what its code reads decides what it gets.
            var scanned = role != AppServiceRole.Declared
                || DeploymentPartRoles.Is(config?.Role, DeploymentPartRoles.Worker);
            string? composeFile = null;
            AppServiceScan? scan;
            if (primary is not null && role == AppServiceRole.Compose)
            {
                var location = ComposeLocation(config!);
                composeFile = location.FileName;
                scan = await ScanComposeAsync(project, primary, location, gitRef, githubToken, cancellationToken);
                if (scan is null)
                {
                    // Without the file DeployAt cannot tell which keys reach a container, so writing any of
                    // them would be the guess this replaces; the caller keeps the previous wiring instead.
                    if (service.Id == own.Id)
                    {
                        throw new Refused($"could not read {location.FileName}");
                    }

                    scan = Unread;
                }
            }
            else
            {
                scan = primary is not null && scanned
                    ? await ScanAsync(project, primary, gitRef, githubToken, cancellationToken)
                    : null;
            }

            inputs.Add(new AppServiceInput(
                service.Name,
                kind,
                role,
                config?.Framework,
                service.UnitPath,
                scan,
                SingleOriginCompose: config?.IsComposeTarget == true,
                CronSchedule: service.CronSchedule,
                StartCommand: service.StartCommand,
                ComposeFile: composeFile));
        }

        var rows = await db.Datastores
            .Where(d => d.ProjectId == project.Id)
            .ToListAsync(cancellationToken);
        var datastores = Datastores(targets, rows);

        var environment = target.EnvironmentId is { } environmentId
            ? await db.Environments.FirstOrDefaultAsync(e => e.Id == environmentId, cancellationToken)
            : null;
        var environmentName = environment?.Name ?? AppModelService.ProductionName;
        var environmentKind = EnvironmentKindValues.TryParse(environment?.Kind, out var parsedKind) ? parsedKind : EnvironmentKind.Production;

        var userSetKeys = ReadUserSetKeys(project);
        var built = AppSpecBuilder.Build(new AppSpecInputs(
            environmentName,
            environmentKind,
            inputs,
            datastores.Select(d => d.Spec).ToList(),
            userSetKeys));
        if (AppSpecValidator.Validate(built.Spec) is { Count: > 0 } errors)
        {
            throw new Refused($"this app's settings did not check out: {errors[0].Message}");
        }

        var previouslyBound = BoundKeys(own.EnvBindingsJson);

        // 2. What the provider has right now.
        var facts = await ReadLiveFactsAsync(target, credentials, services, primaries, datastores, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);

        // 3. Resolve, and write only this target's service.
        var resolved = Core.AppSpec.ReferenceResolver.Resolve(built.Spec, facts, new SystemContext(environmentName, deployment.GitCommitSha));
        var mine = resolved.Services.FirstOrDefault(s => s.Name == own.Name)
            ?? throw new Refused("this app's service was not in its settings");

        var management = managementFactory.GetManagement(target.ProviderName)
            ?? throw new Refused("no settings writer is registered for this provider");
        var live = await ListLiveAsync(management, credentials, target, mine, cancellationToken);
        await WriteAsync(management, credentials, target.ProviderProjectId, mine, live, cancellationToken);

        // Stored only once the write went through: the runner saves the shared context later whatever
        // happened, and bindings kept from a failed write made the next deploy report "No longer set from
        // references" against keys that were never written.
        StoreBindings(services, built.Spec);
        await db.SaveChangesAsync(cancellationToken);

        var removals = await ReconcileRemovalsAsync(
            project, target, own, management, credentials, live, previouslyBound,
            built.Spec.Services.First(s => s.Name == own.Name).Env.Select(b => b.Key).ToList(),
            mine.Env.Select(e => e.Key).ToList(),
            userSetKeys,
            cancellationToken);

        return new ServiceEnvWriteResult(true, LogLines(mine, built, own.Name, [.. NotProvisioned(rows, datastores, built, own.Name), .. removals]));
    }

    /// <summary>
    /// The datastores references can resolve against: each database target, under the name its datastore
    /// row holds (plan item 3.30). Named by engine and age on every deploy, deleting the older Postgres
    /// renamed the younger one and moved every reference to it; the row's name never changes. A database
    /// target with no row yet (its first deploy, before the app-model sync recorded it) falls back to that
    /// rule, skipping the names rows already hold. Rows with no live target are not resolvable and are left
    /// out. Kept in target age order: the builder binds the first datastore of an engine.
    /// </summary>
    internal static List<(DatastoreSpec Spec, DeployTarget Target)> Datastores(
        IReadOnlyList<DeployTarget> targets,
        IReadOnlyList<Datastore> rows)
    {
        var taken = new HashSet<string>(rows.Select(r => r.Name), StringComparer.OrdinalIgnoreCase);
        var datastores = new List<(DatastoreSpec Spec, DeployTarget Target)>();
        foreach (var database in targets.Where(t => DeployTargetConfig.Parse(t.ConfigJson).IsDatabaseTarget))
        {
            if (!DatastoreEngineValues.TryParse(DeployTargetConfig.Parse(database.ConfigJson).DatabaseEngine, out var engine))
            {
                continue;
            }

            var name = rows.FirstOrDefault(r => r.DeployTargetId == database.Id)?.Name;
            if (name is null)
            {
                name = ServiceNaming.Suggest(DatastoreEngineValues.ToValue(engine), null, taken);
                taken.Add(name);
            }

            datastores.Add((new DatastoreSpec(name, engine), database));
        }

        return datastores;
    }

    /// <summary>
    /// One line per declared datastore nothing has provisioned yet that this service would have been bound
    /// to: the app reads a key of its kind and no provisioned datastore of that engine answers it. A
    /// declaration nothing reads is not worth a line on every deploy.
    /// </summary>
    private static IEnumerable<string> NotProvisioned(
        IReadOnlyList<Datastore> rows,
        IReadOnlyList<(DatastoreSpec Spec, DeployTarget Target)> datastores,
        AppSpecBuildResult built,
        string service)
    {
        var resolvable = datastores.Select(d => d.Target.Id).ToHashSet();
        var pending = new List<(DatastoreSpec Spec, Datastore Row)>();
        foreach (var row in rows
                     .Where(r => r.DeployTargetId is not { } id || !resolvable.Contains(id))
                     .Where(r => r.Origin == DatastoreOriginValues.Declared)
                     .OrderBy(r => r.Name, StringComparer.Ordinal))
        {
            if (DatastoreEngineValues.TryParse(row.Engine, out var engine))
            {
                pending.Add((new DatastoreSpec(row.Name, engine), row));
            }
        }

        // The spec's datastores as they will be once everything declared exists: a key the builder left
        // unbound names a pending row only when that row is the one it would then bind.
        IReadOnlyList<DatastoreSpec> all = [.. datastores.Select(d => d.Spec), .. pending.Select(p => p.Spec)];
        var wanted = built.Notes
            .Where(n => n.Service == service && n.Key is not null)
            .Select(n => AppSpecBuilder.EngineReading(n.Key!, all))
            .OfType<DatastoreSpec>()
            .ToHashSet();

        foreach (var (spec, row) in pending)
        {
            if (wanted.Contains(spec))
            {
                yield return $"Not provisioned yet: {row.Name} ({row.Engine}, declared in {row.DeclaredIn ?? "the repository"}).";
            }
        }
    }

    /// <summary>
    /// The app's settings as Coolify holds them, read once per write. Null means "could not look": the
    /// removal step then proposes and withdraws nothing. A write that has a build-time key cannot go ahead
    /// without the list (see <see cref="WriteAsync(IProviderManagement, ProviderCredentials, string, ResolvedService, IReadOnlyList{ProviderEnvVar}?, CancellationToken)"/>),
    /// so there the failure stands.
    /// </summary>
    private async Task<IReadOnlyList<ProviderEnvVar>?> ListLiveAsync(
        IProviderManagement management,
        ProviderCredentials credentials,
        DeployTarget target,
        ResolvedService service,
        CancellationToken cancellationToken)
    {
        try
        {
            return await management.ListEnvVarsAsync(credentials, target.ProviderProjectId, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !service.Env.Any(e => e.BuildTime))
        {
            logger.LogWarning(ex, "Could not list the settings of target {TargetId}", target.Id);
            return null;
        }
    }

    /// <summary>
    /// Proposes the keys this run no longer wants and deletes the ones the user approved (plan item 3.24).
    /// Runs only after a write that went through. Advisory: a failure is logged and named in one deploy-log
    /// line, never thrown. Returns the deploy-log lines; none carries a value.
    /// </summary>
    private async Task<IReadOnlyList<string>> ReconcileRemovalsAsync(
        Project project,
        DeployTarget target,
        Service own,
        IProviderManagement management,
        ProviderCredentials credentials,
        IReadOnlyList<ProviderEnvVar>? live,
        IReadOnlyList<string> previouslyBound,
        IReadOnlyList<string> boundNow,
        IReadOnlyList<string> writtenNow,
        IReadOnlyCollection<string> userSetKeys,
        CancellationToken cancellationToken)
    {
        if (live is null)
        {
            // Syncing against an empty list would withdraw every approval the user gave.
            return ["Could not check for settings to remove (Coolify's list of this app's settings could not be read); nothing was proposed or removed."];
        }

        var kind = RemovalKindValues.ToValue(RemovalKind.EnvKey);
        var lines = new List<string>();
        try
        {
            // A failed removal is carried too: its line promised it would be proposed again, and the bindings
            // forgot the key one deploy after it was dropped.
            var carried = (await consent.ListAsync(project.Id, cancellationToken))
                .Where(r => r.Kind == kind && r.DeployTargetId == target.Id
                    && r.Status is RemovalStatusValues.Proposed or RemovalStatusValues.Approved
                        or RemovalStatusValues.Dismissed or RemovalStatusValues.Failed)
                .Select(r => r.Subject)
                .ToList();
            var candidates = EnvKeyRemovals.Candidates(
                target.Id, own.Id, previouslyBound, boundNow, writtenNow, live.Select(e => e.Key).ToList(), userSetKeys, carried);
            var rows = await consent.SyncAsync(project.Id, RemovalKind.EnvKey, target.Id, candidates, cancellationToken);

            foreach (var approved in await consent.ApprovedAsync(project.Id, RemovalKind.EnvKey, target.Id, cancellationToken))
            {
                var matches = live.Where(e => string.Equals(e.Key, approved.Subject, StringComparison.Ordinal)).ToList();
                if (matches.Count == 0)
                {
                    await consent.RecordOutcomeAsync(approved.Id, applied: true, "already gone", cancellationToken);
                    continue;
                }

                try
                {
                    foreach (var match in matches)
                    {
                        await management.DeleteEnvVarAsync(credentials, target.ProviderProjectId, match.Id, cancellationToken);
                    }

                    await consent.RecordOutcomeAsync(approved.Id, applied: true, "removed", cancellationToken);
                    lines.Add($"Removed setting {approved.Subject}, as you approved.");
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    logger.LogWarning(ex, "Could not remove setting {Key} from target {TargetId}", approved.Subject, target.Id);
                    var why = Describe(ex);
                    await consent.RecordOutcomeAsync(approved.Id, applied: false, why, cancellationToken);
                    lines.Add($"Could not remove setting {approved.Subject} ({why}); it will be proposed again.");
                }
            }

            var waiting = rows.Values
                .Where(r => r.Status == RemovalStatusValues.Proposed)
                .Select(r => r.Subject)
                .OrderBy(s => s, StringComparer.Ordinal)
                .ToList();
            if (waiting.Count > 0)
            {
                lines.Add($"Waiting for your go-ahead to remove: {string.Join(", ", waiting)} (Settings, Removals).");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not reconcile setting removals for target {TargetId}", target.Id);
            lines.Add($"Could not finish checking for settings to remove ({Describe(ex)}); the rest waits for the next deploy.");
        }

        return lines;
    }

    private async Task<string?> ReadGitHubTokenAsync(Project project, CancellationToken cancellationToken)
    {
        try
        {
            var user = await db.Users.FirstOrDefaultAsync(u => u.Id == project.UserId, cancellationToken);
            return user is { GitHubTokenEncrypted.Length: > 0 } ? encryption.Decrypt(user.GitHubTokenEncrypted) : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Every scan then reports it could not look, and the builder says so per key.
            logger.LogWarning(ex, "Could not read the GitHub token of project {ProjectId}", project.Id);
            return null;
        }
    }

    /// <summary>The env scan of one target, read exactly as <see cref="RequiredConfigurationCheck"/> reads it. A blind read is inconclusive, never empty.</summary>
    private async Task<AppServiceScan> ScanAsync(
        Project project,
        DeployTarget target,
        string gitRef,
        string? githubToken,
        CancellationToken cancellationToken)
    {
        var parts = project.GitHubRepoFullName.Split('/', 2, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (githubToken is null || parts.Length != 2)
        {
            return Unread;
        }

        try
        {
            var bound = await boundLayout.ResolveAsync(project, target, gitRef, githubToken, cancellationToken);
            var layout = bound.Layout;
            if (layout.IsInconclusive)
            {
                return Unread;
            }

            async Task<string?> Read(string file) =>
                (await reader.FindAsync(githubToken, parts[0], parts[1], gitRef, layout, file, cancellationToken))?.Content;

            return AppServiceScan.From(detector.Detect(new EnvScanInputs(
                AppsettingsContent: await Read("appsettings.json"),
                DotEnvExampleContent: await Read(".env.example"),
                ComposeContent: await Read("docker-compose.yml"))));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not read the configuration of target {TargetId} at {Ref}", target.Id, gitRef);
            return Unread;
        }
    }

    /// <summary>
    /// Where a compose target's file is: Coolify reads <c>docker_compose_location</c> relative to the base
    /// directory, and DeployAt sends <c>base_directory</c> "/" for every compose app, so the file is read from the
    /// repository root. <see cref="DeployTargetConfig.RootDirectory"/> is deliberately ignored: on a compose
    /// target it is the website half's folder ("client"), and joining it read client/docker-compose.yml, found
    /// nothing, and left every such app on the guessed key list this path replaces (review of plan item 3.47).
    /// </summary>
    internal static (string Directory, string FileName) ComposeLocation(DeployTargetConfig config)
    {
        var path = (config.ComposeFileLocation ?? string.Empty).Trim().Trim('/');
        var slash = path.LastIndexOf('/');
        return slash < 0 ? (string.Empty, path) : (path[..slash], path[(slash + 1)..]);
    }

    /// <summary>
    /// A compose app's env scan (plan item 3.47): its compose file, read from where Coolify reads it, plus what
    /// the code of its bound unit reads, so a key the code reads and the file does not pass can be named.
    /// Null when the compose file could not be read: then nothing says which keys reach a container. A code
    /// read that fails costs only those names, never the write.
    /// </summary>
    private async Task<AppServiceScan?> ScanComposeAsync(
        Project project,
        DeployTarget target,
        (string Directory, string FileName) location,
        string gitRef,
        string? githubToken,
        CancellationToken cancellationToken)
    {
        var parts = project.GitHubRepoFullName.Split('/', 2, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (githubToken is null || parts.Length != 2 || location.FileName.Length == 0)
        {
            return null;
        }

        string? compose;
        try
        {
            var directory = new RepositoryLayout(location.Directory, location.Directory, null, [location.Directory], [location.Directory]);
            compose = (await reader.FindAsync(githubToken, parts[0], parts[1], gitRef, directory, location.FileName, cancellationToken))?.Content;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not read the compose file of target {TargetId} at {Ref}", target.Id, gitRef);
            return null;
        }

        if (string.IsNullOrWhiteSpace(compose))
        {
            return null;
        }

        string? dotEnv = null;
        string? appsettings = null;
        try
        {
            var layout = (await boundLayout.ResolveAsync(project, target, gitRef, githubToken, cancellationToken)).Layout;
            if (!layout.IsInconclusive)
            {
                dotEnv = (await reader.FindAsync(githubToken, parts[0], parts[1], gitRef, layout, ".env.example", cancellationToken))?.Content;
                appsettings = (await reader.FindAsync(githubToken, parts[0], parts[1], gitRef, layout, "appsettings.json", cancellationToken))?.Content;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not read the code configuration of compose target {TargetId} at {Ref}", target.Id, gitRef);
        }

        return AppServiceScan.From(detector.Detect(new EnvScanInputs(
            ComposeContent: compose,
            DotEnvExampleContent: dotEnv,
            AppsettingsContent: appsettings)));
    }

    /// <summary>
    /// The key names the user set. Decrypted for the names only; the values are never read into the spec
    /// or logged. A store that cannot be decrypted throws: writing without knowing which keys are the
    /// user's could overwrite one.
    /// </summary>
    private IReadOnlyCollection<string> ReadUserSetKeys(Project project)
    {
        if (project.EnvironmentVariablesEncrypted is not { Length: > 0 } stored)
        {
            return [];
        }

        try
        {
            return ProjectEnvironmentStore.Parse(encryption.Decrypt(stored)).AllKeys().ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new Refused("the settings you set could not be read, so DeployAt could not tell which are yours", ex);
        }
    }

    private static IReadOnlyList<string> BoundKeys(string? json) =>
        StoredBindings.TryParse(json, out var bindings) ? bindings.Select(b => b.Key).ToList() : [];

    private static void StoreBindings(IReadOnlyList<Service> services, Core.AppSpec.AppSpec spec)
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var built in spec.Services)
        {
            var service = services.FirstOrDefault(s => s.Name == built.Name);
            var json = StoredBindings.Serialize(built.Env);
            if (service is not null && !string.Equals(service.EnvBindingsJson, json, StringComparison.Ordinal))
            {
                service.EnvBindingsJson = json;
                service.UpdatedAt = now;
            }
        }
    }

    private async Task<LiveFacts> ReadLiveFactsAsync(
        DeployTarget target,
        ProviderCredentials credentials,
        IReadOnlyList<Service> services,
        IReadOnlyDictionary<Guid, DeployTarget> primaries,
        IReadOnlyList<(DatastoreSpec Spec, DeployTarget Target)> datastores,
        CancellationToken cancellationToken)
    {
        static bool OnCoolify(DeployTarget t) =>
            string.Equals(t.ProviderName, ProviderNameValues.Coolify, StringComparison.OrdinalIgnoreCase);

        var apps = primaries.Values.Where(t => OnCoolify(t) && !string.IsNullOrWhiteSpace(t.ProviderProjectId)).ToList();
        var databases = datastores.Select(d => d.Target).Where(t => OnCoolify(t) && !string.IsNullOrWhiteSpace(t.ProviderProjectId)).ToList();
        var liveApps = new Dictionary<Guid, LiveApplication>();
        var liveDatabases = new Dictionary<Guid, LiveDatabase>();
        var unread = new Dictionary<Guid, string>();

        var reconciler = providers.GetProvider(ProviderNameValues.Coolify) as IProviderAppReconciler
            ?? throw new Refused("Coolify's live state cannot be read");

        // One read per Coolify connection: an app's resources can sit on more than one instance.
        foreach (var group in apps.Concat(databases).GroupBy(t => t.CredentialId))
        {
            ProviderCredentials connection;
            if (group.Key == target.CredentialId)
            {
                connection = credentials;
            }
            else
            {
                try
                {
                    connection = new ProviderCredentials(await tokens.GetTokenAsync(group.First().Credential, cancellationToken));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "Could not open the Coolify connection {CredentialId}", group.Key);
                    foreach (var member in group)
                    {
                        unread[member.Id] = "DeployAt could not open the Coolify connection it lives on";
                    }

                    continue;
                }
            }

            var groupApps = group.Where(apps.Contains).ToList();
            var groupDatabases = group.Where(databases.Contains).ToList();
            var state = await reconciler.ReadLiveStateAsync(
                connection,
                new LiveStateRequest(
                    groupApps.Select(t => new LiveApplicationRequest(t.ProviderProjectId, Placement(t))).ToList(),
                    groupDatabases.Select(t => DatabaseUuid(t.ProviderProjectId)).ToList()),
                cancellationToken);

            foreach (var app in groupApps)
            {
                if (state.Applications.FirstOrDefault(a => a.Id == app.ProviderProjectId) is { } live)
                {
                    liveApps[app.Id] = live;
                    if (live.State == LiveReadState.Found)
                    {
                        RecordPlacement(app, live);
                    }
                }
            }

            foreach (var database in groupDatabases)
            {
                if (state.Databases.FirstOrDefault(d => d.Id == DatabaseUuid(database.ProviderProjectId)) is { } live)
                {
                    liveDatabases[database.Id] = live;
                }
            }
        }

        var serviceFacts = services.Select(service =>
        {
            if (!primaries.TryGetValue(service.Id, out var app) || string.IsNullOrWhiteSpace(app.ProviderProjectId))
            {
                return ServiceFact(service.Name, FactState.NotCreated, $"{service.Name} has not been created yet");
            }

            if (!OnCoolify(app))
            {
                return ServiceFact(service.Name, FactState.CouldNotRead, $"DeployAt reads live settings only from Coolify so far, and {service.Name} is not on Coolify");
            }

            if (!liveApps.TryGetValue(app.Id, out var live))
            {
                return ServiceFact(service.Name, FactState.CouldNotRead,
                    unread.GetValueOrDefault(app.Id) ?? $"DeployAt could not read {service.Name} from Coolify");
            }

            return live.State switch
            {
                LiveReadState.Found => new ServiceFacts(service.Name, FactState.Known, live.Domains.FirstOrDefault(), live.Domains,
                    live.PrivateHost, live.Port, live.Reason),
                LiveReadState.NotFound => ServiceFact(service.Name, FactState.NotCreated, $"{service.Name} has not been created yet"),
                _ => ServiceFact(service.Name, FactState.CouldNotRead, live.Reason ?? $"DeployAt could not read {service.Name} from Coolify")
            };
        }).ToList();

        var datastoreFacts = datastores.Select(d =>
        {
            if (!liveDatabases.TryGetValue(d.Target.Id, out var live))
            {
                var why = unread.GetValueOrDefault(d.Target.Id)
                    ?? (OnCoolify(d.Target)
                        ? $"DeployAt could not read {d.Spec.Name} from Coolify"
                        : $"DeployAt reads live settings only from Coolify so far, and {d.Spec.Name} is not on Coolify");
                return new DatastoreFacts(d.Spec.Name, d.Spec.Engine, FactState.CouldNotRead, null, why);
            }

            return live.State switch
            {
                LiveReadState.Found => new DatastoreFacts(d.Spec.Name, d.Spec.Engine, FactState.Known, live.InternalUrl, null),
                LiveReadState.NotFound => new DatastoreFacts(d.Spec.Name, d.Spec.Engine, FactState.NotCreated, null, live.Reason),
                _ => new DatastoreFacts(d.Spec.Name, d.Spec.Engine, FactState.CouldNotRead, null, live.Reason)
            };
        }).ToList();

        return new LiveFacts(serviceFacts, datastoreFacts);

        static ServiceFacts ServiceFact(string name, FactState state, string reason) => new(name, state, null, [], null, null, reason);
    }

    private static KnownPlacement? Placement(DeployTarget target) =>
        !string.IsNullOrWhiteSpace(target.CoolifyProjectUuid) && !string.IsNullOrWhiteSpace(target.CoolifyEnvironmentUuid)
            ? new KnownPlacement(target.CoolifyProjectUuid, target.CoolifyEnvironmentUuid)
            : null;

    /// <summary>A Coolify database target stores <c>{uuid}|{environment}</c>; the uuid is what Coolify reads by.</summary>
    private static string DatabaseUuid(string providerProjectId)
    {
        var separator = providerProjectId.IndexOf('|', StringComparison.Ordinal);
        return separator < 0 ? providerProjectId : providerProjectId[..separator];
    }

    /// <summary>Copies what Coolify reported onto the target's placement columns, touching only those that changed.</summary>
    private static void RecordPlacement(DeployTarget target, LiveApplication live)
    {
        static void Set(string? value, string? current, Action<string> assign)
        {
            if (!string.IsNullOrWhiteSpace(value) && !string.Equals(value, current, StringComparison.Ordinal))
            {
                assign(value);
            }
        }

        Set(live.ProjectUuid, target.CoolifyProjectUuid, v => target.CoolifyProjectUuid = v);
        Set(live.EnvironmentUuid, target.CoolifyEnvironmentUuid, v => target.CoolifyEnvironmentUuid = v);
        Set(live.ServerUuid, target.CoolifyServerUuid, v => target.CoolifyServerUuid = v);
        Set(live.DestinationUuid, target.CoolifyDestinationUuid, v => target.CoolifyDestinationUuid = v);
    }

    private static async Task WriteAsync(
        IProviderManagement management,
        ProviderCredentials credentials,
        string app,
        ResolvedService service,
        IReadOnlyList<ProviderEnvVar>? existing,
        CancellationToken cancellationToken)
    {
        // Coolify's update path guards is_buildtime with has(), so an upsert cannot promote a record that
        // exists as runtime-only; the build would never see it. Same reason, and same remedy, as
        // FrontendEnvironmentWiringService.WriteCoolifyApiBaseAsync: delete it, and let the create mark it.
        // The list is null only when it could not be read and nothing here is build-time (ListLiveAsync).
        var buildTime = service.Env.Where(e => e.BuildTime).Select(e => e.Key).ToHashSet(StringComparer.Ordinal);
        if (buildTime.Count > 0 && existing is not null)
        {
            foreach (var stale in existing.Where(e => !e.IsBuildTime && buildTime.Contains(e.Key)))
            {
                await management.DeleteEnvVarAsync(credentials, app, stale.Id, cancellationToken);
            }
        }

        // Plain, not secret, for a secret value: the database link this replaces wrote plain, and Coolify's
        // is_shown_once would lock the value in its UI. Production scope only (no "preview" target).
        await management.UpsertEnvVarsAsync(
            credentials,
            app,
            service.Env
                .Select(e => new UpsertProviderEnvVarRequest(
                    e.Key, e.Value, e.BuildTime ? ProviderEnvVarTypes.BuildTime : ProviderEnvVarTypes.Plain, []))
                .ToList(),
            cancellationToken);
    }

    private static IReadOnlyList<string> LogLines(
        ResolvedService service,
        AppSpecBuildResult built,
        string name,
        IReadOnlyList<string> removals)
    {
        var lines = new List<string>();
        var own = service.Env.Where(e => e.Provenance != "system").ToList();
        var system = service.Env.Count - own.Count;
        var summary = own.Count == 0
            ? "none beyond DeployAt's own"
            : string.Join("; ", own.Select(e => $"{e.Key} <- {Source(e)}{Flags(e)}"));
        lines.Add($"Settings from references: {summary}"
            + (system > 0 ? $"; plus {system} DeployAt system setting(s) (DEPLOYAT_*)." : "."));

        foreach (var missing in service.Unresolved)
        {
            lines.Add(missing.CouldNotLook
                ? $"Not set: {missing.Key} (DeployAt could not look: {missing.Reason})."
                : $"Not set: {missing.Key} ({missing.Reason}).");
        }

        // Why a binding came from a fallback, or why one a user might expect is absent. Bindings detected in
        // the repository are already explained by the summary.
        foreach (var why in built.Notes
                     .Where(n => n.Service == name
                         && !n.Why.StartsWith("Detected in ", StringComparison.Ordinal)
                         && !n.Why.StartsWith("The app reads the connection string", StringComparison.Ordinal))
                     .Select(n => n.Why)
                     .Distinct(StringComparer.Ordinal))
        {
            lines.Add(why);
        }

        lines.AddRange(removals);

        lines.Add($"Settings hash {service.EnvHash[..12]}.");
        return lines;
    }

    private static string Flags(ResolvedEnv env) => (env.BuildTime, env.Secret) switch
    {
        (true, true) => " (build-time, secret, value hidden)",
        (true, false) => " (build-time)",
        (false, true) => " (secret, value hidden)",
        _ => string.Empty
    };

    /// <summary>Where a value came from, in words: "api's public address", "postgres".</summary>
    private static string Source(ResolvedEnv env)
    {
        const string prefix = "reference ";
        if (!env.Provenance.StartsWith(prefix, StringComparison.Ordinal))
        {
            return env.Provenance;
        }

        return string.Join(" and ", env.Provenance[prefix.Length..]
            .Split(", ", StringSplitOptions.RemoveEmptyEntries)
            .Select(token =>
            {
                var dot = token.IndexOf('.', StringComparison.Ordinal);
                var (who, field) = dot < 0 ? (token, string.Empty) : (token[..dot], token[(dot + 1)..]);
                return field switch
                {
                    ReferenceFields.PublicUrl => $"{who}'s public address",
                    ReferenceFields.PublicOrigins => $"{who}'s public origins",
                    ReferenceFields.PrivateUrl => $"{who}'s private address",
                    ReferenceFields.PrivateHost => $"{who}'s private host",
                    ReferenceFields.Port => $"{who}'s port",
                    ReferenceFields.Host => $"{who}'s host",
                    _ => who
                };
            }));
    }

    private static string Describe(Exception ex) => ex switch
    {
        HttpRequestException => "Coolify could not be reached",
        TaskCanceledException or TimeoutException => "a request to Coolify timed out",
        Refused => ex.Message,
        _ => $"an unexpected {ex.GetType().Name}"
    };

    /// <summary>A reason this writer stopped, worded for the deploy log; never carries a value.</summary>
    private sealed class Refused(string message, Exception? inner = null) : Exception(message, inner);
}
