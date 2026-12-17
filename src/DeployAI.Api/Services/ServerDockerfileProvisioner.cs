using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using DeployAI.Core.Deployments;
using DeployAI.Core.Deployments.Generation;
using DeployAI.Api.Services.Detection;
using DeployAI.Core.Detection;
using DeployAI.Infrastructure.Adapters;
using DeployAI.Infrastructure.Detection.Dotnet;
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
    /// <summary>
    /// The Dockerfile for a .NET server detection has bound (plan item 1.16): where the project is,
    /// which project file it publishes and what the build sees are the unit's answers at
    /// <paramref name="snapshot"/>'s commit, so nothing about the layout is asked of GitHub.
    /// </summary>
    /// <remarks>
    /// The only way in since plan item 1.41. The legacy method built the configured folder, found
    /// through the layout resolver: an API referencing <c>../../shared/Lib</c> (D7) got a build
    /// context that could not see <c>shared/</c> and failed restore, and a test project beside the app
    /// could be published instead of it (D6). The unit's build context is the lowest directory holding
    /// the app and everything it references (DD-3), and its manifest path names the exact project. With
    /// no unit, the caller generates nothing and says why.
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
    /// <param name="previousDockerfilePath">The repository path the target last built its Dockerfile
    /// from (<see cref="GeneratedDockerfileMove.PreviousPath"/>), or null. When it differs from where
    /// the Dockerfile is written now and the file there is DeployAt's, it is deleted in the same commit
    /// (plan item 2.15); a file DeployAt did not write is never deleted.</param>
    /// <param name="otherUnitsDockerfilePaths">Dockerfiles detection gave to other apps
    /// (<see cref="GeneratedDockerfileMove.OtherUnitsDockerfiles"/>): the previous path is never
    /// deleted when it is one of them.</param>
    /// <param name="workerStages">The workers that run this server's code (plan item 3.33,
    /// <c>WorkerStages.For</c>): DeployAt's Dockerfile gets one build stage per worker, rewritten every
    /// deploy; a user's Dockerfile is never written, and the result names the stages it lacks.</param>
    Task<ServerDockerfileResult?> EnsureDockerfileForUnitAsync(
        string githubToken,
        string owner,
        string repo,
        string branch,
        DeployableUnit unit,
        RepositorySnapshot snapshot,
        CancellationToken cancellationToken,
        Action<string>? declined = null,
        string? previousDockerfilePath = null,
        IReadOnlyCollection<string>? otherUnitsDockerfilePaths = null,
        IReadOnlyList<DockerfileProcessStages.ProcessStage>? workerStages = null);

    /// <summary>
    /// <see cref="EnsureDockerfileForUnitAsync"/> for a target whose deployed branch DeployAt may not commit
    /// to (a compose app): DeployAt's own Dockerfile, when out of date, is offered as a pull request into
    /// <paramref name="branch"/> (<see cref="DockerfileProvisionOutcome.Proposed"/>), and no new Dockerfile
    /// is created. A user's Dockerfile is never touched, as there.
    /// </summary>
    Task<ServerDockerfileResult?> ProposeDockerfileForUnitAsync(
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
    /// <remarks>
    /// Takes the bound unit's app directory and the framework the caller resolved for it, plus the
    /// commit to read at, rather than the unit itself (plan item 1.41): the caller merges the unit with
    /// what the target records (the user's own commands and output win), and that merged answer is what
    /// is built. Nothing here asks where the app is. It used to: the layout resolver descended from the
    /// configured directory and a framework check guessed whether the package.json it landed on was
    /// this site's, and a wrong guess built the API as the website.
    /// </remarks>
    /// <param name="appDirectory">The bound website unit's app root, repository-relative. The image is
    /// built from exactly this directory; a package.json anywhere else is not looked for.</param>
    /// <param name="framework">The unit's framework, or the one the target records. Not consulted to
    /// find the app -- the caller already decided which app this is.</param>
    /// <param name="readRef">The commit the deploy is pinned to, when there is one. The package.json
    /// and the lockfile the Dockerfile is generated from are read there rather than at
    /// <paramref name="branch"/>'s HEAD, which can be ahead of what Coolify builds. Who owns the
    /// existing Dockerfile, and the write, stay on <paramref name="branch"/>: that is where the commit
    /// lands. Null reads at <paramref name="branch"/>.</param>
    /// <param name="packageManager">The unit's package manager as detection named it (plan item 2.3).
    /// When given, the image installs with it and <paramref name="lockfileName"/> is taken as the
    /// answer to whether a lockfile is committed: nothing probes the repository for one. Null keeps
    /// the npm image and its <c>package-lock.json</c> probe, byte for byte what it was.</param>
    /// <param name="lockfileName">The committed lockfile's file name, or null when there is none.
    /// Read only when <paramref name="packageManager"/> is given.</param>
    /// <param name="workspaceRootDirectory">For a workspace member (plan item 2.10), the workspace root
    /// it installs from, repository-relative (<c>""</c> for the repository root). The image is then
    /// built with that root as its context, from the Dockerfile still written at
    /// <c>&lt;appDirectory&gt;/Dockerfile</c>; <paramref name="buildCommand"/> runs at the root and must
    /// already be filtered to this member. Null builds the app directory alone, as before.</param>
    /// <param name="previousDockerfilePath">As for <see cref="EnsureDockerfileForUnitAsync"/>: where the
    /// target last built from, so DeployAt's Dockerfile there is deleted when the site's base
    /// directory moved.</param>
    /// <param name="otherUnitsDockerfilePaths">Dockerfiles detection gave to other apps; never deleted.</param>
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
        string? readRef = null,
        string? packageManager = null,
        string? lockfileName = null,
        string? workspaceRootDirectory = null,
        string? previousDockerfilePath = null,
        IReadOnlyCollection<string>? otherUnitsDockerfilePaths = null,
        bool copyTreeBeforeInstall = false,
        string? releaseCommand = null);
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
/// <param name="CommitSha">The commit that wrote the file, or that removed DeployAt's old one, when
/// this call committed; null when nothing was committed.</param>
/// <param name="RemovedDockerfilePath">DeployAt's Dockerfile at the target's previous location, deleted
/// by <paramref name="CommitSha"/> because the build no longer uses it (plan item 2.15); null when
/// nothing was deleted.</param>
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
/// <param name="Healthcheck">For a user's own Dockerfile, what its final stage says about Docker's
/// HEALTHCHECK at the commit the deploy builds -- what gates the release while Coolify's own check is
/// off (plan item 2.17). <see cref="DockerfileHealthcheck.Unreadable"/> when DeployAt wrote the file or
/// could not read it.</param>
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
    int? DeclaredPort = null,
    string? RemovedDockerfilePath = null,
    DockerfileHealthcheck Healthcheck = DockerfileHealthcheck.Unreadable)
{
    /// <summary>The build stages the written or kept Dockerfile has for the workers it was asked about
    /// (plan item 3.33), in worker-name order; null when no workers were passed.</summary>
    public IReadOnlyList<string>? WorkerStages { get; init; }

    /// <summary>For a user's own Dockerfile, the worker stages it lacks; DeployAt never adds them to
    /// it. Null when the file is DeployAt's, or when it could not be read -- "could not look" is not
    /// "has none".</summary>
    public IReadOnlyList<string>? MissingWorkerStages { get; init; }

    /// <summary>For a user's own Dockerfile, the worker stage names it already uses for a stage of its
    /// own, outside DeployAt's section (plan item 4.11): neither present nor missing. DeployAt leaves
    /// that stage alone and skips its worker. Null when the file is DeployAt's or could not be read.</summary>
    public IReadOnlyList<string>? CollidingWorkerStages { get; init; }

    /// <summary>The pull request offering the update, for <see cref="DockerfileProvisionOutcome.Proposed"/>.</summary>
    public int? PullRequestNumber { get; init; }

    /// <summary>The pull request's page, for <see cref="DockerfileProvisionOutcome.Proposed"/>.</summary>
    public string? PullRequestUrl { get; init; }
}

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
    UserOwned,

    /// <summary>DeployAt's own file is out of date and may not be committed to the deployed branch (a compose
    /// app); the update is offered as a pull request, or one already open still offers it. Nothing on the
    /// deployed branch changed, so this deploy builds the file as it was.</summary>
    Proposed
}

/// <summary>
/// What the provisioner needs from a caller to delete DeployAt's Dockerfile when it moves (plan item
/// 2.15): where the target last built from, and which Dockerfiles detection gave to other apps.
/// </summary>
public static class GeneratedDockerfileMove
{
    /// <summary>
    /// The repository path of the Dockerfile <paramref name="config"/> last recorded
    /// (<see cref="DeployTargetConfig.RecordDockerfileBuild"/>); null when no Dockerfile build was
    /// recorded, so nothing can be said to have moved.
    /// </summary>
    /// <remarks>
    /// Only the recorded pair counts. A move made before 2.15 was never recorded anywhere, so its
    /// leftover is not found from here.
    /// </remarks>
    public static string? PreviousPath(DeployTargetConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (config.BuildContextDirectory is null || string.IsNullOrWhiteSpace(config.DockerfilePath))
        {
            return null;
        }

        var path = RepositoryPath.Combine(config.BuildContextDirectory.Trim('/'), config.DockerfilePath.Trim());
        return string.IsNullOrEmpty(path) ? null : path;
    }

    /// <summary>
    /// The Dockerfile paths <paramref name="result"/> gave to deployables other than
    /// <paramref name="unit"/>: a file one of them builds from is never this target's leftover.
    /// </summary>
    public static IReadOnlyCollection<string> OtherUnitsDockerfiles(DetectionResult? result, DeployableUnit unit)
    {
        ArgumentNullException.ThrowIfNull(unit);
        if (result is null)
        {
            return [];
        }

        return result.Deployables
            .Where(d => !(string.Equals(d.AppRoot, unit.AppRoot, StringComparison.Ordinal) &&
                          string.Equals(d.ManifestPath, unit.ManifestPath, StringComparison.Ordinal)))
            .Select(d => RepositoryPath.Normalize(d.Build.DockerfilePath.Value))
            .Where(path => !string.IsNullOrEmpty(path))
            .Select(path => path!)
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }
}

public sealed class ServerDockerfileProvisioner : IServerDockerfileProvisioner
{
    private readonly IGitHubService _gitHubService;
    private readonly ILogger<ServerDockerfileProvisioner> _logger;

    public ServerDockerfileProvisioner(
        IGitHubService gitHubService,
        ILogger<ServerDockerfileProvisioner> logger)
    {
        _gitHubService = gitHubService;
        _logger = logger;
    }

    public Task<ServerDockerfileResult?> EnsureDockerfileForUnitAsync(
        string githubToken,
        string owner,
        string repo,
        string branch,
        DeployableUnit unit,
        RepositorySnapshot snapshot,
        CancellationToken cancellationToken,
        Action<string>? declined = null,
        string? previousDockerfilePath = null,
        IReadOnlyCollection<string>? otherUnitsDockerfilePaths = null,
        IReadOnlyList<DockerfileProcessStages.ProcessStage>? workerStages = null) =>
        EnsureCoreAsync(githubToken, owner, repo, branch, unit, snapshot, cancellationToken, declined,
            previousDockerfilePath, otherUnitsDockerfilePaths, workerStages, viaPullRequest: false);

    public Task<ServerDockerfileResult?> ProposeDockerfileForUnitAsync(
        string githubToken,
        string owner,
        string repo,
        string branch,
        DeployableUnit unit,
        RepositorySnapshot snapshot,
        CancellationToken cancellationToken,
        Action<string>? declined = null) =>
        EnsureCoreAsync(githubToken, owner, repo, branch, unit, snapshot, cancellationToken, declined,
            viaPullRequest: true);

    private async Task<ServerDockerfileResult?> EnsureCoreAsync(
        string githubToken,
        string owner,
        string repo,
        string branch,
        DeployableUnit unit,
        RepositorySnapshot snapshot,
        CancellationToken cancellationToken,
        Action<string>? declined = null,
        string? previousDockerfilePath = null,
        IReadOnlyCollection<string>? otherUnitsDockerfilePaths = null,
        IReadOnlyList<DockerfileProcessStages.ProcessStage>? workerStages = null,
        bool viaPullRequest = false)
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
        if (!DotnetUnitBuild.IsDotnetManifest(manifestPath))
        {
            return null;
        }

        var buildRoot = RepositoryPath.Normalize(unit.Build.BuildContext.Value) ?? string.Empty;

        if (unit.Build.Builder.Value == Builder.UserDockerfile)
        {
            return UsersOwnDockerfile(owner, repo, unit, snapshot, buildRoot, Decline, workerStages);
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
        var (spaNodeMajor, spaNodeLine) = DotnetServerDockerfile.BuildsSpaDuringPublish(csproj.Text)
            ? ResolveSpaNodeMajor(snapshot, buildRoot, DotnetServerDockerfile.SpaDirectory(projectDir, csproj.Text))
            : (null, null);
        // Plan item 3.33: one stage per worker, applied to the generator's output every deploy -- the
        // same "regenerate, commit only on change" as the rest of the file, so a worker added, renamed
        // or removed reaches an existing app's Dockerfile on its next deploy. With no workers the text
        // is byte-identical, so an app without workers never gets a commit from this.
        var versions = DotnetImageVersions.Resolve(snapshot, manifestPath, buildRoot);
        var dockerfileContent = DockerfileProcessStages.Apply(
            DotnetServerDockerfile.Build(buildRoot, projectDir, csproj.Text, fileName, spaNodeMajor, versions),
            workerStages ?? []);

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
            dockerfileLocation: location,
            previousDockerfilePath: previousDockerfilePath,
            otherUnitsDockerfilePaths: otherUnitsDockerfilePaths,
            workerStages: workerStages,
            viaPullRequest: viaPullRequest);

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

        // Which .NET the image is on, and from which file, whenever the project file alone would not say:
        // a silent default of .NET 8 is how Applyat's net10.0 app (framework in Directory.Build.props)
        // failed with no SDK installed.
        if (versions.WorthSaying)
        {
            result = result with
            {
                Notice = string.IsNullOrWhiteSpace(result.Notice) ? versions.Line : $"{result.Notice} {versions.Line}"
            };
        }

        if (spaNodeLine is not null)
        {
            // The notice is what reaches the deploy log on every deploy (LogDockerfileNoticeAsync), so
            // the Node a SPA is built with is said where the user reads, not only in the server log.
            result = result with
            {
                Notice = string.IsNullOrWhiteSpace(result.Notice) ? spaNodeLine : $"{result.Notice} {spaNodeLine}"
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
    /// The Node major a .NET SPA's build stage uses (plan item 2.21), and the deploy-log line saying
    /// where it came from: <c>engines.node</c> in the SPA's <c>package.json</c>, else its
    /// <c>.nvmrc</c> or <c>.node-version</c>, else <see cref="DotnetServerDockerfile.SpaBuildNodeMajor"/>.
    /// Read from the snapshot detection read at the pinned commit, never from GitHub. A null major
    /// means the generator's default; a null line means nothing to say (a SpaRoot outside the build
    /// context, which the image cannot build from anyway, keeps today's behaviour).
    /// </summary>
    /// <remarks>
    /// Fixture 10 shape: an Angular ClientApp that only builds under Node 20 failed inside a Node 22
    /// stage, though its package.json said so. A file the snapshot listed but could not read stops the
    /// walk with a could-not-read line: reading the next file instead would build under a Node the
    /// unread one may contradict, and telling the user it "declares nothing" would be a false negative.
    /// </remarks>
    internal static (int? Major, string? Line) ResolveSpaNodeMajor(
        RepositorySnapshot snapshot, string buildRoot, string? spaDir)
    {
        if (spaDir is null || !RepositoryPath.IsUnder(spaDir, buildRoot))
        {
            return (null, null);
        }

        var fallback = DotnetServerDockerfile.SpaBuildNodeMajor;
        var packageJson = RepositoryPath.Combine(spaDir, "package.json")!;
        string? unparsed = null;
        foreach (var file in new[] { packageJson, RepositoryPath.Combine(spaDir, ".nvmrc")!, RepositoryPath.Combine(spaDir, ".node-version")! })
        {
            var state = snapshot.Lookup(file);
            if (state == PathState.Absent)
            {
                continue;
            }

            if (!snapshot.TryReadText(file, out var text))
            {
                return (null, $"The SPA build uses Node {fallback}: {file} could not be read ({state}).");
            }

            var major = file == packageJson ? SsrFrontendDockerfile.ResolveNodeMajor(text) : ParseNodeVersionFile(text);
            if (major is null)
            {
                if (file != packageJson && !string.IsNullOrWhiteSpace(text))
                {
                    var named = text.Trim().Split('\n', 2)[0].Trim();
                    unparsed ??= $" {file} names '{(named.Length > 40 ? named[..40] + "..." : named)}', which is not a Node version number.";
                }

                continue;
            }

            return major is >= DotnetServerDockerfile.MinSpaNodeMajor and <= DotnetServerDockerfile.MaxSpaNodeMajor
                ? (major, $"The SPA build uses Node {major}, from {file}.")
                : (null, $"The SPA build uses Node {fallback}: {file} asks for Node {major}, which has no bookworm-slim image.");
        }

        return (null, $"The SPA build uses Node {fallback}: {packageJson} declares no engines.node.{unparsed}");
    }

    /// <summary>
    /// The major in an <c>.nvmrc</c> or <c>.node-version</c>: its first line, a leading <c>v</c>
    /// allowed (<c>v18.19.0</c>, <c>20</c>). Names such as <c>lts/*</c> or <c>node</c> resolve to a
    /// release only at install time, so they give no major.
    /// </summary>
    private static int? ParseNodeVersionFile(string text)
    {
        var line = text.Split('\n', 2)[0].Trim();
        var match = Regex.Match(line, @"^v?(\d+)(\.\d+){0,2}$", RegexOptions.IgnoreCase);
        return match.Success && int.TryParse(match.Groups[1].Value, out var major) ? major : null;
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
        string owner, string repo, DeployableUnit unit, RepositorySnapshot snapshot, string buildRoot,
        Func<string, ServerDockerfileResult?> decline,
        IReadOnlyList<DockerfileProcessStages.ProcessStage>? workerStages)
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

        // Read from the snapshot detection read, at the pinned commit -- never a second GitHub read. A
        // file the snapshot listed but holds no text for is "could not look", not "declares none".
        var readable = snapshot.TryReadText(dockerfilePath, out var text);
        var healthcheck = readable
            ? GeneratedDockerfile.DeclaredHealthcheck(text)
            : DockerfileHealthcheck.Unreadable;

        var stages = UserWorkerStages(readable ? text : null, workerStages);
        if (stages.Unreadable)
        {
            notice += $" DeployAt could not read {dockerfilePath} at this commit, so it cannot tell whether it has a stage for "
                      + $"the worker(s) {string.Join(", ", workerStages!.Select(w => $"'{w.ServiceName}'"))}.";
        }

        notice += CollidesNotice(stages.Collides, workerStages);

        return new ServerDockerfileResult(
            buildRoot, "/" + relative, port, DockerfileProvisionOutcome.UserOwned, Notice: notice,
            DeclaredPort: declaredPort, Healthcheck: healthcheck)
        {
            WorkerStages = stages.Present,
            MissingWorkerStages = stages.Missing,
            CollidingWorkerStages = stages.Collides
        };
    }

    /// <summary>
    /// Which worker stages a user's Dockerfile has, lacks, and already uses for a stage of its own, on
    /// its text at the commit the deploy builds. Never written: the user's file is theirs. A stage of
    /// the worker's name outside DeployAt's section is the user's (<see cref="DockerfileProcessStages.OwnerOf"/>,
    /// plan item 4.11), so it is neither present nor missing but <c>Collides</c>: its worker is skipped.
    /// All null when no workers were asked about, and when the text could not be read (<c>Unreadable</c>),
    /// because "could not look" must not read as "the stage is missing".
    /// </summary>
    private static (IReadOnlyList<string>? Present, IReadOnlyList<string>? Missing, IReadOnlyList<string>? Collides, bool Unreadable) UserWorkerStages(
        string? builtText, IReadOnlyList<DockerfileProcessStages.ProcessStage>? workerStages)
    {
        if (workerStages is not { Count: > 0 })
        {
            return (null, null, null, false);
        }

        if (builtText is null)
        {
            return (null, null, null, true);
        }

        // The names Apply gives, suffixes included, so a worker whose slug collides with another's is
        // looked up under the stage it would actually build.
        var owners = workerStages
            .OrderBy(w => w.ServiceName, StringComparer.Ordinal)
            .Select(w => DockerfileProcessStages.StageNameAmong(workerStages, w.ServiceName))
            .Select(name => (Name: name, Owner: DockerfileProcessStages.OwnerOf(builtText, name)))
            .ToList();
        return (owners.Where(o => o.Owner == DockerfileProcessStages.StageOwner.DeployAt).Select(o => o.Name).ToList(),
                owners.Where(o => o.Owner == DockerfileProcessStages.StageOwner.None).Select(o => o.Name).ToList(),
                owners.Where(o => o.Owner == DockerfileProcessStages.StageOwner.User).Select(o => o.Name).ToList(),
                false);
    }

    /// <summary>The notice's sentence naming each worker whose stage name the user's own stage holds,
    /// and why it is skipped; empty when there are none.</summary>
    private static string CollidesNotice(
        IReadOnlyList<string>? collides, IReadOnlyList<DockerfileProcessStages.ProcessStage>? workerStages)
    {
        if (collides is not { Count: > 0 } || workerStages is null)
        {
            return string.Empty;
        }

        return string.Concat(collides.Select(stage =>
        {
            var worker = workerStages.FirstOrDefault(w =>
                string.Equals(DockerfileProcessStages.StageNameAmong(workerStages, w.ServiceName), stage, StringComparison.Ordinal));
            return $" Your Dockerfile already has its own stage named '{stage}', so DeployAt left it as it is and does not deploy "
                   + $"the worker '{worker?.ServiceName ?? stage}': building that stage might run something other than the worker's command.";
        }));
    }

    /// <summary>
    /// The worker stages DeployAt's own section of <paramref name="dockerfile"/> builds, in order: the
    /// named stages after <see cref="DockerfileProcessStages.SectionBegin"/>.
    /// </summary>
    private static IReadOnlyList<string> SectionStages(string? dockerfile)
    {
        if (dockerfile is null)
        {
            return [];
        }

        var begin = dockerfile.IndexOf(DockerfileProcessStages.SectionBegin, StringComparison.Ordinal);
        return begin < 0 ? [] : DockerfileProcessStages.StageNames(dockerfile[begin..]);
    }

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
        string? readRef = null,
        string? packageManager = null,
        string? lockfileName = null,
        string? workspaceRootDirectory = null,
        string? previousDockerfilePath = null,
        IReadOnlyCollection<string>? otherUnitsDockerfilePaths = null,
        bool copyTreeBeforeInstall = false,
        string? releaseCommand = null)
    {
        var appDir = Normalize(appDirectory);

        // What the app is made of is read where the deploy builds: the pinned commit, not branch
        // HEAD. A push between trigger and build moved HEAD ahead, and the Dockerfile was generated
        // from a package.json (its Node engine, its lockfile, its start script) the build never saw.
        var sourceRef = string.IsNullOrWhiteSpace(readRef) ? branch : readRef;

        // The build context is the directory holding the package.json the image installs: the bound
        // unit's own. Nothing is listed and nothing is descended into -- detection already said where
        // the app is, and a second answer here is how a target at "apps" once built "apps/web" on a
        // guess, or a repository's API in place of its website.
        var packageJsonPath = string.IsNullOrEmpty(appDir) ? "package.json" : $"{appDir}/package.json";
        var packageJson = await _gitHubService.GetFileContentAsync(
            githubToken, owner, repo, packageJsonPath, sourceRef, cancellationToken);
        if (string.IsNullOrWhiteSpace(packageJson))
        {
            // Not a Node app at the unit's directory, or not readable there. Correct to do nothing,
            // and worth saying where it looked -- "no package.json" without a path is unactionable.
            _logger.LogInformation(
                "No package.json at {Path} in {Owner}/{Repo}@{Ref} for the bound {Framework} site; "
                + "leaving the website on its current build pack.",
                packageJsonPath, owner, repo, sourceRef, framework ?? "website");
            return null;
        }

        // DD-2: a caller that names the manager got it from detection, which already read the tree at
        // this commit -- including whether a lockfile is committed. Asking GitHub again is a second
        // answer to the same question, and for pnpm or bun the wrong question. Only a caller with no
        // detection answer falls back to the npm probe, which keeps its output what it always was.
        bool hasLockfile;
        if (packageManager is null)
        {
            var lockPath = string.IsNullOrEmpty(appDir) ? "package-lock.json" : $"{appDir}/package-lock.json";
            hasLockfile = !string.IsNullOrWhiteSpace(await _gitHubService.GetFileContentAsync(
                githubToken, owner, repo, lockPath, sourceRef, cancellationToken));
        }
        else
        {
            hasLockfile = !string.IsNullOrWhiteSpace(lockfileName);
        }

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

        if (workspaceRootDirectory is not null)
        {
            return await EnsureWorkspaceMemberDockerfileAsync(
                githubToken, owner, repo, branch, sourceRef, appDir, Normalize(workspaceRootDirectory), packageJson,
                buildTimeEnvKeys, buildCommand, startCommand, outputDirectory,
                packageManager ?? PackageManagerNames.Npm, lockfileName, cancellationToken,
                previousDockerfilePath, otherUnitsDockerfilePaths);
        }

        var dockerfileContent = SsrFrontendDockerfile.Build(
            packageJson,
            hasLockfile,
            buildTimeEnvKeys,
            buildCommand,
            startCommand,
            installCommand,
            outputDirectory,
            packageManager ?? PackageManagerNames.Npm,
            lockfileName,
            copyTreeBeforeInstall,
            releaseCommand);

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
            builtRef: sourceRef,
            previousDockerfilePath: previousDockerfilePath,
            otherUnitsDockerfilePaths: otherUnitsDockerfilePaths);

        // The site root: the static image serves index.html there and a server-rendered app renders
        // or redirects it, and Coolify passes 2xx and 3xx. Both runtime stages are alpine, whose busybox
        // wget runs the check. A user's own image is neither known to answer there nor to have wget.
        return result.Outcome == DockerfileProvisionOutcome.UserOwned
            ? result
            : result with { HealthCheckPath = "/", HealthEndpoint = HealthEndpointStatus.Found };
    }

    /// <summary>
    /// A workspace member's image (plan item 2.10): built with the workspace root as its context, from
    /// the Dockerfile at <c>&lt;appDir&gt;/Dockerfile</c> -- where the app-directory image of every
    /// existing member app already is, so nothing moves and the switch is one Dockerfile commit.
    /// </summary>
    /// <remarks>
    /// A user's own Dockerfile there was written for the app directory as its context, so it keeps
    /// that context: widening it to the root would change what its COPY lines see.
    /// </remarks>
    private async Task<ServerDockerfileResult?> EnsureWorkspaceMemberDockerfileAsync(
        string githubToken,
        string owner,
        string repo,
        string branch,
        string sourceRef,
        string appDir,
        string rootDir,
        string appPackageJson,
        IReadOnlyList<string> buildTimeEnvKeys,
        string? buildCommand,
        string? startCommand,
        string? outputDirectory,
        string packageManager,
        string? lockfileName,
        CancellationToken cancellationToken,
        string? previousDockerfilePath,
        IReadOnlyCollection<string>? otherUnitsDockerfilePaths)
    {
        var appRelative = rootDir.Length == 0
            ? appDir
            : appDir.StartsWith(rootDir + "/", StringComparison.Ordinal) ? appDir[(rootDir.Length + 1)..] : null;
        if (string.IsNullOrEmpty(appRelative) || string.IsNullOrWhiteSpace(buildCommand))
        {
            // The caller decides membership from detection; this is the guard against a root that does
            // not contain the app, or a member with nothing to run at the root.
            _logger.LogWarning(
                "{Owner}/{Repo}: {AppDir} is not a buildable member of the workspace at '{Root}'; "
                + "leaving the website on its current build pack.",
                owner, repo, appDir, rootDir);
            return null;
        }

        var rootPackageJsonPath = rootDir.Length == 0 ? "package.json" : $"{rootDir}/package.json";
        var rootPackageJson = await _gitHubService.GetFileContentAsync(
            githubToken, owner, repo, rootPackageJsonPath, sourceRef, cancellationToken);

        var dockerfileContent = SsrFrontendDockerfile.BuildWorkspaceMember(
            appPackageJson,
            rootPackageJson,
            appRelative,
            packageManager,
            lockfileName,
            buildCommand,
            startCommand,
            outputDirectory,
            buildTimeEnvKeys);

        var nodeMajor = SsrFrontendDockerfile.ResolveNodeMajor(appPackageJson)
                        ?? SsrFrontendDockerfile.ResolveNodeMajorOrDefault(rootPackageJson);

        var result = await WriteUnlessUserOwnedAsync(
            githubToken,
            owner,
            repo,
            branch,
            rootDir,
            dockerfileContent,
            SsrFrontendDockerfile.ContainerPort,
            nodeMajor,
            purpose: "for the website build",
            cancellationToken,
            builtRef: sourceRef,
            dockerfileLocation: $"{appRelative}/Dockerfile",
            previousDockerfilePath: previousDockerfilePath,
            otherUnitsDockerfilePaths: otherUnitsDockerfilePaths);

        return result.Outcome == DockerfileProvisionOutcome.UserOwned
            ? result with { BaseDirectory = appDir, DockerfileLocation = "/Dockerfile" }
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
        string dockerfileLocation = "Dockerfile",
        string? previousDockerfilePath = null,
        IReadOnlyCollection<string>? otherUnitsDockerfilePaths = null,
        IReadOnlyList<DockerfileProcessStages.ProcessStage>? workerStages = null,
        bool viaPullRequest = false)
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
            var builtText = await UserDockerfileAtBuiltRefAsync(
                githubToken, owner, repo, dockerfilePath, branch, builtRef, existing!.Content, cancellationToken);
            var declaredPort = GeneratedDockerfile.ResolveExposedPort(builtText);
            var port = declaredPort ?? generatedPort;
            var notice =
                $"Using your Dockerfile at {dockerfilePath}; DeployAt did not change it. "
                + "To have DeployAt generate and maintain it instead, delete the file.";

            _logger.LogInformation(
                "{Path} in {Owner}/{Repo}@{Branch} is not DeployAt's; building from it unchanged on port {Port}.",
                dockerfilePath, owner, repo, branch, port);

            var userStages = UserWorkerStages(builtText, workerStages);
            notice += CollidesNotice(userStages.Collides, workerStages);
            return new ServerDockerfileResult(
                buildDirectory, coolifyLocation, port, DockerfileProvisionOutcome.UserOwned, nodeMajor, notice,
                DeclaredPort: declaredPort,
                Healthcheck: GeneratedDockerfile.DeclaredHealthcheck(builtText))
            {
                WorkerStages = userStages.Present,
                MissingWorkerStages = userStages.Missing,
                CollidingWorkerStages = userStages.Collides
            };
        }

        // Every generator emits the marker itself; this only guarantees nothing this method writes
        // can lack it, which would turn DeployAt's file into the user's on the next read.
        var dockerfileContent = GeneratedDockerfile.WithMarker(generatedContent);

        // The stages DeployAt's file builds for the workers it was asked about (plan item 3.33). Read
        // from the content, not re-derived, so a collision suffix Apply chose is what the caller sees.
        var newStages = SectionStages(dockerfileContent);
        IReadOnlyList<string>? reportedStages = workerStages is null ? null : newStages;

        if (viaPullRequest)
        {
            return await ProposeByPullRequestAsync(
                githubToken, owner, repo, branch, buildDirectory, dockerfilePath, coolifyLocation, existing,
                ownership, dockerfileContent, generatedPort, nodeMajor, purpose, reportedStages, cancellationToken);
        }

        var orphan = await FindOrphanedDockerfileAsync(
            githubToken, owner, repo, branch, dockerfilePath, previousDockerfilePath, otherUnitsDockerfilePaths,
            cancellationToken);

        // Unchanged means no commit. Without this every redeploy appended a commit to the user's
        // history that changed nothing.
        if (existing is not null && ContentMatches(existing.Content, dockerfileContent))
        {
            if (orphan is null)
            {
                return new ServerDockerfileResult(
                    buildDirectory, coolifyLocation, generatedPort, DockerfileProvisionOutcome.Unchanged, nodeMajor)
                {
                    WorkerStages = reportedStages
                };
            }

            // The new file is current but DeployAt's old one is still there: a deploy that moved it
            // stopped between the two, or the old file came back. Cleaned up now, because a fix that
            // only runs on the deploy that made the move never reaches a repository that already moved.
            var removal = await _gitHubService.CommitChangesAsync(
                githubToken,
                owner,
                repo,
                branch,
                $"Remove DeployAt's old Dockerfile at {orphan.Value.Path}; the build uses {dockerfilePath}",
                [],
                [orphan.Value.Path],
                cancellationToken);

            return new ServerDockerfileResult(
                buildDirectory, coolifyLocation, generatedPort, DockerfileProvisionOutcome.Unchanged, nodeMajor,
                CommitSha: removal, RemovedDockerfilePath: orphan.Value.Path)
            {
                WorkerStages = reportedStages
            };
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

        // A worker added or removed changes what the build produces for another application, so the
        // subject says so rather than leaving it to the instruction diff in the body.
        var stageChange = DescribeWorkerStageChange(SectionStages(existing?.Content), newStages, workerStages);
        message += stageChange;

        // The subject says which file; the body says what the build now does differently. A
        // generator change reaches every existing app as one of these commits, and a bare "Update
        // Dockerfile" in someone's history names nothing (the first was adding curl for Coolify's
        // health check, to every .NET server at once).
        if (existing is not null)
        {
            message += DescribeChangedInstructions(existing.Content, dockerfileContent);
        }

        if (orphan is { } moved)
        {
            // One commit writes the new file and deletes the old one. Two commits would leave one in
            // the user's history holding both generated Dockerfiles, and the deploy is pinned to a
            // single commit -- the one that has the new file and not the old.
            var moveMessage =
                $"Move Dockerfile {purpose} from {moved.Path} to {dockerfilePath} (generated by DeployAt){stageChange}"
                + $"\n\nRemoved {moved.Path}: DeployAt generated it, and the build now runs from {DisplayDirectory(buildDirectory)}."
                + DescribeChangedInstructions(existing?.Content ?? moved.Content, dockerfileContent);

            var moveSha = await _gitHubService.CommitChangesAsync(
                githubToken,
                owner,
                repo,
                branch,
                moveMessage,
                [(dockerfilePath, dockerfileContent)],
                [moved.Path],
                cancellationToken);

            return new ServerDockerfileResult(
                buildDirectory,
                coolifyLocation,
                generatedPort,
                existing is null ? DockerfileProvisionOutcome.Created : DockerfileProvisionOutcome.Updated,
                nodeMajor,
                CommitSha: moveSha,
                RemovedDockerfilePath: moved.Path)
            {
                WorkerStages = reportedStages
            };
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
            CommitSha: commitSha)
        {
            WorkerStages = reportedStages
        };
    }

    /// <summary>
    /// DeployAt's Dockerfile, regenerated, offered as one pull request into <paramref name="branch"/> rather
    /// than committed to it. Only a file DeployAt already wrote is updated: a compose app builds whatever its
    /// compose file names, and a Dockerfile DeployAt wrote there is the one it builds, where a new one at a
    /// path of DeployAt's choosing might be built by nothing.
    /// </summary>
    /// <remarks>
    /// Internhub (2026-12-11): a compose app's server Dockerfile was written once, before DeployAt's .NET
    /// image applied EF migrations, and compose apps were never regenerated -- so its new database stayed
    /// empty. The deployed branch is not written: a compose build is not pinned to a commit DeployAt chose,
    /// and the standing rule prefers a pull request. One PR per path, found by its head branch and updated
    /// in place, so every deploy finds the one the last opened and an unchanged file writes nothing.
    /// </remarks>
    private async Task<ServerDockerfileResult> ProposeByPullRequestAsync(
        string token,
        string owner,
        string repo,
        string branch,
        string buildDirectory,
        string dockerfilePath,
        string coolifyLocation,
        GitHubFileMetadata? existing,
        DockerfileOwnership ownership,
        string dockerfileContent,
        int generatedPort,
        int? nodeMajor,
        string purpose,
        IReadOnlyList<string>? reportedStages,
        CancellationToken cancellationToken)
    {
        ServerDockerfileResult Unchanged(string? notice = null) =>
            new(buildDirectory, coolifyLocation, generatedPort, DockerfileProvisionOutcome.Unchanged, nodeMajor, notice)
            {
                WorkerStages = reportedStages
            };

        if (existing is null)
        {
            return Unchanged(
                $"DeployAt has no Dockerfile at {dockerfilePath} to keep up to date; the build uses your compose file as it is.");
        }

        if (ContentMatches(existing.Content, dockerfileContent))
        {
            return Unchanged();
        }

        var head = GeneratedDeploymentFilePathRules.GeneratedDockerfileBranchPrefix + PathHash(dockerfilePath);
        if (!GeneratedDeploymentFilePathRules.IsAllowedPullRequestDockerfileWrite(dockerfilePath, head, branch))
        {
            return Unchanged($"{dockerfilePath} is not a Dockerfile DeployAt may change by pull request into {branch}.");
        }

        var changes = DescribeChangedInstructions(existing.Content, dockerfileContent);
        var subject = ownership == DockerfileOwnership.DeployAtLegacy
            ? $"Update Dockerfile {purpose} and mark it as generated by DeployAt"
            : $"Update Dockerfile {purpose} (generated by DeployAt)";
        var files = new List<(string Path, string Content)> { (dockerfilePath, dockerfileContent) };

        ServerDockerfileResult Proposed(int number, string url) =>
            new(buildDirectory, coolifyLocation, generatedPort, DockerfileProvisionOutcome.Proposed, nodeMajor)
            {
                WorkerStages = reportedStages,
                PullRequestNumber = number,
                PullRequestUrl = url
            };

        var open = await _gitHubService.FindOpenPullRequestAsync(token, owner, repo, branch, head, cancellationToken);
        if (open is not null && string.Equals(open.Head?.Ref, head, StringComparison.Ordinal))
        {
            var onHead = await _gitHubService.GetFileMetadataAsync(token, owner, repo, dockerfilePath, head, cancellationToken);
            if (onHead is null || !ContentMatches(onHead.Content, dockerfileContent))
            {
                var updated = await _gitHubService.CommitChangesAsync(
                    token, owner, repo, head, subject + changes, files, [], cancellationToken);
                if (updated is null)
                {
                    return Unchanged($"GitHub refused the update to pull request #{open.Number}, so {dockerfilePath} stays as it is.");
                }
            }

            return Proposed(open.Number, open.HtmlUrl);
        }

        var baseSha = await _gitHubService.GetBranchHeadShaAsync(token, owner, repo, branch, cancellationToken);
        if (string.IsNullOrWhiteSpace(baseSha))
        {
            return Unchanged($"The head of {branch} could not be read, so no pull request was opened for {dockerfilePath}.");
        }

        // A branch left behind by a closed pull request already exists; creating it then fails, and the
        // commit below still lands on it, since it is DeployAt's own branch.
        await _gitHubService.CreateBranchAsync(token, owner, repo, head, baseSha, cancellationToken);
        var commit = await _gitHubService.CommitChangesAsync(
            token, owner, repo, head, subject + changes, files, [], cancellationToken);
        if (commit is null)
        {
            return Unchanged($"GitHub refused the commit to {head}, so no pull request was opened for {dockerfilePath}.");
        }

        var pull = await _gitHubService.CreatePullRequestAsync(
            token, owner, repo,
            $"Update DeployAt's Dockerfile at {dockerfilePath}",
            head, branch,
            $"""
            DeployAt generated `{dockerfilePath}` and keeps it up to date. Your app deploys as a Docker Compose app,
            which builds this branch exactly as it is, so DeployAt offers the update here instead of committing it.

            Until this is merged, deploys keep building the file as it was.
            """ + changes,
            cancellationToken);
        return pull is null
            ? Unchanged($"GitHub would not open the pull request from {head} into {branch}, so {dockerfilePath} stays as it is.")
            : Proposed(pull.Number, pull.HtmlUrl);
    }

    /// <summary>The first 8 hex characters of the SHA-256 of a path: one pull-request branch per Dockerfile.</summary>
    private static string PathHash(string path) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(path)))[..8]
            .ToLowerInvariant();

    /// <summary>
    /// The commit-subject suffix for a changed set of worker stages: <c> with build stage(s) ... for
    /// worker(s) ...</c>, or <c> without worker stages</c> when the last one went; empty when the set
    /// is what it was.
    /// </summary>
    private static string DescribeWorkerStageChange(
        IReadOnlyList<string> before,
        IReadOnlyList<string> after,
        IReadOnlyList<DockerfileProcessStages.ProcessStage>? workerStages)
    {
        if (before.SequenceEqual(after, StringComparer.Ordinal))
        {
            return string.Empty;
        }

        if (after.Count == 0)
        {
            return " without worker stages";
        }

        var workers = (workerStages ?? [])
            .Select(w => w.ServiceName)
            .OrderBy(n => n, StringComparer.Ordinal);
        return $" with build stage(s) {string.Join(", ", after)} for worker(s) {string.Join(", ", workers)}";
    }

    /// <summary>
    /// DeployAt's Dockerfile at <paramref name="previousDockerfilePath"/>, when the build no longer uses
    /// it and it may be deleted; null when there is nothing to remove.
    /// </summary>
    /// <remarks>
    /// Plan item 2.15. A build context that moved (a .NET server widened to the repository root, a
    /// website whose base directory changed) used to leave DeployAt's file at the old place: nothing
    /// built it, the user could not tell which of two generated Dockerfiles Coolify used, and detection
    /// read the marked leftover as that directory's own. Read at the branch head, where the commit
    /// lands. Kept when it is the user's (whatever the caller believes), when detection gave that
    /// path to another app, or when it could not be read -- "could not look" is not "safe to delete".
    /// </remarks>
    private async Task<(string Path, string Content)?> FindOrphanedDockerfileAsync(
        string githubToken,
        string owner,
        string repo,
        string branch,
        string dockerfilePath,
        string? previousDockerfilePath,
        IReadOnlyCollection<string>? otherUnitsDockerfilePaths,
        CancellationToken cancellationToken)
    {
        var previous = RepositoryPath.Normalize(previousDockerfilePath);
        if (string.IsNullOrEmpty(previous) ||
            string.Equals(previous, RepositoryPath.Normalize(dockerfilePath), StringComparison.Ordinal))
        {
            return null;
        }

        if (otherUnitsDockerfilePaths?.Any(path =>
                string.Equals(RepositoryPath.Normalize(path), previous, StringComparison.Ordinal)) == true)
        {
            _logger.LogInformation(
                "Left {OldPath} in place: detection gave it to another app in {Owner}/{Repo}.", previous, owner, repo);
            return null;
        }

        GitHubFileMetadata? old;
        try
        {
            old = await _gitHubService.GetFileMetadataAsync(
                githubToken, owner, repo, previous, branch, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(
                ex, "Left {OldPath} in place: it could not be read on {Owner}/{Repo}@{Branch}.", previous, owner, repo, branch);
            return null;
        }

        if (old is null || GeneratedDockerfile.Classify(old.Content) == DockerfileOwnership.Absent)
        {
            return null;
        }

        if (!GeneratedDeploymentFilePathRules.IsAllowedDeletion(previous, old.Content))
        {
            _logger.LogInformation("Left {OldPath} in place: DeployAt did not write it.", previous);
            return null;
        }

        return (previous, old.Content);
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

    private static string Normalize(string? path) =>
        path?.Trim().Replace('\\', '/').Trim('/') ?? string.Empty;
}
