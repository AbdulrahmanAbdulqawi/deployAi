using DeployAI.Core.Deployments.Generation;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using DeployAI.Api.Hubs;
using DeployAI.Api.Services;
using DeployAI.Api.Services.Detection;
using DeployAI.Core.Detection;
using DeployAI.Core.Providers;
using DeployAI.Core.Security;
using DeployAI.Data;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.GitHub;
using DeployAI.Infrastructure.Options;
using DeployAI.Providers.Coolify;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using RichardSzalay.MockHttp;

namespace DeployAI.Tests.Services;

/// <summary>
/// A Coolify deploy builds the deployment's commit, not whatever HEAD of the creation branch is.
/// </summary>
/// <remarks>
/// Coolify's <c>POST /deploy</c> takes no commit and builds the application's persistent
/// <c>git_commit_sha</c>, which DeployAI never set — and <c>git_branch</c> was written once, at
/// creation. So "deploy this branch" built the creation branch, a restore rebuilt today's HEAD, and
/// the commit DeployAI recorded on the deployment was not necessarily the one that ran. These drive
/// the real job runner against a real <see cref="CoolifyProvider"/> over a faked Coolify, and read
/// the order of requests it sent: the pin must land before the deploy is queued, and the reset must
/// follow the terminal status on every path — success, failure, and a status read that throws —
/// because the pin is app state that outlives the deploy that set it.
/// </remarks>
public class DeploymentJobRunnerCommitPinTests
{
    private const string InstanceUrl = "https://coolify.example.com";
    private const string AppUuid = "app-uuid-1";
    private const string CoolifyDeploymentId = "dep-1";

    [Fact]
    public async Task ACoolifyDeployPinsTheDeploymentsBranchAndCommitBeforeDeployingAndReleasesAfterItFinishes()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(coolify, branch: "feature/login", commitSha: "abc123");

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        var pin = coolify.IndexOf(r => r.IsPatch && r.Body!.Contains("\"git_branch\""));
        var deploy = coolify.IndexOf(r => r.Method == HttpMethod.Post && r.Path.EndsWith("/deploy"));
        var lastStatusRead = coolify.LastIndexOf(r => r.Method == HttpMethod.Get && r.Path.Contains("/deployments/"));
        var release = coolify.LastIndexOf(r => r.IsPatch);

        Assert.True(pin >= 0, "The application was never pinned. Requests: " + coolify.Describe());
        Assert.True(pin < deploy, "The pin must land before the deploy is queued. Requests: " + coolify.Describe());
        var pinBody = JsonDocument.Parse(coolify.Requests[pin].Body!).RootElement;
        Assert.Equal("feature/login", pinBody.GetProperty("git_branch").GetString());
        Assert.Equal("abc123", pinBody.GetProperty("git_commit_sha").GetString());

        Assert.True(release > lastStatusRead, "The pin must be released after the terminal status. Requests: " + coolify.Describe());
        AssertReleasesToHead(coolify.Requests[release]);
        Assert.Equal(DeploymentStatuses.Success, await harness.TargetStatusAsync());
    }

    // Plan item 6.6: the <app>.deployat.com record is ensured on every successful deploy, not once at
    // creation, and what happened is written to the deploy log the user reads.
    [Fact]
    public async Task ASuccessfulDeploy_EnsuresThePlatformAddress_AndLogsWhatItDid()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        var platform = new Mock<DeployAI.Api.Services.Platform.IPlatformDomainService>();
        platform.Setup(p => p.EnsureOnDeployAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("Your app's address: shop-k3x9q2.deployat.com");
        await using var harness = await Harness.CreateAsync(coolify, platformDomains: platform.Object);

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        platform.Verify(p => p.EnsureOnDeployAsync(harness.DeployTargetId, It.IsAny<CancellationToken>()), Times.Once());
        harness.Db.ChangeTracker.Clear();
        Assert.Contains(
            await harness.Db.DeploymentLogs.Where(l => l.DeploymentTargetId == harness.DeploymentTargetId).Select(l => l.Line).ToListAsync(),
            line => line.Contains("shop-k3x9q2.deployat.com", StringComparison.Ordinal));
    }

    [Fact]
    public async Task APlatformAddressThatCannotBeEnsured_NeverFailsADeployThatSucceeded()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        var platform = new Mock<DeployAI.Api.Services.Platform.IPlatformDomainService>();
        platform.Setup(p => p.EnsureOnDeployAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("dns exploded"));
        await using var harness = await Harness.CreateAsync(coolify, platformDomains: platform.Object);

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        Assert.Equal(DeploymentStatuses.Success, await harness.TargetStatusAsync());
    }

    /// <summary>
    /// Plan item 6.2: every deploy on DeployAt's servers re-ensures the user's own network and puts what
    /// it found in the deploy log, so an app made before users had networks is named on each deploy
    /// rather than left quietly on the network every user shares.
    /// </summary>
    [Fact]
    public async Task ADeployOnDeployAtsServers_ChecksTheUsersNetwork_AndWritesWhatItFoundToTheDeployLog()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(coolify, platform: true);
        const string line = "This app still shares a network with other users' apps on DeployAt's servers.";
        harness.PlatformDestinations
            .Setup(d => d.CheckOnDeployAsync(It.Is<ProviderCredential>(c => c.IsPlatform), AppUuid, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeployAI.Api.Services.Platform.PlatformNetworkCheck(DeployAI.Api.Services.Platform.PlatformNetworkPlacement.Shared, [line]));

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        Assert.Contains(line, await harness.LogOfAsync(harness.DeploymentTargetId));
        Assert.Equal(DeploymentStatuses.Success, await harness.TargetStatusAsync());
    }

    /// <summary>The check is advisory, like every pre-provider step: a failure is logged and the deploy goes on.</summary>
    [Fact]
    public async Task ADeployOnDeployAtsServers_WhoseNetworkCheckThrows_StillDeploys()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(coolify, platform: true);
        harness.PlatformDestinations
            .Setup(d => d.CheckOnDeployAsync(It.IsAny<ProviderCredential>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("boom"));

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        Assert.Equal(DeploymentStatuses.Success, await harness.TargetStatusAsync());
    }

    /// <summary>
    /// Review of 6.7: an app made on DeployAt's servers before every app was forced onto DeployAt's GitHub
    /// App keeps its old source, and Coolify's PATCH cannot change it. Each deploy says so in the log.
    /// </summary>
    [Fact]
    public async Task ADeployOnDeployAtsServers_SaysWhenTheAppStillBuildsFromAnOldSource()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(coolify, platform: true);
        const string line = "This app was set up before DeployAt built every app through its own GitHub App, and it is still built from Coolify's Public GitHub source.";
        harness.PlatformGithubSource
            .Setup(s => s.CheckOnDeployAsync(It.Is<ProviderCredential>(c => c.IsPlatform), AppUuid, It.IsAny<CancellationToken>()))
            .ReturnsAsync(line);

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        Assert.Contains(line, await harness.LogOfAsync(harness.DeploymentTargetId));
        Assert.Equal(DeploymentStatuses.Success, await harness.TargetStatusAsync());
    }

    [Fact]
    public async Task ADeployOnDeployAtsServers_WhoseSourceCheckThrows_StillDeploys()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(coolify, platform: true);
        harness.PlatformGithubSource
            .Setup(s => s.CheckOnDeployAsync(It.IsAny<ProviderCredential>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("boom"));

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        Assert.Equal(DeploymentStatuses.Success, await harness.TargetStatusAsync());
    }

    // ---- compose files that leave the user's own network (review of 6.2) ----

    private const string ComposeConfig = """{"role":"server","composeFileLocation":"/docker-compose.yml"}""";

    private const string ComposeOnCoolifysNetwork = """
        services:
          web:
            build: .
            networks: [shared]
        networks:
          shared:
            external: true
            name: coolify
        """;

    private static void ComposeInRepository(Harness harness, string? content) =>
        harness.GitHub
            .Setup(g => g.GetFileContentAsync(It.IsAny<string>(), "tester", "demo", "docker-compose.yml", "abc123", It.IsAny<CancellationToken>()))
            .ReturnsAsync(content);

    /// <summary>
    /// Coolify attaches a compose app on DeployAt's servers to its user's network, and then deploys the
    /// file as written: an external <c>coolify</c> or <c>deployat-u…</c> network, or <c>network_mode: host</c>,
    /// puts the containers where other users' apps and databases are reachable by name. Refused before
    /// anything is deployed, in words the user can act on, with no "Deploy anyway".
    /// </summary>
    [Theory]
    [InlineData(ComposeOnCoolifysNetwork, "coolify")]
    [InlineData("services:\n  web:\n    build: .\n    network_mode: host\n", "network_mode: host")]
    public async Task APlatformComposeDeploy_ThatJoinsANetworkOutsideItsOwn_IsRefusedBeforeAnythingIsDeployed(string compose, string named)
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(coolify, platform: true, configJson: ComposeConfig);
        ComposeInRepository(harness, compose);

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        Assert.Equal(DeploymentStatuses.Failed, await harness.TargetStatusAsync());
        var log = string.Join("\n", await harness.LogOfAsync(harness.DeploymentTargetId));
        Assert.Contains(named, log);
        Assert.Contains("docker-compose.yml", log);
        Assert.DoesNotContain(coolify.Requests, r => r.Method == HttpMethod.Post && r.Path.EndsWith("/deploy"));
    }

    [Fact]
    public async Task APlatformComposeDeploy_WhoseFileCannotBeRead_IsRefused_NotDeployedUnchecked()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(coolify, platform: true, configJson: ComposeConfig);
        harness.GitHub
            .Setup(g => g.GetFileContentAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), "docker-compose.yml", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("GitHub is down"));

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        Assert.Equal(DeploymentStatuses.Failed, await harness.TargetStatusAsync());
        Assert.Contains("could not read", string.Join("\n", await harness.LogOfAsync(harness.DeploymentTargetId)), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(coolify.Requests, r => r.Method == HttpMethod.Post && r.Path.EndsWith("/deploy"));
    }

    [Fact]
    public async Task AComposeDeployOnAUsersOwnCoolify_MayUseAnyNetwork()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(coolify, configJson: ComposeConfig);
        ComposeInRepository(harness, ComposeOnCoolifysNetwork);

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        Assert.Contains(coolify.Requests, r => r.Method == HttpMethod.Post && r.Path.EndsWith("/deploy"));
    }

    [Fact]
    public async Task APlatformComposeDeploy_OnItsOwnNetworks_Deploys()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(coolify, platform: true, configJson: ComposeConfig);
        ComposeInRepository(harness, "services:\n  web:\n    build: .\n    networks: [back]\n  db:\n    image: postgres\n    networks: [back]\nnetworks:\n  back: {}\n");

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        Assert.Contains(coolify.Requests, r => r.Method == HttpMethod.Post && r.Path.EndsWith("/deploy"));
    }

    /// <summary>
    /// Found on the first live platform deploy (Internhub, 2026-12-11): a compose target's root directory is
    /// its website half's folder, and the check joined it onto the compose location, so it looked for
    /// src/frontend/internhub-web/docker-compose.coolify.yml while Coolify reads the file from the repository
    /// root. Every platform compose app with its website in a folder was refused as unreadable.
    /// </summary>
    [Fact]
    public async Task APlatformComposeDeploy_ReadsItsComposeFileFromTheRepositoryRoot_NotTheWebsiteFolder()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(
            coolify,
            platform: true,
            configJson: """{"role":"website","rootDirectory":"src/frontend/web","composeFileLocation":"docker-compose.yml"}""");
        ComposeInRepository(harness, "services:\n  web:\n    build: .\n");

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        Assert.DoesNotContain(
            await harness.LogOfAsync(harness.DeploymentTargetId),
            l => l.Contains("could not read your compose file", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(coolify.Requests, r => r.Method == HttpMethod.Post && r.Path.EndsWith("/deploy"));
    }

    [Fact]
    public async Task ADeployOnAUsersOwnCoolify_AsksNothingAboutPlatformNetworks()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(coolify);

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        harness.PlatformDestinations.Verify(
            d => d.CheckOnDeployAsync(It.IsAny<ProviderCredential>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AFailedDeploy_DoesNotPointAnAddressAtIt()
    {
        var coolify = new FakeCoolify(deploymentStatus: "failed");
        var platform = new Mock<DeployAI.Api.Services.Platform.IPlatformDomainService>();
        await using var harness = await Harness.CreateAsync(coolify, quietLogs: true, platformDomains: platform.Object);

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        platform.Verify(p => p.EnsureOnDeployAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never());
    }

    [Fact]
    public async Task ACoolifyDeployThatFailsStillReleasesThePin()
    {
        var coolify = new FakeCoolify(deploymentStatus: "failed");
        await using var harness = await Harness.CreateAsync(coolify, commitSha: "abc123", quietLogs: true);

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        var deploy = coolify.IndexOf(r => r.Method == HttpMethod.Post && r.Path.EndsWith("/deploy"));
        var lastStatusRead = coolify.LastIndexOf(r => r.Method == HttpMethod.Get && r.Path.Contains("/deployments/"));
        var release = coolify.LastIndexOf(r => r.IsPatch);

        Assert.True(deploy >= 0, "Requests: " + coolify.Describe());
        Assert.True(release > lastStatusRead, "A failed deploy must still release the pin. Requests: " + coolify.Describe());
        AssertReleasesToHead(coolify.Requests[release]);
        Assert.Equal(DeploymentStatuses.Failed, await harness.TargetStatusAsync());
    }

    [Fact]
    public async Task ACoolifyDeployWhoseStatusCannotBeReadStillReleasesThePin()
    {
        var coolify = new FakeCoolify(deploymentStatus: null);
        await using var harness = await Harness.CreateAsync(coolify, commitSha: "abc123");

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        var statusRead = coolify.LastIndexOf(r => r.Method == HttpMethod.Get && r.Path.Contains("/deployments/"));
        var release = coolify.LastIndexOf(r => r.IsPatch);

        Assert.True(statusRead >= 0, "Requests: " + coolify.Describe());
        Assert.True(release > statusRead, "A status read that throws must still release the pin. Requests: " + coolify.Describe());
        AssertReleasesToHead(coolify.Requests[release]);
        Assert.Equal(DeploymentStatuses.Failed, await harness.TargetStatusAsync());
    }

    [Fact]
    public async Task ACoolifyDeployWithNoRecordedCommitResolvesTheBranchHeadPinsItAndRecordsIt()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(coolify, branch: "main", commitSha: null);
        harness.GitHub
            .Setup(g => g.GetBranchHeadShaAsync(It.IsAny<string>(), "tester", "demo", "main", It.IsAny<CancellationToken>()))
            .ReturnsAsync("head-sha");

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        var pin = coolify.IndexOf(r => r.IsPatch && r.Body!.Contains("\"git_branch\""));
        Assert.True(pin >= 0, "Requests: " + coolify.Describe());
        Assert.Equal("head-sha", JsonDocument.Parse(coolify.Requests[pin].Body!).RootElement.GetProperty("git_commit_sha").GetString());
        Assert.Equal("head-sha", await harness.DeploymentCommitAsync());
    }

    [Fact]
    public async Task ACoolifyDeployBuildsTheCommitThatWroteItsGeneratedDockerfile()
    {
        // The server's Dockerfile is regenerated on every deploy and committed to the branch. The
        // commit recorded at trigger time predates that write, so pinning it would build the old
        // Dockerfile -- exactly the "a fix lands on the next deploy, not this one" shape the
        // regeneration exists to end.
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(coolify, commitSha: "trigger-sha");
        harness.Detection
            .Setup(d => d.DetectForTargetAsync(It.IsAny<Project>(), It.IsAny<DeployTarget>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(DeploymentJobRunnerBuildConfigSyncTests.DotnetUnitAtApi());
        harness.Dockerfiles
            .Setup(p => p.EnsureDockerfileForUnitAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<DeployableUnit>(), It.IsAny<RepositorySnapshot>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>(), It.IsAny<string?>(), It.IsAny<IReadOnlyCollection<string>?>(), It.IsAny<IReadOnlyList<DockerfileProcessStages.ProcessStage>?>()))
            .ReturnsAsync(new ServerDockerfileResult(
                "api", "/Dockerfile", 8080, DockerfileProvisionOutcome.Updated, CommitSha: "dockerfile-sha"));

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        var pin = coolify.IndexOf(r => r.IsPatch && r.Body!.Contains("\"git_branch\""));
        Assert.True(pin >= 0, "Requests: " + coolify.Describe());
        Assert.Equal("dockerfile-sha", JsonDocument.Parse(coolify.Requests[pin].Body!).RootElement.GetProperty("git_commit_sha").GetString());
        Assert.Equal("dockerfile-sha", await harness.DeploymentCommitAsync());
    }

    [Theory]
    [InlineData("4.7.10", "?cancel_previous=queued")]
    [InlineData("4.6.0", "")]
    [InlineData(null, "")]
    public async Task ACoolifyDeployAsksCoolifyToCancelAnOlderQueuedDeployOnlyWhereTheInstanceUnderstandsIt(
        string? instanceVersion, string expectedQuery)
    {
        // Plan item 4.32: the pipeline's deploy supersedes anything of this app still waiting in
        // Coolify's queue. Coolify v4.7 can drop those; an older or unreadable instance gets the
        // request it always did, and the deploy goes out either way.
        var coolify = new FakeCoolify(deploymentStatus: "finished") { InstanceVersion = instanceVersion };
        await using var harness = await Harness.CreateAsync(coolify, commitSha: "abc123");

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        var deploy = coolify.IndexOf(r => r.Method == HttpMethod.Post && r.Path.EndsWith("/deploy"));
        Assert.True(deploy >= 0, "Requests: " + coolify.Describe());
        Assert.Equal(expectedQuery, coolify.Requests[deploy].Query);
        Assert.Equal(DeploymentStatuses.Success, await harness.TargetStatusAsync());
    }

    private const string WaitingLinePrefix = "Waiting for the deploy of this app that started at ";

    [Fact]
    public async Task TwoDeploysOfOneAppStartedTogetherRunOneAfterTheOtherSoNeitherBuildsTheOthersCommit()
    {
        // Coolify's pin is one persistent field per application. Two deploys of one app running at
        // once interleave pin(A), pin(B), deploy(A) -- and A builds B's commit, then B's release
        // unpins A mid-build. The second deploy has to wait for the first to finish entirely.
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        var firstHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var harness = await Harness.CreateAsync(
            coolify,
            commitSha: "sha-a",
            holdFirstDeploy: async () =>
            {
                firstHeld.SetResult();
                await releaseFirst.Task;
            });
        var second = await harness.AddDeploymentAsync("sha-b");
        var time = new ManualTimeProvider();
        var runnerA = harness.NewRunner(time);
        var runnerB = harness.NewRunner(time);

        var first = Task.Run(() => runnerA.RunAsync(harness.DeploymentTargetId, CancellationToken.None));
        await firstHeld.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var secondRun = Task.Run(() => runnerB.RunAsync(second, CancellationToken.None));
        var secondWaited = await time.WaitForTimerAsync(TimeSpan.FromSeconds(5));

        releaseFirst.SetResult();
        await first.WaitAsync(TimeSpan.FromSeconds(10));
        time.Advance(new DeployRunGateOptions().PollInterval);
        await secondRun.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(secondWaited, "The second deploy never waited. Requests: " + coolify.Describe());
        var calls = coolify.Requests
            .Where(r => r.IsPatch || (r.Method == HttpMethod.Post && r.Path.EndsWith("/deploy")))
            .Select(r => r.IsPatch
                ? JsonDocument.Parse(r.Body!).RootElement.GetProperty("git_commit_sha").GetString() switch
                {
                    "HEAD" => "Release",
                    var sha => $"Pin({sha})"
                }
                : "Deploy")
            .ToList();
        Assert.Equal(
            ["Pin(sha-a)", "Deploy", "Release", "Pin(sha-b)", "Deploy", "Release"],
            calls);

        var secondLog = await harness.LogOfAsync(second);
        var waiting = Assert.Single(secondLog, l => l.StartsWith(WaitingLinePrefix, StringComparison.Ordinal));
        Assert.Contains($"(deployment {harness.DeploymentId.ToString()[..8]})", waiting);
        Assert.Contains("two deploys of one app at once would build over each other", waiting);
        Assert.Equal(DeploymentStatuses.Success, await harness.StatusOfAsync(harness.DeploymentTargetId));
        Assert.Equal(DeploymentStatuses.Success, await harness.StatusOfAsync(second));
    }

    [Fact]
    public async Task ADeployCancelledWhileWaitingForAnotherDeployOfItsAppNeverPinsOrDeploys()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(coolify, commitSha: "sha-a", quietLogs: true);
        var second = await harness.AddDeploymentAsync("sha-b");
        var time = new ManualTimeProvider();
        await harness.MarkRunningAsync(harness.DeploymentTargetId, time.GetUtcNow());
        var runner = harness.NewRunner(time);

        var run = Task.Run(() => runner.RunAsync(second, CancellationToken.None));
        var waited = await time.WaitForTimerAsync(TimeSpan.FromSeconds(5));
        await harness.SetStatusAsync(second, DeploymentStatuses.Cancelled);
        time.Advance(new DeployRunGateOptions().PollInterval);
        await run.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(waited, "The deploy never waited. Requests: " + coolify.Describe());
        Assert.DoesNotContain(coolify.Requests, r => r.IsPatch);
        Assert.DoesNotContain(coolify.Requests, r => r.Path.EndsWith("/deploy"));
        Assert.Equal(DeploymentStatuses.Cancelled, await harness.StatusOfAsync(second));
    }

    [Fact]
    public async Task ADeployThatWaitedPastTheLimitForAnotherDeployOfItsAppFailsWithoutPinning()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(coolify, commitSha: "sha-a", quietLogs: true);
        var second = await harness.AddDeploymentAsync("sha-b");
        var time = new ManualTimeProvider { AutoAdvance = true };
        await harness.MarkRunningAsync(harness.DeploymentTargetId, time.GetUtcNow());
        var options = new DeployRunGateOptions { PollInterval = TimeSpan.FromSeconds(15), MaxWait = TimeSpan.FromMinutes(2) };
        var runner = harness.NewRunner(time, options);

        await runner.RunAsync(second, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.DoesNotContain(coolify.Requests, r => r.IsPatch);
        Assert.DoesNotContain(coolify.Requests, r => r.Path.EndsWith("/deploy"));
        Assert.Equal(DeploymentStatuses.Failed, await harness.StatusOfAsync(second));
        Assert.Equal(DeploymentStatuses.Failed, await harness.DeploymentStatusOfTargetAsync(second));
        var log = await harness.LogOfAsync(second);
        Assert.Single(log, l => l.StartsWith(WaitingLinePrefix, StringComparison.Ordinal));
        Assert.Contains(
            "Another deploy of this app was still running after 2 minutes, so this one did not start. Deploy again once it finishes.",
            log);
    }

    [Fact]
    public async Task ADeployThatNeverGotPastTheRunGate_NeverStartedAGitHubDeployment_ButStillReportsHowItEnded()
    {
        // A run whose first target fails the gate has not started anything for GitHub to show. Its
        // finish still reaches GitHub, with no deployment id, so the commit gets its status (plan 4.9).
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(coolify, commitSha: "sha-a", quietLogs: true);
        var second = await harness.AddDeploymentAsync("sha-b");
        var time = new ManualTimeProvider { AutoAdvance = true };
        await harness.MarkRunningAsync(harness.DeploymentTargetId, time.GetUtcNow());
        var options = new DeployRunGateOptions { PollInterval = TimeSpan.FromSeconds(15), MaxWait = TimeSpan.FromMinutes(2) };

        await harness.NewRunner(time, options).RunAsync(second, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

        harness.Db.ChangeTracker.Clear();
        var deploymentId = (await harness.Db.DeploymentTargets.SingleAsync(t => t.Id == second)).DeploymentId;
        harness.ReleaseStatus.Verify(r => r.ReportStartedAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
        harness.ReleaseStatus.Verify(r => r.ReportFinishedAsync(deploymentId, null, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ASecondWorkerRunningADeployAlreadyInFlightNeitherPinsNorDeploysAgain()
    {
        // Hangfire re-dispatches a job that outlives its invisibility timeout while the first worker
        // is still running it. The second copy claimed the target too and pinned, deployed and
        // released the same app beside the first: one copy's release reset the commit to HEAD while
        // the other was mid-build.
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        var firstHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var harness = await Harness.CreateAsync(
            coolify,
            commitSha: "sha-a",
            holdFirstDeploy: async () =>
            {
                firstHeld.SetResult();
                await releaseFirst.Task;
            });
        var time = new ManualTimeProvider();
        var first = Task.Run(() => harness.NewRunner(time).RunAsync(harness.DeploymentTargetId, CancellationToken.None));
        await firstHeld.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var requestsWhileHeld = coolify.Requests.Count;

        await harness.NewRunner(time).RunAsync(harness.DeploymentTargetId, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        var duplicateRequests = coolify.Requests.Skip(requestsWhileHeld).ToList();

        releaseFirst.SetResult();
        await first.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(
            duplicateRequests.Count == 0,
            "The second copy talked to Coolify: " + string.Join(" | ", duplicateRequests.Select(r => $"{r.Method} {r.Path} {r.Body}")));
        Assert.Single(coolify.Requests, r => r.IsPatch && r.Body!.Contains("\"git_branch\""));
        Assert.Single(coolify.Requests, r => r.Method == HttpMethod.Post && r.Path.EndsWith("/deploy"));
        Assert.Equal(DeploymentStatuses.Success, await harness.StatusOfAsync(harness.DeploymentTargetId));
    }

    [Fact]
    public async Task TwoCopiesOfOneWaitingDeployTellTheUserItIsWaitingOnce()
    {
        // A deploy waits up to MaxWait inside its job, long enough for Hangfire to hand the same job
        // to a second worker; the user should still read one waiting line, not one per copy.
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(coolify, commitSha: "sha-a", quietLogs: true);
        var second = await harness.AddDeploymentAsync("sha-b");
        var firstClock = new ManualTimeProvider();
        await harness.MarkRunningAsync(harness.DeploymentTargetId, firstClock.GetUtcNow());
        var secondClock = new ManualTimeProvider();

        var copyOne = Task.Run(() => harness.NewRunner(firstClock).RunAsync(second, CancellationToken.None));
        Assert.True(await firstClock.WaitForTimerAsync(TimeSpan.FromSeconds(5)), "The first copy never waited.");
        var copyTwo = Task.Run(() => harness.NewRunner(secondClock).RunAsync(second, CancellationToken.None));
        Assert.True(await secondClock.WaitForTimerAsync(TimeSpan.FromSeconds(5)), "The second copy never waited.");

        await harness.SetStatusAsync(second, DeploymentStatuses.Cancelled);
        firstClock.Advance(new DeployRunGateOptions().PollInterval);
        await copyOne.WaitAsync(TimeSpan.FromSeconds(10));
        secondClock.Advance(new DeployRunGateOptions().PollInterval);
        await copyTwo.WaitAsync(TimeSpan.FromSeconds(10));

        var log = await harness.LogOfAsync(second);
        Assert.Single(log, l => l.StartsWith(WaitingLinePrefix, StringComparison.Ordinal));
        Assert.DoesNotContain(coolify.Requests, r => r.IsPatch);
    }

    private static void AssertReleasesToHead(RecordedRequest request)
    {
        var body = JsonDocument.Parse(request.Body!).RootElement;
        Assert.Equal("HEAD", body.GetProperty("git_commit_sha").GetString());
        Assert.False(body.TryGetProperty("git_branch", out _));
    }

    internal sealed record RecordedRequest(HttpMethod Method, string Path, string? Body)
    {
        /// <summary>The request's query string, <c>?</c> included; empty when it had none.</summary>
        public string Query { get; init; } = string.Empty;

        public bool IsPatch => Method == HttpMethod.Patch && Path.EndsWith($"/applications/{AppUuid}");
    }

    /// <summary>A Coolify instance that records every request in the order it arrived.</summary>
    internal sealed class FakeCoolify
    {
        public List<RecordedRequest> Requests { get; } = [];
        public MockHttpMessageHandler Handler { get; } = new();

        /// <param name="deploymentStatus">What <c>GET /deployments/{id}</c> reports; null makes it fail.</param>
        public FakeCoolify(string? deploymentStatus)
        {
            Handler.Fallback.Respond(request =>
            {
                var body = request.Content?.ReadAsStringAsync().Result;
                var path = request.RequestUri!.AbsolutePath;
                Requests.Add(new RecordedRequest(request.Method, path, body) { Query = request.RequestUri.Query });

                if (request.Method == HttpMethod.Post && path.EndsWith("/deploy"))
                {
                    return Json($$"""{"deployments":[{"deployment_uuid":"{{CoolifyDeploymentId}}","message":"queued"}]}""");
                }

                if (request.Method == HttpMethod.Get && path.EndsWith($"/deployments/{CoolifyDeploymentId}"))
                {
                    deploymentStatusRead = true;
                    return deploymentStatus is null
                        ? new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("""{"message":"boom"}""") }
                        : Json($$"""{"deployment_uuid":"{{CoolifyDeploymentId}}","status":"{{deploymentStatus}}","logs":"[{\"output\":\"building\"}]"}""");
                }

                // Plan item 3.35: the provider reads the instance's version before it asks for a
                // Dockerfile target (that field arrived in v4.6); unset, the version is unreadable.
                if (request.Method == HttpMethod.Get && path.EndsWith("/version"))
                {
                    return InstanceVersion is null
                        ? new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("""{"message":"not found"}""") }
                        : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(InstanceVersion) };
                }

                if (request.Method == HttpMethod.Get && path.EndsWith($"/applications/{AppUuid}/logs"))
                {
                    return Json(System.Text.Json.JsonSerializer.Serialize(new { logs = RuntimeOutput ?? string.Empty }));
                }

                if (request.Method == HttpMethod.Get && path.EndsWith($"/applications/{AppUuid}/scheduled-tasks"))
                {
                    return Json("[]");
                }

                if (request.Method == HttpMethod.Get && path.EndsWith($"/applications/{AppUuid}"))
                {
                    if (ApplicationReadFails)
                    {
                        return new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("""{"message":"boom"}""") };
                    }

                    var start = ApplicationStartCommand is null
                        ? string.Empty
                        : $",\"start_command\":{System.Text.Json.JsonSerializer.Serialize(ApplicationStartCommand)}";
                    var json = ApplicationExtraJson;
                    if (deploymentStatusRead && ApplicationExtraJsonAfterDeploy is { Count: > 0 } afterDeploy)
                    {
                        json = afterDeploy[Math.Min(readsAfterDeploy, afterDeploy.Count - 1)];
                        readsAfterDeploy++;
                    }

                    var extra = json is null ? string.Empty : $",{json}";
                    return Json($$"""{"uuid":"{{AppUuid}}","fqdn":"https://api.example.com"{{start}}{{extra}}}""");
                }

                return Json("{}");
            });
        }

        /// <summary>What <c>GET /applications/{uuid}/logs</c> answers as the container's output; null is empty.</summary>
        public string? RuntimeOutput { get; set; }

        /// <summary>What <c>GET /version</c> answers, as plain text; null makes it answer 404.</summary>
        public string? InstanceVersion { get; set; }

        /// <summary>Every application PATCH that carried <c>dockerfile_target_build</c>, in order.</summary>
        public IReadOnlyList<RecordedRequest> DockerfileTargetPatches =>
            Requests.Where(r => r.Method == HttpMethod.Patch && r.Body is not null &&
                                r.Body.Contains("\"dockerfile_target_build\"", StringComparison.Ordinal)).ToList();

        /// <summary>The <c>start_command</c> <c>GET /applications/{uuid}</c> reports; null leaves the key out.</summary>
        public string? ApplicationStartCommand { get; set; }

        /// <summary>Extra JSON members for <c>GET /applications/{uuid}</c>, such as <c>"status":"exited"</c>; null adds none.</summary>
        public string? ApplicationExtraJson { get; set; }

        /// <summary>
        /// Once the deployment's status was read, the extra members for each application read in turn (the last
        /// one repeats), so a test can make the state change between two reads. Empty leaves <see cref="ApplicationExtraJson"/>.
        /// </summary>
        public List<string> ApplicationExtraJsonAfterDeploy { get; } = [];

        private bool deploymentStatusRead;
        private int readsAfterDeploy;

        /// <summary>Makes <c>GET /applications/{uuid}</c> answer 500.</summary>
        public bool ApplicationReadFails { get; set; }

        public int IndexOf(Func<RecordedRequest, bool> match) => Requests.FindIndex(r => match(r));

        public int LastIndexOf(Func<RecordedRequest, bool> match) => Requests.FindLastIndex(r => match(r));

        public string Describe() => string.Join(" | ", Requests.Select(r => $"{r.Method} {r.Path} {r.Body}"));

        private static HttpResponseMessage Json(string json) =>
            new(HttpStatusCode.OK) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };
    }

    /// <summary>
    /// The real provider for every call except the log stream, which ends at once. Coolify's own
    /// stream waits out several silent polls before it believes a "failed" flag; that wait is the
    /// provider's concern and is covered there, and it is not what these tests are about.
    /// </summary>
    private sealed class QuietLogsCoolify(CoolifyProvider inner, Func<Task>? holdFirstDeploy = null) : IDeploymentProvider, IProviderCommitPinning
    {
        private Func<Task>? _hold = holdFirstDeploy;

        public string ProviderName => inner.ProviderName;
        public string DisplayName => inner.DisplayName;
        public string ApiStyle => inner.ApiStyle;

        public async Task<DeploymentResponse> TriggerDeploymentAsync(ProviderCredentials credentials, string providerProjectId, string branch, IReadOnlyDictionary<string, string> environment, CancellationToken cancellationToken)
        {
            // The first deploy can be held mid-flight (pinned, not yet queued), so a second deploy
            // of the same app can be started while the first is still running.
            var hold = Interlocked.Exchange(ref _hold, null);
            if (hold is not null)
            {
                await hold();
            }

            return await inner.TriggerDeploymentAsync(credentials, providerProjectId, branch, environment, cancellationToken);
        }

        public Task<DeploymentStatus> GetStatusAsync(ProviderCredentials credentials, string deploymentId, CancellationToken cancellationToken) =>
            inner.GetStatusAsync(credentials, deploymentId, cancellationToken);

        public async IAsyncEnumerable<string> StreamLogsAsync(ProviderCredentials credentials, string deploymentId, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.CompletedTask;
            yield break;
        }

        public Task<bool> ValidateCredentialsAsync(ProviderCredentials credentials, CancellationToken cancellationToken) =>
            inner.ValidateCredentialsAsync(credentials, cancellationToken);

        public Task<IReadOnlyList<ProviderProject>> ListProjectsAsync(ProviderCredentials credentials, CancellationToken cancellationToken) =>
            inner.ListProjectsAsync(credentials, cancellationToken);

        public Task PinCommitAsync(ProviderCredentials credentials, string providerProjectId, string branch, string? commitSha, CancellationToken cancellationToken) =>
            inner.PinCommitAsync(credentials, providerProjectId, branch, commitSha, cancellationToken);

        public Task ReleaseCommitPinAsync(ProviderCredentials credentials, string providerProjectId, CancellationToken cancellationToken) =>
            inner.ReleaseCommitPinAsync(credentials, providerProjectId, cancellationToken);
    }

    /// <summary>
    /// The real <see cref="DeploymentJobRunner"/> on SQLite (it writes through raw SQL the in-memory
    /// provider cannot run), one Coolify server target, and every advisory step stubbed quiet.
    /// </summary>
    private sealed class Harness : IAsyncDisposable
    {
        private readonly SqliteConnection _connection;

        private Harness(SqliteConnection connection, DeployAIDbContext db)
        {
            _connection = connection;
            Db = db;
        }

        public DeployAIDbContext Db { get; }
        public Mock<DeployAI.Api.Services.Releases.IGitHubReleaseStatusReporter> ReleaseStatus { get; } = new();
        public DeploymentJobRunner Runner { get; private set; } = null!;
        public Guid DeploymentTargetId { get; private set; }
        public Guid DeployTargetId { get; private set; }
        private Func<DeployAIDbContext, IDeployTargetRunGate?, TimeProvider, DeployRunGateOptions, DeploymentJobRunner> _build = null!;
        private readonly List<DeployAIDbContext> _runnerContexts = [];

        /// <summary>
        /// Another job runner, as a second Hangfire worker would have: its own DbContext over the
        /// same database, and the real run gate unless a test supplies one.
        /// </summary>
        public DeploymentJobRunner NewRunner(TimeProvider time, DeployRunGateOptions? options = null, IDeployTargetRunGate? gate = null)
        {
            var db = new DeployAIDbContext(new DbContextOptionsBuilder<DeployAIDbContext>().UseSqlite(_connection).Options);
            _runnerContexts.Add(db);
            return _build(db, gate, time, options ?? new DeployRunGateOptions());
        }

        /// <summary>A second deployment of the same app, with its own commit, waiting to run.</summary>
        public async Task<Guid> AddDeploymentAsync(string commitSha)
        {
            var projectId = (await Db.Deployments.AsNoTracking().SingleAsync(d => d.Id == DeploymentId)).ProjectId;
            var deploymentId = Guid.NewGuid();
            var targetId = Guid.NewGuid();
            Db.Deployments.Add(new Deployment
            {
                Id = deploymentId,
                ProjectId = projectId,
                Branch = "main",
                GitCommitSha = commitSha,
                CreatedAt = DateTimeOffset.UtcNow,
                Targets =
                [
                    new DeploymentTarget
                    {
                        Id = targetId,
                        DeploymentId = deploymentId,
                        DeployTargetId = DeployTargetId,
                        ProviderName = ProviderNameValues.Coolify
                    }
                ]
            });
            await Db.SaveChangesAsync();
            Db.ChangeTracker.Clear();
            return targetId;
        }

        /// <summary>Marks a deployment target as running, as another worker's claim would have.</summary>
        public async Task MarkRunningAsync(Guid deploymentTargetId, DateTimeOffset startedAt)
        {
            var target = await Db.DeploymentTargets.SingleAsync(t => t.Id == deploymentTargetId);
            target.Status = DeploymentStatuses.InProgress;
            target.StartedAt = startedAt;
            await Db.SaveChangesAsync();
            Db.ChangeTracker.Clear();
        }

        public async Task SetStatusAsync(Guid deploymentTargetId, string status)
        {
            var target = await Db.DeploymentTargets.SingleAsync(t => t.Id == deploymentTargetId);
            target.Status = status;
            await Db.SaveChangesAsync();
            Db.ChangeTracker.Clear();
        }

        public async Task<string> StatusOfAsync(Guid deploymentTargetId)
        {
            Db.ChangeTracker.Clear();
            return (await Db.DeploymentTargets.SingleAsync(t => t.Id == deploymentTargetId)).Status;
        }

        public async Task<string> DeploymentStatusOfTargetAsync(Guid deploymentTargetId)
        {
            Db.ChangeTracker.Clear();
            var target = await Db.DeploymentTargets.Include(t => t.Deployment).SingleAsync(t => t.Id == deploymentTargetId);
            return target.Deployment.Status;
        }

        /// <summary>The deploy log the user reads for this target, in order.</summary>
        public async Task<List<string>> LogOfAsync(Guid deploymentTargetId)
        {
            Db.ChangeTracker.Clear();
            return await Db.DeploymentLogs
                .Where(l => l.DeploymentTargetId == deploymentTargetId)
                .OrderBy(l => l.Sequence)
                .Select(l => l.Line)
                .ToListAsync();
        }
        public Guid DeploymentId { get; private set; }
        public Mock<IGitHubService> GitHub { get; } = new();

        /// <summary>
        /// Detection that could not read the repository unless a test says otherwise, so the server
        /// Dockerfile step takes the configured folders, as it did before detection was consulted.
        /// </summary>
        public Mock<IDetectionService> Detection { get; } = NoDetection();

        private static Mock<IDetectionService> NoDetection()
        {
            var detection = new Mock<IDetectionService>();
            detection
                .Setup(d => d.DetectForTargetAsync(It.IsAny<Project>(), It.IsAny<DeployTarget>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new TargetDetection(null, null, null, "the repository was not read in this test", false));
            return detection;
        }
        public Mock<IServerDockerfileProvisioner> Dockerfiles { get; } = new();

        /// <summary>The every-deploy network check on DeployAt's servers (plan item 6.2); checks nothing unless a test says so.</summary>
        public Mock<DeployAI.Api.Services.Platform.IPlatformDestinationService> PlatformDestinations { get; } = NoNetworkCheck();

        /// <summary>The every-deploy GitHub source check on DeployAt's servers (review of 6.7); says nothing unless a test says so.</summary>
        public Mock<DeployAI.Api.Services.Platform.IPlatformGithubSourceCheck> PlatformGithubSource { get; } = new();

        private static Mock<DeployAI.Api.Services.Platform.IPlatformDestinationService> NoNetworkCheck()
        {
            var destinations = new Mock<DeployAI.Api.Services.Platform.IPlatformDestinationService>();
            destinations
                .Setup(d => d.CheckOnDeployAsync(It.IsAny<ProviderCredential>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new DeployAI.Api.Services.Platform.PlatformNetworkCheck(DeployAI.Api.Services.Platform.PlatformNetworkPlacement.NotChecked, []));
            return destinations;
        }

        public static async Task<Harness> CreateAsync(
            FakeCoolify coolify,
            string branch = "main",
            string? commitSha = "abc123",
            bool quietLogs = false,
            Func<Task>? holdFirstDeploy = null,
            DeployAI.Api.Services.Platform.IPlatformDomainService? platformDomains = null,
            bool platform = false,
            string? configJson = null)
        {
            var connection = new SqliteConnection("DataSource=:memory:");
            connection.Open();
            var db = new DeployAIDbContext(new DbContextOptionsBuilder<DeployAIDbContext>()
                .UseSqlite(connection)
                .Options);
            await db.Database.EnsureCreatedAsync();
            var harness = new Harness(connection, db);

            var userId = Guid.NewGuid();
            var credentialId = Guid.NewGuid();
            var projectId = Guid.NewGuid();
            var deployTargetId = Guid.NewGuid();
            harness.DeploymentId = Guid.NewGuid();
            harness.DeploymentTargetId = Guid.NewGuid();

            db.Users.Add(new User
            {
                Id = userId,
                GitHubId = 1,
                GitHubLogin = "tester",
                GitHubTokenEncrypted = [1],
                CreatedAt = DateTimeOffset.UtcNow
            });
            db.ProviderCredentials.Add(new ProviderCredential
            {
                Id = credentialId,
                UserId = userId,
                ProviderName = ProviderNameValues.Coolify,
                TokenEncrypted = [1],
                IsPlatform = platform,
                CreatedAt = DateTimeOffset.UtcNow
            });
            db.Projects.Add(new Project
            {
                Id = projectId,
                UserId = userId,
                Name = "Demo",
                GitHubRepoFullName = "tester/demo",
                DefaultBranch = "main",
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
                DeployTargets =
                [
                    new DeployTarget
                    {
                        Id = deployTargetId,
                        ProjectId = projectId,
                        ProviderName = ProviderNameValues.Coolify,
                        CredentialId = credentialId,
                        ProviderProjectId = AppUuid,
                        ConfigJson = configJson ?? """{"role":"server","rootDirectory":"api","framework":"dotnet"}""",
                        CreatedAt = DateTimeOffset.UtcNow
                    }
                ]
            });
            db.Deployments.Add(new Deployment
            {
                Id = harness.DeploymentId,
                ProjectId = projectId,
                Branch = branch,
                GitCommitSha = commitSha,
                CreatedAt = DateTimeOffset.UtcNow,
                Targets =
                [
                    new DeploymentTarget
                    {
                        Id = harness.DeploymentTargetId,
                        DeploymentId = harness.DeploymentId,
                        DeployTargetId = deployTargetId,
                        ProviderName = ProviderNameValues.Coolify
                    }
                ]
            });
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();

            var realProvider = new CoolifyProvider(coolify.Handler.ToHttpClient());
            IDeploymentProvider provider = quietLogs || holdFirstDeploy is not null
                ? new QuietLogsCoolify(realProvider, holdFirstDeploy)
                : realProvider;
            var providers = new Mock<IProviderFactory>();
            providers.Setup(f => f.GetProvider(ProviderNameValues.Coolify)).Returns(provider);

            var encryption = new Mock<IEncryptionService>();
            encryption.Setup(e => e.Decrypt(It.IsAny<byte[]>())).Returns("gh-token");

            var tokens = new Mock<IProviderCredentialTokenService>();
            tokens.Setup(t => t.GetTokenAsync(It.IsAny<ProviderCredential>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(CoolifyCredentialStorage.Serialize(InstanceUrl, "coolify-token"));

            var requiredConfiguration = new Mock<IRequiredConfigurationCheck>();
            requiredConfiguration
                .Setup(c => c.CheckAsync(It.IsAny<Project>(), It.IsAny<DeployTarget>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new RequiredConfigurationResult([], false, null));

            var storage = new Mock<IObjectStorageAutoProvisioner>();
            storage
                .Setup(s => s.EnsureAsync(It.IsAny<Project>(), It.IsAny<DeployTarget>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ObjectStorageAutoOutcome(false, null));

            var runtime = new Mock<IRuntimeExceptionCheck>();
            runtime
                .Setup(r => r.ScanAsync(It.IsAny<DeployTarget>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new RuntimeExceptionScan([], true, "not read in this test"));

            var configSync = new Mock<IProviderApplicationConfigSyncFactory>();
            configSync.Setup(f => f.GetConfigSync(It.IsAny<string>())).Returns((IProviderApplicationConfigSync?)null);

            var management = new Mock<IProviderManagementFactory>();
            management.Setup(f => f.GetManagement(It.IsAny<string>())).Returns((IProviderManagement?)null);

            var hub = new Mock<IHubContext<DeploymentHub>> { DefaultValue = DefaultValue.Mock };

            harness._build = (runnerDb, gate, time, options) => new DeploymentJobRunner(
                runnerDb,
                providers.Object,
                encryption.Object,
                tokens.Object,
                harness.GitHub.Object,
                new Mock<IRailwayDatabaseProvisioningService>().Object,
                new Mock<IFrontendEnvironmentWiringService>().Object,
                Mock.Of<DeployAI.Api.Services.AppModel.IServiceEnvironmentWriter>(w => w.WriteAsync(It.IsAny<Project>(), It.IsAny<DeployTarget>(), It.IsAny<Deployment>(), It.IsAny<ProviderCredentials>(), It.IsAny<CancellationToken>()) == Task.FromResult(new DeployAI.Api.Services.AppModel.ServiceEnvWriteResult(false, Array.Empty<string>()))),
                Mock.Of<DeployAI.Api.Services.AppModel.ICronTaskSync>(c => c.SyncAsync(It.IsAny<Project>(), It.IsAny<DeployTarget>(), It.IsAny<ProviderCredentials>(), It.IsAny<CancellationToken>()) == Task.FromResult(new DeployAI.Api.Services.AppModel.CronSyncResult(Array.Empty<string>()))),
                Mock.Of<DeployAI.Api.Services.AppModel.IVolumeSync>(v => v.SyncAsync(It.IsAny<Project>(), It.IsAny<DeployTarget>(), It.IsAny<ProviderCredentials>(), It.IsAny<CancellationToken>()) == Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>())),
                Mock.Of<DeployAI.Api.Services.AppModel.IDatastoreProvisioningService>(d => d.EnsureRequestedAsync(It.IsAny<Project>(), It.IsAny<CancellationToken>()) == Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>())),
                Mock.Of<DeployAI.Api.Services.AppModel.IWorkerStagePullRequestService>(),
                new Mock<ISsrWebsiteBuildProvisioner>().Object,
                storage.Object,
                requiredConfiguration.Object,
                runtime.Object,
                management.Object,
                harness.Dockerfiles.Object,
                harness.Detection.Object,
                configSync.Object,
                new DeploymentFailureAnalyzer(),
                hub.Object,
                Microsoft.Extensions.Options.Options.Create(new AnthropicOptions()),
                new Mock<IDeploymentNotificationService>().Object,
                gate ?? new DeployTargetRunGate(
                    runnerDb,
                    time,
                    Microsoft.Extensions.Options.Options.Create(options),
                    NullLogger<DeployTargetRunGate>.Instance),
                Microsoft.Extensions.Options.Options.Create(options),
                new DeployAI.Api.Services.Releases.ReleaseLedger(runnerDb),
                harness.ReleaseStatus.Object,
                time,
                NullLogger<DeploymentJobRunner>.Instance,
                platformDomains: platformDomains,
                platformDestinations: harness.PlatformDestinations.Object,
                platformGithubSource: harness.PlatformGithubSource.Object);
            harness.Runner = harness._build(db, null, TimeProvider.System, new DeployRunGateOptions());
            harness.DeployTargetId = deployTargetId;


            return harness;
        }

        public async Task<string> TargetStatusAsync()
        {
            Db.ChangeTracker.Clear();
            return (await Db.DeploymentTargets.SingleAsync(t => t.Id == DeploymentTargetId)).Status;
        }

        public async Task<string?> DeploymentCommitAsync()
        {
            Db.ChangeTracker.Clear();
            return (await Db.Deployments.SingleAsync(d => d.Id == DeploymentId)).GitCommitSha;
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var context in _runnerContexts)
            {
                await context.DisposeAsync();
            }

            await Db.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }
}
