using Microsoft.Extensions.Logging;
using DeployAI.Core.Deployments.Generation;
using DeployAI.Core.Detection;
using DeployAI.Infrastructure.Adapters;
using DeployAI.Infrastructure.GitHub;

namespace DeployAI.Api.Services;

/// <summary>
/// Ensures a .NET server that Coolify's Nixpacks can't build (a modular monolith, or a .NET
/// version newer than Nixpacks' SDK) has a Dockerfile committed to the repo, so the app can be
/// created with the Dockerfile build pack instead. The Dockerfile is generated deterministically
/// and committed to the deployment branch as an additive artifact (idempotent: re-running upserts
/// it), so redeploys always build the current code.
/// <para>
/// Only a Dockerfile DeployAt wrote is ever rewritten — one carrying
/// <see cref="GeneratedDockerfile.Marker"/>, or the old generators' unmarked output. Any other
/// Dockerfile at that path is the user's: it is left exactly as it is, the deploy builds from it,
/// and the result says so (<see cref="DockerfileProvisionOutcome.UserOwned"/>).
/// </para>
/// </summary>
public interface IServerDockerfileProvisioner
{
    /// <param name="deployedCommitSha">The commit the deploy is pinned to, when there is one. What is
    /// read to decide the release's health check is read there (or at the Dockerfile's own commit when
    /// this call writes one), not at branch HEAD, which can be ahead of what Coolify builds.</param>
    Task<ServerDockerfileResult?> EnsureDockerfileAsync(
        string githubToken,
        string owner,
        string repo,
        string branch,
        string rootDirectory,
        string? serviceDirectory,
        CancellationToken cancellationToken,
        string? deployedCommitSha = null);

    /// <summary>
    /// <see cref="EnsureDockerfileAsync"/> for a server detection has already bound (plan item 1.16):
    /// where the project is, which project file it publishes and what the build sees are the unit's
    /// answers at <paramref name="snapshot"/>'s commit, so nothing about the layout is asked of GitHub.
    /// </summary>
    /// <remarks>
    /// The legacy method builds the configured folder. An API referencing <c>../../shared/Lib</c>
    /// (D7) got a build context that could not see <c>shared/</c> and failed restore, and a test
    /// project beside the app could be published instead of it (D6). The unit's build context is the
    /// lowest directory holding the app and everything it references (DD-3), and its manifest path
    /// names the exact project.
    /// <para>
    /// For a user's own Dockerfile nothing is read or written: detection already read it at the
    /// pinned commit. Returns null for a unit that is not .NET, and for one DeployAt cannot build
    /// without guessing; <paramref name="declined"/> is then told why, in words for the deploy log.
    /// </para>
    /// <para>
    /// A widened context can hold another app's Dockerfile -- a root Next.js site's, beside an API
    /// that references <c>../../shared/Lib</c>. Detection gave that file to the other unit, so it is
    /// never adopted as this server's: DeployAt's Dockerfile goes beside the project instead, and the
    /// build still sees the whole context.
    /// </para>
    /// </remarks>
    Task<ServerDockerfileResult?> EnsureDockerfileForUnitAsync(
        string githubToken,
        string owner,
        string repo,
        string branch,
        DeployableUnit unit,
        RepositorySnapshot snapshot,
        CancellationToken cancellationToken,
        Action<string>? declined = null);

    /// <summary>
    /// Same idea for a server-rendered frontend, for a different reason: Coolify's Nixpacks build
    /// receives only its own NIXPACKS_*/COOLIFY_* variables, never the app's, so values the
    /// framework inlines at build time (NEXT_PUBLIC_*) never reach the bundle and it keeps the
    /// source's localhost fallback. Owning the Dockerfile is what lets them be passed as build args.
    /// </summary>
    /// <param name="framework">What the target is configured as. Used only to confirm a package.json
    /// found somewhere other than the configured directory really belongs to this website — a repo
    /// root holding both a backend and a frontend must not have its API's manifest picked up.</param>
    /// <param name="readRef">The commit the deploy is pinned to, when there is one. The layout, the
    /// package.json and the lockfile the Dockerfile is generated from are read there rather than at
    /// <paramref name="branch"/>'s HEAD, which can be ahead of what Coolify builds. Who owns the
    /// existing Dockerfile, and the write, stay on <paramref name="branch"/>: that is where the commit
    /// lands. Null reads at <paramref name="branch"/>.</param>
    Task<ServerDockerfileResult?> EnsureSsrWebsiteDockerfileAsync(
        string githubToken,
        string owner,
        string repo,
        string branch,
        string appDirectory,
        string? framework,
        IReadOnlyList<string> buildTimeEnvKeys,
        string? buildCommand,
        string? startCommand,
        string? installCommand,
        string? outputDirectory,
        CancellationToken cancellationToken,
        string? readRef = null);
}

/// <summary>The build directory (Coolify base directory) and the Dockerfile path relative to it.</summary>
/// <param name="ExposedPort">The port the image listens on: the generator's, or for a user's own
/// Dockerfile the one its final stage EXPOSEs.</param>
/// <param name="Outcome">What happened to the file — including that DeployAt left it alone, which is
/// a result to act on, not an absence of one.</param>
/// <param name="NodeMajor">For a Node app, the major version the image was built on — so a caller
/// can tell a Nixpacks fallback the same thing rather than letting it default to 18. Null for
/// runtimes where the question does not arise.</param>
/// <param name="Notice">A sentence for the deploy log the user reads, when there is something they
/// need to know; null otherwise.</param>
/// <param name="CommitSha">The commit that wrote the file, when this call wrote one; null when
/// nothing was committed.</param>
/// <param name="HealthCheckPath">A path the built app is known to answer on, inside an image DeployAt
/// knows can run an HTTP check against it; null when DeployAt knows none.</param>
/// <param name="HealthEndpoint">Why <paramref name="HealthCheckPath"/> is or is not set.</param>
/// <param name="HealthEndpointDetail">For <see cref="HealthEndpointStatus.NotServedToTheCheck"/>, what
/// would refuse the check, in words for the deploy log.</param>
/// <param name="DeclaredPort">For a user's own Dockerfile, the port it EXPOSEs at the commit the
/// deploy builds; null when DeployAt wrote the file, or when no EXPOSE could be read. It is the port of
/// <c>&lt;BaseDirectory&gt;/Dockerfile</c> -- the file this provisioner judges -- which is not the
/// file a Dockerfile path the scan recorded elsewhere points at. <paramref name="ExposedPort"/> cannot say this on
/// its own: with no EXPOSE it falls back to the generator's port, and a caller that already has a
/// port must not overwrite it with that guess.</param>
public sealed record ServerDockerfileResult(
    string BaseDirectory,
    string DockerfileLocation,
    int ExposedPort,
    DockerfileProvisionOutcome Outcome,
    int? NodeMajor = null,
    string? Notice = null,
    string? CommitSha = null,
    string? HealthCheckPath = null,
    HealthEndpointStatus HealthEndpoint = HealthEndpointStatus.NotChecked,
    string? HealthEndpointDetail = null,
    int? DeclaredPort = null);

/// <summary>What DeployAt learned about a path the built app answers its health check on.</summary>
/// <remarks>
/// Four answers, not a nullable path, because "found nothing" and "could not look" are different
/// things to tell a user: one says add the endpoint, the other says nothing about the app at all.
/// </remarks>
public enum HealthEndpointStatus
{
    /// <summary>Not looked for: the image is the user's, so no path would be used anyway.</summary>
    NotChecked,

    /// <summary>A path the app answers on, in an image that can run the check.</summary>
    Found,

    /// <summary>The repository, at the commit the deploy builds, has no generated endpoint.</summary>
    Absent,

    /// <summary>The endpoint is there, but the app would answer the check with neither 2xx nor 3xx;
    /// <see cref="ServerDockerfileResult.HealthEndpointDetail"/> says why.</summary>
    NotServedToTheCheck,

    /// <summary>DeployAt could not read what it needed to decide.</summary>
    Unreadable
}

/// <summary>What happened to the Dockerfile the deploy builds from.</summary>
public enum DockerfileProvisionOutcome
{
    /// <summary>There was none; DeployAt's was committed.</summary>
    Created,

    /// <summary>DeployAt's own file was out of date and was rewritten (and marked, if it predated the marker).</summary>
    Updated,

    /// <summary>DeployAt's own file was already current; nothing was committed.</summary>
    Unchanged,

    /// <summary>The Dockerfile is the user's. Nothing was written, and the deploy builds from theirs.</summary>
    UserOwned
}

public sealed class ServerDockerfileProvisioner : IServerDockerfileProvisioner
{
    private readonly IGitHubService _gitHubService;
    private readonly IRepositoryLayoutResolver _layoutResolver;
    private readonly IFrontendBuildDetector _frontendDetector;
    private readonly ILogger<ServerDockerfileProvisioner> _logger;

    public ServerDockerfileProvisioner(
        IGitHubService gitHubService,
        IRepositoryLayoutResolver layoutResolver,
        IFrontendBuildDetector frontendDetector,
        ILogger<ServerDockerfileProvisioner> logger)
    {
        _gitHubService = gitHubService;
        _layoutResolver = layoutResolver;
        _frontendDetector = frontendDetector;
        _logger = logger;
    }

    public async Task<ServerDockerfileResult?> EnsureDockerfileAsync(
        string githubToken,
        string owner,
        string repo,
        string branch,
        string rootDirectory,
        string? serviceDirectory,
        CancellationToken cancellationToken,
        string? deployedCommitSha = null)
    {
        var buildRoot = Normalize(rootDirectory);
        var serviceDir = Normalize(serviceDirectory ?? rootDirectory);

        // The shared resolver finds the entry project, descending a level when the service directory
        // holds projects rather than being one -- the modular monolith this generator exists for. It
        // judges a csproj by its SDK attribute, so the entry point is the web project and not
        // whichever library happened to sort first.
        var layout = await _layoutResolver.ResolveAsync(
            githubToken, owner, repo, branch, serviceDir, cancellationToken);

        var csprojPath = layout.EntryProjectPath is { } path &&
                         path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)
            ? path
            : null;

        if (csprojPath is null)
        {
            // Never silent: returning null here means the app deploys on whatever build pack it
            // already had, and the reason has to be visible or it looks like nothing was attempted.
            _logger.LogWarning(
                "No entry .csproj found under {ServiceDirectory} in {Owner}/{Repo}@{Branch}; "
                + "leaving the existing build configuration alone.",
                serviceDir,
                owner,
                repo,
                branch);
            return null;
        }

        // The project directory is wherever the csproj actually is, which is not necessarily the
        // directory we were told to look in -- and the publish path is built relative to the build
        // root, so a stale value here publishes "YemenHub.Api.csproj" instead of
        // "YemenHub.Api/YemenHub.Api.csproj" and the build fails to find the project.
        serviceDir = layout.ProjectDirectory;

        var csprojContent = await _gitHubService.GetFileContentAsync(
            githubToken, owner, repo, csprojPath, branch, cancellationToken);

        var csprojName = csprojPath[(csprojPath.LastIndexOf('/') + 1)..];
        var dockerfileContent = DotnetServerDockerfile.Build(buildRoot, serviceDir, csprojContent, csprojName);

        var result = await WriteUnlessUserOwnedAsync(
            githubToken,
            owner,
            repo,
            branch,
            buildRoot,
            dockerfileContent,
            DotnetServerDockerfile.ContainerPort,
            nodeMajor: null,
            purpose: "for Coolify deployment",
            cancellationToken,
            builtRef: deployedCommitSha);

        // Only DeployAt's image is known to carry curl for the check; a user's image may have none.
        if (result.Outcome == DockerfileProvisionOutcome.UserOwned)
        {
            return result;
        }

        // Read at the commit the deploy builds: the Dockerfile's own when this call wrote one (the
        // deploy adopts it), otherwise the one the deployment was pinned to at trigger time. Branch
        // HEAD can be ahead of either, and an endpoint that exists only there is a 404 to the check.
        var (status, detail) = await FindGeneratedHealthEndpointAsync(
            githubToken, owner, repo, result.CommitSha ?? deployedCommitSha ?? branch, serviceDir, cancellationToken);

        return result with
        {
            HealthCheckPath = status == HealthEndpointStatus.Found ? GeneratedHealthEndpoint.Path : null,
            HealthEndpoint = status,
            HealthEndpointDetail = detail
        };
    }

    public async Task<ServerDockerfileResult?> EnsureDockerfileForUnitAsync(
        string githubToken,
        string owner,
        string repo,
        string branch,
        DeployableUnit unit,
        RepositorySnapshot snapshot,
        CancellationToken cancellationToken,
        Action<string>? declined = null)
    {
        ArgumentNullException.ThrowIfNull(unit);
        ArgumentNullException.ThrowIfNull(snapshot);

        ServerDockerfileResult? Decline(string reason)
        {
            _logger.LogWarning(
                "{Owner}/{Repo}@{Sha}: not building {Manifest} from its detected unit: {Reason}",
                owner, repo, snapshot.CommitSha, unit.ManifestPath, reason);
            declined?.Invoke(reason);
            return null;
        }

        var manifestPath = RepositoryPath.Normalize(unit.ManifestPath);
        if (manifestPath is null || !IsDotnetProject(manifestPath))
        {
            return null;
        }

        var buildRoot = RepositoryPath.Normalize(unit.Build.BuildContext.Value) ?? string.Empty;

        if (unit.Build.Builder.Value == Builder.UserDockerfile)
        {
            return UsersOwnDockerfile(owner, repo, unit, buildRoot, Decline);
        }

        var projectDir = RepositoryPath.Parent(manifestPath) ?? string.Empty;
        if (!snapshot.Files.TryGetValue(manifestPath, out var csproj))
        {
            // Never a GitHub read to make up for it: the reason says the snapshot, not the
            // repository, was short.
            return Decline(
                $"the snapshot of commit {ShortSha(snapshot.CommitSha)} holds no text for {manifestPath} ({snapshot.Lookup(manifestPath)})");
        }

        var location = ChooseGeneratedDockerfileLocation(buildRoot, projectDir, snapshot, out var displacedBy);
        if (location is null)
        {
            return Decline(
                $"{displacedBy} already hold Dockerfiles DeployAt did not write and detection did not give to this server, "
                + "so there is nowhere to put DeployAt's without replacing one");
        }

        var fileName = manifestPath[(manifestPath.LastIndexOf('/') + 1)..];
        var dockerfileContent = DotnetServerDockerfile.Build(buildRoot, projectDir, csproj.Text, fileName);

        var result = await WriteUnlessUserOwnedAsync(
            githubToken,
            owner,
            repo,
            branch,
            buildRoot,
            dockerfileContent,
            DotnetServerDockerfile.ContainerPort,
            nodeMajor: null,
            purpose: "for Coolify deployment",
            cancellationToken,
            builtRef: snapshot.CommitSha,
            dockerfileLocation: location);

        if (result.Outcome == DockerfileProvisionOutcome.UserOwned)
        {
            // Detection read this commit and found no Dockerfile of this server's; one the branch holds
            // there now is not what the pinned build sees, and may be another app's. Adopting it is how
            // an API came to be built from its frontend's image -- so the bound path never does.
            var path = RepositoryPath.Combine(buildRoot, location) ?? location;
            return Decline(
                $"{path} on {branch} is a Dockerfile DeployAt did not write, and detection did not give it to this server");
        }

        if (displacedBy is not null)
        {
            result = result with
            {
                Notice = $"{displacedBy} is not this server's Dockerfile, so DeployAt's is at "
                         + $"{RepositoryPath.Combine(buildRoot, location)} and builds from {DisplayDirectory(buildRoot)}."
            };
        }

        var (status, detail) = await FindGeneratedHealthEndpointAsync(
            githubToken, owner, repo, result.CommitSha ?? snapshot.CommitSha, projectDir, cancellationToken);

        return result with
        {
            HealthCheckPath = status == HealthEndpointStatus.Found ? GeneratedHealthEndpoint.Path : null,
            HealthEndpoint = status,
            HealthEndpointDetail = detail
        };
    }

    /// <summary>
    /// Where DeployAt's Dockerfile goes for a bound unit, relative to <paramref name="buildRoot"/>:
    /// <c>Dockerfile</c> at the root of the context unless something other than DeployAt's file is
    /// there, then <c>Dockerfile</c> beside the project. Null when both are taken.
    /// </summary>
    /// <remarks>
    /// Decided from the snapshot detection read, at the pinned commit. A file the snapshot listed but
    /// did not read counts as taken: "could not look" is not "nothing there", and the cost of guessing
    /// wrong is overwriting someone's Dockerfile or building from it.
    /// </remarks>
    /// <param name="displacedBy">The paths passed over, joined for the deploy log; null when the root
    /// of the context was free.</param>
    private static string? ChooseGeneratedDockerfileLocation(
        string buildRoot, string projectDir, RepositorySnapshot snapshot, out string? displacedBy)
    {
        var candidates = new List<string> { "Dockerfile" };
        if (!string.Equals(projectDir, buildRoot, StringComparison.Ordinal))
        {
            candidates.Add(buildRoot.Length == 0 ? $"{projectDir}/Dockerfile" : $"{projectDir[(buildRoot.Length + 1)..]}/Dockerfile");
        }

        var taken = new List<string>();
        foreach (var candidate in candidates)
        {
            var path = RepositoryPath.Combine(buildRoot, candidate) ?? candidate;
            var free = snapshot.Lookup(path) switch
            {
                PathState.Absent => true,
                PathState.FileRead => snapshot.TryReadText(path, out var text) &&
                                      GeneratedDockerfile.Classify(text) != DockerfileOwnership.User,
                _ => false
            };
            if (free)
            {
                displacedBy = taken.Count == 0 ? null : string.Join(" and ", taken);
                return candidate;
            }

            taken.Add(path);
        }

        displacedBy = string.Join(" and ", taken);
        return null;
    }

    private static string DisplayDirectory(string directory) =>
        directory.Length == 0 ? "the repository root" : directory;

    private static string ShortSha(string sha) => sha.Length > 7 ? sha[..7] : sha;

    /// <summary>
    /// The user's own Dockerfile, as detection read it at the pinned commit. Coolify reads
    /// <c>dockerfile_location</c> relative to the base directory, so the path is made relative to the
    /// unit's build context.
    /// </summary>
    private ServerDockerfileResult? UsersOwnDockerfile(
        string owner, string repo, DeployableUnit unit, string buildRoot, Func<string, ServerDockerfileResult?> decline)
    {
        var dockerfilePath = RepositoryPath.Normalize(unit.Build.DockerfilePath.Value);
        if (string.IsNullOrEmpty(dockerfilePath) ||
            (buildRoot.Length > 0 && !dockerfilePath.StartsWith(buildRoot + "/", StringComparison.Ordinal)))
        {
            // Detection keeps a user's Dockerfile inside the context it builds; one that is not cannot
            // be named to Coolify relative to it, and a guessed location builds nothing.
            return decline(
                $"your Dockerfile '{unit.Build.DockerfilePath.Value}' is not inside the folder it would be built from "
                + $"({DisplayDirectory(buildRoot)}), so Coolify cannot be pointed at it");
        }

        var relative = buildRoot.Length == 0 ? dockerfilePath : dockerfilePath[(buildRoot.Length + 1)..];
        // A port the user chose wins over the generator's guess, as one the Dockerfile EXPOSEs does.
        int? declaredPort = unit.Run.Port.Status is DetectionStatus.Detected or DetectionStatus.UserSet
            ? unit.Run.Port.Value
            : null;
        var port = declaredPort ?? DotnetServerDockerfile.ContainerPort;
        var notice =
            $"Using your Dockerfile at {dockerfilePath}; DeployAt did not change it. "
            + "To have DeployAt generate and maintain it instead, delete the file.";

        _logger.LogInformation(
            "{Path} in {Owner}/{Repo} is the user's; building {Unit} from it unchanged on port {Port}.",
            dockerfilePath, owner, repo, unit.AppRoot, port);

        return new ServerDockerfileResult(
            buildRoot, "/" + relative, port, DockerfileProvisionOutcome.UserOwned, Notice: notice,
            DeclaredPort: declaredPort);
    }

    private static bool IsDotnetProject(string manifestPath) =>
        manifestPath.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) ||
        manifestPath.EndsWith(".fsproj", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether the generated health endpoint is in the entry project and would answer Coolify's
    /// check, and if not, why -- including "could not look".
    /// </summary>
    /// <remarks>
    /// Read, never assumed. The endpoint arrives through the setup PR, which a user may not have
    /// merged, and a health check on a path the app does not serve fails every deploy.
    /// <para>
    /// Only the entry project's directory counts. This also looked at the build root, but a modular
    /// monolith keeps only its .sln there, and an SDK-style csproj one level down does not compile a
    /// controller sitting above it -- so finding one there gated every release on a 404.
    /// </para>
    /// <para>
    /// A failed read is <see cref="HealthEndpointStatus.Unreadable"/>, never "absent": during a GitHub
    /// 5xx or a rate limit, telling the user to add an endpoint they already have is a confident
    /// wrong answer. It costs only the gate: the Dockerfile has already been committed by now, and
    /// losing that result -- and the commit the deploy is pinned to -- would be the worse loss.
    /// </para>
    /// </remarks>
    private async Task<(HealthEndpointStatus Status, string? Detail)> FindGeneratedHealthEndpointAsync(
        string githubToken,
        string owner,
        string repo,
        string gitRef,
        string projectDirectory,
        CancellationToken cancellationToken)
    {
        string InProject(string file) => string.IsNullOrEmpty(projectDirectory) ? file : $"{projectDirectory}/{file}";

        var controllerPath = InProject(GeneratedHealthEndpoint.ControllerFile);
        try
        {
            var controller = await _gitHubService.GetFileContentAsync(
                githubToken, owner, repo, controllerPath, gitRef, cancellationToken);
            if (controller is null)
            {
                return (HealthEndpointStatus.Absent, null);
            }

            var refused = GeneratedHealthEndpoint.WhyTheControllerRefuses(controllerPath, controller);
            if (refused is not null)
            {
                return (HealthEndpointStatus.NotServedToTheCheck, refused);
            }

            // What the controller file cannot show: an app-wide sign-in requirement, and host
            // filtering that refuses a request addressed to 127.0.0.1. Either one fails every release
            // with the old version still serving -- a deploy that can never go live.
            if (!GeneratedHealthEndpoint.AllowsAnonymous(controller))
            {
                var programPath = InProject("Program.cs");
                var program = await _gitHubService.GetFileContentAsync(
                    githubToken, owner, repo, programPath, gitRef, cancellationToken);
                refused = GeneratedHealthEndpoint.WhyProgramRefuses(programPath, program);
                if (refused is not null)
                {
                    return (HealthEndpointStatus.NotServedToTheCheck, refused);
                }
            }

            // appsettings.Production.json wins where it sets the key: the generated image runs in the
            // Production environment.
            string? allowedHosts = null;
            string? allowedHostsFile = null;
            foreach (var file in new[] { "appsettings.json", "appsettings.Production.json" })
            {
                var path = InProject(file);
                var hosts = GeneratedHealthEndpoint.AllowedHosts(await _gitHubService.GetFileContentAsync(
                    githubToken, owner, repo, path, gitRef, cancellationToken));
                if (hosts is not null)
                {
                    (allowedHosts, allowedHostsFile) = (hosts, path);
                }
            }

            if (!GeneratedHealthEndpoint.AdmitsTheCheck(allowedHosts))
            {
                return (
                    HealthEndpointStatus.NotServedToTheCheck,
                    $"{allowedHostsFile} limits AllowedHosts to \"{allowedHosts}\", so the check's request to "
                    + $"{GeneratedHealthEndpoint.CheckHost} is refused with 400");
            }

            return (HealthEndpointStatus.Found, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(
                ex,
                "Could not read the health endpoint or the settings around it under {Directory} in {Owner}/{Repo}@{Ref}; "
                + "this release will not be health-gated.",
                projectDirectory, owner, repo, gitRef);
            return (HealthEndpointStatus.Unreadable, null);
        }
    }

    public async Task<ServerDockerfileResult?> EnsureSsrWebsiteDockerfileAsync(
        string githubToken,
        string owner,
        string repo,
        string branch,
        string appDirectory,
        string? framework,
        IReadOnlyList<string> buildTimeEnvKeys,
        string? buildCommand,
        string? startCommand,
        string? installCommand,
        string? outputDirectory,
        CancellationToken cancellationToken,
        string? readRef = null)
    {
        var configured = Normalize(appDirectory);

        // What the app is made of is read where the deploy builds: the pinned commit, not branch
        // HEAD. A push between trigger and build moved HEAD ahead, and the Dockerfile was generated
        // from a package.json (its Node engine, its lockfile, its start script) the build never saw.
        var sourceRef = string.IsNullOrWhiteSpace(readRef) ? branch : readRef;

        // The same resolver the server side uses. This read only the configured directory, so a
        // frontend one level down -- a repo whose website target points at "apps" and whose Next.js
        // app is "apps/web" -- found no package.json, returned null, and the site silently stayed on
        // Nixpacks. That is precisely the failure this generator exists to prevent, arriving through
        // the scan instead of the generator.
        var layout = await _layoutResolver.ResolveAsync(
            githubToken, owner, repo, sourceRef, configured, cancellationToken);

        if (layout.IsInconclusive)
        {
            // Never silent: leaving the site on Nixpacks because nobody could read the repository is
            // a different fact from leaving it there because it is not a Node app.
            _logger.LogWarning(
                "Could not read {Owner}/{Repo}@{Branch} under '{Directory}', so the website stays on "
                + "its current build pack; whether it needs a generated Dockerfile is unknown.",
                owner, repo, sourceRef, configured);
            return null;
        }

        // The build context is the directory holding the package.json the image installs.
        var appDir = layout.ProjectDirectory;
        var packageJsonPath = string.IsNullOrEmpty(appDir) ? "package.json" : $"{appDir}/package.json";
        var packageJson = await _gitHubService.GetFileContentAsync(
            githubToken, owner, repo, packageJsonPath, sourceRef, cancellationToken);
        if (string.IsNullOrWhiteSpace(packageJson))
        {
            // Not a Node app. Correct to do nothing, and worth saying where it looked -- "no
            // package.json" without a path is unactionable when the answer is a wrong directory.
            _logger.LogInformation(
                "No package.json under [{SearchPath}] in {Owner}/{Repo}@{Branch}; "
                + "leaving the website on its current build pack.",
                string.Join(", ", layout.SearchPath.Select(p => string.IsNullOrEmpty(p) ? "<repo root>" : p)),
                owner, repo, sourceRef);
            return null;
        }

        // Descending is only safe with evidence. A website target pointed at a directory that holds
        // both an API and a frontend would otherwise take whichever manifest was listed first and
        // build the wrong half -- worse than the Nixpacks build it replaced. Staying put needs no
        // check: that directory is what the user chose.
        if (!string.Equals(appDir, configured, StringComparison.OrdinalIgnoreCase) &&
            !IsTheConfiguredFramework(packageJson, framework))
        {
            _logger.LogInformation(
                "The package.json found at '{Found}' is not the {Framework} app this target deploys; "
                + "leaving the website on its current build pack.",
                appDir,
                framework ?? "configured");
            return null;
        }

        var lockPath = string.IsNullOrEmpty(appDir) ? "package-lock.json" : $"{appDir}/package-lock.json";
        var hasLockfile = !string.IsNullOrWhiteSpace(await _gitHubService.GetFileContentAsync(
            githubToken, owner, repo, lockPath, sourceRef, cancellationToken));

        // An app that builds to files needs somewhere to serve them from. Without a known output
        // directory the generated image would serve an empty root, so leave the build pack alone and
        // say why -- a site that still works on Nixpacks beats one that returns a blank page.
        if (!SsrFrontendDockerfile.ShipsOwnServer(packageJson) && string.IsNullOrWhiteSpace(outputDirectory))
        {
            _logger.LogInformation(
                "{Owner}/{Repo}@{Branch} builds to static files but has no configured output "
                + "directory, so it keeps its current build pack.",
                owner, repo, sourceRef);
            return null;
        }

        var dockerfileContent = SsrFrontendDockerfile.Build(
            packageJson,
            hasLockfile,
            buildTimeEnvKeys,
            buildCommand,
            startCommand,
            installCommand,
            outputDirectory);

        var result = await WriteUnlessUserOwnedAsync(
            githubToken,
            owner,
            repo,
            branch,
            appDir,
            dockerfileContent,
            SsrFrontendDockerfile.ContainerPort,
            SsrFrontendDockerfile.ResolveNodeMajorOrDefault(packageJson),
            purpose: "for the website build",
            cancellationToken,
            builtRef: sourceRef);

        // The site root: the static image serves index.html there and a server-rendered app renders
        // or redirects it, and Coolify passes 2xx and 3xx. Both runtime stages are alpine, whose busybox
        // wget runs the check. A user's own image is neither known to answer there nor to have wget.
        return result.Outcome == DockerfileProvisionOutcome.UserOwned
            ? result
            : result with { HealthCheckPath = "/", HealthEndpoint = HealthEndpointStatus.Found };
    }

    /// <summary>
    /// The user's Dockerfile as the commit the deploy builds holds it; the branch's copy when the
    /// deploy is not pinned, or when that commit has no user Dockerfile there to read.
    /// </summary>
    private async Task<string?> UserDockerfileAtBuiltRefAsync(
        string githubToken,
        string owner,
        string repo,
        string dockerfilePath,
        string branch,
        string? builtRef,
        string? atBranch,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(builtRef) || string.Equals(builtRef, branch, StringComparison.Ordinal))
        {
            return atBranch;
        }

        var atBuild = await _gitHubService.GetFileMetadataAsync(
            githubToken, owner, repo, dockerfilePath, builtRef, cancellationToken);
        return GeneratedDockerfile.Classify(atBuild?.Content) == DockerfileOwnership.User
            ? atBuild!.Content
            : atBranch;
    }

    /// <summary>
    /// Writes the generated Dockerfile into <paramref name="buildDirectory"/> — unless the one
    /// already there is the user's, in which case nothing is written and the deploy builds from
    /// theirs.
    /// </summary>
    /// <remarks>
    /// This used to upsert whenever the content differed. A hand-written Dockerfile always differs,
    /// so it was replaced on the next deploy and an "Update Dockerfile ... (generated by DeployAt)"
    /// commit was all the user had to find out why their build changed. Ownership is decided by the
    /// marker the generators write (<see cref="GeneratedDockerfile.Classify"/>), never by comparing
    /// content.
    /// <para>
    /// A user's file is never written, so the deploy is not re-pinned and builds
    /// <paramref name="builtRef"/>; the port it EXPOSEs is read there. Branch HEAD can carry a port
    /// that commit does not, and routing to it is a healthy container behind a 502.
    /// </para>
    /// </remarks>
    /// <param name="builtRef">The commit the deploy builds when it is pinned; null when it is not.</param>
    /// <param name="dockerfileLocation">The Dockerfile's path relative to <paramref name="buildDirectory"/>,
    /// which is also what Coolify's <c>dockerfile_location</c> names.</param>
    private async Task<ServerDockerfileResult> WriteUnlessUserOwnedAsync(
        string githubToken,
        string owner,
        string repo,
        string branch,
        string buildDirectory,
        string generatedContent,
        int generatedPort,
        int? nodeMajor,
        string purpose,
        CancellationToken cancellationToken,
        string? builtRef = null,
        string dockerfileLocation = "Dockerfile")
    {
        var dockerfilePath = string.IsNullOrEmpty(buildDirectory) ? dockerfileLocation : $"{buildDirectory}/{dockerfileLocation}";
        var coolifyLocation = "/" + dockerfileLocation;
        var existing = await _gitHubService.GetFileMetadataAsync(
            githubToken, owner, repo, dockerfilePath, branch, cancellationToken);
        var ownership = GeneratedDockerfile.Classify(existing?.Content);

        // Coolify's dockerfile_location is relative to the base directory (the build directory),
        // and the user's file sits exactly where ours would have -- so the build configuration has
        // the same shape either way; only the port, and whose file it is, differ.
        if (ownership == DockerfileOwnership.User)
        {
            // With no readable EXPOSE the generator's port is the best guess there is, and the
            // caller that applies the port says so to the user; this notice does not, because not
            // every caller applies it.
            var declaredPort = GeneratedDockerfile.ResolveExposedPort(
                await UserDockerfileAtBuiltRefAsync(
                    githubToken, owner, repo, dockerfilePath, branch, builtRef, existing!.Content, cancellationToken));
            var port = declaredPort ?? generatedPort;
            var notice =
                $"Using your Dockerfile at {dockerfilePath}; DeployAt did not change it. "
                + "To have DeployAt generate and maintain it instead, delete the file.";

            _logger.LogInformation(
                "{Path} in {Owner}/{Repo}@{Branch} is not DeployAt's; building from it unchanged on port {Port}.",
                dockerfilePath, owner, repo, branch, port);

            return new ServerDockerfileResult(
                buildDirectory, coolifyLocation, port, DockerfileProvisionOutcome.UserOwned, nodeMajor, notice,
                DeclaredPort: declaredPort);
        }

        // Every generator emits the marker itself; this only guarantees nothing this method writes
        // can lack it, which would turn DeployAt's file into the user's on the next read.
        var dockerfileContent = GeneratedDockerfile.WithMarker(generatedContent);

        // Unchanged means no commit. Without this every redeploy appended a commit to the user's
        // history that changed nothing.
        if (existing is not null && ContentMatches(existing.Content, dockerfileContent))
        {
            return new ServerDockerfileResult(
                buildDirectory, coolifyLocation, generatedPort, DockerfileProvisionOutcome.Unchanged, nodeMajor);
        }

        // The message names what changed. A legacy file is also gaining the marker -- the line a
        // person reading their history needs in order to know how to take the file back.
        var message = ownership switch
        {
            DockerfileOwnership.DeployAtLegacy =>
                $"Update Dockerfile {purpose} and mark it as generated by DeployAt",
            _ when existing is null => $"Add Dockerfile {purpose} (generated by DeployAt)",
            _ => $"Update Dockerfile {purpose} (generated by DeployAt)"
        };

        // The subject says which file; the body says what the build now does differently. A
        // generator change reaches every existing app as one of these commits, and a bare "Update
        // Dockerfile" in someone's history names nothing (the first was adding curl for Coolify's
        // health check, to every .NET server at once).
        if (existing is not null)
        {
            message += DescribeChangedInstructions(existing.Content, dockerfileContent);
        }

        // The commit is returned because a Coolify deploy is pinned to one commit, chosen before
        // this write: without it the deploy would build the commit before the Dockerfile it was
        // regenerated for.
        var commitSha = await _gitHubService.UpsertFileAsync(
            githubToken,
            owner,
            repo,
            dockerfilePath,
            dockerfileContent,
            message,
            branch,
            existing?.Sha,
            cancellationToken);

        return new ServerDockerfileResult(
            buildDirectory,
            coolifyLocation,
            generatedPort,
            existing is null ? DockerfileProvisionOutcome.Created : DockerfileProvisionOutcome.Updated,
            nodeMajor,
            CommitSha: commitSha);
    }

    /// <summary>
    /// Whether a manifest found away from the configured directory is the framework this target
    /// deploys, judged by the dependencies it declares rather than by where it sits.
    /// </summary>
    /// <remarks>
    /// Deliberately strict: an unrecognised manifest is treated as "not it". Doing nothing leaves
    /// the site on the build pack it already had, which is the behaviour this method has always had
    /// for a directory with no package.json — building the wrong application would be new damage.
    /// </remarks>
    private bool IsTheConfiguredFramework(string packageJson, string? framework)
    {
        if (string.IsNullOrWhiteSpace(framework))
        {
            return false;
        }

        var detected = _frontendDetector.Detect(string.Empty, null, packageJson).Framework;
        return detected is not null &&
               (string.Equals(detected, framework, StringComparison.OrdinalIgnoreCase) ||
                // "nextjs" and "next" name the same framework; the config carries whichever the
                // wizard wrote, the detector always answers with its own spelling.
                string.Equals($"{detected}js", framework, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(detected, $"{framework}js", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Whether the file already in the repository is byte-for-byte what would be written, ignoring
    /// only line-ending style.
    /// </summary>
    /// <remarks>
    /// This used to base64-decode its argument first, because GitHub's contents API returns files
    /// encoded. <see cref="IGitHubService.GetFileMetadataAsync"/> already decodes, so it was decoding
    /// plain text: every call threw <see cref="FormatException"/>, was swallowed, and returned false.
    /// The check therefore never once matched, and the "skip when unchanged" it guards never once
    /// ran — four consecutive deploys of one app produced four commits that changed nothing, in a
    /// user's own history, all sharing one message. A caught exception that returns the unsafe
    /// answer is invisible exactly the way this codebase keeps being bitten by.
    /// </remarks>
    private const int MaxDescribedLines = 12;

    /// <summary>
    /// A commit-message body listing the Dockerfile lines removed and added, comments left out.
    /// Empty when only comments or whitespace changed.
    /// </summary>
    private static string DescribeChangedInstructions(string? previous, string current)
    {
        static List<string> Instructions(string? content) =>
            (content ?? string.Empty)
                .Replace("\r\n", "\n")
                .Split('\n')
                .Select(line => line.Trim())
                .Where(line => line.Length > 0 && !line.StartsWith('#'))
                .ToList();

        var before = Instructions(previous);
        var after = Instructions(current);
        var removed = before.Except(after, StringComparer.Ordinal).Select(line => "- " + line);
        var added = after.Except(before, StringComparer.Ordinal).Select(line => "+ " + line);
        var changes = removed.Concat(added).ToList();
        if (changes.Count == 0)
        {
            return string.Empty;
        }

        var shown = changes.Take(MaxDescribedLines).ToList();
        if (changes.Count > shown.Count)
        {
            shown.Add($"... and {changes.Count - shown.Count} more changed lines");
        }

        return "\n\nChanged instructions:\n" + string.Join('\n', shown);
    }

    private static bool ContentMatches(string? existingContent, string desired) =>
        !string.IsNullOrEmpty(existingContent) &&
        string.Equals(
            existingContent.Replace("\r\n", "\n").TrimEnd(),
            desired.Replace("\r\n", "\n").TrimEnd(),
            StringComparison.Ordinal);

    /// <summary>
    /// Looks in each immediate subdirectory for a csproj, and returns the one that is a web project.
    /// A modular monolith puts its entry project beside the libraries it references, and only the
    /// entry uses the Web SDK -- picking the first csproj found would build a class library.
    /// </summary>
    private static string Normalize(string? path) =>
        path?.Trim().Replace('\\', '/').Trim('/') ?? string.Empty;
}
