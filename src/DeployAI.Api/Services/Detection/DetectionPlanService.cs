using DeployAI.Core.Deployments;
using DeployAI.Core.Detection;
using DeployAI.Infrastructure.GitHub;
using System.Text.RegularExpressions;

namespace DeployAI.Api.Services.Detection;

/// <summary>
/// The wizard's deployment plan for a repository no project exists for yet, from detection (plan
/// item 1.31): detect once, read the server's database requirement through the server unit's own
/// layout, and project the result.
/// </summary>
public interface IDetectionPlanService
{
    /// <summary>
    /// The plan for <paramref name="owner"/>/<paramref name="repo"/> at <paramref name="gitRef"/> (the
    /// default branch's head when <c>null</c>). Always a projection: for a repository detection could
    /// not read, a detection that failed, or one that saw too little to find anything, it is
    /// <see cref="DetectionPlanProjector.Unread"/> with the reason — never a throw, and never the
    /// classifier's plan (plan item 1.43).
    /// </summary>
    Task<DeploymentPlanProjection> PlanAsync(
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
public sealed partial class DetectionPlanService : IDetectionPlanService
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

    public async Task<DeploymentPlanProjection> PlanAsync(
        string githubToken, string owner, string repo, string? gitRef, bool preferCoolify, CancellationToken ct)
    {
        var requested = string.IsNullOrWhiteSpace(gitRef) ? "HEAD" : gitRef;
        try
        {
            var detection = await _detection.DetectRepositoryAsync(githubToken, owner, repo, requested, ct);
            if (detection.Result is not { } result)
                return DetectionPlanProjector.Unread(
                    detection.FailureReason ?? $"Detection could not read the repository at {requested}.");

            var deployables = result.Deployables.Count(d => d.Role is UnitRole.Website or UnitRole.Server);
            if (deployables == 0 && result.IsInconclusive)
            {
                // Fixture 32's rule, here too: a blind scan must never read as "nothing to deploy".
                var why = result.InconclusiveReasons.Count > 0
                    ? string.Join(" ", result.InconclusiveReasons)
                    : "Detection could not see enough of the repository.";
                return DetectionPlanProjector.Unread($"Detection found nothing to deploy and could not read all of the repository: {why}");
            }

            // A server detection cannot read beside a website is no longer a
            // reason to ask the classifier: the projection lists it and asks whether to deploy the
            // website alone (plan item 1.43).
            var database = await DatabaseRequirementAsync(githubToken, owner, repo, result, detection.Snapshot, ct);
            return DetectionPlanProjector.Project(result, database, preferCoolify);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Detection failed for {Owner}/{Repo} at {Ref}; the plan is unread", owner, repo, requested);
            // The exception's text (HTTP client, GitHub API) stays in the log above; the browser gets words.
            return DetectionPlanProjector.Unread("Detection failed for this repository. Try again in a moment.");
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
        var projectFiles = new List<string>();
        var sourceFiles = new List<string>();
        if (layout.EntryProjectPath is { } manifest && manifest.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
        {
            Task<RepositoryFile?> AtPath(string path) =>
                FindAsync(token, owner, repo, sha, layout with { SearchPath = [string.Empty] }, snapshot, path, ct);

            // The driver is often in a library the API references, not in the API's own project file
            // (Internhub: Npgsql in Internhub.Infrastructure). Followed a few hops, never outside the repo.
            var pending = new Queue<string>([manifest]);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { manifest };
            while (pending.Count > 0 && projectFiles.Count < MaxProjectFilesRead)
            {
                var path = pending.Dequeue();
                if ((await AtPath(path))?.Content is not { } content)
                    continue;
                projectFiles.Add(content);
                foreach (var reference in ProjectReferences(path, content))
                {
                    if (seen.Add(reference))
                        pending.Enqueue(reference);
                }
            }

            // The connection-string name an app reads only from code (GetConnectionString("Database")).
            var projectDirectory = RepositoryPath.Parent(manifest) ?? RepositoryPath.Root;
            foreach (var entryFile in EntrySourceFiles)
            {
                if (RepositoryPath.Combine(projectDirectory, entryFile) is { } sourcePath
                    && (await AtPath(sourcePath))?.Content is { } source)
                {
                    sourceFiles.Add(source);
                }
            }
        }

        return _databaseRequirementDetector.Detect(
            dockerCompose?.Content,
            appsettings?.Content,
            prismaSchema?.Content,
            projectFiles.Count == 0 ? null : projectFiles,
            sourceFiles.Count == 0 ? null : sourceFiles);
    }

    private const int MaxProjectFilesRead = 8;

    private static readonly string[] EntrySourceFiles = ["Program.cs", "Startup.cs"];

    /// <summary>
    /// The repository paths of the projects <paramref name="projectPath"/> references, resolved against
    /// its own directory. A reference that climbs out of the repository is dropped.
    /// </summary>
    internal static IEnumerable<string> ProjectReferences(string projectPath, string content)
    {
        var directory = RepositoryPath.Parent(projectPath) ?? RepositoryPath.Root;
        foreach (Match match in ProjectReferenceRegex().Matches(content))
        {
            var segments = new List<string>(directory.Split('/', StringSplitOptions.RemoveEmptyEntries));
            var escaped = false;
            foreach (var segment in match.Groups["path"].Value.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                if (segment == "..")
                {
                    if (segments.Count == 0) { escaped = true; break; }
                    segments.RemoveAt(segments.Count - 1);
                }
                else if (segment != ".")
                {
                    segments.Add(segment);
                }
            }

            if (!escaped && segments.Count > 0)
                yield return string.Join('/', segments);
        }
    }

    [GeneratedRegex("<ProjectReference\\s+Include\\s*=\\s*\"(?<path>[^\"]+\\.csproj)\"", RegexOptions.IgnoreCase)]
    private static partial Regex ProjectReferenceRegex();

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
