using System.Text.Json;
using FakeCoolify = DeployAI.Tests.Services.DeploymentJobRunnerCommitPinTests.FakeCoolify;
using Harness = DeployAI.Tests.Services.DeploymentJobRunnerBuildConfigSyncTests.Harness;
using RecordedRequest = DeployAI.Tests.Services.DeploymentJobRunnerCommitPinTests.RecordedRequest;

namespace DeployAI.Tests.Services;

/// <summary>
/// Every deploy onto DeployAt's shared Coolify turns <c>include_network_hosts_in_build</c> off before
/// <c>/deploy</c> is queued (plan item 6.4), and the deploy log says what came of it. Drives the real job
/// runner and the real Coolify provider over a faked Coolify.
/// </summary>
/// <remarks>
/// Every deploy, not once at creation: an app created on the platform before this existed, or before its
/// Coolify was upgraded to v4.7, is put right by its next deploy rather than never (CLAUDE.md, "a fix has to
/// reach the resources that already exist"). A Coolify the user connected is never touched.
/// </remarks>
public class DeploymentJobRunnerBuildNetworkIsolationTests
{
    private const string NodeServer = """{"role":"server","rootDirectory":"apps/api","framework":"node"}""";

    private static bool IsIsolationPatch(RecordedRequest request) =>
        request.IsPatch && request.Body is not null &&
        request.Body.Contains("\"include_network_hosts_in_build\"", StringComparison.Ordinal);

    private static int DeployIndex(FakeCoolify coolify) =>
        coolify.IndexOf(r => r.Method == HttpMethod.Post && r.Path.EndsWith("/deploy"));

    [Fact]
    public async Task OnASharedCoolifyOfFourSeven_TheBuildIsCutOffFromOtherAppsBeforeTheDeployIsQueued()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished") { InstanceVersion = "4.7.0" };
        await using var harness = await Harness.CreateAsync(coolify, NodeServer, sharedCoolify: true);

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        var deploy = DeployIndex(coolify);
        Assert.True(deploy >= 0, "The deploy was never queued. Requests: " + coolify.Describe());
        var isolation = coolify.IndexOf(IsIsolationPatch);
        Assert.True(isolation >= 0 && isolation < deploy,
            "include_network_hosts_in_build was not turned off before /deploy. Requests: " + coolify.Describe());
        using var body = JsonDocument.Parse(coolify.Requests[isolation].Body!);
        Assert.Equal(JsonValueKind.False, body.RootElement.GetProperty("include_network_hosts_in_build").ValueKind);

        Assert.Single(await harness.LogLinesAsync(), line => line.Contains("shared servers") && line.Contains("other apps"));
    }

    [Fact]
    public async Task OnASharedCoolifyOlderThanFourSeven_NothingIsSent_AndTheDeployLogNamesTheVersionThatWouldFixIt()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished") { InstanceVersion = "4.6.0" };
        await using var harness = await Harness.CreateAsync(coolify, NodeServer, sharedCoolify: true);

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        Assert.True(DeployIndex(coolify) >= 0, "An older platform Coolify must still deploy. Requests: " + coolify.Describe());
        Assert.DoesNotContain(coolify.Requests, IsIsolationPatch);
        Assert.Single(await harness.LogLinesAsync(), line => line.Contains("4.6.0") && line.Contains("v4.7") && line.Contains("not"));
    }

    [Fact]
    public async Task OnASharedCoolifyWhoseVersionCannotBeRead_NothingIsSent_AndTheDeployLogSaysItCouldNotTell()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished") { InstanceVersion = null };
        await using var harness = await Harness.CreateAsync(coolify, NodeServer, sharedCoolify: true);

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        Assert.True(DeployIndex(coolify) >= 0, "Requests: " + coolify.Describe());
        Assert.DoesNotContain(coolify.Requests, IsIsolationPatch);
        Assert.Single(await harness.LogLinesAsync(), line => line.Contains("could not tell"));
    }

    [Fact]
    public async Task AComposeAppOnASharedCoolifyIsIsolatedToo()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished") { InstanceVersion = "4.7.0" };
        await using var harness = await Harness.CreateAsync(
            coolify,
            """{"role":"website","framework":"angular","rootDirectory":"client","composeFileLocation":"docker-compose.coolify.yml"}""",
            sharedCoolify: true);

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        var isolation = coolify.IndexOf(IsIsolationPatch);
        Assert.True(isolation >= 0 && isolation < DeployIndex(coolify), "Requests: " + coolify.Describe());
    }

    [Fact]
    public async Task OnACoolifyTheUserConnected_TheSettingIsNeverTouched_AndTheDeployLogSaysNothingAboutIt()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished") { InstanceVersion = "4.7.0" };
        await using var harness = await Harness.CreateAsync(coolify, NodeServer);

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        Assert.True(DeployIndex(coolify) >= 0, "Requests: " + coolify.Describe());
        Assert.DoesNotContain(coolify.Requests, IsIsolationPatch);
        Assert.DoesNotContain(await harness.LogLinesAsync(), line => line.Contains("shared servers"));
    }
}
