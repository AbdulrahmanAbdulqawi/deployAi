using DeployAI.Api.Services.AppModel;
using DeployAI.Core.Providers;
using DeployAI.Data.Entities;
using Moq;
using Xunit;
using FakeCoolify = DeployAI.Tests.Services.DeploymentJobRunnerCommitPinTests.FakeCoolify;
using Harness = DeployAI.Tests.Services.DeploymentJobRunnerBuildConfigSyncTests.Harness;

namespace DeployAI.Tests.Services;

/// <summary>
/// Plan item 3.9 on the deploy path: a Coolify service whose settings come from references is not also
/// handed the guessed lists — the six database keys the provisioning link wrote and the four CORS and
/// URL names the wiring wrote onto every .NET server. A target the app model has not reached yet, and a
/// reference write that failed, keep the previous wiring so no deploy loses a setting it had.
/// </summary>
public class DeploymentJobRunnerReferenceWriterTests
{
    private const string DotnetServer = """{"role":"server","framework":"dotnet","rootDirectory":"api"}""";

    private static void ReferencesWrite(Harness harness, params string[] lines) =>
        harness.EnvWriter
            .Setup(w => w.WriteAsync(It.IsAny<Project>(), It.IsAny<DeployTarget>(), It.IsAny<Deployment>(), It.IsAny<ProviderCredentials>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ServiceEnvWriteResult(true, lines));

    [Fact]
    public async Task AServerWithAServiceGetsItsSettingsFromReferences_NotTheGuessedLinkAndCorsWrites()
    {
        await using var harness = await Harness.CreateAsync(new FakeCoolify(deploymentStatus: "finished"), DotnetServer, withService: true);
        ReferencesWrite(harness, "Settings from references: Cors__Origins__0 <- web's public origins");

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        harness.EnvWriter.Verify(w => w.WriteAsync(It.IsAny<Project>(), It.IsAny<DeployTarget>(), It.IsAny<Deployment>(), It.IsAny<ProviderCredentials>(), It.IsAny<CancellationToken>()), Times.Once);
        harness.Databases.Verify(d => d.EnsureFromRepoAsync(It.IsAny<Project>(), It.IsAny<DeployTarget>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), false), Times.Once);
        harness.Databases.Verify(d => d.EnsureFromRepoAsync(It.IsAny<Project>(), It.IsAny<DeployTarget>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), true), Times.Never);
        harness.Wiring.Verify(w => w.WireServerTargetBeforeRailwayDeployAsync(It.IsAny<Guid>(), It.IsAny<DeploymentTarget>(), It.IsAny<CancellationToken>(), true), Times.Once);
        harness.Wiring.Verify(w => w.WireServerTargetBeforeRailwayDeployAsync(It.IsAny<Guid>(), It.IsAny<DeploymentTarget>(), It.IsAny<CancellationToken>(), false), Times.Never);
        Assert.Contains("Settings from references: Cors__Origins__0 <- web's public origins", await harness.LogLinesAsync());
    }

    [Fact]
    public async Task AServerWithNoServiceKeepsTheLegacyLinkAndCorsWrites()
    {
        await using var harness = await Harness.CreateAsync(new FakeCoolify(deploymentStatus: "finished"), DotnetServer);

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        harness.EnvWriter.Verify(w => w.WriteAsync(It.IsAny<Project>(), It.IsAny<DeployTarget>(), It.IsAny<Deployment>(), It.IsAny<ProviderCredentials>(), It.IsAny<CancellationToken>()), Times.Never);
        harness.Databases.Verify(d => d.EnsureFromRepoAsync(It.IsAny<Project>(), It.IsAny<DeployTarget>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), true), Times.Once);
        harness.Wiring.Verify(w => w.WireServerTargetBeforeRailwayDeployAsync(It.IsAny<Guid>(), It.IsAny<DeploymentTarget>(), It.IsAny<CancellationToken>(), false), Times.Once);
    }

    [Fact]
    public async Task AReferenceWriteThatThrowsFallsBackToTheLegacyWrites_AndTheDeployLogSaysSo()
    {
        await using var harness = await Harness.CreateAsync(new FakeCoolify(deploymentStatus: "finished"), DotnetServer, withService: true);
        harness.EnvWriter
            .Setup(w => w.WriteAsync(It.IsAny<Project>(), It.IsAny<DeployTarget>(), It.IsAny<Deployment>(), It.IsAny<ProviderCredentials>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("boom"));

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        Assert.Contains(await harness.LogLinesAsync(), l =>
            l.StartsWith("Could not set settings from references (", StringComparison.Ordinal)
            && l.EndsWith("used the previous wiring.", StringComparison.Ordinal));
        harness.Databases.Verify(d => d.EnsureFromRepoAsync(It.IsAny<Project>(), It.IsAny<DeployTarget>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), true), Times.Once);
        harness.Wiring.Verify(w => w.WireServerTargetBeforeRailwayDeployAsync(It.IsAny<Guid>(), It.IsAny<DeploymentTarget>(), It.IsAny<CancellationToken>(), false), Times.Once);
    }

    [Fact]
    public async Task AWebsiteWithAServiceSkipsTheLegacyApiAddressWrite_WhenReferencesWroteIt()
    {
        await using var harness = await Harness.CreateAsync(
            new FakeCoolify(deploymentStatus: "finished"),
            """{"role":"website","framework":"nextjs","rootDirectory":"web"}""",
            withService: true);
        ReferencesWrite(harness, "Settings from references: NEXT_PUBLIC_API_URL <- api's public address (build-time)");

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        harness.Wiring.Verify(w => w.WireWebsiteTargetBeforeDeployAsync(It.IsAny<Guid>(), It.IsAny<DeploymentTarget>(), It.IsAny<CancellationToken>(), true), Times.Once);
        harness.Wiring.Verify(w => w.WireWebsiteTargetBeforeDeployAsync(It.IsAny<Guid>(), It.IsAny<DeploymentTarget>(), It.IsAny<CancellationToken>(), false), Times.Never);
    }
    [Fact]
    public async Task AWebsiteWhoseReferenceWriteFailsGetsTheLegacyApiAddressWrite()
    {
        await using var harness = await Harness.CreateAsync(
            new FakeCoolify(deploymentStatus: "finished"),
            """{"role":"website","framework":"nextjs","rootDirectory":"web"}""",
            withService: true);
        harness.EnvWriter
            .Setup(w => w.WriteAsync(It.IsAny<Project>(), It.IsAny<DeployTarget>(), It.IsAny<Deployment>(), It.IsAny<ProviderCredentials>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ServiceEnvWriteResult(false, [ServiceEnvironmentWriter.CouldNotWriteLine("Coolify did not answer")]));

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        harness.Wiring.Verify(w => w.WireWebsiteTargetBeforeDeployAsync(It.IsAny<Guid>(), It.IsAny<DeploymentTarget>(), It.IsAny<CancellationToken>(), false), Times.Once);
    }
}
