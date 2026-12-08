using DeployAI.Api.Services;
using DeployAI.Core.Deployments;

namespace DeployAI.Tests.Services;

/// <summary>
/// Whether a Coolify release waits for the new container to prove it works (doc 14, DD-9).
/// </summary>
/// <remarks>
/// Coolify's health check is off by default, and with it off a new container counts as healthy as
/// soon as it starts: one that crashes seconds later has already replaced the version that worked.
/// But a check on a path the app does not serve, or in an image with no curl or wget to run it,
/// fails every deploy instead. So the gate is on only where DeployAt knows both, and every release
/// that is not gated says so, and why, in the deploy log the user reads.
/// </remarks>
public class ReleaseHealthGateTests
{
    private static DeployTargetConfig DockerfileBuild(string role, string port) =>
        new()
        {
            Role = role,
            BuildContextDirectory = "/api",
            DockerfilePath = "/Dockerfile",
            ExposedPort = port
        };

    [Fact]
    public void ADotnetServerOnDeployAtsDockerfileWithTheGeneratedEndpointIsGatedOnIt()
    {
        var build = new ServerDockerfileResult(
            "api", "/Dockerfile", 8080, DockerfileProvisionOutcome.Unchanged, HealthCheckPath: "/api/v1/health");

        var decision = ReleaseHealthGate.Decide(DockerfileBuild("server", "8080"), build);

        Assert.NotNull(decision.HealthCheck);
        Assert.Equal("/api/v1/health", decision.HealthCheck!.Path);
        Assert.Equal("8080", decision.HealthCheck.Port);
        Assert.Contains("/api/v1/health", decision.LogLine);
    }

    [Fact]
    public void AWebsiteOnDeployAtsDockerfileIsGatedOnItsRoot()
    {
        var build = new ServerDockerfileResult(
            "web", "/Dockerfile", 3000, DockerfileProvisionOutcome.Created, HealthCheckPath: "/");

        var decision = ReleaseHealthGate.Decide(DockerfileBuild("website", "3000"), build);

        Assert.Equal("/", decision.HealthCheck?.Path);
        Assert.Equal("3000", decision.HealthCheck?.Port);
    }

    [Fact]
    public void AUsersOwnDockerfileIsNotGated_AndTheLogSaysWhy()
    {
        var build = new ServerDockerfileResult("web", "/Dockerfile", 4000, DockerfileProvisionOutcome.UserOwned);

        var decision = ReleaseHealthGate.Decide(DockerfileBuild("website", "4000"), build);

        Assert.Null(decision.HealthCheck);
        Assert.Contains("not health-gated", decision.LogLine);
        Assert.Contains("your own Dockerfile", decision.LogLine);
    }

    [Fact]
    public void ADotnetServerWithoutTheGeneratedEndpointIsNotGated_AndTheLogNamesTheEndpoint()
    {
        var build = new ServerDockerfileResult("api", "/Dockerfile", 8080, DockerfileProvisionOutcome.Unchanged);

        var decision = ReleaseHealthGate.Decide(DockerfileBuild("server", "8080"), build);

        Assert.Null(decision.HealthCheck);
        Assert.Contains("not health-gated", decision.LogLine);
        Assert.Contains("/api/v1/health", decision.LogLine);
    }

    [Fact]
    public void AnAppDeployAtBuiltNoImageForIsNotGated()
    {
        // Nixpacks, Coolify's static build pack, a Node server: DeployAt generated nothing, so it
        // knows neither a path nor what is in the image.
        var decision = ReleaseHealthGate.Decide(new DeployTargetConfig { Role = "website" }, build: null);

        Assert.Null(decision.HealthCheck);
        Assert.Contains("not health-gated", decision.LogLine);
        Assert.Contains("did not generate", decision.LogLine);
    }

    // "Found nothing" and "could not look" are different answers (CLAUDE.md). Each of these used to
    // reach the user as a confident negative: an app told it lacks an endpoint it has, or that
    // DeployAt did not build an image DeployAt is building.

    [Fact]
    public void AnEndpointThatCouldNotBeReadIsNotGated_AndTheLogSaysDeployAtCouldNotLook()
    {
        // A GitHub 5xx or rate limit while reading Controllers/HealthController.cs.
        var build = new ServerDockerfileResult(
            "api", "/Dockerfile", 8080, DockerfileProvisionOutcome.Unchanged,
            HealthEndpoint: HealthEndpointStatus.Unreadable);

        var decision = ReleaseHealthGate.Decide(DockerfileBuild("server", "8080"), build);

        Assert.Null(decision.HealthCheck);
        Assert.Contains("not health-gated", decision.LogLine);
        Assert.Contains("could not read", decision.LogLine);
        Assert.DoesNotContain("has no health endpoint", decision.LogLine);
        Assert.DoesNotContain("once it is in the repository", decision.LogLine);
    }

    [Fact]
    public void AnEndpointTheCheckCannotReachIsNotGated_AndTheLogSaysWhatStopsIt()
    {
        // The controller is there; telling the user to add it would send them looking for a file
        // they already have.
        var build = new ServerDockerfileResult(
            "api", "/Dockerfile", 8080, DockerfileProvisionOutcome.Unchanged,
            HealthEndpoint: HealthEndpointStatus.NotServedToTheCheck,
            HealthEndpointDetail: "api/Controllers/HealthController.cs requires sign-in");

        var decision = ReleaseHealthGate.Decide(DockerfileBuild("server", "8080"), build);

        Assert.Null(decision.HealthCheck);
        Assert.Contains("not health-gated", decision.LogLine);
        Assert.Contains("requires sign-in", decision.LogLine);
        Assert.DoesNotContain("once it is in the repository", decision.LogLine);
    }

    [Fact]
    public void AFailedDockerfileStepIsNotReportedAsAnImageDeployAtDidNotGenerate()
    {
        // The step threw, but Coolify still builds the DeployAt Dockerfile recorded on the target.
        var decision = ReleaseHealthGate.Decide(
            DockerfileBuild("server", "8080"), build: null, dockerfileStepFailed: true);

        Assert.Null(decision.HealthCheck);
        Assert.Contains("not health-gated", decision.LogLine);
        Assert.Contains("failed", decision.LogLine);
        Assert.DoesNotContain("did not generate", decision.LogLine);
    }

    [Fact]
    public void AnUnconfirmedDeployAtBuildIsNotReportedAsAnImageDeployAtDidNotGenerate()
    {
        // The step ran and answered nothing -- an inconclusive layout read, or a switch that did not
        // go through -- while the target still records DeployAt's Dockerfile build from before.
        var decision = ReleaseHealthGate.Decide(DockerfileBuild("website", "3000"), build: null);

        Assert.Null(decision.HealthCheck);
        Assert.Contains("not health-gated", decision.LogLine);
        Assert.Contains("could not confirm", decision.LogLine);
        Assert.DoesNotContain("did not generate", decision.LogLine);
    }

    [Fact]
    public void AGeneratedDockerfileTheTargetDoesNotBuildFromDoesNotGateTheRelease()
    {
        // The scan found the user's Dockerfile at docker/api.Dockerfile, so that is what Coolify
        // builds -- the file the provisioner (re)wrote at api/Dockerfile is not. Gating on what the
        // generated image would have had says nothing about the image that runs.
        var config = new DeployTargetConfig
        {
            Role = "server",
            DockerfilePath = "docker/api.Dockerfile",
            BuildContextDirectory = null
        };
        var build = new ServerDockerfileResult(
            "api", "/Dockerfile", 8080, DockerfileProvisionOutcome.Unchanged, HealthCheckPath: "/api/v1/health");

        var decision = ReleaseHealthGate.Decide(config, build);

        Assert.Null(decision.HealthCheck);
        Assert.Contains("not health-gated", decision.LogLine);
    }
}
