using System.Text.Json;
using DeployAI.Api.Hubs;
using DeployAI.Api.Services;
using DeployAI.Api.Services.AppModel;
using DeployAI.Api.Services.Detection;
using DeployAI.Core.Deployments;
using DeployAI.Core.Deployments.Generation;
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
using FakeCoolify = DeployAI.Tests.Services.DeploymentJobRunnerCommitPinTests.FakeCoolify;
using RecordedRequest = DeployAI.Tests.Services.DeploymentJobRunnerCommitPinTests.RecordedRequest;

namespace DeployAI.Tests.Services;

/// <summary>
/// One deploy, one answer to "how does this app build". The provisioners decide it — where the
/// build runs, which Dockerfile, which port — and the config sync that runs a few lines later in
/// the same deploy is the last thing to reach Coolify before <c>/deploy</c>, so it must send exactly
/// that decision rather than re-deriving its own from the stored target.
/// </summary>
/// <remarks>
/// Two ways it did not (docs/research/deployat-current-detection.md D9 and D11). A Next.js app at
/// <c>apps/web</c> under a target configured at <c>apps</c>: the SSR provisioner moved Coolify's
/// base directory to <c>/apps/web</c>, and the sync moved it straight back to <c>/apps</c>, where
/// there is no Dockerfile. And a .NET server whose Dockerfile DeployAt generates: the target never
/// recorded a Dockerfile path, so the sync resolved Nixpacks before every deploy and undid the
/// Dockerfile build the app was created with. These drive the real job runner, the real Coolify
/// provider over a faked Coolify, and read the last application PATCH before the deploy is queued.
/// </remarks>
public class DeploymentJobRunnerBuildConfigSyncTests
{
    private const string InstanceUrl = "https://coolify.example.com";
    internal const string AppUuid = "app-uuid-1";

    [Fact]
    public async Task ANextJsAppBelowItsConfiguredRootIsBuiltFromTheDirectoryTheProvisionerChose()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(
            coolify,
            """{"role":"website","framework":"next","rootDirectory":"apps"}""");
        harness.Dockerfiles
            .Setup(d => d.EnsureSsrWebsiteDockerfileAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                "apps", It.IsAny<string?>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<string?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<IReadOnlyCollection<string>?>(), It.IsAny<bool>(), It.IsAny<string?>()))
            // What the real generator answers for this layout: the package.json, and so the build
            // context, is one level below the configured directory.
            .ReturnsAsync(new ServerDockerfileResult("apps/web", "/Dockerfile", 3000, DockerfileProvisionOutcome.Created));

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        var sync = LastBuildConfigBeforeDeploy(coolify);
        Assert.Equal("dockerfile", sync.GetProperty("build_pack").GetString());
        Assert.Equal("/apps/web", sync.GetProperty("base_directory").GetString());
        Assert.Equal("/Dockerfile", sync.GetProperty("dockerfile_location").GetString());
        Assert.Equal("3000", sync.GetProperty("ports_exposes").GetString());
    }

    [Fact]
    public async Task TheSsrProvisionersBuildContextIsRecordedOnTheTargetWithoutMovingItsConfiguredRoot()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(
            coolify,
            """{"role":"website","framework":"next","rootDirectory":"apps"}""");
        harness.Dockerfiles
            .Setup(d => d.EnsureSsrWebsiteDockerfileAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<string?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<IReadOnlyCollection<string>?>(), It.IsAny<bool>(), It.IsAny<string?>()))
            .ReturnsAsync(new ServerDockerfileResult("apps/web", "/Dockerfile", 3000, DockerfileProvisionOutcome.Unchanged));

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        var stored = await harness.StoredConfigAsync();
        Assert.Equal("apps", stored.RootDirectory);
        Assert.Equal("/apps/web", stored.BuildContextDirectory);
        Assert.Equal("/Dockerfile", stored.DockerfilePath);
    }

    [Fact]
    public async Task ADotnetServerWithAGeneratedDockerfileStaysOnTheDockerfileBuildPackThroughTheConfigSync()
    {
        // D9. Created with a generated Dockerfile and the Dockerfile build pack, stored with no
        // Dockerfile path -- which is what the wizard persists -- and regenerated on this deploy.
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(
            coolify,
            """{"role":"server","rootDirectory":"api","framework":"dotnet","serviceDirectory":"api"}""");
        BindADotnetUnitAtApi(harness);
        harness.Dockerfiles
            .Setup(p => p.EnsureDockerfileForUnitAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<DeployableUnit>(), It.IsAny<RepositorySnapshot>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>(), It.IsAny<string?>(), It.IsAny<IReadOnlyCollection<string>?>(), It.IsAny<IReadOnlyList<DockerfileProcessStages.ProcessStage>?>()))
            .ReturnsAsync(new ServerDockerfileResult("api", "/Dockerfile", 8080, DockerfileProvisionOutcome.Unchanged));

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        var sync = LastBuildConfigBeforeDeploy(coolify);
        Assert.Equal("dockerfile", sync.GetProperty("build_pack").GetString());
        Assert.Equal("/api", sync.GetProperty("base_directory").GetString());
        Assert.Equal("/Dockerfile", sync.GetProperty("dockerfile_location").GetString());
        Assert.Equal("8080", sync.GetProperty("ports_exposes").GetString());

        var stored = await harness.StoredConfigAsync();
        Assert.Equal("/Dockerfile", stored.DockerfilePath);
        Assert.Equal("/api", stored.BuildContextDirectory);
    }

    [Fact]
    public async Task AServerWhoseOwnDockerfileWasFoundByTheScanKeepsBuildingFromIt()
    {
        // The provisioner's answer is recorded only where DeployAt owns the Dockerfile record. A
        // Dockerfile path the scan found in the repository is the user's choice and is not replaced
        // by the location of a file the provisioner wrote somewhere else.
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(
            coolify,
            """{"role":"server","rootDirectory":"api","framework":"dotnet","dockerfilePath":"docker/api.Dockerfile"}""");
        BindADotnetUnitAtApi(harness);
        harness.Dockerfiles
            .Setup(p => p.EnsureDockerfileForUnitAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<DeployableUnit>(), It.IsAny<RepositorySnapshot>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>(), It.IsAny<string?>(), It.IsAny<IReadOnlyCollection<string>?>(), It.IsAny<IReadOnlyList<DockerfileProcessStages.ProcessStage>?>()))
            .ReturnsAsync(new ServerDockerfileResult("api", "/Dockerfile", 8080, DockerfileProvisionOutcome.Unchanged));

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        var sync = LastBuildConfigBeforeDeploy(coolify);
        Assert.Equal("dockerfile", sync.GetProperty("build_pack").GetString());
        Assert.Equal("docker/api.Dockerfile", sync.GetProperty("dockerfile_location").GetString());
        Assert.Equal("/api", sync.GetProperty("base_directory").GetString());
        Assert.Null((await harness.StoredConfigAsync()).BuildContextDirectory);
    }

    // The shape the legacy server detector recorded when it set a Dockerfile path: the build
    // context is the repository root and the Dockerfile sits in the service's folder. The
    // provisioner's own file is <root>/Dockerfile -- a different file from the one Coolify builds.
    private const string ScanChoseApiDockerfile =
        """{"role":"server","rootDirectory":"","serviceDirectory":"api","framework":"docker","dockerfilePath":"api/Dockerfile","ExposedPort":"8080"}""";

    private static void SetUpRepositoryFile(Harness harness, string path, string gitRef, string? content) =>
        harness.GitHub
            .Setup(g => g.GetFileContentAsync(
                It.IsAny<string>(), "tester", "demo", path, gitRef, It.IsAny<CancellationToken>()))
            .ReturnsAsync(content);

    [Fact]
    public async Task AUsersOwnServerDockerfileFoundByTheScanIsRoutedToThePortItExposes()
    {
        // The scan found api/Dockerfile and it is the user's. The record of it is the user's choice,
        // so the provisioner's answer was never written -- and with it the port. The proxy kept the
        // target's old port (8080 for a .NET server): a healthy container listening on 5000 behind a
        // 502, with nothing in the build log to say why. The provisioner meanwhile looked at the
        // repository root, a different file, and committed its own there: the deploy is re-pinned to
        // that commit, and the port must come from api/Dockerfile as that commit holds it.
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(coolify, ScanChoseApiDockerfile);
        BindADotnetUnitAtApi(harness);
        harness.Dockerfiles
            .Setup(p => p.EnsureDockerfileForUnitAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<DeployableUnit>(), It.IsAny<RepositorySnapshot>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>(), It.IsAny<string?>(), It.IsAny<IReadOnlyCollection<string>?>(), It.IsAny<IReadOnlyList<DockerfileProcessStages.ProcessStage>?>()))
            .ReturnsAsync(new ServerDockerfileResult(
                "", "/Dockerfile", 8080, DockerfileProvisionOutcome.Created, CommitSha: "def456"));
        SetUpRepositoryFile(harness, "api/Dockerfile", "def456", "FROM mcr.microsoft.com/dotnet/aspnet:8.0\nEXPOSE 5000\n");

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        var sync = LastBuildConfigBeforeDeploy(coolify);
        Assert.Equal("5000", sync.GetProperty("ports_exposes").GetString());
        Assert.Equal("api/Dockerfile", sync.GetProperty("dockerfile_location").GetString());

        // Only the port. The Dockerfile path and build context are the scan's, which is the user's.
        var stored = await harness.StoredConfigAsync();
        Assert.Equal("5000", stored.ExposedPort);
        Assert.Equal("api/Dockerfile", stored.DockerfilePath);
        Assert.Null(stored.BuildContextDirectory);
        Assert.Equal("", stored.RootDirectory ?? "");

        Assert.Single(await harness.LogLinesAsync(), line =>
            line == "Routing traffic to port 5000, the port your Dockerfile at api/Dockerfile EXPOSEs.");
    }

    [Fact]
    public async Task AnotherDockerfilesExposeIsNotAppliedToTheOneTheScanChose()
    {
        // The repository root holds the user's own Dockerfile too -- the frontend's, on port 3000.
        // That is the file the provisioner judges ownership by, so its answer is UserOwned with
        // DeclaredPort 3000. Applied to the server, it re-routes a working API to its frontend's port
        // and names api/Dockerfile as the reason. The scan's file has no EXPOSE; the port stays put.
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(coolify, ScanChoseApiDockerfile);
        BindADotnetUnitAtApi(harness);
        harness.Dockerfiles
            .Setup(p => p.EnsureDockerfileForUnitAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<DeployableUnit>(), It.IsAny<RepositorySnapshot>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>(), It.IsAny<string?>(), It.IsAny<IReadOnlyCollection<string>?>(), It.IsAny<IReadOnlyList<DockerfileProcessStages.ProcessStage>?>()))
            .ReturnsAsync(new ServerDockerfileResult(
                "", "/Dockerfile", 3000, DockerfileProvisionOutcome.UserOwned,
                Notice: "Using your Dockerfile at Dockerfile; DeployAt did not change it.",
                DeclaredPort: 3000));
        SetUpRepositoryFile(harness, "api/Dockerfile", "abc123", "FROM mcr.microsoft.com/dotnet/aspnet:8.0\n");

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        Assert.Equal("8080", LastBuildConfigBeforeDeploy(coolify).GetProperty("ports_exposes").GetString());
        Assert.Equal("8080", (await harness.StoredConfigAsync()).ExposedPort);
        Assert.DoesNotContain(
            await harness.LogLinesAsync(),
            line => line.StartsWith("Routing traffic to port", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AUsersOwnServerDockerfileWithNoExposeKeepsItsPort_AndTheDeployLogSaysSo()
    {
        // With no EXPOSE there is no port to read. Writing a guess over the port the target already
        // has would trade a known answer for an invented one. The file is read at the commit the
        // deployment is pinned to (abc123), which is what Coolify builds -- not at branch HEAD.
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(
            coolify,
            """{"role":"server","rootDirectory":"","serviceDirectory":"api","framework":"docker","dockerfilePath":"api/Dockerfile","ExposedPort":"7000"}""");
        SetUpRepositoryFile(harness, "api/Dockerfile", "abc123", "FROM node:20\nCMD [\"node\", \"server.js\"]\n");
        SetUpRepositoryFile(harness, "api/Dockerfile", "main", "FROM node:20\nEXPOSE 9999\n");

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        var sync = LastBuildConfigBeforeDeploy(coolify);
        Assert.Equal("7000", sync.GetProperty("ports_exposes").GetString());

        var stored = await harness.StoredConfigAsync();
        Assert.Equal("7000", stored.ExposedPort);
        Assert.Equal("api/Dockerfile", stored.DockerfilePath);
        Assert.Null(stored.BuildContextDirectory);

        var logLines = await harness.LogLinesAsync();
        Assert.DoesNotContain(logLines, line => line.StartsWith("Routing traffic to port", StringComparison.Ordinal));
        var notice = Assert.Single(logLines, line => line.Contains("no EXPOSE", StringComparison.Ordinal));
        Assert.Contains("api/Dockerfile", notice);
        Assert.Contains("7000", notice);
    }

    [Fact]
    public async Task AScanChosenDockerfileThatCannotBeReadKeepsItsPort_AndTheDeployLogSaysDeployAtCouldNotLook()
    {
        // "Could not look" is not "has no EXPOSE": the deploy log must not tell the user to add a line
        // their file may already have. Nor is it a failed Dockerfile step -- the deploy goes ahead.
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(coolify, ScanChoseApiDockerfile);
        harness.GitHub
            .Setup(g => g.GetFileContentAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), "api/Dockerfile",
                It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("GitHub returned 502"));

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        Assert.Equal("8080", LastBuildConfigBeforeDeploy(coolify).GetProperty("ports_exposes").GetString());
        Assert.Equal("8080", (await harness.StoredConfigAsync()).ExposedPort);

        var logLines = await harness.LogLinesAsync();
        var line = Assert.Single(logLines, l => l.Contains("could not read your Dockerfile at api/Dockerfile", StringComparison.Ordinal));
        Assert.Contains("8080", line);
        Assert.DoesNotContain(logLines, l => l.Contains("no EXPOSE", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AWebsiteIsGeneratedFromTheCommitTheDeploymentIsPinnedTo()
    {
        // DD-1. The harness's deployment is pinned to abc123 and Coolify builds that commit; the
        // package.json the website's Dockerfile is generated from was read at branch HEAD instead.
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(
            coolify,
            """{"role":"website","framework":"next","rootDirectory":"web"}""");
        harness.Dockerfiles
            .Setup(d => d.EnsureSsrWebsiteDockerfileAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<string?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<IReadOnlyCollection<string>?>(), It.IsAny<bool>(), It.IsAny<string?>()))
            .ReturnsAsync(new ServerDockerfileResult("web", "/Dockerfile", 3000, DockerfileProvisionOutcome.Unchanged));

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        harness.Dockerfiles.Verify(d => d.EnsureSsrWebsiteDockerfileAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), "main",
            It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<string?>(),
            It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>(),
            "abc123", It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<IReadOnlyCollection<string>?>(), It.IsAny<bool>(), It.IsAny<string?>()), Times.Once);
    }

    // Doc 14 DD-9 through the real runner: the provisioner's answer about the image reaches the
    // config sync as a health check, and a release that is not gated says so in the deploy log.

    [Fact]
    public async Task ADotnetServerWithTheGeneratedHealthEndpointIsHealthGatedOnIt()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(
            coolify,
            """{"role":"server","rootDirectory":"api","framework":"dotnet","serviceDirectory":"api"}""");
        BindADotnetUnitAtApi(harness);
        harness.Dockerfiles
            .Setup(p => p.EnsureDockerfileForUnitAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<DeployableUnit>(), It.IsAny<RepositorySnapshot>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>(), It.IsAny<string?>(), It.IsAny<IReadOnlyCollection<string>?>(), It.IsAny<IReadOnlyList<DockerfileProcessStages.ProcessStage>?>()))
            .ReturnsAsync(new ServerDockerfileResult(
                "api", "/Dockerfile", 8080, DockerfileProvisionOutcome.Unchanged, HealthCheckPath: "/api/v1/health"));

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        var sync = LastBuildConfigBeforeDeploy(coolify);
        Assert.True(sync.GetProperty("health_check_enabled").GetBoolean());
        Assert.Equal("/api/v1/health", sync.GetProperty("health_check_path").GetString());
        Assert.Equal("8080", sync.GetProperty("health_check_port").GetString());

        // A gated release that fails reads as "the new version never became healthy"; the user needs
        // the path and port it was waiting on to make sense of that.
        var logLines = await harness.LogLinesAsync();
        Assert.DoesNotContain(logLines, line => line.Contains("not health-gated"));
        Assert.Single(logLines, line =>
            line.Contains("Health-gated release") && line.Contains("/api/v1/health") && line.Contains("8080"));
    }

    [Fact]
    public async Task TheHealthEndpointIsLookedForAtTheCommitThisDeploymentIsPinnedTo()
    {
        // The harness's deployment is pinned to abc123. Branch HEAD may have moved since the trigger.
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(
            coolify,
            """{"role":"server","rootDirectory":"api","framework":"dotnet","serviceDirectory":"api"}""");
        BindADotnetUnitAtApi(harness);
        harness.Dockerfiles
            .Setup(p => p.EnsureDockerfileForUnitAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<DeployableUnit>(), It.IsAny<RepositorySnapshot>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>(), It.IsAny<string?>(), It.IsAny<IReadOnlyCollection<string>?>(), It.IsAny<IReadOnlyList<DockerfileProcessStages.ProcessStage>?>()))
            .ReturnsAsync(new ServerDockerfileResult("api", "/Dockerfile", 8080, DockerfileProvisionOutcome.Unchanged));

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        // The unit path reads the health endpoint at the snapshot's commit when it commits nothing.
        harness.Dockerfiles.Verify(p => p.EnsureDockerfileForUnitAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), "main",
            It.IsAny<DeployableUnit>(), It.Is<RepositorySnapshot>(s => s.CommitSha == "abc123"),
            It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>(), It.IsAny<string?>(), It.IsAny<IReadOnlyCollection<string>?>(), It.IsAny<IReadOnlyList<DockerfileProcessStages.ProcessStage>?>()), Times.Once);
    }

    [Fact]
    public async Task AServerWhoseDockerfileStepFailedIsNotToldDeployAtDidNotGenerateItsImage()
    {
        // Coolify still builds the DeployAt Dockerfile recorded on the target from an earlier deploy;
        // only this deploy's step failed. Off is right -- the stated reason was not.
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(
            coolify,
            """{"role":"server","rootDirectory":"api","framework":"dotnet","serviceDirectory":"api","dockerfilePath":"/Dockerfile","buildContextDirectory":"/api"}""");
        BindADotnetUnitAtApi(harness);
        harness.Dockerfiles
            .Setup(p => p.EnsureDockerfileForUnitAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<DeployableUnit>(), It.IsAny<RepositorySnapshot>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>(), It.IsAny<string?>(), It.IsAny<IReadOnlyCollection<string>?>(), It.IsAny<IReadOnlyList<DockerfileProcessStages.ProcessStage>?>()))
            .ThrowsAsync(new HttpRequestException("GitHub returned 502"));

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        var sync = LastBuildConfigBeforeDeploy(coolify);
        Assert.False(sync.GetProperty("health_check_enabled").GetBoolean());
        var gateLine = Assert.Single(await harness.LogLinesAsync(), line => line.Contains("not health-gated"));
        Assert.Contains("failed", gateLine);
        Assert.DoesNotContain("did not generate", gateLine);
    }

    [Fact]
    public async Task AWebsiteOnDeployAtsDockerfileIsHealthGatedOnItsRoot()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(
            coolify,
            """{"role":"website","framework":"next","rootDirectory":"web"}""");
        harness.Dockerfiles
            .Setup(d => d.EnsureSsrWebsiteDockerfileAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<string?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<IReadOnlyCollection<string>?>(), It.IsAny<bool>(), It.IsAny<string?>()))
            .ReturnsAsync(new ServerDockerfileResult(
                "web", "/Dockerfile", 3000, DockerfileProvisionOutcome.Created, HealthCheckPath: "/"));

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        var sync = LastBuildConfigBeforeDeploy(coolify);
        Assert.True(sync.GetProperty("health_check_enabled").GetBoolean());
        Assert.Equal("/", sync.GetProperty("health_check_path").GetString());
        Assert.Equal("3000", sync.GetProperty("health_check_port").GetString());
    }

    [Fact]
    public async Task AWebsiteBuiltFromTheUsersOwnDockerfileIsNotHealthGated_AndTheDeployLogSaysWhy()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(
            coolify,
            """{"role":"website","framework":"next","rootDirectory":"web"}""");
        harness.Dockerfiles
            .Setup(d => d.EnsureSsrWebsiteDockerfileAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<string?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<IReadOnlyCollection<string>?>(), It.IsAny<bool>(), It.IsAny<string?>()))
            .ReturnsAsync(new ServerDockerfileResult(
                "web", "/Dockerfile", 4000, DockerfileProvisionOutcome.UserOwned,
                Notice: "Using your Dockerfile at web/Dockerfile; DeployAt did not change it."));

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        var sync = LastBuildConfigBeforeDeploy(coolify);
        Assert.False(sync.GetProperty("health_check_enabled").GetBoolean());
        Assert.False(sync.TryGetProperty("health_check_path", out _));
        Assert.Single(await harness.LogLinesAsync(), line => line.Contains("not health-gated"));
    }

    [Fact]
    public async Task AComposeAppGetsNoHealthCheckFieldsAndNoHealthGateLine()
    {
        // Coolify stops a compose app's containers before starting the new ones and ignores its own
        // health check for them; that downtime is a separate item (doc 14), not this one.
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(
            coolify,
            """{"role":"website","framework":"angular","rootDirectory":"client","composeFileLocation":"docker-compose.coolify.yml"}""");

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        var sync = LastBuildConfigBeforeDeploy(coolify);
        Assert.Equal("dockercompose", sync.GetProperty("build_pack").GetString());
        Assert.DoesNotContain(
            sync.EnumerateObject(),
            property => property.Name.StartsWith("health_check", StringComparison.Ordinal));
        Assert.DoesNotContain(await harness.LogLinesAsync(), line => line.Contains("health-gated"));
    }

    // Plan item 1.22: the sync is built from the unit detection bound to the target, not from the
    // stored target alone. D12: a user's Dockerfile at apps/api/Dockerfile whose COPY lines need
    // packages/shared was built from the configured apps/api, where packages/ is not in the context.

    private const string NodeServerAtAppsApi = """{"role":"server","rootDirectory":"apps/api","framework":"node"}""";

    private static readonly Evidence CopyNeedsShared =
        new("apps/api/Dockerfile", "its COPY lines need packages/shared", "test", EvidenceTiers.OwnManifest);

    private static DeployableUnit UserDockerfileUnit(string context = "", string dockerfile = "apps/api/Dockerfile")
    {
        DetectedValue<string> Str(string value) => DetectedValue<string>.Detected(value, 0.95, CopyNeedsShared);
        DetectedValue<string> NotHere() => DetectedValue<string>.NotApplicable("a Dockerfile build");
        return new DeployableUnit(
            "apps/api",
            UnitRole.Server,
            Str("node"),
            DetectedValue<string>.Defaulted("20", "current LTS"),
            new DetectedBuild(
                DetectedValue<Builder>.Detected(Builder.UserDockerfile, 0.95, CopyNeedsShared),
                Str(context),
                Str("apps/api"),
                NotHere(),
                NotHere(),
                NotHere(),
                Str(dockerfile)),
            new DetectedRun(NotHere(), DetectedValue<int>.NotApplicable("no EXPOSE"), DetectedValue<string>.Defaulted("/", "root")),
            0.95,
            "apps/api/package.json");
    }

    /// <summary>A single .NET web project at <c>api/</c>, detected at the pinned commit and bound to the
    /// server: only a bound .NET unit gets a generated Dockerfile (plan item 1.41).</summary>
    internal static TargetDetection DotnetUnitAtApi()
    {
        var snapshot = DeployAI.Tests.Detection.SnapshotFixture.Repo("tester/demo")
            .At("abc123")
            .File("api/Api.csproj", DeployAI.Tests.Detection.DotnetWorkspaceMapperTests.Web())
            .Build();
        var result = new DeployAI.Infrastructure.Detection.DetectionPipeline().Detect(snapshot, []);
        return new TargetDetection(snapshot, result, Assert.Single(result.Deployables, d => d.AppRoot == "api"), null, false);
    }

    private static void BindADotnetUnitAtApi(Harness harness) =>
        harness.Detection
            .Setup(d => d.DetectForTargetAsync(It.IsAny<Project>(), It.IsAny<DeployTarget>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(DotnetUnitAtApi());

    private static void BindUnit(Harness harness, DeployableUnit unit) =>
        harness.Detection
            .Setup(d => d.DetectForTargetAsync(It.IsAny<Project>(), It.IsAny<DeployTarget>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TargetDetection(null, null, unit, null, false));

    [Fact]
    public async Task AUsersDockerfileThatNeedsTheRepositoryRootIsBuiltFromTheRoot_NotTheConfiguredFolder()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(coolify, NodeServerAtAppsApi);
        BindUnit(harness, UserDockerfileUnit());

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        var sync = LastBuildConfigBeforeDeploy(coolify);
        Assert.Equal("dockerfile", sync.GetProperty("build_pack").GetString());
        Assert.Equal("/", sync.GetProperty("base_directory").GetString());
        Assert.Equal("/apps/api/Dockerfile", sync.GetProperty("dockerfile_location").GetString());
        Assert.False(sync.GetProperty("is_static").GetBoolean());

        Assert.Single(await harness.LogLinesAsync(), line =>
            line.StartsWith("Coolify builds apps/api/Dockerfile from the repository root", StringComparison.Ordinal) &&
            line.Contains("packages/shared", StringComparison.Ordinal));

        // Per deploy (DD-7): the next deploy decides again from the commit it builds.
        var stored = await harness.StoredConfigAsync();
        Assert.Equal("apps/api", stored.RootDirectory);
        Assert.Null(stored.BuildContextDirectory);
        Assert.Null(stored.DockerfilePath);
    }

    [Fact]
    public async Task AWebsitesSyncAsksDetectionAboutThePinnedCommit()
    {
        // The website path had no detection call of its own at the sync; the bound unit is read at
        // the commit Coolify builds (abc123), never at branch HEAD.
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(
            coolify,
            """{"role":"website","framework":"html","rootDirectory":"site"}""");

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        harness.Detection.Verify(
            d => d.DetectForTargetAsync(It.IsAny<Project>(), It.IsAny<DeployTarget>(), "abc123", It.IsAny<CancellationToken>()),
            Times.AtLeastOnce);
        harness.Detection.Verify(
            d => d.DetectForTargetAsync(It.IsAny<Project>(), It.IsAny<DeployTarget>(), "main", It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task DetectionThatThrowsAtTheSyncSendsTheSameRequestAsBefore()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(coolify, NodeServerAtAppsApi);
        harness.Detection
            .Setup(d => d.DetectForTargetAsync(It.IsAny<Project>(), It.IsAny<DeployTarget>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("GitHub returned 502"));

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        var sync = LastBuildConfigBeforeDeploy(coolify);
        Assert.Equal("nixpacks", sync.GetProperty("build_pack").GetString());
        Assert.Equal("/apps/api", sync.GetProperty("base_directory").GetString());
        Assert.False(sync.TryGetProperty("dockerfile_location", out _));
        Assert.False(sync.TryGetProperty("is_static", out _));
    }

    [Fact]
    public async Task ABuildTheProvisionerRecordedThisDeployIsNotOverriddenByTheUnit()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(
            coolify,
            """{"role":"server","rootDirectory":"api","framework":"dotnet","serviceDirectory":"api"}""");
        BindADotnetUnitAtApi(harness);
        harness.Dockerfiles
            .Setup(p => p.EnsureDockerfileForUnitAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<DeployableUnit>(), It.IsAny<RepositorySnapshot>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>(), It.IsAny<string?>(), It.IsAny<IReadOnlyCollection<string>?>(), It.IsAny<IReadOnlyList<DockerfileProcessStages.ProcessStage>?>()))
            .ReturnsAsync(new ServerDockerfileResult("api", "/Dockerfile", 8080, DockerfileProvisionOutcome.Unchanged));

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        var sync = LastBuildConfigBeforeDeploy(coolify);
        Assert.Equal("dockerfile", sync.GetProperty("build_pack").GetString());
        Assert.Equal("/api", sync.GetProperty("base_directory").GetString());
        Assert.Equal("/Dockerfile", sync.GetProperty("dockerfile_location").GetString());
        Assert.DoesNotContain(await harness.LogLinesAsync(), line => line.StartsWith("Coolify builds", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AStoredWizardStaticPackDoesNotSendABuildTheUserAddedACommandToTheStaticPack()
    {
        // The wizard's coolifyBuildPack was decided at creation. A site created static that later got
        // a build command would be copied unbuilt into nginx if that answer were sent at the sync.
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(
            coolify,
            """{"role":"server","framework":"node","rootDirectory":"web","outputDirectory":"dist","buildCommand":"npm run build","coolifyBuildPack":"static"}""");

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        Assert.Equal("nixpacks", LastBuildConfigBeforeDeploy(coolify).GetProperty("build_pack").GetString());
    }

    [Fact]
    public async Task TheServersRepositoryChecksReadThePinnedCommit_NotBranchHead()
    {
        // DD-1. The harness's deployment is pinned to abc123; main may have moved since the trigger.
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(coolify, NodeServerAtAppsApi);

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        harness.RequiredConfiguration.Verify(
            c => c.CheckAsync(It.IsAny<Project>(), It.IsAny<DeployTarget>(), "abc123", It.IsAny<CancellationToken>()), Times.Once);
        harness.Storage.Verify(
            s => s.EnsureAsync(It.IsAny<Project>(), It.IsAny<DeployTarget>(), "abc123", It.IsAny<CancellationToken>()), Times.Once);
        harness.Databases.Verify(
            d => d.EnsureFromRepoAsync(It.IsAny<Project>(), It.IsAny<DeployTarget>(), "abc123", It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Once);
    }

    /// <summary>
    /// A compose app's one target carries the website role, and the database ensure ran only for the
    /// server role -- so the plan told Internhub (2026-12-11) "we'll set that up too" about the Postgres
    /// its API needs, and no deploy ever created it. The compose target holds the API, so it gets the
    /// database ensure every deploy, like a server.
    /// </summary>
    [Fact]
    public async Task AComposeDeploy_EnsuresTheDatabaseItsApiNeeds()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(
            coolify,
            """{"role":"website","framework":"angular","rootDirectory":"web","composeFileLocation":"docker-compose.coolify.yml","composeServerDirectory":"api","composeServerFramework":"dotnet"}""");

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        harness.Databases.Verify(
            d => d.EnsureFromRepoAsync(It.IsAny<Project>(), It.IsAny<DeployTarget>(), "abc123", It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Once);
    }

    /// <summary>
    /// The Next.js test app (2026-12-15) runs its own API routes against Postgres, Redis and a bucket, and is
    /// one website target with no server beside it. The database and storage ensures ran only for a server
    /// or compose target, so nothing it needed would ever have been created.
    /// </summary>
    [Fact]
    public async Task AServerRenderedSiteWithNoServer_EnsuresItsDatabasesAndStorage()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(coolify, """{"role":"website","framework":"next","rootDirectory":""}""");

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        harness.Databases.Verify(
            d => d.EnsureFromRepoAsync(It.IsAny<Project>(), It.IsAny<DeployTarget>(), "abc123", It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Once);
        harness.Storage.Verify(
            s => s.EnsureAsync(It.IsAny<Project>(), It.IsAny<DeployTarget>(), "abc123", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AStaticSite_EnsuresNoDatabaseOrStorage()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(coolify, """{"role":"website","framework":"vite","rootDirectory":""}""");

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        harness.Databases.Verify(
            d => d.EnsureFromRepoAsync(It.IsAny<Project>(), It.IsAny<DeployTarget>(), It.IsAny<string>(), It.IsAny<CancellationToken>(), It.IsAny<bool>()), Times.Never);
        harness.Storage.Verify(
            s => s.EnsureAsync(It.IsAny<Project>(), It.IsAny<DeployTarget>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private const string DotnetCompose =
        """{"role":"website","framework":"angular","rootDirectory":"web","composeFileLocation":"docker-compose.coolify.yml","composeServerDirectory":"api","composeServerFramework":"dotnet"}""";

    /// <summary>
    /// Internhub (2026-12-11) commits <c>"AllowedHosts": "localhost"</c>, so its API answered every request
    /// to its real address with "400 Invalid Hostname" while the deploy said success. Behind Coolify's proxy
    /// only the app's own domains reach it, so DeployAt opens host filtering on every .NET deploy.
    /// </summary>
    [Fact]
    public async Task ADotnetDeploy_OpensHostFiltering_SoItsRealAddressIsNotRefused()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(coolify, DotnetCompose);
        var upserts = ManageEnvVars(harness, []);

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        var hosts = Assert.Single(upserts, u => u.Key == "AllowedHosts");
        Assert.Equal("*", hosts.Value);
        Assert.Contains(await harness.LogLinesAsync(), line => line.StartsWith("Set AllowedHosts to *"));
    }

    /// <summary>
    /// Internhub (2026-12-11): a compose app's .NET Dockerfile was never regenerated, so it never gained the
    /// migration step and its new database stayed empty. Its update is offered by pull request, and the
    /// deploy log names it; the deployed branch is never committed to.
    /// </summary>
    [Fact]
    public async Task ADotnetComposeDeploy_OffersItsServerDockerfileByPullRequest_AndSaysSo()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(coolify, DotnetCompose);
        // As live: the compose target itself binds to its website half; detection also found the API at
        // the compose server directory, which is the unit whose Dockerfile this is about.
        var detected = DotnetUnitAtApi();
        harness.Detection
            .Setup(d => d.DetectForTargetAsync(It.IsAny<Project>(), It.IsAny<DeployTarget>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TargetDetection(detected.Snapshot, detected.Result, null, "the website half", false));
        harness.Detection
            .Setup(d => d.DetectAsync(It.IsAny<Project>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProjectDetection(detected.Snapshot, detected.Result, null));
        harness.Dockerfiles
            .Setup(p => p.ProposeDockerfileForUnitAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<DeployableUnit>(), It.IsAny<RepositorySnapshot>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync(new ServerDockerfileResult("", "/Dockerfile", 8080, DockerfileProvisionOutcome.Proposed)
            {
                PullRequestNumber = 3,
                PullRequestUrl = "https://github.com/o/r/pull/3"
            });

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        harness.Dockerfiles.Verify(p => p.EnsureDockerfileForUnitAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<DeployableUnit>(), It.IsAny<RepositorySnapshot>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>(),
            It.IsAny<string?>(), It.IsAny<IReadOnlyCollection<string>?>(), It.IsAny<IReadOnlyList<DockerfileProcessStages.ProcessStage>?>()), Times.Never);
        Assert.Contains(await harness.LogLinesAsync(), line => line.Contains("https://github.com/o/r/pull/3"));
    }

    /// <summary>
    /// Internhub (2026-12-15): the compose app's API could not reach the database DeployAt created for it,
    /// because compose containers ran only on the app's own network. Every compose deploy now joins them
    /// to the server's network, and says so.
    /// </summary>
    [Fact]
    public async Task AComposeDeploy_JoinsItsContainersToTheServersNetwork_AndSaysSo()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(coolify, DotnetCompose);

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        Assert.Contains(coolify.Requests, r => r.IsPatch && r.Body is not null &&
            r.Body.Contains("\"connect_to_docker_network\":true", StringComparison.Ordinal));
        Assert.Contains(await harness.LogLinesAsync(), line => line.Contains("server's network", StringComparison.Ordinal));
    }

    /// <summary>
    /// The notes test app (2026-12-15): Coolify kept the proxy labels it saved when the site was created on
    /// port 80, after the site moved to 3000, and the healthy site answered 502. Every non-compose deploy now
    /// corrects the port in the saved labels before Coolify deploys, and says so.
    /// </summary>
    [Fact]
    public async Task ADeploy_CorrectsAProxyPortThatNoLongerMatchesTheApp_BeforeDeploying_AndSaysSo()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        var stale = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(
            "traefik.enable=true\ntraefik.http.services.http-0-app.loadbalancer.server.port=80"));
        coolify.ApplicationExtraJson = $"\"ports_exposes\":\"3000\",\"custom_labels\":\"{stale}\"";
        await using var harness = await Harness.CreateAsync(coolify, NodeServerAtAppsApi);

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        var repair = coolify.IndexOf(r => r.IsPatch && r.Body is not null && r.Body.Contains("\"custom_labels\"", StringComparison.Ordinal));
        Assert.True(repair >= 0, coolify.Describe());
        Assert.True(repair < coolify.IndexOf(r => r.Path.EndsWith("/deploy", StringComparison.Ordinal)));
        Assert.Contains(await harness.LogLinesAsync(), line => line.Contains("port 80", StringComparison.Ordinal) && line.Contains("3000", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ADotnetDeploy_LeavesAnAllowedHostsTheAppAlreadyHas()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(coolify, DotnetCompose);
        var upserts = ManageEnvVars(harness,
            [new ProviderEnvVar("env-h", "AllowedHosts", "app.example.com", ProviderEnvVarTypes.Plain, [], false)]);

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        Assert.DoesNotContain(upserts, u => u.Key == "AllowedHosts");
    }

    [Fact]
    public async Task ANodeDeploy_IsNotGivenAllowedHosts()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(coolify, NodeServerAtAppsApi);
        var upserts = ManageEnvVars(harness, []);

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        Assert.DoesNotContain(upserts, u => u.Key == "AllowedHosts");
    }

    // Plan item 1.26: the static preflight and the "repository changed since you chose this" notice,
    // in the deploy log before Coolify's build log. Advisory: the deploy is queued either way.

    private static RepositorySnapshot ApiRepo(string dockerfile) => DeployAI.Tests.Detection.SnapshotFixture.Repo("o/r")
        .At("abc123")
        .File("apps/api/Dockerfile", dockerfile)
        .File("apps/api/package.json", "{}")
        .File("packages/shared/index.js", "")
        .Build();

    private static void BindUnitAt(Harness harness, DeployableUnit unit, RepositorySnapshot snapshot, params SpecOverride[] overrides) =>
        harness.Detection
            .Setup(d => d.DetectForTargetAsync(It.IsAny<Project>(), It.IsAny<DeployTarget>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TargetDetection(
                snapshot,
                new DetectionResult(snapshot.CommitSha, 2, [], [], [unit], [], overrides, false, []),
                unit,
                null,
                false));

    [Fact]
    public async Task ADockerfileCopyingAPathTheRepositoryDoesNotHave_IsAPreflightLine_AndStillDeploys()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(coolify, NodeServerAtAppsApi);
        BindUnitAt(harness, UserDockerfileUnit(), ApiRepo("FROM node:20\nCOPY packages/missing ./shared\nCOPY apps/api/package.json ./\n"));

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        // Throws when the deploy was never queued.
        LastBuildConfigBeforeDeploy(coolify);
        Assert.Single(await harness.LogLinesAsync(), line =>
            line == "Preflight: apps/api/Dockerfile copies packages/missing, which is not in its build context (the repository root); the build will fail on that COPY.");
    }

    [Fact]
    public async Task DetectionThatThrows_LogsNoPreflightLine_AndStillDeploys()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(coolify, NodeServerAtAppsApi);
        harness.Detection
            .Setup(d => d.DetectForTargetAsync(It.IsAny<Project>(), It.IsAny<DeployTarget>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("GitHub returned 502"));

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        LastBuildConfigBeforeDeploy(coolify);
        Assert.DoesNotContain(await harness.LogLinesAsync(), line => line.StartsWith("Preflight", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AChoiceTheRepositoryChangedUnder_IsNoticedInTheDeployLog()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(coolify, NodeServerAtAppsApi);
        var unit = UserDockerfileUnit();
        unit = unit with
        {
            Build = unit.Build with
            {
                DockerfilePath = DetectedValue<string>.UserSet("apps/api/Dockerfile", [CopyNeedsShared], changedSinceChosen: true),
            },
        };
        BindUnitAt(
            harness,
            unit,
            ApiRepo("FROM node:20\nCOPY packages/shared ./shared\nCOPY apps/api/package.json ./\n"),
            new SpecOverride("apps/api", SpecOverrideFields.DockerfilePath, "apps/api/Dockerfile", "old", "user", DateTimeOffset.UnixEpoch));

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        LastBuildConfigBeforeDeploy(coolify);
        var lines = await harness.LogLinesAsync();
        Assert.Single(lines, line =>
            line.StartsWith("You chose apps/api/Dockerfile for the Dockerfile path of apps/api; the repository changed since you chose this (", StringComparison.Ordinal) &&
            line.Contains(CopyNeedsShared.Fact, StringComparison.Ordinal));
        Assert.DoesNotContain(lines, line => line.StartsWith("Preflight", StringComparison.Ordinal));
    }

    // Plan item 2.7: the gate reaches a Nixpacks app that declares a health path, with curl
    // guaranteed in its image, and a user's Dockerfile only on a path the user set. Coolify runs the
    // check inside the container with curl or wget and fails a release whose image has neither, so a
    // Nixpacks image -- which carries neither by default -- is gated only once NIXPACKS_APT_PKGS says
    // curl, and never on a deploy where DeployAt could not make sure of that.

    private const string NodeServerAtApi = """{"role":"server","rootDirectory":"api","framework":"node"}""";

    private const string AptPackages = "NIXPACKS_APT_PKGS";

    private static DeployableUnit NixpacksUnitDeclaringHealthz() =>
        ReleaseHealthGateTests.Unit(Builder.Nixpacks, ReleaseHealthGateTests.Declared("/healthz"));

    /// <summary>
    /// Env-var management over <paramref name="existing"/>, recording every upsert;
    /// <paramref name="upsertFails"/> makes the NIXPACKS_APT_PKGS write throw.
    /// </summary>
    private static List<UpsertProviderEnvVarRequest> ManageEnvVars(
        Harness harness, IReadOnlyList<ProviderEnvVar> existing, bool upsertFails = false, List<string>? deletes = null)
    {
        var upserts = new List<UpsertProviderEnvVarRequest>();
        var management = new Mock<IProviderManagement>();
        management
            .Setup(m => m.DeleteEnvVarAsync(It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback((ProviderCredentials _, string _, string id, CancellationToken _) => deletes?.Add(id))
            .Returns(Task.CompletedTask);
        management
            .Setup(m => m.ListEnvVarsAsync(It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(existing);
        management
            .Setup(m => m.UpsertEnvVarAsync(It.IsAny<ProviderCredentials>(), It.IsAny<string>(), It.IsAny<UpsertProviderEnvVarRequest>(), It.IsAny<CancellationToken>()))
            .Returns((ProviderCredentials _, string _, UpsertProviderEnvVarRequest request, CancellationToken _) =>
            {
                upserts.Add(request);
                if (upsertFails && request.Key == AptPackages)
                {
                    throw new HttpRequestException("Coolify returned 500");
                }

                return Task.FromResult(new ProviderEnvVar("env-1", request.Key, request.Value, request.Type, [], false));
            });
        harness.Management.Setup(f => f.GetManagement(It.IsAny<string>())).Returns(management.Object);
        return upserts;
    }

    private static ProviderEnvVar AptVar(string value) =>
        new("env-apt", AptPackages, value, ProviderEnvVarTypes.BuildTime, [], false, IsBuildTime: true);

    [Fact]
    public async Task ANixpacksAppThatDeclaresAHealthPathIsHealthGated_AndCurlIsAddedToItsBuildPackages()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(coolify, NodeServerAtApi);
        BindUnit(harness, NixpacksUnitDeclaringHealthz());
        var upserts = ManageEnvVars(harness, []);

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        var sync = LastBuildConfigBeforeDeploy(coolify);
        Assert.Equal("nixpacks", sync.GetProperty("build_pack").GetString());
        Assert.True(sync.GetProperty("health_check_enabled").GetBoolean());
        Assert.Equal("/healthz", sync.GetProperty("health_check_path").GetString());
        Assert.Equal("3000", sync.GetProperty("health_check_port").GetString());

        var apt = Assert.Single(upserts, u => u.Key == AptPackages);
        Assert.Equal("curl", apt.Value);
        Assert.Equal(ProviderEnvVarTypes.BuildTime, apt.Type);

        var lines = await harness.LogLinesAsync();
        Assert.Single(lines, line =>
            line == "Added curl to this app's Nixpacks packages so Coolify can run the health check inside the container.");
        Assert.Single(lines, line =>
            line.StartsWith("Health-gated release:", StringComparison.Ordinal) && line.Contains("(declared in render.yaml)"));
    }

    [Fact]
    public async Task CurlIsAddedBesideTheUsersOwnNixpacksPackages_NeverInPlaceOfThem()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(coolify, NodeServerAtApi);
        BindUnit(harness, NixpacksUnitDeclaringHealthz());
        var upserts = ManageEnvVars(harness, [AptVar("ffmpeg")]);

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        var apt = Assert.Single(upserts, u => u.Key == AptPackages);
        Assert.Equal("ffmpeg curl", apt.Value);
        Assert.Equal(ProviderEnvVarTypes.BuildTime, apt.Type);
        Assert.True(LastBuildConfigBeforeDeploy(coolify).GetProperty("health_check_enabled").GetBoolean());
    }

    [Fact]
    public async Task RuntimeOnlyNixpacksPackagesAreRewrittenBuildTime_BecauseTheBuildNeverSeesThem()
    {
        // Coolify's update path cannot promote a runtime-only record to build-time, so an upsert alone
        // would leave curl out of the image while the gate waited on it.
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(coolify, NodeServerAtApi);
        BindUnit(harness, NixpacksUnitDeclaringHealthz());
        var deletes = new List<string>();
        var upserts = ManageEnvVars(harness, [AptVar("curl") with { IsBuildTime = false }], deletes: deletes);

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        Assert.Equal(["env-apt"], deletes);
        var apt = Assert.Single(upserts, u => u.Key == AptPackages);
        Assert.Equal("curl", apt.Value);
        Assert.Equal(ProviderEnvVarTypes.BuildTime, apt.Type);
    }

    [Fact]
    public async Task NixpacksPackagesThatAlreadyHaveCurlAreLeftAlone()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(coolify, NodeServerAtApi);
        BindUnit(harness, NixpacksUnitDeclaringHealthz());
        var upserts = ManageEnvVars(harness, [AptVar("curl ffmpeg")]);

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        Assert.DoesNotContain(upserts, u => u.Key == AptPackages);
        Assert.True(LastBuildConfigBeforeDeploy(coolify).GetProperty("health_check_enabled").GetBoolean());
        Assert.DoesNotContain(await harness.LogLinesAsync(), line => line.StartsWith("Added curl", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ANixpacksAppWhoseCurlCouldNotBeAddedIsNotGated_AndTheLogSaysWhy()
    {
        // An image that may lack curl must never be gated: every release would fail its check.
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(coolify, NodeServerAtApi);
        BindUnit(harness, NixpacksUnitDeclaringHealthz());
        ManageEnvVars(harness, [], upsertFails: true);

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        var sync = LastBuildConfigBeforeDeploy(coolify);
        Assert.False(sync.GetProperty("health_check_enabled").GetBoolean());
        Assert.False(sync.TryGetProperty("health_check_path", out _));

        var lines = await harness.LogLinesAsync();
        var gateLine = Assert.Single(lines, line => line.Contains("not health-gated"));
        Assert.Contains("curl", gateLine);
        Assert.DoesNotContain(lines, line => line.StartsWith("Health-gated release:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AUsersDockerfileIsHealthGatedOnAPathTheUserSet_WithNoNixpacksPackageWritten()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(coolify, NodeServerAtAppsApi);
        var unit = UserDockerfileUnit();
        unit = unit with
        {
            Run = unit.Run with
            {
                HealthPath = ReleaseHealthGateTests.SetByTheUser("/ready"),
                Port = DetectedValue<int>.Detected(4000, 0.95, CopyNeedsShared),
            },
        };
        BindUnit(harness, unit);
        var upserts = ManageEnvVars(harness, []);

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        var sync = LastBuildConfigBeforeDeploy(coolify);
        Assert.Equal("dockerfile", sync.GetProperty("build_pack").GetString());
        Assert.True(sync.GetProperty("health_check_enabled").GetBoolean());
        Assert.Equal("/ready", sync.GetProperty("health_check_path").GetString());
        Assert.Equal("4000", sync.GetProperty("health_check_port").GetString());
        Assert.DoesNotContain(upserts, u => u.Key == AptPackages);
        Assert.Single(await harness.LogLinesAsync(), line =>
            line.StartsWith("Health-gated release:", StringComparison.Ordinal) && line.Contains("curl or wget"));
    }

    // Plan item 2.19. Every detector Defaults its Nixpacks builder, and CoolifyUnitBuild.From builds
    // only from a Detected or UserSet one, so no Rails, Laravel, Prisma, Django or Alembic release ever
    // reached 2.5's wrapper on Coolify: the sync sent the stored start unwrapped and the new container
    // met an unmigrated database. The wrapper now keys off the pack the sync itself resolves.

    private const string PrismaMigrate = "npx prisma migrate deploy";
    private const string NodeStart = "npm run start";

    private static readonly Evidence PrismaEvidence =
        new("api/package.json", "prisma is a dependency with a migrations folder", "node", EvidenceTiers.OwnManifest);

    private static DeployableUnit DefaultedNixpacksNodeUnit(DetectedValue<string>? release, DetectedValue<string>? start = null)
    {
        DetectedValue<string> Str(string value) => DetectedValue<string>.Detected(value, 0.95, PrismaEvidence);
        DetectedValue<string> NotHere() => DetectedValue<string>.NotApplicable("not used in this test");
        return new DeployableUnit(
            "api",
            UnitRole.Server,
            Str("express"),
            DetectedValue<string>.Defaulted("20", "current LTS"),
            new DetectedBuild(
                DetectedValue<Builder>.Defaulted(Builder.Nixpacks, "no Dockerfile was found, so Nixpacks builds it"),
                Str("api"),
                Str("api"),
                NotHere(),
                NotHere(),
                NotHere(),
                NotHere()),
            new DetectedRun(
                start ?? Str(NodeStart),
                DetectedValue<int>.Detected(3000, 0.9, PrismaEvidence),
                NotHere(),
                release),
            0.95,
            "api/package.json");
    }

    private static DetectedValue<string> DetectedPrismaRelease() =>
        DetectedValue<string>.Detected(PrismaMigrate, 0.95, PrismaEvidence);

    private static string? StringOrNull(JsonElement sync, string property) =>
        sync.TryGetProperty(property, out var value) ? value.GetString() : null;

    [Fact]
    public async Task ADefaultedNixpacksRailsUnit_IsStartedBehindItsMigration()
    {
        var snapshot = DeployAI.Tests.Detection.Corpus.DetectionCorpus.Get("ruby-rails").Tree().Build();
        var unit = Assert.Single(new DeployAI.Infrastructure.Detection.DetectionPipeline().Detect(snapshot, []).Deployables);
        Assert.Equal(DetectionStatus.Defaulted, unit.Build.Builder.Status);

        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(coolify, """{"role":"server","rootDirectory":"","framework":"rails"}""");
        BindUnitAt(harness, unit, snapshot);

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        var sync = LastBuildConfigBeforeDeploy(coolify);
        Assert.Equal(
            ReleaseCommandWrapper.Wrap("bundle exec rails db:migrate", "bundle exec rails server -b 0.0.0.0"),
            StringOrNull(sync, "start_command"));
        Assert.Equal("nixpacks", StringOrNull(sync, "build_pack"));
        // Only the start moves: the base directory, install and build stay what the target sends.
        Assert.Null(StringOrNull(sync, "base_directory"));
        Assert.Null(StringOrNull(sync, "install_command"));
        Assert.Null(StringOrNull(sync, "build_command"));

        Assert.Single(await harness.LogLinesAsync(), line =>
            line.StartsWith("Coolify builds this app with Nixpacks, the build pack it is already on", StringComparison.Ordinal) &&
            line.Contains("Before the new version starts it runs bundle exec rails db:migrate", StringComparison.Ordinal));

        // Per deploy (DD-7): the wrapped command is never written back to the target.
        Assert.Null((await harness.StoredConfigAsync()).StartCommand);
    }

    [Fact]
    public async Task ADefaultedNixpacksNodeUnitWithAPrismaRelease_IsStartedBehindIt()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(coolify, NodeServerAtApi);
        BindUnit(harness, DefaultedNixpacksNodeUnit(DetectedPrismaRelease()));

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        var sync = LastBuildConfigBeforeDeploy(coolify);
        Assert.Equal("nixpacks", StringOrNull(sync, "build_pack"));
        Assert.Equal("/api", StringOrNull(sync, "base_directory"));
        Assert.Equal(ReleaseCommandWrapper.Wrap(PrismaMigrate, NodeStart), StringOrNull(sync, "start_command"));
        Assert.Single(await harness.LogLinesAsync(), line =>
            line == "Coolify builds this app with Nixpacks, the build pack it is already on (detected at abc123)."
                    + $" Before the new version starts it runs {PrismaMigrate} (prisma is a dependency with a migrations folder);"
                    + " if that fails, the new version does not start.");
    }

    [Fact]
    public async Task TheConfiguredStartCommand_IsTheOneWrapped()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(
            coolify,
            """{"role":"server","rootDirectory":"api","framework":"node","startCommand":"node dist/main.js"}""");
        BindUnit(harness, DefaultedNixpacksNodeUnit(DetectedPrismaRelease()));

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        Assert.Equal(
            ReleaseCommandWrapper.Wrap(PrismaMigrate, "node dist/main.js"),
            StringOrNull(LastBuildConfigBeforeDeploy(coolify), "start_command"));
        Assert.Equal("node dist/main.js", (await harness.StoredConfigAsync()).StartCommand);
    }

    [Fact]
    public async Task AStaticTarget_IsNotGivenAWrappedStart()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(
            coolify,
            """{"role":"server","rootDirectory":"api","framework":"node","outputDirectory":"dist"}""");
        BindUnit(harness, DefaultedNixpacksNodeUnit(DetectedPrismaRelease()));

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        var sync = LastBuildConfigBeforeDeploy(coolify);
        Assert.Equal("static", StringOrNull(sync, "build_pack"));
        Assert.Null(StringOrNull(sync, "start_command"));
        Assert.DoesNotContain(await harness.LogLinesAsync(), line => line.Contains("with Nixpacks, the build pack", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ARecordedDockerfileBuild_IsNotGivenAWrappedStart()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(
            coolify,
            """{"role":"server","rootDirectory":"api","framework":"node","buildContextDirectory":"api","dockerfilePath":"/Dockerfile"}""");
        BindUnit(harness, DefaultedNixpacksNodeUnit(DetectedPrismaRelease()));

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        var sync = LastBuildConfigBeforeDeploy(coolify);
        Assert.Equal("dockerfile", StringOrNull(sync, "build_pack"));
        Assert.Null(StringOrNull(sync, "start_command"));
        Assert.DoesNotContain(await harness.LogLinesAsync(), line => line.Contains("with Nixpacks, the build pack", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AComposeTarget_IsNotGivenAWrappedStart()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(
            coolify,
            """{"role":"server","rootDirectory":"api","framework":"node","composeFileLocation":"docker-compose.coolify.yml"}""");
        BindUnit(harness, DefaultedNixpacksNodeUnit(DetectedPrismaRelease()));

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        var sync = LastBuildConfigBeforeDeploy(coolify);
        Assert.Equal("dockercompose", StringOrNull(sync, "build_pack"));
        Assert.Null(StringOrNull(sync, "start_command"));
        Assert.DoesNotContain(await harness.LogLinesAsync(), line => line.Contains("with Nixpacks, the build pack", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("inconclusive")]
    [InlineData("absent")]
    public async Task AReleaseThatIsNotSettled_SendsTheSameRequestAsWhenDetectionThrows(string release)
    {
        var unsettled = release == "inconclusive"
            ? DetectedValue<string>.Inconclusive("two migration tools were found and neither is clearly the one this app runs")
            : null;

        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using (var harness = await Harness.CreateAsync(coolify, NodeServerAtApi))
        {
            BindUnit(harness, DefaultedNixpacksNodeUnit(unsettled));
            await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);
            Assert.DoesNotContain(await harness.LogLinesAsync(), line => line.Contains("with Nixpacks, the build pack", StringComparison.Ordinal));
        }

        var unread = new FakeCoolify(deploymentStatus: "finished");
        await using (var harness = await Harness.CreateAsync(unread, NodeServerAtApi))
        {
            harness.Detection
                .Setup(d => d.DetectForTargetAsync(It.IsAny<Project>(), It.IsAny<DeployTarget>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ThrowsAsync(new HttpRequestException("GitHub returned 502"));
            await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);
        }

        var sent = LastBuildConfigBeforeDeploy(coolify);
        var before = LastBuildConfigBeforeDeploy(unread);
        Assert.Equal(StringOrNull(before, "build_pack"), StringOrNull(sent, "build_pack"));
        Assert.Equal(StringOrNull(before, "base_directory"), StringOrNull(sent, "base_directory"));
        Assert.Equal(StringOrNull(before, "start_command"), StringOrNull(sent, "start_command"));
        Assert.Null(StringOrNull(sent, "start_command"));
    }

    [Fact]
    public async Task AReleaseWithNoStartCommandAnywhere_IsNotRun_AndTheDeployLogSaysSo()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(coolify, NodeServerAtApi);
        BindUnit(harness, DefaultedNixpacksNodeUnit(
            DetectedPrismaRelease(),
            start: DetectedValue<string>.Inconclusive("package.json has no start script")));

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        Assert.Null(StringOrNull(LastBuildConfigBeforeDeploy(coolify), "start_command"));
        Assert.Single(await harness.LogLinesAsync(), line =>
            line.StartsWith("Coolify builds this app with Nixpacks, the build pack it is already on", StringComparison.Ordinal) &&
            line.Contains($"The release command {PrismaMigrate} is not run: DeployAt knows no start command", StringComparison.Ordinal));
    }

    [Fact]
    public async Task APhoenixUnitWithDefaultedNixpacksAndAStoredStart_IsStartedBehindEctoMigrate()
    {
        // 2.19 with 2.20: the Elixir detector Defaults its Nixpacks builder like every other, so the
        // migration reaches the wrapper only through the pack the sync itself resolves.
        var snapshot = DeployAI.Tests.Detection.Corpus.DetectionCorpus.Get("elixir-phoenix").Tree().Build();
        var unit = Assert.Single(new DeployAI.Infrastructure.Detection.DetectionPipeline().Detect(snapshot, []).Deployables);
        Assert.Equal(DetectionStatus.Defaulted, unit.Build.Builder.Status);

        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(
            coolify, """{"role":"server","rootDirectory":"","framework":"phoenix","startCommand":"mix phx.server"}""");
        BindUnitAt(harness, unit, snapshot);

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        var sync = LastBuildConfigBeforeDeploy(coolify);
        Assert.Equal("nixpacks", StringOrNull(sync, "build_pack"));
        Assert.Equal(ReleaseCommandWrapper.Wrap("mix ecto.migrate", "mix phx.server"), StringOrNull(sync, "start_command"));
        Assert.Equal("mix phx.server", (await harness.StoredConfigAsync()).StartCommand);
    }

    // Plan item 2.22. Coolify keeps whatever start_command it was last sent, and the sync omits the
    // field when it has no start. An app DeployAt once wrapped in its migration, whose start later
    // disappeared (the user cleared it, or detection lost it), kept running the old wrapped command --
    // old start and old migration included -- on every deploy after.

    private const string RemovedWrapperLine =
        "DeployAt removed the migration step it had added before this app's start command: it no longer has a start command to run it before, so Nixpacks starts the app its own way.";

    private const string CouldNotCheckWrapperPrefix =
        "DeployAt could not check whether this app still carries the migration step it added earlier: ";

    private static int ApplicationReadsBeforeSync(FakeCoolify coolify)
    {
        var deploy = coolify.IndexOf(r => r.Method == HttpMethod.Post && r.Path.EndsWith("/deploy"));
        var sync = coolify.Requests.Take(deploy).ToList().FindLastIndex(IsBuildConfigPatch);
        Assert.True(sync >= 0, "No config sync was sent before the deploy. Requests: " + coolify.Describe());
        return coolify.Requests
            .Take(sync)
            .Count(r => r.Method == HttpMethod.Get && r.Path.EndsWith($"/applications/{AppUuid}"));
    }

    private static bool StartCommandIsExplicitNull(JsonElement sync) =>
        sync.TryGetProperty("start_command", out var start) && start.ValueKind == JsonValueKind.Null;

    [Fact]
    public async Task AStaleMigrationWrapperIsCleared_WhenDeployAtHasNoStartToSend()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished")
        {
            ApplicationStartCommand = ReleaseCommandWrapper.Wrap(PrismaMigrate, NodeStart),
        };
        await using var harness = await Harness.CreateAsync(coolify, NodeServerAtApi);

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        var sync = LastBuildConfigBeforeDeploy(coolify);
        Assert.Equal("nixpacks", StringOrNull(sync, "build_pack"));
        Assert.True(StartCommandIsExplicitNull(sync), "start_command was not sent as null: " + coolify.Describe());
        Assert.Single(await harness.LogLinesAsync(), line => line == RemovedWrapperLine);
        Assert.Null((await harness.StoredConfigAsync()).StartCommand);
    }

    [Theory]
    [InlineData("node server.js")]
    [InlineData("sh -c 'npm start'")]
    [InlineData(null)]
    public async Task AStartTheUserSetOrNoStartAtAll_IsLeftAlone(string? held)
    {
        // null is also the second deploy after a clear: Coolify now holds nothing, and nothing is sent.
        var coolify = new FakeCoolify(deploymentStatus: "finished") { ApplicationStartCommand = held };
        await using var harness = await Harness.CreateAsync(coolify, NodeServerAtApi);

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        var sync = LastBuildConfigBeforeDeploy(coolify);
        Assert.False(sync.TryGetProperty("start_command", out _), "start_command was sent: " + coolify.Describe());
        Assert.Equal(1, ApplicationReadsBeforeSync(coolify));
        Assert.DoesNotContain(await harness.LogLinesAsync(), line => line.Contains("migration step it", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AStartCommandThatCouldNotBeRead_ChangesNothing_AndTheDeployLogSaysSo()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished") { ApplicationReadFails = true };
        await using var harness = await Harness.CreateAsync(coolify, NodeServerAtApi);

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        var sync = LastBuildConfigBeforeDeploy(coolify);
        Assert.False(sync.TryGetProperty("start_command", out _));
        Assert.Single(await harness.LogLinesAsync(), line =>
            line.StartsWith(CouldNotCheckWrapperPrefix, StringComparison.Ordinal) && line.Contains("500", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("""{"role":"server","rootDirectory":"api","framework":"node","outputDirectory":"dist"}""", "static")]
    [InlineData("""{"role":"server","rootDirectory":"api","framework":"node","buildContextDirectory":"api","dockerfilePath":"/Dockerfile"}""", "dockerfile")]
    [InlineData("""{"role":"server","rootDirectory":"api","framework":"node","composeFileLocation":"docker-compose.coolify.yml"}""", "dockercompose")]
    public async Task ABuildThatIsNotNixpacks_NeverReadsTheStartCommand(string config, string pack)
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished")
        {
            ApplicationStartCommand = ReleaseCommandWrapper.Wrap(PrismaMigrate, NodeStart),
        };
        await using var harness = await Harness.CreateAsync(coolify, config);

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        var sync = LastBuildConfigBeforeDeploy(coolify);
        Assert.Equal(pack, StringOrNull(sync, "build_pack"));
        Assert.False(sync.TryGetProperty("start_command", out _));
        Assert.Equal(0, ApplicationReadsBeforeSync(coolify));
        Assert.DoesNotContain(await harness.LogLinesAsync(), line => line.Contains("migration step it", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ARunThatSendsAStart_NeverReadsTheStartCommand()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished")
        {
            ApplicationStartCommand = ReleaseCommandWrapper.Wrap(PrismaMigrate, NodeStart),
        };
        await using var harness = await Harness.CreateAsync(
            coolify, """{"role":"server","rootDirectory":"api","framework":"node","startCommand":"node dist/main.js"}""");

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        Assert.Equal("node dist/main.js", StringOrNull(LastBuildConfigBeforeDeploy(coolify), "start_command"));
        Assert.Equal(0, ApplicationReadsBeforeSync(coolify));
    }

    // Plan item 3.44: a confirmed volume is ensured before the deploy is queued, so the release that
    // starts already has its files; and every outcome is in the deploy log the user reads.
    [Theory]
    [InlineData("server")]
    [InlineData("worker")]
    public async Task VolumesAreSyncedBeforeTheDeployIsQueued_AndEveryLineIsInTheDeployLog(string role)
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(
            coolify, $$"""{"role":"{{role}}","rootDirectory":"api","framework":"node","startCommand":"node dist/main.js"}""");
        var deployQueuedAtSync = new List<int>();
        harness.Volumes
            .Setup(v => v.SyncAsync(It.IsAny<Project>(), It.IsAny<DeployTarget>(), It.IsAny<ProviderCredentials>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                deployQueuedAtSync.Add(coolify.IndexOf(r => r.Method == HttpMethod.Post && r.Path.EndsWith("/deploy")));
                return ["Created volume app-uuid-1-data at /data on api.", "A volume keeps files on one server."];
            });

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        Assert.Equal([-1], deployQueuedAtSync);
        Assert.True(coolify.IndexOf(r => r.Method == HttpMethod.Post && r.Path.EndsWith("/deploy")) >= 0);
        var log = await harness.LogLinesAsync();
        var created = log.ToList().IndexOf("Created volume app-uuid-1-data at /data on api.");
        Assert.True(created >= 0, "The volume line is not in the deploy log: " + string.Join(" | ", log));
        Assert.Equal("A volume keeps files on one server.", log[created + 1]);
    }

    [Theory]
    [InlineData("""{"role":"website","framework":"next","rootDirectory":"web"}""")]
    [InlineData("""{"role":"server","framework":"node","rootDirectory":"api","composeFileLocation":"docker-compose.yml"}""")]
    public async Task AWebsiteOrAComposeApp_IsNeverVolumeSynced(string config)
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(coolify, config);

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        harness.Volumes.Verify(
            v => v.SyncAsync(It.IsAny<Project>(), It.IsAny<DeployTarget>(), It.IsAny<ProviderCredentials>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    // A target with no application behind it has no storages to read; asking would be a request
    // against an empty id. The deploy goes on without the sync.
    [Fact]
    public async Task ATargetWithNoProviderApplication_IsNeverVolumeSynced()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(
            coolify, """{"role":"server","rootDirectory":"api","framework":"node","startCommand":"node dist/main.js"}""");
        var target = await harness.Db.DeployTargets.SingleAsync();
        target.ProviderProjectId = string.Empty;
        await harness.Db.SaveChangesAsync();

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        harness.Volumes.Verify(
            v => v.SyncAsync(It.IsAny<Project>(), It.IsAny<DeployTarget>(), It.IsAny<ProviderCredentials>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task AVolumeSyncThatThrows_IsALogLine_AndTheDeployStillRuns()
    {
        var coolify = new FakeCoolify(deploymentStatus: "finished");
        await using var harness = await Harness.CreateAsync(
            coolify, """{"role":"server","rootDirectory":"api","framework":"node","startCommand":"node dist/main.js"}""");
        harness.Volumes
            .Setup(v => v.SyncAsync(It.IsAny<Project>(), It.IsAny<DeployTarget>(), It.IsAny<ProviderCredentials>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("token=secret"));

        await harness.Runner.RunAsync(harness.DeploymentTargetId, CancellationToken.None);

        Assert.True(coolify.IndexOf(r => r.Method == HttpMethod.Post && r.Path.EndsWith("/deploy")) >= 0);
        var log = await harness.LogLinesAsync();
        Assert.Contains(log, l => l.StartsWith("Could not check volumes", StringComparison.Ordinal));
        Assert.DoesNotContain(log, l => l.Contains("secret", StringComparison.Ordinal));
    }

    /// <summary>
    /// The config sync's body:the last application PATCH carrying a build pack before the deploy
    /// was queued. The SSR provisioner's own switch also carries one, earlier; the sync is what
    /// Coolify holds when it builds.
    /// </summary>
    internal static JsonElement LastBuildConfigBeforeDeploy(FakeCoolify coolify)
    {
        var deploy = coolify.IndexOf(r => r.Method == HttpMethod.Post && r.Path.EndsWith("/deploy"));
        Assert.True(deploy >= 0, "The deploy was never queued. Requests: " + coolify.Describe());

        var sync = coolify.Requests
            .Take(deploy)
            .Where(IsBuildConfigPatch)
            .LastOrDefault();
        Assert.True(sync is not null, "No config sync was sent before the deploy. Requests: " + coolify.Describe());

        return JsonDocument.Parse(sync!.Body!).RootElement.Clone();
    }

    private static bool IsBuildConfigPatch(RecordedRequest request) =>
        request.IsPatch && request.Body is not null && request.Body.Contains("\"build_pack\"");

    /// <summary>
    /// The real <see cref="DeploymentJobRunner"/> on SQLite (it and the provisioners write through raw
    /// SQL the in-memory provider cannot run), one Coolify target, the real
    /// <see cref="SsrWebsiteBuildProvisioner"/> and the real provider as the config sync; every other
    /// advisory step is stubbed quiet.
    /// </summary>
    internal sealed class Harness : IAsyncDisposable
    {
        private readonly SqliteConnection _connection;
        private Guid _deployTargetId;

        private Harness(SqliteConnection connection, DeployAIDbContext db)
        {
            _connection = connection;
            Db = db;
        }

        public DeployAIDbContext Db { get; }
        public DeploymentJobRunner Runner { get; private set; } = null!;
        public Guid DeploymentTargetId { get; private set; }
        public Mock<IServerDockerfileProvisioner> Dockerfiles { get; } = new();
        public Mock<IGitHubService> GitHub { get; } = new();

        /// <summary>Follow-up jobs the runner hands off, such as the runtime log capture (plan item 4.37).</summary>
        public Mock<Hangfire.IBackgroundJobClient> BackgroundJobs { get; } = new();
        public Mock<IRequiredConfigurationCheck> RequiredConfiguration { get; } = new();
        public Mock<IObjectStorageAutoProvisioner> Storage { get; } = new();
        public Mock<IRailwayDatabaseProvisioningService> Databases { get; } = new();

        /// <summary>The legacy wiring; a recording mock.</summary>
        public Mock<IFrontendEnvironmentWiringService> Wiring { get; } = new();

        /// <summary>The reference writer (plan item 3.9); writes nothing unless a test says otherwise.</summary>
        public Mock<IServiceEnvironmentWriter> EnvWriter { get; } = NoReferenceWrite();

        private static Mock<IServiceEnvironmentWriter> NoReferenceWrite()
        {
            var writer = new Mock<IServiceEnvironmentWriter>();
            writer
                .Setup(w => w.WriteAsync(It.IsAny<Project>(), It.IsAny<DeployTarget>(), It.IsAny<Deployment>(), It.IsAny<ProviderCredentials>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ServiceEnvWriteResult(false, []));
            return writer;
        }

        /// <summary>The cron sync (plan item 3.18); schedules nothing unless a test says otherwise.</summary>
        public Mock<ICronTaskSync> CronTasks { get; } = NoCronSync();

        private static Mock<ICronTaskSync> NoCronSync()
        {
            var sync = new Mock<ICronTaskSync>();
            sync
                .Setup(s => s.SyncAsync(It.IsAny<Project>(), It.IsAny<DeployTarget>(), It.IsAny<ProviderCredentials>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new CronSyncResult([]));
            return sync;
        }

        /// <summary>The volume sync (plan item 3.44); says nothing unless a test says otherwise.</summary>
        public Mock<IVolumeSync> Volumes { get; } = NoVolumeSync();

        private static Mock<IVolumeSync> NoVolumeSync()
        {
            var sync = new Mock<IVolumeSync>();
            sync
                .Setup(s => s.SyncAsync(It.IsAny<Project>(), It.IsAny<DeployTarget>(), It.IsAny<ProviderCredentials>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(Array.Empty<string>());
            return sync;
        }

        /// <summary>The requested-datastore ensure (plan item 3.36); ensures nothing unless a test says otherwise.</summary>
        public Mock<IDatastoreProvisioningService> RequestedDatastores { get; } = NoRequestedDatastores();

        private static Mock<IDatastoreProvisioningService> NoRequestedDatastores()
        {
            var datastores = new Mock<IDatastoreProvisioningService>();
            datastores
                .Setup(d => d.EnsureRequestedAsync(It.IsAny<Project>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(Array.Empty<string>());
            return datastores;
        }

        /// <summary>The worker-stage pull request (plan item 3.34); a recording mock that opens nothing unless a test says otherwise.</summary>
        public Mock<IWorkerStagePullRequestService> WorkerStagePullRequests { get; } = new();

        /// <summary>The SignalR hub the runner broadcasts on; every client proxy is a recording mock.</summary>
        public Mock<IHubContext<DeploymentHub>> Hub { get; } = new() { DefaultValue = DefaultValue.Mock };

        /// <summary>No env-var management unless a test supplies one.</summary>
        public Mock<IProviderManagementFactory> Management { get; } = NoManagement();

        /// <summary>A container whose output could not be read unless a test says otherwise.</summary>
        public Mock<IRuntimeExceptionCheck> Runtime { get; } = UnreadRuntime();

        private static Mock<IProviderManagementFactory> NoManagement()
        {
            var management = new Mock<IProviderManagementFactory>();
            management.Setup(f => f.GetManagement(It.IsAny<string>())).Returns((IProviderManagement?)null);
            return management;
        }

        private static Mock<IRuntimeExceptionCheck> UnreadRuntime()
        {
            var runtime = new Mock<IRuntimeExceptionCheck>();
            runtime
                .Setup(r => r.ScanAsync(It.IsAny<DeployTarget>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new RuntimeExceptionScan([], true, "not read in this test"));
            return runtime;
        }

        /// <summary>
        /// Detection that could not read the repository unless a test says otherwise, so the server
        /// Dockerfile step takes the configured folders, as it did before detection was consulted.
        /// </summary>
        public Mock<IDetectionService> Detection { get; } = NoDetection();

        /// <summary>What GitHub is told about the release (plan 4.9); a loose mock that reports nothing by default.</summary>
        public Mock<DeployAI.Api.Services.Releases.IGitHubReleaseStatusReporter> ReleaseStatus { get; } = new();

        private static Mock<IDetectionService> NoDetection()
        {
            var detection = new Mock<IDetectionService>();
            detection
                .Setup(d => d.DetectForTargetAsync(It.IsAny<Project>(), It.IsAny<DeployTarget>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new TargetDetection(null, null, null, "the repository was not read in this test", false));
            return detection;
        }

        /// <param name="deployment">Wraps the real provider for the deploy itself (trigger, log stream,
        /// status); the config sync stays the real provider either way.</param>
        /// <param name="sharedCoolify">The connection is DeployAt's own Coolify, shared by several users (plan item 6.1).</param>
        public static async Task<Harness> CreateAsync(
            FakeCoolify coolify,
            string targetConfigJson,
            Func<CoolifyProvider, IDeploymentProvider>? deployment = null,
            bool withService = false,
            bool realCronSync = false,
            Func<DeployAIDbContext, DeployAI.Api.Services.Releases.IReleaseLedger>? releaseLedger = null,
            bool sharedCoolify = false,
            string? coolifyToken = null)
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
            var deploymentId = Guid.NewGuid();
            harness._deployTargetId = Guid.NewGuid();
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
                CreatedAt = DateTimeOffset.UtcNow
            });
            Guid? serviceId = withService ? Guid.NewGuid() : null;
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
                        Id = harness._deployTargetId,
                        ProjectId = projectId,
                        ProviderName = ProviderNameValues.Coolify,
                        CredentialId = credentialId,
                        ProviderProjectId = AppUuid,
                        ConfigJson = targetConfigJson,
                        CreatedAt = DateTimeOffset.UtcNow
                    }
                ]
            });
            if (serviceId is { } id)
            {
                db.Services.Add(new Service
                {
                    Id = id,
                    ProjectId = projectId,
                    Name = "api",
                    Kind = "web",
                    CreatedAt = DateTimeOffset.UtcNow,
                    UpdatedAt = DateTimeOffset.UtcNow
                });
            }

            db.Deployments.Add(new Deployment
            {
                Id = deploymentId,
                ProjectId = projectId,
                Branch = "main",
                GitCommitSha = "abc123",
                CreatedAt = DateTimeOffset.UtcNow,
                Targets =
                [
                    new DeploymentTarget
                    {
                        Id = harness.DeploymentTargetId,
                        DeploymentId = deploymentId,
                        DeployTargetId = harness._deployTargetId,
                        ProviderName = ProviderNameValues.Coolify
                    }
                ]
            });
            await db.SaveChangesAsync();
            if (serviceId is not null)
            {
                var stored = await db.DeployTargets.SingleAsync(t => t.Id == harness._deployTargetId);
                stored.ServiceId = serviceId;
                await db.SaveChangesAsync();
            }

            db.ChangeTracker.Clear();

            var provider = new CoolifyProvider(coolify.Handler.ToHttpClient());
            var providers = new Mock<IProviderFactory>();
            providers.Setup(f => f.GetProvider(ProviderNameValues.Coolify)).Returns(deployment?.Invoke(provider) ?? provider);

            var encryption = new Mock<IEncryptionService>();
            encryption.Setup(e => e.Decrypt(It.IsAny<byte[]>())).Returns("gh-token");
            // Passthrough, so a test can read back what was stored encrypted (the release env snapshot, plan 4.4).
            encryption.Setup(e => e.Encrypt(It.IsAny<string>())).Returns((string plain) => System.Text.Encoding.UTF8.GetBytes(plain));

            var tokens = new Mock<IProviderCredentialTokenService>();
            tokens.Setup(t => t.GetTokenAsync(It.IsAny<ProviderCredential>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(coolifyToken ?? CoolifyCredentialStorage.Serialize(InstanceUrl, "coolify-token", sharedCoolify));

            var requiredConfiguration = harness.RequiredConfiguration;
            requiredConfiguration
                .Setup(c => c.CheckAsync(It.IsAny<Project>(), It.IsAny<DeployTarget>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new RequiredConfigurationResult([], false, null));

            var storage = harness.Storage;
            storage
                .Setup(s => s.EnsureAsync(It.IsAny<Project>(), It.IsAny<DeployTarget>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ObjectStorageAutoOutcome(false, null));

            var runtime = harness.Runtime;

            // The real provider is the config sync, as in production.
            var configSync = new Mock<IProviderApplicationConfigSyncFactory>();
            configSync.Setup(f => f.GetConfigSync(ProviderNameValues.Coolify)).Returns(provider);

            var management = harness.Management;

            var ssr = new SsrWebsiteBuildProvisioner(
                db,
                harness.Dockerfiles.Object,
                provider,
                tokens.Object,
                encryption.Object,
                // Its own detection, answering a website unit at the configured directory: a test that
                // binds the server to a detected unit leaves the website where it is configured, and a
                // website test reaches the generator (plan item 1.41 builds only a bound unit).
                SsrWebsiteBuildProvisionerTests.FakeDetection.AtTheConfiguredDirectory(),
                NullLogger<SsrWebsiteBuildProvisioner>.Instance);

            var hub = harness.Hub;

            harness.Runner = new DeploymentJobRunner(
                db,
                providers.Object,
                encryption.Object,
                tokens.Object,
                harness.GitHub.Object,
                harness.Databases.Object,
                harness.Wiring.Object,
                harness.EnvWriter.Object,
                realCronSync
                    ? new CronTaskSync(db, providers.Object, NullLogger<CronTaskSync>.Instance)
                    : harness.CronTasks.Object,
                harness.Volumes.Object,
                harness.RequestedDatastores.Object,
                harness.WorkerStagePullRequests.Object,
                ssr,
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
                PassThroughRunGate.Instance,
                Microsoft.Extensions.Options.Options.Create(new DeployRunGateOptions()),
                releaseLedger?.Invoke(db) ?? new DeployAI.Api.Services.Releases.ReleaseLedger(db),
                harness.ReleaseStatus.Object,
                TimeProvider.System,
                NullLogger<DeploymentJobRunner>.Instance,
                harness.BackgroundJobs.Object);

            return harness;
        }

        public async Task<DeployTargetConfig> StoredConfigAsync()
        {
            Db.ChangeTracker.Clear();
            var target = await Db.DeployTargets.SingleAsync(t => t.Id == _deployTargetId);
            return DeployTargetConfig.Parse(target.ConfigJson);
        }

        /// <summary>The deploy log the user reads for this target, in order.</summary>
        public async Task<IReadOnlyList<string>> LogLinesAsync()
        {
            Db.ChangeTracker.Clear();
            return await Db.DeploymentLogs
                .Where(l => l.DeploymentTargetId == DeploymentTargetId)
                .OrderBy(l => l.Sequence)
                .Select(l => l.Line)
                .ToListAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await Db.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }
}
