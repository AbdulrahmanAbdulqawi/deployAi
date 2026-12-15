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
        if (!GeneratedFileOwnership.DeployTimeWriterRuns(GeneratedFileOwner.WebsiteDockerfile, config.Role, config.IsComposeTarget))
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

        // Where the site last built from, taken before anything below can rewrite the config (plan item
        // 2.15): a base directory that moves would otherwise leave DeployAt's Dockerfile behind there.
        var previousDockerfilePath = GeneratedDockerfileMove.PreviousPath(config);

        // Plan item 1.17 (DD-2): where the app is and what it is come from the unit detection bound
        // this target to, at the commit Coolify builds. A job that already detected pays nothing; the
        // service memoises per (project, ref).
        var (unit, detected, snapshot, unbound) = await DetectWebsiteUnitAsync(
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

        var build = ResolveBuild(config, unit, detected);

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
            readRef: deployedCommitSha,
            packageManager: build.PackageManager,
            lockfileName: build.LockfileName,
            workspaceRootDirectory: build.WorkspaceRoot,
            previousDockerfilePath: previousDockerfilePath,
            otherUnitsDockerfilePaths: GeneratedDockerfileMove.OtherUnitsDockerfiles(detected, unit),
            copyTreeBeforeInstall: build.CopyTreeBeforeInstall,
            releaseCommand: build.ReleaseCommand);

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

        // Plan item 2.15: said in the user's deploy log, because a file vanishing from their repository
        // is the one change they cannot find by reading the file.
        if (provisioned.RemovedDockerfilePath is { } removed)
        {
            var movedNotice =
                $"DeployAt removed its old Dockerfile at {removed}, which the build no longer uses; the site now builds from "
                + $"{(provisioned.BaseDirectory.Length == 0 ? "the repository root" : provisioned.BaseDirectory)}.";
            provisioned = provisioned with
            {
                Notice = string.IsNullOrWhiteSpace(provisioned.Notice) ? movedNotice : $"{provisioned.Notice} {movedNotice}"
            };
        }

        // Everything below describes DeployAt's image: how it installs, from where, on which Node. A
        // user's own Dockerfile builds none of that, so none of it is said beside "Using your
        // Dockerfile" -- a workspace member whose user kept their Dockerfile was told both that it
        // "builds from the workspace" and that their file builds it, and only the second was true (2.26).
        if (provisioned.Outcome == DockerfileProvisionOutcome.UserOwned)
        {
            return provisioned;
        }

        var nodeNotice = build.WorkspaceRoot is { } workspaceRoot
            ? WorkspaceNodeFallbackNotice(snapshot, appDirectory, workspaceRoot, provisioned.NodeMajor)
            : null;

        foreach (var notice in new[] { build.Notice, nodeNotice })
        {
            if (notice is null)
            {
                continue;
            }

            provisioned = provisioned with
            {
                Notice = string.IsNullOrWhiteSpace(provisioned.Notice) ? notice : $"{provisioned.Notice} {notice}"
            };
        }

        return provisioned;
    }

    /// <summary>What the website image is built from, and where each answer came from.</summary>
    /// <param name="PackageManager">The manager the image installs with, from detection; null when
    /// detection did not say (or a workspace member keeps the app-directory image), which keeps the
    /// npm image and its lockfile probe.</param>
    /// <param name="LockfileName">The committed lockfile's file name beside the app; null when none.</param>
    /// <param name="Notice">The deploy-log line about how the image is built when it is not the plain
    /// single-package image: a workspace member built from its workspace root, one still built from
    /// its own directory and why, or a manager detection could not name; null otherwise.</param>
    /// <param name="WorkspaceRoot">For a workspace member built from its workspace (plan item 2.10),
    /// the root's directory, repository-relative; null when the image is of the app directory alone.</param>
    /// <param name="CopyTreeBeforeInstall">The app is its own workspace root and detection recorded other
    /// members of it (plan item 2.24): the install needs their package.json files in the image.</param>
    private sealed record WebsiteBuild(
        string AppDirectory,
        string? Framework,
        string? BuildCommand,
        string? StartCommand,
        string? InstallCommand,
        string? OutputDirectory,
        string? PackageManager,
        string? LockfileName,
        string? Notice,
        string? WorkspaceRoot = null,
        bool CopyTreeBeforeInstall = false,
        string? ReleaseCommand = null);

    /// <summary>
    /// The website unit detection bound this target to, or null and the reason when there is none to
    /// build from: the repository could not be read, the run was inconclusive, the bound unit is not a
    /// website, or neither it nor the target names a framework. With the unit comes the snapshot it was
    /// detected from, so what detection could and could not read is not asked of GitHub a second time.
    /// </summary>
    /// <remarks>
    /// Advisory like everything around it: a detection that throws leaves the site on its current
    /// build pack, rather than costing a deploy that build would have finished.
    /// </remarks>
    private async Task<(DeployableUnit? Unit, DetectionResult? Result, RepositorySnapshot? Snapshot, string? Reason)> DetectWebsiteUnitAsync(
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
            return (null, null, null, $"detection failed: {ex.Message}");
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
            return (null, null, null, reason);
        }

        return (detection.Unit, detection.Result, detection.Snapshot, null);
    }

    /// <summary>
    /// The configured value wherever the target has one — it is what the user chose, or what they
    /// accepted — else the unit's. The directory is always the unit's.
    /// </summary>
    private static WebsiteBuild ResolveBuild(DeployTargetConfig config, DeployableUnit unit, DetectionResult? result)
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
        // lockfile), so an image of the app directory alone cannot build it. Built from the root when
        // detection named the root's manager (plan item 2.10); otherwise its build stays what it was,
        // and the deploy log says so and why.
        var buildContext = RepositoryPath.Normalize(unit.Build.BuildContext.Value);
        var isWorkspaceMember = unit.Build.BuildContext.Status != DetectionStatus.Inconclusive
                                && buildContext is not null
                                && !string.Equals(buildContext, appRoot, StringComparison.Ordinal);
        var output = Configured(config.OutputDirectory) ?? AppRelativeOutput(unit, appRoot);

        if (isWorkspaceMember)
        {
            var (member, reason) = ResolveWorkspaceMember(config, unit, appRoot, result);
            if (member is not null)
            {
                // The target's install command was written for the app directory; at the workspace root
                // the manager installs the whole workspace from its lockfile, and nothing else can stand
                // in for that. It is still not honoured -- but it used to be dropped without a word, and
                // a user who set it would look for its effect in the build log and find none (2.26).
                var ignoredInstall = Configured(config.InstallCommand) is { } install
                    ? $" Your install command `{install}` is not used: a workspace member installs with "
                      + $"{member.Manager} at {DisplayPath(member.Root)}."
                    : string.Empty;
                return new WebsiteBuild(
                    appRoot,
                    framework,
                    member.BuildCommand,
                    member.StartCommand,
                    InstallCommand: null,
                    output,
                    member.Manager,
                    member.Lockfile,
                    $"{appRoot} builds from the workspace at {DisplayPath(member.Root)}: {member.Manager} installs there, "
                    + $"then `{member.BuildCommand}` builds it."
                    + (member.LockfileNotice is null ? string.Empty : $" {member.LockfileNotice}")
                    + ignoredInstall,
                    member.Root);
            }

            var notice = $"{appRoot} installs from the workspace at {DisplayPath(buildContext!)}; DeployAt still builds it from {appRoot}.";
            return new WebsiteBuild(
                appRoot,
                framework,
                Configured(config.BuildCommand),
                Configured(config.StartCommand),
                Configured(config.InstallCommand),
                output,
                null,
                null,
                reason is null ? notice : $"{notice} {reason}");
        }

        var (manager, lockfile, managerNotice, hasOtherMembers) = ResolvePackageManager(unit, appRoot, result);
        var commandManager = manager ?? PackageManagerNames.Npm;

        return new WebsiteBuild(
            appRoot,
            framework,
            Configured(config.BuildCommand) ?? ManagerCommand(unit.Build.BuildCommand, commandManager),
            Configured(config.StartCommand) ?? ManagerCommand(unit.Run.StartCommand, commandManager),
            Configured(config.InstallCommand) ?? ManagerCommand(unit.Build.InstallCommand, commandManager),
            output,
            manager,
            lockfile,
            managerNotice,
            CopyTreeBeforeInstall: hasOtherMembers,
            ReleaseCommand: unit.Run.ReleaseCommand is { } release ? Settled(release) : null);
    }

    /// <summary>How a workspace member is built from its workspace root.</summary>
    private sealed record WorkspaceMemberBuild(
        string Root, string Manager, string? Lockfile, string BuildCommand, string StartCommand, string? LockfileNotice);

    /// <summary>
    /// The workspace-context build of a member (plan item 2.10), or null and -- when there is
    /// something to tell the user -- the sentence saying why it keeps the app-directory image.
    /// </summary>
    /// <remarks>
    /// A pnpm/Turbo or Nx member used to be built from its own directory, where neither its lockfile
    /// nor the workspace packages it imports exist, so its build failed before it started. Everything
    /// needed is already in detection: the root the member installs from, the root's manager and
    /// lockfile, the member's package name and its build. Nothing is guessed: a manager detection could
    /// not name, or a build command with no form that runs at the root, keeps the old image.
    /// </remarks>
    private static (WorkspaceMemberBuild? Build, string? Reason) ResolveWorkspaceMember(
        DeployTargetConfig config, DeployableUnit unit, string appRoot, DetectionResult? result)
    {
        if (result is null)
        {
            return (null, null);
        }

        var member = FindUnit(unit, appRoot, result);
        if (member?.WorkspaceRootPath is null)
        {
            return (null, null);
        }

        var rootPath = RepositoryPath.Normalize(member.WorkspaceRootPath);
        var root = rootPath is null
            ? null
            : result.Workspaces.FirstOrDefault(w =>
                w.Ecosystem == Ecosystem.Node
                && string.Equals(RepositoryPath.Normalize(w.Path), rootPath, StringComparison.Ordinal));
        if (root is null || rootPath is null || string.Equals(rootPath, appRoot, StringComparison.Ordinal))
        {
            return (null, null);
        }

        if (root.Manager.Status is not (DetectionStatus.Detected or DetectionStatus.Defaulted or DetectionStatus.UserSet)
            || string.IsNullOrWhiteSpace(root.Manager.Value))
        {
            return (null,
                $"DeployAt could not tell which package manager {DisplayPath(rootPath)} uses "
                + $"({root.Manager.Reason ?? "detection did not say"}), so its image installs with npm.");
        }

        var manager = root.Manager.Value;
        var appRelative = RepositoryPath.RelativeTo(appRoot, rootPath) ?? appRoot;
        var (build, buildReason) = Configured(config.BuildCommand) is { } configured
            ? (configured, null)
            : MemberBuildCommand(unit.Build.BuildCommand, manager, member.Name, appRelative, member.ManifestPath);
        if (build is null)
        {
            return (null, buildReason);
        }

        var runner = ManagerRunner(manager);
        var start = Configured(config.StartCommand)
                    ?? (Settled(unit.Run.StartCommand) is { } detected
                        && (StartsWithCommand(detected, runner) || StartsWithCommand(detected, "npm"))
                            ? detected
                            : $"{runner} run start");

        var (lockfile, lockfileNotice) = OwnLockfile(manager, root.LockfilePath);
        return (new WorkspaceMemberBuild(rootPath, manager, lockfile, build, start, lockfileNotice), null);
    }

    /// <summary>
    /// The member's build as it runs at the workspace root, or null and the reason there is none.
    /// </summary>
    /// <remarks>
    /// Three shapes. A bare orchestrator (<c>turbo run build --filter=web</c>, <c>nx build web</c>) is
    /// a devDependency, not on the image's PATH, so it runs through the manager. A plain
    /// <c>&lt;runner&gt; run build</c> is the member's own script, and run at the root it would run the
    /// root's -- so it becomes the manager's filtered form. Anything else already starting with the
    /// manager is taken as already aimed at the member.
    /// </remarks>
    private static (string? Command, string? Reason) MemberBuildCommand(
        DetectedValue<string> detected, string manager, string? unitName, string appRelative, string manifestPath)
    {
        if (Settled(detected) is not { } command)
        {
            return (null, $"Detection settled no build command for it ({detected.Reason ?? "it did not say"}).");
        }

        var first = command.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries)[0];
        if (first is "turbo" or "nx")
        {
            var exec = manager switch
            {
                PackageManagerNames.Pnpm => "pnpm exec",
                PackageManagerNames.Yarn or PackageManagerNames.YarnBerry => "yarn",
                PackageManagerNames.Bun => "bunx",
                _ => "npx --no-install",
            };
            return ($"{exec} {command}", null);
        }

        var runner = ManagerRunner(manager);
        if (PlainRunBuild.IsMatch(command))
        {
            if (manager == PackageManagerNames.Npm)
            {
                return ($"npm run build --workspace={appRelative}", null);
            }

            if (string.IsNullOrWhiteSpace(unitName))
            {
                return (null,
                    $"{manifestPath} declares no name, and {runner} can only build one workspace member by its name.");
            }

            return (manager switch
            {
                PackageManagerNames.Pnpm => $"pnpm --filter {unitName} run build",
                PackageManagerNames.Bun => $"bun run --filter {unitName} build",
                _ => $"yarn workspace {unitName} run build",
            }, null);
        }

        if (StartsWithCommand(command, runner))
        {
            return (command, null);
        }

        return (null, $"`{command}` does not run through {runner}, so DeployAt cannot run it from the workspace root.");
    }

    private static readonly System.Text.RegularExpressions.Regex PlainRunBuild =
        new(@"^(npm|pnpm|yarn|bun) run build$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static string ManagerRunner(string manager) => manager switch
    {
        PackageManagerNames.Pnpm => "pnpm",
        PackageManagerNames.Yarn or PackageManagerNames.YarnBerry => "yarn",
        PackageManagerNames.Bun => "bun",
        _ => "npm",
    };

    private static bool StartsWithCommand(string command, string executable) =>
        command.StartsWith(executable + " ", StringComparison.Ordinal);

    private static string? Settled(DetectedValue<string> value) =>
        value.Status is DetectionStatus.Detected or DetectionStatus.UserSet or DetectionStatus.Defaulted
        && !string.IsNullOrWhiteSpace(value.Value)
            ? value.Value.Trim()
            : null;

    /// <summary>The detection <see cref="Unit"/> for the bound deployable: by manifest, else by app root.</summary>
    private static Unit? FindUnit(DeployableUnit unit, string appRoot, DetectionResult result) =>
        (unit.ManifestPath is null
            ? null
            : result.Units.FirstOrDefault(u => string.Equals(u.ManifestPath, unit.ManifestPath, StringComparison.Ordinal)))
        ?? result.Units.FirstOrDefault(u => string.Equals(RepositoryPath.Normalize(u.AppRoot), appRoot, StringComparison.Ordinal));

    private static string? Configured(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    /// <summary>
    /// The package manager the image installs with, and its lockfile, for a unit that is its own
    /// workspace root -- a single-package repository, or a package no workspace claims (plan item 2.3).
    /// </summary>
    /// <remarks>
    /// Every generated image used to run <c>npm install</c> (doc 13 §3.2 row 3), so a pnpm, yarn or bun
    /// repository installed without its lockfile: whatever versions npm resolved that day, not the
    /// ones the app was tested with. Detection already read the manager and the lockfile at the commit
    /// being built. All three answers are null -- the npm image and its own lockfile probe, as before --
    /// when detection recorded no workspace for the unit, or the unit installs from a workspace root
    /// elsewhere (<see cref="ResolveWorkspaceMember"/> answers for those). An inconclusive manager also keeps npm,
    /// but not silently: "could not look" is not "npm", and the deploy log says which it was.
    /// <para>
    /// The fourth answer (plan item 2.24) is whether detection recorded other members of this workspace:
    /// an install that reads only package.json and the lockfile then finds workspaces declared and no
    /// member package.json to satisfy them, under every manager.
    /// </para>
    /// </remarks>
    private static (string? Manager, string? Lockfile, string? Notice, bool HasOtherMembers) ResolvePackageManager(
        DeployableUnit unit, string appRoot, DetectionResult? result)
    {
        if (result is null)
        {
            return (null, null, null, false);
        }

        var member = FindUnit(unit, appRoot, result);
        var rootPath = RepositoryPath.Normalize(member?.WorkspaceRootPath);
        if (rootPath is null || !string.Equals(rootPath, appRoot, StringComparison.Ordinal))
        {
            return (null, null, null, false);
        }

        var root = result.Workspaces.FirstOrDefault(w =>
            w.Ecosystem == Ecosystem.Node
            && string.Equals(RepositoryPath.Normalize(w.Path), rootPath, StringComparison.Ordinal));
        if (root is null)
        {
            return (null, null, null, false);
        }

        // Whatever the manager: npm reads members too, so this holds on the inconclusive branch as well.
        var hasOtherMembers = result.Units.Any(u =>
            u.Ecosystem == Ecosystem.Node
            && u.WorkspaceRootPath is not null
            && string.Equals(RepositoryPath.Normalize(u.WorkspaceRootPath), rootPath, StringComparison.Ordinal)
            && !string.Equals(RepositoryPath.Normalize(u.AppRoot), appRoot, StringComparison.Ordinal));

        if (root.Manager.Status is DetectionStatus.Detected or DetectionStatus.Defaulted or DetectionStatus.UserSet
            && !string.IsNullOrWhiteSpace(root.Manager.Value))
        {
            var (lockfile, lockfileNotice) = OwnLockfile(root.Manager.Value, root.LockfilePath);
            return (root.Manager.Value, lockfile, lockfileNotice, hasOtherMembers);
        }

        return (null, null,
            $"DeployAt could not tell which package manager {DisplayPath(appRoot)} uses "
            + $"({root.Manager.Reason ?? "detection did not say"}), so its image installs with npm.",
            hasOtherMembers);
    }

    /// <summary>
    /// The committed lockfile's name when it is <paramref name="manager"/>'s own; otherwise null and the
    /// deploy-log line saying so.
    /// </summary>
    /// <remarks>
    /// Plan item 2.24: a <c>packageManager: pnpm@9</c> repository carrying only package-lock.json was
    /// handed to the image as locked, and <c>pnpm install --frozen-lockfile</c> refused to run. Without
    /// a lockfile of its own the manager installs unfrozen, and the user is told what to commit.
    /// </remarks>
    private static (string? Lockfile, string? Notice) OwnLockfile(string manager, string? lockfilePath)
    {
        var lockfile = string.IsNullOrWhiteSpace(lockfilePath) ? null : RepositoryPath.FileName(lockfilePath);
        if (lockfile is null || SsrFrontendDockerfile.LockfileBelongsTo(manager, lockfile))
        {
            return (lockfile, null);
        }

        return (null,
            $"{lockfile} is not {manager}'s lockfile, so {manager} installs without one; "
            + $"commit {SsrFrontendDockerfile.LockfileFor(manager)} to pin versions.");
    }

    /// <summary>
    /// The unit's command when the generated image can run it: one that starts with the manager the
    /// image installs with, or with npm/npx, which every node image has.
    /// </summary>
    /// <remarks>
    /// An npm image accepts only <c>npm </c>, as before plan item 2.3: an npm app's existing Dockerfile
    /// must come back byte for byte, so it gains no new command. In it a pnpm, yarn or bun command
    /// fails before the build starts, and the generator's own npm default is the one that works.
    /// </remarks>
    private static string? ManagerCommand(DetectedValue<string> command, string manager)
    {
        if (command.Status is not (DetectionStatus.Detected or DetectionStatus.UserSet or DetectionStatus.Defaulted)
            || string.IsNullOrWhiteSpace(command.Value))
        {
            return null;
        }

        var value = command.Value.Trim();
        string[] prefixes = manager switch
        {
            PackageManagerNames.Pnpm => ["pnpm ", "npm ", "npx "],
            PackageManagerNames.Yarn or PackageManagerNames.YarnBerry => ["yarn ", "npm ", "npx "],
            PackageManagerNames.Bun => ["bun ", "bunx ", "npm ", "npx "],
            _ => ["npm "],
        };
        return prefixes.Any(prefix => value.StartsWith(prefix, StringComparison.Ordinal)) ? value : null;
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
    /// The deploy-log line saying a workspace member's image is on the default Node and why, or null
    /// when a package.json declared the major it got.
    /// </summary>
    /// <remarks>
    /// An unreadable root package.json and one that declares no engines both used to land on Node 22
    /// in silence (plan item 2.26), though only the first is DeployAt not knowing. Read from the
    /// snapshot detection took at the commit being built, which is the one place "could not look" is
    /// recorded. The line is written only when it agrees with the major the image was actually given:
    /// the generator reads package.json again itself, and a read that succeeded there must not be
    /// reported as one that failed here. A member's own package.json the snapshot did not read leaves
    /// nothing to say: whether it declares engines is then unknown, and "neither declares" would be a
    /// guess.
    /// </remarks>
    private static string? WorkspaceNodeFallbackNotice(
        RepositorySnapshot? snapshot, string appDirectory, string workspaceRoot, int? imageNodeMajor)
    {
        var appManifest = RepositoryPath.Combine(appDirectory, "package.json");
        var rootManifest = RepositoryPath.Combine(workspaceRoot, "package.json");
        if (snapshot is null || appManifest is null || rootManifest is null
            || !snapshot.TryReadText(appManifest, out var appPackageJson))
        {
            return null;
        }

        var rootState = snapshot.Lookup(rootManifest);
        string? rootPackageJson = snapshot.TryReadText(rootManifest, out var rootText) ? rootText : null;
        var rootReadable = rootState is PathState.FileRead or PathState.Absent;

        var (major, reason) = SsrFrontendDockerfile.ResolveWorkspaceNodeMajor(appPackageJson, rootPackageJson, rootReadable);
        if (reason is null || major != imageNodeMajor)
        {
            return null;
        }

        return rootReadable
            ? $"Node {major} is used: neither {appManifest} nor {rootManifest} declares engines.node."
            : $"Node {major} is used: {rootManifest} could not be read ({rootState}).";
    }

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
