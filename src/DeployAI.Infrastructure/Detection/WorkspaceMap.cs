using System.Text.Json;
using DeployAI.Core.Detection;
using DeployAI.Infrastructure.Detection.Dotnet;
using DeployAI.Infrastructure.Detection.Go;
using DeployAI.Infrastructure.Detection.Java;
using DeployAI.Infrastructure.Detection.Python;
using DeployAI.Infrastructure.Detection.Rust;

namespace DeployAI.Infrastructure.Detection;

/// <summary>What stage 1 of detection found: every workspace root and every unit, before frameworks.</summary>
/// <param name="Workspaces">Workspace roots, ordinal by path.</param>
/// <param name="Units">Every unit, ordinal by app root then manifest path.</param>
/// <param name="Ambiguities">
/// Questions this stage could not answer alone: which of two overlapping .NET solutions groups the
/// projects.
/// </param>
/// <param name="InconclusiveReasons">
/// What the map could not see — a truncated or submodule region, a manifest it could not read — in
/// words a user can read. Units are kept regardless; this is what says how far to trust the set.
/// </param>
public sealed record WorkspaceMapResult(
    IReadOnlyList<WorkspaceRoot> Workspaces,
    IReadOnlyList<Unit> Units,
    IReadOnlyList<Ambiguity> Ambiguities,
    IReadOnlyList<string> InconclusiveReasons);

/// <summary>What one <see cref="IWorkspaceMapper"/> found.</summary>
internal sealed record WorkspaceMapperOutput(
    IReadOnlyList<WorkspaceRoot> Workspaces,
    IReadOnlyList<Unit> Units,
    IReadOnlyList<Ambiguity> Ambiguities,
    IReadOnlyList<string> InconclusiveReasons)
{
    public static WorkspaceMapperOutput Empty { get; } = new([], [], [], []);
}

/// <summary>
/// One ecosystem's workspace discovery. Mappers run in order; each adds every manifest it turns into
/// a unit to <c>claimedManifests</c>, and later mappers leave claimed manifests alone.
/// </summary>
internal interface IWorkspaceMapper
{
    WorkspaceMapperOutput Map(RepositorySnapshot snapshot, ISet<string> claimedManifests);
}

/// <summary>
/// Stage 1 of the detection pipeline (doc 14 §5 Phase 1; research §6.1 steps 3, 5 and 6): from a
/// <see cref="RepositorySnapshot"/> alone, the workspace root and app root of every unit, answered
/// before any framework is considered. Pure: no GitHub, no DI.
/// </summary>
/// <remarks>
/// Answering "where does install run" separately from "what framework is this" is the point. D4 in
/// <c>docs/research/deployat-current-detection.md</c> is what happens otherwise: a Turborepo root's
/// <c>build: turbo build</c> made the repository root a Node server, so the website in
/// <c>apps/web</c> and a phantom server at <c>/</c> were deployed with no question asked.
/// </remarks>
public static class WorkspaceMap
{
    /// <summary>
    /// The mappers, in order. Ecosystem mappers that understand workspace manifests come first; the
    /// <see cref="ManifestFallback"/> is last and turns whatever is left into single-unit workspaces.
    /// The .NET mapper claims every project file, so the fallback's own .NET branch only sees project
    /// files when it runs without it. The uv mapper claims a uv workspace's root and members, so the
    /// fallback never makes each member a workspace of its own directory (plan item 1.37); the Go and
    /// Cargo mappers do the same for <c>go.work</c> modules and Cargo workspace members (plan item 1.40), and
    /// the JVM mapper for the modules of a Maven aggregator or a Gradle multi-project build (plan item 2.27).
    /// The ASP.NET SPA mapper runs first of all: a <c>ClientApp/package.json</c> MSBuild builds inside a
    /// web project must be claimed before the Node mapper or the fallback makes it a website of its own
    /// (fixture 10, which was two targets).
    /// </summary>
    internal static IReadOnlyList<IWorkspaceMapper> DefaultMappers { get; } =
    [
        new DotnetSpaClientMapper(),
        new NodeWorkspaceMapper(),
        new DotnetWorkspaceMapper(),
        new PythonWorkspaceMapper(),
        new GoWorkspaceMapper(),
        new CargoWorkspaceMapper(),
        new JvmWorkspaceMapper(),
        new ManifestFallback(),
    ];

    /// <summary>Maps <paramref name="snapshot"/> with the default mappers.</summary>
    public static WorkspaceMapResult Build(RepositorySnapshot snapshot) => Build(snapshot, DefaultMappers);

    internal static WorkspaceMapResult Build(RepositorySnapshot snapshot, IReadOnlyList<IWorkspaceMapper> mappers)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var claimed = new HashSet<string>(StringComparer.Ordinal);
        var workspaces = new List<WorkspaceRoot>();
        var units = new List<Unit>();
        var ambiguities = new List<Ambiguity>();
        var reasons = new List<string>(RegionReasons(snapshot));

        foreach (var mapper in mappers)
        {
            var output = mapper.Map(snapshot, claimed);
            workspaces.AddRange(output.Workspaces);
            units.AddRange(output.Units);
            ambiguities.AddRange(output.Ambiguities);
            reasons.AddRange(output.InconclusiveReasons);
        }

        return new WorkspaceMapResult(
            workspaces.OrderBy(w => w.Path, StringComparer.Ordinal).ToList(),
            units.OrderBy(u => u.AppRoot, StringComparer.Ordinal).ThenBy(u => u.ManifestPath, StringComparer.Ordinal).ToList(),
            ambiguities,
            reasons.Distinct(StringComparer.Ordinal).ToList());
    }

    /// <summary>
    /// One reason per region the listing could not see into. Fixture 32: a truncated listing must make
    /// the map say "may be missing units", never read as a repository that has none there.
    /// </summary>
    private static IEnumerable<string> RegionReasons(RepositorySnapshot snapshot)
    {
        var namedTruncation = false;
        foreach (var region in snapshot.Unreadable)
        {
            var path = RepositoryPath.Normalize(region.Path) ?? region.Path;
            switch (region.Reason)
            {
                case UnreadableReason.TreeTruncated:
                    namedTruncation = true;
                    yield return path.Length == 0
                        ? "The repository listing was cut short, so units anywhere in it may be missing."
                        : $"The repository listing was cut short at '{path}', so units there may be missing.";
                    break;
                case UnreadableReason.Submodule:
                    yield return $"'{path}' is a git submodule; its contents live in another repository and were not read.";
                    break;
            }
        }

        if (snapshot.Truncated && !namedTruncation)
            yield return "The repository listing was cut short, so units anywhere in it may be missing.";

        // A submodule the tree lists without a matching Unreadable entry is just as unseen.
        foreach (var entry in snapshot.Tree.Entries.Where(e => e.Kind == PathEntryKind.Submodule))
        {
            if (!snapshot.Unreadable.Any(u => u.Reason == UnreadableReason.Submodule
                                              && RepositoryPath.Normalize(u.Path) == entry.Path))
                yield return $"'{entry.Path}' is a git submodule; its contents live in another repository and were not read.";
        }
    }
}

/// <summary>Snapshot reads shared by the mappers.</summary>
internal static class SnapshotManifests
{
    /// <summary>The detector name on every <see cref="Evidence"/> stage 1 writes.</summary>
    public const string Detector = "workspace-map";

    /// <summary>
    /// Every file path the snapshot knows exists: listed files, plus files recorded as unreadable
    /// that the listing never carried (a failed read is still a file DeployAI knows is there —
    /// fixture 38). Excluded directories (<c>node_modules</c>, build output) are dropped.
    /// </summary>
    public static IReadOnlyList<string> KnownFiles(RepositorySnapshot snapshot)
    {
        var files = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var entry in snapshot.Tree.Files)
            files.Add(entry.Path);
        foreach (var u in snapshot.Unreadable)
        {
            if (u.Reason is UnreadableReason.TreeTruncated or UnreadableReason.Submodule)
                continue;
            var path = RepositoryPath.Normalize(u.Path);
            if (!string.IsNullOrEmpty(path) && snapshot.Tree.KindOf(path) is null or PathEntryKind.File)
                files.Add(path);
        }

        return files.Where(f => !WorkspaceGlob.IsExcluded(f)).ToList();
    }

    /// <summary>
    /// Whether <paramref name="path"/> is a file the snapshot knows exists, read or not. A lockfile is
    /// usually too large to read; it still names the package manager by existing.
    /// </summary>
    public static bool FileExists(RepositorySnapshot snapshot, string path) =>
        snapshot.Tree.KindOf(path) == PathEntryKind.File
        || snapshot.Unreadable.Any(u => u.Reason is not (UnreadableReason.TreeTruncated or UnreadableReason.Submodule)
                                        && RepositoryPath.Normalize(u.Path) == path);

    /// <summary>Whether the snapshot cannot vouch for <paramref name="path"/> being absent.</summary>
    public static bool CouldNotLook(RepositorySnapshot snapshot, string path) =>
        !FileExists(snapshot, path) && snapshot.Lookup(path) == PathState.Unreadable;

    /// <summary>
    /// A user-readable reason when <paramref name="path"/>'s text is not in the snapshot, or null when
    /// it was read.
    /// </summary>
    public static string? UnreadReason(RepositorySnapshot snapshot, string path)
    {
        if (snapshot.TryReadText(path, out _))
            return null;

        var recorded = snapshot.Unreadable.FirstOrDefault(u => RepositoryPath.Normalize(u.Path) == path);
        var why = recorded?.Reason switch
        {
            UnreadableReason.TooLarge => "it is larger than DeployAI reads",
            UnreadableReason.Binary => "it is not text",
            UnreadableReason.ReadFailed => "reading it failed",
            UnreadableReason.ReadBudgetExceeded => "DeployAI ran out of its read budget before reaching it",
            UnreadableReason.TreeTruncated or UnreadableReason.Submodule => "it lies where the listing could not see",
            _ => "it was listed but not read",
        };
        var detail = string.IsNullOrWhiteSpace(recorded?.Detail) ? "" : $" ({recorded!.Detail})";
        return $"Could not read '{path}': {why}{detail}. The unit there is kept, but nothing in that file was used.";
    }

    /// <summary>
    /// A local path a manifest writes relative to its own directory (<c>../shared</c>, <c>./api</c>,
    /// <c>.</c>) as a repository directory: the root is <see cref="RepositoryPath.Root"/>, and null means it
    /// is not local (absolute, a URL, a module path) or leaves the repository.
    /// </summary>
    public static string? ResolveLocalDirectory(string baseDirectory, string relative)
    {
        var path = relative.Trim().Trim('"');
        if (path.Length == 0 || path[0] is '/' or '\\' || path.Contains(':'))
            return null;
        var segments = new List<string>(
            (RepositoryPath.Normalize(baseDirectory) ?? "").Split('/', StringSplitOptions.RemoveEmptyEntries));
        foreach (var segment in path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == ".")
                continue;
            if (segment == "..")
            {
                if (segments.Count == 0)
                    return null;
                segments.RemoveAt(segments.Count - 1);
                continue;
            }

            segments.Add(segment);
        }

        return string.Join('/', segments);
    }

    /// <summary>
    /// Parses JSON leniently (comments, trailing commas — <c>rush.json</c> has both). Null when the
    /// text is not a JSON object.
    /// </summary>
    public static JsonElement? ParseJsonObject(string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(text, new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            });
            return doc.RootElement.ValueKind == JsonValueKind.Object ? doc.RootElement.Clone() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>A string property of a JSON object, or null.</summary>
    public static string? StringProperty(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary>
    /// Whether a unit at <paramref name="appRoot"/> lies under an examples/templates/fixtures/docs or test
    /// directory (test, tests, testing, __tests__, test-*, test_*). Only the app root's ancestors count: <c>apps/docs</c> is a real site (fixture 3), while
    /// <c>docs/site</c> and <c>examples/basic</c> are not candidates worth a question (fixture 30).
    /// </summary>
    public static bool IsInExampleDirectory(string appRoot)
    {
        var segments = appRoot.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < segments.Length - 1; i++)
        {
            var s = segments[i].ToLowerInvariant();
            // test* means test directories, not every word that starts with "test": testimonials/api
            // and testnet/node are real apps, and hiding them behind the example flag loses them.
            if (s is "examples" or "example" or "samples" or "sample" or "templates" or "template"
                    or "fixtures" or "fixture" or "__fixtures__" or "docs" or "e2e"
                    or "test" or "tests" or "testing" or "__tests__"
                || s.StartsWith("test-", StringComparison.Ordinal)
                || s.StartsWith("test_", StringComparison.Ordinal))
                return true;
        }

        return false;
    }
}
