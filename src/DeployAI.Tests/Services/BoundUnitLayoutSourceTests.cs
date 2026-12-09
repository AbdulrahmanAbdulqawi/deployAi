using DeployAI.Api.Services.Detection;
using DeployAI.Core.Detection;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.GitHub;
using DeployAI.Tests.Detection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace DeployAI.Tests.Services;

/// <summary>
/// The layout deploy-time file readers read through, taken from the detected unit at the pinned ref
/// (plan item 1.19) rather than from the layout resolver's one-level descent (deleted in plan item 1.45).
/// </summary>
/// <remarks>
/// The resolver looked in the configured directory and one level below it. An API at
/// <c>backend/src/Api</c> configured as <c>backend</c> is two levels down, so the required-config
/// check, storage auto-provisioning and the Railway database scan all read nothing and reported
/// "no requirement" for an app that needed one (DD-2). Detection already knows where the unit is and
/// what its build context is; this source hands that to the readers without changing their code. When
/// detection has no unit to give, it says so with an unread layout (plan item 1.41) rather than guess.
/// </remarks>
public class BoundUnitLayoutSourceTests
{
    private const string Sha = SnapshotFixture.DefaultSha;
    private const string Token = "gh-token";

    private readonly Mock<IDetectionService> _detection = new(MockBehavior.Strict);

    // ---- the detected unit ----------------------------------------------------------------------

    [Fact]
    public async Task ADotnetUnit_GivesItsAppRoot_ItsBuildContext_AndTheSearchPathBetweenThem()
    {
        var (project, target) = Server("""{"role":"server","rootDirectory":"backend"}""");
        Detects(Dotnet("src/Api", DetectedValue<string>.Detected("src", 0.9, Evidence())));

        var bound = await Source().ResolveAsync(project, target, Sha, Token, CancellationToken.None);

        Assert.Equal(BoundLayoutSource.Detection, bound.Source);
        Assert.Null(bound.FallbackReason);
        Assert.Equal("src/Api", bound.Unit?.AppRoot);
        Assert.Equal("src", bound.Layout.BuildRoot);
        Assert.Equal("src/Api", bound.Layout.ProjectDirectory);
        Assert.Equal("src/Api/Api.csproj", bound.Layout.EntryProjectPath);
        Assert.Equal(["src/Api", "src", ""], bound.Layout.SearchPath);
        Assert.False(bound.Layout.IsInconclusive);
    }

    [Fact]
    public async Task EveryDirectoryBetweenTheAppAndItsBuildContext_IsOnTheSearchPath_NearestFirst()
    {
        var (project, target) = Server("""{"role":"server","rootDirectory":"backend"}""");
        Detects(Dotnet("backend/src/Api", DetectedValue<string>.Detected("backend", 0.9, Evidence())));

        var bound = await Source().ResolveAsync(project, target, Sha, Token, CancellationToken.None);

        Assert.Equal(["backend/src/Api", "backend/src", "backend", ""], bound.Layout.SearchPath);
    }

    [Fact]
    public async Task AUserSetBuildContext_IsHonoured()
    {
        var (project, target) = Server("""{"role":"server","rootDirectory":"backend"}""");
        Detects(Dotnet("src/Api", DetectedValue<string>.UserSet("", [], changedSinceChosen: false)));

        var bound = await Source().ResolveAsync(project, target, Sha, Token, CancellationToken.None);

        Assert.Equal(BoundLayoutSource.Detection, bound.Source);
        Assert.Equal("", bound.Layout.BuildRoot);
        Assert.Equal(["src/Api", "src", ""], bound.Layout.SearchPath);
    }

    [Fact]
    public async Task AnInconclusiveBuildContext_FallsBackToTheAppRoot_NotToAGuess()
    {
        var (project, target) = Server("""{"role":"server","rootDirectory":"backend"}""");
        Detects(Dotnet("src/Api", DetectedValue<string>.Inconclusive("two solutions disagree")));

        var bound = await Source().ResolveAsync(project, target, Sha, Token, CancellationToken.None);

        Assert.Equal(BoundLayoutSource.Detection, bound.Source);
        Assert.Equal("src/Api", bound.Layout.BuildRoot);
        Assert.Equal("src/Api", bound.Layout.ProjectDirectory);
        Assert.Equal(["src/Api", ""], bound.Layout.SearchPath);
    }

    [Fact]
    public async Task AComposeTarget_BindsItsServerHalf_NotTheWebsiteAtItsOwnRoot()
    {
        // A compose target's own root is the website half ("client"); the server code it deploys
        // alongside lives at ComposeServerDirectory. Reading the website's directory sent the
        // database scan looking for appsettings.json under client/ and reported no requirement.
        var (project, target) = Server(
            """{"role":"website","rootDirectory":"client","composeFileLocation":"docker-compose.yml","composeServerDirectory":"server/Api"}""");
        Detects(
            DetectionUnitBindingTests.Deployable("client", UnitRole.Website),
            Dotnet("server/Api", DetectedValue<string>.Detected("server", 0.9, Evidence())));

        var bound = await Source().ResolveAsync(project, target, Sha, Token, CancellationToken.None);

        Assert.Equal(BoundLayoutSource.Detection, bound.Source);
        Assert.Equal("server/Api", bound.Unit?.AppRoot);
        Assert.Equal("server/Api", bound.Layout.ProjectDirectory);
        Assert.Equal("server", bound.Layout.BuildRoot);
    }

    // ---- no unit: an explicit "could not tell", never the resolver (plan item 1.41) ------------

    [Fact]
    public async Task AnAmbiguousRepository_IsUnbound_Inconclusive_AtTheConfiguredDirectory_WithBindsReason()
    {
        // Two .NET servers and a target that names neither. The resolver's one-level descent used to
        // answer this with its own guess, and a guess read as "no requirement" when it missed.
        var (project, target) = Server("""{"role":"server","rootDirectory":"backend","serviceDirectory":"backend/svc"}""");
        Detects(
            Dotnet("api-one", DetectedValue<string>.Detected("api-one", 0.9, Evidence())),
            Dotnet("api-two", DetectedValue<string>.Detected("api-two", 0.9, Evidence())));

        var bound = await Source().ResolveAsync(project, target, Sha, Token, CancellationToken.None);

        Assert.Equal(BoundLayoutSource.Unbound, bound.Source);
        Assert.Null(bound.Unit);
        Assert.True(bound.Layout.IsInconclusive);
        Assert.Empty(bound.Layout.DirectoriesRead);
        Assert.Equal("backend/svc", bound.Layout.ProjectDirectory);
        Assert.Equal(["backend/svc"], bound.Layout.SearchPath);
        Assert.Null(bound.Layout.EntryProjectPath);
        Assert.Contains("Choose which one it deploys", bound.FallbackReason);
    }

    [Fact]
    public async Task AComposeTargetWithNoUnit_IsUnboundAtTheComposeServerDirectory()
    {
        var (project, target) = Server(
            """{"role":"website","rootDirectory":"client","composeFileLocation":"docker-compose.yml","composeServerDirectory":"server"}""");
        Detects();

        var bound = await Source().ResolveAsync(project, target, Sha, Token, CancellationToken.None);

        Assert.Equal(BoundLayoutSource.Unbound, bound.Source);
        Assert.True(bound.Layout.IsInconclusive);
        Assert.Equal("server", bound.Layout.ProjectDirectory);
    }

    [Fact]
    public async Task DetectionThatThrows_IsUnbound_AndTheReasonCarriesTheMessage()
    {
        var (project, target) = Server("""{"role":"server","rootDirectory":"backend"}""");
        _detection.Setup(d => d.DetectAsync(project, Sha, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("snapshot store exploded"));

        var bound = await Source().ResolveAsync(project, target, Sha, Token, CancellationToken.None);

        Assert.Equal(BoundLayoutSource.Unbound, bound.Source);
        Assert.True(bound.Layout.IsInconclusive);
        Assert.Contains("snapshot store exploded", bound.FallbackReason);
    }

    [Fact]
    public async Task Cancellation_IsNotSwallowedAsUnbound()
    {
        var (project, target) = Server("""{"role":"server","rootDirectory":"backend"}""");
        _detection.Setup(d => d.DetectAsync(project, Sha, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException());

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Source().ResolveAsync(project, target, Sha, Token, CancellationToken.None));
    }

    [Fact]
    public async Task AnUnreadableRepository_IsUnbound_WithDetectionsReason()
    {
        var (project, target) = Server("""{"role":"server","rootDirectory":"backend"}""");
        _detection.Setup(d => d.DetectAsync(project, Sha, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProjectDetection(null, null, "Could not read the repository at main: rate limited"));

        var bound = await Source().ResolveAsync(project, target, Sha, Token, CancellationToken.None);

        Assert.Equal(BoundLayoutSource.Unbound, bound.Source);
        Assert.True(bound.Layout.IsInconclusive);
        Assert.Equal("backend", bound.Layout.ProjectDirectory);
        Assert.Equal("Could not read the repository at main: rate limited", bound.FallbackReason);
    }

    [Fact]
    public async Task ATargetWithNoConfiguredDirectory_IsUnboundAtTheRepositoryRoot()
    {
        var (project, target) = Server("""{"role":"server"}""");
        Detects();

        var bound = await Source().ResolveAsync(project, target, Sha, Token, CancellationToken.None);

        Assert.Equal(BoundLayoutSource.Unbound, bound.Source);
        Assert.Equal("", bound.Layout.ProjectDirectory);
        Assert.Equal([""], bound.Layout.SearchPath);
    }

    // ---- read-only ------------------------------------------------------------------------------

    [Fact]
    public async Task TheBindingIsNeverWritten_TheTargetsConfigIsUnchanged()
    {
        const string json = """{"role":"server","rootDirectory":"backend"}""";
        var (project, target) = Server(json);
        Detects(Dotnet("src/Api", DetectedValue<string>.Detected("src", 0.9, Evidence())));

        var bound = await Source().ResolveAsync(project, target, Sha, Token, CancellationToken.None);

        Assert.Equal(BoundLayoutSource.Detection, bound.Source);
        Assert.Equal(json, target.ConfigJson);
        // The strict mock would throw on DetectForTargetAsync, the call that stores a binding.
        _detection.Verify(d => d.DetectForTargetAsync(
            It.IsAny<Project>(), It.IsAny<DeployTarget>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ---- plumbing -------------------------------------------------------------------------------

    private BoundUnitLayoutSource Source() =>
        new(_detection.Object, NullLogger<BoundUnitLayoutSource>.Instance);

    private void Detects(params DeployableUnit[] deployables) =>
        _detection.Setup(d => d.DetectAsync(It.IsAny<Project>(), Sha, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProjectDetection(
                SnapshotFixture.Repo("acme/shop").At(Sha).Build(),
                DetectionUnitBindingTests.Result(deployables),
                null));

    private static (Project Project, DeployTarget Target) Server(string configJson)
    {
        var project = new Project
        {
            Id = Guid.NewGuid(),
            UserId = Guid.NewGuid(),
            Name = "Shop",
            GitHubRepoFullName = "acme/shop",
            DefaultBranch = "main",
        };
        var target = new DeployTarget
        {
            Id = Guid.NewGuid(),
            ProjectId = project.Id,
            ProviderName = "coolify",
            ConfigJson = configJson,
        };
        project.DeployTargets.Add(target);
        return (project, target);
    }

    private static Evidence Evidence() => new("src/Api/Api.csproj", "test", "test", EvidenceTiers.OwnManifest);

    private static DeployableUnit Dotnet(string appRoot, DetectedValue<string> buildContext)
    {
        var unit = DetectionUnitBindingTests.Deployable(appRoot, UnitRole.Server);
        var name = appRoot.Split('/')[^1];
        return unit with
        {
            ManifestPath = $"{appRoot}/{name}.csproj",
            Build = unit.Build with { BuildContext = buildContext },
        };
    }
}
