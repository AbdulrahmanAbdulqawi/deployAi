using DeployAI.Core.Deployments;
using DeployAI.Core.Providers;
using DeployAI.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Moq;
using FakeCoolify = DeployAI.Tests.Services.DeploymentJobRunnerCommitPinTests.FakeCoolify;
using Harness = DeployAI.Tests.Services.DeploymentJobRunnerBuildConfigSyncTests.Harness;

namespace DeployAI.Tests.Services;

/// <summary>
/// Plan item 4.36 (doc 14 DD-14, second half): a Coolify deploy whose commit, settings and environment
/// are the live release's is a no-op -- Coolify is not asked to build, the run ends skipped with the
/// reason, and the ledger records it. Every case where the comparison cannot be made, or the user asked
/// for the build (a rollback, "Deploy anyway"), still deploys.
/// </summary>
public class DeploymentJobRunnerUnchangedReleaseTests
{
    private const string NodeServerOn3000 =
        """{"role":"server","framework":"node","rootDirectory":"api","ExposedPort":"3000"}""";

    private const string UnchangedLine =
        "Nothing changed since the live release abc123: same commit, settings and environment, so DeployAt did not rebuild.";

    private sealed class Env
    {
        public Dictionary<string, string> Values { get; } = new(StringComparer.Ordinal);
        public Mock<IProviderManagement> Management { get; } = new();

        public Env(Harness harness)
        {
            Management.SetupGet(m => m.ProviderName).Returns(ProviderNameValues.Coolify);
            Management
                .Setup(m => m.ListEnvVarsAsync(It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns(() => Task.FromResult<IReadOnlyList<ProviderEnvVar>>(Values
                    .Select(v => new ProviderEnvVar(v.Key, v.Key, v.Value, ProviderEnvVarTypes.Plain, [], false))
                    .ToList()));
            Management
                .Setup(m => m.UpsertEnvVarAsync(It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<UpsertProviderEnvVarRequest>(), It.IsAny<CancellationToken>()))
                .Returns((ProviderCredentials _, string _, UpsertProviderEnvVarRequest r, CancellationToken _) =>
                    Task.FromResult(new ProviderEnvVar(r.Key, r.Key, r.Value, r.Type, r.Targets, false)));
            harness.Management.Setup(f => f.GetManagement(It.IsAny<string>())).Returns(Management.Object);
        }
    }

    private static int DeployRequests(FakeCoolify coolify) =>
        coolify.Requests.Count(r => r.Method == HttpMethod.Post && r.Path.EndsWith("/deploy", StringComparison.Ordinal));

    /// <summary>Runs the harness's own deployment so it goes live, and returns its release id.</summary>
    private static async Task<Guid> GoLiveAsync(Harness harness)
    {
        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);
        harness.Db.ChangeTracker.Clear();
        var live = await harness.Db.DeploymentTargets.SingleAsync(t => t.Id == harness.DeploymentTargetId);
        Assert.Equal(ServiceReleaseStageValues.Live, live.Stage);
        Assert.NotNull(live.SettingsHash);
        Assert.NotNull(live.EnvHash);
        return live.Id;
    }

    /// <summary>A second deployment of the same deploy target, queued and not yet run.</summary>
    private static async Task<Guid> QueueNextAsync(
        Harness harness,
        string commitSha = "abc123",
        string triggeredBy = DeploymentTriggeredByValues.User,
        bool preflightOverride = false)
    {
        harness.Db.ChangeTracker.Clear();
        var deployTarget = await harness.Db.DeployTargets.SingleAsync();
        var deployment = new Deployment
        {
            Id = Guid.NewGuid(),
            ProjectId = deployTarget.ProjectId,
            Branch = "main",
            GitCommitSha = commitSha,
            TriggeredBy = triggeredBy,
            PreflightOverride = preflightOverride,
            CreatedAt = DateTimeOffset.UtcNow
        };
        var run = new DeploymentTarget
        {
            Id = Guid.NewGuid(),
            DeploymentId = deployment.Id,
            DeployTargetId = deployTarget.Id,
            ProviderName = ProviderNameValues.Coolify
        };
        harness.Db.AddRange(deployment, run);
        await harness.Db.SaveChangesAsync();
        harness.Db.ChangeTracker.Clear();
        return run.Id;
    }

    private static async Task<IReadOnlyList<string>> LogOfAsync(Harness harness, Guid runId)
    {
        harness.Db.ChangeTracker.Clear();
        return await harness.Db.DeploymentLogs
            .Where(l => l.DeploymentTargetId == runId)
            .OrderBy(l => l.Sequence)
            .Select(l => l.Line)
            .ToListAsync();
    }

    [Fact]
    public async Task ADeployWithTheLiveReleasesCommitSettingsAndEnvironment_DoesNotBuild_AndIsSkippedWithTheReason()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(coolify, NodeServerOn3000);
        var env = new Env(harness);
        env.Values["FEATURE_X"] = "on";
        var live = await GoLiveAsync(harness);
        var deploysBefore = DeployRequests(coolify);
        var next = await QueueNextAsync(harness);

        await harness.Runner.RunAsync(next, CancellationToken.None);

        Assert.Equal(deploysBefore, DeployRequests(coolify));
        harness.Db.ChangeTracker.Clear();
        var run = await harness.Db.DeploymentTargets.Include(t => t.Deployment).SingleAsync(t => t.Id == next);
        Assert.Equal(DeploymentStatuses.Skipped, run.Status);
        Assert.Equal(ServiceReleaseStageValues.Skipped, run.Stage);
        Assert.StartsWith(UnchangedLine, run.SkipReason);
        Assert.Equal(DeploymentStatuses.Skipped, run.Deployment.Status);
        Assert.Contains(await LogOfAsync(harness, next), l => l.StartsWith(UnchangedLine, StringComparison.Ordinal));
        // Production still points at the release that is serving.
        Assert.Equal(live, (await harness.Db.DeployTargets.SingleAsync()).CurrentReleaseId);
        Assert.Equal(ServiceReleaseStageValues.Live,
            (await harness.Db.DeploymentTargets.SingleAsync(t => t.Id == live)).Stage);
    }

    /// <summary>
    /// The notes test app (2026-12-15): the redeploy corrected the site's saved proxy port from 80 to 3000,
    /// then skipped the release as unchanged. A container keeps the labels it started with, so only a rebuild
    /// puts the corrected port in front of visitors, and the site kept answering 502.
    /// </summary>
    /// <summary>
    /// The Go test app's crash-looping release was recorded live (its first check came too early), and the
    /// next Publish was then skipped as unchanged, leaving it crash-looping with no way to deploy it again
    /// short of Restart (2026-12-15). An unchanged release whose app is not running is not what is serving.
    /// </summary>
    [Fact]
    public async Task AnUnchangedReleaseWhoseAppIsNotRunning_StillBuilds_AndSaysWhy()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(coolify, NodeServerOn3000);
        harness.Runner.ContainerSettleDelay = TimeSpan.Zero;
        var env = new Env(harness);
        env.Values["FEATURE_X"] = "on";
        await GoLiveAsync(harness);
        var deploysBefore = DeployRequests(coolify);
        coolify.ApplicationExtraJson = """ "status":"restarting:unknown","restart_count":6,"last_restart_type":"crash","restart_limit_reached":false """;
        var next = await QueueNextAsync(harness);

        await harness.Runner.RunAsync(next, CancellationToken.None);

        Assert.Equal(deploysBefore + 1, DeployRequests(coolify));
        var log = await LogOfAsync(harness, next);
        Assert.DoesNotContain(log, l => l.StartsWith(UnchangedLine, StringComparison.Ordinal));
        Assert.Contains(log, l => l.Contains("is not running", StringComparison.Ordinal) && l.Contains("restarting:unknown", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnUnchangedReleaseWhoseProxyPortWasJustCorrected_StillBuilds()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(coolify, NodeServerOn3000);
        var env = new Env(harness);
        env.Values["FEATURE_X"] = "on";
        await GoLiveAsync(harness);
        var deploysBefore = DeployRequests(coolify);
        var stale = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(
            "traefik.enable=true\ntraefik.http.services.http-0-app.loadbalancer.server.port=80"));
        coolify.ApplicationExtraJson = $"\"ports_exposes\":\"3000\",\"custom_labels\":\"{stale}\"";
        var next = await QueueNextAsync(harness);

        await harness.Runner.RunAsync(next, CancellationToken.None);

        Assert.Equal(deploysBefore + 1, DeployRequests(coolify));
        Assert.DoesNotContain(await LogOfAsync(harness, next), l => l.StartsWith(UnchangedLine, StringComparison.Ordinal));
    }

    [Fact]
    public async Task ADifferentCommit_Builds()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(coolify, NodeServerOn3000);
        var env = new Env(harness);
        env.Values["FEATURE_X"] = "on";
        await GoLiveAsync(harness);
        var deploysBefore = DeployRequests(coolify);
        var next = await QueueNextAsync(harness, commitSha: "def456");

        await harness.Runner.RunAsync(next, CancellationToken.None);

        Assert.Equal(deploysBefore + 1, DeployRequests(coolify));
        harness.Db.ChangeTracker.Clear();
        Assert.Equal(DeploymentStatuses.Success, (await harness.Db.DeploymentTargets.SingleAsync(t => t.Id == next)).Status);
    }

    [Fact]
    public async Task AChangedEnvironment_Builds()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(coolify, NodeServerOn3000);
        var env = new Env(harness);
        env.Values["FEATURE_X"] = "on";
        await GoLiveAsync(harness);
        env.Values["FEATURE_X"] = "off";
        var deploysBefore = DeployRequests(coolify);
        var next = await QueueNextAsync(harness);

        await harness.Runner.RunAsync(next, CancellationToken.None);

        Assert.Equal(deploysBefore + 1, DeployRequests(coolify));
    }

    [Fact]
    public async Task ChangedSettings_Build()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(coolify, NodeServerOn3000);
        var env = new Env(harness);
        env.Values["FEATURE_X"] = "on";
        var live = await GoLiveAsync(harness);
        await harness.Db.DeploymentTargets.Where(t => t.Id == live)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.SettingsHash, "sha256:something-else"));
        var deploysBefore = DeployRequests(coolify);
        var next = await QueueNextAsync(harness);

        await harness.Runner.RunAsync(next, CancellationToken.None);

        Assert.Equal(deploysBefore + 1, DeployRequests(coolify));
    }

    [Fact]
    public async Task ALiveReleaseWhoseEnvironmentWasNeverRead_IsCouldNotCompare_AndBuilds()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(coolify, NodeServerOn3000);
        var env = new Env(harness);
        env.Values["FEATURE_X"] = "on";
        var live = await GoLiveAsync(harness);
        await harness.Db.DeploymentTargets.Where(t => t.Id == live)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.EnvHash, (string?)null));
        var deploysBefore = DeployRequests(coolify);
        var next = await QueueNextAsync(harness);

        await harness.Runner.RunAsync(next, CancellationToken.None);

        Assert.Equal(deploysBefore + 1, DeployRequests(coolify));
    }

    [Fact]
    public async Task AnEnvironmentThatCannotBeReadNow_IsCouldNotCompare_AndBuilds()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(coolify, NodeServerOn3000);
        var env = new Env(harness);
        env.Values["FEATURE_X"] = "on";
        await GoLiveAsync(harness);
        env.Management
            .Setup(m => m.ListEnvVarsAsync(It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Coolify said 500"));
        var deploysBefore = DeployRequests(coolify);
        var next = await QueueNextAsync(harness);

        await harness.Runner.RunAsync(next, CancellationToken.None);

        Assert.Equal(deploysBefore + 1, DeployRequests(coolify));
    }

    [Fact]
    public async Task ACurrentReleaseThatIsNotLive_IsNotCompared_AndBuilds()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(coolify, NodeServerOn3000);
        var env = new Env(harness);
        env.Values["FEATURE_X"] = "on";
        var live = await GoLiveAsync(harness);
        await harness.Db.DeploymentTargets.Where(t => t.Id == live)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.Stage, ServiceReleaseStageValues.Failed));
        var deploysBefore = DeployRequests(coolify);
        var next = await QueueNextAsync(harness);

        await harness.Runner.RunAsync(next, CancellationToken.None);

        Assert.Equal(deploysBefore + 1, DeployRequests(coolify));
    }

    [Fact]
    public async Task ARollback_IsNeverANoOp()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(coolify, NodeServerOn3000);
        var env = new Env(harness);
        env.Values["FEATURE_X"] = "on";
        await GoLiveAsync(harness);
        var deploysBefore = DeployRequests(coolify);
        var next = await QueueNextAsync(harness, triggeredBy: DeploymentTriggeredByValues.Rollback);

        await harness.Runner.RunAsync(next, CancellationToken.None);

        Assert.Equal(deploysBefore + 1, DeployRequests(coolify));
    }

    [Fact]
    public async Task DeployAnyway_IsNeverANoOp()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(coolify, NodeServerOn3000);
        var env = new Env(harness);
        env.Values["FEATURE_X"] = "on";
        await GoLiveAsync(harness);
        var deploysBefore = DeployRequests(coolify);
        var next = await QueueNextAsync(harness, preflightOverride: true);

        await harness.Runner.RunAsync(next, CancellationToken.None);

        Assert.Equal(deploysBefore + 1, DeployRequests(coolify));
    }
}
