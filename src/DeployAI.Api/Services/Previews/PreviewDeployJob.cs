using DeployAI.Api.Services.AppModel;
using DeployAI.Api.Services.Releases;
using DeployAI.Core.AppSpec;
using DeployAI.Core.Deployments;
using DeployAI.Core.Deployments.Generation;
using DeployAI.Core.Providers;
using DeployAI.Core.Security;
using DeployAI.Data;
using DeployAI.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace DeployAI.Api.Services.Previews;

/// <summary>
/// Builds and deploys one pull request's preview on Coolify (plan items 5.4, 5.6, 5.8).
/// </summary>
/// <remarks>
/// Not the orchestrator: a production deploy regenerates and commits deployment files, wires domains and
/// CORS, records releases and moves the live pointer, and every one of those would act on the user's real app.
/// A preview is a copy of each production application in the pull request's own Coolify environment, given
/// its own <c>pr-&lt;n&gt;-&lt;app&gt;</c> address, its own empty datastores (plan item 5.5) and production's ordinary
/// settings, deployed at the head commit
/// and recorded as a deployment of the preview environment -- which the query filters keep out of every
/// production read.
/// </remarks>
public sealed class PreviewDeployJob(
    DeployAIDbContext db,
    IProviderFactory providers,
    IProviderManagementFactory managementFactory,
    IProviderCredentialTokenService tokens,
    IGitHubReleaseStatusReporter reporter,
    IEncryptionService encryption,
    TimeProvider time,
    ILogger<PreviewDeployJob> logger)
{
    /// <summary>The deploy-log line of a preview whose project uses object storage.</summary>
    public const string NoStorageLine =
        "Object storage is not created for previews: this preview runs without a bucket, and DeployAt did not point it at production's.";

    /// <summary>The deploy-log line of a preview whose start command carries no migration step DeployAt added.</summary>
    public const string NoMigrationStepLine =
        "DeployAt added no migration step to this app's start command. A Dockerfile that migrates as it starts "
        + "(DeployAt's generated .NET Dockerfile does) still runs its migrations here; an app that migrates some "
        + "other way starts against an empty database.";

    /// <summary>
    /// One datastore production has, and what the preview got in its place (plan item 5.5): its own copy of the
    /// engine, or the reason it has none. <see cref="InternalUrl"/> holds the preview database's password.
    /// </summary>
    private sealed record PreviewDatastore(
        string SpecName,
        string EngineName,
        string? Resource,
        bool Created,
        string? InternalUrl,
        string? Absence,
        DatastoreEngine? Engine)
    {
        public override string ToString() =>
            $"PreviewDatastore {{ {SpecName}, {EngineName}, {Resource}, Created = {Created}, InternalUrl = {(InternalUrl is null ? "null" : "***")}, Absence = {Absence} }}";
    }

    private sealed class PreviewService
    {
        public required DeployTarget Production { get; init; }
        public required DeployTargetConfig Config { get; init; }
        public required Service? Service { get; init; }
        public required string Name { get; init; }
        public required IDeploymentProvider Provider { get; init; }
        public required ProviderCredentials Credentials { get; init; }
        public required EnvironmentApplicationCopy Copy { get; init; }
        public required DeployTarget Target { get; init; }
        public required string? Address { get; init; }
        public string? ProductionUrl { get; init; }
        public DeploymentTarget Run { get; set; } = null!;
        public int Sequence { get; set; }
    }

    public async Task RunAsync(Guid environmentId, string headSha, CancellationToken cancellationToken)
    {
        var environment = await db.Environments
            .Include(e => e.Project)
            .FirstOrDefaultAsync(e => e.Id == environmentId, cancellationToken);
        var now = time.GetUtcNow();

        // Pushes arrive faster than builds finish: a job for an older head, a closed pull request or a
        // removed preview has been overtaken, and building it would put stale code at the preview's address.
        if (environment is not { Kind: DeployEnvironment.PreviewKind, State: DeployEnvironment.ActiveState, RemovedAt: null } ||
            !string.Equals(environment.HeadSha, headSha, StringComparison.Ordinal) ||
            environment.ExpiresAt is { } expires && expires <= now ||
            environment.PullRequestNumber is not int number ||
            string.IsNullOrWhiteSpace(environment.HeadBranch))
        {
            logger.LogInformation("Preview {EnvironmentId} at {Sha} is no longer current; nothing deployed.", environmentId, headSha);
            return;
        }

        var project = environment.Project;
        var productionTargets = await db.DeployTargets
            .Include(t => t.Credential)
            .Include(t => t.Service)
            .Where(t => t.ProjectId == project.Id)
            .ToListAsync(cancellationToken);
        productionTargets = productionTargets.OrderBy(t => t.CreatedAt).ThenBy(t => t.Id).ToList();
        var deployable = productionTargets
            .Where(t => t.ProviderName == ProviderNameValues.Coolify && DeployTargetConfig.Parse(t.ConfigJson).IsDeployableTarget)
            .ToList();
        if (deployable.Count == 0)
        {
            environment.StateReason = "Nothing to preview: this app has no service on Coolify yet.";
            environment.UpdatedAt = now;
            await db.SaveChangesAsync(cancellationToken);
            return;
        }

        var previewTargets = await db.DeployTargets
            .IgnoreQueryFilters()
            .Where(t => t.EnvironmentId == environment.Id && t.RemovedAt == null)
            .ToListAsync(cancellationToken);
        var productionUrls = await LatestUrlsAsync(deployable.Select(t => t.Id).ToList(), cancellationToken);

        var prepared = new List<PreviewService>();
        var problems = new List<string>();
        foreach (var target in deployable)
        {
            var config = DeployTargetConfig.Parse(target.ConfigJson);
            var name = target.Service?.Name ?? config.Role ?? "app";
            try
            {
                prepared.Add(await PrepareAsync(environment, number, target, config, name, previewTargets, productionUrls, now, cancellationToken));
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Preview {EnvironmentId}: could not prepare {Service}.", environment.Id, name);
                problems.Add($"{name}: {ex.Message}");
            }
        }

        if (prepared.Count == 0)
        {
            environment.StateReason = "DeployAt could not create this preview on Coolify: " + string.Join("; ", problems);
            environment.UpdatedAt = now;
            await db.SaveChangesAsync(cancellationToken);
            return;
        }

        var deployment = new Deployment
        {
            Id = Guid.NewGuid(),
            ProjectId = project.Id,
            Branch = environment.HeadBranch!,
            TriggeredBy = DeploymentTriggeredByValues.Webhook,
            Status = DeploymentStatuses.InProgress,
            GitCommitSha = headSha,
            EnvironmentId = environment.Id,
            CreatedAt = now,
            StartedAt = now
        };
        foreach (var service in prepared)
        {
            service.Run = new DeploymentTarget
            {
                Id = Guid.NewGuid(),
                DeployTargetId = service.Target.Id,
                ProviderName = service.Target.ProviderName,
                Status = DeploymentStatuses.InProgress,
                StartedAt = now
            };
            deployment.Targets.Add(service.Run);
        }

        db.Deployments.Add(deployment);
        environment.StateReason = problems.Count == 0 ? null : "Some services are not in this preview: " + string.Join("; ", problems);
        environment.UpdatedAt = now;
        await db.SaveChangesAsync(cancellationToken);

        var gitHubDeploymentId = await reporter.ReportStartedAsync(deployment.Id, cancellationToken);

        // Production's rows only: the query filter keeps the preview's own datastore rows out.
        var rows = await db.Datastores.Where(d => d.ProjectId == project.Id).ToListAsync(cancellationToken);
        var datastores = await EnsureDatastoresAsync(environment, number, prepared, productionTargets, rows, previewTargets, now, cancellationToken);
        var resolved = Resolve(environment, headSha, prepared, productionTargets, await db.Services.Where(s => s.ProjectId == project.Id).ToListAsync(cancellationToken),
            rows, datastores);
        var moves = prepared
            .Where(s => !string.IsNullOrWhiteSpace(s.ProductionUrl) && !string.IsNullOrWhiteSpace(s.Address))
            .GroupBy(s => s.ProductionUrl!.TrimEnd('/'), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Address!, StringComparer.OrdinalIgnoreCase);
        var userSecrets = UserSecretKeys(project);
        var notices = new PreviewNotices(
            productionTargets.Any(t => DeployTargetConfig.Parse(t.ConfigJson).IsDatabaseTarget),
            productionTargets.Any(t => DeployTargetConfig.Parse(t.ConfigJson).IsStorageTarget),
            datastores);

        foreach (var service in prepared)
        {
            await DeployAsync(environment, number, headSha, service, resolved, moves, userSecrets, notices, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
        }

        var succeeded = prepared.Count(s => s.Run.Status == DeploymentStatuses.Success);
        deployment.Status = succeeded == prepared.Count ? DeploymentStatuses.Success
            : succeeded == 0 ? DeploymentStatuses.Failed
            : DeploymentStatuses.Partial;
        deployment.CompletedAt = time.GetUtcNow();

        // The address a reviewer opens: the website's, else the first service that went live.
        var live = prepared.Where(s => s.Run.Status == DeploymentStatuses.Success && s.Address is not null).ToList();
        environment.PreviewUrl =
            live.FirstOrDefault(s => DeploymentPartRoles.Is(s.Config.Role, DeploymentPartRoles.Website))?.Address
            ?? live.FirstOrDefault()?.Address
            ?? environment.PreviewUrl;
        environment.UpdatedAt = deployment.CompletedAt.Value;
        await db.SaveChangesAsync(cancellationToken);

        await reporter.ReportFinishedAsync(deployment.Id, gitHubDeploymentId, cancellationToken);
    }

    private async Task<PreviewService> PrepareAsync(
        DeployEnvironment environment,
        int number,
        DeployTarget production,
        DeployTargetConfig config,
        string name,
        List<DeployTarget> previewTargets,
        IReadOnlyDictionary<Guid, string> productionUrls,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var provider = providers.GetProvider(production.ProviderName);
        if (provider is not IProviderEnvironments environments)
        {
            throw new InvalidOperationException("this provider cannot hold a preview environment");
        }

        var credentials = new ProviderCredentials(await tokens.GetTokenAsync(production.Credential, cancellationToken));
        var copy = await environments.EnsureApplicationCopyAsync(
            credentials,
            production.ProviderProjectId,
            new EnvironmentApplicationCopyRequest(
                environment.CoolifyEnvironmentName ?? environment.Name, environment.HeadBranch!, production.CoolifyProjectUuid),
            cancellationToken);
        environment.CoolifyEnvironmentUuid = copy.EnvironmentId;

        var target = previewTargets.FirstOrDefault(t => production.ServiceId is { } serviceId && t.ServiceId == serviceId)
                     ?? previewTargets.FirstOrDefault(t => t.ProviderProjectId == copy.ApplicationId);
        if (target is null)
        {
            target = new DeployTarget
            {
                Id = Guid.NewGuid(),
                ProjectId = production.ProjectId,
                ProviderName = production.ProviderName,
                CredentialId = production.CredentialId,
                ServiceId = production.ServiceId,
                EnvironmentId = environment.Id,
                CreatedAt = now
            };
            db.DeployTargets.Add(target);
            previewTargets.Add(target);
        }

        // On DeployAt's servers the preview copy is this user's (plan item 6.1).
        await Platform.PlatformOwnership.RecordIfPlatformAsync(db, production.CredentialId, copy.ApplicationId, cancellationToken);
        target.ProviderProjectId = copy.ApplicationId;
        target.ConfigJson = production.ConfigJson;
        target.CoolifyProjectUuid = copy.ProviderProjectId;
        target.CoolifyEnvironmentUuid = copy.EnvironmentId;
        target.CoolifyServerUuid = copy.ServerId ?? production.CoolifyServerUuid;
        target.CoolifyDestinationUuid = copy.DestinationId ?? production.CoolifyDestinationUuid;

        // A worker has no address; everything else gets the free sslip.io name of its server until a
        // platform domain exists (owner decision D-O), built in one place so that switch is one function.
        string? address = null;
        if (!DeploymentPartRoles.Is(config.Role, DeploymentPartRoles.Worker) && provider is IServerAddressProvider servers)
        {
            var ip = await servers.TryGetServerAddressAsync(credentials, target.CoolifyServerUuid, cancellationToken);
            address = PreviewEnvironments.Address(number, name, ip);
        }

        return new PreviewService
        {
            Production = production,
            Config = config,
            Service = production.Service,
            Name = name,
            Provider = provider,
            Credentials = credentials,
            Copy = copy,
            Target = target,
            Address = address,
            ProductionUrl = productionUrls.GetValueOrDefault(production.Id)
        };
    }

    private async Task DeployAsync(
        DeployEnvironment environment,
        int number,
        string headSha,
        PreviewService service,
        ResolvedSpec? resolved,
        IReadOnlyDictionary<string, string> moves,
        IReadOnlyCollection<string> userSecrets,
        PreviewNotices notices,
        CancellationToken cancellationToken)
    {
        var run = service.Run;
        var provider = service.Provider;
        var credentials = service.Credentials;
        var applicationId = service.Copy.ApplicationId;
        try
        {
            Log(service, $"Preview of pull request #{number}: building {environment.HeadBranch} at {Short(headSha)}.");

            var composeDomainPending = false;
            if (service.Address is null)
            {
                if (!DeploymentPartRoles.Is(service.Config.Role, DeploymentPartRoles.Worker))
                {
                    Log(service, "This preview has no address yet: DeployAt could not read the server's IP address.");
                }
            }
            else if (service.Copy.IsCompose)
            {
                composeDomainPending = !await TryAssignComposeDomainAsync(service, cancellationToken);
            }
            else if (provider is IApplicationDomainAssignment domains)
            {
                await domains.AssignApplicationDomainAsync(credentials, applicationId, service.Address, null, false, cancellationToken);
            }

            await WriteSettingsAsync(service, resolved, moves, userSecrets, notices, cancellationToken);

            // Pinned and never released: a preview builds exactly the commit the pull request shows, and
            // the next push pins the next one.
            if (provider is IProviderCommitPinning pinning)
            {
                await pinning.PinCommitAsync(credentials, applicationId, environment.HeadBranch!, headSha, cancellationToken);
            }

            var status = await TriggerAndFollowAsync(service, environment.HeadBranch!, cancellationToken);

            // Coolify accepts a compose app's domain only once a deploy has parsed its compose file; the
            // first deploy of a new preview is that deploy, so the address goes on after it and one more
            // deploy takes it to the proxy.
            if (composeDomainPending && status.Status == DeploymentStatusKind.Success &&
                await TryAssignComposeDomainAsync(service, cancellationToken))
            {
                Log(service, "Deploying once more so the preview's address reaches the proxy.");
                status = await TriggerAndFollowAsync(service, environment.HeadBranch!, cancellationToken);
            }

            run.Status = status.Status switch
            {
                DeploymentStatusKind.Success => DeploymentStatuses.Success,
                _ => DeploymentStatuses.Failed
            };
            if (run.Status == DeploymentStatuses.Success)
            {
                run.DeployUrl = service.Address ?? status.DeployUrl;
                if (service.Address is not null)
                {
                    Log(service, $"Preview live at {service.Address}");
                }
            }
            else
            {
                Log(service, string.IsNullOrWhiteSpace(status.ErrorMessage)
                    ? "This preview did not go live, and Coolify did not say why."
                    : status.ErrorMessage!);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Preview {EnvironmentId}: deploying {Service} failed.", environment.Id, service.Name);
            run.Status = DeploymentStatuses.Failed;
            Log(service, $"This preview of {service.Name} could not be deployed: {ex.Message}");
        }

        run.CompletedAt = time.GetUtcNow();
    }

    private async Task<bool> TryAssignComposeDomainAsync(PreviewService service, CancellationToken cancellationToken)
    {
        if (service.Provider is not IComposeDomainAssignment compose)
        {
            return false;
        }

        try
        {
            var assigned = await compose.AssignComposeDomainAsync(
                service.Credentials, service.Copy.ApplicationId, service.Address, service.Config.DomainServiceName,
                service.Target.CoolifyServerUuid, cancellationToken);
            return assigned is not null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogInformation(ex, "Compose preview {Application}: domain not accepted yet.", service.Copy.ApplicationId);
            return false;
        }
    }

    private async Task<DeploymentStatus> TriggerAndFollowAsync(PreviewService service, string branch, CancellationToken cancellationToken)
    {
        var response = await service.Provider.TriggerDeploymentAsync(
            service.Credentials, service.Copy.ApplicationId, branch, new Dictionary<string, string>(), cancellationToken);
        service.Run.ProviderDeploymentId = response.DeploymentId;
        await foreach (var line in service.Provider.StreamLogsAsync(service.Credentials, response.DeploymentId, cancellationToken))
        {
            Log(service, line);
        }

        return await service.Provider.GetStatusAsync(service.Credentials, response.DeploymentId, cancellationToken);
    }

    private async Task WriteSettingsAsync(
        PreviewService service,
        ResolvedSpec? resolved,
        IReadOnlyDictionary<string, string> moves,
        IReadOnlyCollection<string> userSecrets,
        PreviewNotices notices,
        CancellationToken cancellationToken)
    {
        var management = managementFactory.GetManagement(service.Production.ProviderName);
        IReadOnlyList<ProviderEnvVar>? production = null;
        try
        {
            production = await management.ListEnvVarsAsync(service.Credentials, service.Production.ProviderProjectId, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Preview: could not read the settings of {Application}.", service.Production.ProviderProjectId);
            Log(service, "DeployAt could not read production's settings, so this preview gets only the ones it works out itself.");
        }

        IReadOnlyList<EnvBinding> bindings = StoredBindings.TryParse(service.Service?.EnvBindingsJson, out var stored) ? stored : [];
        var plan = PreviewSettings.Plan(new PreviewSettingsInput(
            production,
            bindings,
            resolved?.Services.FirstOrDefault(s => s.Name == service.Service?.Name),
            userSecrets,
            moves,
            notices.Datastores
                .Where(d => d is { Engine: not null, InternalUrl: not null })
                .Select(d => new PreviewDatastoreConnection(new DatastoreSpec(d.SpecName, d.Engine!.Value), d.InternalUrl!))
                .ToList()));

        if (plan.Writes.Count > 0)
        {
            await management.UpsertEnvVarsAsync(service.Credentials, service.Copy.ApplicationId, plan.Writes, cancellationToken);
        }

        if (plan.LeftOut.Count > 0)
        {
            // Names only: the values are production's, and a deploy log is not where they belong.
            Log(service, "Not copied from production, so this preview runs without them: " + string.Join(", ", plan.LeftOut) + ".");
        }

        if (plan.NeedsDatabase || plan.DatabaseKeys.Count > 0 || notices.HasDatabase)
        {
            foreach (var datastore in notices.Datastores)
            {
                Log(service, DatastoreLine(datastore));
            }
        }

        if (notices.HasStorage)
        {
            Log(service, NoStorageLine);
        }

        if (plan.DatabaseKeys.Count > 0)
        {
            await LogMigrationsAsync(service, cancellationToken);
        }
    }

    private static string DatastoreLine(PreviewDatastore datastore) =>
        datastore switch
        {
            { Resource: { } resource, InternalUrl: not null, Created: true } =>
                $"This preview has its own empty {datastore.EngineName} database, {resource}; production's data is never copied.",
            { Resource: { } resource, InternalUrl: not null } =>
                $"This preview keeps its own {datastore.EngineName} database, {resource}, from its earlier pushes; production's data is never copied.",
            { Resource: { } resource } =>
                $"This preview has its own {datastore.EngineName} database, {resource}, but its app was not connected to it this time: {datastore.Absence} "
                + "DeployAt did not point it at production's, and tries again on the next push.",
            _ => $"This preview has no {datastore.EngineName} database: {datastore.Absence} "
                 + "It deploys without one, and DeployAt did not point it at production's."
        };

    /// <summary>
    /// Says whether the copy's migrations run on start, so an empty preview database is never a surprise.
    /// The copy carries production's start command, so the step 2.5 wrapped into it comes along; a migration
    /// that runs some other way (by hand, from CI) never reaches the preview, and the line says so.
    /// </summary>
    private async Task LogMigrationsAsync(PreviewService service, CancellationToken cancellationToken)
    {
        if (service.Provider is not IProviderApplicationStartCommand reader)
        {
            Log(service, NoMigrationStepLine);
            return;
        }

        ProviderStartCommandRead read;
        try
        {
            read = await reader.GetStartCommandAsync(service.Credentials, service.Copy.ApplicationId, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogInformation(ex, "Preview: could not read the start command of {Application}.", service.Copy.ApplicationId);
            read = new ProviderStartCommandRead(false, null, $"the read failed ({ex.GetType().Name}).");
        }

        if (!read.Read)
        {
            Log(service, "DeployAt could not read this preview's start command, so it cannot say whether its migrations run "
                         + "against the preview's database: " + read.Reason);
        }
        else if (ReleaseCommandWrapper.IsWrapper(read.StartCommand))
        {
            Log(service, "Its migrations run when it starts, against this preview's own database: the copy keeps the "
                         + "migration step DeployAt added to production's start command.");
        }
        else
        {
            Log(service, NoMigrationStepLine);
        }
    }

    private sealed record PreviewNotices(bool HasDatabase, bool HasStorage, IReadOnlyList<PreviewDatastore> Datastores);

    /// <summary>
    /// Plan item 5.5 (doc 14 DD-11, owner decision D-O): for each datastore production has, a fresh one of the
    /// same engine in the preview's own Coolify environment -- empty, never a copy of production's and never
    /// production's itself. Placed beside one of the preview's copies, so it lands in <c>pr-&lt;n&gt;</c> and goes
    /// when teardown deletes everything there. Idempotent: the ensure looks the datastore up by its name in
    /// that environment, so a later push gets the same one. Never throws: a datastore that could not be had
    /// is returned with the reason, and the preview deploys without it.
    /// </summary>
    private async Task<IReadOnlyList<PreviewDatastore>> EnsureDatastoresAsync(
        DeployEnvironment environment,
        int number,
        IReadOnlyList<PreviewService> prepared,
        IReadOnlyList<DeployTarget> productionTargets,
        IReadOnlyList<Datastore> rows,
        List<DeployTarget> previewTargets,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var databases = productionTargets.Where(t => DeployTargetConfig.Parse(t.ConfigJson).IsDatabaseTarget).ToList();
        if (databases.Count == 0)
        {
            return [];
        }

        var named = ServiceEnvironmentWriter.Datastores(productionTargets, rows).ToDictionary(d => d.Target.Id, d => d.Spec);

        // A server's copy first: it is the one that reads the database. Any copy places it in pr-<n>.
        var host = prepared.FirstOrDefault(s => DeploymentPartRoles.Is(s.Config.Role, DeploymentPartRoles.Server))
                   ?? prepared.FirstOrDefault(s => !DeploymentPartRoles.Is(s.Config.Role, DeploymentPartRoles.Website))
                   ?? prepared[0];
        var ownRows = await db.Datastores.IgnoreQueryFilters()
            .Where(d => d.EnvironmentId == environment.Id)
            .ToListAsync(cancellationToken);

        var results = new List<PreviewDatastore>();
        foreach (var database in databases)
        {
            var engineValue = DeployTargetConfig.Parse(database.ConfigJson).DatabaseEngine;
            if (!named.TryGetValue(database.Id, out var spec))
            {
                var what = string.IsNullOrWhiteSpace(engineValue) ? "unnamed" : engineValue.Trim();
                results.Add(new PreviewDatastore(what, what, null, false, null,
                    $"DeployAt cannot create a {what} database for a preview.", null));
                continue;
            }

            try
            {
                results.Add(await EnsureDatastoreAsync(environment, number, host, database, spec, rows, ownRows, previewTargets, now, cancellationToken));
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Preview {EnvironmentId}: could not ensure its {Datastore}.", environment.Id, spec.Name);
                results.Add(new PreviewDatastore(spec.Name, EngineName(spec.Engine), null, false, null,
                    $"Coolify did not create it: {ex.Message}", spec.Engine));
            }
        }

        await db.SaveChangesAsync(cancellationToken);
        return results;
    }

    private async Task<PreviewDatastore> EnsureDatastoreAsync(
        DeployEnvironment environment,
        int number,
        PreviewService host,
        DeployTarget production,
        DatastoreSpec spec,
        IReadOnlyList<Datastore> rows,
        List<Datastore> ownRows,
        List<DeployTarget> previewTargets,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var engineName = EngineName(spec.Engine);
        if (host.Provider is not IProviderDatastoreProvisioning provisioning)
        {
            return new PreviewDatastore(spec.Name, engineName, null, false, null,
                "this Coolify connection cannot create databases.", spec.Engine);
        }

        // Named for this preview alone. Coolify's Postgres lookup matches a name in any environment, so a name
        // production's database (or another project's preview of the same pull request number) could hold
        // would hand the preview that database; the environment row's id makes it this preview's.
        var resourceName = $"pr-{number}-{spec.Name}-{environment.Id.ToString("N")[..8]}";
        var version = rows.FirstOrDefault(r => r.DeployTargetId == production.Id)?.Version;
        var ensured = await provisioning.EnsureDatastoreAsync(
            host.Credentials, host.Copy.ApplicationId, spec.Engine, resourceName, version, cancellationToken);
        if (ensured is null)
        {
            return new PreviewDatastore(spec.Name, engineName, null, false, null,
                "DeployAt could not tell where this preview lives on Coolify.", spec.Engine);
        }

        // Recorded as the production database is (a database target holding "{uuid}|{environment}", and a
        // datastore row naming it), but in the preview's environment: the query filters keep both out of every
        // production read, and teardown finds them by the environment.
        var providerProjectId = $"{ensured.ServiceId}|{ensured.EnvironmentId}";
        var rowName = $"pr-{number}:{spec.Name}";
        var row = ownRows.FirstOrDefault(r => string.Equals(r.Name, rowName, StringComparison.Ordinal));
        var target = row?.DeployTargetId is { } recorded ? previewTargets.FirstOrDefault(t => t.Id == recorded) : null;
        var created = target is null || !string.Equals(target.ProviderProjectId, providerProjectId, StringComparison.Ordinal);
        if (target is null)
        {
            target = new DeployTarget
            {
                Id = Guid.NewGuid(),
                ProjectId = production.ProjectId,
                ProviderName = ProviderNameValues.Coolify,
                CredentialId = host.Target.CredentialId,
                EnvironmentId = environment.Id,
                CreatedAt = now
            };
            db.DeployTargets.Add(target);
            previewTargets.Add(target);
        }

        await Platform.PlatformOwnership.RecordIfPlatformAsync(db, host.Target.CredentialId, providerProjectId, cancellationToken);
        target.ProviderProjectId = providerProjectId;
        target.ConfigJson = DeployTargetConfig.FromDatabaseService(
            DatastoreEngineValues.ToValue(spec.Engine), ensured.ProjectId, ensured.ServiceName).ToJson();
        target.CoolifyProjectUuid = host.Target.CoolifyProjectUuid;
        target.CoolifyEnvironmentUuid = host.Target.CoolifyEnvironmentUuid;

        if (row is null)
        {
            row = new Datastore
            {
                Id = Guid.NewGuid(),
                ProjectId = production.ProjectId,
                EnvironmentId = environment.Id,
                Name = rowName,
                Origin = DatastoreOriginValues.Target,
                CreatedAt = now
            };
            db.Datastores.Add(row);
            ownRows.Add(row);
        }

        row.Engine = DatastoreEngineValues.ToValue(spec.Engine);
        row.Version = version;
        row.DeployTargetId = target.Id;
        row.UpdatedAt = now;

        // Its connection address, read back as production's is: the password is Coolify's, never chosen,
        // sent or logged by DeployAt.
        if (host.Provider is not IProviderAppReconciler reconciler)
        {
            return new PreviewDatastore(spec.Name, engineName, ensured.ServiceName, created, null,
                "DeployAt cannot read its connection address on this Coolify connection.", spec.Engine);
        }

        var state = await reconciler.ReadLiveStateAsync(host.Credentials, new LiveStateRequest([], [ensured.ServiceId]), cancellationToken);
        var live = state.Databases.FirstOrDefault(d => d.Id == ensured.ServiceId);
        return live is { State: LiveReadState.Found, InternalUrl: { Length: > 0 } url }
            ? new PreviewDatastore(spec.Name, engineName, ensured.ServiceName, created, url, null, spec.Engine)
            : new PreviewDatastore(spec.Name, engineName, ensured.ServiceName, created, null,
                $"its connection address could not be read ({(live?.Reason ?? "Coolify did not list it").TrimEnd('.')}).", spec.Engine);
    }

    private static string EngineName(DatastoreEngine engine) => engine switch
    {
        DatastoreEngine.Postgres => "PostgreSQL",
        DatastoreEngine.Redis => "Redis",
        DatastoreEngine.MySql => "MySQL",
        DatastoreEngine.MariaDb => "MariaDB",
        DatastoreEngine.MongoDb => "MongoDB",
        _ => engine.ToString()
    };

    /// <summary>
    /// The app model's references resolved against the preview's own hosts: each service's preview address,
    /// its copy's network alias, and the preview's own datastores (plan item 5.5) under production's datastore
    /// names, so a reference to <c>postgres</c> answers with the preview's database. A datastore the preview
    /// could not get stays unresolved, and its setting is left out rather than pointed at production's.
    /// </summary>
    private ResolvedSpec? Resolve(
        DeployEnvironment environment,
        string headSha,
        IReadOnlyList<PreviewService> prepared,
        IReadOnlyList<DeployTarget> productionTargets,
        IReadOnlyList<Service> services,
        IReadOnlyList<Datastore> rows,
        IReadOnlyList<PreviewDatastore> own)
    {
        try
        {
            var specs = new List<ServiceSpec>();
            var facts = new List<ServiceFacts>();
            foreach (var service in services)
            {
                var previewed = prepared.FirstOrDefault(p => p.Service?.Id == service.Id);
                var kind = ServiceKindValues.TryParse(service.Kind, out var parsed) ? parsed
                    : previewed is not null && DeploymentPartRoles.Is(previewed.Config.Role, DeploymentPartRoles.Website) ? ServiceKind.Static
                    : ServiceKind.Web;
                specs.Add(new ServiceSpec(
                    service.Name,
                    kind,
                    service.UnitPath,
                    StoredBindings.TryParse(service.EnvBindingsJson, out var bindings) ? bindings : [],
                    service.CronSchedule,
                    service.StartCommand));
                facts.Add(previewed is null
                    ? new ServiceFacts(service.Name, FactState.NotCreated, null, [], null, null, "not part of this preview")
                    : new ServiceFacts(
                        service.Name,
                        FactState.Known,
                        previewed.Address,
                        previewed.Address is null ? [] : [previewed.Address],
                        previewed.Copy.ApplicationId,
                        int.TryParse(previewed.Config.ExposedPort, out var port) ? port : null,
                        null));
            }

            var datastores = ServiceEnvironmentWriter.Datastores(productionTargets, rows);
            var spec = new AppSpec(environment.Name, EnvironmentKind.Preview, specs, datastores.Select(d => d.Spec).ToList());
            var live = new LiveFacts(
                facts,
                datastores.Select(d => own.FirstOrDefault(o => o.SpecName == d.Spec.Name) is { InternalUrl: { } url }
                    ? new DatastoreFacts(d.Spec.Name, d.Spec.Engine, FactState.Known, url, null)
                    : new DatastoreFacts(d.Spec.Name, d.Spec.Engine, FactState.NotCreated, null, "this preview has no database of its own")).ToList());
            return ReferenceResolver.Resolve(spec, live, new SystemContext(environment.Name, headSha));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Preview {EnvironmentId}: the app model's references could not be resolved.", environment.Id);
            return null;
        }
    }

    private async Task<IReadOnlyDictionary<Guid, string>> LatestUrlsAsync(IReadOnlyList<Guid> targetIds, CancellationToken cancellationToken)
    {
        // Ordered in memory: SQLite cannot order a DateTimeOffset.
        var runs = await db.DeploymentTargets
            .AsNoTracking()
            .Where(t => targetIds.Contains(t.DeployTargetId) && t.Status == DeploymentStatuses.Success && t.DeployUrl != null)
            .Select(t => new { t.DeployTargetId, t.DeployUrl, t.CompletedAt, t.StartedAt })
            .ToListAsync(cancellationToken);
        return runs
            .GroupBy(r => r.DeployTargetId)
            .ToDictionary(
                g => g.Key,
                g => g.OrderByDescending(r => r.CompletedAt ?? r.StartedAt ?? DateTimeOffset.MinValue).First().DeployUrl!.Trim());
    }

    private IReadOnlyCollection<string> UserSecretKeys(Project project)
    {
        if (project.EnvironmentVariablesEncrypted is not { Length: > 0 } stored)
        {
            return [];
        }

        try
        {
            return ProjectEnvironmentStore.Parse(encryption.Decrypt(stored)).All()
                .Where(entry => entry.Value.IsSecret)
                .Select(entry => entry.Key)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Could not read which keys the user marked secret: the name and value rules still apply.
            logger.LogWarning(ex, "Project {ProjectId}: stored settings could not be read for a preview.", project.Id);
            return [];
        }
    }

    private void Log(PreviewService service, string line)
    {
        service.Sequence++;
        db.DeploymentLogs.Add(new DeploymentLog
        {
            DeploymentTargetId = service.Run.Id,
            Sequence = service.Sequence,
            Line = line,
            LoggedAt = time.GetUtcNow()
        });
    }

    private static string Short(string sha) => sha.Length > 7 ? sha[..7] : sha;
}
