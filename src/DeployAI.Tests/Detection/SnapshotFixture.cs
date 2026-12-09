using DeployAI.Core.Detection;

namespace DeployAI.Tests.Detection;

/// <summary>
/// Builds a <see cref="RepositorySnapshot"/> for detection tests without a GitHub call:
/// <c>SnapshotFixture.Repo("o/r").At(sha).File("web/package.json", "{...}").Build()</c>.
/// Paths are given in any form <see cref="RepositoryPath.Normalize"/> accepts and stored normalised.
/// </summary>
public sealed class SnapshotFixture
{
    /// <summary>The commit every fixture is at unless <see cref="At"/> says otherwise.</summary>
    public const string DefaultSha = "0123456789abcdef0123456789abcdef01234567";

    private readonly string _owner;
    private readonly string _repo;
    private string _sha = DefaultSha;
    private string? _requestedRef = "main";
    private bool _truncated;
    private int _requestsSpent;
    private DateTimeOffset _takenAt = new(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);
    private readonly List<PathEntry> _entries = [];
    private readonly Dictionary<string, SnapshotFile> _files = new(StringComparer.Ordinal);
    private readonly List<UnreadablePath> _unreadable = [];

    private SnapshotFixture(string owner, string repo)
    {
        _owner = owner;
        _repo = repo;
    }

    /// <summary>Starts a fixture for <c>owner/repo</c>.</summary>
    public static SnapshotFixture Repo(string ownerAndRepo)
    {
        var parts = ownerAndRepo.Split('/', 2);
        if (parts.Length != 2 || parts[0].Length == 0 || parts[1].Length == 0)
            throw new ArgumentException($"Expected 'owner/repo', got '{ownerAndRepo}'.", nameof(ownerAndRepo));
        return new SnapshotFixture(parts[0], parts[1]);
    }

    /// <summary>The commit the snapshot is at.</summary>
    public SnapshotFixture At(string commitSha)
    {
        _sha = commitSha;
        return this;
    }

    /// <summary>The ref the caller asked for.</summary>
    public SnapshotFixture Ref(string? requestedRef)
    {
        _requestedRef = requestedRef;
        return this;
    }

    /// <summary>A file that was listed and read.</summary>
    public SnapshotFixture File(string path, string text)
    {
        var p = Norm(path);
        var size = System.Text.Encoding.UTF8.GetByteCount(text);
        _entries.Add(new PathEntry(p, PathEntryKind.File, size));
        _files[p] = new SnapshotFile(p, text, size);
        return this;
    }

    /// <summary>A file that was listed but not read.</summary>
    public SnapshotFixture Path(string path, long? size = null)
    {
        _entries.Add(new PathEntry(Norm(path), PathEntryKind.File, size));
        return this;
    }

    /// <summary>A directory, listed even if nothing below it is.</summary>
    public SnapshotFixture Dir(string path)
    {
        _entries.Add(new PathEntry(Norm(path), PathEntryKind.Directory));
        return this;
    }

    /// <summary>A submodule: listed, and recorded as unreadable.</summary>
    public SnapshotFixture Submodule(string path)
    {
        var p = Norm(path);
        _entries.Add(new PathEntry(p, PathEntryKind.Submodule));
        _unreadable.Add(new UnreadablePath(p, UnreadableReason.Submodule));
        return this;
    }

    /// <summary>A path recorded as unreadable for <paramref name="reason"/>.</summary>
    public SnapshotFixture Unreadable(string path, UnreadableReason reason, string? detail = null)
    {
        _unreadable.Add(new UnreadablePath(Norm(path), reason, detail));
        return this;
    }

    /// <summary>
    /// The listing was cut short at <paramref name="subtreePath"/> (the whole tree when omitted).
    /// </summary>
    public SnapshotFixture Truncated(string? subtreePath = null)
    {
        _truncated = true;
        _unreadable.Add(new UnreadablePath(Norm(subtreePath ?? RepositoryPath.Root), UnreadableReason.TreeTruncated));
        return this;
    }

    /// <summary>How many requests the snapshot cost.</summary>
    public SnapshotFixture Requests(int requestsSpent)
    {
        _requestsSpent = requestsSpent;
        return this;
    }

    /// <summary>When the snapshot was taken.</summary>
    public SnapshotFixture TakenAt(DateTimeOffset takenAt)
    {
        _takenAt = takenAt;
        return this;
    }

    /// <summary>The snapshot.</summary>
    public RepositorySnapshot Build() => new()
    {
        Owner = _owner,
        Repo = _repo,
        RequestedRef = _requestedRef,
        CommitSha = _sha,
        Tree = new PathIndex(_entries),
        Files = new Dictionary<string, SnapshotFile>(_files, StringComparer.Ordinal),
        Truncated = _truncated,
        Unreadable = _unreadable.ToList(),
        RequestsSpent = _requestsSpent,
        TakenAt = _takenAt,
    };

    private static string Norm(string path) =>
        RepositoryPath.Normalize(path) ?? throw new ArgumentException($"Path '{path}' leaves the repository.", nameof(path));
}

/// <summary>Detection results shaped beyond what a snapshot can produce.</summary>
public static class DetectionResultFixtures
{
    /// <summary>
    /// <paramref name="result"/> with an application unit no detector reads at <paramref name="appRoot"/>.
    /// Each ecosystem that stood in for "an app detection cannot read" (Python, Go, PHP, Ruby, then Java in
    /// plan item 2.13, Elixir in 2.20, Deno in 2.23) has since been detected, and the workspace map reads no manifest of an undetectable
    /// ecosystem, so the projector's handling of one can only be reached with a unit added here.
    /// </summary>
    public static DetectionResult WithUndetectableApp(this DetectionResult result, string appRoot) =>
        result with
        {
            Units =
            [
                .. result.Units,
                new Unit(appRoot, null, Ecosystem.Unknown, RepositoryPath.Combine(appRoot, "mix.exs")!, appRoot,
                    UnitKind.Application, [], InExampleDirectory: false, ManifestReadable: true),
            ],
        };
}
