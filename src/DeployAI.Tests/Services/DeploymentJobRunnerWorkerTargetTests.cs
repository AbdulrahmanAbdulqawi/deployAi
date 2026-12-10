using DeployAI.Api.Services;
using DeployAI.Api.Services.AppModel;
using DeployAI.Api.Services.Detection;
using DeployAI.Core.AppSpec;
using DeployAI.Core.Deployments;
using DeployAI.Core.Deployments.Generation;
using DeployAI.Core.Detection;
using DeployAI.Core.Providers;
using DeployAI.Data.Entities;
using DeployAI.Tests.Services.AppModel;
using Microsoft.EntityFrameworkCore;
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

    // ---- Plan item 3.35: a worker on a Dockerfile-built server builds its own stage of that Dockerfile. ----

    private const string WorkerName = "jobs";
    private const string WorkerCommand = "node worker.js";
    private static readonly string Stage = DockerfileProcessStages.StageName(WorkerName);

    /// <summary>A server whose Dockerfile build DeployAt recorded: context api, file /Dockerfile.</summary>
    private const string RecordedDockerfileServer =
        """{"role":"server","framework":"dotnet","rootDirectory":"api","buildContextDirectory":"/api","dockerfilePath":"/Dockerfile","ExposedPort":"8080"}""";

    /// <summary>A server whose own Dockerfile the scan found: api/Dockerfile, no recorded context.</summary>
    private const string ScanChosenDockerfileServer =
        """{"role":"server","framework":"node","rootDirectory":"api","dockerfilePath":"api/Dockerfile"}""";

    /// <summary>A server Nixpacks builds: no Dockerfile anywhere in its config.</summary>
    private const string NixpacksServer =
        """{"role":"server","framework":"node","rootDirectory":"api","startCommand":"node server.js"}""";

    private const string AppDockerfileBody =
        "FROM node:20 AS build\nWORKDIR /app\nCOPY . .\nFROM node:20-slim\nCOPY --from=build /app /app\nCMD [\"node\",\"server.js\"]\n";

    private static string MarkedDockerfile(bool withStage)
    {
        var file = GeneratedDockerfile.Marker + "\n" + AppDockerfileBody;
        return withStage
            ? DockerfileProcessStages.Apply(file, [new DockerfileProcessStages.ProcessStage(WorkerName, WorkerCommand)])
            : file;
    }

    [Fact]
    public async Task OnCoolify46_AWorkerOfADockerfileServerBuildsItsOwnStageAndDeploys()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished") { InstanceVersion = "4.6.0" };
        await using var harness = await Harness.CreateAsync(coolify, WorkerConfig, withService: true);
        await ArrangeServerAsync(harness, RecordedDockerfileServer);
        DockerfileAt(harness, "api/Dockerfile", MarkedDockerfile(withStage: true));

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        var sync = DeploymentJobRunnerBuildConfigSyncTests.LastBuildConfigBeforeDeploy(coolify);
        Assert.Equal("dockerfile", sync.GetProperty("build_pack").GetString());
        Assert.Equal("/Dockerfile", sync.GetProperty("dockerfile_location").GetString());
        Assert.Equal("/api", sync.GetProperty("base_directory").GetString());

        var patch = Assert.Single(coolify.DockerfileTargetPatches);
        Assert.Contains($"\"{Stage}\"", patch.Body, StringComparison.Ordinal);
        var deploy = coolify.IndexOf(r => r.Method == HttpMethod.Post && r.Path.EndsWith("/deploy"));
        Assert.True(coolify.IndexOf(r => ReferenceEquals(r, patch)) < deploy, coolify.Describe());

        var log = await harness.LogLinesAsync();
        Assert.Contains($"This worker builds the {Stage} stage of api/Dockerfile.", log);
        Assert.Equal(DeploymentStatuses.Success, await StatusAsync(harness));
        harness.WorkerStagePullRequests.VerifyNoOtherCalls();
    }

    /// <summary>
    /// Review of 3.35: a server whose own Dockerfile the scan chose records its path from the repository
    /// root and no context. Sent raw beside the server's root, Coolify looked for /api/api/Dockerfile. The
    /// worker builds where detection says the unit builds -- the same answer the server's own sync sends.
    /// </summary>
    [Fact]
    public async Task AScanChosenUserDockerfileWithTheStage_BuildsFromTheDetectedContext_NotTheServersRawPath()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished") { InstanceVersion = "4.6.0" };
        await using var harness = await Harness.CreateAsync(coolify, WorkerConfig, withService: true);
        await ArrangeServerAsync(harness, ScanChosenDockerfileServer);
        harness.Detection
            .Setup(d => d.DetectForTargetAsync(It.IsAny<Project>(), It.IsAny<DeployTarget>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TargetDetection(null, null, UserDockerfileUnitAtRoot(), null, false));
        var withStage = DockerfileProcessStages.Apply(
            AppDockerfileBody, [new DockerfileProcessStages.ProcessStage(WorkerName, WorkerCommand)]);
        DockerfileAt(harness, "api/Dockerfile", withStage);

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        var sync = DeploymentJobRunnerBuildConfigSyncTests.LastBuildConfigBeforeDeploy(coolify);
        Assert.Equal("dockerfile", sync.GetProperty("build_pack").GetString());
        Assert.Equal("/", sync.GetProperty("base_directory").GetString());
        Assert.Equal("/api/Dockerfile", sync.GetProperty("dockerfile_location").GetString());
        var patch = Assert.Single(coolify.DockerfileTargetPatches);
        Assert.Contains($"\"{Stage}\"", patch.Body, StringComparison.Ordinal);
        Assert.NotEqual(-1, coolify.IndexOf(r => r.Method == HttpMethod.Post && r.Path.EndsWith("/deploy")));
        Assert.Contains($"This worker builds the {Stage} stage of api/Dockerfile.", await harness.LogLinesAsync());
        harness.WorkerStagePullRequests.VerifyNoOtherCalls();
    }

    /// <summary>
    /// "Jobs" and "jobs" slug alike, so the file names the second one's stage with -2. Built from the
    /// bare name, the worker "jobs" would have run "Jobs"'s command.
    /// </summary>
    [Fact]
    public async Task AWorkerWhoseNameSlugsLikeAnothers_BuildsTheNumberedStageTheFileGaveIt()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished") { InstanceVersion = "4.6.0" };
        await using var harness = await Harness.CreateAsync(coolify, WorkerConfig, withService: true);
        await ArrangeServerAsync(harness, RecordedDockerfileServer);
        var project = await harness.Db.Projects.SingleAsync();
        harness.Db.Services.Add(new Service
        {
            Id = Guid.NewGuid(),
            ProjectId = project.Id,
            Name = "Jobs",
            Kind = "worker",
            UnitPath = "api",
            StartCommand = "node other.js",
            Origin = Service.Origins.Target,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        });
        await harness.Db.SaveChangesAsync();
        harness.Db.ChangeTracker.Clear();
        var file = DockerfileProcessStages.Apply(
            GeneratedDockerfile.Marker + "\n" + AppDockerfileBody,
            [new DockerfileProcessStages.ProcessStage("Jobs", "node other.js"), new DockerfileProcessStages.ProcessStage(WorkerName, WorkerCommand)]);
        DockerfileAt(harness, "api/Dockerfile", file);

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        var patch = Assert.Single(coolify.DockerfileTargetPatches);
        Assert.Contains("\"deployat-worker-jobs-2\"", patch.Body, StringComparison.Ordinal);
        Assert.Equal(DeploymentStatuses.Success, await StatusAsync(harness));
    }

    [Fact]
    public async Task OnCoolify45_AWorkerOfADockerfileServerIsNotDeployed_AndTheLogNamesV46()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished") { InstanceVersion = "4.5.0" };
        await using var harness = await Harness.CreateAsync(coolify, WorkerConfig, withService: true);
        await ArrangeServerAsync(harness, RecordedDockerfileServer);
        DockerfileAt(harness, "api/Dockerfile", MarkedDockerfile(withStage: true));

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        // Building it without the target would run a second web server.
        Assert.Equal(-1, coolify.IndexOf(r => r.Method == HttpMethod.Post && r.Path.EndsWith("/deploy")));
        Assert.Empty(coolify.DockerfileTargetPatches);
        Assert.Equal(DeploymentStatuses.Failed, await StatusAsync(harness));
        Assert.Contains(await harness.LogLinesAsync(), l => l.Contains("v4.6", StringComparison.Ordinal));
    }

    /// <summary>
    /// Plan item 4.30 (owner decision D-C): a worker waiting on the pull request that adds its stage is
    /// waiting on the user, not failed. It ended as Failed before, so every deploy of an app with such a
    /// worker read as <c>partial</c>: a red deployment for a merge the user had only been told about in a
    /// log line.
    /// </summary>
    [Fact]
    public async Task AUserDockerfileWithoutTheStage_GetsAPullRequestAndTheWorkerWaitsForYou()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished") { InstanceVersion = "4.6.0" };
        await using var harness = await Harness.CreateAsync(coolify, WorkerConfig, withService: true);
        await ArrangeServerAsync(harness, ScanChosenDockerfileServer);
        DockerfileAt(harness, "api/Dockerfile", AppDockerfileBody);
        harness.WorkerStagePullRequests
            .Setup(p => p.EnsureAsync(
                It.IsAny<string>(), "tester", "demo", "main", "api/Dockerfile",
                It.IsAny<IReadOnlyList<DockerfileProcessStages.ProcessStage>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkerStagePullRequestResult(
                WorkerStagePullRequestStatus.Opened, 42, "https://github.com/tester/demo/pull/42", null));

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        harness.WorkerStagePullRequests.Verify(p => p.EnsureAsync(
            It.IsAny<string>(), "tester", "demo", "main", "api/Dockerfile",
            It.Is<IReadOnlyList<DockerfileProcessStages.ProcessStage>>(s =>
                s.Count == 1 && s[0].ServiceName == WorkerName && s[0].Command == WorkerCommand),
            It.IsAny<CancellationToken>()), Times.Once);
        Assert.Equal(-1, coolify.IndexOf(r => r.Method == HttpMethod.Post && r.Path.EndsWith("/deploy")));
        Assert.Empty(coolify.DockerfileTargetPatches);
        const string expected =
            $"The worker '{WorkerName}' waits on pull request #42 (https://github.com/tester/demo/pull/42), which adds its build stage to your Dockerfile. Merge it and redeploy.";
        Assert.Contains(expected, await harness.LogLinesAsync());

        harness.Db.ChangeTracker.Clear();
        var row = await harness.Db.DeploymentTargets.SingleAsync(t => t.Id == harness.DeploymentTargetId);
        Assert.Equal(DeploymentStatuses.WaitingForYou, row.Status);
        Assert.Equal("https://github.com/tester/demo/pull/42", row.ActionUrl);
        Assert.NotNull(row.CompletedAt);
        Assert.Null(row.FailureAnalysisJson);
    }

    /// <summary>
    /// D-C through the run: the server of the same deployment went live and the worker waits on its pull
    /// request. Before 4.30 that deployment was <c>partial</c>; it is a success with one thing waiting.
    /// </summary>
    [Fact]
    public async Task AWorkerWaitingOnItsPullRequest_DoesNotMakeTheDeploymentPartial()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished") { InstanceVersion = "4.6.0" };
        await using var harness = await Harness.CreateAsync(coolify, WorkerConfig, withService: true);
        await ArrangeServerAsync(harness, ScanChosenDockerfileServer);
        DockerfileAt(harness, "api/Dockerfile", AppDockerfileBody);
        harness.WorkerStagePullRequests
            .Setup(p => p.EnsureAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<IReadOnlyList<DockerfileProcessStages.ProcessStage>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkerStagePullRequestResult(
                WorkerStagePullRequestStatus.AlreadyOpen, 42, "https://github.com/tester/demo/pull/42", null));
        var deploymentId = await AddFinishedServerRowAsync(harness);

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        harness.Db.ChangeTracker.Clear();
        var deployment = await harness.Db.Deployments.SingleAsync(d => d.Id == deploymentId);
        Assert.Equal(DeploymentStatuses.Success, deployment.Status);
    }

    [Theory]
    [InlineData(WorkerStagePullRequestStatus.AlreadyOpen, "still waits on pull request #42 (https://github.com/tester/demo/pull/42)")]
    [InlineData(WorkerStagePullRequestStatus.Updated, "waits on pull request #42 (https://github.com/tester/demo/pull/42), updated now")]
    public async Task EveryPullRequestTheWorkerWaitsOn_GetsItsOwnLine_AndWaitsForYouWithTheLink(WorkerStagePullRequestStatus status, string expected)
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished") { InstanceVersion = "4.6.0" };
        await using var harness = await Harness.CreateAsync(coolify, WorkerConfig, withService: true);
        await ArrangeServerAsync(harness, ScanChosenDockerfileServer);
        DockerfileAt(harness, "api/Dockerfile", AppDockerfileBody);
        harness.WorkerStagePullRequests
            .Setup(p => p.EnsureAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<IReadOnlyList<DockerfileProcessStages.ProcessStage>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkerStagePullRequestResult(status, 42, "https://github.com/tester/demo/pull/42", null));

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        Assert.Equal(-1, coolify.IndexOf(r => r.Method == HttpMethod.Post && r.Path.EndsWith("/deploy")));
        Assert.Contains(await harness.LogLinesAsync(), l => l.Contains(expected, StringComparison.Ordinal));
        harness.Db.ChangeTracker.Clear();
        var row = await harness.Db.DeploymentTargets.SingleAsync(t => t.Id == harness.DeploymentTargetId);
        Assert.Equal(DeploymentStatuses.WaitingForYou, row.Status);
        Assert.Equal("https://github.com/tester/demo/pull/42", row.ActionUrl);
    }

    /// <summary>
    /// What leaves no pull request to merge stays a failure: a base branch that already has the stage the
    /// built commit lacks, and a pull request DeployAt could not open.
    /// </summary>
    [Theory]
    [InlineData(WorkerStagePullRequestStatus.AlreadyHasStages, "Your Dockerfile on main already has the build stage for the worker 'jobs', but the commit this deploy builds does not")]
    [InlineData(WorkerStagePullRequestStatus.CouldNot, "could not offer one as a pull request (the branch is protected)")]
    public async Task APullRequestOutcomeWithNothingToMerge_GetsItsOwnLine_AndTheWorkerIsNotDeployed(WorkerStagePullRequestStatus status, string expected)
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished") { InstanceVersion = "4.6.0" };
        await using var harness = await Harness.CreateAsync(coolify, WorkerConfig, withService: true);
        await ArrangeServerAsync(harness, ScanChosenDockerfileServer);
        DockerfileAt(harness, "api/Dockerfile", AppDockerfileBody);
        var couldNot = status == WorkerStagePullRequestStatus.CouldNot;
        harness.WorkerStagePullRequests
            .Setup(p => p.EnsureAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<IReadOnlyList<DockerfileProcessStages.ProcessStage>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WorkerStagePullRequestResult(
                status,
                couldNot ? null : 42,
                couldNot ? null : "https://github.com/tester/demo/pull/42",
                couldNot ? "the branch is protected" : null));

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        Assert.Equal(-1, coolify.IndexOf(r => r.Method == HttpMethod.Post && r.Path.EndsWith("/deploy")));
        Assert.Equal(DeploymentStatuses.Failed, await StatusAsync(harness));
        Assert.Contains(await harness.LogLinesAsync(), l => l.Contains(expected, StringComparison.Ordinal));
    }

    [Fact]
    public async Task AServerDockerfileThatCannotBeRead_IsACouldNotLine_AndNoDeploy()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished") { InstanceVersion = "4.6.0" };
        await using var harness = await Harness.CreateAsync(coolify, WorkerConfig, withService: true);
        await ArrangeServerAsync(harness, RecordedDockerfileServer);
        harness.GitHub
            .Setup(g => g.GetFileContentAsync(It.IsAny<string>(), "tester", "demo", "api/Dockerfile", "abc123", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("rate limited"));

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        Assert.Equal(-1, coolify.IndexOf(r => r.Method == HttpMethod.Post && r.Path.EndsWith("/deploy")));
        Assert.Equal(DeploymentStatuses.Failed, await StatusAsync(harness));
        Assert.Contains(await harness.LogLinesAsync(), l => l.StartsWith(
            $"DeployAt could not read api/Dockerfile at this commit to find the build stage of the worker '{WorkerName}' (HttpRequestException)",
            StringComparison.Ordinal));
        harness.WorkerStagePullRequests.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task AServerDockerfileAbsentAtThisCommit_IsItsOwnLine_AndNoDeploy()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished") { InstanceVersion = "4.6.0" };
        await using var harness = await Harness.CreateAsync(coolify, WorkerConfig, withService: true);
        await ArrangeServerAsync(harness, RecordedDockerfileServer);
        harness.GitHub
            .Setup(g => g.GetFileContentAsync(It.IsAny<string>(), "tester", "demo", "api/Dockerfile", "abc123", It.IsAny<CancellationToken>()))
            .ReturnsAsync((string?)null);

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        Assert.Equal(-1, coolify.IndexOf(r => r.Method == HttpMethod.Post && r.Path.EndsWith("/deploy")));
        Assert.Equal(DeploymentStatuses.Failed, await StatusAsync(harness));
        Assert.Contains(
            $"The server builds api/Dockerfile, which is not in the repository at this commit, so the worker '{WorkerName}' has no stage to build and was not deployed; the next deploy retries.",
            await harness.LogLinesAsync());
    }

    [Fact]
    public async Task DeployAtsDockerfileWithoutTheStage_IsACouldNotLine_AndNoDeploy()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished") { InstanceVersion = "4.6.0" };
        await using var harness = await Harness.CreateAsync(coolify, WorkerConfig, withService: true);
        await ArrangeServerAsync(harness, RecordedDockerfileServer);
        DockerfileAt(harness, "api/Dockerfile", MarkedDockerfile(withStage: false));

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        Assert.Equal(-1, coolify.IndexOf(r => r.Method == HttpMethod.Post && r.Path.EndsWith("/deploy")));
        Assert.Equal(DeploymentStatuses.Failed, await StatusAsync(harness));
        Assert.Contains(
            $"DeployAt's Dockerfile has no stage for the worker '{WorkerName}' at this commit (the server's Dockerfile step did not write it), so the worker was not deployed; the next deploy retries.",
            await harness.LogLinesAsync());
        harness.WorkerStagePullRequests.VerifyNoOtherCalls();
    }

    /// <summary>
    /// Plan item 4.11 (owner decision D-D): a stage the user wrote under the worker's stage name is
    /// theirs. Before, HasStage called it present and the worker was deployed from it -- a stage that
    /// may run something other than the worker's command. It is left alone and the worker is skipped,
    /// which leaves the deployment's status to the targets that ran.
    /// </summary>
    [Fact]
    public async Task AUserDockerfileWithItsOwnStageOfTheWorkersName_SkipsTheWorker_AndSaysWhy()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished") { InstanceVersion = "4.6.0" };
        await using var harness = await Harness.CreateAsync(coolify, WorkerConfig, withService: true);
        await ArrangeServerAsync(harness, RecordedDockerfileServer, workerName: "mailer");
        DockerfileAt(harness, "api/Dockerfile",
            "FROM node:20 AS base\nWORKDIR /app\nCOPY . .\n\nFROM base AS deployat-worker-mailer\nCMD [\"node\", \"something-else.js\"]\n\nFROM base\nCMD [\"node\", \"server.js\"]\n");

        // The server of the same deployment, already finished: the worker's skip must not make it partial.
        harness.Db.ChangeTracker.Clear();
        var workerRow = await harness.Db.DeploymentTargets.SingleAsync(t => t.Id == harness.DeploymentTargetId);
        var serverTarget = await harness.Db.DeployTargets.SingleAsync(t => t.ProviderProjectId == "server-uuid");
        harness.Db.DeploymentTargets.Add(new DeploymentTarget
        {
            Id = Guid.NewGuid(),
            DeploymentId = workerRow.DeploymentId,
            DeployTargetId = serverTarget.Id,
            ProviderName = ProviderNameValues.Coolify,
            Status = DeploymentStatuses.Success,
            StartedAt = DateTimeOffset.UtcNow,
            CompletedAt = DateTimeOffset.UtcNow
        });
        await harness.Db.SaveChangesAsync();
        harness.Db.ChangeTracker.Clear();

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        const string expected =
            "Your Dockerfile already has its own stage named 'deployat-worker-mailer', so DeployAt left it as it is and did not deploy the worker 'mailer': "
            + "building that stage might run something other than the worker's command. Rename or remove that stage to let DeployAt add the worker's own, then redeploy.";
        Assert.Empty(coolify.DockerfileTargetPatches);
        Assert.Equal(-1, coolify.IndexOf(r => r.Method == HttpMethod.Post && r.Path.EndsWith("/deploy")));
        Assert.Contains(expected, await harness.LogLinesAsync());

        harness.Db.ChangeTracker.Clear();
        var row = await harness.Db.DeploymentTargets.SingleAsync(t => t.Id == harness.DeploymentTargetId);
        Assert.Equal(DeploymentStatuses.Skipped, row.Status);
        Assert.NotNull(row.CompletedAt);
        Assert.Equal(ServiceReleaseStageValues.Skipped, row.Stage);
        Assert.Equal(expected, row.SkipReason);
        var deployment = await harness.Db.Deployments.SingleAsync(d => d.Id == workerRow.DeploymentId);
        Assert.Equal(DeploymentStatuses.Success, deployment.Status);
        harness.WorkerStagePullRequests.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ADeployAtMarkedDockerfileWithAHandWrittenStageOutsideItsSection_SkipsTheWorker()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished") { InstanceVersion = "4.6.0" };
        await using var harness = await Harness.CreateAsync(coolify, WorkerConfig, withService: true);
        await ArrangeServerAsync(harness, RecordedDockerfileServer, workerName: "mailer");
        // Review of 4.11: the marker makes the file DeployAt's, but this stage sits outside its section.
        DockerfileAt(harness, "api/Dockerfile",
            GeneratedDockerfile.Marker + "\n" + AppDockerfileBody
            + "\nFROM node:20-slim AS deployat-worker-mailer\nCMD [\"node\", \"something-else.js\"]\n");

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        Assert.Empty(coolify.DockerfileTargetPatches);
        harness.Db.ChangeTracker.Clear();
        var row = await harness.Db.DeploymentTargets.SingleAsync(t => t.Id == harness.DeploymentTargetId);
        Assert.Equal(DeploymentStatuses.Skipped, row.Status);
        Assert.Contains("already has its own stage named 'deployat-worker-mailer'", row.SkipReason);
    }

    [Fact]
    public async Task AWorkerOfANixpacksServer_KeepsItsStartCommandAndGetsNoDockerfileTarget()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished") { InstanceVersion = "4.6.0" };
        await using var harness = await Harness.CreateAsync(coolify, WorkerConfig, withService: true);
        await ArrangeServerAsync(harness, NixpacksServer);

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        var sync = DeploymentJobRunnerBuildConfigSyncTests.LastBuildConfigBeforeDeploy(coolify);
        Assert.Equal(WorkerCommand, sync.GetProperty("start_command").GetString());
        Assert.NotEqual("dockerfile", sync.GetProperty("build_pack").GetString());
        Assert.Empty(coolify.DockerfileTargetPatches);
        Assert.Equal(DeploymentStatuses.Success, await StatusAsync(harness));
    }

    [Fact]
    public async Task TheServersOwnDeploy_NeverSendsADockerfileTarget()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished") { InstanceVersion = "4.6.0" };
        await using var harness = await Harness.CreateAsync(coolify, RecordedDockerfileServer, withService: true);

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        DeploymentJobRunnerBuildConfigSyncTests.LastBuildConfigBeforeDeploy(coolify);
        Assert.Empty(coolify.DockerfileTargetPatches);
    }

    /// <summary>
    /// Turns the harness's one target into the worker '<c>jobs</c>' on unit <c>api</c>, and adds the
    /// server it was copied from: a Coolify server-role target whose service has the same unit.
    /// </summary>
    private static async Task ArrangeServerAsync(Harness harness, string serverConfig, string workerName = WorkerName)
    {
        var db = harness.Db;
        db.ChangeTracker.Clear();
        var worker = await db.DeployTargets.SingleAsync();
        var workerService = await db.Services.SingleAsync(s => s.Id == worker.ServiceId);
        workerService.Name = workerName;
        workerService.Kind = "worker";
        workerService.UnitPath = "api";
        workerService.StartCommand = WorkerCommand;
        workerService.Origin = Service.Origins.Target;

        var serverService = new Service
        {
            Id = Guid.NewGuid(),
            ProjectId = worker.ProjectId,
            Name = "api",
            Kind = "web",
            UnitPath = "api",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        db.Services.Add(serverService);
        db.DeployTargets.Add(new DeployTarget
        {
            Id = Guid.NewGuid(),
            ProjectId = worker.ProjectId,
            ProviderName = ProviderNameValues.Coolify,
            CredentialId = worker.CredentialId,
            ProviderProjectId = "server-uuid",
            ConfigJson = serverConfig,
            ServiceId = serverService.Id,
            CreatedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
    }

    /// <summary>The file GitHub returns at the commit the deployment is pinned to.</summary>
    private static void DockerfileAt(Harness harness, string path, string content) =>
        harness.GitHub
            .Setup(g => g.GetFileContentAsync(It.IsAny<string>(), "tester", "demo", path, "abc123", It.IsAny<CancellationToken>()))
            .ReturnsAsync(content);

    /// <summary>Adds the server's row to the worker's deployment, already live; returns the deployment id.</summary>
    private static async Task<Guid> AddFinishedServerRowAsync(Harness harness)
    {
        harness.Db.ChangeTracker.Clear();
        var workerRow = await harness.Db.DeploymentTargets.SingleAsync(t => t.Id == harness.DeploymentTargetId);
        var serverTarget = await harness.Db.DeployTargets.SingleAsync(t => t.ProviderProjectId == "server-uuid");
        harness.Db.DeploymentTargets.Add(new DeploymentTarget
        {
            Id = Guid.NewGuid(),
            DeploymentId = workerRow.DeploymentId,
            DeployTargetId = serverTarget.Id,
            ProviderName = ProviderNameValues.Coolify,
            Status = DeploymentStatuses.Success,
            StartedAt = DateTimeOffset.UtcNow,
            CompletedAt = DateTimeOffset.UtcNow
        });
        await harness.Db.SaveChangesAsync();
        harness.Db.ChangeTracker.Clear();
        return workerRow.DeploymentId;
    }

    private static async Task<string> StatusAsync(Harness harness)
    {
        harness.Db.ChangeTracker.Clear();
        return (await harness.Db.DeploymentTargets.SingleAsync(t => t.Id == harness.DeploymentTargetId)).Status;
    }

    /// <summary>The shared unit on the user's api/Dockerfile, which needs the repository root as its context.</summary>
    private static DeployableUnit UserDockerfileUnitAtRoot()
    {
        var evidence = new Evidence("api/Dockerfile", "its COPY lines need the root", "test", EvidenceTiers.OwnManifest);
        DetectedValue<string> Str(string value) => DetectedValue<string>.Detected(value, 0.95, evidence);
        DetectedValue<string> NotHere() => DetectedValue<string>.NotApplicable("a Dockerfile build");
        return new DeployableUnit(
            "api",
            UnitRole.Server,
            Str("node"),
            DetectedValue<string>.Defaulted("20", "current LTS"),
            new DetectedBuild(
                DetectedValue<Builder>.Detected(Builder.UserDockerfile, 0.95, evidence),
                Str(""),
                Str("api"),
                NotHere(),
                NotHere(),
                NotHere(),
                Str("api/Dockerfile")),
            new DetectedRun(NotHere(), DetectedValue<int>.NotApplicable("no EXPOSE"), DetectedValue<string>.Defaulted("/", "root")),
            0.95,
            "api/package.json");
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
