using DeployAI.Api.Services;
using DeployAI.Core.Deployments.Generation;
using Microsoft.Extensions.Logging.Abstractions;
using DeployLogStore = DeployAI.Tests.Services.RuntimeLogCaptureJobTests.DeployLogStore;
using ScriptedRuntimeLogs = DeployAI.Tests.Services.RuntimeLogCaptureJobTests.ScriptedRuntimeLogs;

namespace DeployAI.Tests.Services;

/// <summary>
/// The runtime-diagnostics gap: a container removed after failing its deploy health check survives
/// only in that deploy's log, and the exception check never looked there. Once the live container
/// cannot be read, the check reads what the release's deploy log kept of it -- the lines DeployAt
/// captured (plan item 4.37) and Coolify's own "Container logs:" block.
/// </summary>
public class RuntimeExceptionCheckDeployLogTests
{
    [Fact]
    public async Task WhenTheContainerCannotBeRead_FindsTheExceptionInTheCapturedRuntimeLines()
    {
        await using var store = await DeployLogStore.CreateAsync();
        await store.AddLogAsync(
            store.DeploymentTargetId,
            "Deployment finished.",
            "[runtime] info: Microsoft.Hosting.Lifetime[14]",
            "[runtime] crit: Microsoft.AspNetCore.Hosting.Diagnostics[6]",
            "[runtime]       System.InvalidOperationException: The ConnectionString property has not been initialized.");

        var scan = await Check(store, new ScriptedRuntimeLogs { Failure = "Application is not running." })
            .ScanAsync(await store.DeployTargetAsync(), 200, CancellationToken.None);

        Assert.False(scan.Inconclusive);
        var finding = Assert.Single(scan.Findings);
        Assert.Equal("System.InvalidOperationException: The ConnectionString property has not been initialized.", finding.Summary);
    }

    [Fact]
    public async Task WhenTheContainerCannotBeRead_FindsTheExceptionInCoolifysContainerLogsBlock()
    {
        await using var store = await DeployLogStore.CreateAsync();
        await store.AddLogAsync(
            store.DeploymentTargetId,
            "New container is unhealthy.",
            $"{ReleaseLogMarkers.CoolifyNeverHealthy}, rolling back to the old container.",
            "Container logs:",
            "/app/server.js:3",
            "TypeError: Cannot read properties of undefined (reading 'url')",
            "    at Object.<anonymous> (/app/server.js:3:30)",
            "Removing old containers.");

        var scan = await Check(store, new ScriptedRuntimeLogs { Failure = "Application is not running." })
            .ScanAsync(await store.DeployTargetAsync(), 200, CancellationToken.None);

        Assert.False(scan.Inconclusive);
        var finding = Assert.Single(scan.Findings);
        Assert.Equal("TypeError: Cannot read properties of undefined (reading 'url')", finding.Summary);
    }

    [Fact]
    public async Task ReadsTheLatestReleasesLog_NotAnOlderOne()
    {
        await using var store = await DeployLogStore.CreateAsync();
        await store.AddLogAsync(store.DeploymentTargetId, "[runtime] panic: old release failure");
        var latest = await store.AddReleaseAsync(DateTimeOffset.UtcNow.AddHours(1));
        await store.AddLogAsync(latest, "[runtime] panic: new release failure");

        var scan = await Check(store, new ScriptedRuntimeLogs { Failure = "Application is not running." })
            .ScanAsync(await store.DeployTargetAsync(), 200, CancellationToken.None);

        var finding = Assert.Single(scan.Findings);
        Assert.Equal("panic: new release failure", finding.Summary);
    }

    [Fact]
    public async Task WhenTheDeployLogHoldsNoFailureEither_StaysInconclusive_WithTheLiveReadsReason()
    {
        // "Could not read the container" is not "the app is clean", even with a clean deploy log.
        await using var store = await DeployLogStore.CreateAsync();
        await store.AddLogAsync(store.DeploymentTargetId, "[runtime] info: started");

        var scan = await Check(store, new ScriptedRuntimeLogs { Failure = "Application is not running." })
            .ScanAsync(await store.DeployTargetAsync(), 200, CancellationToken.None);

        Assert.True(scan.Inconclusive);
        Assert.Empty(scan.Findings);
        Assert.Equal("Application is not running.", scan.Reason);
    }

    [Fact]
    public async Task WhenTheContainerCanBeRead_ItsOwnOutputIsTheAnswer()
    {
        await using var store = await DeployLogStore.CreateAsync();
        await store.AddLogAsync(store.DeploymentTargetId, "[runtime] panic: old failure");

        var scan = await Check(store, new ScriptedRuntimeLogs("info: started cleanly"))
            .ScanAsync(await store.DeployTargetAsync(), 200, CancellationToken.None);

        Assert.False(scan.Inconclusive);
        Assert.Empty(scan.Findings);
    }

    private static RuntimeExceptionCheck Check(DeployLogStore store, ScriptedRuntimeLogs logs) =>
        new(
            DeployLogStore.FactoryFor(logs),
            DeployLogStore.Tokens().Object,
            NullLogger<RuntimeExceptionCheck>.Instance,
            store.Db);
}
