using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DeployAI.Core.Exceptions;
using DeployAI.Infrastructure;
using DeployAI.Infrastructure.GitHub;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using RichardSzalay.MockHttp;

namespace DeployAI.Tests.Infrastructure;

/// <summary>
/// The GitHub seam the repository snapshot is built on: pin a ref to a commit, list the whole tree
/// in one call, and read every manifest-class file in one or two GraphQL round trips instead of the
/// 25-400 sequential contents-API requests a scan costs today
/// (docs/research/detection-and-root-resolution.md §5.2, strategy C). Every test is at the HTTP
/// boundary: request built, response parsed, against faked payloads — CI never reaches GitHub.
/// </summary>
public class GitHubTreeReaderTests
{
    private const string Sha = "0123456789abcdef0123456789abcdef01234567";
    private const string GraphQlUrl = "https://api.github.com/graphql";

    private static GitHubTreeReader CreateReader(MockHttpMessageHandler handler) => new(handler.ToHttpClient());

    // ---- ResolveCommitShaAsync ----------------------------------------------------------------

    [Fact]
    public async Task ResolveCommitSha_ReturnsAFullShaLowercased_WithoutAnyRequest()
    {
        var handler = new MockHttpMessageHandler();
        var anything = handler.When("*").Respond(HttpStatusCode.InternalServerError);

        var sha = await CreateReader(handler).ResolveCommitShaAsync(
            "token", "owner", "repo", "0123456789ABCDEF0123456789ABCDEF01234567", CancellationToken.None);

        Assert.Equal(Sha, sha);
        Assert.Equal(0, handler.GetMatchCount(anything));
    }

    [Fact]
    public async Task ResolveCommitSha_ResolvesABranch_ThroughTheShaMediaType()
    {
        var handler = new MockHttpMessageHandler();
        var commits = handler.When(HttpMethod.Get, "https://api.github.com/repos/owner/repo/commits/feature%2Flogin")
            .WithHeaders("Accept", "application/vnd.github.sha")
            .WithHeaders("Authorization", "Bearer token")
            .Respond("application/vnd.github.sha", Sha);

        var sha = await CreateReader(handler).ResolveCommitShaAsync(
            "token", "owner", "repo", "feature/login", CancellationToken.None);

        Assert.Equal(Sha, sha);
        Assert.Equal(1, handler.GetMatchCount(commits));
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.UnprocessableEntity)]
    public async Task ResolveCommitSha_ReturnsNull_ForAnUnknownRef(HttpStatusCode status)
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, "https://api.github.com/repos/owner/repo/commits/no-such-branch")
            .Respond(status);

        var sha = await CreateReader(handler).ResolveCommitShaAsync(
            "token", "owner", "repo", "no-such-branch", CancellationToken.None);

        Assert.Null(sha);
    }

    [Fact]
    public async Task ResolveCommitSha_ReportsRateLimit_OnAThrottled403()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, "https://api.github.com/repos/owner/repo/commits/main")
            .Respond(_ =>
            {
                var response = new HttpResponseMessage(HttpStatusCode.Forbidden);
                response.Headers.Add("x-ratelimit-remaining", "0");
                return response;
            });

        var exception = await Assert.ThrowsAsync<DeployAIException>(() =>
            CreateReader(handler).ResolveCommitShaAsync("token", "owner", "repo", "main", CancellationToken.None));

        Assert.Equal("github_rate_limited", exception.ErrorCode);
    }

    // ---- GetTreeAsync -------------------------------------------------------------------------

    [Fact]
    public async Task GetTree_Recursive_ParsesBlobsTreesAndSubmodules()
    {
        var handler = new MockHttpMessageHandler();
        var tree = handler.When(HttpMethod.Get, $"https://api.github.com/repos/owner/repo/git/trees/{Sha}")
            .WithExactQueryString("recursive=1")
            .WithHeaders("Authorization", "Bearer token")
            .Respond("application/json", $$"""
            {
              "sha": "{{Sha}}",
              "url": "https://api.github.com/repos/owner/repo/git/trees/{{Sha}}",
              "tree": [
                { "path": "package.json", "mode": "100644", "type": "blob", "sha": "aaa", "size": 512, "url": "x" },
                { "path": "apps", "mode": "040000", "type": "tree", "sha": "bbb", "url": "x" },
                { "path": "vendor/lib", "mode": "160000", "type": "commit", "sha": "ccc" }
              ],
              "truncated": true
            }
            """);

        var listing = await CreateReader(handler).GetTreeAsync("token", "owner", "repo", Sha, recursive: true, CancellationToken.None);

        Assert.Equal(1, handler.GetMatchCount(tree));
        Assert.Equal(Sha, listing.Sha);
        Assert.True(listing.Truncated);
        Assert.Equal(3, listing.Entries.Count);

        var file = listing.Entries[0];
        Assert.Equal("package.json", file.Path);
        Assert.Equal("100644", file.Mode);
        Assert.Equal(GitHubTreeEntryType.Blob, file.Type);
        Assert.Equal("aaa", file.Sha);
        Assert.Equal(512, file.Size);

        Assert.Equal(GitHubTreeEntryType.Tree, listing.Entries[1].Type);
        Assert.Null(listing.Entries[1].Size);
        Assert.Equal(GitHubTreeEntryType.Commit, listing.Entries[2].Type);
    }

    [Fact]
    public async Task GetTree_NonRecursive_OmitsTheRecursiveQuery()
    {
        var handler = new MockHttpMessageHandler();
        var tree = handler.When(HttpMethod.Get, $"https://api.github.com/repos/owner/repo/git/trees/{Sha}")
            .WithExactQueryString(string.Empty)
            .Respond("application/json", $$"""{ "sha": "{{Sha}}", "tree": [], "truncated": false }""");

        var listing = await CreateReader(handler).GetTreeAsync("token", "owner", "repo", Sha, recursive: false, CancellationToken.None);

        Assert.Equal(1, handler.GetMatchCount(tree));
        Assert.False(listing.Truncated);
        Assert.Empty(listing.Entries);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.UnprocessableEntity)]
    public async Task GetTree_ReportsTreeNotFound_WithoutClaimingWhichOfTheTwoCausesItWas(HttpStatusCode status)
    {
        // GitHub answers 404 both for a commit force-pushed away and for a private repository the
        // token cannot see. The message must not assert the first when it may be the second.
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, $"https://api.github.com/repos/owner/repo/git/trees/{Sha}").Respond(status);

        var exception = await Assert.ThrowsAsync<DeployAIException>(() =>
            CreateReader(handler).GetTreeAsync("token", "owner", "repo", Sha, recursive: true, CancellationToken.None));

        Assert.Equal("github_tree_not_found", exception.ErrorCode);
        Assert.Contains("force-push", exception.Message);
        Assert.Contains("access", exception.Message);
    }

    // ---- ReadTextFilesAsync -------------------------------------------------------------------

    [Fact]
    public async Task ReadTextFiles_25Paths_IsOneGraphQlPost_WithExpressionsAsVariables()
    {
        var handler = new MockHttpMessageHandler();
        var bodies = new List<JsonObject>();
        var post = handler.When(HttpMethod.Post, GraphQlUrl)
            .WithHeaders("Authorization", "Bearer token")
            .Respond(request => Answer(request, bodies));

        // One path carries a double quote: interpolated into the query text it would break the
        // document; as a variable it is just a string.
        var paths = Enumerable.Range(0, 24).Select(i => $"apps/app{i}/package.json").Append("odd\"name/package.json").ToList();

        var batch = await CreateReader(handler).ReadTextFilesAsync("token", "owner", "repo", Sha, paths, CancellationToken.None);

        Assert.Equal(1, handler.GetMatchCount(post));
        Assert.Equal(1, batch.Requests);
        Assert.Equal(25, batch.Files.Count);
        Assert.All(batch.Files, f => Assert.Equal(GitHubBlobReadOutcome.Read, f.Outcome));
        Assert.Equal(paths, batch.Files.Select(f => f.Path));
        Assert.Equal("content of odd\"name/package.json", batch.Files[24].Text);

        var body = Assert.Single(bodies);
        var query = body["query"]!.GetValue<string>();
        var variables = body["variables"]!.AsObject();
        Assert.Equal($"{Sha}:apps/app0/package.json", variables["e0"]!.GetValue<string>());
        Assert.Equal($"{Sha}:odd\"name/package.json", variables["e24"]!.GetValue<string>());
        Assert.Equal("owner", variables["owner"]!.GetValue<string>());
        Assert.Equal("repo", variables["name"]!.GetValue<string>());
        Assert.Contains("$e24:String!", query.Replace(" ", string.Empty));
        Assert.Contains("f24:object(expression:$e24)", query.Replace(" ", string.Empty));
        Assert.DoesNotContain(Sha, query);
        Assert.DoesNotContain("package.json", query);
    }

    [Fact]
    public async Task ReadTextFiles_41Paths_IsTwoGraphQlPosts()
    {
        var handler = new MockHttpMessageHandler();
        var bodies = new List<JsonObject>();
        var post = handler.When(HttpMethod.Post, GraphQlUrl).Respond(request => Answer(request, bodies));

        var paths = Enumerable.Range(0, 41).Select(i => $"p{i}/package.json").ToList();

        var batch = await CreateReader(handler).ReadTextFilesAsync("token", "owner", "repo", Sha, paths, CancellationToken.None);

        Assert.Equal(2, handler.GetMatchCount(post));
        Assert.Equal(2, batch.Requests);
        Assert.Equal(41, batch.Files.Count);
        Assert.Equal(40, bodies[0]["variables"]!.AsObject().Count(kv => kv.Key.StartsWith('e')));
        Assert.Equal(1, bodies[1]["variables"]!.AsObject().Count(kv => kv.Key.StartsWith('e')));
        Assert.Equal($"{Sha}:p40/package.json", bodies[1]["variables"]!["e0"]!.GetValue<string>());
        Assert.All(batch.Files, f => Assert.Equal(GitHubBlobReadOutcome.Read, f.Outcome));
    }

    [Fact]
    public async Task ReadTextFiles_MapsEachAliasToItsOutcome()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Post, GraphQlUrl).Respond("application/json", """
        {
          "data": {
            "repository": {
              "f0": { "text": "{\"name\":\"web\"}", "byteSize": 14, "isBinary": false, "isTruncated": false },
              "f1": null,
              "f2": { "text": null, "byteSize": 2048, "isBinary": true, "isTruncated": false },
              "f3": { "text": "partial", "byteSize": 900000, "isBinary": false, "isTruncated": true },
              "f4": null
            }
          },
          "errors": [
            { "type": "SERVICE_UNAVAILABLE", "path": ["repository", "f4"], "message": "Something went wrong reading the blob" }
          ]
        }
        """);

        var paths = new[] { "package.json", "pnpm-lock.yaml", "logo.png", "huge.json", "flaky.json" };
        var batch = await CreateReader(handler).ReadTextFilesAsync("token", "owner", "repo", Sha, paths, CancellationToken.None);

        Assert.Equal(1, batch.Requests);
        var byPath = batch.Files.ToDictionary(f => f.Path);

        Assert.Equal(GitHubBlobReadOutcome.Read, byPath["package.json"].Outcome);
        Assert.Equal("{\"name\":\"web\"}", byPath["package.json"].Text);
        Assert.Equal(14, byPath["package.json"].ByteSize);

        Assert.Equal(GitHubBlobReadOutcome.Missing, byPath["pnpm-lock.yaml"].Outcome);
        Assert.Null(byPath["pnpm-lock.yaml"].Text);

        Assert.Equal(GitHubBlobReadOutcome.Binary, byPath["logo.png"].Outcome);
        Assert.Null(byPath["logo.png"].Text);
        Assert.Equal(2048, byPath["logo.png"].ByteSize);

        Assert.Equal(GitHubBlobReadOutcome.TooLarge, byPath["huge.json"].Outcome);
        Assert.Equal(900000, byPath["huge.json"].ByteSize);

        // A read that failed is never reported as absent.
        Assert.Equal(GitHubBlobReadOutcome.Failed, byPath["flaky.json"].Outcome);
        Assert.Contains("Something went wrong", byPath["flaky.json"].Error);
    }

    [Fact]
    public async Task ReadTextFiles_StripsALeadingBom()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Post, GraphQlUrl).Respond("application/json", """
        { "data": { "repository": { "f0": { "text": "\uFEFF{\"a\":1}", "byteSize": 10, "isBinary": false, "isTruncated": false } } } }
        """);

        var batch = await CreateReader(handler).ReadTextFilesAsync("token", "owner", "repo", Sha, ["appsettings.json"], CancellationToken.None);

        Assert.Equal("{\"a\":1}", Assert.Single(batch.Files).Text);
    }

    [Fact]
    public async Task ReadTextFiles_FallsBackToRestPerPath_WhenGraphQlIsUnavailable()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Post, GraphQlUrl).Respond(HttpStatusCode.BadGateway);
        var read = handler.When(HttpMethod.Get, "https://api.github.com/repos/owner/repo/contents/apps/web/package.json")
            .WithExactQueryString($"ref={Sha}")
            .Respond("application/json", RestFile("\uFEFF{\"name\":\"web\"}"));
        var missing = handler.When(HttpMethod.Get, "https://api.github.com/repos/owner/repo/contents/pnpm-lock.yaml")
            .WithExactQueryString($"ref={Sha}")
            .Respond(HttpStatusCode.NotFound);
        var broken = handler.When(HttpMethod.Get, "https://api.github.com/repos/owner/repo/contents/broken.json")
            .WithExactQueryString($"ref={Sha}")
            .Respond(HttpStatusCode.InternalServerError);

        var paths = new[] { "apps/web/package.json", "pnpm-lock.yaml", "broken.json" };
        var batch = await CreateReader(handler).ReadTextFilesAsync("token", "owner", "repo", Sha, paths, CancellationToken.None);

        Assert.Equal(1 + paths.Length, batch.Requests);
        Assert.Equal(1, handler.GetMatchCount(read));
        Assert.Equal(1, handler.GetMatchCount(missing));
        Assert.Equal(1, handler.GetMatchCount(broken));

        var byPath = batch.Files.ToDictionary(f => f.Path);
        Assert.Equal(GitHubBlobReadOutcome.Read, byPath["apps/web/package.json"].Outcome);
        Assert.Equal("{\"name\":\"web\"}", byPath["apps/web/package.json"].Text);
        Assert.Equal(GitHubBlobReadOutcome.Missing, byPath["pnpm-lock.yaml"].Outcome);
        Assert.Equal(GitHubBlobReadOutcome.Failed, byPath["broken.json"].Outcome);
    }

    [Fact]
    public async Task ReadTextFiles_ReportsExpiredAuth_On401()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Post, GraphQlUrl).Respond(HttpStatusCode.Unauthorized);

        var exception = await Assert.ThrowsAsync<DeployAIException>(() =>
            CreateReader(handler).ReadTextFilesAsync("token", "owner", "repo", Sha, ["package.json"], CancellationToken.None));

        Assert.Equal("github_auth_expired", exception.ErrorCode);
    }

    [Fact]
    public async Task ReadTextFiles_ReportsRateLimit_OnARateLimitedGraphQlError()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Post, GraphQlUrl).Respond("application/json", """
        { "errors": [ { "type": "RATE_LIMITED", "message": "API rate limit exceeded for user ID 1." } ] }
        """);

        var exception = await Assert.ThrowsAsync<DeployAIException>(() =>
            CreateReader(handler).ReadTextFilesAsync("token", "owner", "repo", Sha, ["package.json"], CancellationToken.None));

        Assert.Equal("github_rate_limited", exception.ErrorCode);
    }

    [Fact]
    public async Task ReadTextFiles_ReportsRateLimit_OnAThrottled403()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Post, GraphQlUrl).Respond(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.Forbidden);
            response.Headers.Add("retry-after", "30");
            return response;
        });

        var exception = await Assert.ThrowsAsync<DeployAIException>(() =>
            CreateReader(handler).ReadTextFilesAsync("token", "owner", "repo", Sha, ["package.json"], CancellationToken.None));

        Assert.Equal("github_rate_limited", exception.ErrorCode);
    }

    // ---- ReadTextFilesAsync: which absence is it ----------------------------------------------
    //
    // Missing means "no object at that path at that commit". Every case below is "could not look",
    // and each one used to come back as Missing (or abort the batch) — a blind read reported as a
    // confident negative.

    [Theory]
    [InlineData("NOT_FOUND", "github_repository_not_found")]
    [InlineData("FORBIDDEN", "github_access_denied")]
    public async Task ReadTextFiles_ThrowsWhenTheRepositoryItselfCannotBeResolved_InsteadOfReportingEveryPathMissing(
        string graphQlErrorType, string expectedCode)
    {
        // GitHub's real answer for a private repository the token cannot see: HTTP 200, no repository,
        // one error on the repository field. The REST contents API then 404s every path, which the
        // fallback would read as "absent".
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Post, GraphQlUrl).Respond("application/json", $$"""
        {
          "data": { "repository": null },
          "errors": [ { "type": "{{graphQlErrorType}}", "path": ["repository"], "message": "Could not resolve to a Repository with the name 'owner/repo'." } ]
        }
        """);
        var rest = handler.When(HttpMethod.Get, "https://api.github.com/repos/owner/repo/contents/*").Respond(HttpStatusCode.NotFound);

        var exception = await Assert.ThrowsAsync<DeployAIException>(() =>
            CreateReader(handler).ReadTextFilesAsync("token", "owner", "repo", Sha, ["package.json", "Dockerfile"], CancellationToken.None));

        Assert.Equal(expectedCode, exception.ErrorCode);
        Assert.Equal(0, handler.GetMatchCount(rest));
    }

    [Fact]
    public async Task ReadTextFiles_StillFallsBackToRest_WhenTheQueryFailedWithNoRepositoryLevelError()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Post, GraphQlUrl).Respond("application/json", """
        { "data": null, "errors": [ { "message": "Something went wrong while executing your query." } ] }
        """);
        var read = handler.When(HttpMethod.Get, "https://api.github.com/repos/owner/repo/contents/package.json")
            .WithExactQueryString($"ref={Sha}")
            .Respond("application/json", RestFile("{}"));

        var batch = await CreateReader(handler).ReadTextFilesAsync("token", "owner", "repo", Sha, ["package.json"], CancellationToken.None);

        Assert.Equal(2, batch.Requests);
        Assert.Equal(1, handler.GetMatchCount(read));
        Assert.Equal(GitHubBlobReadOutcome.Read, Assert.Single(batch.Files).Outcome);
    }

    [Fact]
    public async Task ReadTextFiles_APlain403OnTheGraphQlCall_FallsBackToRest_RatherThanAbortingTheBatch()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Post, GraphQlUrl).Respond(HttpStatusCode.Forbidden);
        var read = handler.When(HttpMethod.Get, "https://api.github.com/repos/owner/repo/contents/package.json")
            .WithExactQueryString($"ref={Sha}")
            .Respond("application/json", RestFile("{\"name\":\"web\"}"));

        var batch = await CreateReader(handler).ReadTextFilesAsync("token", "owner", "repo", Sha, ["package.json"], CancellationToken.None);

        Assert.Equal(2, batch.Requests);
        Assert.Equal(1, handler.GetMatchCount(read));
        Assert.Equal(GitHubBlobReadOutcome.Read, Assert.Single(batch.Files).Outcome);
    }

    [Fact]
    public async Task ReadTextFiles_APlain403OnOneRestRead_FailsOnlyThatPath()
    {
        // detection-and-root-resolution.md test case 38: a 403 on one manifest makes that path
        // inconclusive, not the whole scan.
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Post, GraphQlUrl).Respond(HttpStatusCode.BadGateway);
        handler.When(HttpMethod.Get, "https://api.github.com/repos/owner/repo/contents/secret.json")
            .WithExactQueryString($"ref={Sha}")
            .Respond(HttpStatusCode.Forbidden);
        handler.When(HttpMethod.Get, "https://api.github.com/repos/owner/repo/contents/package.json")
            .WithExactQueryString($"ref={Sha}")
            .Respond("application/json", RestFile("{}"));

        var batch = await CreateReader(handler).ReadTextFilesAsync(
            "token", "owner", "repo", Sha, ["secret.json", "package.json"], CancellationToken.None);

        var byPath = batch.Files.ToDictionary(f => f.Path);
        Assert.Equal(GitHubBlobReadOutcome.Failed, byPath["secret.json"].Outcome);
        Assert.Contains("403", byPath["secret.json"].Error);
        Assert.Equal(GitHubBlobReadOutcome.Read, byPath["package.json"].Outcome);
    }

    [Fact]
    public async Task ReadTextFiles_ARateLimited403OnARestRead_StillStopsTheBatch()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Post, GraphQlUrl).Respond(HttpStatusCode.BadGateway);
        handler.When(HttpMethod.Get, "https://api.github.com/repos/owner/repo/contents/package.json").Respond(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.Forbidden);
            response.Headers.Add("x-ratelimit-remaining", "0");
            return response;
        });

        var exception = await Assert.ThrowsAsync<DeployAIException>(() =>
            CreateReader(handler).ReadTextFilesAsync("token", "owner", "repo", Sha, ["package.json"], CancellationToken.None));

        Assert.Equal("github_rate_limited", exception.ErrorCode);
    }

    [Fact]
    public async Task ReadTextFiles_AMalformedRestBody_IsFailed_NotMissing()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Post, GraphQlUrl).Respond(HttpStatusCode.BadGateway);
        handler.When(HttpMethod.Get, "https://api.github.com/repos/owner/repo/contents/package.json")
            .Respond("application/json", "{\"type\":\"file\",\"encoding\":\"bas");

        var batch = await CreateReader(handler).ReadTextFilesAsync("token", "owner", "repo", Sha, ["package.json"], CancellationToken.None);

        var file = Assert.Single(batch.Files);
        Assert.Equal(GitHubBlobReadOutcome.Failed, file.Outcome);
        Assert.NotNull(file.Error);
    }

    [Fact]
    public async Task ReadTextFiles_ADirectoryAtThePath_IsMissing()
    {
        // The contents API answers a directory with an array: there is no file at that path.
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Post, GraphQlUrl).Respond(HttpStatusCode.BadGateway);
        handler.When(HttpMethod.Get, "https://api.github.com/repos/owner/repo/contents/src")
            .Respond("application/json", """[ { "type": "file", "name": "index.ts", "path": "src/index.ts" } ]""");

        var batch = await CreateReader(handler).ReadTextFilesAsync("token", "owner", "repo", Sha, ["src"], CancellationToken.None);

        Assert.Equal(GitHubBlobReadOutcome.Missing, Assert.Single(batch.Files).Outcome);
    }

    // ---- wiring -------------------------------------------------------------------------------

    [Fact]
    public void AddInfrastructure_RegistersTheTreeReader()
    {
        var services = new ServiceCollection();
        services.AddInfrastructure(new ConfigurationBuilder().Build());

        using var provider = services.BuildServiceProvider();

        Assert.IsType<GitHubTreeReader>(provider.GetRequiredService<IGitHubTreeReader>());
    }

    // ---- helpers ------------------------------------------------------------------------------

    /// <summary>Answers a batch query with "content of {path}" for every expression it carries.</summary>
    private static async Task<HttpResponseMessage> Answer(HttpRequestMessage request, List<JsonObject> bodies)
    {
        var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync())!.AsObject();
        bodies.Add(body);

        var repository = new JsonObject();
        foreach (var (key, value) in body["variables"]!.AsObject())
        {
            if (!key.StartsWith('e'))
            {
                continue;
            }

            var expression = value!.GetValue<string>();
            var path = expression[(expression.IndexOf(':') + 1)..];
            repository["f" + key[1..]] = new JsonObject
            {
                ["text"] = "content of " + path,
                ["byteSize"] = path.Length,
                ["isBinary"] = false,
                ["isTruncated"] = false
            };
        }

        var payload = new JsonObject { ["data"] = new JsonObject { ["repository"] = repository } };
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json")
        };
    }

    private static string RestFile(string text)
    {
        var base64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(text));
        // The contents API wraps base64 at 60 characters; the reader must not choke on the newlines.
        var wrapped = string.Join("\n", base64.Chunk(60).Select(c => new string(c)));
        return JsonSerializer.Serialize(new { type = "file", encoding = "base64", content = wrapped, size = text.Length, sha = "abc" });
    }
}
