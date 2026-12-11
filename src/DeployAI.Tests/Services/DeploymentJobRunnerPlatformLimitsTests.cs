using DeployAI.Core.Providers;
using Harness = DeployAI.Tests.Services.DeploymentJobRunnerBuildConfigSyncTests.Harness;
using FakeCoolify = DeployAI.Tests.Services.DeploymentJobRunnerCommitPinTests.FakeCoolify;

namespace DeployAI.Tests.Services;

/// <summary>
/// Plan item 6.3 (D-T) through the real job runner and the real Coolify provider: a deploy onto
/// DeployAt's own servers re-asserts the container limits in the config sync it sends before
/// <c>/deploy</c>, and says so in the deploy log the user reads. A deploy onto a Coolify the user
/// connected sends no limit and says nothing about one.
/// </summary>
public class DeploymentJobRunnerPlatformLimitsTests
{
    private const string InstanceUrl = "https://coolify.example.com";

    private static readonly string PlatformToken =
        CoolifyCredentialStorage.Serialize(InstanceUrl, "operator-token", shared: true, new ContainerLimits("1", "1g"));

    [Fact]
    public async Task APlatformDeploy_SendsTheLimitsBeforeDeploying_AndTheDeployLogSaysSo()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(
            coolify,
            """{"role":"server","framework":"node","rootDirectory":"api"}""",
            coolifyToken: PlatformToken);

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        var sync = DeploymentJobRunnerBuildConfigSyncTests.LastBuildConfigBeforeDeploy(coolify);
        Assert.Equal("1", sync.GetProperty("limits_cpus").GetString());
        Assert.Equal("1g", sync.GetProperty("limits_memory").GetString());
        var line = Assert.Single(await harness.LogLinesAsync(), l => l.Contains("1 CPU and 1 GB of memory"));
        Assert.Contains("DeployAt's servers", line);
    }

    [Fact]
    public async Task ADeployOntoAUsersOwnCoolify_SendsNoLimits_AndSaysNothingAboutThem()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(
            coolify,
            """{"role":"server","framework":"node","rootDirectory":"api"}""");

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        var sync = DeploymentJobRunnerBuildConfigSyncTests.LastBuildConfigBeforeDeploy(coolify);
        Assert.DoesNotContain(sync.EnumerateObject(), p => p.Name.StartsWith("limits_", StringComparison.Ordinal));
        Assert.DoesNotContain(await harness.LogLinesAsync(), l => l.Contains("of memory"));
    }

    [Fact]
    public async Task APlatformComposeDeploy_SaysItsContainersAreNotLimited()
    {
        // Coolify takes a compose app's limits from the compose file, not from the application, so the
        // honest line is that this app runs without them -- not a "limited to" it does not have.
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(
            coolify,
            """{"role":"website","framework":"angular","rootDirectory":"client","composeFileLocation":"docker-compose.coolify.yml"}""",
            coolifyToken: PlatformToken);

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        var sync = DeploymentJobRunnerBuildConfigSyncTests.LastBuildConfigBeforeDeploy(coolify);
        Assert.DoesNotContain(sync.EnumerateObject(), p => p.Name.StartsWith("limits_", StringComparison.Ordinal));
        var line = Assert.Single(await harness.LogLinesAsync(), l => l.Contains("1 CPU and 1 GB of memory"));
        Assert.Contains("compose file", line);
        Assert.Contains("not", line);
    }
}
