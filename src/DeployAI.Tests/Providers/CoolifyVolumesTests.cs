using System.Net;
using System.Text;
using DeployAI.Core.Exceptions;
using DeployAI.Core.Providers;
using DeployAI.Providers.Coolify;
using RichardSzalay.MockHttp;

namespace DeployAI.Tests.Providers;

/// <summary>
/// Persistent volumes on a Coolify application, through <c>/applications/{uuid}/storages</c>.
/// </summary>
/// <remarks>
/// Three lines these tests hold. A storage list that could not be read writes nothing — creating a
/// "missing" volume on a blind read would stack a second mount on every deploy Coolify hiccuped
/// through. A mount path something else already holds is reported, never overwritten. And the
/// create body carries exactly type, name and mount path: Coolify's <c>fs_path</c> bind-mounts a
/// host path, which DeployAt must never send.
/// </remarks>
public class CoolifyVolumesTests
{
    private const string InstanceUrl = "https://coolify.example.com";
    private const string AppUuid = "app-uuid-1";
    private const string StoragesUrl = $"{InstanceUrl}/api/v1/applications/{AppUuid}/storages";

    private static readonly ProviderCredentials Credentials =
        new(CoolifyCredentialStorage.Serialize(InstanceUrl, "coolify-token"));

    private static readonly VolumeSpec Data = new("app-uuid-1-data", "/data");

    private sealed record Sent(HttpMethod Method, string Path, string? Body);

    private sealed class Fake
    {
        private readonly List<(HttpStatusCode Status, string Body)> _reads = [];
        private int _readCount;

        public MockHttpMessageHandler Handler { get; } = new();
        public List<Sent> Writes { get; } = [];

        public Fake()
        {
            Handler.Fallback.Respond(async request =>
            {
                await Record(request);
                return new HttpResponseMessage(HttpStatusCode.NotImplemented);
            });
            Handler.When(HttpMethod.Get, StoragesUrl).Respond(_ =>
            {
                if (_reads.Count == 0)
                {
                    return new HttpResponseMessage(HttpStatusCode.NotImplemented);
                }

                // Each read answers the next queued response; the last one repeats.
                var (status, body) = _reads[Math.Min(_readCount++, _reads.Count - 1)];
                return new HttpResponseMessage(status)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json")
                };
            });
        }

        public int ReadCount => _readCount;

        public Fake Read(HttpStatusCode status, string body)
        {
            _reads.Add((status, body));
            return this;
        }

        public Fake Write(HttpMethod method, string url, HttpStatusCode status, string body = "{}")
        {
            Handler.When(method, url).Respond(async request =>
            {
                await Record(request);
                return new HttpResponseMessage(status)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json")
                };
            });
            return this;
        }

        private async Task Record(HttpRequestMessage request)
        {
            var text = request.Content is null ? null : await request.Content.ReadAsStringAsync();
            Writes.Add(new Sent(request.Method, request.RequestUri!.AbsolutePath, text));
        }

        public IProviderVolumes Provider => new CoolifyProvider(Handler.ToHttpClient());
    }

    private static string Persistent(string uuid, string name, string mountPath) =>
        $$"""{"id":7,"uuid":"{{uuid}}","name":"{{name}}","mount_path":"{{mountPath}}","host_path":null}""";

    private static string FileStorage(string uuid, string fsPath, string mountPath) =>
        $$"""{"id":9,"uuid":"{{uuid}}","fs_path":"{{fsPath}}","mount_path":"{{mountPath}}","content":"x","is_directory":false}""";

    // ── Read ─────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Read_ParsesTheArrayShape()
    {
        var fake = new Fake().Read(HttpStatusCode.OK, $"[{Persistent("s-1", "app-uuid-1-data", "/data")}]");

        var read = await fake.Provider.ReadAsync(Credentials, AppUuid, CancellationToken.None);

        Assert.Equal(LiveReadState.Found, read.State);
        var volume = Assert.Single(read.Volumes);
        Assert.Equal(new LiveVolume("s-1", "app-uuid-1-data", "/data", true), volume);
    }

    [Fact]
    public async Task Read_ParsesThePersistentAndFileStoragesShape_FileStoragesAreNotPersistent()
    {
        var body = $$"""
            {"persistent_storages":[{{Persistent("s-1", "app-uuid-1-data", "/data")}}],
             "file_storages":[{{FileStorage("f-1", "/data/coolify/app/config.json", "/app/config.json")}}]}
            """;
        var fake = new Fake().Read(HttpStatusCode.OK, body);

        var read = await fake.Provider.ReadAsync(Credentials, AppUuid, CancellationToken.None);

        Assert.Equal(LiveReadState.Found, read.State);
        Assert.Equal(2, read.Volumes.Count);
        Assert.Contains(new LiveVolume("s-1", "app-uuid-1-data", "/data", true), read.Volumes);
        var file = Assert.Single(read.Volumes, v => !v.IsPersistent);
        Assert.Equal("f-1", file.StorageId);
        Assert.Equal("/app/config.json", file.MountPath);
    }

    [Fact]
    public async Task Read_FallsBackToTheNumericId_WhenAStorageHasNoUuid()
    {
        var fake = new Fake().Read(HttpStatusCode.OK, """[{"id":42,"name":"v","mount_path":"/v"}]""");

        var read = await fake.Provider.ReadAsync(Credentials, AppUuid, CancellationToken.None);

        Assert.Equal("42", Assert.Single(read.Volumes).StorageId);
    }

    [Fact]
    public async Task Read_EmptyList_IsFoundWithNoVolumes()
    {
        var fake = new Fake().Read(HttpStatusCode.OK, "[]");

        var read = await fake.Provider.ReadAsync(Credentials, AppUuid, CancellationToken.None);

        Assert.Equal(LiveReadState.Found, read.State);
        Assert.Empty(read.Volumes);
    }

    [Fact]
    public async Task Read_ServerError_IsCouldNotRead_WithAReason()
    {
        var fake = new Fake().Read(HttpStatusCode.InternalServerError, """{"message":"boom"}""");

        var read = await fake.Provider.ReadAsync(Credentials, AppUuid, CancellationToken.None);

        Assert.Equal(LiveReadState.CouldNotRead, read.State);
        Assert.Contains("500", read.Reason);
        Assert.Empty(read.Volumes);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("""{"message":"ok"}""")]
    [InlineData("")]
    public async Task Read_UnparseableBody_IsCouldNotRead_NeverAnEmptyFound(string body)
    {
        var fake = new Fake().Read(HttpStatusCode.OK, body);

        var read = await fake.Provider.ReadAsync(Credentials, AppUuid, CancellationToken.None);

        Assert.Equal(LiveReadState.CouldNotRead, read.State);
        Assert.False(string.IsNullOrWhiteSpace(read.Reason));
    }

    [Fact]
    public async Task Read_Timeout_IsCouldNotRead()
    {
        var handler = new MockHttpMessageHandler();
        handler.When(HttpMethod.Get, StoragesUrl).Throw(new TaskCanceledException("timed out"));
        IProviderVolumes provider = new CoolifyProvider(handler.ToHttpClient());

        var read = await provider.ReadAsync(Credentials, AppUuid, CancellationToken.None);

        Assert.Equal(LiveReadState.CouldNotRead, read.State);
        Assert.False(string.IsNullOrWhiteSpace(read.Reason));
    }

    [Fact]
    public async Task Read_ApplicationNotFound_IsNotFound()
    {
        var fake = new Fake().Read(HttpStatusCode.NotFound, """{"message":"Application not found."}""");

        var read = await fake.Provider.ReadAsync(Credentials, AppUuid, CancellationToken.None);

        Assert.Equal(LiveReadState.NotFound, read.State);
    }

    // ── Ensure ───────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Ensure_CreatesAPersistentVolume_WithExactlyTypeNameAndMountPath()
    {
        var fake = new Fake()
            .Read(HttpStatusCode.OK, "[]")
            .Write(HttpMethod.Post, StoragesUrl, HttpStatusCode.Created, """{"uuid":"s-new"}""");

        var result = await fake.Provider.EnsureAsync(Credentials, AppUuid, Data, CancellationToken.None);

        Assert.Equal(VolumeEnsureOutcome.Created, result.Outcome);
        Assert.Equal("s-new", result.StorageId);
        var post = Assert.Single(fake.Writes);
        Assert.Equal(HttpMethod.Post, post.Method);
        Assert.Equal($"/api/v1/applications/{AppUuid}/storages", post.Path);
        Assert.Equal("""{"type":"persistent","name":"app-uuid-1-data","mount_path":"/data"}""", post.Body);
        Assert.DoesNotContain("fs_path", post.Body);
        Assert.DoesNotContain("host_path", post.Body);
    }

    [Fact]
    public async Task Ensure_WhenTheCreateReturnsNoUuid_ReReadsAndMatchesByMountPath()
    {
        var fake = new Fake()
            .Read(HttpStatusCode.OK, "[]")
            .Read(HttpStatusCode.OK, $"[{Persistent("s-later", "app-uuid-1-data", "/data")}]")
            .Write(HttpMethod.Post, StoragesUrl, HttpStatusCode.Created, """{"message":"ok"}""");

        var result = await fake.Provider.EnsureAsync(Credentials, AppUuid, Data, CancellationToken.None);

        Assert.Equal(VolumeEnsureOutcome.Created, result.Outcome);
        Assert.Equal("s-later", result.StorageId);
        Assert.Equal(2, fake.ReadCount);
    }

    [Fact]
    public async Task Ensure_IsIdempotent_TheSameVolumeAlreadyMountedMakesNoPost()
    {
        var fake = new Fake().Read(HttpStatusCode.OK, $"[{Persistent("s-1", "app-uuid-1-data", "/data")}]");

        var result = await fake.Provider.EnsureAsync(Credentials, AppUuid, Data, CancellationToken.None);

        Assert.Equal(VolumeEnsureOutcome.AlreadyPresent, result.Outcome);
        Assert.Equal("s-1", result.StorageId);
        Assert.Empty(fake.Writes);
    }

    [Fact]
    public async Task Ensure_MountPathHeldByAnotherVolume_IsMountPathTaken_AndMakesNoPost()
    {
        var fake = new Fake().Read(HttpStatusCode.OK, $"[{Persistent("s-1", "someone-elses", "/data")}]");

        var result = await fake.Provider.EnsureAsync(Credentials, AppUuid, Data, CancellationToken.None);

        Assert.Equal(VolumeEnsureOutcome.MountPathTaken, result.Outcome);
        Assert.Contains("/data", result.Reason);
        Assert.Empty(fake.Writes);
    }

    [Fact]
    public async Task Ensure_MountPathHeldByAFileStorage_IsMountPathTaken_AndMakesNoPost()
    {
        var body = $$"""{"persistent_storages":[],"file_storages":[{{FileStorage("f-1", "/srv/data", "/data")}}]}""";
        var fake = new Fake().Read(HttpStatusCode.OK, body);

        var result = await fake.Provider.EnsureAsync(Credentials, AppUuid, Data, CancellationToken.None);

        Assert.Equal(VolumeEnsureOutcome.MountPathTaken, result.Outcome);
        Assert.Contains("/data", result.Reason);
        Assert.Empty(fake.Writes);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, """{"message":"boom"}""")]
    [InlineData(HttpStatusCode.OK, "not json")]
    public async Task Ensure_UnreadableStorages_FailsWithTheReason_AndMakesNoPost(HttpStatusCode status, string body)
    {
        var fake = new Fake().Read(status, body);

        var result = await fake.Provider.EnsureAsync(Credentials, AppUuid, Data, CancellationToken.None);

        Assert.Equal(VolumeEnsureOutcome.Failed, result.Outcome);
        Assert.False(string.IsNullOrWhiteSpace(result.Reason));
        Assert.Empty(fake.Writes);
    }

    [Fact]
    public async Task Ensure_RejectedCreate_IsFailed()
    {
        var fake = new Fake()
            .Read(HttpStatusCode.OK, "[]")
            .Write(HttpMethod.Post, StoragesUrl, HttpStatusCode.UnprocessableEntity, """{"message":"invalid"}""");

        var result = await fake.Provider.EnsureAsync(Credentials, AppUuid, Data, CancellationToken.None);

        Assert.Equal(VolumeEnsureOutcome.Failed, result.Outcome);
        Assert.Contains("422", result.Reason);
    }

    [Theory]
    [InlineData("", "/data")]
    [InlineData("   ", "/data")]
    [InlineData("app-uuid-1-data", "")]
    [InlineData("app-uuid-1-data", "data")]
    [InlineData("app-uuid-1-data", "/")]
    public async Task Ensure_InvalidSpec_FailsWithAReason_AndAsksCoolifyNothing(string name, string mountPath)
    {
        var fake = new Fake().Read(HttpStatusCode.OK, "[]");

        var result = await fake.Provider.EnsureAsync(
            Credentials, AppUuid, new VolumeSpec(name, mountPath), CancellationToken.None);

        Assert.Equal(VolumeEnsureOutcome.Failed, result.Outcome);
        Assert.False(string.IsNullOrWhiteSpace(result.Reason));
        Assert.Equal(0, fake.ReadCount);
        Assert.Empty(fake.Writes);
    }

    [Fact]
    public async Task Ensure_TrailingSlashOnTheSpec_StillMatchesTheMountedVolume()
    {
        var fake = new Fake().Read(HttpStatusCode.OK, $"[{Persistent("s-1", "app-uuid-1-data", "/data")}]");

        var result = await fake.Provider.EnsureAsync(
            Credentials, AppUuid, new VolumeSpec("app-uuid-1-data", "/data/"), CancellationToken.None);

        Assert.Equal(VolumeEnsureOutcome.AlreadyPresent, result.Outcome);
        Assert.Empty(fake.Writes);
    }

    [Fact]
    public async Task Ensure_PostFailingAtTheTransport_IsFailed_NotThrown()
    {
        var fake = new Fake().Read(HttpStatusCode.OK, "[]");
        fake.Handler.When(HttpMethod.Post, StoragesUrl).Throw(new HttpRequestException("connection reset"));

        var result = await fake.Provider.EnsureAsync(Credentials, AppUuid, Data, CancellationToken.None);

        Assert.Equal(VolumeEnsureOutcome.Failed, result.Outcome);
        Assert.False(string.IsNullOrWhiteSpace(result.Reason));
    }

    [Fact]
    public async Task Ensure_CallerCancellation_Propagates()
    {
        var fake = new Fake().Read(HttpStatusCode.OK, "[]");
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        fake.Handler.When(HttpMethod.Get, StoragesUrl).Throw(new TaskCanceledException("cancelled"));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => fake.Provider.EnsureAsync(Credentials, AppUuid, Data, cts.Token));
    }

    [Fact]
    public async Task Read_ParsesTheDataWrappedShape()
    {
        var fake = new Fake().Read(HttpStatusCode.OK, $$"""{"data":[{{Persistent("s-1", "app-uuid-1-data", "/data")}}]}""");

        var read = await fake.Provider.ReadAsync(Credentials, AppUuid, CancellationToken.None);

        Assert.Equal(LiveReadState.Found, read.State);
        Assert.Equal(new LiveVolume("s-1", "app-uuid-1-data", "/data", true), Assert.Single(read.Volumes));
    }

    // ── Delete ───────────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(HttpStatusCode.NoContent)]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task Delete_SuccessOrAlreadyGone_IsTrue(HttpStatusCode status)
    {
        var fake = new Fake().Write(HttpMethod.Delete, $"{StoragesUrl}/s-1", status);

        Assert.True(await fake.Provider.DeleteAsync(Credentials, AppUuid, "s-1", CancellationToken.None));
        Assert.Equal($"/api/v1/applications/{AppUuid}/storages/s-1", Assert.Single(fake.Writes).Path);
    }

    [Fact]
    public async Task Delete_ServerError_Throws()
    {
        var fake = new Fake().Write(HttpMethod.Delete, $"{StoragesUrl}/s-1", HttpStatusCode.InternalServerError,
            """{"message":"boom"}""");

        await Assert.ThrowsAsync<DeployAIException>(() =>
            fake.Provider.DeleteAsync(Credentials, AppUuid, "s-1", CancellationToken.None));
    }

    // ── Names ────────────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("abc123", "data", "abc123-data")]
    [InlineData("ABC123", "My Data_Dir", "abc123-my-data-dir")]
    [InlineData("abc123", "  --uploads//files--  ", "abc123-uploads-files")]
    public void VolumeNames_For_Slugs(string appId, string declared, string expected)
    {
        Assert.Equal(expected, VolumeNames.For(appId, declared));
    }

    [Fact]
    public void VolumeNames_For_TwoAppsDeclaringTheSameName_NeverShareAVolume()
    {
        Assert.NotEqual(VolumeNames.For("app-one", "data"), VolumeNames.For("app-two", "data"));
    }

    [Fact]
    public void VolumeNames_For_IsAtMost63Characters_AndEndsCleanly()
    {
        var name = VolumeNames.For("k8s0w4c4o0kgck8gco8s0k0s", new string('x', 40) + "-" + new string('y', 40));

        Assert.True(name.Length <= VolumeNames.MaxLength);
        Assert.Matches("^[a-z0-9][a-z0-9-]*[a-z0-9]$", name);
        Assert.StartsWith("k8s0w4c4o0kgck8gco8s0k0s-", name);
    }

    [Fact]
    public void VolumeNames_For_TwoLongNamesSharingAPrefix_StayDistinctAfterTruncation()
    {
        var prefix = new string('x', 60);

        Assert.NotEqual(VolumeNames.For("app", prefix + "-uploads"), VolumeNames.For("app", prefix + "-cache"));
    }
}
