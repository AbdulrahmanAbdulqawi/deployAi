using System.Net;
using DeployAI.Core.Providers;
using DeployAI.Providers.Coolify;
using RichardSzalay.MockHttp;

namespace DeployAI.Tests.Providers;

/// <summary>
/// Instant rollback on Coolify (plan item 4.3, DD-8/DD-13), asserted at the request boundary.
/// <c>rollback-images</c> and <c>rollback</c> arrived in Coolify v4.3, so the version is read first and
/// an instance that is too old, or whose version cannot be read, is sent no rollback request at all.
/// </summary>
public class CoolifyReleaseRollbackTests
{
    private const string InstanceUrl = "https://coolify.example.com";
    private const string Api = InstanceUrl + "/api/v1";
    private const string Sha = "abc1234def5678abc1234def5678abc1234def56";

    private static readonly ProviderCredentials Credentials =
        new(CoolifyCredentialStorage.Serialize(InstanceUrl, "coolify-token"));

    private sealed class Harness
    {
        public MockHttpMessageHandler Handler { get; } = new();

        public List<string> Unmatched { get; } = [];

        public List<string> RollbackBodies { get; } = [];

        public List<string?> RollbackAuth { get; } = [];

        public int ImageReads { get; private set; }

        public int VersionReads { get; private set; }

        public Harness(
            HttpStatusCode versionStatus,
            string versionBody,
            HttpStatusCode imagesStatus = HttpStatusCode.OK,
            string imagesBody = """{ "current": null, "images": [] }""",
            HttpStatusCode rollbackStatus = HttpStatusCode.OK,
            string rollbackBody = """{ "message": "Rollback queued.", "deployment_uuid": "dep-1" }""",
            bool imagesUnreachable = false,
            bool rollbackUnreachable = false)
        {
            Handler.When(HttpMethod.Get, $"{Api}/version").Respond(_ =>
            {
                VersionReads++;
                return new HttpResponseMessage(versionStatus)
                {
                    Content = new StringContent(versionBody, System.Text.Encoding.UTF8, "text/plain")
                };
            });
            Handler.When(HttpMethod.Get, $"{Api}/applications/app-1/rollback-images").Respond(_ =>
            {
                ImageReads++;
                if (imagesUnreachable)
                {
                    throw new HttpRequestException("connection refused");
                }

                return new HttpResponseMessage(imagesStatus)
                {
                    Content = new StringContent(imagesBody, System.Text.Encoding.UTF8, "application/json")
                };
            });
            if (rollbackUnreachable)
            {
                Handler.When(HttpMethod.Post, $"{Api}/applications/app-1/rollback")
                    .Throw(new HttpRequestException("connection refused"));
            }

            Handler.When(HttpMethod.Post, $"{Api}/applications/app-1/rollback").Respond(async request =>
            {
                RollbackBodies.Add(await request.Content!.ReadAsStringAsync());
                RollbackAuth.Add(request.Headers.Authorization?.ToString());
                return new HttpResponseMessage(rollbackStatus)
                {
                    Content = new StringContent(rollbackBody, System.Text.Encoding.UTF8, "application/json")
                };
            });
            Handler.Fallback.Respond(request =>
            {
                Unmatched.Add($"{request.Method} {request.RequestUri}");
                throw new InvalidOperationException($"Unexpected request {request.Method} {request.RequestUri}");
            });
        }

        private IProviderReleaseRollback Provider => new CoolifyProvider(Handler.ToHttpClient());

        public Task<RetainedReleaseImages> ListAsync(string uuid = "app-1") =>
            Provider.ListRetainedImagesAsync(Credentials, uuid, CancellationToken.None);

        public Task<ReleaseRollbackResult> RollbackAsync(string uuid = "app-1", string sha = Sha) =>
            Provider.RollbackToCommitAsync(Credentials, uuid, sha, CancellationToken.None);
    }

    [Fact]
    public async Task OnFourTwoNine_SendsNoRollbackRequest_AndIsUnsupportedNamingTheVersion()
    {
        var harness = new Harness(HttpStatusCode.OK, "4.2.9");

        var rollback = await harness.RollbackAsync();
        var images = await harness.ListAsync();

        Assert.Equal(ReleaseRollbackStatus.Unsupported, rollback.Status);
        Assert.Contains("4.2.9", rollback.Reason);
        Assert.Contains("v4.3", rollback.Reason);
        Assert.Equal(RetainedImagesStatus.Unsupported, images.Status);
        Assert.Equal("4.2.9", images.InstanceVersion);
        Assert.Empty(images.Images);
        Assert.Empty(harness.RollbackBodies);
        Assert.Equal(0, harness.ImageReads);
        Assert.Empty(harness.Unmatched);
    }

    [Fact]
    public async Task UnreadableVersion_IsCouldNotCheck_AndSendsNoRollbackRequest()
    {
        var harness = new Harness(HttpStatusCode.InternalServerError, "boom");

        var rollback = await harness.RollbackAsync();
        var images = await harness.ListAsync();

        Assert.Equal(ReleaseRollbackStatus.CouldNotCheck, rollback.Status);
        Assert.Contains("500", rollback.Reason);
        Assert.Equal(RetainedImagesStatus.CouldNotCheck, images.Status);
        Assert.Null(images.InstanceVersion);
        Assert.Contains("500", images.Reason);
        Assert.Empty(harness.RollbackBodies);
        Assert.Equal(0, harness.ImageReads);
    }

    [Fact]
    public async Task VersionThatIsNotANumber_IsCouldNotCheck_NeverAGuess()
    {
        var harness = new Harness(HttpStatusCode.OK, "<html>login</html>");

        var rollback = await harness.RollbackAsync();

        Assert.Equal(ReleaseRollbackStatus.CouldNotCheck, rollback.Status);
        Assert.Empty(harness.RollbackBodies);
    }

    [Fact]
    public async Task OnFourThree_ListsImagesInBothTagShapes_AndMarksTheCurrentOne()
    {
        var harness = new Harness(HttpStatusCode.OK, "4.3.0", imagesBody: """
            {
              "current": "1111111aaaaaaa",
              "images": [
                { "tag": "1111111aaaaaaa", "created_at": "2026-12-01T10:00:00Z", "is_current": true, "source": "local" },
                { "tag": "app-1:2222222bbbbbbb", "created_at": "2026-11-30T09:30:00+00:00", "is_current": false, "source": "registry" }
              ]
            }
            """);

        var result = await harness.ListAsync();

        Assert.Equal(RetainedImagesStatus.Read, result.Status);
        Assert.Equal("4.3.0", result.InstanceVersion);
        Assert.Null(result.Reason);
        Assert.Collection(result.Images,
            first =>
            {
                Assert.Equal("1111111aaaaaaa", first.CommitSha);
                Assert.True(first.IsCurrent);
                Assert.Equal("local", first.Source);
                Assert.Equal(new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.Zero), first.CreatedAt);
            },
            second =>
            {
                Assert.Equal("2222222bbbbbbb", second.CommitSha);
                Assert.False(second.IsCurrent);
                Assert.Equal("registry", second.Source);
            });
        Assert.Empty(harness.Unmatched);
    }

    [Fact]
    public async Task OnFourThree_AnEmptyImageList_IsReadNotCouldNotCheck()
    {
        var harness = new Harness(HttpStatusCode.OK, "4.3.0");

        var result = await harness.ListAsync();

        Assert.Equal(RetainedImagesStatus.Read, result.Status);
        Assert.Empty(result.Images);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, """{ "message": "Not found." }""")]
    [InlineData(HttpStatusCode.OK, "not json")]
    [InlineData(HttpStatusCode.OK, """{ "current": null }""")]
    public async Task OnFourThree_AnUnreadableImageList_IsCouldNotCheck(HttpStatusCode status, string body)
    {
        var harness = new Harness(HttpStatusCode.OK, "4.3.0", imagesStatus: status, imagesBody: body);

        var result = await harness.ListAsync();

        Assert.Equal(RetainedImagesStatus.CouldNotCheck, result.Status);
        Assert.Empty(result.Images);
        Assert.False(string.IsNullOrWhiteSpace(result.Reason));
        if (status != HttpStatusCode.OK)
        {
            Assert.Contains(((int)status).ToString(), result.Reason);
        }
    }

    [Fact]
    public async Task OnFourThree_PostsExactlyTheCommit_ToTheRollbackPath_WithTheBearerToken()
    {
        var harness = new Harness(HttpStatusCode.OK, "4.3.0");

        var result = await harness.RollbackAsync();

        Assert.Equal(ReleaseRollbackStatus.Queued, result.Status);
        Assert.Equal("dep-1", result.ProviderDeploymentId);
        Assert.Equal($$"""{"commit":"{{Sha}}"}""", Assert.Single(harness.RollbackBodies));
        Assert.Equal("Bearer coolify-token", Assert.Single(harness.RollbackAuth));
        Assert.Empty(harness.Unmatched);
    }

    [Fact]
    public async Task Queued_ReadsTheDeploymentIdFromTheDeploymentsArray()
    {
        var harness = new Harness(HttpStatusCode.OK, "4.3.0",
            rollbackBody: """{ "deployments": [ { "message": "queued", "deployment_uuid": "dep-9" } ] }""");

        var result = await harness.RollbackAsync();

        Assert.Equal(ReleaseRollbackStatus.Queued, result.Status);
        Assert.Equal("dep-9", result.ProviderDeploymentId);
    }

    [Fact]
    public async Task Queued_WithNoDeploymentId_SaysItCannotBeWatched()
    {
        var harness = new Harness(HttpStatusCode.OK, "4.3.0", rollbackBody: """{ "message": "Rollback queued." }""");

        var result = await harness.RollbackAsync();

        Assert.Equal(ReleaseRollbackStatus.Queued, result.Status);
        Assert.Null(result.ProviderDeploymentId);
        Assert.Contains("watch", result.Reason);
    }

    [Fact]
    public async Task UnprocessableEntity_IsRejected_WithCoolifysMessage()
    {
        var harness = new Harness(HttpStatusCode.OK, "4.3.0",
            rollbackStatus: HttpStatusCode.UnprocessableEntity,
            rollbackBody: """{ "message": "This commit is not available for rollback." }""");

        var result = await harness.RollbackAsync();

        Assert.Equal(ReleaseRollbackStatus.Rejected, result.Status);
        Assert.Null(result.ProviderDeploymentId);
        Assert.Contains("This commit is not available for rollback.", result.Reason);
    }

    [Fact]
    public async Task ServerError_IsFailed()
    {
        var harness = new Harness(HttpStatusCode.OK, "4.3.0",
            rollbackStatus: HttpStatusCode.InternalServerError, rollbackBody: "oops");

        var result = await harness.RollbackAsync();

        Assert.Equal(ReleaseRollbackStatus.Failed, result.Status);
        Assert.Contains("500", result.Reason);
    }

    [Theory]
    [InlineData("", Sha)]
    [InlineData("app-1", " ")]
    public async Task BlankUuidOrSha_IsRefusedBeforeAnyRequest(string uuid, string sha)
    {
        var harness = new Harness(HttpStatusCode.OK, "4.3.0");

        var result = await harness.RollbackAsync(uuid, sha);

        Assert.Equal(ReleaseRollbackStatus.Failed, result.Status);
        Assert.Empty(harness.RollbackBodies);
        Assert.Empty(harness.Unmatched);
        Assert.Equal(0, harness.VersionReads);
    }

    [Fact]
    public async Task OnFourThree_AnUnreachableImageList_IsCouldNotCheck_NeverAnEmptyList()
    {
        var harness = new Harness(HttpStatusCode.OK, "4.3.0", imagesUnreachable: true);

        var result = await harness.ListAsync();

        Assert.Equal(RetainedImagesStatus.CouldNotCheck, result.Status);
        Assert.Empty(result.Images);
        Assert.Contains("HttpRequestException", result.Reason);
    }

    [Fact]
    public async Task OnFourThree_AnUnreachableRollback_IsFailed_NotQueued()
    {
        var harness = new Harness(HttpStatusCode.OK, "4.3.0", rollbackUnreachable: true);

        var result = await harness.RollbackAsync();

        Assert.Equal(ReleaseRollbackStatus.Failed, result.Status);
        Assert.Null(result.ProviderDeploymentId);
        Assert.Contains("HttpRequestException", result.Reason);
    }

    [Fact]
    public async Task OnFourThree_TheCurrentField_MarksTheImageCurrent_WhenIsCurrentIsAbsent()
    {
        var harness = new Harness(HttpStatusCode.OK, "4.3.0", imagesBody: """
            {
              "current": "app-1:2222222BBBBBBB",
              "images": [
                { "tag": "1111111aaaaaaa", "source": "local" },
                { "tag": "2222222bbbbbbb", "source": "local" }
              ]
            }
            """);

        var result = await harness.ListAsync();

        Assert.Equal(RetainedImagesStatus.Read, result.Status);
        Assert.Collection(result.Images,
            first => Assert.False(first.IsCurrent),
            second => Assert.True(second.IsCurrent));
    }
}
