using DeployAI.Api.Services;
using DeployAI.Api.Services.AppModel;
using DeployAI.Api.Services.Detection;
using DeployAI.Core.AppSpec;
using DeployAI.Core.Deployments;
using DeployAI.Core.Detection;
using DeployAI.Core.Providers;
using DeployAI.Data.Entities;
using DeployAI.Tests.Services.AppModel;
using Moq;
using Xunit;
using FakeCoolify = DeployAI.Tests.Services.DeploymentJobRunnerCommitPinTests.FakeCoolify;
using Harness = DeployAI.Tests.Services.DeploymentJobRunnerBuildConfigSyncTests.Harness;

namespace DeployAI.Tests.Services;

/// <summary>
/// Plan item 3.16: a worker DeployAt created from a server's code is deployed by the same runner, without
/// the steps that only make sense for something that listens. A worker is a queue consumer or a bot: it
/// has no port to route or write into <c>PORT</c>, no path for a health check to probe, and no website to
/// wire. Run as a server, it would have had a Dockerfile generated for the web server's start, a bucket
/// provisioned twice, and a health check on a port nothing answers, so every release would fail.
/// </summary>
public class DeploymentJobRunnerWorkerTargetTests
{
    private const string WorkerConfig =
        """{"role":"worker","framework":"node","rootDirectory":"api","startCommand":"node worker.js","exposedPort":"3000"}""";

    [Fact]
    public async Task AWorkersSyncSendsNoHealthCheckAndItsOwnStart_AndSkipsTheListeningSteps()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(coolify, WorkerConfig, withService: true);
        var management = new ServiceEnvironmentWriterTests.RecordingManagement();
        harness.Management.Setup(f => f.GetManagement(ProviderNameValues.Coolify)).Returns(management);

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        var sync = DeploymentJobRunnerBuildConfigSyncTests.LastBuildConfigBeforeDeploy(coolify);
        Assert.False(sync.GetProperty("health_check_enabled").GetBoolean());
        Assert.Equal("node worker.js", sync.GetProperty("start_command").GetString());

        var log = await harness.LogLinesAsync();
        Assert.Contains(log, l => l.Contains(ReconcilePlanner.WorkerHealthOffReason, StringComparison.Ordinal));

        // No Dockerfile, no website wiring, no bucket, no PORT.
        Assert.Empty(harness.Dockerfiles.Invocations);
        harness.Wiring.Verify(w => w.WireWebsiteTargetBeforeDeployAsync(
            It.IsAny<Guid>(), It.IsAny<DeploymentTarget>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Never);
        harness.Storage.Verify(s => s.EnsureAsync(
            It.IsAny<Project>(), It.IsAny<DeployTarget>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Equal(0, management.SingleWrites);
        Assert.DoesNotContain(management.Batches.SelectMany(b => b.Requests), r => r.Key == "PORT");

        // What still runs: the configuration check and the runtime-log read.
        harness.RequiredConfiguration.Verify(c => c.CheckAsync(
            It.IsAny<Project>(), It.IsAny<DeployTarget>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        harness.Runtime.Verify(r => r.ScanAsync(It.IsAny<DeployTarget>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.AtLeastOnce);
    }

    [Fact]
    public async Task AWorkerOnTheServersUnitKeepsItsOwnStart_NotTheServersOrItsMigrationStep()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(coolify, WorkerConfig, withService: true);
        harness.Detection
            .Setup(d => d.DetectForTargetAsync(It.IsAny<Project>(), It.IsAny<DeployTarget>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TargetDetection(null, null, ServerUnit(), null, false));

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        var sync = DeploymentJobRunnerBuildConfigSyncTests.LastBuildConfigBeforeDeploy(coolify);
        Assert.Equal("node worker.js", sync.GetProperty("start_command").GetString());
        Assert.False(sync.GetProperty("health_check_enabled").GetBoolean());
    }

    /// <summary>The server's own unit: Nixpacks, its web start, a declared health path and a Prisma migration.</summary>
    private static DeployableUnit ServerUnit()
    {
        var evidence = new Evidence("api/package.json", "express app", "node", EvidenceTiers.OwnManifest);
        DetectedValue<string> Str(string value) => DetectedValue<string>.Detected(value, 0.95, evidence);
        DetectedValue<string> NotHere() => DetectedValue<string>.NotApplicable("not used in this test");
        return new DeployableUnit(
            "api",
            UnitRole.Server,
            Str("express"),
            DetectedValue<string>.Defaulted("20", "current LTS"),
            new DetectedBuild(
                DetectedValue<Builder>.Detected(Builder.Nixpacks, 0.95, evidence),
                Str("api"),
                Str("api"),
                NotHere(),
                NotHere(),
                NotHere(),
                NotHere()),
            new DetectedRun(
                Str("node server.js"),
                DetectedValue<int>.Detected(3000, 0.9, evidence),
                ReleaseHealthGateTests.Declared("/healthz"),
                Str("npx prisma migrate deploy")),
            0.95,
            "api/package.json");
    }
}
