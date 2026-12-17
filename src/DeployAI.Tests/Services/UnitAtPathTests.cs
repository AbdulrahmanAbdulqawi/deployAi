using DeployAI.Api.Services.Detection;
using DeployAI.Core.Detection;
using static DeployAI.Tests.Services.DetectionUnitBindingTests;

namespace DeployAI.Tests.Services;

/// <summary>
/// Which detected unit the wizard's scan endpoints answer for, given the folder they were asked about
/// (plan item 1.35). Before this each of build-profile, server-build-profile, database-requirements and
/// env-schema answered "where is the app" its own way (<c>docs/research/deployat-current-detection.md</c>
/// §1.2), and a folder holding an API and its tests became whichever project sorted first (D6).
/// </summary>
public class UnitAtPathTests
{
    [Fact]
    public void Find_AnExactAppRoot_WinsOverAUnitBelowIt()
    {
        var result = Result(Deployable("api", UnitRole.Server), Deployable("api/admin", UnitRole.Server));

        var (unit, reason) = UnitAtPath.Find(result, "api", UnitRole.Server);

        Assert.Equal("api", unit?.AppRoot);
        Assert.Null(reason);
    }

    [Fact]
    public void Find_MatchesThePathInAnyForm()
    {
        var result = Result(Deployable("web", UnitRole.Website));

        Assert.Equal("web", UnitAtPath.Find(result, "./web/", UnitRole.Website).Unit?.AppRoot);
    }

    [Fact]
    public void Find_TheSingleUnitOfTheRoleUnderThePath()
    {
        // A server configured at its folder, the app two levels below: the resolver's one-level
        // descent never found it.
        var result = Result(Deployable("backend/src/Api", UnitRole.Server), Deployable("web", UnitRole.Website));

        var (unit, reason) = UnitAtPath.Find(result, "backend", UnitRole.Server);

        Assert.Equal("backend/src/Api", unit?.AppRoot);
        Assert.Null(reason);
    }

    [Fact]
    public void Find_IgnoresUnitsOfAnotherRole()
    {
        var result = Result(Deployable("web", UnitRole.Website), Deployable("api", UnitRole.Server));

        Assert.Equal("api", UnitAtPath.Find(result, "", UnitRole.Server).Unit?.AppRoot);
        Assert.Null(UnitAtPath.Find(result, "api", UnitRole.Website).Unit);
    }

    [Fact]
    public void Find_TheRepositoryRoot_IsTheNullOrEmptyPath()
    {
        var result = Result(Deployable("web", UnitRole.Website));

        Assert.Equal("web", UnitAtPath.Find(result, null, UnitRole.Website).Unit?.AppRoot);
        Assert.Equal("web", UnitAtPath.Find(result, "  ", UnitRole.Website).Unit?.AppRoot);
    }

    [Fact]
    public void Find_SeveralUnitsUnderThePath_SettledByTheOneBuiltFromIt()
    {
        // Both APIs live under backend; only one builds from backend itself — the server configured at
        // its build root.
        var builtHere = WithBuildContext(Deployable("backend/src/Api", UnitRole.Server), "backend");
        var other = WithBuildContext(Deployable("backend/tools/Admin", UnitRole.Server), "backend/tools/Admin");
        var result = Result(builtHere, other);

        var (unit, reason) = UnitAtPath.Find(result, "backend", UnitRole.Server);

        Assert.Equal("backend/src/Api", unit?.AppRoot);
        Assert.Null(reason);
    }

    [Fact]
    public void Find_TheUnitWhoseBuildContextIsThePath_WhenNoneIsUnderIt()
    {
        // The build context is above the app: a server rooted at its context folder by a user.
        var unit = WithBuildContext(Deployable("services/api", UnitRole.Server), "services");
        var result = Result(unit, Deployable("web", UnitRole.Website));

        Assert.Equal("services/api", UnitAtPath.Find(result, "services", UnitRole.Server).Unit?.AppRoot);
    }

    [Fact]
    public void Find_TwoCandidates_IsNoAnswer_NeverTheFirst()
    {
        // D6: the first of two was how a test project got deployed as the server.
        var result = Result(Deployable("apps/api", UnitRole.Server), Deployable("apps/admin", UnitRole.Server));

        var (unit, reason) = UnitAtPath.Find(result, "apps", UnitRole.Server);

        Assert.Null(unit);
        Assert.Equal("more than one app under apps", reason);
    }

    [Fact]
    public void Find_NothingThere_SaysSo()
    {
        var result = Result(Deployable("web", UnitRole.Website));

        var (unit, reason) = UnitAtPath.Find(result, "api", UnitRole.Server);

        Assert.Null(unit);
        Assert.False(string.IsNullOrWhiteSpace(reason));
    }

    // ---- the layout a scan reads through ------------------------------------------------------

    [Fact]
    public void LayoutFor_SearchesUpToTheAskedFolder_NearestFirst()
    {
        // The API builds from its own directory; the compose file declaring its database sits in the
        // folder the user configured. The unit's own layout jumped straight to the root (D16).
        var unit = Deployable("backend/src/Api", UnitRole.Server);

        var layout = UnitAtPath.LayoutFor(unit, "backend");

        Assert.Equal(["backend/src/Api", "backend/src", "backend", ""], layout.SearchPath);
        Assert.Equal("backend/src/Api", layout.ProjectDirectory);
        Assert.Equal("backend/src/Api", layout.BuildRoot);
    }

    [Fact]
    public void LayoutFor_TheAppsOwnFolderOrTheRoot_IsTheUnitsLayout()
    {
        var unit = Deployable("backend/src/Api", UnitRole.Server);
        var own = BoundUnitLayoutSource.LayoutFor(unit);

        Assert.Equal(own.SearchPath, UnitAtPath.LayoutFor(unit, "backend/src/Api").SearchPath);
        Assert.Equal(own.SearchPath, UnitAtPath.LayoutFor(unit, null).SearchPath);
    }

    private static DeployableUnit WithBuildContext(DeployableUnit unit, string context)
    {
        var evidence = new Evidence(unit.AppRoot, "test", "test", EvidenceTiers.OwnManifest);
        return unit with
        {
            Build = unit.Build with { BuildContext = DetectedValue<string>.Detected(context, 0.9, evidence) },
        };
    }
}
