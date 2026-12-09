using DeployAI.Core.Detection;

namespace DeployAI.Infrastructure.Detection.Dotnet;

/// <summary>
/// .NET workspaces (plan item 1.9; doc 14 §2.3): each solution that is not contained in another is a
/// workspace, each <c>.csproj</c>/<c>.fsproj</c> is a unit classified by SDK and <c>OutputType</c>, and
/// each <c>ProjectReference</c> is an edge.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item>Both <c>.sln</c> and <c>.slnx</c> are read (<see cref="DotnetSolutionReader"/>). Reading only
/// <c>.sln</c> is how a <c>.slnx</c> repository came to look like it had no solution (D14).</item>
/// <item>When one solution's projects are all in another's, only the larger is a workspace — a
/// repository with <c>All.sln</c> and a convenience <c>Api.sln</c> has one workspace, not two. Two
/// solutions that share projects without either containing the other are an
/// <see cref="Ambiguity"/> on <see cref="SpecOverrideFields.Solution"/> (fixture 12); a shared project
/// is still exactly one unit.</item>
/// <item>A project in no solution is a single-unit workspace of its own directory, and its references
/// are still edges. YemenHub's <c>backend/src</c> holds three project directories and no solution;
/// without the edges its API's build context could not reach the modules it references (fixture 11,
/// D14).</item>
/// <item>Every project file this sees is claimed, so <see cref="ManifestFallback"/> never makes a
/// second, unclassified unit of it. An unreadable or unparseable project file is still a unit, with
/// <see cref="Unit.ManifestReadable"/> false and a reason naming it.</item>
/// </list>
/// </remarks>
internal sealed class DotnetWorkspaceMapper : IWorkspaceMapper
{
    private sealed record Solution(string Path, string Directory, IReadOnlyList<string> Projects)
    {
        public HashSet<string> ProjectSet { get; } = new(Projects, StringComparer.Ordinal);
    }

    /// <inheritdoc />
    public WorkspaceMapperOutput Map(RepositorySnapshot snapshot, ISet<string> claimedManifests)
    {
        var known = SnapshotManifests.KnownFiles(snapshot);
        var projects = known
            .Where(f => CsprojFacts.IsProjectFile(f) && !claimedManifests.Contains(f))
            .ToList();
        var projectSet = new HashSet<string>(projects, StringComparer.Ordinal);
        var reasons = new List<string>();
        var ambiguities = new List<Ambiguity>();

        var solutions = ReadSolutions(snapshot, known, projectSet, reasons);
        var chosen = ChooseSolutions(solutions, ambiguities);

        var facts = new Dictionary<string, CsprojFacts?>(StringComparer.Ordinal);
        foreach (var project in projects)
            facts[project] = ReadFacts(snapshot, project, reasons);

        var workspaces = new List<WorkspaceRoot>();
        var units = new List<Unit>();
        var assigned = new HashSet<string>(StringComparer.Ordinal);

        foreach (var solution in chosen)
        {
            workspaces.Add(new WorkspaceRoot(
                solution.Directory,
                Ecosystem.DotNet,
                DetectedValue<string>.Detected(PackageManagerNames.DotNet, 1.0,
                    new Evidence(solution.Path,
                        $"{RepositoryPath.FileName(solution.Path)} lists {Count(solution.Projects.Count, "project")}; they restore together with the dotnet CLI",
                        SnapshotManifests.Detector, EvidenceTiers.ExplicitConfig)),
                solution.Path,
                null,
                [],
                []));

            foreach (var project in solution.Projects.Where(assigned.Add))
                units.Add(NewUnit(snapshot, project, solution.Directory, facts[project], reasons));
        }

        // Projects no solution lists: one workspace per directory, as a lone project restores on its own.
        foreach (var project in projects.Where(p => !assigned.Contains(p)))
        {
            var directory = RepositoryPath.Parent(project)!;
            if (!workspaces.Any(w => w.Path == directory && w.Ecosystem == Ecosystem.DotNet))
                workspaces.Add(new WorkspaceRoot(
                    directory,
                    Ecosystem.DotNet,
                    DetectedValue<string>.Detected(PackageManagerNames.DotNet, 1.0,
                        new Evidence(project, "a .NET project restores with the dotnet CLI", SnapshotManifests.Detector, EvidenceTiers.ExplicitConfig)),
                    project,
                    null,
                    [],
                    []));
            units.Add(NewUnit(snapshot, project, directory, facts[project], reasons));
        }

        foreach (var project in projects)
            claimedManifests.Add(project);

        return new WorkspaceMapperOutput(workspaces, units, ambiguities, reasons);
    }

    /// <summary>
    /// Every solution the snapshot read, with the projects it lists that exist in the repository. A
    /// solution that could not be read or parsed is named in a reason and contributes nothing; its
    /// projects are still mapped, on their own.
    /// </summary>
    private static List<Solution> ReadSolutions(
        RepositorySnapshot snapshot,
        IReadOnlyList<string> known,
        HashSet<string> projectSet,
        List<string> reasons)
    {
        var solutions = new List<Solution>();
        foreach (var path in known.Where(DotnetSolutionReader.IsSolutionFile))
        {
            if (!snapshot.TryReadText(path, out var text))
            {
                reasons.Add(SolutionUnreadReason(snapshot, path));
                continue;
            }

            var listed = DotnetSolutionReader.ReadProjects(path, text);
            if (listed is null)
            {
                reasons.Add($"Could not parse '{path}', so which projects it groups is unknown. The projects are mapped on their own.");
                continue;
            }

            var present = new List<string>();
            var missing = new List<string>();
            foreach (var project in listed.Where(CsprojFacts.IsProjectFile))
            {
                if (projectSet.Contains(project))
                    present.Add(project);
                else if (SnapshotManifests.CouldNotLook(snapshot, project))
                    reasons.Add($"'{path}' lists '{project}', which lies where the repository listing could not see, so that project may be missing.");
                else if (!SnapshotManifests.FileExists(snapshot, project))
                    missing.Add(project);
            }

            var missingList = string.Join(", ", missing.Select(m => $"'{m}'"));
            if (present.Count == 0)
            {
                // A solution grouping nothing that exists is not a workspace: it would be one with no
                // units, reported as detected.
                if (missing.Count > 0)
                    reasons.Add($"'{path}' lists only projects the repository does not have ({missingList}), so it groups nothing and is not used.");
                continue;
            }

            if (missing.Count > 0)
                reasons.Add($"'{path}' lists {missingList}, which the repository does not have, so building the whole solution would fail.");

            solutions.Add(new Solution(path, RepositoryPath.Parent(path)!, present));
        }

        return solutions;
    }

    private static string SolutionUnreadReason(RepositorySnapshot snapshot, string path)
    {
        // UnreadReason's wording ends by saying the unit there is kept; a solution is not a unit.
        var recorded = snapshot.Unreadable.FirstOrDefault(u => RepositoryPath.Normalize(u.Path) == path);
        var why = recorded?.Reason switch
        {
            UnreadableReason.TooLarge => "it is larger than DeployAI reads",
            UnreadableReason.Binary => "it is not text",
            UnreadableReason.ReadFailed => "reading it failed",
            UnreadableReason.ReadBudgetExceeded => "DeployAI ran out of its read budget before reaching it",
            _ => "it was listed but not read",
        };
        return $"Could not read '{path}': {why}. Which projects it groups is unknown, so they are mapped on their own.";
    }

    /// <summary>
    /// The solutions that become workspaces, most preferred first: shallowest, then <c>.slnx</c>
    /// before <c>.sln</c> (a repository part-way through migrating keeps both, listing the same
    /// projects), then by path. A solution whose projects another one contains is dropped; overlapping
    /// solutions where neither contains the other are kept, and each such group is one ambiguity.
    /// </summary>
    private static List<Solution> ChooseSolutions(List<Solution> solutions, List<Ambiguity> ambiguities)
    {
        var ordered = solutions
            .OrderBy(s => s.Directory.Length == 0 ? 0 : s.Directory.Count(c => c == '/') + 1)
            .ThenBy(s => s.Path.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(s => s.Path, StringComparer.Ordinal)
            .ToList();

        var kept = ordered
            .Where((s, i) => !ordered.Where((other, j) => j != i
                    && s.ProjectSet.IsSubsetOf(other.ProjectSet)
                    && (other.ProjectSet.Count > s.ProjectSet.Count || j < i))
                .Any())
            .ToList();

        // Groups of kept solutions connected by a shared project.
        var grouped = new HashSet<Solution>();
        foreach (var solution in kept)
        {
            if (grouped.Contains(solution))
                continue;
            var group = new List<Solution> { solution };
            for (var i = 0; i < group.Count; i++)
            {
                foreach (var other in kept.Where(o => !group.Contains(o) && o.ProjectSet.Overlaps(group[i].ProjectSet)))
                    group.Add(other);
            }

            grouped.UnionWith(group);
            if (group.Count < 2)
                continue;

            var candidates = group.Select(s => s.Path).OrderBy(p => p, StringComparer.Ordinal).ToList();
            var shared = group.SelectMany(s => s.Projects)
                .GroupBy(p => p, StringComparer.Ordinal)
                .Where(g => g.Count() > 1)
                .Select(g => g.Key)
                .OrderBy(p => p, StringComparer.Ordinal)
                .ToList();
            ambiguities.Add(new Ambiguity(
                SpecOverrideFields.Solution,
                CommonDirectory(group.Select(s => s.Directory)),
                candidates,
                $"{string.Join(" and ", candidates.Select(c => $"'{c}'"))} share {Count(shared.Count, "project")} "
                + $"({string.Join(", ", shared.Select(p => $"'{p}'"))}) and neither contains the other, so which one groups "
                + $"the projects is a choice. Until it is made, each shared project belongs to '{group[0].Path}'.",
                SolutionAlternatives(group, shared)));
        }

        return kept;
    }

    /// <summary>
    /// What choosing each solution of an overlapping group sets: every shared project it lists moves into
    /// its workspace (plan item 1.42). The pipeline adds any build context that moves with it. Recorded
    /// here because the answer is applied after detection, which cannot map the projects again.
    /// </summary>
    private static IReadOnlyDictionary<string, IReadOnlyList<CandidateValue>> SolutionAlternatives(
        IReadOnlyList<Solution> group, IReadOnlyList<string> shared)
    {
        var alternatives = new Dictionary<string, IReadOnlyList<CandidateValue>>(StringComparer.Ordinal);
        foreach (var solution in group.OrderBy(s => s.Path, StringComparer.Ordinal))
        {
            alternatives[solution.Path] = shared
                .Where(solution.ProjectSet.Contains)
                .Select(project => new CandidateValue(
                    RepositoryPath.Parent(project)!,
                    CandidateValue.WorkspaceRootField,
                    solution.Directory,
                    new Evidence(solution.Path, $"{RepositoryPath.FileName(solution.Path)} lists '{project}'",
                        SnapshotManifests.Detector, EvidenceTiers.ExplicitConfig)))
                .ToList();
        }

        return alternatives;
    }

    private static CsprojFacts? ReadFacts(RepositorySnapshot snapshot, string project, List<string> reasons)
    {
        if (!snapshot.TryReadText(project, out var text))
        {
            reasons.Add(SnapshotManifests.UnreadReason(snapshot, project)!);
            return null;
        }

        var facts = CsprojFacts.Parse(project, text);
        if (facts is null)
        {
            reasons.Add($"Could not parse '{project}' as an MSBuild project. The unit there is kept, but nothing in that file was used.");
            return null;
        }

        foreach (var reference in facts.ProjectReferences)
        {
            if (reference.Path is null)
                reasons.Add($"'{project}' references '{reference.Include}', which DeployAI cannot resolve to a path in the repository, "
                            + "so the build context may be missing what it needs.");
            else if (SnapshotManifests.CouldNotLook(snapshot, reference.Path))
                reasons.Add($"'{project}' references '{reference.Path}', which lies where the repository listing could not see, "
                            + "so that edge and the build context may be incomplete.");
            else if (!SnapshotManifests.FileExists(snapshot, reference.Path))
                reasons.Add($"'{project}' {DanglingReference(snapshot, reference)}.");
        }

        return facts;
    }

    private static Unit NewUnit(RepositorySnapshot snapshot, string project, string workspaceRoot, CsprojFacts? facts, List<string> reasons)
    {
        var appRoot = RepositoryPath.Parent(project)!;
        var dependsOn = facts is null
            ? []
            : facts.ProjectReferences
                .Where(r => r.Path is not null && CsprojFacts.IsProjectFile(r.Path) && SnapshotManifests.FileExists(snapshot, r.Path))
                .Select(r => RepositoryPath.Parent(r.Path)!)
                .Where(d => d != appRoot)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(d => d, StringComparer.Ordinal)
                .ToList();

        return new Unit(
            appRoot,
            Path.GetFileNameWithoutExtension(RepositoryPath.FileName(project)),
            Ecosystem.DotNet,
            project,
            workspaceRoot,
            facts?.Kind ?? UnitKind.Unknown,
            dependsOn,
            SnapshotManifests.IsInExampleDirectory(appRoot),
            facts is not null);
    }

    /// <summary>
    /// Says that <paramref name="reference"/> points at a file the repository does not have, naming the
    /// file it most likely meant when one differs only in letter case. Windows and macOS resolve such a
    /// reference and a Linux build does not, so the project builds on the author's machine and fails in
    /// the container — the edge is dropped either way, and this is the only place that says why.
    /// </summary>
    internal static string DanglingReference(RepositorySnapshot snapshot, DotnetProjectReference reference)
    {
        var caseMatch = SnapshotManifests.KnownFiles(snapshot)
            .FirstOrDefault(f => string.Equals(f, reference.Path, StringComparison.OrdinalIgnoreCase));
        return caseMatch is not null
            ? $"references '{reference.Include}', but '{reference.Path}' does not exist: the repository has '{caseMatch}', "
              + "which differs only in letter case, so the reference resolves on Windows and fails a Linux build"
            : $"references '{reference.Include}', but '{reference.Path}' does not exist in the repository, so the build will fail whatever its context";
    }

    /// <summary>The deepest directory every one of <paramref name="directories"/> is under.</summary>
    internal static string CommonDirectory(IEnumerable<string> directories)
    {
        string[]? common = null;
        foreach (var directory in directories)
        {
            var segments = directory.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (common is null)
            {
                common = segments;
                continue;
            }

            var n = 0;
            while (n < common.Length && n < segments.Length && common[n] == segments[n])
                n++;
            common = common[..n];
        }

        return common is null ? RepositoryPath.Root : string.Join('/', common);
    }

    private static string Count(int n, string noun) => n == 1 ? $"1 {noun}" : $"{n} {noun}s";
}
