using DeployAI.Api.Services.AppModel;
using DeployAI.Api.Services.Releases;
using DeployAI.Core.AppSpec;
using DeployAI.Core.Deployments;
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
/// its own <c>pr-&lt;n&gt;-&lt;app&gt;</c> address and production's ordinary settings, deployed at the head commit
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
    /// <summary>The deploy-log line of a preview whose app needs a database.</summary>
    public const string NoDatabaseLine =
        "This preview has no database yet: it starts without one, and DeployAt did not point it at production's.";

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

        var resolved = Resolve(environment, headSha, prepared, productionTargets, await db.Services.Where(s => s.ProjectId == project.Id).ToListAsync(cancellationToken),
            await db.Datastores.Where(d => d.ProjectId == project.Id).ToListAsync(cancellationToken));
        var moves = prepared
            .Where(s => !string.IsNullOrWhiteSpace(s.ProductionUrl) && !string.IsNullOrWhiteSpace(s.Address))
            .GroupBy(s => s.ProductionUrl!.TrimEnd('/'), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Address!, StringComparer.OrdinalIgnoreCase);
        var userSecrets = UserSecretKeys(project);
        var needsDatabaseNotice = productionTargets.Any(t => DeployTargetConfig.Parse(t.ConfigJson).IsDatabaseTarget);

        foreach (var service in prepared)
        {
            await DeployAsync(environment, number, headSha, service, resolved, moves, userSecrets, needsDatabaseNotice, cancellationToken);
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
        bool hasDatabase,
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

            await WriteSettingsAsync(service, resolved, moves, userSecrets, hasDatabase, cancellationToken);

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
        bool hasDatabase,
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
            moves));

        if (plan.Writes.Count > 0)
        {
            await management.UpsertEnvVarsAsync(service.Credentials, service.Copy.ApplicationId, plan.Writes, cancellationToken);
        }

        if (plan.LeftOut.Count > 0)
        {
            // Names only: the values are production's, and a deploy log is not where they belong.
            Log(service, "Not copied from production, so this preview runs without them: " + string.Join(", ", plan.LeftOut) + ".");
        }

        if (plan.NeedsDatabase || hasDatabase)
        {
            Log(service, NoDatabaseLine);
        }
    }

    /// <summary>
    /// The app model's references resolved against the preview's own hosts: each service's preview address
    /// and its copy's network alias. Its datastores are not created for a preview (owner decision D-O), so
    /// a reference to one stays unresolved and its setting is left out rather than pointed at production's.
    /// </summary>
    private ResolvedSpec? Resolve(
        DeployEnvironment environment,
        string headSha,
        IReadOnlyList<PreviewService> prepared,
        IReadOnlyList<DeployTarget> productionTargets,
        IReadOnlyList<Service> services,
        IReadOnlyList<Datastore> rows)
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
                datastores.Select(d => new DatastoreFacts(d.Spec.Name, d.Spec.Engine, FactState.NotCreated, null, "This preview has no database yet")).ToList());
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
