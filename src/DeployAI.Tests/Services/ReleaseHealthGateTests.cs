using DeployAI.Api.Services;
using DeployAI.Core.Deployments;
using DeployAI.Core.Deployments.Generation;
using DeployAI.Core.Detection;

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

    // Plan item 2.17. A user's own Dockerfile with no health path the user set: Coolify's check stays
    // off, and with it off Coolify waits on the Dockerfile's own HEALTHCHECK. The log used to say
    // "A HEALTHCHECK in your Dockerfile is still used" whether or not the file had one -- telling a
    // user with no HEALTHCHECK that something protected the release when nothing did.

    private static ServerDockerfileResult UsersOwn(DockerfileHealthcheck healthcheck) =>
        new("web", "/Dockerfile", 4000, DockerfileProvisionOutcome.UserOwned, Healthcheck: healthcheck);

    [Fact]
    public void AUsersDockerfileWithNoHealthcheckIsNotGated_AndTheLogNeverClaimsAHealthcheckIsUsed()
    {
        var decision = ReleaseHealthGate.Decide(DockerfileBuild("website", "4000"), UsersOwn(DockerfileHealthcheck.Absent));

        Assert.Null(decision.HealthCheck);
        Assert.Contains("not health-gated", decision.LogLine);
        Assert.DoesNotContain("is still used", decision.LogLine);
        Assert.Contains(
            "your Dockerfile declares no HEALTHCHECK (one inherited from a base image is not visible to DeployAt); "
            + "add one, or set a health path in Settings.",
            decision.LogLine);
    }

    [Fact]
    public void AUsersDockerfileThatDeclaresAHealthcheckIsGatedByIt_WithCoolifysOwnCheckOff()
    {
        var decision = ReleaseHealthGate.Decide(DockerfileBuild("website", "4000"), UsersOwn(DockerfileHealthcheck.Declared));

        // Off is what makes Coolify wait on the Dockerfile's check; an enabled Coolify check would
        // replace it (Coolify 4.5.1 and later).
        Assert.Null(decision.HealthCheck);
        Assert.Equal(
            "Health-gated release by your Dockerfile's HEALTHCHECK: Coolify's own check is off, so it waits for "
            + "Docker to report the new container healthy before replacing the current one; if it never does, "
            + "the current version stays live.",
            decision.LogLine);
        Assert.DoesNotContain("not health-gated", decision.LogLine);
    }

    [Fact]
    public void AUsersDockerfileThatTurnsItsHealthcheckOffIsNotGated_AndTheLogSaysSo()
    {
        var decision = ReleaseHealthGate.Decide(DockerfileBuild("website", "4000"), UsersOwn(DockerfileHealthcheck.DisabledByNone));

        Assert.Null(decision.HealthCheck);
        Assert.Contains("not health-gated", decision.LogLine);
        Assert.Contains("your Dockerfile turns its health check off (HEALTHCHECK NONE)", decision.LogLine);
        Assert.DoesNotContain("is still used", decision.LogLine);
    }

    [Fact]
    public void AUsersDockerfileDeployAtCouldNotReadIsNotGated_AndTheLogSaysDeployAtCouldNotLook()
    {
        var decision = ReleaseHealthGate.Decide(DockerfileBuild("website", "4000"), UsersOwn(DockerfileHealthcheck.Unreadable));

        Assert.Null(decision.HealthCheck);
        Assert.Contains("not health-gated", decision.LogLine);
        Assert.Contains("DeployAt could not read your Dockerfile at the commit being built", decision.LogLine);
        Assert.DoesNotContain("declares no HEALTHCHECK", decision.LogLine);
        Assert.DoesNotContain("is still used", decision.LogLine);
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
        // This path never reads the file Coolify builds, so promising a re-check would repeat the
        // same line on every deploy; it names the file it did not read instead.
        Assert.DoesNotContain("checks again", decision.LogLine);
        Assert.Contains("docker/api.Dockerfile", decision.LogLine);
    }

    // Plan item 2.7 (DD-9 follow-up): the gate reaches images DeployAt did not generate, but only
    // where both halves are known -- a path the repository declares or the user set, and an image
    // that can run the check. Nixpacks images get curl from DeployAt (NIXPACKS_APT_PKGS); a user's
    // Dockerfile is the user's to vouch for, so only a path the user set themselves turns it on.

    private static readonly Evidence RenderYamlHealth =
        new("render.yaml", "render.yaml service 'api' healthCheckPath: /healthz", "explicit-config", EvidenceTiers.ExplicitConfig);

    private static readonly Evidence PackageJson =
        new("api/package.json", "express is a dependency", "node", EvidenceTiers.OwnManifest);

    internal static DeployableUnit Unit(
        Builder builder,
        DetectedValue<string> healthPath,
        DetectedValue<int>? port = null)
    {
        DetectedValue<string> Str(string value) => DetectedValue<string>.Detected(value, 0.95, PackageJson);
        DetectedValue<string> NotHere() => DetectedValue<string>.NotApplicable("not used in this test");
        return new DeployableUnit(
            "api",
            UnitRole.Server,
            Str("express"),
            DetectedValue<string>.Defaulted("20", "current LTS"),
            new DetectedBuild(
                DetectedValue<Builder>.Detected(builder, 0.95, PackageJson),
                Str("api"),
                Str("api"),
                NotHere(),
                NotHere(),
                NotHere(),
                builder == Builder.UserDockerfile ? Str("api/Dockerfile") : NotHere()),
            new DetectedRun(
                NotHere(),
                port ?? DetectedValue<int>.Detected(3000, 0.9, PackageJson),
                healthPath),
            0.95,
            "api/package.json");
    }

    internal static DetectedValue<string> Declared(string path = "/healthz") =>
        DetectedValue<string>.Detected(path, 1, RenderYamlHealth);

    internal static DetectedValue<string> SetByTheUser(string path = "/ready") =>
        DetectedValue<string>.UserSet(path, [], changedSinceChosen: false);

    private static readonly DeployTargetConfig NodeServer = new() { Role = "server", RootDirectory = "api" };

    [Fact]
    public void ANixpacksAppThatDeclaresAHealthPathIsGatedOnIt_AndTheLineNamesWhereItIsDeclared()
    {
        var decision = ReleaseHealthGate.Decide(
            NodeServer, build: null, unit: Unit(Builder.Nixpacks, Declared()), sentBuildPack: "nixpacks");

        Assert.NotNull(decision.HealthCheck);
        Assert.Equal("/healthz", decision.HealthCheck!.Path);
        // No port sent: the unit's settled port is the one the app listens on.
        Assert.Equal("3000", decision.HealthCheck.Port);
        Assert.StartsWith("Health-gated release:", decision.LogLine);
        Assert.Contains("GET /healthz (declared in render.yaml)", decision.LogLine);
        Assert.Contains("3000", decision.LogLine);
    }

    [Fact]
    public void ANixpacksAppIsCheckedOnThePortTheSyncSends_BeforeTheUnitsOwn()
    {
        var decision = ReleaseHealthGate.Decide(
            NodeServer, build: null, unit: Unit(Builder.Nixpacks, Declared()), sentBuildPack: "nixpacks", sentPort: "8080");

        Assert.Equal("8080", decision.HealthCheck?.Port);
    }

    [Fact]
    public void ANixpacksAppIsGatedOnAPathTheUserSet()
    {
        var decision = ReleaseHealthGate.Decide(
            NodeServer, build: null, unit: Unit(Builder.Nixpacks, SetByTheUser()), sentBuildPack: "nixpacks", sentPort: "3000");

        Assert.Equal("/ready", decision.HealthCheck?.Path);
        Assert.Contains("GET /ready", decision.LogLine);
    }

    [Fact]
    public void ANixpacksAppWithNoDeclaredPathIsNotGated_AndTheLogSaysHowToDeclareOne()
    {
        // A defaulted "/" is a guess, and a guess fails every deploy of an app that does not serve it.
        var decision = ReleaseHealthGate.Decide(
            NodeServer, build: null,
            unit: Unit(Builder.Nixpacks, DetectedValue<string>.Defaulted("/", "no health path found")),
            sentBuildPack: "nixpacks");

        Assert.Null(decision.HealthCheck);
        Assert.Contains("not health-gated", decision.LogLine);
        Assert.Contains(
            "DeployAt knows no path this app answers on; declare one (render.yaml healthCheckPath or Settings) to gate releases",
            decision.LogLine);
    }

    [Fact]
    public void ANixpacksAppWhosePathIsInferredRatherThanDeclaredIsNotGated()
    {
        // Detected below the explicit-config tier: read off a framework's conventions, not stated.
        var inferred = DetectedValue<string>.Detected("/health", 0.6, PackageJson);

        var decision = ReleaseHealthGate.Decide(
            NodeServer, build: null, unit: Unit(Builder.Nixpacks, inferred), sentBuildPack: "nixpacks", sentPort: "3000");

        Assert.Null(decision.HealthCheck);
        Assert.Contains("DeployAt knows no path this app answers on", decision.LogLine);
    }

    [Fact]
    public void ANixpacksAppWithADeclaredPathButNoKnownPortIsNotGated_AndTheLogSaysWhy()
    {
        var decision = ReleaseHealthGate.Decide(
            NodeServer, build: null,
            unit: Unit(Builder.Nixpacks, Declared(), DetectedValue<int>.Inconclusive("no port found")),
            sentBuildPack: "nixpacks");

        Assert.Null(decision.HealthCheck);
        Assert.Contains("not health-gated", decision.LogLine);
        Assert.Contains("port", decision.LogLine);
    }

    [Fact]
    public void AUsersDockerfileIsGatedOnAPathTheUserSet_AndTheLogSaysTheImageNeedsCurlOrWget()
    {
        var decision = ReleaseHealthGate.Decide(
            NodeServer, build: null, unit: Unit(Builder.UserDockerfile, SetByTheUser()), sentBuildPack: "dockerfile", sentPort: "4000");

        Assert.Equal("/ready", decision.HealthCheck?.Path);
        Assert.Equal("4000", decision.HealthCheck?.Port);
        Assert.StartsWith("Health-gated release:", decision.LogLine);
        Assert.Contains("your image must contain curl or wget for Coolify to run this check", decision.LogLine);
    }

    [Fact]
    public void AUsersDockerfileTheProvisionerFoundIsGatedOnAPathTheUserSet()
    {
        // The SSR provisioner's answer: the user's own Dockerfile, no unit build sent.
        var build = new ServerDockerfileResult("web", "/Dockerfile", 4000, DockerfileProvisionOutcome.UserOwned);

        var decision = ReleaseHealthGate.Decide(
            DockerfileBuild("website", "4000"), build, unit: Unit(Builder.UserDockerfile, SetByTheUser()));

        Assert.Equal("/ready", decision.HealthCheck?.Path);
        Assert.Equal("4000", decision.HealthCheck?.Port);
        Assert.Contains("curl or wget", decision.LogLine);
    }

    [Fact]
    public void AUsersDockerfileWithOnlyADeclaredPathIsNotGated_AndTheLogSaysHowToTurnItOn()
    {
        var decision = ReleaseHealthGate.Decide(
            NodeServer, build: null, unit: Unit(Builder.UserDockerfile, Declared()), sentBuildPack: "dockerfile", sentPort: "4000");

        Assert.Null(decision.HealthCheck);
        Assert.Contains("not health-gated", decision.LogLine);
        Assert.Contains(
            "the path is declared, but DeployAt cannot tell whether your image has curl or wget; set it as your health path in Settings to turn the check on",
            decision.LogLine);
    }

    [Theory]
    [InlineData(DockerfileHealthcheck.Declared, "Health-gated release by your Dockerfile's HEALTHCHECK")]
    [InlineData(DockerfileHealthcheck.DisabledByNone, "(HEALTHCHECK NONE)")]
    [InlineData(DockerfileHealthcheck.Absent, "your Dockerfile declares no HEALTHCHECK")]
    [InlineData(DockerfileHealthcheck.Unreadable, "DeployAt could not read your Dockerfile")]
    public void AUsersDockerfileWithNoPath_IsDecidedByWhatItsHealthcheckSays(DockerfileHealthcheck healthcheck, string expected)
    {
        var decision = ReleaseHealthGate.Decide(
            DockerfileBuild("website", "4000"), UsersOwn(healthcheck),
            unit: Unit(Builder.UserDockerfile, DetectedValue<string>.Defaulted("/", "root")));

        Assert.Null(decision.HealthCheck);
        Assert.Contains(expected, decision.LogLine);
        Assert.DoesNotContain("is still used", decision.LogLine);
    }

    [Fact]
    public void ADotnetUnitBuiltFromTheUsersDockerfile_IsGatedByItsHealthcheck()
    {
        // EnsureDockerfileForUnitAsync's answer for Builder.UserDockerfile, sent as the dockerfile pack.
        var build = new ServerDockerfileResult(
            "", "/Dockerfile", 5000, DockerfileProvisionOutcome.UserOwned, Healthcheck: DockerfileHealthcheck.Declared);

        var decision = ReleaseHealthGate.Decide(
            new DeployTargetConfig { Role = "server" }, build,
            unit: Unit(Builder.UserDockerfile, DetectedValue<string>.Defaulted("/", "root")),
            sentBuildPack: "dockerfile", sentPort: "5000");

        Assert.Null(decision.HealthCheck);
        Assert.StartsWith("Health-gated release by your Dockerfile's HEALTHCHECK", decision.LogLine);
    }

    [Fact]
    public void AUsersDockerfileWithADeclaredPathAndItsOwnHealthcheck_IsGatedByTheHealthcheck()
    {
        // A path render.yaml declares cannot turn Coolify's check on (no one vouches for curl), but
        // the Dockerfile's own HEALTHCHECK still gates the release -- saying "not gated" would be wrong.
        var decision = ReleaseHealthGate.Decide(
            DockerfileBuild("website", "4000"), UsersOwn(DockerfileHealthcheck.Declared),
            unit: Unit(Builder.UserDockerfile, Declared()), sentBuildPack: "dockerfile", sentPort: "4000");

        Assert.Null(decision.HealthCheck);
        Assert.StartsWith("Health-gated release by your Dockerfile's HEALTHCHECK", decision.LogLine);
    }

    [Fact]
    public void AUsersSetPathOverADockerfileHealthcheck_IsGatedByCoolify_AndTheLogSaysItReplacesTheirs()
    {
        var decision = ReleaseHealthGate.Decide(
            DockerfileBuild("website", "4000"), UsersOwn(DockerfileHealthcheck.Declared),
            unit: Unit(Builder.UserDockerfile, SetByTheUser()));

        Assert.Equal("/ready", decision.HealthCheck?.Path);
        Assert.StartsWith("Health-gated release:", decision.LogLine);
        Assert.Contains("curl or wget", decision.LogLine);
        Assert.EndsWith(
            "Coolify's check replaces your Dockerfile's HEALTHCHECK (Coolify 4.5.1 and later).", decision.LogLine);
    }

    [Fact]
    public void AUsersSetPathWithNoKnownPort_OverADockerfileHealthcheck_IsStillGatedByTheHealthcheck()
    {
        // Coolify's check cannot be turned on without a port, so it is sent off -- and with it off,
        // Docker's HEALTHCHECK gates the release. Saying "not health-gated" would be wrong.
        var decision = ReleaseHealthGate.Decide(
            new DeployTargetConfig { Role = "website" },
            new ServerDockerfileResult("web", "/Dockerfile", 0, DockerfileProvisionOutcome.UserOwned, Healthcheck: DockerfileHealthcheck.Declared),
            unit: Unit(Builder.UserDockerfile, SetByTheUser(), DetectedValue<int>.NotApplicable("no port in this test")));

        Assert.Null(decision.HealthCheck);
        Assert.StartsWith("Health-gated release by your Dockerfile's HEALTHCHECK", decision.LogLine);
        Assert.Contains("Set the port in Settings", decision.LogLine);
    }

    [Theory]
    [InlineData(DockerfileHealthcheck.Absent)]
    [InlineData(DockerfileHealthcheck.DisabledByNone)]
    [InlineData(DockerfileHealthcheck.Unreadable)]
    public void AUsersSetPathOverADockerfileWithNoHealthcheck_SaysNothingAboutReplacingOne(DockerfileHealthcheck healthcheck)
    {
        var decision = ReleaseHealthGate.Decide(
            DockerfileBuild("website", "4000"), UsersOwn(healthcheck),
            unit: Unit(Builder.UserDockerfile, SetByTheUser()));

        Assert.Equal("/ready", decision.HealthCheck?.Path);
        Assert.DoesNotContain("replaces your Dockerfile's HEALTHCHECK", decision.LogLine);
    }

    [Fact]
    public void DeployAtsOwnImageKeepsItsGate_WhateverPathTheUnitCarries()
    {
        var build = new ServerDockerfileResult(
            "api", "/Dockerfile", 8080, DockerfileProvisionOutcome.Unchanged, HealthCheckPath: "/api/v1/health");

        var decision = ReleaseHealthGate.Decide(
            DockerfileBuild("server", "8080"), build, unit: Unit(Builder.OwnedDockerfile, SetByTheUser()), sentBuildPack: "dockerfile");

        Assert.Equal("/api/v1/health", decision.HealthCheck?.Path);
        Assert.Equal("8080", decision.HealthCheck?.Port);
        Assert.DoesNotContain("curl or wget", decision.LogLine);
    }

    [Fact]
    public void DeployAtsOwnImageWithoutItsEndpointIsNotGatedOnTheUnitsPathEither()
    {
        // DeployAt's image: the existing reason stands; a declared path there is not this item's case.
        var build = new ServerDockerfileResult("api", "/Dockerfile", 8080, DockerfileProvisionOutcome.Unchanged);

        var decision = ReleaseHealthGate.Decide(
            DockerfileBuild("server", "8080"), build, unit: Unit(Builder.OwnedDockerfile, Declared()), sentBuildPack: "dockerfile");

        Assert.Null(decision.HealthCheck);
        Assert.Contains("/api/v1/health", decision.LogLine);
    }

    [Fact]
    public void AnAppWithNoUnitAndNoSentPackKeepsTodaysReason()
    {
        var decision = ReleaseHealthGate.Decide(NodeServer, build: null, unit: null, sentBuildPack: null);

        Assert.Null(decision.HealthCheck);
        Assert.Contains("did not generate", decision.LogLine);
    }
}
