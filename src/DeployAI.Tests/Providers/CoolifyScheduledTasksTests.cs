using System.Net;
using System.Text;
using System.Text.Json;
using DeployAI.Core.Providers;
using DeployAI.Providers.Coolify;
using RichardSzalay.MockHttp;

namespace DeployAI.Tests.Providers;

/// <summary>
/// How a <c>cron</c> service reaches Coolify: one scheduled task per cron on its unit's application,
/// reconciled by name every deploy, plus the run history read back from the executions endpoint.
/// </summary>
/// <remarks>
/// Two lines these tests hold. A task whose name does not start with <c>deployat-</c> belongs to
/// the user and is never patched or deleted, whatever the desired list says. And a list that could
/// not be read writes nothing: creating "missing" tasks on a blind read would duplicate every cron
/// on every deploy that Coolify hiccuped through.
/// </remarks>
public class CoolifyScheduledTasksTests
{
    private const string InstanceUrl = "https://coolify.example.com";
    private const string AppUuid = "app-uuid-1";
    private const string TasksUrl = $"{InstanceUrl}/api/v1/applications/{AppUuid}/scheduled-tasks";

    private static readonly ProviderCredentials Credentials =
        new(CoolifyCredentialStorage.Serialize(InstanceUrl, "coolify-token"));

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

        public Fake List(HttpStatusCode status, string body)
        {
            Handler.When(HttpMethod.Get, TasksUrl).Respond(status, "application/json", body);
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

        public CoolifyProvider Provider => new(Handler.ToHttpClient());
    }

    private static readonly ScheduledTaskSpec Nightly =
        new("deployat-nightly", "sh -c 'run nightly'", "0 3 * * *", 600);

    private static string TaskJson(
        string uuid, string name, string command, string frequency, int timeout = 600, bool enabled = true) =>
        JsonSerializer.Serialize(new { uuid, name, command, frequency, timeout, enabled, container = (string?)null });

    private static (ScheduledTaskChange Change, string? Reason) EntryFor(ScheduledTaskSyncResult result, string name)
    {
        var entry = Assert.Single(result.Tasks, task => task.Name == name);
        return (entry.Change, entry.Reason);
    }

    [Fact]
    public async Task MissingTask_IsCreated_WithShellAndEnabled()
    {
        var fake = new Fake()
            .List(HttpStatusCode.OK, "[]")
            .Write(HttpMethod.Post, TasksUrl, HttpStatusCode.Created, """{"uuid":"t-new"}""");

        var result = await fake.Provider.SyncAsync(Credentials, AppUuid, [Nightly], CancellationToken.None);

        Assert.Equal(ScheduledTaskChange.Created, EntryFor(result, Nightly.Name).Change);
        var post = Assert.Single(fake.Writes);
        Assert.Equal(HttpMethod.Post, post.Method);
        var body = post.Body!.Value;
        Assert.Equal("deployat-nightly", body.GetProperty("name").GetString());
        Assert.Equal("sh -c 'run nightly'", body.GetProperty("command").GetString());
        Assert.Equal("0 3 * * *", body.GetProperty("frequency").GetString());
        Assert.Equal(600, body.GetProperty("timeout").GetInt32());
        Assert.True(body.GetProperty("use_shell").GetBoolean());
        Assert.True(body.GetProperty("enabled").GetBoolean());
    }

    [Fact]
    public async Task ChangedCommand_IsPatched_WithOnlyTheChangedFieldsAndEnabled()
    {
        var fake = new Fake()
            .List(HttpStatusCode.OK, $"[{TaskJson("t-1", Nightly.Name, "sh -c 'old'", Nightly.Frequency)}]")
            .Write(HttpMethod.Patch, $"{TasksUrl}/t-1", HttpStatusCode.OK);

        var result = await fake.Provider.SyncAsync(Credentials, AppUuid, [Nightly], CancellationToken.None);

        Assert.Equal(ScheduledTaskChange.Updated, EntryFor(result, Nightly.Name).Change);
        var patch = Assert.Single(fake.Writes);
        Assert.Equal(HttpMethod.Patch, patch.Method);
        var body = patch.Body!.Value;
        Assert.Equal("sh -c 'run nightly'", body.GetProperty("command").GetString());
        Assert.True(body.GetProperty("enabled").GetBoolean());
        Assert.False(body.TryGetProperty("frequency", out _));
        Assert.False(body.TryGetProperty("timeout", out _));
    }

    [Fact]
    public async Task MatchingTask_IsUnchanged_AndNothingIsWritten()
    {
        var fake = new Fake()
            .List(HttpStatusCode.OK, $"[{TaskJson("t-1", Nightly.Name, Nightly.Command, Nightly.Frequency)}]");

        var result = await fake.Provider.SyncAsync(Credentials, AppUuid, [Nightly], CancellationToken.None);

        Assert.Equal(ScheduledTaskChange.Unchanged, EntryFor(result, Nightly.Name).Change);
        Assert.Empty(fake.Writes);
    }

    [Fact]
    public async Task DisabledTask_IsReEnabled()
    {
        var fake = new Fake()
            .List(HttpStatusCode.OK,
                $"[{TaskJson("t-1", Nightly.Name, Nightly.Command, Nightly.Frequency, enabled: false)}]")
            .Write(HttpMethod.Patch, $"{TasksUrl}/t-1", HttpStatusCode.OK);

        var result = await fake.Provider.SyncAsync(Credentials, AppUuid, [Nightly], CancellationToken.None);

        Assert.Equal(ScheduledTaskChange.Updated, EntryFor(result, Nightly.Name).Change);
        var patch = Assert.Single(fake.Writes);
        Assert.True(patch.Body!.Value.GetProperty("enabled").GetBoolean());
    }

    [Fact]
    public async Task StaleDeployAtTask_IsRemoved()
    {
        var fake = new Fake()
            .List(HttpStatusCode.OK, $"[{TaskJson("t-old", "deployat-gone", "echo", "* * * * *")}]")
            .Write(HttpMethod.Delete, $"{TasksUrl}/t-old", HttpStatusCode.OK);

        var result = await fake.Provider.SyncAsync(Credentials, AppUuid, [], CancellationToken.None);

        Assert.Equal(ScheduledTaskChange.Removed, EntryFor(result, "deployat-gone").Change);
        var delete = Assert.Single(fake.Writes);
        Assert.Equal(HttpMethod.Delete, delete.Method);
        Assert.EndsWith("/scheduled-tasks/t-old", delete.Path);
    }

    [Fact]
    public async Task UsersOwnTask_IsNeverTouched()
    {
        var fake = new Fake()
            .List(HttpStatusCode.OK,
                $"[{TaskJson("t-user", "backup", "pg_dump", "0 1 * * *")},{TaskJson("t-1", Nightly.Name, Nightly.Command, Nightly.Frequency)}]");

        var result = await fake.Provider.SyncAsync(Credentials, AppUuid, [Nightly], CancellationToken.None);

        Assert.Empty(fake.Writes);
        Assert.DoesNotContain(result.Tasks, task => task.Name == "backup");
    }

    /// <summary>Two tasks with one desired name would run the cron twice; the second is removed.</summary>
    [Fact]
    public async Task DuplicateOwnedTask_KeepsTheFirst_AndRemovesTheSecond()
    {
        var fake = new Fake()
            .List(HttpStatusCode.OK,
                $"[{TaskJson("t-1", Nightly.Name, Nightly.Command, Nightly.Frequency)},{TaskJson("t-2", Nightly.Name, Nightly.Command, Nightly.Frequency)}]")
            .Write(HttpMethod.Delete, $"{TasksUrl}/t-2", HttpStatusCode.OK);

        var result = await fake.Provider.SyncAsync(Credentials, AppUuid, [Nightly], CancellationToken.None);

        var delete = Assert.Single(fake.Writes);
        Assert.EndsWith("/scheduled-tasks/t-2", delete.Path);
        Assert.Contains(result.Tasks, task => task.Change == ScheduledTaskChange.Unchanged);
        Assert.Contains(result.Tasks, task => task.Change == ScheduledTaskChange.Removed);
    }

    /// <summary>A task written without the prefix could never be recognised again and would be re-created every deploy.</summary>
    [Fact]
    public async Task DesiredTaskWithoutThePrefix_IsRefused_NotWritten()
    {
        var fake = new Fake().List(HttpStatusCode.OK, "[]");

        var result = await fake.Provider.SyncAsync(
            Credentials, AppUuid, [new ScheduledTaskSpec("backup", "echo", "0 1 * * *")], CancellationToken.None);

        Assert.Empty(fake.Writes);
        Assert.Equal(ScheduledTaskChange.Failed, EntryFor(result, "backup").Change);
    }

    [Fact]
    public async Task ListFailure_WritesNothing_AndFailsEveryDesiredTask()
    {
        var other = new ScheduledTaskSpec("deployat-hourly", "echo", "0 * * * *");
        var fake = new Fake().List(HttpStatusCode.InternalServerError, """{"message":"Server Error"}""");

        var result = await fake.Provider.SyncAsync(Credentials, AppUuid, [Nightly, other], CancellationToken.None);

        Assert.Empty(fake.Writes);
        Assert.Equal(2, result.Tasks.Count);
        Assert.All(result.Tasks, task =>
        {
            Assert.Equal(ScheduledTaskChange.Failed, task.Change);
            Assert.Contains("could not read the app's scheduled tasks", task.Reason, StringComparison.OrdinalIgnoreCase);
        });
    }

    [Fact]
    public async Task OneRejectedWrite_DoesNotStopTheOthers_AndCarriesCoolifysReason()
    {
        var other = new ScheduledTaskSpec("deployat-hourly", "echo hi", "0 * * * *");
        var fake = new Fake()
            .List(HttpStatusCode.OK, $"[{TaskJson("t-1", Nightly.Name, "old", Nightly.Frequency)}]")
            .Write(HttpMethod.Patch, $"{TasksUrl}/t-1", HttpStatusCode.UnprocessableEntity,
                """{"message":"Validation failed.","errors":{"frequency":["Invalid cron expression."]}}""")
            .Write(HttpMethod.Post, TasksUrl, HttpStatusCode.Created, """{"uuid":"t-2"}""");

        var result = await fake.Provider.SyncAsync(Credentials, AppUuid, [Nightly, other], CancellationToken.None);

        var failed = EntryFor(result, Nightly.Name);
        Assert.Equal(ScheduledTaskChange.Failed, failed.Change);
        Assert.Contains("Invalid cron expression", failed.Reason);
        Assert.Equal(ScheduledTaskChange.Created, EntryFor(result, other.Name).Change);
    }

    [Fact]
    public async Task ReadRuns_MapsExecutions_NewestFirst_AndTruncates()
    {
        var fake = new Fake()
            .List(HttpStatusCode.OK, $"[{TaskJson("t-1", Nightly.Name, Nightly.Command, Nightly.Frequency)}]");
        fake.Handler.When(HttpMethod.Get, $"{TasksUrl}/t-1/executions").Respond("application/json", """
            [
              {"uuid":"e1","status":"success","message":"ok","created_at":"2026-12-01T03:00:00Z","finished_at":"2026-12-01T03:00:05Z","extra":1},
              {"uuid":"e3","status":"running","message":null,"created_at":"2026-12-03T03:00:00Z"},
              {"uuid":"e2","status":"failed","message":"exit 1","created_at":"2026-12-02T03:00:00Z","finished_at":"2026-12-02T03:00:09Z"}
            ]
            """);

        var read = await fake.Provider.ReadRunsAsync(Credentials, AppUuid, Nightly.Name, 2, CancellationToken.None);

        Assert.Equal(LiveReadState.Found, read.State);
        Assert.Equal(2, read.Runs.Count);
        Assert.Equal("running", read.Runs[0].Status);
        Assert.Equal(DateTimeOffset.Parse("2026-12-03T03:00:00Z"), read.Runs[0].StartedAt);
        Assert.Null(read.Runs[0].FinishedAt);
        Assert.Equal("failed", read.Runs[1].Status);
        Assert.Equal("exit 1", read.Runs[1].Message);
        Assert.Equal(DateTimeOffset.Parse("2026-12-02T03:00:09Z"), read.Runs[1].FinishedAt);
    }

    [Fact]
    public async Task ReadRuns_TaskAbsent_IsNotFound()
    {
        var fake = new Fake().List(HttpStatusCode.OK, "[]");

        var read = await fake.Provider.ReadRunsAsync(Credentials, AppUuid, Nightly.Name, 5, CancellationToken.None);

        Assert.Equal(LiveReadState.NotFound, read.State);
        Assert.Empty(read.Runs);
    }

    [Fact]
    public async Task ReadRuns_ServerError_IsCouldNotRead_WithAReason()
    {
        var fake = new Fake()
            .List(HttpStatusCode.OK, $"[{TaskJson("t-1", Nightly.Name, Nightly.Command, Nightly.Frequency)}]");
        fake.Handler.When(HttpMethod.Get, $"{TasksUrl}/t-1/executions")
            .Respond(HttpStatusCode.InternalServerError, "application/json", """{"message":"Server Error"}""");

        var read = await fake.Provider.ReadRunsAsync(Credentials, AppUuid, Nightly.Name, 5, CancellationToken.None);

        Assert.Equal(LiveReadState.CouldNotRead, read.State);
        Assert.False(string.IsNullOrWhiteSpace(read.Reason));
        Assert.Empty(read.Runs);
    }

    [Fact]
    public async Task ReadRuns_ListFailure_IsCouldNotRead_NotNotFound()
    {
        var fake = new Fake().List(HttpStatusCode.BadGateway, "");

        var read = await fake.Provider.ReadRunsAsync(Credentials, AppUuid, Nightly.Name, 5, CancellationToken.None);

        Assert.Equal(LiveReadState.CouldNotRead, read.State);
    }

    /// <summary>Two specs with one name but different commands: the second must be reported, not silently dropped.</summary>
    [Fact]
    public async Task ConflictingDuplicateSpec_IsReportedFailed_AndTheFirstStillApplies()
    {
        var conflicting = Nightly with { Command = "sh -c 'something else'" };
        var fake = new Fake()
            .List(HttpStatusCode.OK, "[]")
            .Write(HttpMethod.Post, TasksUrl, HttpStatusCode.Created, """{"uuid":"t-new"}""");

        var result = await fake.Provider.SyncAsync(Credentials, AppUuid, [Nightly, conflicting], CancellationToken.None);

        Assert.Equal(2, result.Tasks.Count);
        Assert.Contains(result.Tasks, task => task.Change == ScheduledTaskChange.Created);
        Assert.Contains(result.Tasks, task => task.Change == ScheduledTaskChange.Failed &&
            task.Reason!.Contains("different settings", StringComparison.Ordinal));
        var post = Assert.Single(fake.Writes);
        Assert.Equal("sh -c 'run nightly'", post.Body!.Value.GetProperty("command").GetString());
    }

    [Fact]
    public async Task IdenticalDuplicateSpec_IsAppliedOnce()
    {
        var fake = new Fake()
            .List(HttpStatusCode.OK, "[]")
            .Write(HttpMethod.Post, TasksUrl, HttpStatusCode.Created, """{"uuid":"t-new"}""");

        var result = await fake.Provider.SyncAsync(Credentials, AppUuid, [Nightly, Nightly with { }], CancellationToken.None);

        Assert.Single(result.Tasks);
        Assert.Single(fake.Writes);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("")]
    [InlineData("not json")]
    public async Task UnparseableListBody_WritesNothing_AndFailsEveryDesiredTask(string body)
    {
        var fake = new Fake().List(HttpStatusCode.OK, body);

        var result = await fake.Provider.SyncAsync(Credentials, AppUuid, [Nightly], CancellationToken.None);

        Assert.Empty(fake.Writes);
        Assert.Equal(ScheduledTaskChange.Failed, EntryFor(result, Nightly.Name).Change);
    }

    [Fact]
    public async Task ListWrappedInData_IsRead()
    {
        var fake = new Fake()
            .List(HttpStatusCode.OK,
                $"{{\"data\":[{TaskJson("t-1", Nightly.Name, Nightly.Command, Nightly.Frequency)}]}}");

        var result = await fake.Provider.SyncAsync(Credentials, AppUuid, [Nightly], CancellationToken.None);

        Assert.Equal(ScheduledTaskChange.Unchanged, EntryFor(result, Nightly.Name).Change);
        Assert.Empty(fake.Writes);
    }

    /// <summary>Runs ordered by created_at when started_at is absent, and finished_at read as given.</summary>
    [Fact]
    public async Task ReadRuns_FallsBackToCreatedAt_ForOrderingAndStart()
    {
        var fake = new Fake()
            .List(HttpStatusCode.OK, $"[{TaskJson("t-1", Nightly.Name, Nightly.Command, Nightly.Frequency)}]");
        fake.Handler.When(HttpMethod.Get, $"{TasksUrl}/t-1/executions").Respond("application/json", """
            {"data":[
              {"status":"success","created_at":"2026-12-01T03:00:00Z","finished_at":"2026-12-01T03:00:05Z"},
              {"status":"failed","started_at":"2026-12-04T03:00:00Z","created_at":"2026-12-01T00:00:00Z"}
            ]}
            """);

        var read = await fake.Provider.ReadRunsAsync(Credentials, AppUuid, Nightly.Name, 5, CancellationToken.None);

        Assert.Equal(LiveReadState.Found, read.State);
        Assert.Equal("failed", read.Runs[0].Status);
        Assert.Equal(DateTimeOffset.Parse("2026-12-04T03:00:00Z"), read.Runs[0].StartedAt);
        Assert.Equal(DateTimeOffset.Parse("2026-12-01T03:00:00Z"), read.Runs[1].StartedAt);
        Assert.Equal(DateTimeOffset.Parse("2026-12-01T03:00:05Z"), read.Runs[1].FinishedAt);
    }

    [Fact]
    public async Task ReadRuns_UnparseableExecutionsBody_IsCouldNotRead()
    {
        var fake = new Fake()
            .List(HttpStatusCode.OK, $"[{TaskJson("t-1", Nightly.Name, Nightly.Command, Nightly.Frequency)}]");
        fake.Handler.When(HttpMethod.Get, $"{TasksUrl}/t-1/executions").Respond("application/json", "{}");

        var read = await fake.Provider.ReadRunsAsync(Credentials, AppUuid, Nightly.Name, 5, CancellationToken.None);

        Assert.Equal(LiveReadState.CouldNotRead, read.State);
        Assert.Empty(read.Runs);
    }
}
