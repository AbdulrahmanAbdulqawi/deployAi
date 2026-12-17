using DeployAI.Api.Services.Detection;
using DeployAI.Core.Deployments;
using DeployAI.Core.Providers;
using DeployAI.Core.Security;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.GitHub;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace DeployAI.Api.Services;

/// <summary>
/// Database (Postgres/Redis) provisioning for a server deploy target - despite the "Railway" name,
/// this dispatches through <see cref="IProviderDatabaseProvisioningFactory"/> by the server target's
/// actual provider, so it works for Coolify server targets too, not just Railway.
/// </summary>
public interface IRailwayDatabaseProvisioningService
{
    /// <summary>Detects which databases a server's repo needs (from docker-compose/appsettings/Prisma).</summary>
    /// <remarks>
    /// A profile whose <see cref="DatabaseRequirementProfile.IsInconclusive"/> is set means the
    /// repository could not be read, not that the app needs nothing.
    /// </remarks>
    Task<DatabaseRequirementProfile> DetectRequirementsAsync(
        Project project,
        DeployTarget serverTarget,
        string gitRef,
        CancellationToken cancellationToken);

    /// <summary>Provisions exactly the requested database engines and links their connection strings to the server target.</summary>
    /// <param name="linkVariables">
    /// False when the server's connection settings are written from references instead (plan item 3.9):
    /// the databases are still ensured and recorded, but the fixed list of connection keys is not written.
    /// </param>
    Task ProvisionAsync(
        Project project,
        DeployTarget serverTarget,
        DatabaseProvisioningRequest request,
        CancellationToken cancellationToken,
        bool linkVariables = true);

    /// <summary>Detects requirements from the repo and provisions exactly those databases automatically.</summary>
    /// <returns>What the deploy log should say, or null when there is nothing worth saying.</returns>
    /// <param name="linkVariables">Passed to <see cref="ProvisionAsync"/>.</param>
    Task<string?> EnsureFromRepoAsync(
        Project project,
        DeployTarget serverTarget,
        string gitRef,
        CancellationToken cancellationToken,
        bool linkVariables = true);

    /// <summary>Tears down a database on its provider and removes its DeployAI record.</summary>
    Task RemoveDatabaseServiceAsync(
        Project project,
        DeployTarget databaseTarget,
        CancellationToken cancellationToken);

    /// <summary>Tears down a database on its provider only, without touching the DeployAI record (used mid-project-teardown, where the record is removed separately).</summary>
    Task TeardownDatabaseServiceOnProviderAsync(
        Project project,
        DeployTarget databaseTarget,
        CancellationToken cancellationToken);
}

public sealed class RailwayDatabaseProvisioningService : IRailwayDatabaseProvisioningService
{
    private readonly DeployAIDbContext _db;
    private readonly IProviderDatabaseProvisioningFactory _provisioningFactory;
    private readonly IProviderManagementFactory _managementFactory;
    private readonly IProviderServiceOperationsFactory _serviceOperationsFactory;
    private readonly IProviderCredentialTokenService _tokens;
    private readonly IBoundUnitLayoutSource _boundLayout;
    private readonly IRepositoryReader _reader;
    private readonly IEncryptionService _encryption;
    private readonly IDatabaseRequirementDetector _databaseRequirementDetector;
    private readonly ILogger<RailwayDatabaseProvisioningService> _logger;

    public RailwayDatabaseProvisioningService(
        DeployAIDbContext db,
        IProviderDatabaseProvisioningFactory provisioningFactory,
        IProviderManagementFactory managementFactory,
        IProviderServiceOperationsFactory serviceOperationsFactory,
        IProviderCredentialTokenService tokens,
        IBoundUnitLayoutSource boundLayout,
        IRepositoryReader reader,
        IEncryptionService encryption,
        IDatabaseRequirementDetector databaseRequirementDetector,
        ILogger<RailwayDatabaseProvisioningService> logger)
    {
        _db = db;
        _provisioningFactory = provisioningFactory;
        _managementFactory = managementFactory;
        _serviceOperationsFactory = serviceOperationsFactory;
        _tokens = tokens;
        _boundLayout = boundLayout;
        _reader = reader;
        _encryption = encryption;
        _databaseRequirementDetector = databaseRequirementDetector;
        _logger = logger;
    }

    public Task<DatabaseRequirementProfile> DetectRequirementsAsync(
        Project project,
        DeployTarget serverTarget,
        string gitRef,
        CancellationToken cancellationToken) =>
        DetectRequirementsInternalAsync(project, serverTarget, gitRef, cancellationToken);

    public async Task<string?> EnsureFromRepoAsync(
        Project project,
        DeployTarget serverTarget,
        string gitRef,
        CancellationToken cancellationToken,
        bool linkVariables = true)
    {
        if (_provisioningFactory.GetProvisioning(serverTarget.ProviderName) is null)
        {
            _logger.LogWarning("DB-PROVISION: no provisioning registered for provider {Provider}; skipping.", serverTarget.ProviderName);
            return null;
        }

        var profile = await DetectRequirementsInternalAsync(project, serverTarget, gitRef, cancellationToken);
        _logger.LogInformation(
            "DB-PROVISION: detection for target {TargetId} at {Ref}: postgres={Pg} redis={Redis} keys=[{Keys}] pgName={PgName} inconclusive={Inconclusive}",
            serverTarget.Id, gitRef, profile.RequiresPostgres, profile.RequiresRedis,
            string.Join(",", profile.ConnectionStringKeys ?? []), profile.PostgresDatabaseName,
            profile.IsInconclusive);

        // A scan that could not read the repository is not a scan that found no database. Deploying
        // on the first is fine; deploying silently on the second hands the app an empty connection
        // string, and the symptom arrives later as a 500 from a route nobody connected to this.
        if (profile.IsInconclusive)
        {
            var what = profile.InconclusiveReason is { } why
                ? $"DeployAt could not tell which app this target is ({why}), so it cannot tell whether it needs a database."
                : "Could not read this app's files, so whether it needs a database is unknown.";
            return what + " If it does, no database was provisioned and it will fail at its first query.";
        }

        if (!profile.RequiresPostgres && !profile.RequiresRedis)
        {
            return null;
        }

        try
        {
            await ProvisionAsync(
                project,
                serverTarget,
                new DatabaseProvisioningRequest(
                    profile.RequiresPostgres,
                    profile.RequiresRedis,
                    profile.PostgresDatabaseName,
                    profile.ConnectionStringKeys),
                cancellationToken,
                linkVariables);
        }
        catch (DeployAI.Core.Exceptions.DeployAIException ex) when (ex.ErrorCode == DatabaseProvisioningErrorCodes.PlacementUnreadable)
        {
            // Plan item 3.48: the provider could not read where the app lives, so it could not
            // look for an existing database or create one. This used to come back as null and was
            // read as "nothing provisioned": the deploy said nothing while the database was never
            // created. Only this answer becomes a note; any other failure stays an error.
            _logger.LogWarning(ex, "DB-PROVISION: could not place a database beside target {TargetId}.", serverTarget.Id);
            return $"Could not look for or create the database: {ex.Message} Nothing was created; the next deploy tries again.";
        }

        return null;
    }

    private async Task<DatabaseRequirementProfile> DetectRequirementsInternalAsync(
        Project project,
        DeployTarget serverTarget,
        string gitRef,
        CancellationToken cancellationToken)
    {
        var parts = project.GitHubRepoFullName.Split('/', 2, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2)
        {
            return new DatabaseRequirementProfile(false, false, []);
        }

        var user = await _db.Users.FirstAsync(u => u.Id == project.UserId, cancellationToken);
        var gitHubToken = _encryption.Decrypt(user.GitHubTokenEncrypted);

        // The unit detection bound this target to, at the pinned ref (plan item 1.25). Which half of
        // a compose target holds the server code -- the incident where this scan read the website's
        // client/ folder and reported no database for an app that needed one -- is decided there, in
        // BoundUnitLayoutSource, not re-derived here.
        var bound = await _boundLayout.ResolveAsync(project, serverTarget, gitRef, gitHubToken, cancellationToken);
        var layout = bound.Layout;

        if (layout.IsInconclusive)
        {
            _logger.LogWarning(
                "DB-PROVISION: could not read {Repo}@{Ref} under '{Path}' ({Source}: {Reason}); database requirements are unknown.",
                project.GitHubRepoFullName, gitRef, layout.ProjectDirectory, bound.Source, bound.FallbackReason);

            // No unit (plan item 1.41): the reason goes to the deploy log, not a guess at where the app is.
            return new DatabaseRequirementProfile(
                false, false, [], IsInconclusive: true,
                InconclusiveReason: bound.Source == BoundLayoutSource.Unbound
                    ? bound.FallbackReason ?? "detection bound no app to this target"
                    : null);
        }

        var dockerCompose =
            await _reader.FindAsync(gitHubToken, parts[0], parts[1], gitRef, layout, "docker-compose.yml", cancellationToken)
            ?? await _reader.FindAsync(gitHubToken, parts[0], parts[1], gitRef, layout, "docker-compose.yaml", cancellationToken);
        var appsettings = await _reader.FindAsync(
            gitHubToken, parts[0], parts[1], gitRef, layout, "appsettings.json", cancellationToken);

        // Read here for the first time: classification already looked at a Prisma schema, but the
        // deploy path did not, so a Node app whose only evidence is prisma/schema.prisma was told at
        // the wizard that it needs Postgres and then deployed without one.
        var prismaSchema = await _reader.FindAsync(
            gitHubToken, parts[0], parts[1], gitRef, layout, "prisma/schema.prisma", cancellationToken);

        // D16: the driver package, which is where a .NET app names its database when the connection
        // string it commits is empty -- the only kind worth committing. TicketHub ships
        // "DefaultConnection": "" and runs migrations at startup; the wizard's classifier read its
        // csproj and offered Postgres, this scan did not, and the deploy provisioned nothing.
        // Internhub (2026-12-11) went one further: the driver sat in a project the API references and
        // the connection-string name only in Program.cs, so the plan and this scan now read both.
        var (projectFiles, sourceFiles) = await ReadDotnetEvidenceAsync(gitHubToken, parts[0], parts[1], gitRef, bound, cancellationToken);
        var manifests = await DependencyManifestEvidence.ReadAsync(async name =>
            (await _reader.FindAsync(gitHubToken, parts[0], parts[1], gitRef, layout, name, cancellationToken))?.Content);
        var driverEvidence = projectFiles.Concat(manifests).ToList();

        return _databaseRequirementDetector.Detect(
            dockerCompose?.Content,
            appsettings?.Content,
            prismaSchema?.Content,
            driverEvidence.Count == 0 ? null : driverEvidence,
            sourceFiles.Count == 0 ? null : sourceFiles);
    }

    /// <summary>
    /// The bound unit's own .csproj, read at the exact path detection named (the resolver's entry
    /// project when there is no unit), with the projects it references and its entry source files.
    /// Empty for a unit whose manifest is not a .csproj.
    /// </summary>
    private async Task<(IReadOnlyList<string> ProjectFiles, IReadOnlyList<string> SourceFiles)> ReadDotnetEvidenceAsync(
        string token, string owner, string repo, string gitRef, BoundUnitLayout bound, CancellationToken cancellationToken)
    {
        // The layout's entry project is the unit's manifest, normalised, when a unit is bound, and the
        // resolver's own answer when not -- one path for both sources, shared with the storage scan.
        if (bound.Layout.EntryProjectPath is not { } manifest)
        {
            return ([], []);
        }

        // A root-only search path makes the reader fetch exactly this file, not the nearest file of
        // that name along the unit's directories.
        var exact = bound.Layout with { SearchPath = [string.Empty] };
        return await DotnetDatabaseEvidence.ReadAsync(manifest, async path =>
            (await _reader.FindAsync(token, owner, repo, gitRef, exact, path, cancellationToken))?.Content);
    }

    public async Task ProvisionAsync(
        Project project,
        DeployTarget serverTarget,
        DatabaseProvisioningRequest request,
        CancellationToken cancellationToken,
        bool linkVariables = true)
    {
        if (!request.IncludePostgres && !request.IncludeRedis)
        {
            return;
        }

        var provisioning = _provisioningFactory.GetProvisioning(serverTarget.ProviderName);
        if (provisioning is null)
        {
            return;
        }

        var serverConfig = DeployTargetConfig.Parse(serverTarget.ConfigJson);
        if (serverConfig.IsDatabaseTarget)
        {
            return;
        }

        var token = await _tokens.GetTokenAsync(serverTarget.Credential, cancellationToken);
        var credentials = new ProviderCredentials(token);

        ProvisionedDatabaseService? postgres = null;
        ProvisionedDatabaseService? redis = null;

        if (request.IncludePostgres)
        {
            postgres = await provisioning.EnsurePostgresAsync(
                credentials,
                serverTarget.ProviderProjectId,
                request.PostgresDatabaseName,
                cancellationToken);
        }

        if (request.IncludeRedis)
        {
            redis = await provisioning.EnsureRedisAsync(
                credentials,
                serverTarget.ProviderProjectId,
                cancellationToken);
        }

        _logger.LogInformation(
            "DB-PROVISION: provider {Provider} project {ProjectId} ensured postgres={Pg} redis={Redis}",
            serverTarget.ProviderName, serverTarget.ProviderProjectId,
            postgres is null ? "<null>" : postgres.ServiceId, redis is null ? "<null>" : redis.ServiceId);

        // A server whose settings are written from references (plan item 3.9) is not also handed the fixed
        // list: six keys in URL form whatever the app reads, including ConnectionStrings__*, which Npgsql
        // refuses in URL form. The databases above are still ensured, and recorded below.
        IReadOnlyList<DatabaseVariableLink> links = !linkVariables ? []
            : string.Equals(serverTarget.ProviderName, ProviderNameValues.Coolify, StringComparison.OrdinalIgnoreCase)
                ? BuildCoolifyVariableLinks(postgres, redis, request.ConnectionStringKeys)
                : BuildVariableLinks(postgres?.ServiceName, redis?.ServiceName);
        _logger.LogInformation("DB-PROVISION: built {Count} variable links: [{Keys}] (linkVariables={Link})",
            links.Count, string.Join(",", links.Select(l => l.Key)), linkVariables);
        if (links.Count > 0)
        {
            await provisioning.LinkDatabaseVariablesAsync(
                credentials,
                serverTarget.ProviderProjectId,
                links,
                cancellationToken);
        }

        var railwayProjectId = postgres?.ProjectId ?? redis?.ProjectId;
        if (!string.IsNullOrWhiteSpace(railwayProjectId))
        {
            serverConfig.RailwayProjectId = railwayProjectId;
        }

        serverConfig.IncludePostgres = request.IncludePostgres || serverConfig.IncludePostgres;
        serverConfig.IncludeRedis = request.IncludeRedis || serverConfig.IncludeRedis;
        var serverConfigJson = serverConfig.ToJson();
        var trackedServerTarget = project.DeployTargets.FirstOrDefault(t => t.Id == serverTarget.Id);
        if (trackedServerTarget is not null)
        {
            trackedServerTarget.ConfigJson = serverConfigJson;
        }
        else
        {
            serverTarget.ConfigJson = serverConfigJson;
        }

        await _db.Database.ExecuteSqlInterpolatedAsync(
            $"""UPDATE deploy_targets SET "ConfigJson" = {serverConfigJson} WHERE "Id" = {serverTarget.Id}""",
            cancellationToken);

        await UpsertDatabaseDeployTargetAsync(project, serverTarget, postgres, "postgres", cancellationToken);
        await UpsertDatabaseDeployTargetAsync(project, serverTarget, redis, "redis", cancellationToken);

        DetachAllDeployTargetChanges();
    }

    internal static IReadOnlyList<DatabaseVariableLink> BuildCoolifyVariableLinks(
        ProvisionedDatabaseService? postgres,
        ProvisionedDatabaseService? redis,
        IReadOnlyList<string>? detectedConnectionStringKeys = null)
    {
        var links = new List<DatabaseVariableLink>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string key, string value)
        {
            if (seen.Add(key))
            {
                links.Add(new DatabaseVariableLink(key, value));
            }
        }

        if (postgres is not null && !string.IsNullOrWhiteSpace(postgres.ServiceId))
        {
            Add("DATABASE_URL", postgres.ServiceId);
            Add("ConnectionStrings__Default", postgres.ServiceId);
            Add("ConnectionStrings__DefaultConnection", postgres.ServiceId);
        }

        if (redis is not null && !string.IsNullOrWhiteSpace(redis.ServiceId))
        {
            Add("ConnectionStrings__Redis", redis.ServiceId);
            Add("REDIS_URL", redis.ServiceId);
        }

        // Also set the ConnectionStrings key the app actually reads (from appsettings). Without
        // this, an app that names its connection "Postgres" — not "Default" — never sees the
        // provisioned database. Redis-named keys point at Redis; everything else at Postgres.
        foreach (var key in detectedConnectionStringKeys ?? [])
        {
            if (string.IsNullOrWhiteSpace(key))
            {
                continue;
            }

            var isRedisKey = key.Contains("redis", StringComparison.OrdinalIgnoreCase);
            var service = isRedisKey ? redis : postgres;
            if (service is not null && !string.IsNullOrWhiteSpace(service.ServiceId))
            {
                Add($"ConnectionStrings__{key.Trim()}", service.ServiceId);
            }
        }

        return links;
    }

    internal static IReadOnlyList<DatabaseVariableLink> BuildVariableLinks(
        string? postgresServiceName,
        string? redisServiceName)
    {
        var links = new List<DatabaseVariableLink>();
        if (!string.IsNullOrWhiteSpace(postgresServiceName))
        {
            var postgresHostReference =
                $"Host=${{{{{postgresServiceName}.RAILWAY_PRIVATE_DOMAIN}}}};Port=5432;Username=${{{{{postgresServiceName}.POSTGRES_USER}}}};Password=${{{{{postgresServiceName}.POSTGRES_PASSWORD}}}}";
            var defaultDatabaseReference =
                $"{postgresHostReference};Database=${{{{{postgresServiceName}.POSTGRES_DB}}}}";
            links.Add(new DatabaseVariableLink(
                "ConnectionStrings__Default",
                defaultDatabaseReference));
            links.Add(new DatabaseVariableLink(
                "ConnectionStrings__DefaultConnection",
                defaultDatabaseReference));
            // AdminConnection / TenantTemplate / TestConnection (the last hardcoded to
            // Database=idaara_test) were app-specific to a multi-tenant project and were being
            // written into every deployment. A generic app gets only the default connection.
        }

        if (!string.IsNullOrWhiteSpace(redisServiceName))
        {
            links.Add(new DatabaseVariableLink(
                "ConnectionStrings__Redis",
                $"${{{{{redisServiceName}.REDIS_URL}}}}"));
        }

        return links;
    }

    private async Task UpsertDatabaseDeployTargetAsync(
        Project project,
        DeployTarget serverTarget,
        ProvisionedDatabaseService? database,
        string engine,
        CancellationToken cancellationToken)
    {
        if (database is null)
        {
            return;
        }

        var configJson = DeployTargetConfig.FromDatabaseService(
            engine,
            database.ProjectId,
            database.ServiceName).ToJson();
        var providerProjectId = $"{database.ServiceId}|{database.EnvironmentId}";
        // On DeployAt's servers the database is this user's from here on (plan item 6.1); written with the
        // caller's next save, as the rest of this job's changes are.
        await Platform.PlatformOwnership.RecordIfPlatformAsync(_db, serverTarget.CredentialId, providerProjectId, cancellationToken);

        var existingId = await FindDatabaseDeployTargetIdAsync(project.Id, engine, cancellationToken);
        if (existingId is not null)
        {
            await _db.Database.ExecuteSqlInterpolatedAsync(
                $"""
                UPDATE deploy_targets
                SET "ConfigJson" = {configJson}, "ProviderProjectId" = {providerProjectId}
                WHERE "Id" = {existingId}
                """,
                cancellationToken);

            UpdateInMemoryDatabaseTarget(project, existingId.Value, providerProjectId, configJson);
            return;
        }

        var newId = Guid.NewGuid();
        var createdAt = DateTimeOffset.UtcNow;
        await _db.Database.ExecuteSqlInterpolatedAsync(
            $"""
            INSERT INTO deploy_targets ("Id", "ProjectId", "ProviderName", "CredentialId", "ProviderProjectId", "ConfigJson", "CreatedAt")
            VALUES ({newId}, {project.Id}, {serverTarget.ProviderName}, {serverTarget.CredentialId}, {providerProjectId}, {configJson}, {createdAt})
            """,
            cancellationToken);

        project.DeployTargets.Add(new DeployTarget
        {
            Id = newId,
            ProjectId = project.Id,
            ProviderName = serverTarget.ProviderName,
            CredentialId = serverTarget.CredentialId,
            ProviderProjectId = providerProjectId,
            ConfigJson = configJson,
            CreatedAt = createdAt
        });
    }

    private static void UpdateInMemoryDatabaseTarget(
        Project project,
        Guid deployTargetId,
        string providerProjectId,
        string configJson)
    {
        var existing = project.DeployTargets.FirstOrDefault(t => t.Id == deployTargetId);
        if (existing is null)
        {
            return;
        }

        existing.ProviderProjectId = providerProjectId;
        existing.ConfigJson = configJson;
    }

    /// <summary>
    /// Stops the caller's own saves from writing deploy targets this service already wrote through
    /// raw SQL, while keeping what it wrote on the instances the rest of the job reads.
    /// </summary>
    /// <remarks>
    /// Setting a modified entry to Unchanged on its own also puts EF's original values back, so the
    /// server target this service had just set to the linked config went back to the config loaded
    /// at the start of the job: the row said the database was linked and everything after this call
    /// in the same deploy read that it was not. The orchestrator's DetachDeployTargetChanges hit the
    /// same thing with the SSR provisioner's Dockerfile switch and was fixed first; this copy was
    /// left behind. Accepting the current values as the originals keeps them and still leaves nothing
    /// for SaveChanges to write.
    /// </remarks>
    private void DetachAllDeployTargetChanges()
    {
        foreach (var entry in _db.ChangeTracker.Entries<DeployTarget>().ToList())
        {
            if (entry.State == EntityState.Modified)
            {
                entry.OriginalValues.SetValues(entry.CurrentValues);
            }

            entry.State = EntityState.Unchanged;
        }
    }

    private async Task<Guid?> FindDatabaseDeployTargetIdAsync(
        Guid projectId,
        string engine,
        CancellationToken cancellationToken)
    {
        var deployTargets = await _db.DeployTargets
            .AsNoTracking()
            .Where(t => t.ProjectId == projectId)
            .ToListAsync(cancellationToken);

        foreach (var deployTarget in deployTargets)
        {
            var config = DeployTargetConfig.Parse(deployTarget.ConfigJson);
            if (config.IsDatabaseTarget &&
                string.Equals(config.DatabaseEngine, engine, StringComparison.OrdinalIgnoreCase))
            {
                return deployTarget.Id;
            }
        }

        return null;
    }

    public async Task RemoveDatabaseServiceAsync(
        Project project,
        DeployTarget databaseTarget,
        CancellationToken cancellationToken)
    {
        var config = DeployTargetConfig.Parse(databaseTarget.ConfigJson);
        if (!config.IsDatabaseTarget)
        {
            throw new InvalidOperationException("Only database services can be removed through this method.");
        }

        await TeardownDatabaseServiceOnProviderAsync(project, databaseTarget, cancellationToken);

        await _db.Database.ExecuteSqlInterpolatedAsync(
            $"""DELETE FROM deploy_targets WHERE "Id" = {databaseTarget.Id}""",
            cancellationToken);

        project.DeployTargets.Remove(databaseTarget);
        DetachAllDeployTargetChanges();
    }

    public async Task TeardownDatabaseServiceOnProviderAsync(
        Project project,
        DeployTarget databaseTarget,
        CancellationToken cancellationToken)
    {
        var config = DeployTargetConfig.Parse(databaseTarget.ConfigJson);
        if (!config.IsDatabaseTarget)
        {
            throw new InvalidOperationException("Only database services can be removed through this method.");
        }

        var serverTarget = project.DeployTargets.FirstOrDefault(t =>
            !DeployTargetConfig.Parse(t.ConfigJson).IsDatabaseTarget &&
            (string.Equals(t.ProviderName, ProviderNameValues.Railway, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(t.ProviderName, ProviderNameValues.Coolify, StringComparison.OrdinalIgnoreCase)));

        var provisioning = _provisioningFactory.GetProvisioning(databaseTarget.ProviderName);
        var token = await _tokens.GetTokenAsync(databaseTarget.Credential, cancellationToken);
        var credentials = new ProviderCredentials(token);

        if (provisioning is not null &&
            !string.IsNullOrWhiteSpace(databaseTarget.ProviderProjectId))
        {
            await provisioning.DeleteDatabaseAsync(
                credentials,
                databaseTarget.ProviderProjectId,
                cancellationToken);
        }
        else
        {
            var serviceOperations = _serviceOperationsFactory.GetServiceOperations(databaseTarget.ProviderName);
            if (serviceOperations is not null &&
                !string.IsNullOrWhiteSpace(databaseTarget.ProviderProjectId))
            {
                await serviceOperations.DeleteServiceAsync(
                    credentials,
                    databaseTarget.ProviderProjectId,
                    cancellationToken);
            }
        }

        if (serverTarget is not null)
        {
            var management = _managementFactory.GetManagement(serverTarget.ProviderName);
            var linkKey = config.DatabaseEngine switch
            {
                "postgres" => "ConnectionStrings__Default",
                "redis" => "ConnectionStrings__Redis",
                _ => null
            };

            if (!string.IsNullOrWhiteSpace(linkKey) &&
                !string.IsNullOrWhiteSpace(serverTarget.ProviderProjectId))
            {
                try
                {
                    await management.DeleteEnvVarAsync(
                        credentials,
                        serverTarget.ProviderProjectId,
                        linkKey,
                        cancellationToken);
                }
                catch (DeployAI.Core.Exceptions.DeployAIException)
                {
                    // Variable may already be gone.
                }

                if (string.Equals(config.DatabaseEngine, "redis", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        await management.DeleteEnvVarAsync(
                            credentials,
                            serverTarget.ProviderProjectId,
                            "REDIS_URL",
                            cancellationToken);
                    }
                    catch (DeployAI.Core.Exceptions.DeployAIException)
                    {
                        // Variable may already be gone.
                    }
                }
            }

            var serverConfig = DeployTargetConfig.Parse(serverTarget.ConfigJson);
            if (string.Equals(config.DatabaseEngine, "postgres", StringComparison.OrdinalIgnoreCase))
            {
                serverConfig.IncludePostgres = false;
            }

            if (string.Equals(config.DatabaseEngine, "redis", StringComparison.OrdinalIgnoreCase))
            {
                serverConfig.IncludeRedis = false;
            }

            var serverConfigJson = serverConfig.ToJson();
            await _db.Database.ExecuteSqlInterpolatedAsync(
                $"""UPDATE deploy_targets SET "ConfigJson" = {serverConfigJson} WHERE "Id" = {serverTarget.Id}""",
                cancellationToken);

            var trackedServer = project.DeployTargets.FirstOrDefault(t => t.Id == serverTarget.Id);
            if (trackedServer is not null)
            {
                trackedServer.ConfigJson = serverConfigJson;
            }
        }
    }
}
