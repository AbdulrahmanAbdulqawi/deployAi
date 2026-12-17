using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using DeployAI.Core.Detection;
using DeployAI.Infrastructure.Detection;
using DeployAI.Infrastructure.GitHub;
using RichardSzalay.MockHttp;

namespace DeployAI.Tests.Detection.Corpus;

/// <summary>
/// Serves a <see cref="SnapshotFixture"/> as GitHub would, so a corpus case can be scanned through the
/// real <see cref="GitHubTreeReader"/> and <see cref="RepositorySnapshotService"/> and the requests it
/// costs counted at the HTTP boundary — the only place the "≤ 5 requests uncached" budget means
/// anything. It answers the three calls a scan makes, shaped as in
/// <see cref="RepositorySnapshotServiceTests"/>: the REST commits call that pins the ref (sha media
/// type, bare SHA body), the git trees call (recursive, or one level plus one recursive listing per
/// top-level directory once the first is truncated), and the GraphQL blob batch.
///
/// A fixture's file is served with its text; a file it lists but never read is served with a
/// placeholder body; a path it records as <see cref="UnreadableReason.ReadFailed"/> comes back as a
/// per-alias GraphQL error, as a 403 on one blob does (fixture 38). A truncated fixture's first
/// listing comes back <c>truncated: true</c>, and the subtree it says was cut short stays truncated
/// in the fallback listing too (fixture 32).
/// </summary>
public sealed class GitHubFixtureServer
{
    private const string Api = "https://api.github.com";

    private readonly RepositorySnapshot _fixture;
    private readonly HashSet<string> _truncatedSubtrees;
    private readonly Dictionary<string, string> _failedReads;

    public GitHubFixtureServer(SnapshotFixture fixture)
    {
        _fixture = fixture.Build();
        _truncatedSubtrees = _fixture.Unreadable
            .Where(u => u.Reason == UnreadableReason.TreeTruncated)
            .Select(u => u.Path)
            .ToHashSet(StringComparer.Ordinal);
        _failedReads = _fixture.Unreadable
            .Where(u => u.Reason == UnreadableReason.ReadFailed)
            .ToDictionary(u => u.Path, u => u.Detail ?? "Resource not accessible by integration", StringComparer.Ordinal);

        Handler = new MockHttpMessageHandler();
        Handler.When("*").Respond(Answer);
    }

    public MockHttpMessageHandler Handler { get; }

    /// <summary>Every request the server answered, in order, as "METHOD path?query".</summary>
    public List<string> Requests { get; } = [];

    /// <summary>The snapshot the real service takes of this server, on <c>main</c>.</summary>
    public Task<RepositorySnapshot> SnapshotAsync() =>
        new RepositorySnapshotService(new GitHubTreeReader(Handler.ToHttpClient()))
            .GetAsync(new RepositorySnapshotRequest("token", _fixture.Owner, _fixture.Repo, "main"), CancellationToken.None);

    /// <summary>
    /// How many top-level directories the truncated-listing fallback lists one by one: every directory
    /// at the root except the ones it never lists (<c>node_modules</c>, <c>.git</c>).
    /// </summary>
    public int TopLevelDirectories =>
        _truncatedSubtrees.Contains(RepositoryPath.Root)
            ? 0
            : _fixture.Tree.Entries.Count(e =>
                e.Kind == PathEntryKind.Directory && !e.Path.Contains('/') && e.Path is not ("node_modules" or ".git"));

    private async Task<HttpResponseMessage> Answer(HttpRequestMessage request)
    {
        var uri = request.RequestUri!;
        Requests.Add($"{request.Method} {uri.AbsolutePath}{uri.Query}");
        var repoPath = $"/repos/{_fixture.Owner}/{_fixture.Repo}";

        if (request.Method == HttpMethod.Get && uri.AbsolutePath == $"{repoPath}/commits/main")
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(_fixture.CommitSha, Encoding.UTF8, "application/vnd.github.sha") };

        if (request.Method == HttpMethod.Get && uri.AbsolutePath.StartsWith($"{repoPath}/git/trees/", StringComparison.Ordinal))
        {
            var treeish = Uri.UnescapeDataString(uri.AbsolutePath[$"{repoPath}/git/trees/".Length..]);
            var recursive = uri.Query == "?recursive=1";
            return Json(Tree(treeish, recursive));
        }

        if (request.Method == HttpMethod.Post && uri.AbsoluteUri == $"{Api}/graphql")
            return Json(await GraphQl(request));

        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    private JsonObject Tree(string treeish, bool recursive)
    {
        if (treeish == _fixture.CommitSha && recursive)
        {
            // A truncated fixture's recursive listing is cut short at once: the fallback has to run.
            return _fixture.Truncated
                ? Listing(treeish, [], truncated: true)
                : Listing(treeish, _fixture.Tree.Entries, truncated: false);
        }

        if (treeish == _fixture.CommitSha)
        {
            var rootTruncated = _truncatedSubtrees.Contains(RepositoryPath.Root);
            var topLevel = rootTruncated ? [] : _fixture.Tree.Entries.Where(e => !e.Path.Contains('/')).ToList();
            return Listing(treeish, topLevel, rootTruncated);
        }

        // A subtree, named by the tree SHA this server gave it in the root listing. The fallback's
        // subtree listing names entries relative to itself, so that SHA has to carry the directory:
        // "tree:apps" answers for everything under apps/.
        var directory = treeish["tree:".Length..];
        var below = _fixture.Tree.Entries
            .Where(e => e.Path.StartsWith(directory + "/", StringComparison.Ordinal))
            .Select(e => e with { Path = e.Path[(directory.Length + 1)..] })
            .ToList();
        return Listing(treeish, below, _truncatedSubtrees.Contains(directory));
    }

    private static JsonObject Listing(string sha, IEnumerable<PathEntry> entries, bool truncated)
    {
        var tree = new JsonArray();
        foreach (var entry in entries)
        {
            tree.Add(entry.Kind switch
            {
                PathEntryKind.Directory => new JsonObject { ["path"] = entry.Path, ["mode"] = "040000", ["type"] = "tree", ["sha"] = "tree:" + entry.Path },
                PathEntryKind.Submodule => new JsonObject { ["path"] = entry.Path, ["mode"] = "160000", ["type"] = "commit", ["sha"] = "commit:" + entry.Path },
                _ => new JsonObject { ["path"] = entry.Path, ["mode"] = "100644", ["type"] = "blob", ["sha"] = "blob:" + entry.Path, ["size"] = entry.Size ?? 64 },
            });
        }

        return new JsonObject { ["sha"] = sha, ["tree"] = tree, ["truncated"] = truncated };
    }

    private async Task<JsonObject> GraphQl(HttpRequestMessage request)
    {
        var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync())!.AsObject();
        var repository = new JsonObject();
        var errors = new JsonArray();

        foreach (var (key, value) in body["variables"]!.AsObject())
        {
            if (!key.StartsWith('e'))
                continue;
            var expression = value!.GetValue<string>();
            var path = expression[(expression.IndexOf(':') + 1)..];
            var alias = "f" + key[1..];

            if (_failedReads.TryGetValue(path, out var message))
            {
                repository[alias] = null;
                errors.Add(new JsonObject { ["type"] = "FORBIDDEN", ["path"] = new JsonArray("repository", alias), ["message"] = message });
                continue;
            }

            var text = _fixture.Files.TryGetValue(path, out var file) ? file.Text : "listed but not part of the fixture: " + path;
            repository[alias] = new JsonObject
            {
                ["text"] = text,
                ["byteSize"] = Encoding.UTF8.GetByteCount(text),
                ["isBinary"] = false,
                ["isTruncated"] = false,
            };
        }

        var payload = new JsonObject { ["data"] = new JsonObject { ["repository"] = repository } };
        if (errors.Count > 0)
            payload["errors"] = errors;
        return payload;
    }

    private static HttpResponseMessage Json(JsonObject payload) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"),
    };
}
