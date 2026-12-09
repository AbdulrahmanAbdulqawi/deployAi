using System.Text.Json;
using DeployAI.Api.Services.Detection;
using DeployAI.Core.Deployments;
using DeployAI.Core.Detection;
using DeployAI.Core.Providers;
using DeployAI.Core.Security;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.Adapters;
using Microsoft.EntityFrameworkCore;

namespace DeployAI.Api.Services;

/// <summary>
/// Makes a server-rendered frontend on Coolify build from a DeployAI-generated Dockerfile instead
/// of Nixpacks.
/// <para>
/// Nixpacks builds receive only Coolify's own NIXPACKS_*/COOLIFY_* variables, never the
/// application's. Frameworks in this family compile public values into the bundle at build time —
/// Next.js inlines NEXT_PUBLIC_*, Vite inlines VITE_* — so the build bakes in the source's
/// fallback (usually a localhost URL) and the deployed site calls the developer's machine. Nothing
/// about that is visible in the build log or fixable by setting an environment variable.
/// </para>
/// <para>
/// This runs before the deploy so the switch applies to apps that already exist, keeping their
/// domain, rather than requiring the app to be recreated.
/// </para>
/// <para>
/// A Dockerfile the repository already has, and DeployAt did not write, is never replaced: the app
/// is switched to build from it instead, and the returned result says so for the deploy log.
/// </para>
/// </summary>
public interface ISsrWebsiteBuildProvisioner
{
    /// <returns>The Dockerfile build the application was switched to, or null when it was left on
    /// its current build pack.</returns>
    /// <param name="deployedCommitSha">The commit the deployment is pinned to. The app is read there
    /// (DD-1), since that is what Coolify builds; the Dockerfile is still written to
    /// <paramref name="branch"/>. Null reads at the branch head.</param>
    /// <param name="declined">Given the deploy-log line when no website unit is bound to the target, so
    /// no Dockerfile is generated and the site keeps its current build pack (plan item 1.41). Not
    /// called for a site whose configured framework inlines nothing, which never gets one anyway.</param>
    Task<ServerDockerfileResult?> EnsureAsync(
        Project project,
        DeployTarget websiteTarget,
        string branch,
        CancellationToken cancellationToken,
        string? deployedCommitSha = null,
        Action<string>? declined = null);
}

public sealed class SsrWebsiteBuildProvisioner : ISsrWebsiteBuildProvisioner
{
    private readonly DeployAIDbContext _db;
    private readonly IServerDockerfileProvisioner _dockerfileProvisioner;
    private readonly Providers.Coolify.CoolifyProvider _coolifyProvider;
    private readonly IProviderCredentialTokenService _tokens;
    private readonly IEncryptionService _encryption;
    private readonly IDetectionService _detection;
    private readonly ILogger<SsrWebsiteBuildProvisioner> _logger;

    public SsrWebsiteBuildProvisioner(
        DeployAIDbContext db,
        IServerDockerfileProvisioner dockerfileProvisioner,
        Providers.Coolify.CoolifyProvider coolifyProvider,
        IProviderCredentialTokenService tokens,
        IEncryptionService encryption,
        IDetectionService detection,
        ILogger<SsrWebsiteBuildProvisioner> logger)
    {
        _db = db;
        _dockerfileProvisioner = dockerfileProvisioner;
        _coolifyProvider = coolifyProvider;
        _tokens = tokens;
        _encryption = encryption;
        _detection = detection;
        _logger = logger;
    }

    public async Task<ServerDockerfileResult?> EnsureAsync(
        Project project,
        DeployTarget websiteTarget,
        string branch,
        CancellationToken cancellationToken,
        string? deployedCommitSha = null,
        Action<string>? declined = null)
    {
        var config = DeployTargetConfig.Parse(websiteTarget.ConfigJson);

        // A compose target is one application running several services, and the compose file — not
        // this generator — decides how each of them builds. Switching it to a Dockerfile build
        // replaces the whole deployment with an image of the client directory: the API and the
        // database named in the compose file are never built, and the plan the user accepted is
        // silently reduced to its frontend. The role says "website" because that is the half facing
        // the browser, which is exactly why matching on the role alone was not enough.
        if (config.IsComposeTarget)
        {
            _logger.LogInformation(
                "Website target {TargetId} deploys {ComposeFile}; leaving its build to the compose file.",
                websiteTarget.Id,
                config.ComposeFileLocation);
            return null;
        }

        var parts = project.GitHubRepoFullName.Split('/', 2, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2 || string.IsNullOrWhiteSpace(websiteTarget.ProviderProjectId))
        {
            return null;
        }

        // Plan item 1.17 (DD-2): where the app is and what it is come from the unit detection bound
        // this target to, at the commit Coolify builds. A job that already detected pays nothing; the
        // service memoises per (project, ref).
        var (unit, unbound) = await DetectWebsiteUnitAsync(
            project, websiteTarget, deployedCommitSha ?? branch, cancellationToken);

        // Detection may have just stored the target's binding on the entity. Everything written below
        // is written from this config, so it is read again rather than putting back the one from before.
        config = DeployTargetConfig.Parse(websiteTarget.ConfigJson);
        if (unit is null)
        {
            // Plan item 1.41: no unit, no Dockerfile. The configured directory used to be the fallback,
            // read by a generator that descended from it and guessed which package.json was the site --
            // the guess 1.17 retired for the bound case, still taken whenever detection could not say.
            // A site that inlines nothing would not have got one anyway, so it gets no line either.
            if (config.Framework is null || SsrFrontendFrameworks.Inlines(config.Framework))
            {
                declined?.Invoke(
                    $"No Dockerfile was generated: DeployAt could not tell which app this target is ({unbound}). "
                    + "The site builds with its current settings.");
            }

            return null;
        }

        var build = ResolveBuild(config, unit);

        if (!SsrFrontendFrameworks.Inlines(build.Framework))
        {
            return null;
        }

        var user = await _db.Users.FirstAsync(u => u.Id == project.UserId, cancellationToken);
        var githubToken = _encryption.Decrypt(user.GitHubTokenEncrypted);
        var appDirectory = build.AppDirectory;

        if (string.IsNullOrWhiteSpace(deployedCommitSha))
        {
            // The deploy log already says this deploy is not pinned; this is for whoever reads the
            // server log and wonders why the Dockerfile matches a newer package.json than was built.
            _logger.LogWarning(
                "Website target {TargetId} has no pinned commit; reading its app at the head of {Branch}.",
                websiteTarget.Id,
                branch);
        }

        var provisioned = await _dockerfileProvisioner.EnsureSsrWebsiteDockerfileAsync(
            githubToken,
            parts[0],
            parts[1],
            branch,
            appDirectory,
            build.Framework,
            ResolveBuildTimeEnvKeys(project, build.Framework),
            build.BuildCommand,
            build.StartCommand,
            build.InstallCommand,
            build.OutputDirectory,
            cancellationToken,
            readRef: deployedCommitSha);

        if (provisioned is null)
        {
            // The provisioner says why, and which directories it read — a bare "no package.json"
            // here restated the guess that was wrong in the first place.
            return null;
        }

        var token = await _tokens.GetTokenAsync(websiteTarget.Credential, cancellationToken);

        // Belt as well as braces. Everything below aims to build from a Dockerfile — DeployAt's,
        // which pins its own Node, or the user's own when the repository has one (the switch is the
        // same either way; provisioned.Outcome says which) — but if any of it fails, or Coolify
        // falls back for a reason of its own, the build lands on Nixpacks' default of Node 18. That
        // is older than Angular,
        // Next and Vite accept, so an app whose package.json declares no engines fails on a version
        // nobody chose. Coolify prints the fix in the build log and waits for a human to go and set
        // this variable; a platform that reads that log can set it itself.
        await EnsureNixpacksNodeVersionAsync(
            new ProviderCredentials(token), websiteTarget, provisioned.NodeMajor, cancellationToken);

        var switched = await _coolifyProvider.ConfigureDockerfileBuildAsync(
            new ProviderCredentials(token),
            websiteTarget.ProviderProjectId,
            provisioned.BaseDirectory,
            provisioned.DockerfileLocation,
            provisioned.ExposedPort.ToString(System.Globalization.CultureInfo.InvariantCulture),
            cancellationToken);

        if (!switched)
        {
            // Not switched, so whatever the result says about the Dockerfile is not what will build.
            return null;
        }

        // Record the whole switch — where the build runs, which Dockerfile, which port — because the
        // config sync before the deploy is the last thing to reach Coolify, and it sends what the
        // target says. Each piece left out was undone by it:
        // - the Dockerfile path: the sync resolved Nixpacks and an Angular 20 app built on Nixpacks'
        //   default Node 18 and failed the version check;
        // - the port: the sync re-guessed 8080 for a static Angular image serving on 3000, and the
        //   proxy pointed at a closed port;
        // - the build context: a Next.js app found at apps/web under a target configured at apps was
        //   switched to /apps/web, and the sync sent /apps back, where there is no Dockerfile.
        // The configured root is left alone; it is still what the user chose.
        config.RecordDockerfileBuild(provisioned.BaseDirectory, provisioned.DockerfileLocation, provisioned.ExposedPort);
        await DeployTargetConfigStore.SaveAsync(_db, project, websiteTarget, config, cancellationToken);

        // The port is the one thing about the user's own Dockerfile DeployAt decided rather than
        // read, so the user is told which: the proxy pointed at a port the image does not listen on
        // is a healthy container behind a 502, with nothing in the build log to say why.
        if (provisioned.Outcome == DockerfileProvisionOutcome.UserOwned)
        {
            provisioned = provisioned with
            {
                Notice = $"{provisioned.Notice} Traffic is routed to port {config.ExposedPort}; "
                         + "if your image listens elsewhere, add an EXPOSE line with that port."
            };
        }

        if (build.WorkspaceNotice is { } workspaceNotice)
        {
            provisioned = provisioned with
            {
                Notice = string.IsNullOrWhiteSpace(provisioned.Notice)
                    ? workspaceNotice
                    : $"{provisioned.Notice} {workspaceNotice}"
            };
        }

        return provisioned;
    }

    /// <summary>What the website image is built from, and where each answer came from.</summary>
    /// <param name="WorkspaceNotice">For a workspace member built from its own directory, the deploy-log
    /// line saying so; null otherwise.</param>
    private sealed record WebsiteBuild(
        string AppDirectory,
        string? Framework,
        string? BuildCommand,
        string? StartCommand,
        string? InstallCommand,
        string? OutputDirectory,
        string? WorkspaceNotice);

    /// <summary>
    /// The website unit detection bound this target to, or null and the reason when there is none to
    /// build from: the repository could not be read, the run was inconclusive, the bound unit is not a
    /// website, or neither it nor the target names a framework.
    /// </summary>
    /// <remarks>
    /// Advisory like everything around it: a detection that throws leaves the site on its current
    /// build pack, rather than costing a deploy that build would have finished.
    /// </remarks>
    private async Task<(DeployableUnit? Unit, string? Reason)> DetectWebsiteUnitAsync(
        Project project,
        DeployTarget websiteTarget,
        string gitRef,
        CancellationToken cancellationToken)
    {
        TargetDetection detection;
        try
        {
            detection = await _detection.DetectForTargetAsync(project, websiteTarget, gitRef, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(
                ex,
                "Detection failed for website target {TargetId} at {Ref}; leaving its build pack as it is.",
                websiteTarget.Id, gitRef);
            return (null, $"detection failed: {ex.Message}");
        }

        var reason = detection switch
        {
            { Result: null } => detection.Reason ?? "the repository could not be read",
            { Result.IsInconclusive: true } => "detection was inconclusive: "
                + string.Join("; ", detection.Result.InconclusiveReasons),
            { Unit: null } => detection.Reason ?? "no detected app is bound to this target",
            { Unit.Role: not UnitRole.Website } => $"the bound app at '{detection.Unit.AppRoot}' is a {detection.Unit.Role}, not a website",
            { Unit.Framework.Status: not (DetectionStatus.Detected or DetectionStatus.UserSet) }
                when string.IsNullOrWhiteSpace(DeployTargetConfig.Parse(websiteTarget.ConfigJson).Framework) =>
                $"the framework of '{detection.Unit.AppRoot}' was not detected ({detection.Unit.Framework.Reason})",
            _ => null,
        };

        if (reason is not null)
        {
            _logger.LogInformation(
                "Website target {TargetId} keeps its current build at {Ref}: {Reason}.",
                websiteTarget.Id, gitRef, reason);
            return (null, reason);
        }

        return (detection.Unit, null);
    }

    /// <summary>
    /// The configured value wherever the target has one — it is what the user chose, or what they
    /// accepted — else the unit's. The directory is always the unit's.
    /// </summary>
    private static WebsiteBuild ResolveBuild(DeployTargetConfig config, DeployableUnit unit)
    {
        // The app root, not the configured directory. A Next.js app at apps/web under a target the scan
        // configured at apps was found only by the generator descending from apps and then guessing
        // whether the package.json it landed on was the configured framework; a wrong guess left the
        // site on Nixpacks with localhost baked into its bundle. Detection already knows.
        var appRoot = RepositoryPath.Normalize(unit.AppRoot) ?? unit.AppRoot;

        // Detection's slug ("next") is one of the names SsrFrontendFrameworks and CrossProviderUrlWiring
        // accept for Next.js alongside "nextjs", so it selects the same NEXT_PUBLIC_* keys unchanged.
        var framework = string.IsNullOrWhiteSpace(config.Framework) ? unit.Framework.Value : config.Framework;

        // A workspace member's install and build run at the workspace root (turbo/nx filters, a root
        // lockfile); the image built here sees only the app directory, so the unit's commands would
        // fail in it. Its build stays what it was, and the deploy log says so.
        var buildContext = RepositoryPath.Normalize(unit.Build.BuildContext.Value);
        var isWorkspaceMember = unit.Build.BuildContext.Status != DetectionStatus.Inconclusive
                                && buildContext is not null
                                && !string.Equals(buildContext, appRoot, StringComparison.Ordinal);

        return new WebsiteBuild(
            appRoot,
            framework,
            Configured(config.BuildCommand) ?? (isWorkspaceMember ? null : NpmCommand(unit.Build.BuildCommand)),
            Configured(config.StartCommand) ?? (isWorkspaceMember ? null : NpmCommand(unit.Run.StartCommand)),
            Configured(config.InstallCommand) ?? (isWorkspaceMember ? null : NpmCommand(unit.Build.InstallCommand)),
            Configured(config.OutputDirectory) ?? AppRelativeOutput(unit, appRoot),
            isWorkspaceMember
                ? $"{appRoot} installs from the workspace at {DisplayPath(buildContext!)}; DeployAt still builds it from {appRoot}."
                : null);
    }

    private static string? Configured(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    /// <summary>
    /// The unit's command when the generated image can run it. That image installs with npm from
    /// <c>package.json</c> and <c>package-lock.json</c> alone, so a pnpm, yarn or bun command fails in it
    /// before the build starts; the generator's own npm default is the one that works there.
    /// </summary>
    private static string? NpmCommand(DetectedValue<string> command)
    {
        if (command.Status is not (DetectionStatus.Detected or DetectionStatus.UserSet or DetectionStatus.Defaulted)
            || string.IsNullOrWhiteSpace(command.Value))
        {
            return null;
        }

        var value = command.Value.Trim();
        return value.StartsWith("npm ", StringComparison.Ordinal) ? value : null;
    }

    /// <summary>
    /// The unit's output as the generator reads it: relative to the app directory. Detection's paths
    /// are repo-relative (D17), so a Vite app at <c>web</c> builds to <c>web/dist</c>; handed over
    /// unchanged, the image would copy <c>web/web/dist</c> and serve an empty root.
    /// </summary>
    private static string? AppRelativeOutput(DeployableUnit unit, string appRoot)
    {
        var output = unit.Build.OutputDirectory;
        if (output.Status is not (DetectionStatus.Detected or DetectionStatus.UserSet or DetectionStatus.Defaulted)
            || string.IsNullOrWhiteSpace(output.Value))
        {
            return null;
        }

        // An output outside the app cannot be served from an image of the app; leave it to the
        // generator, which keeps the current build pack when a static site has no output.
        var relative = RepositoryPath.RelativeTo(output.Value, appRoot);
        return string.IsNullOrEmpty(relative) ? (relative is null ? null : ".") : relative;
    }

    private static string DisplayPath(string path) => path.Length == 0 ? "the repository root" : path;

    /// <summary>
    /// Tells Coolify which Node major to use if it ever builds this app with Nixpacks.
    /// </summary>
    /// <remarks>
    /// Advisory in the strongest sense: it must not stop a deploy. The variable only matters on a
    /// path this method is trying to avoid, so failing the deploy because it could not be written
    /// would trade a possible problem for a certain one.
    /// </remarks>
    private async Task EnsureNixpacksNodeVersionAsync(
        ProviderCredentials credentials,
        DeployTarget websiteTarget,
        int? nodeMajor,
        CancellationToken cancellationToken)
    {
        if (nodeMajor is not { } major)
        {
            return;
        }

        try
        {
            await _coolifyProvider.UpsertEnvVarAsync(
                credentials,
                websiteTarget.ProviderProjectId!,
                new UpsertProviderEnvVarRequest(
                    "NIXPACKS_NODE_VERSION",
                    major.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ProviderEnvVarTypes.Plain,
                    []),
                cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(
                ex,
                "Could not set NIXPACKS_NODE_VERSION on website target {TargetId}; continuing.",
                websiteTarget.Id);
        }
    }

    /// <summary>
    /// The keys the build has to see. Two sources, because they are populated by different things:
    /// what the user manages for the project, and the API URL keys DeployAI derives itself once the
    /// server has a domain. The generator keeps only the public, bundle-inlined ones so no secret
    /// becomes a build arg.
    /// <para>
    /// Reading only the stored set is what made this feature miss the one variable it exists for.
    /// The API URL is never typed into the managed-environment screen — <see
    /// cref="FrontendEnvironmentWiringService"/> computes it from the server's domain and writes it
    /// straight to the provider — so it was never in the project's stored variables, no
    /// <c>ARG NEXT_PUBLIC_API_URL</c> was emitted, and the bundle kept its localhost fallback. The
    /// generated Dockerfile looked correct and the deploy succeeded; only the browser saw it.
    /// </para>
    /// </summary>
    private IReadOnlyList<string> ResolveBuildTimeEnvKeys(Project project, string? framework)
    {
        // Derived from the framework rather than read back from the provider, so the list does not
        // depend on the wiring having already run for this app.
        var keys = new List<string>(CrossProviderUrlWiring.ResolveApiEnvKeys(framework));

        if (project.EnvironmentVariablesEncrypted is { Length: > 0 })
        {
            try
            {
                var stored = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
                    _encryption.Decrypt(project.EnvironmentVariablesEncrypted));
                if (stored is not null)
                {
                    keys.AddRange(stored.Keys);
                }
            }
            catch (Exception ex) when (ex is JsonException or System.Security.Cryptography.CryptographicException)
            {
                _logger.LogWarning(ex, "Could not read stored environment variables for project {ProjectId}.", project.Id);
            }
        }

        return keys.Distinct(StringComparer.Ordinal).ToList();
    }
}
