using System.Net;
using System.Text;
using System.Text.Json;
using DeployAI.Core.Providers;
using DeployAI.Providers.Coolify;
using RichardSzalay.MockHttp;

namespace DeployAI.Tests.Providers;

/// <summary>
/// The isolation probe at the Coolify boundary (plan item 6.8): which resource it aims at, the scheduled
/// task it creates to run one connection attempt inside a tenant's container, how it reads the answer, and
/// that it removes the task whatever happened.
/// </summary>
/// <remarks>
/// Every shape here is from Coolify's source and spec (docs/research/coolify-api.md §2.5, §5), unverified
/// against a live instance — in particular the <c>execute</c> endpoint, that an execution's <c>message</c>
/// carries the command's output, and that a database answers on its uuid.
/// </remarks>
public class CoolifyIsolationProbeTests
{
    private const string InstanceUrl = "https://coolify.example.com";
    private const string Api = $"{InstanceUrl}/api/v1";
    private const string SourceApp = "src-app";
    private const string TasksUrl = $"{Api}/applications/{SourceApp}/scheduled-tasks";
    private const string TaskUuid = "probe-task";

    private static readonly ProviderCredentials Credentials =
        new(CoolifyCredentialStorage.Serialize(InstanceUrl, "coolify-token"));

    private static readonly IsolationCanary Canary = new("db-other", 5432);

    // ---- which resource it aims at -------------------------------------------------------------

    [Fact]
    public async Task ARunningDatabase_IsACanary_OnItsUuid_AndItsEnginePort()
    {
        var fake = new Fake();
        fake.Get($"{Api}/databases/db-1", HttpStatusCode.OK,
            """{"uuid":"db-1","status":"running:healthy","database_type":"standalone-postgresql"}""");

        var read = await fake.Provider.ReadCanaryAsync(Credentials, "db-1", CancellationToken.None);

        Assert.Equal(LiveReadState.Found, read.State);
        Assert.Equal(new IsolationCanary("db-1", 5432), read.Canary);
    }

    /// <summary>
    /// The server a resource runs on, so the check aims only at a resource beside the source (review of
    /// 6.8 with 6.5). Read from <c>destination.server.uuid</c>, the nesting the live app read already
    /// relies on and equally unverified; absent, the server stays unknown rather than guessed.
    /// </summary>
    [Fact]
    public async Task ACanary_CarriesTheServerCoolifyNamesForIt()
    {
        var fake = new Fake();
        fake.Get($"{Api}/databases/db-1", HttpStatusCode.OK,
            """{"uuid":"db-1","status":"running:healthy","database_type":"standalone-postgresql","destination":{"uuid":"d-1","server":{"uuid":"srv-shared"}}}""");
        fake.Get($"{Api}/databases/db-2", HttpStatusCode.OK,
            """{"uuid":"db-2","status":"running:healthy","database_type":"standalone-postgresql"}""");

        var named = await fake.Provider.ReadCanaryAsync(Credentials, "db-1", CancellationToken.None);
        var unnamed = await fake.Provider.ReadCanaryAsync(Credentials, "db-2", CancellationToken.None);

        Assert.Equal("srv-shared", named.ServerUuid);
        Assert.Null(unnamed.ServerUuid);
    }

    [Fact]
    public async Task ARedisDatabase_IsAimedAtPort6379()
    {
        var fake = new Fake();
        fake.Get($"{Api}/databases/r-1", HttpStatusCode.OK,
            """{"uuid":"r-1","status":"running:healthy","database_type":"standalone-redis"}""");

        var read = await fake.Provider.ReadCanaryAsync(Credentials, "r-1", CancellationToken.None);

        Assert.Equal(new IsolationCanary("r-1", 6379), read.Canary);
    }

    /// <summary>
    /// A stopped container has no DNS entry on its network, so aiming at it would pass for the wrong
    /// reason. It is found, and refused as a canary with the reason.
    /// </summary>
    [Fact]
    public async Task AStoppedDatabase_IsNotACanary_AndSaysWhy()
    {
        var fake = new Fake();
        fake.Get($"{Api}/databases/db-1", HttpStatusCode.OK,
            """{"uuid":"db-1","status":"exited","database_type":"standalone-postgresql"}""");

        var read = await fake.Provider.ReadCanaryAsync(Credentials, "db-1", CancellationToken.None);

        Assert.Equal(LiveReadState.Found, read.State);
        Assert.Null(read.Canary);
        Assert.Contains("not running", read.Reason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AnApplication_IsReadWhenTheUuidIsNoDatabase_OnItsFirstExposedPort()
    {
        var fake = new Fake();
        fake.Get($"{Api}/databases/app-2", HttpStatusCode.NotFound, """{"message":"Not found"}""");
        fake.Get($"{Api}/applications/app-2", HttpStatusCode.OK,
            """{"uuid":"app-2","status":"running:healthy","ports_exposes":"3000,8080"}""");

        var read = await fake.Provider.ReadCanaryAsync(Credentials, "app-2", CancellationToken.None);

        Assert.Equal(new IsolationCanary("app-2", 3000), read.Canary);
    }

    [Fact]
    public async Task AUuidThatIsNeither_IsNotFound()
    {
        var fake = new Fake();
        fake.Get($"{Api}/databases/gone", HttpStatusCode.NotFound, "{}");
        fake.Get($"{Api}/applications/gone", HttpStatusCode.NotFound, "{}");

        var read = await fake.Provider.ReadCanaryAsync(Credentials, "gone", CancellationToken.None);

        Assert.Equal(LiveReadState.NotFound, read.State);
        Assert.Null(read.Canary);
    }

    [Fact]
    public async Task AnUnreadableCoolify_IsCouldNotRead_NotNotFound()
    {
        var fake = new Fake();
        fake.Get($"{Api}/databases/db-1", HttpStatusCode.InternalServerError, "{}");

        var read = await fake.Provider.ReadCanaryAsync(Credentials, "db-1", CancellationToken.None);

        Assert.Equal(LiveReadState.CouldNotRead, read.State);
    }

    // ---- the probe itself ----------------------------------------------------------------------

    [Fact]
    public async Task AConnectionThatGetsThrough_IsReached_AndTheTaskIsRemoved()
    {
        var fake = new Fake().Standard("success", "deployat-isolation control=connected target=connected");

        var result = await fake.Provider.ProbeAsync(Credentials, SourceApp, Canary, CancellationToken.None);

        Assert.Equal(IsolationProbeOutcome.Reached, result.Outcome);
        Assert.Null(result.CleanupFailure);

        var create = Assert.Single(fake.Writes, w => w.Method == HttpMethod.Post && w.Path.EndsWith("/scheduled-tasks"));
        var body = create.Body!.Value;
        Assert.StartsWith(ScheduledTaskNames.Prefix, body.GetProperty("name").GetString());
        Assert.True(body.GetProperty("use_shell").GetBoolean());
        var command = body.GetProperty("command").GetString()!;
        Assert.Contains("db-other", command, StringComparison.Ordinal);
        Assert.Contains("5432", command, StringComparison.Ordinal);
        // The positive control: a connection that must succeed, so a refused target means something.
        Assert.Contains("coolify-proxy", command, StringComparison.Ordinal);
        // Coolify wraps the command for its shell; a single quote inside it is how that wrapping breaks.
        Assert.DoesNotContain('\'', command);

        Assert.Contains(fake.Writes, w => w.Method == HttpMethod.Post && w.Path.EndsWith($"/{TaskUuid}/execute"));
        Assert.Contains(fake.Writes, w => w.Method == HttpMethod.Delete && w.Path.EndsWith($"/scheduled-tasks/{TaskUuid}"));
    }

    [Theory]
    [InlineData("unresolved")]
    [InlineData("unreached")]
    public async Task AnAttemptThatDoesNotGetThrough_IsNotReached_AndSaysHow(string how)
    {
        var fake = new Fake().Standard("success", $"deployat-isolation control=connected target={how}");

        var result = await fake.Provider.ProbeAsync(Credentials, SourceApp, Canary, CancellationToken.None);

        Assert.Equal(IsolationProbeOutcome.NotReached, result.Outcome);
        Assert.Equal(how, result.Detail);
    }

    /// <summary>
    /// The control proves the attempt could have succeeded. Without it a container with a broken
    /// <c>nc</c>, or a probe Coolify mangled, reads as "isolated".
    /// </summary>
    [Fact]
    public async Task AFailedControl_IsCouldNotRun_NeverAPass()
    {
        var fake = new Fake().Standard("success", "deployat-isolation control=unreached target=unreached");

        var result = await fake.Provider.ProbeAsync(Credentials, SourceApp, Canary, CancellationToken.None);

        Assert.Equal(IsolationProbeOutcome.CouldNotRun, result.Outcome);
        Assert.Contains("proxy", result.Detail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AContainerWithNoTool_IsCouldNotRun_AndSaysSo()
    {
        var fake = new Fake().Standard("success", "deployat-isolation control=notool target=notool");

        var result = await fake.Provider.ProbeAsync(Credentials, SourceApp, Canary, CancellationToken.None);

        Assert.Equal(IsolationProbeOutcome.CouldNotRun, result.Outcome);
        Assert.Contains("tool", result.Detail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task OutputWithoutTheMarker_IsCouldNotRun()
    {
        var fake = new Fake().Standard("failed", "Container is not running.");

        var result = await fake.Provider.ProbeAsync(Credentials, SourceApp, Canary, CancellationToken.None);

        Assert.Equal(IsolationProbeOutcome.CouldNotRun, result.Outcome);
        Assert.Contains(fake.Writes, w => w.Method == HttpMethod.Delete);
    }

    [Fact]
    public async Task ARefusedExecute_IsCouldNotRun_AndTheTaskIsStillRemoved()
    {
        var fake = new Fake()
            .List("[]")
            .Write(HttpMethod.Post, TasksUrl, HttpStatusCode.Created, $$"""{"uuid":"{{TaskUuid}}"}""")
            .Write(HttpMethod.Post, $"{TasksUrl}/{TaskUuid}/execute", HttpStatusCode.NotFound, """{"message":"Not found"}""")
            .Write(HttpMethod.Delete, $"{TasksUrl}/{TaskUuid}", HttpStatusCode.OK);

        var result = await fake.Provider.ProbeAsync(Credentials, SourceApp, Canary, CancellationToken.None);

        Assert.Equal(IsolationProbeOutcome.CouldNotRun, result.Outcome);
        Assert.Contains("404", result.Detail, StringComparison.Ordinal);
        Assert.Contains(fake.Writes, w => w.Method == HttpMethod.Delete && w.Path.EndsWith($"/scheduled-tasks/{TaskUuid}"));
    }

    [Fact]
    public async Task ARunThatNeverFinishes_IsCouldNotRun_AndTheTaskIsRemoved()
    {
        var fake = new Fake().Standard("running", null);

        var result = await fake.Provider.ProbeAsync(Credentials, SourceApp, Canary, CancellationToken.None);

        Assert.Equal(IsolationProbeOutcome.CouldNotRun, result.Outcome);
        Assert.Contains(fake.Writes, w => w.Method == HttpMethod.Delete && w.Path.EndsWith($"/scheduled-tasks/{TaskUuid}"));
    }

    /// <summary>A probe task left behind by a run that crashed is removed before a new one is made.</summary>
    [Fact]
    public async Task ALeftoverProbeTask_IsRemovedFirst_AndAUsersOwnTaskIsLeftAlone()
    {
        var fake = new Fake()
            .List($$"""
                [{"uuid":"old-probe","name":"{{CoolifyProvider.IsolationProbeTaskName}}","command":"x","frequency":"0 0 1 1 *"},
                 {"uuid":"user-task","name":"backup","command":"y","frequency":"0 3 * * *"}]
                """)
            .Write(HttpMethod.Delete, $"{TasksUrl}/old-probe", HttpStatusCode.OK)
            .Write(HttpMethod.Post, TasksUrl, HttpStatusCode.Created, $$"""{"uuid":"{{TaskUuid}}"}""")
            .Write(HttpMethod.Post, $"{TasksUrl}/{TaskUuid}/execute", HttpStatusCode.OK)
            .Get($"{TasksUrl}/{TaskUuid}/executions", HttpStatusCode.OK,
                Executions("success", "deployat-isolation control=connected target=unresolved"))
            .Write(HttpMethod.Delete, $"{TasksUrl}/{TaskUuid}", HttpStatusCode.OK);

        var result = await fake.Provider.ProbeAsync(Credentials, SourceApp, Canary, CancellationToken.None);

        Assert.Equal(IsolationProbeOutcome.NotReached, result.Outcome);
        Assert.Contains(fake.Writes, w => w.Method == HttpMethod.Delete && w.Path.EndsWith("/old-probe"));
        Assert.DoesNotContain(fake.Writes, w => w.Path.EndsWith("/user-task"));
    }

    [Fact]
    public async Task ACleanupThatFails_IsReported_WithoutChangingTheAnswer()
    {
        var fake = new Fake()
            .List("[]")
            .Write(HttpMethod.Post, TasksUrl, HttpStatusCode.Created, $$"""{"uuid":"{{TaskUuid}}"}""")
            .Write(HttpMethod.Post, $"{TasksUrl}/{TaskUuid}/execute", HttpStatusCode.OK)
            .Get($"{TasksUrl}/{TaskUuid}/executions", HttpStatusCode.OK,
                Executions("success", "deployat-isolation control=connected target=unreached"))
            .Write(HttpMethod.Delete, $"{TasksUrl}/{TaskUuid}", HttpStatusCode.InternalServerError, """{"message":"boom"}""");

        var result = await fake.Provider.ProbeAsync(Credentials, SourceApp, Canary, CancellationToken.None);

        Assert.Equal(IsolationProbeOutcome.NotReached, result.Outcome);
        Assert.NotNull(result.CleanupFailure);
    }

    /// <summary>The host goes into a shell command, so anything but a plain name is refused before a write.</summary>
    [Theory]
    [InlineData("db; rm -rf /")]
    [InlineData("$(id)")]
    [InlineData("")]
    public async Task AHostThatIsNotAPlainName_IsRefused_BeforeAnythingIsWritten(string host)
    {
        var fake = new Fake().Standard("success", "deployat-isolation control=connected target=connected");

        var result = await fake.Provider.ProbeAsync(
            Credentials, SourceApp, new IsolationCanary(host, 5432), CancellationToken.None);

        Assert.Equal(IsolationProbeOutcome.CouldNotRun, result.Outcome);
        Assert.Empty(fake.Writes);
    }

    // ---- fakes ---------------------------------------------------------------------------------

    private static string Executions(string status, string? message) =>
        JsonSerializer.Serialize(new[]
        {
            new Dictionary<string, object?>
            {
                ["status"] = status,
                ["message"] = message,
                ["created_at"] = "2026-12-11T10:00:00Z",
                ["finished_at"] = status == "running" ? null : "2026-12-11T10:00:03Z"
            }
        });

    private sealed record Sent(HttpMethod Method, string Path, JsonElement? Body);

    private sealed class Fake
    {
        public MockHttpMessageHandler Handler { get; } = new();
        public List<Sent> Writes { get; } = [];

        public Fake()
        {
            Handler.Fallback.Respond(async request =>
            {
                await Record(request);
                return new HttpResponseMessage(HttpStatusCode.NotImplemented);
            });
        }

        /// <summary>Empty task list, create, execute, one execution with this answer, delete.</summary>
        public Fake Standard(string status, string? message) =>
            List("[]")
                .Write(HttpMethod.Post, TasksUrl, HttpStatusCode.Created, $$"""{"uuid":"{{TaskUuid}}"}""")
                .Write(HttpMethod.Post, $"{TasksUrl}/{TaskUuid}/execute", HttpStatusCode.OK)
                .Get($"{TasksUrl}/{TaskUuid}/executions", HttpStatusCode.OK, Executions(status, message))
                .Write(HttpMethod.Delete, $"{TasksUrl}/{TaskUuid}", HttpStatusCode.OK);

        public Fake List(string body) => Get(TasksUrl, HttpStatusCode.OK, body);

        public Fake Get(string url, HttpStatusCode status, string body)
        {
            Handler.When(HttpMethod.Get, url).Respond(status, "application/json", body);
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
            if (request.Method == HttpMethod.Get)
            {
                return;
            }

            JsonElement? body = null;
            if (request.Content is not null)
            {
                var text = await request.Content.ReadAsStringAsync();
                if (!string.IsNullOrWhiteSpace(text))
                {
                    body = JsonDocument.Parse(text).RootElement.Clone();
                }
            }

            Writes.Add(new Sent(request.Method, request.RequestUri!.AbsolutePath, body));
        }

        public CoolifyProvider Provider => new(Handler.ToHttpClient())
        {
            IsolationProbePollInterval = TimeSpan.Zero
        };
    }
}
