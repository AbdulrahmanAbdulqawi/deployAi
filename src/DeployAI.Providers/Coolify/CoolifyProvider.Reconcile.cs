using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DeployAI.Core.AppSpec;
using DeployAI.Core.Deployments.Generation;
using DeployAI.Core.Exceptions;
using DeployAI.Core.Providers;

namespace DeployAI.Providers.Coolify;

/// <summary>
/// The read side of the Coolify reconciler (plan item 3.8, doc 14 §2.5): what Coolify has right now
/// for each application and database an app is made of, read on every deploy so a reference such as
/// a service's private host or a datastore's internal URL resolves against the live resource.
/// </summary>
/// <remarks>
/// One request per resource. The project walk (<c>GET projects</c> plus one environments listing
/// per project) is the expensive part, so it runs only for an application whose placement the
/// caller does not already know, and at most once per Coolify environment within one read.
/// <para>
/// Each resource answers for itself: a 404 is <see cref="LiveReadState.NotFound"/>, and every other
/// failure — another status, a timeout, a body that does not parse — is
/// <see cref="LiveReadState.CouldNotRead"/> with the reason. A later Apply acts on NotFound by
/// creating; reporting an unreachable database as NotFound would create a second one.
/// </para>
/// </remarks>
public sealed partial class CoolifyProvider : IProviderAppReconciler, IProviderReconcileApply
{
    /// <summary>
    /// The apply side of the reconciler (plan item 3.13, doc 14 §2.5): carries out a
    /// <see cref="ReconcilePlan"/> in order, one outcome per action.
    /// </summary>
    /// <remarks>
    /// Each action answers for itself. A failure — an HTTP error, a timeout, a refusal Coolify
    /// cannot be talked out of — becomes that action's outcome and the next action still runs, so
    /// one unreachable application does not leave every sibling's settings unapplied. Only the
    /// caller's cancellation stops the apply.
    /// </remarks>
    public async Task<ReconcileApplyResult> ApplyAsync(
        ProviderCredentials credentials,
        ReconcilePlan plan,
        CancellationToken cancellationToken)
    {
        CoolifyApiSupport.CoolifySession? session = null;
        string? sessionError = null;
        try
        {
            session = CoolifyApiSupport.ParseSession(credentials);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            sessionError = $"The Coolify connection could not be read ({ex.GetType().Name}).";
        }

        var outcomes = new List<ActionOutcome>(plan.Actions.Count);
        foreach (var action in plan.Actions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            outcomes.Add(await ApplyActionAsync(session, sessionError, action, cancellationToken));
        }

        return new ReconcileApplyResult(outcomes);
    }

    private async Task<ActionOutcome> ApplyActionAsync(
        CoolifyApiSupport.CoolifySession? session,
        string? sessionError,
        ReconcileAction action,
        CancellationToken cancellationToken)
    {
        switch (action)
        {
            case ReconcileAction.Note:
                return new ActionOutcome(action, ReconcileActionStatus.Unchanged);
            case ReconcileAction.DeleteApplication { RequiresConsent: true } delete:
                // Removing a running service is the one step that cannot be undone: without the
                // user's approval carried on the action itself, nothing is sent.
                return new ActionOutcome(action, ReconcileActionStatus.SkippedNeedsConsent, delete.Reason);
        }

        if (session is null)
        {
            return new ActionOutcome(action, ReconcileActionStatus.Failed, sessionError);
        }

        try
        {
            return action switch
            {
                ReconcileAction.EnsureEnvironment ensure => await EnsureEnvironmentAsync(session, ensure, cancellationToken),
                ReconcileAction.CreateApplication create => await CreateSiblingApplicationAsync(session, create, cancellationToken),
                ReconcileAction.ApplyKindSettings settings => await ApplyKindSettingsAsync(session, settings, cancellationToken),
                ReconcileAction.DeleteApplication delete => await DeleteApprovedApplicationAsync(session, delete, cancellationToken),
                _ => new ActionOutcome(action, ReconcileActionStatus.Failed,
                    $"DeployAI does not know how to apply a {action.GetType().Name} on Coolify.")
            };
        }
        catch (DeployAIException ex)
        {
            return new ActionOutcome(action, ReconcileActionStatus.Failed, ex.Message);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            // HttpClient reports its own timeout as a TaskCanceledException; only the caller's
            // token means "stop". Anything else is this action's failure, not the whole apply's.
            return new ActionOutcome(action, ReconcileActionStatus.Failed,
                $"DeployAI could not complete this step on Coolify ({ex.GetType().Name}).");
        }
    }

    private async Task<ActionOutcome> EnsureEnvironmentAsync(
        CoolifyApiSupport.CoolifySession session,
        ReconcileAction.EnsureEnvironment action,
        CancellationToken cancellationToken)
    {
        var environments = await ListCoolifyEnvironmentsAsync(session, action.ProjectUuid, cancellationToken);
        var existing = environments.FirstOrDefault(env =>
            string.Equals(env.Name, action.Name, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            return new ActionOutcome(action, ReconcileActionStatus.Unchanged,
                CreatedPlacement: new KnownPlacement(action.ProjectUuid, existing.Uuid));
        }

        var created = await CreateEnvironmentAsync(session, action.ProjectUuid, action.Name.Trim(), cancellationToken);
        return new ActionOutcome(action, ReconcileActionStatus.Applied,
            CreatedPlacement: new KnownPlacement(action.ProjectUuid, created.Uuid));
    }

    /// <summary>
    /// Creates a service's application as a copy of a sibling on the same unit: same repository,
    /// branch, build pack, directory, port and placement, its own start command, and no domain. A
    /// Dockerfile app's copy gets its own Dockerfile stage instead of a start command (plan 3.32).
    /// </summary>
    private async Task<ActionOutcome> CreateSiblingApplicationAsync(
        CoolifyApiSupport.CoolifySession session,
        ReconcileAction.CreateApplication action,
        CancellationToken cancellationToken)
    {
        HttpStatusCode status;
        string body;
        using (var templateRequest = CreateRequest(HttpMethod.Get, session, $"applications/{action.TemplateApplicationId}"))
        using (var templateResponse = await _httpClient.SendAsync(templateRequest, cancellationToken))
        {
            status = templateResponse.StatusCode;
            body = await templateResponse.Content.ReadAsStringAsync(cancellationToken);
        }

        if (status == HttpStatusCode.NotFound)
        {
            return new ActionOutcome(action, ReconcileActionStatus.Failed,
                "The application this service is copied from no longer exists on Coolify.");
        }

        if ((int)status is < 200 or > 299)
        {
            return new ActionOutcome(action, ReconcileActionStatus.Failed,
                $"Coolify answered {(int)status} when asked for the application this service is copied from.");
        }

        JsonDocument? document;
        try
        {
            document = JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            document = null;
        }

        using var parsed = document;
        var root = parsed?.RootElement ?? default;

        if (root.ValueKind != JsonValueKind.Object)
        {
            return new ActionOutcome(action, ReconcileActionStatus.Failed,
                "Coolify returned the application this service is copied from in a form DeployAI could not read.");
        }

        var template = LiveApplicationPayload.From(root);
        var buildPack = LiveApplicationPayload.ReadString(root, "build_pack")?.Trim();

        // A Dockerfile app runs the image's own CMD and Coolify ignores start_command for it
        // (docs/research/coolify-api.md §7 #16), so a worker copied from one used to run a second
        // copy of the web server, and 3.13 refused it. Since plan 3.31 the generated Dockerfile
        // carries one stage per process; from v4.6 Coolify can build just that stage
        // (dockerfile_target_build), which is what gives the worker its own process. An older or
        // unreadable instance is not guessed at: nothing is created.
        var isDockerfile = string.Equals(buildPack, CoolifyBuildPackValues.Dockerfile, StringComparison.OrdinalIgnoreCase);
        if (isDockerfile)
        {
            var (version, versionReason) = await ReadInstanceVersionAsync(session, cancellationToken);
            if (version is null)
            {
                // Failed, not Refused: the next deploy asks again.
                return new ActionOutcome(action, ReconcileActionStatus.Failed,
                    $"DeployAt could not tell which Coolify version this is ({versionReason}), so it did not ask Coolify to build one stage of the Dockerfile.");
            }

            if (version < CoolifyVersion.DockerfileTargetBuild)
            {
                return new ActionOutcome(action, ReconcileActionStatus.Refused,
                    $"Coolify {version.ToString(3)} cannot build a separate stage of this app's Dockerfile for the worker '{action.ServiceName.Trim()}' (needs v4.6), so DeployAt did not create it. Update Coolify, or build the app with Nixpacks.");
            }
        }

        if (string.Equals(buildPack, CoolifyBuildPackValues.DockerCompose, StringComparison.OrdinalIgnoreCase))
        {
            return new ActionOutcome(action, ReconcileActionStatus.Refused,
                "Coolify runs a compose file's services as the file declares them and has no way to give this worker a different start command, so DeployAt did not create it; run it as a service in your compose file.");
        }

        // A static app is served by nginx over its publish directory, which has no start command
        // to give; a copy would run nothing and still report as created.
        if (string.Equals(buildPack, CoolifyBuildPackValues.Static, StringComparison.OrdinalIgnoreCase))
        {
            return new ActionOutcome(action, ReconcileActionStatus.Refused,
                "Coolify serves a static site's built files and ignores a start command, so DeployAt did not create this worker from it.");
        }

        if (!CoolifyBuildPackValues.TryParse(buildPack, out _))
        {
            return new ActionOutcome(action, ReconcileActionStatus.Refused,
                $"The application this service is copied from is built with '{buildPack ?? "nothing DeployAt recognises"}', which DeployAt cannot copy, so it did not create it.");
        }

        var repository = LiveApplicationPayload.ReadString(root, "git_repository");
        var templateName = LiveApplicationPayload.ReadString(root, "name");
        if (string.IsNullOrWhiteSpace(repository) || string.IsNullOrWhiteSpace(templateName))
        {
            return new ActionOutcome(action, ReconcileActionStatus.Failed,
                "Coolify did not say which repository or name the application this service is copied from has.");
        }

        if (template.EnvironmentId is not int environmentId)
        {
            return new ActionOutcome(action, ReconcileActionStatus.Failed,
                "Coolify did not say which environment the application this service is copied from lives in.");
        }

        var (placement, unreadProjects) = await WalkProjectsForEnvironmentAsync(session, environmentId, cancellationToken);
        if (placement is not { } found)
        {
            // "Could not look" stays apart from "looked and found nothing": the second would be a
            // reason to stop trusting the template, the first only a reason to try again.
            return new ActionOutcome(action, ReconcileActionStatus.Failed, unreadProjects > 0
                ? $"DeployAI could not list the environments of {unreadProjects} Coolify project(s), so it does not know where to create this service."
                : "No Coolify project lists the environment of the application this service is copied from.");
        }

        var (isPrivate, githubAppUuid) = await ReadGithubAppSourceAsync(session, root, cancellationToken);
        var serverUuid = template.ServerUuid ?? LiveApplicationPayload.ReadString(root, "server_uuid");
        string? destination;
        try
        {
            destination = await DestinationBesideAsync(
                session, template.DestinationUuid, template.DestinationId, serverUuid, "this service", cancellationToken);
        }
        catch (DeployAIException ex) when (ex.ErrorCode == ProviderDestinationErrorCodes.SiblingUnknown)
        {
            return new ActionOutcome(action, ReconcileActionStatus.Failed, ex.Message);
        }

        var baseDirectory = LiveApplicationPayload.ReadString(root, "base_directory")?.Trim();

        var request = new CreateProviderProjectRequest(
            Name: $"{templateName.Trim()}-{action.ServiceName.Trim()}",
            GitHubRepoFullName: repository,
            Framework: null,
            RootDirectory: string.IsNullOrWhiteSpace(baseDirectory) || baseDirectory == "/" ? null : baseDirectory,
            DockerfilePath: isDockerfile ? LiveApplicationPayload.ReadString(root, "dockerfile_location")?.Trim() : null,
            // Coolify ignores a start command for a Dockerfile app; its stage picks the process.
            StartCommand: isDockerfile || string.IsNullOrWhiteSpace(action.StartCommand) ? null : action.StartCommand.Trim(),
            GitBranch: LiveApplicationPayload.ReadString(root, "git_branch"),
            IsPrivateRepository: isPrivate,
            CoolifyProjectUuid: found.ProjectUuid,
            CoolifyServerUuid: serverUuid,
            // ResolveEnvironmentAsync matches a uuid as well as a name; the uuid cannot collide.
            CoolifyEnvironmentName: found.EnvironmentUuid,
            CoolifyGithubAppUuid: githubAppUuid,
            CoolifyBuildPack: buildPack,
            ExposedPort: LiveApplicationPayload.ReadString(root, "ports_exposes"),
            AutoDeployEnabled: ReadBool(root, "is_auto_deploy_enabled") ?? false,
            WithoutDomain: true,
            CoolifyDestinationUuid: destination);

        // The create carries instant_deploy: false, so nothing builds before the stage is set below.
        var created = await CreateOrReuseApplicationAsync(session, request, cancellationToken, strictReuseCheck: true);

        if (isDockerfile)
        {
            // Also for a reused application: one left behind by a create whose PATCH failed is
            // repaired here rather than kept building the web server.
            var stage = DockerfileProcessStages.StageName(action.ServiceName);
            var (ok, reason) = await PatchDockerfileTargetAsync(session, created.Project.Id, stage, cancellationToken);
            if (!ok)
            {
                return new ActionOutcome(action, ReconcileActionStatus.Failed,
                    $"The application for the worker '{action.ServiceName.Trim()}' exists on Coolify, but Coolify did not take the Dockerfile stage '{stage}' ({reason?.TrimEnd('.')}); until it does, that application would build the web server. The next deploy sets it again.",
                    CreatedApplicationId: created.Project.Id,
                    CreatedPlacement: new KnownPlacement(created.ProjectUuid, created.EnvironmentUuid));
            }
        }

        return new ActionOutcome(
            action,
            created.Reused ? ReconcileActionStatus.Unchanged : ReconcileActionStatus.Applied,
            created.Reused ? "An application with this name already existed in this environment; DeployAt kept it." : null,
            CreatedApplicationId: created.Project.Id,
            CreatedPlacement: new KnownPlacement(created.ProjectUuid, created.EnvironmentUuid));
    }

    /// <summary>
    /// Whether the template pulls its repository through a GitHub App, and which one. Coolify seeds
    /// a "Public GitHub" source with id 0 that every public app points at, so only a non-zero id is a
    /// private source; its uuid comes from the GitHub Apps listing, and when the listing does not name
    /// it the create falls back to the instance's only GitHub App (or refuses, as it does today).
    /// </summary>
    private async Task<(bool IsPrivate, string? GithubAppUuid)> ReadGithubAppSourceAsync(
        CoolifyApiSupport.CoolifySession session,
        JsonElement template,
        CancellationToken cancellationToken)
    {
        var sourceType = LiveApplicationPayload.ReadString(template, "source_type");
        var sourceId = LiveApplicationPayload.ReadInt(template, "source_id");
        if (sourceType?.Contains("GithubApp", StringComparison.OrdinalIgnoreCase) != true || sourceId is null or 0)
        {
            return (false, null);
        }

        using var request = CreateRequest(HttpMethod.Get, session, "github-apps");
        using var response = await _httpClient.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            return (true, null);
        }

        try
        {
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            if (document.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var app in document.RootElement.EnumerateArray())
                {
                    if (app.ValueKind == JsonValueKind.Object &&
                        LiveApplicationPayload.ReadInt(app, "id") == sourceId &&
                        LiveApplicationPayload.ReadString(app, "uuid") is { Length: > 0 } uuid)
                    {
                        return (true, uuid);
                    }
                }
            }
        }
        catch (JsonException)
        {
            // Fall through to the single-app resolution the create already does.
        }

        return (true, null);
    }

    private async Task<ActionOutcome> ApplyKindSettingsAsync(
        CoolifyApiSupport.CoolifySession session,
        ReconcileAction.ApplyKindSettings action,
        CancellationToken cancellationToken)
    {
        var body = new Dictionary<string, object?>();
        if (action.RemoveDomains)
        {
            body["domains"] = string.Empty;
        }

        switch (action.Health)
        {
            case KindHealth.Off:
                body["health_check_enabled"] = false;
                break;
            case KindHealth.Command command:
                CoolifyApiSupport.ApplyCommandHealthCheck(body, command.Text);
                break;
        }

        if (body.Count == 0)
        {
            return new ActionOutcome(action, ReconcileActionStatus.Unchanged);
        }

        using var request = CreateRequest(HttpMethod.Patch, session, $"applications/{action.ApplicationId}");
        request.Content = JsonContent.Create(body);
        using var response = await _httpClient.SendAsync(request, cancellationToken);
        if (response.IsSuccessStatusCode)
        {
            return new ActionOutcome(action, ReconcileActionStatus.Applied);
        }

        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
        return new ActionOutcome(action, ReconcileActionStatus.Failed,
            CoolifyApiSupport.ParseErrorMessage(responseBody)
            ?? $"Coolify answered {(int)response.StatusCode} when asked to change this application's settings.");
    }

    // Not CoolifyApiSupport.ResourceCleanupQuery, which also deletes volumes and connected
    // networks: right when DeployAI tears down what it made itself, wrong here. A user may have
    // attached a volume to a worker by hand in Coolify, and approving "remove this worker" is not
    // consent to destroy the data on it. Configuration and the container go; volumes and networks stay.
    private const string ApprovedDeleteQuery =
        "?delete_configurations=true&delete_volumes=false&docker_cleanup=true&delete_connected_networks=false";

    private async Task<ActionOutcome> DeleteApprovedApplicationAsync(
        CoolifyApiSupport.CoolifySession session,
        ReconcileAction.DeleteApplication action,
        CancellationToken cancellationToken)
    {
        using var request = CreateRequest(HttpMethod.Delete, session, $"applications/{action.ApplicationId}{ApprovedDeleteQuery}");
        using var response = await _httpClient.SendAsync(request, cancellationToken);
        if (response.IsSuccessStatusCode)
        {
            return new ActionOutcome(action, ReconcileActionStatus.Applied);
        }

        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return new ActionOutcome(action, ReconcileActionStatus.Unchanged, "it was already gone from Coolify");
        }

        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
        return new ActionOutcome(action, ReconcileActionStatus.Failed,
            CoolifyApiSupport.ParseErrorMessage(responseBody)
            ?? $"Coolify did not remove it ({(int)response.StatusCode}).");
    }

    private static bool? ReadBool(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value)
            ? value.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                JsonValueKind.Number when value.TryGetInt32(out var number) => number != 0,
                _ => null
            }
            : null;

    private static readonly JsonSerializerOptions LiveStateJson = new(JsonSerializerDefaults.Web);

    public async Task<ProviderLiveState> ReadLiveStateAsync(
        ProviderCredentials credentials,
        LiveStateRequest request,
        CancellationToken cancellationToken)
    {
        CoolifyApiSupport.CoolifySession session;
        try
        {
            session = CoolifyApiSupport.ParseSession(credentials);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var reason = $"The Coolify connection could not be read ({ex.GetType().Name}).";
            return new ProviderLiveState(
                request.Applications.Select(app => UnreadApplication(app.Id, reason)).ToList(),
                request.DatabaseIds.Select(id => new LiveDatabase(id, null, LiveReadState.CouldNotRead, reason, null)).ToList());
        }

        var placements = new Dictionary<int, PlacementLookup>();
        var applications = new List<LiveApplication>(request.Applications.Count);
        foreach (var application in request.Applications)
        {
            applications.Add(await ReadLiveApplicationAsync(session, application, placements, cancellationToken));
        }

        var databases = new List<LiveDatabase>(request.DatabaseIds.Count);
        foreach (var databaseId in request.DatabaseIds)
        {
            databases.Add(await ReadLiveDatabaseAsync(session, databaseId, cancellationToken));
        }

        return new ProviderLiveState(applications, databases);
    }

    private async Task<LiveApplication> ReadLiveApplicationAsync(
        CoolifyApiSupport.CoolifySession session,
        LiveApplicationRequest application,
        Dictionary<int, PlacementLookup> placements,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(application.Id))
        {
            return UnreadApplication(application.Id, "No Coolify application is recorded for this service.");
        }

        HttpStatusCode status;
        string body;
        try
        {
            using var request = CreateRequest(HttpMethod.Get, session, $"applications/{application.Id}");
            using var response = await _httpClient.SendAsync(request, cancellationToken);
            status = response.StatusCode;
            body = await response.Content.ReadAsStringAsync(cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            // HttpClient reports its own timeout as a TaskCanceledException; only the caller's token
            // means "stop". A connection that never completed proves nothing about the application.
            return UnreadApplication(application.Id, $"DeployAI could not reach Coolify to read this application ({ex.GetType().Name}).");
        }

        if (status == HttpStatusCode.NotFound)
        {
            return new LiveApplication(application.Id, LiveReadState.NotFound,
                "This application no longer exists on Coolify.", [], null, null, null, null, null, null);
        }

        if ((int)status is < 200 or > 299)
        {
            return UnreadApplication(application.Id, $"Coolify answered {(int)status} when asked for this application.");
        }

        LiveApplicationPayload payload;
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return UnreadApplication(application.Id, "Coolify returned an application DeployAI could not read.");
            }

            payload = LiveApplicationPayload.From(document.RootElement);
        }
        catch (JsonException)
        {
            return UnreadApplication(application.Id, "Coolify returned an application DeployAI could not read.");
        }

        var projectUuid = application.Placement?.ProjectUuid;
        var environmentUuid = application.Placement?.EnvironmentUuid;
        string? reason = null;
        if (application.Placement is null)
        {
            var lookup = await LookUpPlacementAsync(session, payload.EnvironmentId, placements, cancellationToken);
            projectUuid = lookup.ProjectUuid;
            environmentUuid = lookup.EnvironmentUuid;
            reason = lookup.Reason;
        }

        return new LiveApplication(
            application.Id,
            LiveReadState.Found,
            reason,
            payload.Domains,
            payload.Port,
            // Coolify attaches every resource to its destination's Docker network under its uuid as
            // a network alias (docs/research/coolify-api.md §5), so the uuid is the private host.
            application.Id,
            projectUuid,
            environmentUuid,
            payload.ServerUuid,
            payload.DestinationUuid);
    }

    /// <summary>
    /// Finds the project and environment holding <paramref name="environmentId"/>, once per
    /// environment per read: the walk lists every project and asks each for its environments.
    /// </summary>
    private async Task<PlacementLookup> LookUpPlacementAsync(
        CoolifyApiSupport.CoolifySession session,
        int? environmentId,
        Dictionary<int, PlacementLookup> placements,
        CancellationToken cancellationToken)
    {
        if (environmentId is not int id)
        {
            return new PlacementLookup(null, null,
                "Coolify did not say which environment this application lives in, so its project is unknown.");
        }

        if (placements.TryGetValue(id, out var cached))
        {
            return cached;
        }

        PlacementLookup lookup;
        try
        {
            var (resolved, unreadProjects) = await WalkProjectsForEnvironmentAsync(session, id, cancellationToken);
            lookup = resolved is { } found
                ? new PlacementLookup(found.ProjectUuid, found.EnvironmentUuid, null)
                : unreadProjects > 0
                    ? new PlacementLookup(null, null,
                        $"DeployAI could not list the environments of {unreadProjects} Coolify project(s), so this application's project is unknown.")
                    : new PlacementLookup(null, null,
                        $"No Coolify project lists environment {id}, so this application's project is unknown.");
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            lookup = new PlacementLookup(null, null,
                $"DeployAI could not list Coolify's projects to find where this application lives ({ex.GetType().Name}).");
        }

        placements[id] = lookup;
        return lookup;
    }

    private async Task<LiveDatabase> ReadLiveDatabaseAsync(
        CoolifyApiSupport.CoolifySession session,
        string databaseId,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(databaseId))
        {
            return new LiveDatabase(databaseId, null, LiveReadState.CouldNotRead,
                "No Coolify database is recorded for this datastore.", null);
        }

        HttpStatusCode status;
        string body;
        try
        {
            using var response = await SendDatabaseReadAsync(session, databaseId, cancellationToken);
            status = response.StatusCode;
            body = await response.Content.ReadAsStringAsync(cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            return new LiveDatabase(databaseId, null, LiveReadState.CouldNotRead,
                $"DeployAI could not reach Coolify to read this database ({ex.GetType().Name}).", null);
        }

        if (status == HttpStatusCode.NotFound)
        {
            return new LiveDatabase(databaseId, null, LiveReadState.NotFound,
                "This database no longer exists on Coolify.", null);
        }

        if ((int)status is < 200 or > 299)
        {
            return new LiveDatabase(databaseId, null, LiveReadState.CouldNotRead,
                $"Coolify answered {(int)status} when asked for this database.", null);
        }

        CoolifyDatabaseDetails? details;
        try
        {
            details = JsonSerializer.Deserialize<CoolifyDatabaseDetails>(body, LiveStateJson);
        }
        catch (JsonException)
        {
            details = null;
        }

        if (details is null)
        {
            return new LiveDatabase(databaseId, null, LiveReadState.CouldNotRead,
                "Coolify returned a database DeployAI could not read.", null);
        }

        var engine = ToDatastoreEngine(details.DatabaseType);
        if (string.IsNullOrWhiteSpace(details.InternalDbUrl))
        {
            return new LiveDatabase(databaseId, engine, LiveReadState.CouldNotRead,
                "Coolify returned no internal address for this database", null);
        }

        return new LiveDatabase(databaseId, engine, LiveReadState.Found, null, details.InternalDbUrl);
    }

    /// <summary>Maps Coolify's prefixed <c>database_type</c> ("standalone-postgresql") to an engine; null when it is one DeployAI does not model.</summary>
    private static DatastoreEngine? ToDatastoreEngine(string? databaseType)
    {
        var value = databaseType?.Trim().ToLowerInvariant() ?? string.Empty;
        return value switch
        {
            _ when value.Contains("postgres", StringComparison.Ordinal) => DatastoreEngine.Postgres,
            _ when value.Contains("redis", StringComparison.Ordinal) => DatastoreEngine.Redis,
            _ when value.Contains("mariadb", StringComparison.Ordinal) => DatastoreEngine.MariaDb,
            _ when value.Contains("mysql", StringComparison.Ordinal) => DatastoreEngine.MySql,
            _ when value.Contains("mongo", StringComparison.Ordinal) => DatastoreEngine.MongoDb,
            _ => null
        };
    }

    private static LiveApplication UnreadApplication(string id, string reason) =>
        new(id, LiveReadState.CouldNotRead, reason, [], null, null, null, null, null, null);

    private readonly record struct PlacementLookup(string? ProjectUuid, string? EnvironmentUuid, string? Reason);

    /// <summary>The fields of <c>GET applications/{uuid}</c> the live read uses, read tolerantly.</summary>
    private sealed record LiveApplicationPayload(
        IReadOnlyList<string> Domains,
        int? Port,
        int? EnvironmentId,
        string? DestinationUuid,
        string? ServerUuid,
        long? DestinationId = null)
    {
        public static LiveApplicationPayload From(JsonElement root)
        {
            // The destination's nesting (destination.uuid, destination.server.uuid) is not yet
            // confirmed against a live v4.7 instance; whatever is absent stays null rather than being
            // filled from a server list, which would be a guess on any multi-server instance.
            string? destinationUuid = null;
            string? serverUuid = null;
            if (root.TryGetProperty("destination", out var destination) && destination.ValueKind == JsonValueKind.Object)
            {
                destinationUuid = ReadString(destination, "uuid");
                if (destination.TryGetProperty("server", out var server) && server.ValueKind == JsonValueKind.Object)
                {
                    serverUuid = ReadString(server, "uuid");
                }
            }

            return new LiveApplicationPayload(
                SplitDomains(ReadString(root, "fqdn")),
                FirstPort(ReadString(root, "ports_exposes")),
                ReadInt(root, "environment_id"),
                destinationUuid,
                serverUuid,
                // The flat id Coolify keeps beside the nested object; resolved against the server's destinations
                // when the nesting is absent (review of 6.2).
                ReadDestinationId(root));
        }

        /// <summary>
        /// Coolify stores every domain of an application in one comma-separated <c>fqdn</c>, the
        /// primary first — the sslip.io one it generated and any custom one alike. Each is kept, as a
        /// URL with a scheme and no trailing slash, in Coolify's order.
        /// </summary>
        private static IReadOnlyList<string> SplitDomains(string? fqdn)
        {
            if (string.IsNullOrWhiteSpace(fqdn))
            {
                return [];
            }

            var domains = new List<string>();
            foreach (var part in fqdn.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            {
                var url = NormalizeUrl(part)?.TrimEnd('/');
                if (!string.IsNullOrWhiteSpace(url) &&
                    !domains.Contains(url, StringComparer.OrdinalIgnoreCase))
                {
                    domains.Add(url);
                }
            }

            return domains;
        }

        /// <summary><c>ports_exposes</c> is a comma-separated list ("8080,9000"); the first is the one Coolify routes to.</summary>
        private static int? FirstPort(string? portsExposes)
        {
            if (string.IsNullOrWhiteSpace(portsExposes))
            {
                return null;
            }

            var first = portsExposes.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .FirstOrDefault();
            return int.TryParse(first, NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port is > 0 and <= 65535
                ? port
                : null;
        }

        internal static string? ReadString(JsonElement element, string name) =>
            element.TryGetProperty(name, out var value)
                ? value.ValueKind switch
                {
                    JsonValueKind.String => value.GetString(),
                    JsonValueKind.Number => value.GetRawText(),
                    _ => null
                }
                : null;

        /// <summary>The app's <c>destination_id</c>, or the nested <c>destination.id</c>; null when neither is sent.</summary>
        internal static long? ReadDestinationId(JsonElement root) =>
            ReadInt(root, "destination_id") ??
            (root.TryGetProperty("destination", out var destination) && destination.ValueKind == JsonValueKind.Object
                ? ReadInt(destination, "id")
                : null);

        internal static int? ReadInt(JsonElement element, string name)
        {
            if (!element.TryGetProperty(name, out var value))
            {
                return null;
            }

            if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number))
            {
                return number;
            }

            return value.ValueKind == JsonValueKind.String &&
                   int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                ? parsed
                : null;
        }
    }
}
