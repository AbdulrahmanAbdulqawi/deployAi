using System.Text.Json;
using System.Text.Json.Serialization;

namespace DeployAI.Core.Detection;

/// <summary>One path in a repository's tree listing.</summary>
/// <param name="Path">Repo-relative, in <see cref="RepositoryPath"/> form.</param>
/// <param name="Kind">File, directory or submodule.</param>
/// <param name="Size">Blob size in bytes, when the listing gave one.</param>
/// <param name="BlobSha">The blob's git SHA, when the listing gave one.</param>
public sealed record PathEntry(string Path, PathEntryKind Kind, long? Size = null, string? BlobSha = null);

/// <summary>
/// A repository's tree listing at one commit, queryable without reading any file.
/// </summary>
/// <remarks>
/// Paths are case-sensitive, as git's are: <c>Dockerfile</c> and <c>dockerfile</c> are different
/// files. Directories that the listing implies but does not list (a listing of blobs only) are
/// inferred, so <see cref="Children"/> works from any listing. The root is not an entry; it is always
/// <see cref="Contains"/>-ed as a directory. An index answers "listed or not"; whether an unlisted
/// path is absent or merely unseen is <see cref="RepositorySnapshot.Lookup"/>'s question.
/// </remarks>
[JsonConverter(typeof(PathIndexJsonConverter))]
public sealed class PathIndex
{
    /// <summary>An index with no entries.</summary>
    public static PathIndex Empty => new(Array.Empty<PathEntry>());

    private readonly Dictionary<string, PathEntry> _byPath;
    private readonly Dictionary<string, List<PathEntry>> _children;

    /// <summary>
    /// Builds an index from a listing, normalising each path and inferring missing parents. A path
    /// listed twice keeps its first entry; a path that would leave the repository, or names the root,
    /// is dropped.
    /// </summary>
    public PathIndex(IEnumerable<PathEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        _byPath = new Dictionary<string, PathEntry>(StringComparer.Ordinal);

        foreach (var entry in entries)
        {
            var path = RepositoryPath.Normalize(entry.Path);
            if (string.IsNullOrEmpty(path) || _byPath.ContainsKey(path))
                continue;
            _byPath[path] = entry with { Path = path };
        }

        foreach (var path in _byPath.Keys.ToList())
        {
            for (var parent = RepositoryPath.Parent(path); !string.IsNullOrEmpty(parent); parent = RepositoryPath.Parent(parent))
            {
                if (!_byPath.TryAdd(parent, new PathEntry(parent, PathEntryKind.Directory)))
                    break;
            }
        }

        Entries = _byPath.Values.OrderBy(e => e.Path, StringComparer.Ordinal).ToList();
        Files = Entries.Where(e => e.Kind == PathEntryKind.File).ToList();
        Directories = Entries.Where(e => e.Kind == PathEntryKind.Directory).ToList();

        _children = new Dictionary<string, List<PathEntry>>(StringComparer.Ordinal);
        foreach (var entry in Entries)
        {
            var parent = RepositoryPath.Parent(entry.Path)!;
            if (!_children.TryGetValue(parent, out var list))
                _children[parent] = list = [];
            list.Add(entry);
        }
    }

    /// <summary>Every entry, listed and inferred, in ordinal path order.</summary>
    public IReadOnlyList<PathEntry> Entries { get; }

    /// <summary>Whether <paramref name="path"/> is listed (or is the root).</summary>
    public bool Contains(string path) => KindOf(path) is not null;

    /// <summary>The kind of <paramref name="path"/>, or <c>null</c> when it is not listed.</summary>
    public PathEntryKind? KindOf(string path)
    {
        var normalized = RepositoryPath.Normalize(path);
        if (normalized is null)
            return null;
        if (normalized.Length == 0)
            return PathEntryKind.Directory;
        return _byPath.TryGetValue(normalized, out var entry) ? entry.Kind : null;
    }

    /// <summary>The entries directly inside <paramref name="directory"/>, in ordinal order.</summary>
    public IReadOnlyList<PathEntry> Children(string directory)
    {
        var normalized = RepositoryPath.Normalize(directory);
        return normalized is not null && _children.TryGetValue(normalized, out var list)
            ? list
            : Array.Empty<PathEntry>();
    }

    /// <summary>The directories directly inside <paramref name="directory"/>, in ordinal order.</summary>
    public IReadOnlyList<PathEntry> ChildDirectories(string directory) =>
        Children(directory).Where(e => e.Kind == PathEntryKind.Directory).ToList();

    /// <summary>Every file, in ordinal order.</summary>
    public IReadOnlyList<PathEntry> Files { get; }

    /// <summary>Every directory (not the root), in ordinal order.</summary>
    public IReadOnlyList<PathEntry> Directories { get; }

    /// <summary>Every file whose name is exactly <paramref name="fileName"/>, at any depth.</summary>
    public IReadOnlyList<PathEntry> FilesNamed(string fileName) =>
        Files.Where(e => string.Equals(RepositoryPath.FileName(e.Path), fileName, StringComparison.Ordinal)).ToList();

    /// <summary>Every file at any depth inside <paramref name="directory"/>.</summary>
    public IReadOnlyList<PathEntry> FilesUnder(string directory)
    {
        var normalized = RepositoryPath.Normalize(directory);
        return normalized is null
            ? Array.Empty<PathEntry>()
            : Files.Where(e => RepositoryPath.IsUnder(e.Path, normalized)).ToList();
    }
}

/// <summary>Writes a <see cref="PathIndex"/> as an array of its entries, and reads it back.</summary>
public sealed class PathIndexJsonConverter : JsonConverter<PathIndex>
{
    /// <inheritdoc />
    public override PathIndex? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
            return null;
        var entries = JsonSerializer.Deserialize<List<PathEntry>>(ref reader, options)
            ?? throw new JsonException("A path index must be an array of entries.");
        if (entries.Any(e => e is null || e.Path is null))
            throw new JsonException("A path index entry has no path.");
        return new PathIndex(entries);
    }

    /// <inheritdoc />
    public override void Write(Utf8JsonWriter writer, PathIndex value, JsonSerializerOptions options) =>
        JsonSerializer.Serialize(writer, value.Entries, options);
}
