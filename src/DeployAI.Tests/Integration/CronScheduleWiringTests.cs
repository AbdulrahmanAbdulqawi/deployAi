using System.Text.Json;
using DeployAI.Api.Services.AppModel;
using DeployAI.Core.AppSpec;
using DeployAI.Tests.Services;
using Xunit;
using FakeCoolify = DeployAI.Tests.Services.DeploymentJobRunnerCommitPinTests.FakeCoolify;
using Harness = DeployAI.Tests.Services.DeploymentJobRunnerBuildConfigSyncTests.Harness;

namespace DeployAI.Tests.Integration;

/// <summary>
/// Plan item 3.18 wired end to end: the real job runner, the real <see cref="CronTaskSync"/> and the real
/// Coolify provider over a faked Coolify API. A confirmed cron job declared in a Procfile reaches Coolify
/// as a scheduled task on its app, its command wrapped so a run never overlaps the one before, and run
/// through a shell — without one, Coolify exec's the wrapped words as a single argv.
/// </summary>
public class CronScheduleWiringTests
{
    private const string Server = """{"role":"server","framework":"node","rootDirectory":"api"}""";

    [Fact]
    public async Task AConfirmedProcfileCron_IsPostedToCoolifyAsAWrappedShellTask_OnTheAppsDeploy()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(coolify, Server, withService: true, realCronSync: true);
        // As the app model adopts `nightly: node jobs/nightly.js` from a Procfile with a schedule, once confirmed.
        await DeploymentJobRunnerCronSyncTests.AddCronAsync(harness.Db, "nightly", null,
            command: "node jobs/nightly.js", schedule: "0 3 * * *");

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        var post = Assert.Single(coolify.Requests, r =>
            r.Method == HttpMethod.Post && r.Path.EndsWith("/applications/app-uuid-1/scheduled-tasks", StringComparison.Ordinal));
        using var body = JsonDocument.Parse(post.Body!);
        Assert.Equal("deployat-nightly", body.RootElement.GetProperty("name").GetString());
        Assert.Equal(
            CronCommandWrapper.Wrap("nightly", "node jobs/nightly.js", CronTaskSync.TimeoutSeconds),
            body.RootElement.GetProperty("command").GetString());
        Assert.Equal("0 3 * * *", body.RootElement.GetProperty("frequency").GetString());
        Assert.True(body.RootElement.GetProperty("use_shell").GetBoolean());
        Assert.Contains("Scheduled cron job 'nightly' (0 3 * * *)", await harness.LogLinesAsync());
    }
}
