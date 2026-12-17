using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using DeployAI.Core.Exceptions;
using DeployAI.Core.Providers;
using Microsoft.Extensions.Logging;

namespace DeployAI.Providers.Coolify;

public sealed partial class CoolifyProvider
    : IProviderApplicationConfigSync,
        IComposeDomainAssignment,
        IServerAddressProvider,
        IApplicationDomainAssignment
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> ProjectNameGates = new(StringComparer.Ordinal);

    public async Task UpdateApplicationConfigAsync(
        ProviderCredentials credentials,
        string providerProjectId,
        UpdateProviderApplicationConfigRequest request,
        CancellationToken cancellationToken)
    {
        var session = CoolifyApiSupport.ParseSession(credentials);
        var buildPack = CoolifySyncBuildPack.Resolve(request);

        var body = new Dictionary<string, object?>
        {
            ["build_pack"] = buildPack

            // custom_labels is deliberately not sent. It used to be set to a base64 empty array to
            // force Coolify to regenerate the Traefik labels it caches at first deploy, because a
            // build pack or port change otherwise had no effect on the live proxy. That cure was
            // worse: the proxy runs with --providers.docker.exposedbydefault=false, so a container
            // is routed only if it carries traefik.enable=true and its router labels, and writing an
            // empty set leaves it with none. Two applications deployed through this method were
            // reachable by nothing -- correct domain, correct port, container running, and Traefik
            // answering its own 404 -- while an application deployed before this method existed
            // still routed. Restarting and redeploying could not recover it, because the empty set
            // was reapplied every time.
            //
            // Leaving the field alone keeps Coolify's own label management, which every working
            // application on that instance already relies on. The stale-label problem this was
            // meant to solve is recorded in CLAUDE.md rather than traded for an unroutable app.
        };

        // Omitted rather than sent as null. A compose deployment has no single port to expose —
        // ResolveExposedPort says so by answering null — but the key was still written into the
        // body, and Coolify validates the field whenever it is present: "ports_exposes: The
        // ports_exposes should be a comma separated list of numbers." That rejected the whole
        // config sync, so the deploy failed before it started. Absent and null are different
        // requests, and only one of them means "leave this alone".
        var exposedPort = CoolifyApiSupport.ResolveExposedPort(buildPack, request.ExposedPort, request.Framework);
        if (!string.IsNullOrWhiteSpace(exposedPort))
        {
            body["ports_exposes"] = exposedPort;
        }

        // A compose app's base directory is the repository root, whatever the website half's root
        // directory says. Coolify resolves docker_compose_location relative to base_directory, and
        // DeployAI writes docker-compose.coolify.yml at the root — so sending the website's "client"
        // here made Coolify look for /client/docker-compose.coolify.yml and fail with "Docker
        // Compose file not found". Sent explicitly rather than omitted, because omitting leaves
        // whatever the application already had, which is exactly the wrong value.
        if (!string.IsNullOrWhiteSpace(request.ComposeFileLocation))
        {
            body["base_directory"] = "/";
        }
        else if (!string.IsNullOrWhiteSpace(request.BuildContextDirectory) &&
                 string.Equals(buildPack, CoolifyBuildPackValues.Dockerfile, StringComparison.OrdinalIgnoreCase))
        {
            // The directory a provisioner chose for DeployAt's Dockerfile build, ahead of the
            // configured root. A Next.js app at apps/web under a target configured at apps had its
            // base directory moved to /apps/web by the SSR provisioner and moved back to /apps here,
            // seconds later in the same deploy -- and /apps/Dockerfile does not exist. Only for a
            // Dockerfile build: the context belongs to that build, and an app put back on another
            // build pack builds from its root.
            body["base_directory"] = CoolifyApiSupport.NormalizeDirectoryPath(request.BuildContextDirectory);
        }
        else if (!string.IsNullOrWhiteSpace(request.RootDirectory))
        {
            body["base_directory"] = CoolifyApiSupport.NormalizeDirectoryPath(request.RootDirectory);
        }

        if (!string.IsNullOrWhiteSpace(request.ComposeFileLocation))
        {
            // Everything below describes a build Coolify is not running: compose builds its own
            // images from the Dockerfiles its services name. The create path has always known this
            // and omits the same set; this path sent the website half's output directory, build
            // command and install command to an application that has no single build at all.
            //
            // Audited as a group rather than fixed one at a time. build_pack, ports_exposes and
            // base_directory were each found by a separate failed deploy, and every one of them was
            // the same mistake: reading one half's fields off a target that stands for two.
            body["docker_compose_location"] = NormalizeComposeLocation(request.ComposeFileLocation);

            using var composeRequest = CreateRequest(HttpMethod.Patch, session, $"applications/{providerProjectId}");
            composeRequest.Content = JsonContent.Create(body);
            var composeResponse = await _httpClient.SendAsync(composeRequest, cancellationToken);
            await EnsureSuccessAsync(composeResponse, cancellationToken, "Could not update Coolify application config.");
            return;
        }

        // A Dockerfile build is the whole build: the image's own RUN and CMD lines install, build and
        // start it. These four describe a Nixpacks build Coolify is not running -- the same mistake
        // the compose branch above stopped making. A .NET server switched to DeployAt's Dockerfile
        // was still sent the Nixpacks `dotnet publish ... -o out` it was created with, and an SSR
        // site its `npm run build` and `.next`, on every deploy. Omitted rather than cleared, because
        // Coolify's deployment job reads the three commands only for Nixpacks and Railpack, so stale
        // ones are inert here. publish_directory is the exception: Coolify reads it whenever the
        // application's is_static setting is on, whatever the build pack (docs/research/coolify-api.md §7.16).
        var isDockerfileBuild = string.Equals(
            buildPack, CoolifyBuildPackValues.Dockerfile, StringComparison.OrdinalIgnoreCase);

        if (isDockerfileBuild)
        {
            // While is_static is on, Coolify wraps whatever image it built in nginx on port 80,
            // whatever the build pack, and nothing clears it -- not a build-pack change, not this
            // PATCH (docs/research/coolify-api.md §7.16). DeployAt sets it at creation for the static
            // pack, so an app created static and later moved onto a Dockerfile served nginx instead
            // of the app's own EXPOSE port. Sent on every Dockerfile sync, so an app already stuck
            // that way is repaired by its next deploy. Not sent for the other packs, whose own
            // is_static answer belongs to the create path.
            body["is_static"] = false;
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(request.OutputDirectory))
            {
                body["publish_directory"] = CoolifyApiSupport.NormalizeDirectoryPath(request.OutputDirectory);
            }

            if (!string.IsNullOrWhiteSpace(request.BuildCommand))
            {
                body["build_command"] = request.BuildCommand;
            }

            if (!string.IsNullOrWhiteSpace(request.InstallCommand))
            {
                body["install_command"] = DeployAI.Core.Deployments.Generation.NixpacksPythonInstall.Wrap(request.InstallCommand);
            }

            if (!string.IsNullOrWhiteSpace(request.StartCommand))
            {
                body["start_command"] = CoolifyCommandRules.ForCoolify(request.StartCommand);
            }
            else if (request.ClearStartCommand)
            {
                // Plan item 2.22: an explicit JSON null, because omitting the key is exactly what left
                // a stale 2.5 migration wrapper running after its app's start command disappeared.
                body["start_command"] = null;
            }
        }

        if (!string.IsNullOrWhiteSpace(request.DockerfilePath))
        {
            body["dockerfile_location"] = request.DockerfilePath;
        }

        // After the compose return on purpose: a compose deploy stops the old containers before
        // starting new ones and Coolify ignores this check for it, so writing one there gates nothing.
        CoolifyApiSupport.ApplyHealthCheck(body, request.HealthCheck);

        // Plan item 6.3, on every deploy rather than only at creation, so an app made before the limits
        // existed is held to them from its next deploy. After the compose return: compose services take
        // their limits from the compose file, so these fields would read as applied and change nothing.
        CoolifyApiSupport.ApplyContainerLimits(body, session);

        using var patchRequest = CreateRequest(HttpMethod.Patch, session, $"applications/{providerProjectId}");
        patchRequest.Content = JsonContent.Create(body);
        var response = await _httpClient.SendAsync(patchRequest, cancellationToken);
        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            throw new DeployAIException(
                "coolify_api_error",
                CoolifyApiSupport.ParseErrorMessage(responseBody)
                    ?? $"Could not update Coolify application config ({(int)response.StatusCode}).");
        }
    }

    public async Task<ProviderProject> CreateProjectAsync(
        ProviderCredentials credentials,
        CreateProviderProjectRequest request,
        CancellationToken cancellationToken) =>
        (await CreateOrReuseApplicationAsync(
            CoolifyApiSupport.ParseSession(credentials), request, cancellationToken)).Project;

    /// <summary>
    /// The create behind <see cref="CreateProjectAsync"/>, also saying whether an existing
    /// application was reused and where the application lives — the reconciler reports a reuse as
    /// Unchanged and records the placement without a second project walk.
    /// </summary>
    private async Task<CreatedApplication> CreateOrReuseApplicationAsync(
        CoolifyApiSupport.CoolifySession session,
        CreateProviderProjectRequest request,
        CancellationToken cancellationToken,
        bool strictReuseCheck = false)
    {
        // The notes test app (2026-12-15): the app create failed after the Coolify project it was to go in
        // had been made, and the empty project stayed behind. A project this create made is removed again
        // when the create does not finish; one that was already there is never touched.
        var createdProject = new System.Runtime.CompilerServices.StrongBox<string?>();
        try
        {
            return await CreateOrReuseApplicationCoreAsync(session, request, cancellationToken, strictReuseCheck, createdProject);
        }
        catch (Exception) when (createdProject.Value is { } made)
        {
            await RemoveProjectWeMadeAsync(session, made);
            throw;
        }
    }

    private async Task RemoveProjectWeMadeAsync(CoolifyApiSupport.CoolifySession session, string projectUuid)
    {
        try
        {
            // Only an empty project. The site and API share the project one of them made: when the API has
            // landed in it and the site then fails, removing the project would take the API with it.
            // Could-not-look counts as not empty.
            if (await ProjectIsEmptyAsync(session, projectUuid) != true)
            {
                _logger.LogInformation(
                    "Left Coolify project {Project} after a failed app create: it is not empty, or could not be checked.", projectUuid);
                return;
            }

            // Not the caller's token: the create was cancelled or failed, and this cleanup must still run.
            using var request = CreateRequest(HttpMethod.Delete, session, $"projects/{Uri.EscapeDataString(projectUuid)}");
            using var response = await _httpClient.SendAsync(request, CancellationToken.None);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning(
                    "Could not remove Coolify project {Project} after its app create failed ({Status}); it may be left empty.",
                    projectUuid, (int)response.StatusCode);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not remove Coolify project {Project} after its app create failed; it may be left empty.", projectUuid);
        }
    }

    /// <summary>True when nothing lives in the project, false when something does, null when it could not be read.</summary>
    private async Task<bool?> ProjectIsEmptyAsync(CoolifyApiSupport.CoolifySession session, string projectUuid)
    {
        List<CoolifyEnvironmentOption>? environments;
        using (var request = CreateRequest(HttpMethod.Get, session, $"projects/{Uri.EscapeDataString(projectUuid)}/environments"))
        {
            using var response = await _httpClient.SendAsync(request, CancellationToken.None);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            environments = await response.Content.ReadFromJsonAsync<List<CoolifyEnvironmentOption>>(CancellationToken.None);
        }

        if (environments is null || environments.Any(e => e.Id is null))
        {
            return null;
        }

        var ids = environments.Select(e => e.Id!.Value).ToHashSet();
        foreach (var (collection, _) in ResourceCollections)
        {
            var listed = await ListJsonArrayAsync(session, collection, collection, CancellationToken.None);
            if (listed.Any(element => ReadInt(element, "environment_id") is { } id && ids.Contains(id)))
            {
                return false;
            }
        }

        return true;
    }

    private async Task<CreatedApplication> CreateOrReuseApplicationCoreAsync(
        CoolifyApiSupport.CoolifySession session,
        CreateProviderProjectRequest request,
        CancellationToken cancellationToken,
        bool strictReuseCheck,
        System.Runtime.CompilerServices.StrongBox<string?> createdProject)
    {
        // Decided first: a create on DeployAt's servers with nowhere private to go is refused before it
        // can make a Coolify project for nothing (plan item 6.2).
        var destinationUuid = session.DestinationFor(request.CoolifyDestinationUuid, isDatabase: false);
        var serverUuid = await ResolveServerUuidAsync(session, request, cancellationToken);
        // Also before the project: a server with several networks and no default is refused with nothing made.
        destinationUuid ??= session.Shared ? null : await DefaultDestinationAsync(session, serverUuid, cancellationToken);
        var projectUuid = await ResolveProjectUuidAsync(session, request, cancellationToken, createdProject);
        var environment = await ResolveEnvironmentAsync(session, projectUuid, request, cancellationToken);

        // Creating is not idempotent on Coolify: the same name and repository can be created over
        // and over, each time as a separate application with its own domain. Re-running the wizard,
        // or retrying after a failure part-way through, would leave copies behind — so an existing
        // application for this name and repository is reused instead.
        var existing = await FindExistingApplicationAsync(session, request, environment, strictReuseCheck, cancellationToken);
        if (existing is not null)
        {
            _logger.LogInformation(
                "Reusing existing Coolify application {Uuid} for {Name}; creating another would duplicate it.",
                existing.Id,
                request.Name);
            return new CreatedApplication(existing, Reused: true, projectUuid, environment.Uuid);
        }

        var buildPack = CoolifyApiSupport.ResolveBuildPack(request);
        var gitRepository = CoolifyApiSupport.NormalizeGitHubRepoUrl(request.GitHubRepoFullName);
        var gitBranch = string.IsNullOrWhiteSpace(request.GitBranch) ? "main" : request.GitBranch.Trim();

        var isCompose = CoolifyApiSupport.IsComposeBuildPack(buildPack);

        var body = new Dictionary<string, object?>
        {
            ["project_uuid"] = projectUuid,
            ["server_uuid"] = serverUuid,
            ["environment_name"] = environment.Name,
            ["environment_uuid"] = environment.Uuid,
            ["git_repository"] = gitRepository,
            ["git_branch"] = gitBranch,
            ["build_pack"] = buildPack,
            ["name"] = request.Name.Trim(),
            // Deliberately deferred: the domain must be attached and read back before env vars
            // are written, because values like the public site URL *are* the final domain.
            ["instant_deploy"] = false
        };

        var exposedPort = CoolifyApiSupport.ResolveExposedPort(buildPack, request);
        if (exposedPort is not null)
        {
            body["ports_exposes"] = exposedPort;
        }

        // A caller-supplied domain replaces the autogenerated sslip.io hostname. Asking for
        // both makes Coolify generate one and then immediately overwrite it. A domainless app (a
        // worker) asks for neither: a generated hostname would route the internet at a port
        // nothing listens on.
        if (!request.WithoutDomain && string.IsNullOrWhiteSpace(request.CustomDomain))
        {
            body["autogenerate_domain"] = true;
        }

        if (destinationUuid is not null)
        {
            body["destination_uuid"] = destinationUuid;
        }

        if (isCompose)
        {
            body["docker_compose_location"] = NormalizeComposeLocation(request.ComposeFileLocation);
            // docker_compose_raw is not accepted on create ("This field is not allowed") — only
            // on the update. The domain PATCH below supplies it so per-service domains can be set
            // before the first deploy has had a chance to populate it.
        }

        // Follows the project's own setting rather than being forced on. Hardcoding it to true
        // both overrode a user who had deliberately turned auto-deploy off, and made every publish
        // build the same commit twice: DeployAI writes generated files (Dockerfile, compose) into
        // the repository mid-publish, and Coolify's webhook then started a build for that commit
        // alongside the deploy DeployAI was already running for it. One observed publish produced
        // three concurrent builds of one website -- 6m19s, 11m10s and 11m17s -- for a Next.js app
        // that compiles in 16 seconds, because the duplicates contended for the same machine.
        body["is_auto_deploy_enabled"] = request.AutoDeployEnabled;

        if (!string.IsNullOrWhiteSpace(request.RootDirectory) && !isCompose)
        {
            // Rooted at the repository, like docker_compose_location: a bare relative path is
            // rejected with "The base directory field format is invalid".
            body["base_directory"] = $"/{request.RootDirectory.Trim().Replace('\\', '/').TrimStart('/')}";
        }

        // publish_directory / is_static only apply to the static build pack. An SSR framework
        // (Next, Nuxt…) also reports an output directory (.next), but it builds with Nixpacks
        // and runs a Node server — sending publish_directory then fails Coolify validation
        // ("publish directory field format is invalid") and would be wrong even if accepted.
        if (!string.IsNullOrWhiteSpace(request.OutputDirectory) &&
            string.Equals(buildPack, CoolifyBuildPackValues.Static, StringComparison.OrdinalIgnoreCase))
        {
            body["publish_directory"] = CoolifyApiSupport.NormalizeDirectoryPath(request.OutputDirectory);
            body["is_static"] = true;
        }

        if (!isCompose)
        {
            if (!string.IsNullOrWhiteSpace(request.BuildCommand))
            {
                body["build_command"] = request.BuildCommand;
            }

            if (!string.IsNullOrWhiteSpace(request.InstallCommand))
            {
                body["install_command"] = DeployAI.Core.Deployments.Generation.NixpacksPythonInstall.Wrap(request.InstallCommand);
            }

            if (!string.IsNullOrWhiteSpace(request.StartCommand))
            {
                body["start_command"] = CoolifyCommandRules.ForCoolify(request.StartCommand);
            }

            if (!string.IsNullOrWhiteSpace(request.DockerfilePath))
            {
                body["dockerfile_location"] = request.DockerfilePath;
            }

            // Plan item 6.3: on DeployAt's own servers only. Every deploy's config sync sends them again.
            CoolifyApiSupport.ApplyContainerLimits(body, session);
        }

        // Plan item 6.4: on DeployAt's shared Coolify only; a no-op on a Coolify the user connected.
        await AddBuildNetworkIsolationToCreateAsync(session, body, cancellationToken);

        // Compose apps are created through the same git-backed endpoints as any other; the
        // build pack is what makes them compose. Coolify has no /applications/dockercompose
        // route — verified against a live v4.1.2 instance, which 404s it while answering the
        // routes below.
        string createPath;
        if (request.IsPrivateRepository)
        {
            var githubAppUuid = await ResolveGithubAppUuidAsync(session, request, cancellationToken);
            body["github_app_uuid"] = githubAppUuid;
            createPath = "applications/private-github-app";
        }
        else
        {
            createPath = "applications/public";
        }

        using var createRequest = CreateRequest(HttpMethod.Post, session, createPath);
        createRequest.Content = JsonContent.Create(body);
        var response = await _httpClient.SendAsync(createRequest, cancellationToken);
        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            throw new DeployAIException(
                "coolify_api_error",
                CoolifyApiSupport.ParseErrorMessage(responseBody)
                    ?? $"Could not create Coolify application ({(int)response.StatusCode}).");
        }

        var created = await response.Content.ReadFromJsonAsync<CoolifyCreateApplicationResponse>(cancellationToken)
            ?? throw new InvalidOperationException("Coolify returned an empty application response.");

        if (string.IsNullOrWhiteSpace(created.Uuid))
        {
            throw new DeployAIException(
                "coolify_api_error",
                "Coolify did not return an application id.");
        }

        // A compose app's domain can only be attached after its first deploy has populated
        // docker_compose_raw — Coolify rejects docker_compose_domains before then, and the raw
        // field is not settable through the API. So the domain is deferred to a post-deploy step
        // (see AssignComposeDomainAsync). A single-app (fqdn) domain has no such dependency.
        if (!request.WithoutDomain && !string.IsNullOrWhiteSpace(request.CustomDomain) && !isCompose)
        {
            await AssignDomainAsync(session, created.Uuid, request.CustomDomain!, request.DomainServiceName, isCompose: false, cancellationToken);
        }

        var application = await TryGetApplicationAsync(session, created.Uuid, cancellationToken);
        var project = new ProviderProject(
            created.Uuid,
            application?.Name ?? request.Name.Trim(),
            NormalizeUrl(application?.Fqdn),
            gitBranch);
        return new CreatedApplication(project, Reused: false, projectUuid, environment.Uuid);
    }

    private sealed record CreatedApplication(
        ProviderProject Project,
        bool Reused,
        string ProjectUuid,
        string EnvironmentUuid);

    /// <summary>
    /// Looks for an application that already represents this request — same name, same repository,
    /// same environment — so a repeated create reuses it rather than adding another copy. Matching
    /// on the environment as well as the name keeps deliberately separate staging and production
    /// apps distinct; they share a name but not an environment.
    /// </summary>
    private async Task<ProviderProject?> FindExistingApplicationAsync(
        CoolifyApiSupport.CoolifySession session,
        CreateProviderProjectRequest request,
        CoolifyEnvironmentOption environment,
        bool strict,
        CancellationToken cancellationToken)
    {
        using var listRequest = CreateRequest(HttpMethod.Get, session, "applications");
        var response = await _httpClient.SendAsync(listRequest, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            if (strict)
            {
                // A reconcile retried after a transient failure must not turn "could not look"
                // into "not found": the create would add a second copy of a worker that may exist.
                throw new DeployAIException(
                    "coolify_api_error",
                    $"Coolify answered {(int)response.StatusCode} when DeployAI checked for an existing copy of this application, so it did not create another.");
            }

            // Can't tell either way — fall through to create rather than block the deploy.
            return null;
        }

        var applications = await response.Content.ReadFromJsonAsync<List<CoolifyApplicationSummary>>(cancellationToken) ?? [];
        var desiredName = request.Name.Trim();
        var desiredRepository = CoolifyApiSupport.NormalizeGitHubRepoUrl(request.GitHubRepoFullName);

        var match = applications.FirstOrDefault(app =>
            !string.IsNullOrWhiteSpace(app.Uuid) &&
            string.Equals(app.Name, desiredName, StringComparison.OrdinalIgnoreCase) &&
            RepositoryMatches(app.GitRepository, desiredRepository) &&
            // On DeployAt's shared Coolify an unreported environment no longer matches anything: the same
            // name and repository there can be another tenant's app (plan item 6.1).
            session.MayReuseAcross(app.EnvironmentId, environment.Id));

        if (match is null)
        {
            return null;
        }

        return new ProviderProject(
            match.Uuid!,
            match.Name ?? desiredName,
            NormalizeUrl(match.Fqdn),
            string.IsNullOrWhiteSpace(match.GitBranch) ? request.GitBranch : match.GitBranch);
    }

    /// <summary>Coolify may store the remote with or without a .git suffix or scheme variations.</summary>
    private static bool RepositoryMatches(string? actual, string? desired)
    {
        if (string.IsNullOrWhiteSpace(actual) || string.IsNullOrWhiteSpace(desired))
        {
            return false;
        }

        // Down to owner/repo: Coolify stores a repository read through a GitHub App as plain owner/repo, and
        // comparing that with the https form never matched, so every retried create on DeployAt's servers or
        // for a private repository made another copy (the FastAPI test app, 2026-12-15).
        static string Strip(string value) => value
            .Trim()
            .TrimEnd('/')
            .Replace(".git", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace("git@github.com:", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace("https://github.com/", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace("http://github.com/", string.Empty, StringComparison.OrdinalIgnoreCase);

        return string.Equals(Strip(actual), Strip(desired), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Attaches a compose app's domain to its browser-facing service, after the first deploy has
    /// populated docker_compose_raw. Call this post-deploy, then redeploy for the route to take
    /// effect. Attaching it earlier fails — Coolify won't accept per-service domains until the
    /// compose file has been parsed, and there is no API to set the raw compose directly.
    /// </summary>
    /// <param name="domain">An explicit domain, or null to derive Coolify's own sslip.io
    /// convention from the application uuid and this connection's instance address. A compose
    /// app never gets a domain at creation (Coolify rejects it before the first deploy), so its
    /// top-level <c>fqdn</c> stays empty forever unless something assigns one — reading it back
    /// to decide what to assign here would be reading a field nothing ever writes.</param>
    /// <returns>The domain actually assigned, or null when none could be determined (no explicit
    /// domain and the instance isn't addressed by a raw IP) — nothing was attempted.</returns>
    public async Task<string?> AssignComposeDomainAsync(
        ProviderCredentials credentials,
        string applicationUuid,
        string? domain,
        string? serviceName,
        string? serverUuid,
        CancellationToken cancellationToken)
    {
        var session = CoolifyApiSupport.ParseSession(credentials);
        // The address is the one of the server the app runs on, not the instance's. Applyat, 2026-12-10:
        // deployed to hetzner-hel1-small (204.168.141.198) through an instance at 46.225.80.188, its
        // domain encoded the instance, and every request reached a proxy with no route for it.
        var resolvedDomain = domain;
        if (resolvedDomain is null
            && await TryGetServerAddressAsync(credentials, serverUuid, cancellationToken) is { } address)
        {
            resolvedDomain = $"http://{applicationUuid}.{address}.sslip.io";
        }
        if (string.IsNullOrWhiteSpace(resolvedDomain))
        {
            return null;
        }

        await AssignDomainAsync(session, applicationUuid, resolvedDomain, serviceName, isCompose: true, cancellationToken);
        return resolvedDomain;
    }

    /// <summary>
    /// Attaches a domain to an application that already exists, with the scheme the caller chose.
    /// </summary>
    /// <remarks>
    /// The scheme is the caller's decision because the scheme is the request for a certificate:
    /// <c>https://</c> makes Traefik start an ACME challenge immediately, and against a domain
    /// whose DNS does not point here yet that challenge fails and leaves a self-signed certificate
    /// serving. Nothing in this method may add or upgrade a scheme.
    /// </remarks>
    public Task AssignApplicationDomainAsync(
        ProviderCredentials credentials,
        string applicationUuid,
        string domain,
        string? serviceName,
        bool isCompose,
        CancellationToken cancellationToken) =>
        AssignDomainAsync(
            CoolifyApiSupport.ParseSession(credentials),
            applicationUuid,
            domain,
            serviceName,
            isCompose,
            cancellationToken);

    /// <summary>
    /// Reads back the domains an application holds, so an assignment that reported success without
    /// persisting is caught rather than believed.
    /// </summary>
    /// <remarks>
    /// Parses the response loosely on purpose. A compose app's domains live under a field whose
    /// exact shape has changed across Coolify versions, and a parser that guessed wrong would
    /// report a perfectly good assignment as missing — a worse failure than not checking. Anything
    /// it cannot read comes back as <see cref="AssignedDomainRead.Unavailable"/>, and the caller
    /// falls through to the certificate check, which is the real proof either way.
    /// </remarks>
    public async Task<AssignedDomainRead> ReadAssignedDomainsAsync(
        ProviderCredentials credentials,
        string applicationUuid,
        bool isCompose,
        CancellationToken cancellationToken)
    {
        var session = CoolifyApiSupport.ParseSession(credentials);

        try
        {
            using var request = CreateRequest(HttpMethod.Get, session, $"applications/{applicationUuid}");
            var response = await _httpClient.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return AssignedDomainRead.Unavailable;
            }

            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;

            if (!isCompose)
            {
                var fqdn = root.TryGetProperty("fqdn", out var value) ? value.GetString() : null;
                return string.IsNullOrWhiteSpace(fqdn)
                    ? new AssignedDomainRead(true, [])
                    : new AssignedDomainRead(true, [fqdn]);
            }

            foreach (var field in new[] { "docker_compose_domains", "parsedServiceDomains" })
            {
                if (root.TryGetProperty(field, out var element) &&
                    TryReadComposeDomains(element, out var domains))
                {
                    return new AssignedDomainRead(true, domains);
                }
            }

            return AssignedDomainRead.Unavailable;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(
                ex, "Could not read back the domains on Coolify application {Uuid}.", applicationUuid);
            return AssignedDomainRead.Unavailable;
        }
    }

    /// <summary>
    /// Pulls every <c>domain</c> out of a per-service domain map, which Coolify has returned both as
    /// an object and as a JSON string containing one.
    /// </summary>
    private static bool TryReadComposeDomains(JsonElement element, out IReadOnlyList<string> domains)
    {
        domains = [];

        try
        {
            var parsed = element;
            using var nested = element.ValueKind == JsonValueKind.String
                ? JsonDocument.Parse(element.GetString() ?? "{}")
                : null;
            if (nested is not null)
            {
                parsed = nested.RootElement;
            }

            if (parsed.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            var found = new List<string>();
            foreach (var service in parsed.EnumerateObject())
            {
                if (service.Value.ValueKind == JsonValueKind.Object &&
                    service.Value.TryGetProperty("domain", out var domain) &&
                    domain.GetString() is { Length: > 0 } value)
                {
                    found.Add(value);
                }
            }

            domains = found;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// The IPv4 address apps on this Coolify connection are reachable at — what an A record for a
    /// custom domain has to point at.
    /// </summary>
    /// <remarks>
    /// Prefers the server's own <c>ip</c>, and falls back to the instance URL's host only when the
    /// servers API cannot answer. The fallback is weaker on purpose: it is the address of the
    /// control plane, which is the address of the workload only because every instance DeployAI has
    /// deployed through runs both on one box. Returns null rather than picking one of several
    /// servers — sending a user to point DNS at the wrong host is worse than telling them we do not
    /// know which host to use.
    /// </remarks>
    public async Task<string?> TryGetServerAddressAsync(
        ProviderCredentials credentials,
        string? serverUuid,
        CancellationToken cancellationToken)
    {
        var session = CoolifyApiSupport.ParseSession(credentials);

        try
        {
            var servers = await ListCoolifyServersAsync(session, cancellationToken);
            var server = string.IsNullOrWhiteSpace(serverUuid)
                ? servers.Count == 1 ? servers[0] : null
                : servers.FirstOrDefault(candidate =>
                    string.Equals(candidate.Uuid, serverUuid, StringComparison.OrdinalIgnoreCase));

            // Not knowing which server is the answer when there is no single one to name. Falling back to
            // the instance here gave Applyat (2026-12-10) a domain on the wrong machine: the app ran on a
            // second server, and the instance's address reached a proxy that had no route for it.
            if (server is null)
            {
                return null;
            }

            // Only if it is an address someone else's DNS could actually point at. Coolify's own
            // localhost server reports host.docker.internal here, and it is the instance's own machine,
            // so the instance address below is the right answer for it.
            if (CoolifyApiSupport.TryReadPublicAddress(server.Ip) is { } publicAddress)
            {
                return publicAddress;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(
                ex, "Could not read the Coolify server address; falling back to the instance address.");
        }

        return CoolifyApiSupport.TryReadInstanceAddress(session.InstanceUrl);
    }

    /// <summary>
    /// Moves an existing application onto the Dockerfile build pack. Needed because Nixpacks
    /// cannot be given the app's environment at build time, so a framework that inlines values
    /// into its bundle builds the wrong configuration; switching an already-created app avoids
    /// recreating it and losing its domain. Returns false when Coolify rejects the change, so the
    /// caller can leave the existing build pack alone rather than deploy a half-configured app.
    /// </summary>
    public async Task<bool> ConfigureDockerfileBuildAsync(
        ProviderCredentials credentials,
        string applicationUuid,
        string baseDirectory,
        string dockerfileLocation,
        string? exposedPort,
        CancellationToken cancellationToken)
    {
        var session = CoolifyApiSupport.ParseSession(credentials);
        var body = new Dictionary<string, object?>
        {
            ["build_pack"] = CoolifyBuildPackValues.Dockerfile,
            // Both are rooted at the repository with a leading slash; a bare relative path is
            // rejected with "The base directory field format is invalid".
            ["base_directory"] = $"/{baseDirectory.Trim().Replace('\\', '/').Trim('/')}",
            ["dockerfile_location"] = $"/{dockerfileLocation.Trim().Replace('\\', '/').TrimStart('/')}"
        };

        if (!string.IsNullOrWhiteSpace(exposedPort))
        {
            body["ports_exposes"] = exposedPort.Trim();
        }

        using var request = CreateRequest(HttpMethod.Patch, session, $"applications/{applicationUuid}");
        request.Content = JsonContent.Create(body);
        var response = await _httpClient.SendAsync(request, cancellationToken);
        if (response.IsSuccessStatusCode)
        {
            return true;
        }

        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
        _logger.LogWarning(
            "Could not switch Coolify application {Uuid} to the Dockerfile build pack ({Status}): {Body}",
            applicationUuid,
            (int)response.StatusCode,
            responseBody[..Math.Min(300, responseBody.Length)]);
        return false;
    }

    /// <summary>
    /// Attaches the domain to the application, and for compose to a specific service. Without
    /// this, Traefik has no rule to route on and no certificate is issued — the deploy succeeds
    /// and the site is unreachable.
    /// </summary>
    private async Task AssignDomainAsync(
        CoolifyApiSupport.CoolifySession session,
        string applicationUuid,
        string customDomain,
        string? domainServiceName,
        bool isCompose,
        CancellationToken cancellationToken)
    {
        var domain = NormalizeUrl(customDomain)!;
        var body = new Dictionary<string, object?>();

        if (isCompose)
        {
            // Only docker_compose_domains: Coolify rejects a compose app that also carries a
            // top-level `domains`, because a compose resource routes per service rather than
            // as a whole.
            var serviceName = string.IsNullOrWhiteSpace(domainServiceName)
                ? "web"
                : domainServiceName.Trim();

            // Compose apps route per service: the domain belongs to the one service that faces
            // the browser, and everything else stays on the internal network. Coolify wants the
            // service named inside the entry as well as keyed by it — omitting `name` is
            // rejected with "docker_compose_domains.<service>.name field is required".
            body["docker_compose_domains"] = new Dictionary<string, object?>
            {
                [serviceName] = new { name = serviceName, domain }
            };
        }
        else
        {
            body["domains"] = domain;
            body["fqdn"] = domain;
        }

        using var patchRequest = CreateRequest(HttpMethod.Patch, session, $"applications/{applicationUuid}");
        patchRequest.Content = JsonContent.Create(body);
        var response = await _httpClient.SendAsync(patchRequest, cancellationToken);
        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            throw new DeployAIException(
                "coolify_domain_failed",
                CoolifyApiSupport.ParseErrorMessage(responseBody)
                    ?? $"Could not attach {domain} to the Coolify application ({(int)response.StatusCode}).");
        }
    }

    /// <summary>
    /// Coolify expects this rooted at the repository with a leading slash, and rejects a bare
    /// relative path with "The docker compose location field format is invalid" — verified
    /// against a live v4.1.2 instance.
    /// </summary>
    private static string NormalizeComposeLocation(string? location)
    {
        var trimmed = location?.Trim().Replace('\\', '/').TrimStart('/');
        return string.IsNullOrWhiteSpace(trimmed) ? "/docker-compose.yml" : $"/{trimmed}";
    }

    public async Task<IReadOnlyList<ProviderEnvVar>> ListEnvVarsAsync(
        ProviderCredentials credentials,
        string providerProjectId,
        CancellationToken cancellationToken)
    {
        var session = CoolifyApiSupport.ParseSession(credentials);
        var envs = await ListRawEnvVarsAsync(session, providerProjectId, cancellationToken);
        return envs
            // Production rows only. Coolify gives every production variable an is_preview twin with
            // the same key, and GET /envs returns both: read together, every key appeared twice, a
            // caller looking a key up by name could get the preview value, and delete-by-key could
            // delete the twin while the production container kept the value. Every caller of this
            // list asks about what the deployed app runs with, which is the production row.
            .Where(env => !string.IsNullOrWhiteSpace(env.Key) && env.IsPreview != true)
            .Select(env => new ProviderEnvVar(
                env.Uuid ?? env.Key!,
                env.Key!,
                env.IsShownOnce == true ? null : env.Value,
                "plain",
                [],
                env.IsShownOnce == true,
                IsBuildTime: env.IsBuildtime == true))
            .OrderBy(env => env.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Fetches the application's variables exactly as Coolify returns them: one entry per record,
    /// in Coolify's own order, duplicates and preview twins included. <see cref="ListEnvVarsAsync"/>
    /// keeps production rows and re-sorts for callers; reconciliation needs the raw order, because
    /// which record Coolify's bulk upsert writes to depends on it.
    /// </summary>
    private async Task<IReadOnlyList<CoolifyEnvironmentVariable>> ListRawEnvVarsAsync(
        CoolifyApiSupport.CoolifySession session,
        string providerProjectId,
        CancellationToken cancellationToken)
    {
        using var request = CreateRequest(HttpMethod.Get, session, $"applications/{providerProjectId}/envs");
        var response = await _httpClient.SendAsync(request, cancellationToken);
        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            throw new DeployAIException(
                "coolify_api_error",
                CoolifyApiSupport.ParseErrorMessage(responseBody)
                    ?? $"Could not list Coolify environment variables ({(int)response.StatusCode}).");
        }

        return JsonSerializer.Deserialize<List<CoolifyEnvironmentVariable>>(responseBody) ?? [];
    }

    /// <summary>
    /// Removes duplicate variable records from an application, keeping the first record for each
    /// key within its preview scope, and returns how many were deleted.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <see cref="UpsertEnvVarsAsync"/> stops new duplicates being created, but it cannot repair
    /// an application that already has them, and on such an application it makes the situation
    /// actively misleading: Coolify's bulk handler resolves a key with
    /// <c>-&gt;where('key', $key)-&gt;first()</c>, so it updates the first record and leaves every
    /// later one untouched. Those later records keep whatever value they were created with and
    /// silently stop tracking reality, while which one the container actually receives is not
    /// something DeployAI controls.
    /// </para>
    /// <para>
    /// Keeping the first record therefore is not a preference — it is the only choice consistent
    /// with where subsequent writes land. One live application was found holding 32 records for 16
    /// keys, and every stale Postgres copy pointed at a database that no longer existed on the
    /// instance at all.
    /// </para>
    /// <para>
    /// A duplicate is a second row with the same key <em>and</em> the same <c>is_preview</c>. Coolify
    /// creates an <c>is_preview=true</c> twin of every production variable, and its bulk upsert
    /// scopes the lookup to <c>is_preview</c>, so a production row and its twin are two records each
    /// write resolves separately. Grouping by key alone made this method delete whichever of the
    /// pair came back second — on every deploy, and when the twin was listed first, that was the
    /// production variable.
    /// </para>
    /// </remarks>
    public async Task<int> ReconcileDuplicateEnvVarsAsync(
        ProviderCredentials credentials,
        string providerProjectId,
        CancellationToken cancellationToken)
    {
        var session = CoolifyApiSupport.ParseSession(credentials);
        return await ReconcileDuplicateEnvVarsAsync(session, providerProjectId, cancellationToken);
    }

    private async Task<int> ReconcileDuplicateEnvVarsAsync(
        CoolifyApiSupport.CoolifySession session,
        string providerProjectId,
        CancellationToken cancellationToken)
    {
        var envs = await ListRawEnvVarsAsync(session, providerProjectId, cancellationToken);

        // Ordinal grouping: Coolify stores variables in Postgres, where `where('key', $key)` is
        // case-sensitive, so KEY and Key are two distinct records and neither shadows the other.
        // Grouping case-insensitively here would delete a record Coolify still resolves.
        //
        // Grouped per (key, is_preview): a preview twin is not a duplicate of its production row.
        var stale = envs
            .Where(env => !string.IsNullOrWhiteSpace(env.Key) && !string.IsNullOrWhiteSpace(env.Uuid))
            .GroupBy(env => (Key: env.Key!, IsPreview: env.IsPreview == true))
            .SelectMany(group => group.Skip(1))
            .ToList();

        foreach (var duplicate in stale)
        {
            await DeleteEnvVarAsync(session, providerProjectId, duplicate.Uuid!, cancellationToken);
        }

        return stale.Count;
    }

    public async Task<ProviderEnvVar> UpsertEnvVarAsync(
        ProviderCredentials credentials,
        string providerProjectId,
        UpsertProviderEnvVarRequest request,
        CancellationToken cancellationToken)
    {
        // Coolify's bulk endpoint resolves each entry by key server-side, updating when the key
        // exists and creating when it does not, in a single request.
        //
        // This used to list the app's env vars and then POST or PATCH based on what it saw. That
        // read-then-write was not atomic: two syncs running against the same application could
        // both observe a key as absent and both POST it, and Coolify's create endpoint does not
        // dedupe by key. The result was applications carrying two records per key -- including
        // two DATABASE_URLs pointing at different Postgres instances, where which one reached the
        // container was left to chance. Going through /envs/bulk removes the client-side window
        // entirely; see UpsertEnvVarsAsync for the batched form.
        var applied = await UpsertEnvVarsAsync(credentials, providerProjectId, [request], cancellationToken);
        return applied[0];
    }

    /// <summary>
    /// Applies every request in one <c>PATCH applications/{uuid}/envs/bulk</c> and returns one
    /// entry per request, in request order.
    /// </summary>
    /// <remarks>
    /// Two callers -- database linking and the cross-origin wiring -- used to loop
    /// <see cref="UpsertEnvVarAsync"/>, one PATCH per key on every deploy. A key may appear once:
    /// Coolify resolves each bulk entry by key (case-sensitively, in Postgres), so two entries for
    /// one key leave which value lands to the order the server happens to walk the array in.
    /// </remarks>
    public async Task<IReadOnlyList<ProviderEnvVar>> UpsertEnvVarsAsync(
        ProviderCredentials credentials,
        string providerProjectId,
        IReadOnlyList<UpsertProviderEnvVarRequest> requests,
        CancellationToken cancellationToken)
    {
        if (requests.Count == 0)
        {
            return [];
        }

        var repeated = requests
            .GroupBy(request => request.Key, StringComparer.Ordinal)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToList();
        if (repeated.Count > 0)
        {
            throw new ArgumentException(
                $"A Coolify env-var batch may set each key once; repeated: {string.Join(", ", repeated)}.",
                nameof(requests));
        }

        var session = CoolifyApiSupport.ParseSession(credentials);
        var applied = await UpsertEnvVarsAsync(session, providerProjectId, requests, cancellationToken);

        return requests
            .Select(request =>
            {
                // Matched within the scope that was written: the returned id is what a caller later
                // deletes by, and a response listing the preview twin first would otherwise aim
                // that at the twin.
                // Exact key first: a batch may carry KEY and Key as two records (Coolify is
                // case-sensitive), and a case-insensitive match would hand both the same id.
                var wrotePreview = IsPreviewWrite(request);
                var inScope = applied.Where(env => (env.IsPreview == true) == wrotePreview).ToList();
                var match = inScope.FirstOrDefault(env => string.Equals(env.Key, request.Key, StringComparison.Ordinal))
                    ?? inScope.FirstOrDefault(env =>
                        string.Equals(env.Key, request.Key, StringComparison.OrdinalIgnoreCase));

                return new ProviderEnvVar(
                    match?.Uuid ?? request.Key,
                    request.Key,
                    null,
                    request.Type,
                    request.Targets.ToList(),
                    match?.IsShownOnce == true);
            })
            .ToList();
    }

    /// <summary>
    /// Applies every supplied variable in one <c>PATCH /envs/bulk</c> call. Prefer this over
    /// calling <see cref="UpsertEnvVarAsync"/> in a loop: it is one round trip instead of N, and
    /// it keeps the whole set inside a single server-side upsert rather than interleaving with a
    /// concurrent sync partway through.
    /// </summary>
    private async Task<IReadOnlyList<CoolifyEnvironmentVariable>> UpsertEnvVarsAsync(
        CoolifyApiSupport.CoolifySession session,
        string providerProjectId,
        IReadOnlyList<UpsertProviderEnvVarRequest> requests,
        CancellationToken cancellationToken)
    {
        if (requests.Count == 0)
        {
            return [];
        }

        using var bulkRequest = CreateRequest(
            HttpMethod.Patch,
            session,
            $"applications/{providerProjectId}/envs/bulk");
        // Every flag must be sent explicitly on every entry. Coolify's bulk handler reads them as
        // `$item->get('is_literal') ?? false` and then assigns unconditionally, so omitting a flag
        // does not leave it alone -- it writes false. Sending only key/value would silently clear
        // is_literal (Coolify then interpolates $ and {} in the value, corrupting generated
        // passwords and keys), is_shown_once (secrets become readable) and is_multiline on every
        // variable this touches. is_runtime/is_buildtime are guarded by `has()` on Coolify's side,
        // but are sent for the same reason: so the wire payload states intent rather than relying
        // on a default.
        bulkRequest.Content = JsonContent.Create(new
        {
            data = requests
                .Select(BuildEnvVarPayload)
                .ToArray()
        });

        var response = await _httpClient.SendAsync(bulkRequest, cancellationToken);
        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            throw new DeployAIException(
                "coolify_api_error",
                CoolifyApiSupport.ParseErrorMessage(responseBody)
                    ?? $"Could not set Coolify environment variables ({(int)response.StatusCode}).");
        }

        // Coolify documents a 201 carrying the updated variables, but the body is advisory here --
        // the write already succeeded. Treat an unexpected shape as "applied, uuid unknown" rather
        // than failing a request that went through.
        try
        {
            return JsonSerializer.Deserialize<List<CoolifyEnvironmentVariable>>(responseBody) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>
    /// The Type and Targets on the request used to be accepted and silently dropped, so a
    /// secret landed in Coolify as a readable plain value and a build-time variable was never
    /// available to the image build.
    /// </summary>
    private static Dictionary<string, object?> BuildEnvVarPayload(UpsertProviderEnvVarRequest request)
    {
        var payload = new Dictionary<string, object?>
        {
            ["key"] = request.Key,
            ["value"] = request.Value,
            // Coolify interpolates unescaped values; literal keeps $ and {} intact, which
            // matters for generated keys and passwords. Both this and is_multiline are stated on
            // every payload rather than only when true: Coolify's bulk handler assigns them from
            // `?? false`, so an omitted flag is written as false rather than left alone.
            ["is_literal"] = true,
            ["is_multiline"] = request.Value.Contains('\n'),
            ["is_shown_once"] = ProviderEnvVarTypes.IsSecret(request.Type)
        };

        if (ProviderEnvVarTypes.IsBuildTime(request.Type))
        {
            // is_buildtime, not is_build_time: the latter is not a field Coolify accepts. The
            // single-env endpoint rejects unknown fields outright and the bulk endpoint drops them
            // in `only()`, so the misspelling meant build-time was never actually marked. Left
            // conditional because Coolify defaults it to true on create and guards it with `has()`
            // on update -- sending false for runtime-only variables would take away build access
            // they currently have.
            payload["is_buildtime"] = true;
        }

        // Stated on every entry, false included, so the write never depends on how Coolify
        // defaults an omitted scope: a production write that landed on the preview twin would
        // leave the container reading the old value.
        payload["is_preview"] = IsPreviewWrite(request);

        return payload;
    }

    private static bool IsPreviewWrite(UpsertProviderEnvVarRequest request) =>
        request.Targets.Any(target => string.Equals(target, "preview", StringComparison.OrdinalIgnoreCase));

    public async Task DeleteEnvVarAsync(
        ProviderCredentials credentials,
        string providerProjectId,
        string envVarId,
        CancellationToken cancellationToken)
    {
        var session = CoolifyApiSupport.ParseSession(credentials);
        await DeleteEnvVarAsync(session, providerProjectId, envVarId, cancellationToken);
    }

    private async Task DeleteEnvVarAsync(
        CoolifyApiSupport.CoolifySession session,
        string providerProjectId,
        string envVarId,
        CancellationToken cancellationToken)
    {
        using var request = CreateRequest(
            HttpMethod.Delete,
            session,
            $"applications/{providerProjectId}/envs/{envVarId}");
        var response = await _httpClient.SendAsync(request, cancellationToken);
        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            throw new DeployAIException(
                "coolify_api_error",
                CoolifyApiSupport.ParseErrorMessage(responseBody)
                    ?? $"Could not delete Coolify environment variable ({(int)response.StatusCode}).");
        }
    }

    public async Task DeleteProjectAsync(
        ProviderCredentials credentials,
        string providerProjectId,
        CancellationToken cancellationToken)
    {
        var session = CoolifyApiSupport.ParseSession(credentials);
        using var request = CreateRequest(
            HttpMethod.Delete,
            session,
            $"applications/{providerProjectId}{CoolifyApiSupport.ResourceCleanupQuery}");
        var response = await _httpClient.SendAsync(request, cancellationToken);
        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);

        // Already gone is the outcome we wanted. Treating it as an error makes a retried teardown
        // fail forever on the one resource that was actually cleaned up first time.
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return;
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new DeployAIException(
                "coolify_api_error",
                CoolifyApiSupport.ParseErrorMessage(responseBody)
                    ?? $"Could not delete Coolify application ({(int)response.StatusCode}).");
        }
    }

    /// <summary>Lists the projects, servers, and GitHub Apps visible on a Coolify connection, for the setup UI.</summary>
    public async Task<CoolifyInfrastructureSnapshot> ListInfrastructureAsync(
        ProviderCredentials credentials,
        CancellationToken cancellationToken)
    {
        var session = CoolifyApiSupport.ParseSession(credentials);
        var projects = await ListCoolifyProjectsAsync(session, cancellationToken);
        var servers = await ListCoolifyServersAsync(session, cancellationToken);
        var githubApps = await ListCoolifyGithubAppsAsync(session, cancellationToken);
        return new CoolifyInfrastructureSnapshot(
            projects.Select(MapInfrastructureResource).ToList(),
            servers.Select(MapInfrastructureResource).ToList(),
            githubApps.Select(MapInfrastructureResource).ToList());
    }

    /// <summary>
    /// The uuids of the Coolify GitHub Apps whose installation can read <paramref name="repositoryFullName"/>,
    /// or <c>null</c> when that could not be told for every app (an app with no numeric id, or a
    /// repository list Coolify would not give). Never throws for an unreadable answer.
    /// </summary>
    /// <remarks>
    /// Plan item 4.24: with several GitHub Apps the wizard asked which one every time, though usually only
    /// one installation can see the repository. Coolify's <c>GET /github-apps/{id}/repositories</c> takes
    /// the numeric id, not the uuid; its response shape (<c>{ repositories: [{ full_name }] }</c>) is from
    /// Coolify's source and unverified against a live instance. "Could not look" returns null, never an
    /// empty list, so a failed read cannot pass for "no app can read it".
    /// </remarks>
    public async Task<IReadOnlyList<string>?> ListGithubAppsThatCanReadAsync(
        ProviderCredentials credentials,
        string repositoryFullName,
        CancellationToken cancellationToken)
    {
        var session = CoolifyApiSupport.ParseSession(credentials);
        List<CoolifyGithubAppReference>? apps;
        try
        {
            using var listRequest = CreateRequest(HttpMethod.Get, session, "github-apps");
            using var listResponse = await _httpClient.SendAsync(listRequest, cancellationToken);
            if (!listResponse.IsSuccessStatusCode)
            {
                return null;
            }

            apps = await listResponse.Content.ReadFromJsonAsync<List<CoolifyGithubAppReference>>(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }

        var readable = new List<string>();
        foreach (var app in apps ?? [])
        {
            if (string.IsNullOrWhiteSpace(app.Uuid))
            {
                continue;
            }

            // Coolify's built-in "Public GitHub" entry (id 0, is_public) has no installation, so it can
            // never read a private repository, and Coolify answers 500 when asked for its list. Treating
            // that 500 as "could not look" hid the one private app that could read the repository
            // (2026-12-11, live).
            if (app.IsPublic == true || app.Id == 0)
            {
                continue;
            }

            if (app.Id is not { } id)
            {
                return null;
            }

            try
            {
                using var request = CreateRequest(HttpMethod.Get, session, $"github-apps/{id}/repositories");
                using var response = await _httpClient.SendAsync(request, cancellationToken);
                if (!response.IsSuccessStatusCode)
                {
                    return null;
                }

                var listing = await response.Content.ReadFromJsonAsync<CoolifyGithubAppRepositories>(cancellationToken);
                if (listing?.Repositories is not { } repositories)
                {
                    return null;
                }

                if (repositories.Any(repository => string.Equals(
                        repository.FullName, repositoryFullName, StringComparison.OrdinalIgnoreCase)))
                {
                    readable.Add(app.Uuid);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return null;
            }
        }

        return readable;
    }

    /// <summary>Lists the environments (e.g. production, staging) within a Coolify project.</summary>
    public async Task<IReadOnlyList<CoolifyInfrastructureResource>> ListProjectEnvironmentsAsync(
        ProviderCredentials credentials,
        string projectUuid,
        CancellationToken cancellationToken)
    {
        var session = CoolifyApiSupport.ParseSession(credentials);
        var environments = await ListCoolifyEnvironmentsAsync(session, projectUuid, cancellationToken);
        return environments
            .Select(env => new CoolifyInfrastructureResource(env.Uuid, env.Name))
            .ToList();
    }

    /// <summary>Resolves which Coolify project to create the application in: an explicit uuid if given; else a project with the given name, reused or created; else the only existing project; else, with several and none chosen, a <c>coolify_project_ambiguous</c> refusal; else, with none, a newly created one.</summary>
    private async Task<string> ResolveProjectUuidAsync(
        CoolifyApiSupport.CoolifySession session,
        CreateProviderProjectRequest request,
        CancellationToken cancellationToken,
        System.Runtime.CompilerServices.StrongBox<string?>? createdProject = null)
    {
        if (!string.IsNullOrWhiteSpace(request.CoolifyProjectUuid))
        {
            return request.CoolifyProjectUuid;
        }

        var projects = await ListCoolifyProjectsAsync(session, cancellationToken);

        // A name is an explicit choice, so it is honoured however many projects exist. Reuse by
        // name first: Coolify's POST /projects is not idempotent, and a wizard step retried after
        // a timeout must not leave two projects called the same thing.
        if (!string.IsNullOrWhiteSpace(request.CoolifyProjectName))
        {
            var wanted = request.CoolifyProjectName.Trim();
            // The wizard creates a site and its API at once, both naming the same new project; each read
            // the list before the other's create landed and made its own (2026-12-15). One at a time per
            // instance and name, the list re-read inside, so the second finds the first's project.
            var gate = ProjectNameGates.GetOrAdd(
                $"{session.InstanceUrl}|{wanted.ToLowerInvariant()}", _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync(cancellationToken);
            try
            {
                var current = await ListCoolifyProjectsAsync(session, cancellationToken);
                var existing = current.FirstOrDefault(project =>
                    string.Equals(project.Name, wanted, StringComparison.OrdinalIgnoreCase));
                if (existing is not null)
                {
                    return existing.Uuid;
                }

                var made = await CreateCoolifyProjectAsync(session, wanted, cancellationToken);
                if (createdProject is not null)
                {
                    createdProject.Value = made;
                }

                return made;
            }
            finally
            {
                gate.Release();
            }
        }

        if (projects.Count == 1)
        {
            return projects[0].Uuid;
        }

        // Taking [0] out of several was fine for a demo, wrong for the default production
        // target — it silently drops the app into whichever project Coolify happened to list
        // first. Make the caller choose instead. Creating one here without being asked would be
        // the same guess in a different form: the first deploy into a new Coolify project used to
        // be a manual step in Coolify's UI for exactly this reason.
        if (projects.Count > 1)
        {
            throw new DeployAIException(
                "coolify_project_ambiguous",
                "Your Coolify instance has more than one project. Pick which one to deploy into: " +
                string.Join(", ", projects.Select(project => project.Name)));
        }

        return await CreateCoolifyProjectAsync(session, request.Name.Trim(), cancellationToken);
    }

    private async Task<string> CreateCoolifyProjectAsync(
        CoolifyApiSupport.CoolifySession session,
        string name,
        CancellationToken cancellationToken)
    {
        using var createRequest = CreateRequest(HttpMethod.Post, session, "projects");
        createRequest.Content = JsonContent.Create(new { name });
        var response = await _httpClient.SendAsync(createRequest, cancellationToken);
        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new DeployAIException(
                "coolify_api_error",
                CoolifyApiSupport.ParseErrorMessage(responseBody)
                    ?? $"Could not create Coolify project ({(int)response.StatusCode}).");
        }

        var created = await response.Content.ReadFromJsonAsync<CoolifyUuidResponse>(cancellationToken);
        if (string.IsNullOrWhiteSpace(created?.Uuid))
        {
            throw new DeployAIException(
                "coolify_api_error",
                "Coolify did not return a project id.");
        }

        return created.Uuid;
    }

    /// <summary>Resolves which Coolify server to deploy to: an explicit uuid if given, else the first configured server. Throws if none exist.</summary>
    private async Task<string> ResolveServerUuidAsync(
        CoolifyApiSupport.CoolifySession session,
        CreateProviderProjectRequest request,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(request.CoolifyServerUuid))
        {
            return request.CoolifyServerUuid;
        }

        var servers = await ListCoolifyServersAsync(session, cancellationToken);
        if (servers.Count == 0)
        {
            throw new DeployAIException(
                "coolify_no_server",
                "No servers are configured in your Coolify instance. Add a server in Coolify first.");
        }

        if (servers.Count > 1)
        {
            throw new DeployAIException(
                "coolify_server_ambiguous",
                "Your Coolify instance has more than one server. Pick which one to deploy to: " +
                string.Join(", ", servers.Select(server => server.Name)));
        }

        return servers[0].Uuid;
    }

    /// <summary>Resolves which environment to deploy to: an explicit name/uuid if given and found, else "production" if it exists, else the first environment.</summary>
    private async Task<CoolifyEnvironmentOption> ResolveEnvironmentAsync(
        CoolifyApiSupport.CoolifySession session,
        string projectUuid,
        CreateProviderProjectRequest request,
        CancellationToken cancellationToken)
    {
        var environments = await ListCoolifyEnvironmentsAsync(session, projectUuid, cancellationToken);
        if (environments.Count == 0)
        {
            // A Coolify project with no environments used to dead-end here, and the only way out
            // was for someone to open Coolify and add one by hand -- the exact manual step this
            // product exists to remove. It happens for real: deleting a project's last environment
            // leaves the project itself behind, and Coolify's dashboard stops listing it, so the
            // state is easy to reach and hard to see.
            return await CreateEnvironmentAsync(
                session,
                projectUuid,
                string.IsNullOrWhiteSpace(request.CoolifyEnvironmentName)
                    ? "production"
                    : request.CoolifyEnvironmentName.Trim(),
                cancellationToken);
        }

        if (!string.IsNullOrWhiteSpace(request.CoolifyEnvironmentName))
        {
            var match = environments.FirstOrDefault(env =>
                string.Equals(env.Name, request.CoolifyEnvironmentName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(env.Uuid, request.CoolifyEnvironmentName, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                return match;
            }
        }

        return environments.FirstOrDefault(env =>
                   string.Equals(env.Name, "production", StringComparison.OrdinalIgnoreCase))
               ?? environments[0];
    }

    /// <summary>Resolves the Coolify GitHub App for a private repo: an explicit uuid if given, else the sole configured app. Throws if none or more than one exist and none was chosen.</summary>
    private async Task<string> ResolveGithubAppUuidAsync(
        CoolifyApiSupport.CoolifySession session,
        CreateProviderProjectRequest request,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(request.CoolifyGithubAppUuid))
        {
            return request.CoolifyGithubAppUuid;
        }

        var githubApps = await ListCoolifyGithubAppsAsync(session, cancellationToken);
        if (githubApps.Count == 0)
        {
            throw new DeployAIException(
                "coolify_no_github_app",
                "Private repositories require a GitHub App configured in Coolify. Set one up in Coolify → Sources → GitHub Apps.");
        }

        if (githubApps.Count > 1)
        {
            throw new DeployAIException(
                "coolify_github_app_required",
                "Choose which Coolify GitHub App to use for this private repository.");
        }

        return githubApps[0].Uuid;
    }

    private async Task<CoolifyApplication?> TryGetApplicationAsync(
        CoolifyApiSupport.CoolifySession session,
        string applicationUuid,
        CancellationToken cancellationToken)
    {
        using var request = CreateRequest(HttpMethod.Get, session, $"applications/{applicationUuid}");
        var response = await _httpClient.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        return await response.Content.ReadFromJsonAsync<CoolifyApplication>(cancellationToken);
    }

    private async Task<IReadOnlyList<CoolifyNamedResource>> ListCoolifyProjectsAsync(
        CoolifyApiSupport.CoolifySession session,
        CancellationToken cancellationToken)
    {
        using var request = CreateRequest(HttpMethod.Get, session, "projects");
        var response = await _httpClient.SendAsync(request, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken, "Could not list Coolify projects.");
        var projects = await response.Content.ReadFromJsonAsync<List<CoolifyNamedResource>>(cancellationToken) ?? [];
        return projects.Where(project => !string.IsNullOrWhiteSpace(project.Uuid)).ToList();
    }

    private async Task<IReadOnlyList<CoolifyNamedResource>> ListCoolifyServersAsync(
        CoolifyApiSupport.CoolifySession session,
        CancellationToken cancellationToken)
    {
        using var request = CreateRequest(HttpMethod.Get, session, "servers");
        var response = await _httpClient.SendAsync(request, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken, "Could not list Coolify servers.");
        var servers = await response.Content.ReadFromJsonAsync<List<CoolifyNamedResource>>(cancellationToken) ?? [];
        return servers.Where(server => !string.IsNullOrWhiteSpace(server.Uuid)).ToList();
    }

    private async Task<IReadOnlyList<CoolifyNamedResource>> ListCoolifyGithubAppsAsync(
        CoolifyApiSupport.CoolifySession session,
        CancellationToken cancellationToken)
    {
        using var request = CreateRequest(HttpMethod.Get, session, "github-apps");
        var response = await _httpClient.SendAsync(request, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken, "Could not list Coolify GitHub apps.");
        var githubApps = await response.Content.ReadFromJsonAsync<List<CoolifyNamedResource>>(cancellationToken) ?? [];
        return githubApps.Where(app => !string.IsNullOrWhiteSpace(app.Uuid)).ToList();
    }

    /// <summary>
    /// Creates an environment in a Coolify project and returns it.
    /// </summary>
    /// <remarks>
    /// Coolify's create endpoint accepts <c>name</c> and nothing else -- any extra field is
    /// rejected with a 422 -- and answers with the uuid alone, so the name is carried over from
    /// the request rather than read back. A 409 means something created the same name in between
    /// the list and this call; that is the outcome we wanted, so re-read and use it instead of
    /// failing the deploy.
    /// </remarks>
    private async Task<CoolifyEnvironmentOption> CreateEnvironmentAsync(
        CoolifyApiSupport.CoolifySession session,
        string projectUuid,
        string environmentName,
        CancellationToken cancellationToken)
    {
        using var request = CreateRequest(
            HttpMethod.Post,
            session,
            $"projects/{projectUuid}/environments");
        request.Content = JsonContent.Create(new { name = environmentName });

        var response = await _httpClient.SendAsync(request, cancellationToken);

        if (response.StatusCode == HttpStatusCode.Conflict)
        {
            var existing = await ListCoolifyEnvironmentsAsync(session, projectUuid, cancellationToken);
            var match = existing.FirstOrDefault(env =>
                string.Equals(env.Name, environmentName, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                return match;
            }
        }

        await EnsureSuccessAsync(response, cancellationToken, "Could not create a Coolify environment.");

        var created = await response.Content.ReadFromJsonAsync<CoolifyUuidResponse>(cancellationToken);
        if (string.IsNullOrWhiteSpace(created?.Uuid))
        {
            throw new DeployAIException(
                "coolify_api_error",
                "Coolify did not return an environment id.");
        }

        return new CoolifyEnvironmentOption { Uuid = created.Uuid, Name = environmentName };
    }

    private async Task<IReadOnlyList<CoolifyEnvironmentOption>> ListCoolifyEnvironmentsAsync(
        CoolifyApiSupport.CoolifySession session,
        string projectUuid,
        CancellationToken cancellationToken)
    {
        using var request = CreateRequest(HttpMethod.Get, session, $"projects/{projectUuid}/environments");
        var response = await _httpClient.SendAsync(request, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken, "Could not list Coolify environments.");
        var environments = await response.Content.ReadFromJsonAsync<List<CoolifyEnvironmentOption>>(cancellationToken) ?? [];
        return environments
            .Where(env => !string.IsNullOrWhiteSpace(env.Uuid) && !string.IsNullOrWhiteSpace(env.Name))
            .ToList();
    }

    private static async Task EnsureSuccessAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken,
        string fallbackMessage)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var responseBody = await response.Content.ReadAsStringAsync(cancellationToken);
        throw new DeployAIException(
            "coolify_api_error",
            CoolifyApiSupport.ParseErrorMessage(responseBody) ?? fallbackMessage);
    }

    private static CoolifyInfrastructureResource MapInfrastructureResource(CoolifyNamedResource resource) =>
        new(
            resource.Uuid,
            string.IsNullOrWhiteSpace(resource.Name) ? resource.Uuid : resource.Name);

    private sealed class CoolifyCreateApplicationResponse
    {
        [JsonPropertyName("uuid")]
        public string? Uuid { get; set; }
    }

    private sealed class CoolifyUuidResponse
    {
        [JsonPropertyName("uuid")]
        public string? Uuid { get; set; }
    }

    private sealed class CoolifyEnvironmentVariable
    {
        [JsonPropertyName("uuid")]
        public string? Uuid { get; set; }

        [JsonPropertyName("key")]
        public string? Key { get; set; }

        [JsonPropertyName("value")]
        public string? Value { get; set; }

        [JsonPropertyName("is_shown_once")]
        public bool? IsShownOnce { get; set; }

        [JsonPropertyName("is_buildtime")]
        public bool? IsBuildtime { get; set; }

        /// <summary>
        /// True on the row a preview deployment receives. Coolify creates one of these for every
        /// production variable, with the same key and value, so a reader that ignores this flag
        /// sees every key twice.
        /// </summary>
        [JsonPropertyName("is_preview")]
        public bool? IsPreview { get; set; }
    }

    internal sealed class CoolifyNamedResource
    {
        [JsonPropertyName("uuid")]
        public string Uuid { get; set; } = string.Empty;

        [JsonPropertyName("name")]
        public string? Name { get; set; }

        /// <summary>
        /// Set on servers only. Coolify has always returned it and DeployAI has always dropped it,
        /// which is why the address a domain has to point at had to be inferred from the instance
        /// URL instead of read.
        /// </summary>
        [JsonPropertyName("ip")]
        public string? Ip { get; set; }
    }

    /// <summary>A GitHub App as listed by Coolify, with the numeric id its repositories endpoint takes.</summary>
    private sealed class CoolifyGithubAppReference
    {
        [JsonPropertyName("uuid")]
        public string? Uuid { get; set; }

        /// <summary>Read loosely: a number, or a number sent as a string; anything else is no id.</summary>
        [JsonPropertyName("id")]
        public JsonElement RawId { get; set; }

        [JsonPropertyName("is_public")]
        public bool? IsPublic { get; set; }

        [JsonIgnore]
        public long? Id => RawId.ValueKind switch
        {
            JsonValueKind.Number when RawId.TryGetInt64(out var number) => number,
            JsonValueKind.String when long.TryParse(RawId.GetString(), out var parsed) => parsed,
            _ => null,
        };
    }

    private sealed class CoolifyGithubAppRepositories
    {
        [JsonPropertyName("repositories")]
        public List<CoolifyGithubAppRepository>? Repositories { get; set; }

        /// <summary>GitHub's own count, when Coolify passes it through; unverified that it does.</summary>
        [JsonPropertyName("total_count")]
        public int? TotalCount { get; set; }
    }

    private sealed class CoolifyGithubAppRepository
    {
        [JsonPropertyName("full_name")]
        public string? FullName { get; set; }
    }

    private sealed class CoolifyApplicationSummary
    {
        [JsonPropertyName("uuid")]
        public string? Uuid { get; set; }

        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("git_repository")]
        public string? GitRepository { get; set; }

        [JsonPropertyName("git_branch")]
        public string? GitBranch { get; set; }

        [JsonPropertyName("fqdn")]
        public string? Fqdn { get; set; }

        [JsonPropertyName("environment_id")]
        public int? EnvironmentId { get; set; }
    }

    private sealed class CoolifyEnvironmentOption
    {
        [JsonPropertyName("id")]
        public int? Id { get; set; }

        [JsonPropertyName("uuid")]
        public string Uuid { get; set; } = string.Empty;

        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;
    }

    // Coolify's GET /applications/{uuid} does not return project_uuid/server_uuid/environment_name
    // as flat fields — only a numeric environment_id and a destination. Resolving the app's
    // project + environment therefore means matching that environment_id against the environments
    // listed under each project.
    /// <summary>
    /// Finds the project and environment an environment id belongs to, also counting the projects
    /// whose environments could not be listed — so a miss can say whether it was "no project lists
    /// it" or "some projects could not be looked at" (the reconciler, and database placement until
    /// plan item 3.48, reported the second as the first).
    /// </summary>
    internal async Task<((string ProjectUuid, string EnvironmentName, string EnvironmentUuid)? Match, int UnreadProjects)>
        WalkProjectsForEnvironmentAsync(
            CoolifyApiSupport.CoolifySession session,
            int environmentId,
            CancellationToken cancellationToken)
    {
        var unread = 0;
        var projects = await ListCoolifyProjectsAsync(session, cancellationToken);
        foreach (var project in projects)
        {
            using var request = CreateRequest(HttpMethod.Get, session, $"projects/{project.Uuid}/environments");
            var response = await _httpClient.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                unread++;
                continue;
            }

            var environments = await response.Content.ReadFromJsonAsync<List<CoolifyEnvironmentOption>>(cancellationToken) ?? [];
            var match = environments.FirstOrDefault(env =>
                env.Id == environmentId && !string.IsNullOrWhiteSpace(env.Uuid) && !string.IsNullOrWhiteSpace(env.Name));
            if (match is not null)
            {
                return ((project.Uuid, match.Name, match.Uuid), unread);
            }
        }

        return (null, unread);
    }

    internal async Task<string?> ResolveSingleServerUuidAsync(
        CoolifyApiSupport.CoolifySession session,
        CancellationToken cancellationToken)
    {
        var servers = await ListCoolifyServersAsync(session, cancellationToken);
        return servers.Count == 1 ? servers[0].Uuid : null;
    }
}
