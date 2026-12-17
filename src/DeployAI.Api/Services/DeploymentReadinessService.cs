using System.Net;
using System.Text;
using DeployAI.Api.Services.Detection;
using DeployAI.Core.Deployments;
using DeployAI.Core.Detection;
using DeployAI.Core.Security;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.Detection.Dotnet;
using DeployAI.Infrastructure.GitHub;
using Microsoft.EntityFrameworkCore;

namespace DeployAI.Api.Services;

/// <summary>Implements repo/project split-origin readiness scanning by fetching the relevant files from GitHub and evaluating them via <see cref="SplitOriginReadinessEvaluator"/>.</summary>
public sealed class DeploymentReadinessService : IDeploymentReadinessService
{
    private readonly DeployAIDbContext _db;
    private readonly IGitHubService _gitHubService;
    private readonly IRepositoryGraphScanner _graphScanner;
    private readonly IDetectionService _detection;
    private readonly IEncryptionService _encryption;
    private readonly HttpClient _httpClient;
    private readonly ILogger<DeploymentReadinessService> _logger;

    public DeploymentReadinessService(
        DeployAIDbContext db,
        IGitHubService gitHubService,
        IRepositoryGraphScanner graphScanner,
        IDetectionService detection,
        IEncryptionService encryption,
        IHttpClientFactory httpClientFactory,
        ILogger<DeploymentReadinessService> logger)
    {
        _logger = logger;
        _db = db;
        _gitHubService = gitHubService;
        _graphScanner = graphScanner;
        _detection = detection;
        _encryption = encryption;
        _httpClient = httpClientFactory.CreateClient();
        _httpClient.Timeout = TimeSpan.FromSeconds(10);
    }

    public async Task<DeploymentReadinessResult> ScanRepositoryAsync(
        string accessToken,
        string owner,
        string repo,
        string gitRef,
        IReadOnlyList<DeploymentPlanPart> parts,
        CancellationToken cancellationToken)
    {
        var commitSha = await ResolveGitRefAsync(accessToken, owner, repo, gitRef, cancellationToken);
        var usesSplitOrigin = SplitOriginDetection.PlanUsesSplitOrigin(parts);
        var usesCompose = SplitOriginDetection.PlanUsesSingleOriginCompose(parts);

        // Most repos have at most one (website, server) pair, in which case this falls back to
        // the original single-pair resolution below. A repo can define two complete pairs at once
        // (e.g. Vercel+Railway alongside a Coolify+Coolify full stack); FindWebsitePart/FindServerPart
        // would silently scan only the first pair found and never flag missing files for the other.
        var pairs = SplitOriginDetection.ResolveProviderPairs(parts);
        if (pairs.Count > 1)
        {
            return await EvaluatePairsAsync(
                pairs,
                commitSha,
                accessToken,
                owner,
                repo,
                commitSha ?? gitRef,
                resolveProbeUrl: null,
                cancellationToken);
        }

        var website = SplitOriginDetection.FindWebsitePart(parts);
        var server = SplitOriginDetection.FindServerPart(parts);

        if ((!usesSplitOrigin && !usesCompose) || website is null || server is null)
        {
            return new DeploymentReadinessResult(
                IsReady: true,
                CommitSha: commitSha,
                UsesSplitOrigin: false,
                MissingFiles: [],
                Warnings: []);
        }

        var (missing, warnings) = await EvaluatePairAsync(
            accessToken,
            owner,
            repo,
            commitSha ?? gitRef,
            website,
            server,
            resolveProbeUrl: null,
            cancellationToken);

        return new DeploymentReadinessResult(
            IsReady: SplitOriginReadinessEvaluator.IsReady(missing),
            CommitSha: commitSha,
            UsesSplitOrigin: usesSplitOrigin,
            MissingFiles: missing,
            Warnings: warnings,
            WebsiteProviderName: website.ProviderName,
            ServerProviderName: server.ProviderName,
            UsesSingleOriginCompose: usesCompose);
    }

    public async Task<DeploymentReadinessResult> ScanProjectAsync(
        Guid projectId,
        string? gitRef,
        CancellationToken cancellationToken)
    {
        var project = await _db.Projects
            .Include(p => p.DeployTargets)
            .FirstOrDefaultAsync(p => p.Id == projectId, cancellationToken);

        if (project is null)
        {
            return new DeploymentReadinessResult(false, null, false, [], ["Project not found."]);
        }

        var repoParts = project.GitHubRepoFullName.Split('/', 2, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (repoParts.Length != 2)
        {
            return new DeploymentReadinessResult(false, null, false, [], ["Invalid GitHub repository name."]);
        }

        var user = await _db.Users.FirstAsync(u => u.Id == project.UserId, cancellationToken);
        var token = _encryption.Decrypt(user.GitHubTokenEncrypted);
        var branch = string.IsNullOrWhiteSpace(gitRef) ? project.DefaultBranch : gitRef;
        var parts = DeployTargetPlanParts.FromTargets(project.DeployTargets);

        var commitSha = await ResolveGitRefAsync(token, repoParts[0], repoParts[1], branch, cancellationToken);
        var usesSplitOrigin = SplitOriginDetection.PlanUsesSplitOrigin(parts);
        var usesCompose = SplitOriginDetection.PlanUsesSingleOriginCompose(parts);

        var pairs = SplitOriginDetection.ResolveProviderPairs(parts);
        if (pairs.Count > 1)
        {
            return await EvaluatePairsAsync(
                pairs,
                commitSha,
                token,
                repoParts[0],
                repoParts[1],
                commitSha ?? branch,
                resolveProbeUrl: ct => ResolveVercelWebsiteUrlAsync(project, ct),
                cancellationToken);
        }

        var website = SplitOriginDetection.FindWebsitePart(parts);
        var server = SplitOriginDetection.FindServerPart(parts);

        if ((!usesSplitOrigin && !usesCompose) || website is null || server is null)
        {
            return new DeploymentReadinessResult(true, commitSha, false, [], []);
        }

        var (missing, warnings) = await EvaluatePairAsync(
            token,
            repoParts[0],
            repoParts[1],
            commitSha ?? branch,
            website,
            server,
            resolveProbeUrl: ct => ResolveVercelWebsiteUrlAsync(project, ct),
            cancellationToken);

        return new DeploymentReadinessResult(
            IsReady: SplitOriginReadinessEvaluator.IsReady(missing),
            CommitSha: commitSha,
            UsesSplitOrigin: usesSplitOrigin,
            MissingFiles: missing,
            Warnings: warnings,
            WebsiteProviderName: website.ProviderName,
            ServerProviderName: server.ProviderName,
            UsesSingleOriginCompose: usesCompose);
    }

    private async Task<(IReadOnlyList<MissingDeploymentFile> MissingFiles, IReadOnlyList<string> Warnings)> EvaluatePairAsync(
        string token,
        string owner,
        string repo,
        string gitRef,
        DeploymentPlanPart website,
        DeploymentPlanPart server,
        Func<CancellationToken, Task<string?>>? resolveProbeUrl,
        CancellationToken cancellationToken)
    {
        // Compose-awareness lives here rather than at the call sites so it survives the multi-pair
        // path: a repo can declare a Vercel+Railway pair alongside a Coolify compose pair, and each
        // pair needs the readiness files for its own shape. Scanning for split-origin scaffolding
        // in a compose stack reports files missing that the shape never needed.
        var usesCompose = SplitOriginDetection.IsComposePair(website, server);

        var paths = usesCompose
            ? SingleOriginComposeReadinessEvaluator.BuildAllScanPaths(website, server).ToList()
            : SplitOriginReadinessEvaluator.BuildAllScanPaths(website, server).ToList();
        var fileContents = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths)
        {
            fileContents[path] = await _gitHubService.GetFileContentAsync(
                token,
                owner,
                repo,
                path,
                gitRef,
                cancellationToken);
        }

        // The compose file says what the deployment is; the paths above only say which files exist.
        // Scanning it is what lets readiness judge the deployment structurally — whether every
        // service can be built, whether the proxy reaches what it routes to — instead of asking
        // whether the services happen to be called `api` and `web`.
        var warnings = new List<string>();
        RepositoryGraphScan? composeStructure = null;
        DotnetImageVersion? serverDotnet = null;
        if (usesCompose)
        {
            (composeStructure, serverDotnet) = await ScanComposeStructureAsync(token, owner, repo, gitRef, server, warnings, cancellationToken);

            // Inconclusive must not read as "nothing wrong with it". The file checks still run and
            // can still block, but the structural questions went unasked and the user is told so.
            if (composeStructure.IsInconclusive)
            {
                warnings.Add(
                    $"Could not inspect this deployment's structure: {composeStructure.Reason} " +
                    "The file checks below still ran; the questions about how the services fit together did not.");
            }
        }

        var missing = SplitOriginDetection.EvaluateRepositoryFiles(
            !usesCompose, website, server, fileContents, composeStructure).ToList();

        if (usesCompose && serverDotnet is not null)
        {
            missing.AddRange(StaleGeneratedApiDockerfile(server, fileContents, serverDotnet));
        }

        if (!string.IsNullOrWhiteSpace(website.Framework) &&
            CrossProviderUrlWiring.UsesRelativeApiPaths(website.Framework) &&
            !SplitOriginDetection.IsCoolifyFullStack(website.ProviderName, server.ProviderName))
        {
            var probeUrl = resolveProbeUrl is null ? null : await resolveProbeUrl(cancellationToken);
            var proxy405 = await ProbeVercelApiPostReturns405Async(probeUrl, cancellationToken);
            if (proxy405 == true)
            {
                warnings.Add("POST to vercel.app/api returns 405 — split-origin setup with direct Railway API URL is required.");
            }
        }

        return (missing, warnings);
    }

    /// <summary>
    /// The compose deployment's structure, judged from the compose file detection found and the
    /// snapshot it read (plan item 1.34). When detection could not read the repository the answer is
    /// "could not check" — an inconclusive scan carrying why — never a second scan of its own.
    /// </summary>
    /// <remarks>
    /// D15: readiness searched for a compose file on its own and judged whichever it reached first —
    /// the root development stack, usually — while the deployment was described by another. D13: it
    /// read a nested file's <c>build:</c> contexts as if written from the repository root. That listing
    /// scan survived as the fallback for an unreadable repository until plan item 1.39, so the case
    /// detection could not see was the one judged by the answer it was written to replace.
    /// </remarks>
    private async Task<(RepositoryGraphScan Scan, DotnetImageVersion? ServerDotnet)> ScanComposeStructureAsync(
        string token,
        string owner,
        string repo,
        string gitRef,
        DeploymentPlanPart server,
        List<string> warnings,
        CancellationToken cancellationToken)
    {
        string failure;
        try
        {
            var detected = await _detection.DetectRepositoryAsync(token, owner, repo, gitRef, cancellationToken);
            if (detected is { Snapshot: { } snapshot, Result: { } result })
            {
                var scan = _graphScanner.ScanSnapshot(
                    snapshot,
                    result.ComposePath,
                    context => SnapshotSignals.ForContext(snapshot, result, context));

                // The evaluator says a service's context could not be read; this says why — outside the
                // repository, under a listing cut short, a file too large — which only this scan knows.
                foreach (var (directory, reason) in scan.UnreadableReasons)
                {
                    warnings.Add($"Could not read what `{(directory.Length == 0 ? "/" : directory)}` builds from: {reason}.");
                }

                return (scan, ServerDotnetVersions(snapshot, result, server));
            }

            failure = detected?.FailureReason ?? "the repository could not be read";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Failing costs the structural answer, never the readiness answer. The exception text can
            // name internal hosts, so it is not shown to the user — but it is logged, or a bug in the
            // snapshot scan would read as nothing more than a repository nobody could read.
            _logger.LogWarning(ex,
                "Compose readiness for {Owner}/{Repo}@{GitRef} could not use detection; the structure is reported as not checked",
                owner, repo, gitRef);
            failure = "it failed while reading the repository";
        }

        // No services and the repository root unreadable, with the reason: the evaluators report
        // "could not check" rather than passing an empty graph or failing one nobody read. The caller
        // turns the inconclusive reason into the warning the user sees.
        var notChecked = $"Detection could not read this repository ({failure}), so its compose structure could not be checked.";
        return (RepositoryGraphScan.Inconclusive(notChecked) with
        {
            UnreadableDirectories = [RepositoryPath.Root],
            UnreadableReasons = new Dictionary<string, string>(StringComparer.Ordinal) { [RepositoryPath.Root] = failure },
        }, null);
    }

    /// <summary>
    /// The .NET the compose app's API builds on, read the way the server Dockerfile generator reads it, or
    /// null when detection found no single .NET project for it.
    /// </summary>
    private static DotnetImageVersion? ServerDotnetVersions(RepositorySnapshot snapshot, DetectionResult result, DeploymentPlanPart server)
    {
        var dotnet = result.Deployables
            .Where(unit => unit.Role == UnitRole.Server
                           && unit.ManifestPath?.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase) == true)
            .ToList();
        var unit = dotnet.Count == 1
            ? dotnet[0]
            : dotnet.SingleOrDefault(candidate => string.Equals(
                RepositoryPath.Normalize(candidate.AppRoot),
                RepositoryPath.Normalize(server.ServiceDirectory ?? server.RootDirectory ?? string.Empty),
                StringComparison.Ordinal));
        return unit?.ManifestPath is { } manifest
            ? DotnetImageVersions.Resolve(snapshot, manifest, server.RootDirectory)
            : null;
    }

    /// <summary>
    /// The compose API's Dockerfile, when DeployAt generated it and its .NET images have fallen behind what
    /// the repository now pins. Applyat's live run (2026-12-10): a root Dockerfile marked as DeployAt's said
    /// <c>sdk:8.0</c> while <c>global.json</c> pinned 10.0.102, readiness passed it because it existed, and
    /// every Publish failed with exit code 145. Setup owns a compose app's Dockerfiles (plan item 4.20) and
    /// wrote only missing ones, so this is how an existing app's file gets the fix: a blocking gap that
    /// carries its correction, added on Publish with the same single approval.
    /// </summary>
    private static IEnumerable<MissingDeploymentFile> StaleGeneratedApiDockerfile(
        DeploymentPlanPart server, IReadOnlyDictionary<string, string?> fileContents, DotnetImageVersion versions)
    {
        var path = SingleOriginComposeReadinessEvaluator.ApiDockerfilePath(server);
        if (DotnetImageRefresh.Refresh(fileContents.GetValueOrDefault(path), versions) is not { } refreshed)
        {
            yield break;
        }

        yield return new MissingDeploymentFile(
            path,
            $"DeployAt generated this Dockerfile for an older .NET than this app now uses. {versions.Line} "
            + "DeployAt updates the image versions and leaves the rest of the file as it is.",
            DeploymentFileSeverity.Blocking,
            refreshed);
    }

    private async Task<DeploymentReadinessResult> EvaluatePairsAsync(
        IReadOnlyList<(DeploymentPlanPart Website, DeploymentPlanPart Server)> pairs,
        string? commitSha,
        string token,
        string owner,
        string repo,
        string gitRef,
        Func<CancellationToken, Task<string?>>? resolveProbeUrl,
        CancellationToken cancellationToken)
    {
        var allMissing = new List<MissingDeploymentFile>();
        var allWarnings = new List<string>();
        var allReady = true;

        foreach (var pair in pairs)
        {
            var pairLabel = $"{pair.Website.ProviderName}+{pair.Server.ProviderName}";
            var (missing, warnings) = await EvaluatePairAsync(
                token,
                owner,
                repo,
                gitRef,
                pair.Website,
                pair.Server,
                resolveProbeUrl,
                cancellationToken);

            allReady &= SplitOriginReadinessEvaluator.IsReady(missing);
            allMissing.AddRange(missing.Select(file => file with { Path = $"[{pairLabel}] {file.Path}" }));
            allWarnings.AddRange(warnings.Select(warning => $"[{pairLabel}] {warning}"));
        }

        return new DeploymentReadinessResult(
            IsReady: allReady,
            CommitSha: commitSha,
            UsesSplitOrigin: true,
            MissingFiles: allMissing,
            Warnings: allWarnings,
            WebsiteProviderName: null,
            ServerProviderName: null);
    }

    private async Task<string?> ResolveGitRefAsync(
        string accessToken,
        string owner,
        string repo,
        string gitRef,
        CancellationToken cancellationToken)
    {
        if (gitRef.Length >= 7 && gitRef.All(c => Uri.IsHexDigit(c)))
        {
            return gitRef;
        }

        return await _gitHubService.GetBranchHeadShaAsync(accessToken, owner, repo, gitRef, cancellationToken);
    }

    private async Task<string?> ResolveVercelWebsiteUrlAsync(Project project, CancellationToken cancellationToken)
    {
        var sync = ProjectEnvironmentSyncState.Parse(project.EnvironmentSyncJson);
        if (!string.IsNullOrWhiteSpace(sync?.ResolvedWebsiteUrl))
        {
            return sync.ResolvedWebsiteUrl;
        }

        var vercelTarget = project.DeployTargets
            .FirstOrDefault(target => string.Equals(target.ProviderName, "vercel", StringComparison.OrdinalIgnoreCase));
        if (vercelTarget is null)
        {
            return null;
        }

        return await _db.DeploymentTargets
            .Where(target =>
                target.DeployTargetId == vercelTarget.Id &&
                target.DeployUrl != null &&
                target.Status == DeploymentStatuses.Success)
            .OrderByDescending(target => target.CompletedAt)
            .Select(target => target.DeployUrl)
            .FirstOrDefaultAsync(cancellationToken);
    }

    private async Task<bool?> ProbeVercelApiPostReturns405Async(string? vercelUrl, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(vercelUrl))
        {
            return null;
        }

        var baseUrl = vercelUrl.Trim().TrimEnd('/');
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/v1/health");
            request.Content = new StringContent("{}", Encoding.UTF8, "application/json");
            var response = await _httpClient.SendAsync(request, cancellationToken);
            return response.StatusCode == HttpStatusCode.MethodNotAllowed;
        }
        catch
        {
            return null;
        }
    }
}
