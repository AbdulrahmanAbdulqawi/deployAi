using DeployAI.Core.AppSpec;
using DeployAI.Core.Deployments;
using DeployAI.Core.Exceptions;
using DeployAI.Core.Providers;
using DeployAI.Data;
using DeployAI.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace DeployAI.Api.Services.AppModel;

/// <summary>
/// The datastores a user asked DeployAt to run (plan item 3.36): adding one, requesting one a file
/// declared, and ensuring every requested one exists beside the app's Coolify server.
/// </summary>
public interface IDatastoreProvisioningService
{
    /// <summary>
    /// Records a datastore the user added that no file declares, already requested. Its name is chosen
    /// in the namespace references resolve against (services and datastores together) and never
    /// changes; the next deploy creates it.
    /// </summary>
    Task<Datastore> AddAsync(Project project, DatastoreEngine engine, string? version, string? name, CancellationToken ct);

    /// <summary>Marks a datastore of <paramref name="project"/> as requested; a no-op when it already is.</summary>
    /// <exception cref="DeployAIException">No datastore with that id belongs to the project.</exception>
    Task RequestAsync(Project project, Guid datastoreId, CancellationToken ct);

    /// <summary>
    /// Ensures every requested datastore of <paramref name="project"/> exists on Coolify beside its
    /// server and is linked to a database target of its own. Returns deploy-log lines; never throws
    /// except on cancellation — each datastore that could not be ensured is its own line.
    /// </summary>
    Task<IReadOnlyList<string>> EnsureRequestedAsync(Project project, CancellationToken ct);
}

/// <inheritdoc />
/// <remarks>
/// <para>
/// The ensure runs on every deploy, not once when the user asks. That is the standing rule "a fix has
/// to reach the resources that already exist": an operation that runs only at request time never runs
/// again, so a database someone deleted by hand in Coolify would stay deleted while the app's settings
/// still pointed at it, and a request recorded before this code existed would never be honoured at all.
/// The provider's ensure is idempotent by contract (the same name and engine beside the app is returned,
/// not created again), so the steady state of a second deploy is one read and no write.
/// </para>
/// <para>
/// A requested Postgres or Redis may already exist as a target the legacy IncludePostgres/IncludeRedis
/// path made. That target is adopted rather than a second instance created beside it: two Postgres
/// instances for one app, with the app's settings pointing at whichever was wired last, is the failure
/// that guard exists for. Once linked, a Postgres or Redis is re-ensured here like every other engine:
/// the legacy path re-ensures only when the repository scan says the app needs the engine, which a
/// database the user added by hand need not satisfy.
/// Targets are never matched by engine alone otherwise — two MySQL datastores are two targets.
/// </para>
/// </remarks>
public sealed class DatastoreProvisioningService(
    DeployAIDbContext db,
    IProviderFactory providers,
    IProviderCredentialTokenService tokens,
    ILogger<DatastoreProvisioningService> logger) : IDatastoreProvisioningService
{
    /// <summary>The longest version the <c>datastores</c> table stores.</summary>
    private const int MaxVersionLength = 64;

    public async Task<Datastore> AddAsync(Project project, DatastoreEngine engine, string? version, string? name, CancellationToken ct)
    {
        var taken = await TakenNamesAsync(project.Id, ct);
        var engineValue = DatastoreEngineValues.ToValue(engine);
        var baseName = ServiceNaming.Slug(name) is { Length: > 0 } slug ? slug : engineValue;
        var now = DateTimeOffset.UtcNow;
        var row = new Datastore
        {
            Id = Guid.NewGuid(),
            ProjectId = project.Id,
            Name = ServiceNaming.Suggest(baseName, null, taken),
            Engine = engineValue,
            Version = Truncate(string.IsNullOrWhiteSpace(version) ? null : version.Trim(), MaxVersionLength),
            Origin = DatastoreOriginValues.User,
            RequestedAt = now,
            CreatedAt = now,
            UpdatedAt = now
        };
        db.Datastores.Add(row);
        await db.SaveChangesAsync(ct);
        return row;
    }

    public async Task RequestAsync(Project project, Guid datastoreId, CancellationToken ct)
    {
        var row = await db.Datastores.FirstOrDefaultAsync(d => d.Id == datastoreId && d.ProjectId == project.Id, ct)
            ?? throw new DeployAIException("not_found", "That database is not part of this project.");
        if (row.RequestedAt is not null)
            return;

        var now = DateTimeOffset.UtcNow;
        row.RequestedAt = now;
        row.UpdatedAt = now;
        await db.SaveChangesAsync(ct);
    }

    public async Task<IReadOnlyList<string>> EnsureRequestedAsync(Project project, CancellationToken ct)
    {
        // Ordered in memory: sqlite cannot order by DateTimeOffset, and the order is what makes the
        // lines and the adoption of a legacy target deterministic.
        var all = (await db.Datastores.Where(d => d.ProjectId == project.Id).ToListAsync(ct))
            .OrderBy(d => d.CreatedAt).ThenBy(d => d.Id).ToList();
        var requested = all.Where(d => d.RequestedAt is not null).ToList();
        if (requested.Count == 0)
            return [];

        var targets = (await db.DeployTargets
                .Include(t => t.Credential)
                .Where(t => t.ProjectId == project.Id)
                .ToListAsync(ct))
            .OrderBy(t => t.CreatedAt).ThenBy(t => t.Id).ToList();

        var lines = new List<string>();
        var server = HostServer(targets);
        if (server is null)
        {
            foreach (var row in requested)
                lines.Add($"The database '{row.Name}' ({row.Engine}) was not created: this app has no server on Coolify to place it beside.");
            return lines;
        }

        foreach (var row in requested)
        {
            try
            {
                if (await EnsureOneAsync(project, row, all, targets, server, ct) is { } line)
                    lines.Add(line);
            }
            // An HttpClient timeout is a TaskCanceledException too; only the deploy's own cancellation
            // stops the loop, a slow Coolify is one more could-not line.
            // Plan item 3.48: Coolify could not read where the server lives, so nothing was looked for,
            // let alone created. Not "creating failed" — the line says which absence it is.
            catch (DeployAIException ex) when (ex.ErrorCode == DatabaseProvisioningErrorCodes.PlacementUnreadable)
            {
                logger.LogWarning(ex, "Could not place datastore {DatastoreId} ({Engine}) of project {ProjectId}.", row.Id, row.Engine, project.Id);
                lines.Add($"Could not look for or create the {Display(row.Engine)} database '{row.Name}': {ex.Message} Nothing was created; the next deploy tries again.");
            }
            catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested))
            {
                logger.LogWarning(ex, "Could not ensure datastore {DatastoreId} ({Engine}) of project {ProjectId}.", row.Id, row.Engine, project.Id);
                var reason = ex is DeployAIException ? ex.Message.TrimEnd('.') : "something went wrong talking to Coolify";
                lines.Add($"Could not create the {Display(row.Engine)} database '{row.Name}' on Coolify: {reason}. DeployAt will try again on the next deploy.");
            }
        }

        return lines;
    }

    private async Task<string?> EnsureOneAsync(
        Project project,
        Datastore row,
        IReadOnlyList<Datastore> all,
        List<DeployTarget> targets,
        DeployTarget server,
        CancellationToken ct)
    {
        if (!DatastoreEngineValues.TryParse(row.Engine, out var engine))
            return $"The database '{row.Name}' ({row.Engine}) was not created: DeployAt does not know that engine.";

        var linked = row.DeployTargetId is { } linkedId ? targets.FirstOrDefault(t => t.Id == linkedId) : null;

        // A linked Postgres or Redis is ensured like every other engine, under the name Coolify reported
        // for it. It used to be left to the legacy IncludePostgres path, but that path re-ensures only
        // when the repository scan says the app needs the engine, so a database the user added was made
        // once and, deleted by hand in Coolify, never again (review of plan item 3.36).
        if (linked is null && engine is (DatastoreEngine.Postgres or DatastoreEngine.Redis))
        {
            // (c) The legacy IncludePostgres/IncludeRedis path may already have made this engine's database.
            var engineValue = DatastoreEngineValues.ToValue(engine);
            var legacy = targets.FirstOrDefault(t =>
                DeployTargetConfig.Parse(t.ConfigJson) is { IsDatabaseTarget: true } config &&
                string.Equals(config.DatabaseEngine, engineValue, StringComparison.OrdinalIgnoreCase) &&
                !all.Any(other => other.Id != row.Id && other.DeployTargetId == t.Id));
            if (legacy is not null)
            {
                row.DeployTargetId = legacy.Id;
                row.EnvironmentId ??= legacy.EnvironmentId;
                row.UpdatedAt = DateTimeOffset.UtcNow;
                await db.SaveChangesAsync(ct);
                return null;
            }
        }

        if (providers.GetProvider(ProviderNameValues.Coolify) is not IProviderDatastoreProvisioning provisioning)
            return $"The database '{row.Name}' ({row.Engine}) was not created: this Coolify connection cannot create databases.";

        var credential = server.Credential
            ?? await db.ProviderCredentials.FirstOrDefaultAsync(c => c.Id == server.CredentialId, ct)
            ?? throw new DeployAIException("credential_missing", "the server's Coolify connection is missing");
        var credentials = new ProviderCredentials(await tokens.GetTokenAsync(credential, ct));

        // A linked target's resource name is what the provider looks the datastore up by: asking under a
        // name that differs from the one Coolify reported (case, a later rename of the row) would create a
        // second instance beside the first.
        var linkedName = linked is null ? null : DeployTargetConfig.Parse(linked.ConfigJson).LinkedServiceName;
        var result = await provisioning.EnsureDatastoreAsync(
            credentials,
            server.ProviderProjectId,
            engine,
            string.IsNullOrWhiteSpace(linkedName) ? row.Name : linkedName,
            row.Version,
            ct);
        if (result is null)
            return $"Could not tell where the server lives on Coolify, so the database '{row.Name}' was not created; DeployAt will try again on the next deploy.";

        // (e) Matched by the row's own link, then by the resource it resolves to; never by engine alone.
        var providerProjectId = $"{result.ServiceId}|{result.EnvironmentId}";
        // On DeployAt's servers the database is this user's from here on (plan item 6.1), recorded as
        // the target binds it, so a later Settings save of the target passes the ownership check.
        await Platform.PlatformOwnership.RecordIfPlatformAsync(db, server.CredentialId, providerProjectId, ct);
        var configJson = DeployTargetConfig.FromDatabaseService(DatastoreEngineValues.ToValue(engine), result.ProjectId, result.ServiceName).ToJson();
        var target = linked ?? targets.FirstOrDefault(t =>
            string.Equals(t.ProviderProjectId, providerProjectId, StringComparison.Ordinal) &&
            DeployTargetConfig.Parse(t.ConfigJson).IsDatabaseTarget);
        var version = string.IsNullOrWhiteSpace(row.Version) ? string.Empty : $" (version {row.Version})";

        string? line = null;
        if (target is null)
        {
            target = new DeployTarget
            {
                Id = Guid.NewGuid(),
                ProjectId = project.Id,
                EnvironmentId = server.EnvironmentId,
                ProviderName = ProviderNameValues.Coolify,
                CredentialId = server.CredentialId,
                ProviderProjectId = providerProjectId,
                ConfigJson = configJson,
                CreatedAt = DateTimeOffset.UtcNow
            };
            db.DeployTargets.Add(target);
            targets.Add(target);
            if (!project.DeployTargets.Contains(target))
                project.DeployTargets.Add(target);
            line = $"Created the {Display(row.Engine)} database '{row.Name}'{version} on Coolify.";
        }
        else if (!string.Equals(target.ProviderProjectId, providerProjectId, StringComparison.Ordinal))
        {
            target.ProviderProjectId = providerProjectId;
            target.ConfigJson = configJson;
            line = $"Re-created the {Display(row.Engine)} database '{row.Name}'{version} on Coolify; the one DeployAt had recorded was no longer there.";
        }

        if (row.DeployTargetId != target.Id)
        {
            row.DeployTargetId = target.Id;
            row.UpdatedAt = DateTimeOffset.UtcNow;
        }

        row.EnvironmentId ??= target.EnvironmentId;
        if (db.ChangeTracker.HasChanges())
            await db.SaveChangesAsync(ct);

        // Plan item 6.3: on DeployAt's servers the provider created it under the shared limits. Said
        // with the create, not every deploy: a database that already existed has nothing new to report.
        if (line is not null && CoolifyCredentialStorage.PlatformLimitsOf(credentials.Token) is { } limits)
            line += $" On DeployAt's servers it may use at most {limits.Describe()}.";
        return line;
    }

    /// <summary>
    /// The server a datastore is placed beside: the first deployable Coolify server (or compose) target
    /// with an application id — <c>ProjectsController.ResolveDatabaseHostServerTarget</c>'s rule, on
    /// Coolify only, because only Coolify implements this ensure.
    /// </summary>
    internal static DeployTarget? HostServer(IEnumerable<DeployTarget> targets) =>
        targets.FirstOrDefault(t =>
        {
            if (!string.Equals(t.ProviderName, ProviderNameValues.Coolify, StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(t.ProviderProjectId))
                return false;
            var config = DeployTargetConfig.Parse(t.ConfigJson);
            return config.IsDeployableTarget &&
                   (DeploymentPartRoles.Is(config.Role, DeploymentPartRoles.Server) || config.IsComposeTarget);
        });

    private async Task<HashSet<string>> TakenNamesAsync(Guid projectId, CancellationToken ct)
    {
        // Services and datastores share one namespace: a reference names either (doc 14 §2.2).
        var services = await db.Services.Where(s => s.ProjectId == projectId).Select(s => s.Name).ToListAsync(ct);
        var datastores = await db.Datastores.Where(d => d.ProjectId == projectId).Select(d => d.Name).ToListAsync(ct);
        return new HashSet<string>(services.Concat(datastores), StringComparer.OrdinalIgnoreCase);
    }

    private static string Display(string engine) =>
        DatastoreEngineValues.TryParse(engine, out var parsed)
            ? parsed switch
            {
                DatastoreEngine.Postgres => "PostgreSQL",
                DatastoreEngine.Redis => "Redis",
                DatastoreEngine.MySql => "MySQL",
                DatastoreEngine.MariaDb => "MariaDB",
                DatastoreEngine.MongoDb => "MongoDB",
                _ => engine
            }
            : engine;

    private static string? Truncate(string? value, int maxLength) =>
        value is null || value.Length <= maxLength ? value : value[..maxLength];
}
