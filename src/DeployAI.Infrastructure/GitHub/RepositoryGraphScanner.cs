using DeployAI.Core.Deployments.Adapters;
using DeployAI.Core.Deployments.Graph;
using DeployAI.Core.Detection;
using DeployAI.Infrastructure.Detection.Explicit;

namespace DeployAI.Infrastructure.GitHub;

/// <summary>
/// What a repository's deployment graph looks like, and how far the scan got.
/// </summary>
/// <param name="ComposePath">The compose file the graph came from; null when the repo has none.</param>
/// <param name="IsInconclusive">The scan could not see enough to answer. An empty graph with this
/// set means "nobody could look"; an empty graph without it means "this repository declares no
/// compose services", and the two must not be treated alike.</param>
/// <param name="UnreadableDirectories">Build contexts that could not be read. Their services are
/// still in the graph — they exist — but their frameworks are unknown rather than absent.</param>
/// <param name="Compose">The parsed compose file the graph came from; null when the repo has none.
/// Kept alongside the graph because some readiness rules are about what the file says rather than
/// about the deployment it describes — a published host port is a fact of the YAML.</param>
public sealed record RepositoryGraphScan(
    DeploymentGraph Graph,
    string? ComposePath,
    bool IsInconclusive,
    IReadOnlyList<string> UnreadableDirectories,
    string? Reason,
    ComposeFile? Compose = null)
{
    /// <summary>
    /// Why each of <see cref="UnreadableDirectories"/> could not be read, keyed by the same string: a
    /// context outside the repository, one the listing could not see into, a file it could not read.
    /// Empty from a scan that only knows that it failed (the listing path).
    /// </summary>
    public IReadOnlyDictionary<string, string> UnreadableReasons { get; init; } =
        new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>
    /// The text of <see cref="ComposePath"/> as this scan read it. Readiness's file checks judge this
    /// text rather than searching the root for a compose file of their own: before, the structure came
    /// from the file detection named while the host-port and restart checks judged the first root
    /// candidate, so one answer described two files and a root dev stack blocked a deployment that
    /// never used it (review of plan item 1.34, D15).
    /// </summary>
    public string? ComposeText { get; init; }

    /// <summary>Whether this scan actually read a compose file and can be judged.</summary>
    public bool HasCompose => !IsInconclusive && Compose is not null && ComposePath is not null;

    public static RepositoryGraphScan Inconclusive(string reason) =>
        new(DeploymentGraph.Empty, null, true, [], reason);
}

public interface IRepositoryGraphScanner
{
    Task<RepositoryGraphScan> ScanAsync(
        string token,
        string owner,
        string repo,
        string? branch,
        string? composePathOverride,
        CancellationToken cancellationToken);

    /// <summary>
    /// The graph from a repository snapshot detection already took (plan item 1.34): no listing, no
    /// read through GitHub. The compose file is <paramref name="composePathOverride"/>, else
    /// <paramref name="composePath"/> (detection's <c>DetectionResult.ComposePath</c>), else the first
    /// root candidate the snapshot holds; every build context is resolved against that file's own
    /// directory.
    /// </summary>
    /// <param name="signalsFor">The adapters' evidence for one repo-relative build context, and the
    /// files under it that could not be read. Called once per distinct context inside the repository.</param>
    RepositoryGraphScan ScanSnapshot(
        RepositorySnapshot snapshot,
        string? composePath,
        Func<string, (RepositorySignals Signals, IReadOnlyList<string> Unreadable)> signalsFor,
        string? composePathOverride = null);
}

/// <summary>
/// Produces a <see cref="DeploymentGraph"/> from a repository.
/// </summary>
/// <remarks>
/// This is the entry point the graph path never had. <c>ComposeGenerator</c> and
/// <c>CoolifyComposePlanner</c> have been able to render and order a graph since they were
/// written; nothing could produce one, so the framework-agnostic path ran only in its own tests
/// while the shipping path stayed keyed to Angular plus .NET. Composition only — every rule it
/// relies on is tested in the piece that owns it.
/// </remarks>
public sealed class RepositoryGraphScanner(
    IRepositoryLayoutResolver layoutResolver,
    IRepositoryReader reader,
    IComposeSignalsReader signalsReader,
    IFrameworkAdapterFactory adapters) : IRepositoryGraphScanner
{
    /// <summary>
    /// Generated first, the repository's own last. A repo's <c>docker-compose.yml</c> is usually
    /// its local development stack, which publishes host ports Traefik expects to own — the same
    /// order the compose readiness evaluator uses, for the same reason.
    /// </summary>
    private static readonly string[] ComposeFileCandidates =
    [
        "docker-compose.coolify.yml",
        "docker-compose.coolify.yaml",
        "docker-compose.yml",
        "docker-compose.yaml"
    ];

    public async Task<RepositoryGraphScan> ScanAsync(
        string token,
        string owner,
        string repo,
        string? branch,
        string? composePathOverride,
        CancellationToken cancellationToken)
    {
        var layout = await layoutResolver.ResolveAsync(token, owner, repo, branch, null, cancellationToken);

        var candidates = string.IsNullOrWhiteSpace(composePathOverride)
            ? ComposeFileCandidates
            : [composePathOverride.Trim().TrimStart('/')];

        RepositoryFile? composeFile = null;
        foreach (var candidate in candidates)
        {
            composeFile = await reader.FindAsync(token, owner, repo, branch, layout, candidate, cancellationToken);
            if (composeFile is not null)
            {
                break;
            }
        }

        if (composeFile is null)
        {
            // Nothing found — but if the layout listed no directories, nothing was looked at
            // either, and reporting "this repository has no compose file" would be a claim the
            // scan is in no position to make.
            return layout.IsInconclusive
                ? RepositoryGraphScan.Inconclusive(
                    "The repository could not be listed, so whether it has a compose file is unknown.")
                : new RepositoryGraphScan(DeploymentGraph.Empty, null, false, [], null);
        }

        var compose = ComposeFileReader.Read(composeFile.Content);
        if (compose.IsInconclusive)
        {
            return RepositoryGraphScan.Inconclusive(
                $"`{composeFile.Path}` could not be parsed: {compose.ParseError}");
        }

        // Only built services have a context; a pulled image (the in-compose database) has none.
        var directories = compose.Services
            .Where(service => !string.IsNullOrWhiteSpace(service.BuildContext))
            // The builder's own rule, not a copy of it: the dictionary must be keyed by exactly
            // what the builder will look up.
            .Select(service => ComposeGraphBuilder.NormalizeContext(service.BuildContext))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var signals = await signalsReader.ReadAsync(token, owner, repo, branch, directories, cancellationToken);
        var graph = ComposeGraphBuilder.Build(compose, signals.SignalsByDirectory, adapters.All);

        return new RepositoryGraphScan(
            graph,
            composeFile.Path,
            IsInconclusive: false,
            signals.UnreadableDirectories,
            Reason: null,
            Compose: compose)
        {
            ComposeText = composeFile.Content,
        };
    }

    /// <inheritdoc />
    /// <remarks>
    /// <para>
    /// D13 and D15 in <c>docs/research/deployat-current-detection.md</c>. <see cref="ScanAsync"/> found
    /// the compose file by searching along a layout of its own and read every <c>build:</c> as if it
    /// were written from the repository root: <c>backend/docker-compose.yml</c> with <c>build: .</c>
    /// was judged as building the whole repository, and <c>deploy/docker-compose.yml</c> with
    /// <c>build: ../server</c> as building <c>../server</c>, a directory no reader could open. Readiness
    /// also judged whichever file its search reached first, not the one detection said deploys.
    /// </para>
    /// <para>
    /// Absences say which absence they are: a compose file the listing could not vouch for is
    /// inconclusive, never "no compose services", and a context outside the repository is an
    /// unreadable service with that reason, never the repository root.
    /// </para>
    /// </remarks>
    public RepositoryGraphScan ScanSnapshot(
        RepositorySnapshot snapshot,
        string? composePath,
        Func<string, (RepositorySignals Signals, IReadOnlyList<string> Unreadable)> signalsFor,
        string? composePathOverride = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(signalsFor);

        var named = !string.IsNullOrWhiteSpace(composePathOverride) ? composePathOverride : composePath;
        var (path, text, notFound) = named is not null
            ? FindNamedComposeFile(snapshot, named)
            : FindRootComposeFile(snapshot);
        if (notFound is not null)
            return RepositoryGraphScan.Inconclusive(notFound);
        if (path is null || text is null)
            return new RepositoryGraphScan(DeploymentGraph.Empty, null, false, [], null);

        var compose = ComposeFileReader.Read(text);
        if (compose.IsInconclusive)
            return RepositoryGraphScan.Inconclusive($"`{path}` could not be parsed: {compose.ParseError}");

        var contexts = new Dictionary<string, string>(StringComparer.Ordinal);
        var signals = new Dictionary<string, RepositorySignals>(StringComparer.OrdinalIgnoreCase);
        var unreadable = new Dictionary<string, string>(StringComparer.Ordinal);
        var read = new HashSet<string>(StringComparer.Ordinal);

        foreach (var service in compose.Services.Where(s => !string.IsNullOrWhiteSpace(s.BuildContext)))
        {
            var (context, notInRepository) = ComposeEvidenceReader.ResolveBuildContext(path, service.BuildContext!);
            if (context is null)
            {
                // The service keeps the context the file wrote, so its node names it as written and the
                // evaluator can say which one could not be read.
                unreadable.TryAdd(ComposeGraphBuilder.NormalizeContext(service.BuildContext), notInRepository!);
                continue;
            }

            contexts[service.Name] = context;
            if (!read.Add(context))
                continue;

            if (ExplicitConfig.Presence(snapshot, context) == PathPresence.CouldNotLook)
            {
                unreadable.TryAdd(context,
                    $"the repository listing could not see inside {ExplicitConfig.UnseenRegion(snapshot, context)}");
                continue;
            }

            var (contextSignals, unreadFiles) = signalsFor(context);
            signals[context] = contextSignals;
            if (unreadFiles.Count > 0)
            {
                unreadable.TryAdd(context,
                    $"{string.Join(", ", unreadFiles.Select(file => $"`{file}`"))} could not be read");
            }
        }

        return new RepositoryGraphScan(
            ComposeGraphBuilder.Build(compose, contexts, signals, adapters.All),
            path,
            IsInconclusive: false,
            unreadable.Keys.ToList(),
            Reason: null,
            Compose: compose)
        {
            UnreadableReasons = unreadable,
            ComposeText = text,
        };
    }

    /// <summary>
    /// The compose file a caller named. Named means it should be there, so anything but a file the
    /// snapshot read is inconclusive — including a path the snapshot does not have, which is a stale
    /// name rather than "this repository has no compose file".
    /// </summary>
    private static (string? Path, string? Text, string? NotFound) FindNamedComposeFile(RepositorySnapshot snapshot, string named)
    {
        var path = RepositoryPath.Normalize(named);
        if (string.IsNullOrEmpty(path))
            return (null, null, $"`{named}` is not a file inside the repository, so it cannot be the compose file.");

        return snapshot.Lookup(path) switch
        {
            PathState.FileRead when snapshot.TryReadText(path, out var text) => (path, text, null),
            PathState.Absent or PathState.Directory =>
                (null, null, $"`{path}` was named as the compose file, but the repository at this commit has no such file."),
            _ => (null, null, Unseen(snapshot, path)),
        };
    }

    /// <summary>
    /// The first root candidate the snapshot holds. A candidate the listing could not vouch for stops
    /// the search: the file after it in the order might not be the one that deploys.
    /// </summary>
    private static (string? Path, string? Text, string? NotFound) FindRootComposeFile(RepositorySnapshot snapshot)
    {
        foreach (var candidate in ComposeFileCandidates)
        {
            switch (snapshot.Lookup(candidate))
            {
                case PathState.Absent:
                case PathState.Directory:
                    continue;
                case PathState.FileRead when snapshot.TryReadText(candidate, out var text):
                    return (candidate, text, null);
                default:
                    return (null, null, Unseen(snapshot, candidate));
            }
        }

        return (null, null, null);
    }

    private static string Unseen(RepositorySnapshot snapshot, string path) =>
        snapshot.Tree.KindOf(path) == PathEntryKind.File
        || snapshot.Unreadable.Any(u => string.Equals(u.Path, path, StringComparison.Ordinal)
                                        && u.Reason is not (UnreadableReason.TreeTruncated or UnreadableReason.Submodule))
            ? $"{ExplicitConfig.NotReadReason(snapshot, path)}, so the services it declares are unknown."
            : $"Whether `{path}` exists is unknown: the repository listing could not see inside "
              + $"{ExplicitConfig.UnseenRegion(snapshot, path)}.";
}
