using DeployAI.Api.Services.Detection;
using DeployAI.Core.Deployments;
using DeployAI.Core.Detection;
using DeployAI.Tests.Detection;

namespace DeployAI.Tests.Services;

/// <summary>
/// Which detected unit a deploy target is: the persisted reference deploy-time readers use to find
/// their <see cref="DeployableUnit"/> (doc 14 §5, plan item 1.14).
/// </summary>
/// <remarks>
/// Where an app lives had two or three independent answers, re-derived at deploy time and never
/// persisted (<c>docs/research/deployat-current-detection.md</c> §3). And a folder pick once set the
/// root of every target on the same provider, so a website and a server on one Coolify instance can
/// carry the same root: binding is by role, never by provider or by root alone.
/// </remarks>
public class DetectionUnitBindingTests
{
    // ---- (a) the stored reference -----------------------------------------------------------

    [Fact]
    public void Bind_PrefersTheStoredUnitPath_OverTheConfiguredRoot()
    {
        var config = Website(root: "client", stored: "apps/web");
        var result = Result(Deployable("client", UnitRole.Website), Deployable("apps/web", UnitRole.Website));

        var (unit, reason) = DetectionUnitBinding.Bind(config, result);

        Assert.Equal("apps/web", unit?.AppRoot);
        Assert.Null(reason);
    }

    [Fact]
    public void Bind_IgnoresAStoredUnitPath_WhoseUnitHasAnIncompatibleRole()
    {
        // The stored path now names the server: the website target must not follow it there.
        var config = Website(root: "client", stored: "api");
        var result = Result(Deployable("client", UnitRole.Website), Deployable("api", UnitRole.Server));

        var (unit, _) = DetectionUnitBinding.Bind(config, result);

        Assert.Equal("client", unit?.AppRoot);
    }

    [Fact]
    public void Bind_MatchesAStoredUnitPath_InAnyPathForm()
    {
        var config = Website(root: "client", stored: "./apps/web/");
        var result = Result(Deployable("client", UnitRole.Website), Deployable("apps/web", UnitRole.Website));

        Assert.Equal("apps/web", DetectionUnitBinding.Bind(config, result).Unit?.AppRoot);
    }

    // ---- (b) the configured directory ---------------------------------------------------------

    [Fact]
    public void Bind_ServiceDirectoryOutranksTheRootDirectory()
    {
        var config = Server(root: "", service: "src/Api");
        var result = Result(Deployable("", UnitRole.Server), Deployable("src/Api", UnitRole.Server));

        Assert.Equal("src/Api", DetectionUnitBinding.Bind(config, result).Unit?.AppRoot);
    }

    [Fact]
    public void Bind_FallsBackToTheRootDirectory_Normalised()
    {
        var config = Website(root: "./web/");
        var result = Result(Deployable("web", UnitRole.Website), Deployable("admin", UnitRole.Website));

        Assert.Equal("web", DetectionUnitBinding.Bind(config, result).Unit?.AppRoot);
    }

    [Fact]
    public void Bind_AServerTarget_AcceptsAWorkerOrAJob()
    {
        var worker = Result(Deployable("worker", UnitRole.Worker), Deployable("web", UnitRole.Website));
        var job = Result(Deployable("cron", UnitRole.Job), Deployable("web", UnitRole.Website));

        Assert.Equal("worker", DetectionUnitBinding.Bind(Server(root: "worker"), worker).Unit?.AppRoot);
        Assert.Equal("cron", DetectionUnitBinding.Bind(Server(root: "cron"), job).Unit?.AppRoot);
    }

    [Fact]
    public void Bind_AComposeTarget_CountsTheComposeServerDirectory_ForTheServerHalf()
    {
        // A single-origin compose plan stores one website-role target that hosts both halves; the
        // server half's directory is carried on it as composeServerDirectory.
        var config = new DeployTargetConfig
        {
            Role = DeploymentPartRoles.Website,
            RootDirectory = "docs",
            ComposeFileLocation = "/docker-compose.yml",
            ComposeServerDirectory = "api",
        };
        var result = Result(
            Deployable("api", UnitRole.Server),
            Deployable("web", UnitRole.Website),
            Deployable("admin", UnitRole.Website));

        Assert.Equal("api", DetectionUnitBinding.Bind(config, result).Unit?.AppRoot);
    }

    [Fact]
    public void Bind_APlainWebsiteTarget_DoesNotUseTheComposeServerDirectory()
    {
        // Only a compose target hosts a server half; on any other website target the field is noise.
        var config = Website(root: "docs");
        config.ComposeServerDirectory = "api";
        var result = Result(Deployable("api", UnitRole.Server), Deployable("web", UnitRole.Website));

        Assert.Equal("web", DetectionUnitBinding.Bind(config, result).Unit?.AppRoot);
    }

    // ---- (c) the only compatible unit under the root ------------------------------------------

    [Fact]
    public void Bind_TakesTheOnlyCompatibleUnitUnderTheRoot()
    {
        // The SSR provisioner's real case: a Next.js app at apps/web under a target configured at apps.
        var config = Website(root: "apps");
        var result = Result(
            Deployable("apps/web", UnitRole.Website),
            Deployable("apps/api", UnitRole.Server),
            Deployable("marketing", UnitRole.Website));

        Assert.Equal("apps/web", DetectionUnitBinding.Bind(config, result).Unit?.AppRoot);
    }

    // ---- (d) the only compatible unit anywhere -------------------------------------------------

    [Fact]
    public void Bind_TakesTheOnlyCompatibleUnitInTheRepository()
    {
        var config = Website(root: "client");
        var result = Result(Deployable("frontend", UnitRole.Website), Deployable("backend", UnitRole.Server));

        Assert.Equal("frontend", DetectionUnitBinding.Bind(config, result).Unit?.AppRoot);
    }

    // ---- refusals ------------------------------------------------------------------------------

    [Fact]
    public void Bind_Ambiguous_IsNull_WithAReasonNamingTheCandidates()
    {
        var config = Website(root: "client");
        var result = Result(Deployable("site-a", UnitRole.Website), Deployable("site-b", UnitRole.Website));

        var (unit, reason) = DetectionUnitBinding.Bind(config, result);

        Assert.Null(unit);
        Assert.NotNull(reason);
        Assert.Contains("site-a", reason);
        Assert.Contains("site-b", reason);
    }

    [Fact]
    public void Bind_NoCompatibleUnit_IsNull_WithAReasonNamingWhatWasFound()
    {
        var config = Website(root: "client");
        var result = Result(Deployable("api", UnitRole.Server));

        var (unit, reason) = DetectionUnitBinding.Bind(config, result);

        Assert.Null(unit);
        Assert.Contains("api", reason);
    }

    [Fact]
    public void Bind_ADatabaseTarget_BindsNothing()
    {
        var config = new DeployTargetConfig { Role = DeploymentPartRoles.Database, RootDirectory = "" };
        var result = Result(Deployable("", UnitRole.Server));

        var (unit, reason) = DetectionUnitBinding.Bind(config, result);

        Assert.Null(unit);
        Assert.NotNull(reason);
    }

    [Fact]
    public void Bind_AnInconclusiveResult_BindsOnlyByStoredPathOrConfiguredDirectory()
    {
        // Detection could not see the whole repository, so "the only one" is not known to be the
        // only one: guessing from (c) or (d) would bind to whatever happened to be visible.
        var inconclusive = Result(Deployable("frontend", UnitRole.Website)) with
        {
            IsInconclusive = true,
            InconclusiveReasons = ["the tree listing was truncated"],
        };

        var guessed = DetectionUnitBinding.Bind(Website(root: "client"), inconclusive);
        var byRoot = DetectionUnitBinding.Bind(Website(root: "frontend"), inconclusive);
        var byStored = DetectionUnitBinding.Bind(Website(root: "client", stored: "frontend"), inconclusive);

        Assert.Null(guessed.Unit);
        Assert.NotNull(guessed.Reason);
        Assert.Equal("frontend", byRoot.Unit?.AppRoot);
        Assert.Equal("frontend", byStored.Unit?.AppRoot);
    }

    [Fact]
    public void Bind_AWebsiteAndAServerOnOneCoolifyInstance_NeverCrossBind_EvenWithTheSameRoot()
    {
        // A folder pick once set the root of every target on the same provider, so both targets of a
        // split-origin app on one Coolify instance can say rootDirectory "". Dispatch is by role.
        var website = Website(root: "");
        var server = Server(root: "");
        var result = Result(Deployable("api", UnitRole.Server), Deployable("web", UnitRole.Website));

        Assert.Equal("web", DetectionUnitBinding.Bind(website, result).Unit?.AppRoot);
        Assert.Equal("api", DetectionUnitBinding.Bind(server, result).Unit?.AppRoot);

        // And with each one's own directory configured, the other's unit is never taken.
        Assert.Equal("web", DetectionUnitBinding.Bind(Website(root: "web"), result).Unit?.AppRoot);
        Assert.Equal("api", DetectionUnitBinding.Bind(Server(root: "api"), result).Unit?.AppRoot);
        Assert.Equal("web", DetectionUnitBinding.Bind(Website(root: "api"), result).Unit?.AppRoot);
        Assert.Equal("api", DetectionUnitBinding.Bind(Server(root: "web"), result).Unit?.AppRoot);
    }

    // ---- plumbing ------------------------------------------------------------------------------

    private static DeployTargetConfig Website(string? root, string? stored = null) =>
        new() { Role = DeploymentPartRoles.Website, RootDirectory = root, DetectionUnitPath = stored };

    private static DeployTargetConfig Server(string? root, string? service = null) =>
        new() { Role = DeploymentPartRoles.Server, RootDirectory = root, ServiceDirectory = service };

    internal static DetectionResult Result(params DeployableUnit[] deployables) => new(
        SnapshotFixture.DefaultSha,
        PipelineVersion: 1,
        Workspaces: [],
        Units: deployables.Select(d => new Unit(
            d.AppRoot, d.AppRoot, Ecosystem.Node, RepositoryPath.Combine(d.AppRoot, "package.json")!, null,
            UnitKind.Application, [], InExampleDirectory: false, ManifestReadable: true)).ToArray(),
        Deployables: deployables,
        Ambiguities: [],
        OverridesApplied: [],
        IsInconclusive: false,
        InconclusiveReasons: []);

    internal static DeployableUnit Deployable(string appRoot, UnitRole role)
    {
        var manifest = RepositoryPath.Combine(appRoot, "package.json")!;
        var evidence = new Evidence(manifest, "test", "test", EvidenceTiers.OwnManifest);
        DetectedValue<string> Str(string v) => DetectedValue<string>.Detected(v, 0.8, evidence);
        return new DeployableUnit(
            appRoot,
            role,
            Str("vite"),
            DetectedValue<string>.Defaulted("20", "current LTS"),
            new DetectedBuild(
                DetectedValue<Builder>.Detected(Builder.Static, 0.9, evidence),
                Str(appRoot),
                Str(appRoot),
                Str("npm ci"),
                Str("npm run build"),
                Str(RepositoryPath.Combine(appRoot, "dist")!),
                DetectedValue<string>.NotApplicable("static build")),
            new DetectedRun(
                Str("npm start"),
                DetectedValue<int>.Detected(3000, 0.8, evidence),
                DetectedValue<string>.Defaulted("/", "site root")),
            0.9);
    }
}
