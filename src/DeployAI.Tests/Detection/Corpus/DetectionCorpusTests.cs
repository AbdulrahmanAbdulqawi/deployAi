using DeployAI.Core.Detection;
using DeployAI.Infrastructure.Detection;
using Xunit.Sdk;

namespace DeployAI.Tests.Detection.Corpus;

/// <summary>
/// Runs every <see cref="DetectionCorpus"/> case (plan item 1.44) three ways: the pipeline's answer
/// field by field against the expectation; the same snapshot detected twice, which must serialise to
/// the same <see cref="DetectionJson"/> (a cached result and a fresh one are one answer, DD-2); and
/// the snapshot taken through the real GitHub reader against <see cref="GitHubFixtureServer"/>, which
/// must cost at most five requests — Phase 1's "a scan costs ≤ 5 GitHub requests uncached" (doc 14 §5),
/// counted both by the service and at the HTTP boundary, since a service that under-counts its own
/// requests would pass the first check alone.
/// </summary>
public class DetectionCorpusTests
{
    private const int RequestBudget = 5;

    private static readonly DetectionPipeline Pipeline = new();

    public static TheoryData<string> Ids()
    {
        var data = new TheoryData<string>();
        foreach (var c in DetectionCorpus.All)
            data.Add(c.Id);
        return data;
    }

    [Fact]
    public void TheCorpusCoversEveryResearchFixture_AndEveryLayout()
    {
        var numbers = DetectionCorpus.All
            .Select(c => c.Id.TrimEnd('a', 'b'))
            .Where(id => int.TryParse(id, out _))
            .Select(int.Parse)
            .ToHashSet();
        // 1–38 are research §6.4's fixtures; 39 and 40 are plan 3.3's declared schedules.
        Assert.Equal(Enumerable.Range(1, 40), numbers.Order());

        var layouts = DetectionCorpus.All.Select(c => c.Id).Where(id => id.Length == 1 && char.IsAsciiLetterUpper(id[0]));
        Assert.Equal(["A", "B", "C", "D", "E", "F"], layouts.Order());

        Assert.Equal(DetectionCorpus.All.Count, DetectionCorpus.All.Select(c => c.Id).Distinct().Count());
    }

    [Theory]
    [MemberData(nameof(Ids))]
    public void TheAnswerIsTheExpectedOne_FieldByField(string id)
    {
        var corpusCase = DetectionCorpus.Get(id);
        var result = Pipeline.Detect(corpusCase.Tree().Build(), []);
        var expected = corpusCase.Expected;
        var check = new Check(corpusCase, result);

        check.Equal("plan shape", expected.PlanShape, result.PlanShape);
        check.Equal("compose path", expected.ComposePath, result.ComposePath);
        check.Equal("declared processes",
            string.Join(", ", expected.Processes),
            string.Join(", ", (result.Processes ?? []).Select(p => $"{p.UnitPath}:{p.Name}:{p.Role}:{p.Command}@{Schedule(p.Schedule)}")));
        check.Equal("declared datastores",
            string.Join(", ", expected.Datastores),
            result.Datastores is null
                ? "<not looked at>"
                : string.Join(", ", result.Datastores.Select(d => $"{d.Name}:{d.Engine}:{d.Version}:{d.SourcePath}")));
        check.Equal("is inconclusive", expected.IsInconclusive, result.IsInconclusive);
        foreach (var reason in expected.ReasonSubstrings)
            check.True($"an inconclusive reason containing '{reason}'", result.InconclusiveReasons.Any(r => r.Contains(reason, StringComparison.Ordinal)));
        if (!expected.IsInconclusive)
            check.Equal("inconclusive reasons", "", string.Join(" | ", result.InconclusiveReasons));

        // Deployables, in the order the result keeps them (by app root, then role).
        check.Equal("deployables",
            string.Join(", ", expected.Deployables.Select(d => $"{d.AppRoot}:{d.Role}")),
            string.Join(", ", result.Deployables.Select(d => $"{d.AppRoot}:{d.Role}")));
        foreach (var (want, got) in expected.Deployables.Zip(result.Deployables))
        {
            var at = $"deployable '{want.AppRoot}'";
            check.Equal($"{at} framework", want.Framework, got.Framework.Value);
            check.Equal($"{at} build context", want.BuildContext, got.Build.BuildContext.Value);
            check.Equal($"{at} working directory", want.WorkingDirectory, got.Build.WorkingDirectory.Value);
            check.Equal($"{at} install command", want.Install, Of(got.Build.InstallCommand));
            check.Equal($"{at} build command", want.Build, Of(got.Build.BuildCommand));
            check.Equal($"{at} start command", want.Start, Of(got.Run.StartCommand));
            check.Equal($"{at} output directory", want.OutputDirectory, got.Build.OutputDirectory.Value);
            check.Equal($"{at} release command", want.ReleaseOrNa, Of(got.Run.ReleaseCommand ?? DetectedValue<string>.NotApplicable("none")));
            check.Equal($"{at} Dockerfile path", want.DockerfilePath, got.Build.DockerfilePath.Value);
        }

        // Excluded units: every unit the result keeps that is not deployed, with what it was taken for.
        check.Equal("excluded units",
            string.Join(", ", expected.Excluded.Select(x => $"{x.AppRoot}:{x.Ecosystem}:{x.Kind}")),
            string.Join(", ", Excluded(result).Select(u => $"{u.AppRoot}:{u.Ecosystem}:{u.Kind}")));

        check.Equal("ambiguities",
            string.Join(" ; ", expected.Ambiguities.Select(a => $"{a.Field}@{a.UnitPath}[{string.Join(",", a.Candidates)}]")),
            string.Join(" ; ", result.Ambiguities.Select(a => $"{a.Field}@{a.UnitPath}[{string.Join(",", a.Candidates)}]")));

        check.ThrowIfAny();
    }

    [Theory]
    [MemberData(nameof(Ids))]
    public void DetectingTheSameSnapshotTwice_SerialisesToTheSameJson(string id)
    {
        var snapshot = DetectionCorpus.Get(id).Tree().Build();

        var first = DetectionJson.SerializeResult(Pipeline.Detect(snapshot, []));
        var second = DetectionJson.SerializeResult(new DetectionPipeline().Detect(snapshot, []));

        Assert.Equal(first, second);
    }

    /// <summary>
    /// The budget. A truncated listing (fixture 32) is the one exemption: GitHub cut the recursive
    /// listing short, so the service lists the root and then each top-level directory once —
    /// 1 ref + 1 truncated tree + 1 root + one per top-level directory + the reads. That is the
    /// fallback's bound, and it is asserted exactly instead of the budget, so it cannot grow unseen.
    /// Every other case must also detect, through GitHub, to the same answer as the in-memory fixture.
    /// </summary>
    [Theory]
    [MemberData(nameof(Ids))]
    public async Task ASnapshotThroughGitHub_CostsAtMostFiveRequests(string id)
    {
        var corpusCase = DetectionCorpus.Get(id);
        var server = new GitHubFixtureServer(corpusCase.Tree());

        var snapshot = await server.SnapshotAsync();

        var trail = $"{corpusCase}: {string.Join(" | ", server.Requests)}";
        Assert.True(snapshot.RequestsSpent == server.Requests.Count,
            $"{trail}: the service counted {snapshot.RequestsSpent}, the server answered {server.Requests.Count}");

        if (snapshot.Truncated)
        {
            var reads = server.Requests.Count(r => r.StartsWith("POST /graphql", StringComparison.Ordinal));
            Assert.True(reads <= 1, $"{trail}: {reads} read batches");
            Assert.Equal(3 + server.TopLevelDirectories + reads, server.Requests.Count);
            return;
        }

        Assert.True(server.Requests.Count <= RequestBudget, $"{trail}: {server.Requests.Count} requests, over the budget of {RequestBudget}");
        Assert.True(snapshot.RequestsSpent <= RequestBudget, $"{trail}: RequestsSpent {snapshot.RequestsSpent}");

        // The budget only means something if the scan inside it was complete: a service that read
        // fewer manifests would pass the count trivially. So the snapshot taken through GitHub must
        // detect to exactly the answer the in-memory fixture gives — which also proves the fixture
        // server serves the fixture faithfully.
        var throughGitHub = DetectionJson.SerializeResult(Pipeline.Detect(snapshot, []));
        var inMemory = DetectionJson.SerializeResult(Pipeline.Detect(corpusCase.Tree().Build(), []));
        Assert.True(inMemory == throughGitHub, $"{trail}: the snapshot read through GitHub detects differently from the fixture");
    }

    [Fact]
    public async Task TheFixtureServer_ServesTheFixturesFiles_AndA403AsAnUnreadableRead()
    {
        var server = new GitHubFixtureServer(DetectionCorpus.Get("38").Tree());

        var snapshot = await server.SnapshotAsync();

        Assert.Equal(SnapshotFixture.DefaultSha, snapshot.CommitSha);
        Assert.Contains("\"next\"", snapshot.Files["apps/web/package.json"].Text, StringComparison.Ordinal);
        var failed = Assert.Single(snapshot.Unreadable);
        Assert.Equal("apps/api/package.json", failed.Path);
        Assert.Equal(UnreadableReason.ReadFailed, failed.Reason);
        Assert.Equal(["GET /repos/o/r/commits/main", $"GET /repos/o/r/git/trees/{SnapshotFixture.DefaultSha}?recursive=1", "POST /graphql"], server.Requests);
    }

    [Fact]
    public async Task TheFixtureServer_ServesATruncatedFixture_ThroughThePerDirectoryFallback()
    {
        var server = new GitHubFixtureServer(DetectionCorpus.Get("32a").Tree());

        var snapshot = await server.SnapshotAsync();

        Assert.True(snapshot.Truncated);
        Assert.Equal(PathState.FileRead, snapshot.Lookup("apps/web/package.json"));
        Assert.Contains(snapshot.Unreadable, u => u.Path == "packages" && u.Reason == UnreadableReason.TreeTruncated);
        Assert.Equal(2, server.TopLevelDirectories);
        Assert.Equal(1 + 1 + 1 + 2 + 1, server.Requests.Count);
    }

    private static ExpectedValue Of(DetectedValue<string> value) => new(value.Value, value.Status);

    // A process's schedule; a null one (a pipeline that did not look) reads as such, never as a status.
    private static string Schedule(DetectedValue<string>? value) => value is null ? "<not looked at>" : Of(value).ToString();

    /// <summary>
    /// The units no deployable was made from. Matched by manifest, not by directory: a Rust CLI or a
    /// MkDocs requirements.txt at the root shares its directory with the app that does deploy
    /// (fixtures 13 and 14), and matching on the app root would hide exactly the unit those fixtures
    /// are about.
    /// </summary>
    internal static IEnumerable<Unit> Excluded(DetectionResult result)
    {
        var manifests = result.Deployables.Where(d => d.ManifestPath is not null).Select(d => d.ManifestPath!).ToHashSet(StringComparer.Ordinal);
        var roots = result.Deployables.Where(d => d.ManifestPath is null).Select(d => d.AppRoot).ToHashSet(StringComparer.Ordinal);
        return result.Units.Where(u => !manifests.Contains(u.ManifestPath) && !roots.Contains(u.AppRoot));
    }

    /// <summary>Collects every mismatch so one run names them all, each with the fixture and the field.</summary>
    private sealed class Check(CorpusCase corpusCase, DetectionResult result)
    {
        private readonly List<string> _failures = [];

        public void Equal<T>(string field, T expected, T actual)
        {
            if (!EqualityComparer<T>.Default.Equals(expected, actual))
                _failures.Add($"  {field}: expected <{expected?.ToString() ?? "null"}> but was <{actual?.ToString() ?? "null"}>");
        }

        public void True(string what, bool condition)
        {
            if (!condition)
                _failures.Add($"  expected {what}");
        }

        public void ThrowIfAny()
        {
            if (_failures.Count == 0)
                return;
            throw new XunitException(
                $"Fixture {corpusCase}\n{string.Join("\n", _failures)}\n  reasons: {string.Join(" | ", result.InconclusiveReasons)}");
        }
    }
}
