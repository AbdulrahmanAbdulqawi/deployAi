using DeployAI.Core.Deployments;
using DeployAI.Core.Detection;
using DeployAI.Infrastructure.GitHub;

namespace DeployAI.Api.Services.Detection;

/// <summary>A deployment plan from detection, or why there is none.</summary>
/// <param name="Projection">The plan, or <c>null</c> when detection could not answer.</param>
/// <param name="FallbackReason">Why not, in words a user can read; the caller falls back to the classifier.</param>
public sealed record DetectionPlanOutcome(DeploymentPlanProjection? Projection, string? FallbackReason);

/// <summary>
/// The wizard's deployment plan for a repository no project exists for yet, from detection (plan
/// item 1.31): detect once, read the server's database requirement through the server unit's own
/// layout, and project the result.
/// </summary>
public interface IDetectionPlanService
{
    /// <summary>
    /// The plan for <paramref name="owner"/>/<paramref name="repo"/> at <paramref name="gitRef"/> (the
    /// default branch's head when <c>null</c>). Never throws for a repository detection could not read
    /// or a detection that failed: the outcome carries no projection and a reason instead.
    /// </summary>
    Task<DetectionPlanOutcome> PlanAsync(
        string githubToken, string owner, string repo, string? gitRef, bool preferCoolify, CancellationToken ct);

    /// <summary>
    /// The database a server needs, read through <paramref name="layout"/> (a server unit's own) at the
    /// commit <paramref name="result"/> read — the plan's reads, for the <c>database-requirements</c>
    /// endpoint (plan item 1.35), so the wizard's per-folder answer and the plan's are read one way (D16).
    /// </summary>
    Task<DatabaseRequirementProfile> DatabaseRequirementForAsync(
        string githubToken, string owner, string repo, DetectionResult result, RepositorySnapshot? snapshot,
        RepositoryLayout layout, CancellationToken ct);
}

/// <inheritdoc cref="IDetectionPlanService"/>
/// <remarks>
/// The database scan reads through <see cref="BoundUnitLayoutSource.LayoutFor"/>, the layout the
/// deploy-time scan (plan item 1.25) reads through, at the commit detection read. Before this the
/// wizard's classifier and the deploy each found the database their own way, so the plan could offer
/// Postgres for an app whose deploy then provisioned none (D16), or the reverse.
/// </remarks>
public sealed class DetectionPlanService : IDetectionPlanService
{
    private readonly IDetectionService _detection;
    private readonly IRepositoryReader _reader;
    private readonly IDatabaseRequirementDetector _databaseRequirementDetector;
    private readonly ILogger<DetectionPlanService> _logger;

    public DetectionPlanService(
        IDetectionService detection,
        IRepositoryReader reader,
        IDatabaseRequirementDetector databaseRequirementDetector,
        ILogger<DetectionPlanService> logger)
    {
        _detection = detection;
        _reader = reader;
        _databaseRequirementDetector = databaseRequirementDetector;
        _logger = logger;
    }

    public async Task<DetectionPlanOutcome> PlanAsync(
        string githubToken, string owner, string repo, string? gitRef, bool preferCoolify, CancellationToken ct)
    {
        var requested = string.IsNullOrWhiteSpace(gitRef) ? "HEAD" : gitRef;
        try
        {
            var detection = await _detection.DetectRepositoryAsync(githubToken, owner, repo, requested, ct);
            if (detection.Result is not { } result)
                return new DetectionPlanOutcome(null,
                    detection.FailureReason ?? $"Detection could not read the repository at {requested}.");

            var deployables = result.Deployables.Count(d => d.Role is UnitRole.Website or UnitRole.Server);
            if (deployables == 0 && result.IsInconclusive)
            {
                // Fixture 32's rule, here too: a blind scan must never read as "nothing to deploy".
                var why = result.InconclusiveReasons.Count > 0
                    ? string.Join(" ", result.InconclusiveReasons)
                    : "Detection could not see enough of the repository.";
                return new DetectionPlanOutcome(null, $"Detection found nothing to deploy and could not read all of the repository: {why}");
            }

            if (DetectionPlanProjector.MissesAServerItCannotDetect(result))
            {
                // A Flask or Go API beside a JS site: detection's plan would be the site alone, the
                // classifier's has the server. Until detection reads these, the classifier answers.
                var why = string.Join("; ", DetectionPlanProjector.UndetectableApplications(result)
                    .Select(DetectionPlanProjector.UndetectableReason));
                return new DetectionPlanOutcome(null, $"Detection {why}, so this plan comes from the older repository scan.");
            }

            var database = await DatabaseRequirementAsync(githubToken, owner, repo, result, detection.Snapshot, ct);
            return new DetectionPlanOutcome(DetectionPlanProjector.Project(result, database, preferCoolify), null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Detection failed for {Owner}/{Repo} at {Ref}; planning with the classifier", owner, repo, requested);
            // The exception's text (HTTP client, GitHub API) stays in the log above; the browser gets words.
            return new DetectionPlanOutcome(null, "Detection failed for this repository, so this plan comes from the older repository scan.");
        }
    }

    /// <summary>
    /// The database the server needs, read from where the server lives, or <c>null</c> when the plan
    /// has no server to ask about. The classifier's reads, at the commit detection read.
    /// </summary>
    private async Task<DatabaseRequirementProfile?> DatabaseRequirementAsync(
        string token, string owner, string repo, DetectionResult result, RepositorySnapshot? snapshot, CancellationToken ct)
    {
        var server = DetectionPlanProjector.PlannedServer(result);
        if (server is null)
            return null;

        return await DatabaseRequirementForAsync(token, owner, repo, result, snapshot, BoundUnitLayoutSource.LayoutFor(server), ct);
    }

    public async Task<DatabaseRequirementProfile> DatabaseRequirementForAsync(
        string token, string owner, string repo, DetectionResult result, RepositorySnapshot? snapshot,
        RepositoryLayout layout, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(layout);

        var sha = result.CommitSha;
        Task<RepositoryFile?> Find(string fileName) => FindAsync(token, owner, repo, sha, layout, snapshot, fileName, ct);
        var dockerCompose = await Find("docker-compose.yml") ?? await Find("docker-compose.yaml");
        var appsettings = await Find("appsettings.json");
        var prismaSchema = await Find("prisma/schema.prisma");

        // D16: a .NET app names its database in its driver package when the connection string it
        // commits is empty. Detection already read the unit's csproj; only a manifest it could not
        // read costs a request.
        string? projectFile = null;
        if (layout.EntryProjectPath is { } manifest && manifest.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
        {
            projectFile = (await FindAsync(token, owner, repo, sha, layout with { SearchPath = [string.Empty] }, snapshot, manifest, ct))?.Content;
        }

        return _databaseRequirementDetector.Detect(
            dockerCompose?.Content,
            appsettings?.Content,
            prismaSchema?.Content,
            projectFile is null ? null : [projectFile]);
    }

    /// <summary>
    /// <see cref="IRepositoryReader.FindAsync"/> answered from the snapshot detection already took, at
    /// the same commit. The reader spends one GitHub request per directory in the search path, and a
    /// monorepo server's path runs from its own directory up to the root: four names over it was eight to
    /// twelve requests, mostly 404s, on a scan whose budget is five. Here a path the tree says is absent
    /// costs nothing, a file the snapshot read costs nothing, and only a file it listed but did not read
    /// (or could not vouch for) is fetched, alone. With no snapshot, the reader searches as before.
    /// </summary>
    private async Task<RepositoryFile?> FindAsync(
        string token, string owner, string repo, string sha, RepositoryLayout layout, RepositorySnapshot? snapshot,
        string fileName, CancellationToken ct)
    {
        if (snapshot is null)
            return await _reader.FindAsync(token, owner, repo, sha, layout, fileName, ct);

        foreach (var directory in layout.SearchPath)
        {
            var path = RepositoryPath.Combine(directory, fileName);
            if (path is null)
                continue;
            switch (snapshot.Lookup(path))
            {
                case PathState.FileRead:
                    if (snapshot.TryReadText(path, out var text) && !string.IsNullOrWhiteSpace(text))
                        return new RepositoryFile(path, text);
                    break;
                case PathState.FileNotRead:
                case PathState.Unreadable:
                    if (await _reader.FindAsync(token, owner, repo, sha, layout with { SearchPath = [directory] }, fileName, ct) is { } fetched)
                        return fetched;
                    break;
            }
        }

        return null;
    }
}
