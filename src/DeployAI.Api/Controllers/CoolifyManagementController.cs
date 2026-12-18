using System.Globalization;
using DeployAI.Api.Services;
using DeployAI.Api.Services.Detection;
using DeployAI.Api.Services.Platform;
using DeployAI.Api.Services.Uploads;
using DeployAI.Core.Deployments;
using DeployAI.Core.Detection;
using DeployAI.Core.Exceptions;
using DeployAI.Core.Providers;
using DeployAI.Core.Security;
using DeployAI.Core.Uploads;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Providers.Coolify;
using DeployAI.Infrastructure.GitHub;
using DeployAI.Infrastructure.Adapters;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace DeployAI.Api.Controllers;

/// <summary>
/// Browses a connected Coolify instance's own resources (projects, servers, GitHub Apps,
/// environments) and creates new Coolify applications - the provider-specific setup steps a
/// Coolify deploy target needs that Vercel/Railway don't.
/// </summary>
[ApiController]
[Authorize]
[Route("api/credentials")]
public sealed class CoolifyManagementController : ControllerBase
{
    private readonly DeployAIDbContext _db;
    private readonly ICurrentUserService _currentUser;
    private readonly CoolifyProvider _coolifyProvider;
    private readonly IEncryptionService _encryption;
    private readonly IServerDockerfileProvisioner _serverDockerfileProvisioner;
    private readonly IDetectionService _detection;
    private readonly IProviderCredentialTokenService _tokens;
    private readonly IPlatformConnectionService _platform;
    /// <summary>The user's own reads of GitHub; null (tests that never create on DeployAt's servers) reads nothing.</summary>
    private readonly IGitHubService? _gitHub;
    /// <summary>Where a platform app goes (plan item 6.5); null (tests built before it) is the shared server.</summary>
    private readonly IPlatformPlacement? _placement;
    /// <summary>Each user's own network on DeployAt's servers (6.2); null (tests that never create there) makes none.</summary>
    private readonly IPlatformDestinationService? _destinations;
    /// <summary>Uploaded projects; null (tests that never upload) knows none.</summary>
    private readonly UploadRepository? _uploads;
    private readonly ILogger<CoolifyManagementController> _logger;

    public CoolifyManagementController(
        DeployAIDbContext db,
        ICurrentUserService currentUser,
        CoolifyProvider coolifyProvider,
        IEncryptionService encryption,
        IServerDockerfileProvisioner serverDockerfileProvisioner,
        IDetectionService detection,
        IProviderCredentialTokenService tokens,
        IPlatformConnectionService platform,
        ILogger<CoolifyManagementController> logger,
        IGitHubService? gitHub = null,
        IPlatformPlacement? placement = null,
        IPlatformDestinationService? destinations = null,
        UploadRepository? uploads = null)
    {
        _uploads = uploads;
        _gitHub = gitHub;
        _placement = placement;
        _destinations = destinations;
        _detection = detection;
        _tokens = tokens;
        _platform = platform;
        _logger = logger;
        _db = db;
        _currentUser = currentUser;
        _coolifyProvider = coolifyProvider;
        _encryption = encryption;
        _serverDockerfileProvisioner = serverDockerfileProvisioner;
    }

    /// <summary>
    /// Lists the projects, servers, and GitHub Apps visible on a Coolify connection, with the server and
    /// GitHub App a new app takes without asking (<c>defaultServerId</c>, <c>defaultGithubAppId</c>; null
    /// when the wizard has to ask).
    /// </summary>
    /// <param name="credentialId">A stored Coolify connection owned by the current user.</param>
    /// <param name="repository">The owner/name being deployed; lets a GitHub App be chosen when only one can read it.</param>
    [HttpGet("{credentialId:guid}/coolify/infrastructure")]
    public async Task<IActionResult> ListInfrastructure(
        Guid credentialId,
        [FromQuery] string? repository,
        CancellationToken cancellationToken)
    {
        var credential = await GetCoolifyCredentialAsync(credentialId, cancellationToken);
        var token = await _tokens.GetTokenAsync(credential, cancellationToken);
        var providerCredentials = new ProviderCredentials(token);
        var infrastructure = await _coolifyProvider.ListInfrastructureAsync(
            providerCredentials,
            cancellationToken);

        if (credential.IsPlatform)
        {
            // Plan item 6.1: on DeployAt's servers the server is fixed, and the projects listed are other
            // tenants' as much as this user's, so none are offered; the app gets a project of its own,
            // named for this user, at create. Plan item 6.5: the server is this user's own once it is ready.
            var placement = await PlacementAsync(credential.UserId, cancellationToken);
            var server = infrastructure.Servers.FirstOrDefault(s => s.Id == placement.ServerUuid);
            if (server is null)
            {
                // Offered anyway under a made-up entry, every create would then fail at Coolify. A server
                // that is not there is a misconfiguration, said to the operator and not papered over.
                _logger.LogWarning(placement.IsDedicated
                    ? "The dedicated server recorded for a user is not on DeployAt's own Coolify; its servers are not offered."
                    : "Platform__ServerUuid names no server on DeployAt's own Coolify; its servers are not offered.");
                throw new DeployAIException(PlatformErrorCodes.Unavailable, "DeployAt's servers are not available right now. Your app is safe; try again later.");
            }

            // Plan item 6.7: every platform app builds through DeployAt's one GitHub App, so there is no
            // app to pick (and the operator's other apps are not the user's to see). What the wizard needs
            // instead is whether that app can read this repository, and where to install it when not.
            // The operator's App is installed on other users' repositories too, so the answer is given only
            // for a repository the user's own token reads; otherwise true/false would say whether someone
            // else's private repository exists. Not readable gets the same null as "could not look", and
            // the create path refuses it with its own message.
            var access = UploadRepositoryName.IsUpload(repository)
                // Fetched from DeployAt, not GitHub: there is nothing to install and nothing to warn about.
                ? GithubAppRepositoryAccess.CanRead
                : string.IsNullOrWhiteSpace(repository)
                    || !await UserCanReadRepositoryAsync(repository, cancellationToken)
                ? GithubAppRepositoryAccess.Unknown
                : await _coolifyProvider.CanGithubAppReadAsync(
                    providerCredentials, _platform.GithubAppUuid, repository.Trim(), cancellationToken);

            return Ok(new
            {
                projects = Array.Empty<CoolifyInfrastructureResource>(),
                servers = new[] { server with { Name = PlatformConnectionService.ConnectionLabel } },
                githubApps = Array.Empty<CoolifyInfrastructureResource>(),
                defaultServerId = placement.ServerUuid,
                defaultGithubAppId = (string?)null,
                // true, false, or null for "could not look", which the wizard says rather than blocks on.
                githubAppInstalled = access switch
                {
                    GithubAppRepositoryAccess.CanRead => true,
                    GithubAppRepositoryAccess.CannotRead => (bool?)false,
                    _ => null,
                },
                githubAppInstallUrl = _platform.GithubAppInstallUrl,
            });
        }

        // Asked only when there is a choice to settle: one app needs no reading, and no repository
        // leaves nothing to read for.
        IReadOnlyList<string>? readable = null;
        if (infrastructure.GithubApps.Count > 1 && !string.IsNullOrWhiteSpace(repository) && !UploadRepositoryName.IsUpload(repository))
        {
            readable = await _coolifyProvider.ListGithubAppsThatCanReadAsync(
                providerCredentials, repository.Trim(), cancellationToken);
        }

        return Ok(new
        {
            projects = infrastructure.Projects,
            servers = infrastructure.Servers,
            githubApps = infrastructure.GithubApps,
            defaultServerId = CoolifyDefaultChoices.Server(
                infrastructure.Servers,
                credential.RememberedServerUuid ?? await ServerTheConnectionsAppsRunOnAsync(credential.Id, cancellationToken)),
            defaultGithubAppId = CoolifyDefaultChoices.GithubApp(
                infrastructure.GithubApps, readable, credential.RememberedGithubAppUuid)
        });
    }

    /// <summary>
    /// The one server every live app on this connection already runs on, or null when they span more
    /// than one or none recorded it. A connection set up before plan 4.24 had nothing remembered, so
    /// the wizard asked again for the server every one of its apps used (2026-12-11, live);
    /// remembering only on create reached no connection that already existed.
    /// </summary>
    private async Task<string?> ServerTheConnectionsAppsRunOnAsync(Guid credentialId, CancellationToken cancellationToken)
    {
        var servers = await _db.DeployTargets
            .Where(target => target.CredentialId == credentialId
                && target.RemovedAt == null
                && target.CoolifyServerUuid != null)
            .Select(target => target.CoolifyServerUuid!)
            .Distinct()
            .Take(2)
            .ToListAsync(cancellationToken);
        return servers.Count == 1 ? servers[0] : null;
    }

    /// <summary>
    /// Everything the Coolify instance runs — projects, environments, applications with their
    /// build pack, state and domains, databases — in one read. Answering that question used to
    /// mean opening every page in Coolify's UI by hand.
    /// </summary>
    /// <param name="credentialId">A stored Coolify connection owned by the current user.</param>
    [HttpGet("{credentialId:guid}/coolify/inventory")]
    public async Task<IActionResult> GetInventory(
        Guid credentialId,
        CancellationToken cancellationToken)
    {
        var credential = await GetCoolifyCredentialAsync(credentialId, cancellationToken);
        RefuseWholeInstanceRead(credential);
        var token = await _tokens.GetTokenAsync(credential, cancellationToken);
        var inventory = await _coolifyProvider.GetInventoryAsync(
            new ProviderCredentials(token),
            cancellationToken);

        return Ok(inventory);
    }

    /// <summary>Lists the environments (e.g. production, staging) within a Coolify project.</summary>
    /// <param name="credentialId">A stored Coolify connection owned by the current user.</param>
    /// <param name="projectUuid">The Coolify project's UUID.</param>
    [HttpGet("{credentialId:guid}/coolify/projects/{projectUuid}/environments")]
    public async Task<IActionResult> ListProjectEnvironments(
        Guid credentialId,
        string projectUuid,
        CancellationToken cancellationToken)
    {
        var credential = await GetCoolifyCredentialAsync(credentialId, cancellationToken);
        RefuseWholeInstanceRead(credential);
        var token = await _tokens.GetTokenAsync(credential, cancellationToken);
        var environments = await _coolifyProvider.ListProjectEnvironmentsAsync(
            new ProviderCredentials(token),
            projectUuid,
            cancellationToken);

        return Ok(new { environments });
    }

    /// <summary>
    /// Creates a new application on the target Coolify instance for a GitHub repo - this is the
    /// step that actually provisions the app on Coolify's side, separate from linking it into a
    /// DeployAI project (done afterward via <c>ProjectsController</c>).
    /// </summary>
    /// <param name="request">Repo, branch, build config, and the Coolify project/server/environment to create it in.</param>
    [HttpPost("coolify/projects")]
    public async Task<IActionResult> CreateCoolifyProject(
        [FromBody] CreateCoolifyProjectRequest request,
        CancellationToken cancellationToken)
    {
        var credential = await GetCoolifyCredentialAsync(request.CredentialId, cancellationToken);
        string? platformDestination = null;
        if (credential.IsPlatform)
        {
            await EnsureUserCanReadRepositoryAsync(request.GitHubRepoFullName, cancellationToken);
            (request, platformDestination) = await PlaceOnPlatformAsync(credential, request, cancellationToken);
        }

        // Read after placement: on DeployAt's servers the token carries the user's network, which
        // placement has just made sure of (plan item 6.2).
        var token = await _tokens.GetTokenAsync(credential, cancellationToken);
        // An uploaded project is cloned from DeployAt itself, so no GitHub App is involved on any server.
        var uploadSource = _uploads is not null && UploadRepositoryName.TryParse(request.GitHubRepoFullName, out var uploadId)
            ? await _uploads.GetFetchUrlAsync(uploadId, cancellationToken)
            : null;
        if (uploadSource is not null)
        {
            request = request with { IsPrivateRepository = false, CoolifyGithubAppUuid = null };
        }
        else if (credential.IsPlatform)
        {
            await EnsurePlatformGithubAppCanReadAsync(new ProviderCredentials(token), request.GitHubRepoFullName, cancellationToken);
        }

        if (string.IsNullOrWhiteSpace(request.Role))
        {
            // Inferred, a server with no service folder of its own was once bound to the repository's
            // only website (1.27). The current wizard always names the role; this says how often an
            // older client still does not, before the inference can be retired.
            _logger.LogInformation(
                "Coolify app for {Repository} was requested with no role (an older client); inferring {Role}.",
                request.GitHubRepoFullName, InferRole(request));
        }

        var build = new CreationBuild(
            request.RootDirectory,
            request.DockerfilePath,
            request.BuildPack,
            ExposedPort: null,
            request.OutputDirectory,
            request.InstallCommand,
            request.BuildCommand,
            request.StartCommand);
        CreationDetection detection;

        // Creation decides the build pack, base directory, Dockerfile and port once more, apart from the
        // config sync every deploy runs (D9) -- and it used to decide them from the wizard's request
        // alone. A repository whose own Dockerfile at apps/api/Dockerfile COPYs packages/shared was
        // created on the Nixpacks pack at /apps/api, which the wizard derived for want of a Dockerfile
        // path, so its first build failed before the sync could ever correct it. The detected unit is
        // what every deploy builds from, so creation builds from it too, and the request is what is
        // created whenever detection cannot answer -- never a second guess at the project. A named Dockerfile or compose file is the user's
        // own choice and is left alone.
        if (!string.IsNullOrWhiteSpace(request.ComposeFileLocation))
        {
            detection = Skipped("a compose application builds from its compose file");
        }
        else if (!string.IsNullOrWhiteSpace(request.DockerfilePath))
        {
            detection = Skipped($"the Dockerfile {request.DockerfilePath} was chosen");
        }
        else
        {
            (var detected, detection) = await BuildFromDetectionAsync(request, build, cancellationToken);
            build = detected ?? build;
            if (detection.UnitPath is null)
            {
                // The wizard does not show this reason yet; the log is where "could not look" stays
                // distinguishable from "looked and found nothing".
                _logger.LogInformation(
                    "Creating Coolify app for {Repository}@{Branch} from the wizard's request, not detection: {Reason}",
                    request.GitHubRepoFullName, request.GitBranch, detection.Reason);
            }
        }

        // Nixpacks can't build a .NET modular monolith (it runs `dotnet restore` where there is no
        // project, and ships an SDK older than net10.0), so a .NET unit gets a generated Dockerfile in
        // BuildFromDetectionAsync. With no unit there is none: the configured folders used to be handed
        // to a generator that guessed the project from them (plan item 1.41 retired that guess), so the
        // app is created exactly as the request asks and the first deploy says why it built that way.
        var project = await _coolifyProvider.CreateProjectAsync(
            new ProviderCredentials(token),
            new CreateProviderProjectRequest(
                request.Name,
                uploadSource ?? request.GitHubRepoFullName,
                request.Framework,
                build.RootDirectory,
                build.OutputDirectory,
                build.BuildCommand,
                build.InstallCommand,
                build.DockerfilePath,
                request.ServiceDirectory,
                build.StartCommand,
                request.GitBranch,
                request.IsPrivateRepository,
                CoolifyProjectUuid: request.CoolifyProjectUuid,
                CoolifyProjectName: request.CoolifyProjectName,
                CoolifyServerUuid: request.CoolifyServerUuid,
                CoolifyEnvironmentName: request.CoolifyEnvironmentName,
                CoolifyGithubAppUuid: request.CoolifyGithubAppUuid,
                CoolifyBuildPack: build.BuildPack,
                ComposeFileLocation: request.ComposeFileLocation,
                CustomDomain: request.CustomDomain,
                DomainServiceName: request.DomainServiceName,
                ExposedPort: build.ExposedPort,
                AutoDeployEnabled: request.AutoDeployEnabled,
                // The network on the server placement named, from the same read (review of 6.2/6.5).
                CoolifyDestinationUuid: platformDestination),
            cancellationToken);

        // Plan item 4.24: what the user picked for this app is the default for the next one on this
        // connection, so the question is asked once rather than per app. Written only after Coolify
        // accepted the app, so a refused choice is not remembered.
        if (credential.IsPlatform)
        {
            // Recorded before the wizard can name it anywhere else: binding, env vars, the compose domain.
            await _platform.RecordApplicationAsync(credential.UserId, project.Id, cancellationToken);
        }

        var remembered = false;
        // On DeployAt's servers nothing was chosen: the server and the GitHub App are the operator's.
        if (!credential.IsPlatform && !string.IsNullOrWhiteSpace(request.CoolifyServerUuid))
        {
            credential.RememberedServerUuid = request.CoolifyServerUuid.Trim();
            remembered = true;
        }

        if (!credential.IsPlatform && !string.IsNullOrWhiteSpace(request.CoolifyGithubAppUuid))
        {
            credential.RememberedGithubAppUuid = request.CoolifyGithubAppUuid.Trim();
            remembered = true;
        }

        if (remembered)
        {
            await _db.SaveChangesAsync(cancellationToken);
        }

        // `detection` lets the wizard store the unit the app was created from (detectionUnitPath);
        // `project` keeps the shape the current client reads.
        return Ok(new { project, detection });
    }

    /// <summary>
    /// Attaches a compose app's domain to its web service. Separate from creation because a
    /// compose domain can only be set after the first deploy has parsed the compose file;
    /// callers deploy once, then call this, then redeploy.
    /// </summary>
    [HttpPost("coolify/applications/{applicationUuid}/compose-domain")]
    public async Task<IActionResult> AssignComposeDomain(
        string applicationUuid,
        [FromBody] AssignComposeDomainRequest request,
        CancellationToken cancellationToken)
    {
        var credential = await GetCoolifyCredentialAsync(request.CredentialId, cancellationToken);
        await _platform.EnsureMayUseApplicationAsync(credential, applicationUuid, cancellationToken);
        var token = await _tokens.GetTokenAsync(credential, cancellationToken);

        await _coolifyProvider.AssignComposeDomainAsync(
            new ProviderCredentials(token),
            applicationUuid,
            request.Domain,
            request.ServiceName,
            serverUuid: null,
            cancellationToken);

        return Ok(new { assigned = true });
    }

    /// <summary>
    /// Deletes a Coolify application that DeployAI no longer tracks — the orphans left
    /// behind when a wizard re-run created a fresh app and repointed the project at it.
    /// Refuses anything that is still a deploy target of one of the user's projects, so
    /// the live app can never be swept up with the strays.
    /// </summary>
    [HttpDelete("coolify/applications/{applicationUuid}")]
    public async Task<IActionResult> DeleteOrphanApplication(
        string applicationUuid,
        [FromQuery] Guid credentialId,
        CancellationToken cancellationToken)
    {
        var credential = await GetCoolifyCredentialAsync(credentialId, cancellationToken);
        // On DeployAt's servers "not tracked by this user" includes every other tenant's app.
        await _platform.EnsureMayUseApplicationAsync(credential, applicationUuid, cancellationToken);

        var userId = _currentUser.UserId!.Value;
        var isTracked = await _db.DeployTargets
            .AnyAsync(
                t => t.Project.UserId == userId && t.ProviderProjectId == applicationUuid,
                cancellationToken);
        if (isTracked)
        {
            throw new DeployAIException(
                "target_in_use",
                "That application belongs to one of your apps. Remove the app in DeployAt instead of deleting it here.");
        }

        var token = await _tokens.GetTokenAsync(credential, cancellationToken);
        await _coolifyProvider.DeleteProjectAsync(
            new ProviderCredentials(token),
            applicationUuid,
            cancellationToken);

        return Ok(new { deleted = applicationUuid });
    }

    /// <summary>
    /// The build the detected unit asks for, or <c>null</c> with the reason the request is used as it
    /// came. Every answer here is one a deploy's config sync would also give (1.16 for a .NET unit, 1.22
    /// otherwise), so the app is created the way its first deploy will build it. Never throws for a
    /// repository it could not read.
    /// </summary>
    private async Task<(CreationBuild? Build, CreationDetection Detection)> BuildFromDetectionAsync(
        CreateCoolifyProjectRequest request,
        CreationBuild requested,
        CancellationToken cancellationToken)
    {
        var githubToken = await ResolveGitHubTokenAsync(cancellationToken);
        if (githubToken is null)
        {
            return (null, Skipped("DeployAt has no GitHub access to read the repository with"));
        }

        var repoParts = request.GitHubRepoFullName.Split(
            '/', 2, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (repoParts.Length != 2)
        {
            return (null, Skipped($"'{request.GitHubRepoFullName}' is not an owner/name pair"));
        }

        var (owner, repo) = (repoParts[0], repoParts[1]);
        ProjectDetection detected;
        try
        {
            detected = await _detection.DetectRepositoryAsync(githubToken, owner, repo, request.GitBranch, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Advisory, like every other consumer: a detection that fails costs the detected build,
            // never the creation. The exception's own text stays in the server log -- it can name
            // internal hosts and paths, and the response goes to the browser.
            _logger.LogWarning(ex, "Detection failed creating a Coolify app for {Owner}/{Repo}@{Branch}; using the wizard's request.",
                owner, repo, request.GitBranch);
            return (null, Skipped("detection failed while reading the repository"));
        }

        if (detected.Result is not { } result)
        {
            return (null, Skipped(detected.FailureReason ?? "the repository could not be read"));
        }

        var config = new DeployTargetConfig
        {
            Role = string.IsNullOrWhiteSpace(request.Role) ? InferRole(request) : request.Role.Trim(),
            RootDirectory = request.RootDirectory,
            ServiceDirectory = request.ServiceDirectory,
            OutputDirectory = requested.OutputDirectory,
            InstallCommand = requested.InstallCommand,
            BuildCommand = requested.BuildCommand,
            StartCommand = requested.StartCommand,
        };
        var (unit, unbound) = DetectionUnitBinding.Bind(config, result);
        if (unit is null)
        {
            return (null, Skipped(unbound ?? "detection found no app to create"));
        }

        if (DotnetUnitBuild.BuildsFromUnit(unit) && detected.Snapshot is { } snapshot)
        {
            string? declined = null;
            var provisioned = await _serverDockerfileProvisioner.EnsureDockerfileForUnitAsync(
                githubToken, owner, repo, request.GitBranch, unit, snapshot, cancellationToken,
                reason => declined = reason);
            if (provisioned is null)
            {
                return (null, Skipped(
                    $"DeployAt could not build {unit.ManifestPath} from the detected project ({declined ?? "no reason was given"})"));
            }

            return (requested with
            {
                RootDirectory = provisioned.BaseDirectory,
                DockerfilePath = provisioned.DockerfileLocation,
                BuildPack = null,
                ExposedPort = provisioned.ExposedPort.ToString(CultureInfo.InvariantCulture),
            }, Used(unit));
        }

        var unitBuild = CoolifyUnitBuild.From(unit, config, out var why, result.CommitSha);
        if (unitBuild is null)
        {
            return (null, Skipped(why ?? "detection could not decide how the app is built"));
        }

        if (string.Equals(unitBuild.BuildPack, CoolifyBuildPackValues.Dockerfile, StringComparison.Ordinal))
        {
            // The wizard derived its pack for want of a Dockerfile path -- Nixpacks or static -- so it
            // is not a choice against the user's Dockerfile, which only detection found. The path
            // selects the Dockerfile pack, as for the generated .NET Dockerfile.
            return (requested with
            {
                RootDirectory = unitBuild.BaseDirectory,
                DockerfilePath = unitBuild.DockerfileLocation,
                BuildPack = null,
                ExposedPort = unitBuild.ExposedPort,
            }, Used(unit));
        }

        // Static or Nixpacks. The wizard's explicit pack still wins at creation, as the create form of
        // ResolveBuildPack documents; the folder, the static output and any command the wizard left
        // blank come from the unit.
        // A website whose build inlines its settings (Vite, Next, Angular...) is moved onto DeployAt's
        // generated Dockerfile by its first deploy, and that image serves on SsrFrontendDockerfile's port.
        // Created on the static pack's 80 instead, Coolify saved proxy labels for 80 and kept them after
        // the move: the notes test app (2026-12-15) ran healthy on 3000 and answered 502 to every
        // visitor. Created on the port it will run on, there is no stale port to remember.
        var willRunOnDeployAtsDockerfile =
            string.Equals(config.Role, DeploymentPartRoles.Website, StringComparison.OrdinalIgnoreCase) &&
            SsrFrontendFrameworks.Inlines(request.Framework);

        return (requested with
        {
            ExposedPort = willRunOnDeployAtsDockerfile && string.IsNullOrWhiteSpace(requested.ExposedPort)
                ? SsrFrontendDockerfile.ContainerPort.ToString(CultureInfo.InvariantCulture)
                : requested.ExposedPort,
            BuildPack = string.IsNullOrWhiteSpace(requested.BuildPack) ? unitBuild.BuildPack : requested.BuildPack,
            RootDirectory = unitBuild.BaseDirectory,
            OutputDirectory = unitBuild.PublishDirectory ?? requested.OutputDirectory,
            InstallCommand = unitBuild.InstallCommand ?? requested.InstallCommand,
            BuildCommand = unitBuild.BuildCommand ?? requested.BuildCommand,
            StartCommand = unitBuild.StartCommand ?? requested.StartCommand,
        }, Used(unit));
    }

    /// <summary>
    /// The role a request that names none creates. The wizard sends <c>serviceDirectory</c> and
    /// <c>startCommand</c> for a server only, so either one present -- including a service directory of
    /// <c>""</c>, the repository root -- is a server, as is a .NET app.
    /// </summary>
    /// <remarks>
    /// The first version tested <c>IsNullOrWhiteSpace(ServiceDirectory)</c>, which read a server at the
    /// repository root as "no service folder". Bound as a website with root <c>""</c>, a Node server
    /// next to a <c>client/</c> website was created at <c>/client</c>, and its detection.unitPath named
    /// the website.
    /// </remarks>
    private static string InferRole(CreateCoolifyProjectRequest request) =>
        string.Equals(request.Framework, "dotnet", StringComparison.OrdinalIgnoreCase) ||
        request.ServiceDirectory is not null ||
        !string.IsNullOrWhiteSpace(request.StartCommand)
            ? DeploymentPartRoles.Server
            : DeploymentPartRoles.Website;

    private static CreationDetection Used(DeployableUnit unit) =>
        new(RepositoryPath.Normalize(unit.AppRoot) ?? unit.AppRoot, unit.Build.Builder.Value, null);

    private static CreationDetection Skipped(string reason) => new(null, null, reason);

    private async Task<string?> ResolveGitHubTokenAsync(CancellationToken cancellationToken)
    {
        var userId = _currentUser.UserId
            ?? throw new DeployAIException("unauthorized", "Sign in to continue.");
        var user = await _db.Users.FirstOrDefaultAsync(u => u.Id == userId, cancellationToken);
        if (user?.GitHubTokenEncrypted is not { Length: > 0 })
        {
            return null;
        }

        return _encryption.Decrypt(user.GitHubTokenEncrypted);
    }

    /// <summary>
    /// On DeployAt's servers the build reads the repository through the operator's GitHub App, which can
    /// read every repository it is installed on, so naming one was enough to build someone else's
    /// private code. The user's own GitHub token has to read it first; a repository it cannot read is
    /// "not found", and nothing is created.
    /// </summary>
    private async Task EnsureUserCanReadRepositoryAsync(string? repositoryFullName, CancellationToken cancellationToken)
    {
        if (!await UserCanReadRepositoryAsync(repositoryFullName, cancellationToken))
        {
            throw new DeployAIException(
                PlatformErrorCodes.RepositoryNotReadable,
                "We couldn't find that repository on your GitHub account. Check it is yours, or that you have access, and try again.");
        }
    }

    /// <summary>
    /// Whether the current user's own GitHub token reads <paramref name="repositoryFullName"/>; false for
    /// "could not look" too, since the operator's App reads it either way.
    /// </summary>
    private async Task<bool> UserCanReadRepositoryAsync(string? repositoryFullName, CancellationToken cancellationToken)
    {
        var parts = (repositoryFullName ?? string.Empty).Trim().Split('/', StringSplitOptions.RemoveEmptyEntries);
        var token = await ResolveGitHubTokenAsync(cancellationToken);
        GitHubRepo? repository = null;
        if (parts.Length == 2 && token is not null)
        {
            try
            {
                repository = _gitHub is null ? null : await _gitHub.GetRepositoryAsync(token, parts[0], parts[1], cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Could not look is not "may build": the operator's App would read it either way.
                _logger.LogWarning("Could not confirm the user can read {Repository} ({Error}).", repositoryFullName, ex.GetType().Name);
            }
        }

        return repository is not null;
    }

    /// <summary>
    /// Where an app on DeployAt's servers goes (plan item 6.1): the operator's fixed server whatever the
    /// client sent, and a Coolify project named for this user, or one of this user's own projects.
    /// </summary>
    private async Task<(CreateCoolifyProjectRequest Request, string? Destination)> PlaceOnPlatformAsync(
        ProviderCredential credential,
        CreateCoolifyProjectRequest request,
        CancellationToken cancellationToken)
    {
        // The user's own network (plan item 6.2, D-Q), checked on every create rather than only the first:
        // one deleted in Coolify since is made again before anything is placed on it. A failure here
        // refuses the create; the alternative is an app on the network every user shares. Placement is
        // read once, here, and the server and the network both come from that read: read twice, a
        // dedicated server that became ready in between named one server for the app and another for its
        // network (review of 6.2/6.5).
        var network = _destinations is null ? null : await _destinations.EnsureForNewAppAsync(credential, cancellationToken);
        var serverUuid = network?.ServerUuid ?? (await PlacementAsync(credential.UserId, cancellationToken)).ServerUuid;

        string? projectUuid = null;
        if (!string.IsNullOrWhiteSpace(request.CoolifyProjectUuid))
        {
            // Only a project one of this user's apps already lives in; any other uuid on the shared
            // Coolify is another tenant's.
            var wanted = request.CoolifyProjectUuid.Trim();
            var owned = await _db.DeployTargets.AnyAsync(
                t => t.CredentialId == credential.Id && t.CoolifyProjectUuid == wanted, cancellationToken);
            projectUuid = owned
                ? wanted
                : throw new DeployAIException(PlatformErrorCodes.NotFound, "We couldn't find that project on DeployAt's servers.");
        }

        var githubApp = _platform.GithubAppUuid;
        if (string.IsNullOrEmpty(githubApp))
        {
            // The status keeps the platform from being offered without one; a request that reaches here
            // anyway must not fall back to "the only app" on a Coolify the operator also uses.
            throw new DeployAIException(PlatformErrorCodes.Unavailable, "DeployAt's servers are not available right now. Your app is safe; try again later.");
        }

        return (request with
        {
            CoolifyServerUuid = serverUuid,
            CoolifyProjectUuid = projectUuid,
            CoolifyProjectName = projectUuid is null
                ? _platform.ScopedProjectName(credential.UserId, request.CoolifyProjectName, request.Name)
                : null,
            // Plan item 6.7: one source for every platform app, whatever the client sent. A public
            // repository builds through it too, so pushes reach DeployAt the same way for every app;
            // IsPrivateRepository only chooses Coolify's create endpoint.
            CoolifyGithubAppUuid = githubApp,
            IsPrivateRepository = true,
        }, network?.DestinationUuid);
    }

    /// <summary>
    /// The server a platform app goes on: the user's dedicated server once Coolify validated it (plan
    /// item 6.5), the shared one otherwise. Only new apps: an app already on the shared server stays
    /// there, because moving one is not built (docs/plan-progress.md, 6.5).
    /// </summary>
    private async Task<PlatformPlacement> PlacementAsync(Guid userId, CancellationToken cancellationToken) =>
        _placement is null
            ? new PlatformPlacement(_platform.ServerUuid, false)
            : await _placement.PlaceAsync(userId, cancellationToken);

    /// <summary>
    /// Refuses a platform create whose repository DeployAt's GitHub App is not installed on. Coolify
    /// accepts such an app and its first build fails at clone, in a log a non-technical user cannot act
    /// on; here the user is told to install the app. "Could not look" goes ahead, logged: Coolify's
    /// repository listing is unverified live, and blocking on it would stop every platform create.
    /// </summary>
    private async Task EnsurePlatformGithubAppCanReadAsync(
        ProviderCredentials operatorCredentials,
        string repositoryFullName,
        CancellationToken cancellationToken)
    {
        var access = await _coolifyProvider.CanGithubAppReadAsync(
            operatorCredentials, _platform.GithubAppUuid, repositoryFullName.Trim(), cancellationToken);
        if (access is GithubAppRepositoryAccess.CannotRead)
        {
            throw new DeployAIException(
                PlatformErrorCodes.GithubAppNotInstalled,
                $"DeployAt's GitHub App is not installed on {repositoryFullName.Trim()}, so DeployAt's servers can't fetch your code. " +
                "Install it on this repository, then try again.");
        }

        if (access is GithubAppRepositoryAccess.Unknown)
        {
            _logger.LogWarning(
                "Could not tell whether DeployAt's GitHub App can read {Repository}; creating it on DeployAt's servers anyway.",
                repositoryFullName);
        }
    }

    /// <summary>
    /// Inventory and environment listings read the whole Coolify. On DeployAt's servers that is every
    /// tenant's projects, apps and databases, so they are not offered there.
    /// </summary>
    private static void RefuseWholeInstanceRead(ProviderCredential credential)
    {
        if (credential.IsPlatform)
        {
            throw new DeployAIException(
                PlatformErrorCodes.NotSupported,
                "This view is for a Coolify you connected yourself; DeployAt's servers are managed for you.");
        }
    }

    private async Task<ProviderCredential> GetCoolifyCredentialAsync(Guid credentialId, CancellationToken cancellationToken)
    {
        var userId = _currentUser.UserId ?? throw new DeployAIException("unauthorized", "Sign in to continue.");
        var credential = await _db.ProviderCredentials
            .FirstOrDefaultAsync(c => c.Id == credentialId && c.UserId == userId, cancellationToken);

        if (credential is null)
        {
            throw new DeployAIException("not_found", "We couldn't find that connection.");
        }

        if (!string.Equals(credential.ProviderName, ProviderNameValues.Coolify, StringComparison.OrdinalIgnoreCase))
        {
            throw new DeployAIException("invalid_credential", "This connection is not a Coolify connection.");
        }

        return credential;
    }

    public sealed record CreateCoolifyProjectRequest(
        Guid CredentialId,
        string Name,
        string GitHubRepoFullName,
        string GitBranch,
        bool IsPrivateRepository,
        string? Framework,
        string? RootDirectory,
        string? OutputDirectory,
        string? BuildCommand,
        string? InstallCommand,
        string? DockerfilePath,
        string? ServiceDirectory,
        string? StartCommand,
        string? CoolifyProjectUuid,
        string? CoolifyServerUuid,
        string? CoolifyEnvironmentName,
        string? CoolifyGithubAppUuid,
        string? BuildPack,
        string? ComposeFileLocation = null,
        // A name creates (or reuses, by name) a Coolify project; a uuid picks an existing one.
        string? CoolifyProjectName = null,
        string? CustomDomain = null,
        string? DomainServiceName = null,
        bool AutoDeployEnabled = false,
        // website or server (DeploymentPartRoles), for binding the detected unit only. The wizard sends
        // it; when an older client does not, it is inferred (InferRole).
        string? Role = null);

    /// <summary>
    /// What detection contributed to a creation: the unit it built from and its builder, or <c>null</c>
    /// for both with the reason the wizard's request was used instead.
    /// </summary>
    public sealed record CreationDetection(string? UnitPath, Builder? Builder, string? Reason);

    /// <summary>What the create request sends Coolify about the build, before and after detection.</summary>
    private sealed record CreationBuild(
        string? RootDirectory,
        string? DockerfilePath,
        string? BuildPack,
        string? ExposedPort,
        string? OutputDirectory,
        string? InstallCommand,
        string? BuildCommand,
        string? StartCommand);

    public sealed record AssignComposeDomainRequest(
        Guid CredentialId,
        string Domain,
        string? ServiceName);
}
