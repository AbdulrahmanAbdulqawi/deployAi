using DeployAI.Infrastructure.Detection;

namespace DeployAI.Tests.Detection;

/// <summary>
/// Workspace member globs, expanded once against the full tree index (research §4.1). The platforms
/// this replaces each lost something here: Vercel expands every pattern independently and so cannot
/// honour a <c>!</c> negation, and its depth cap misses an app four levels down (fixture 29); a
/// prefix walk that stops at the first <c>*</c> never reaches <c>apps/marketing/site</c> through
/// <c>apps/**</c> (fixture 26).
/// </summary>
public class WorkspaceGlobTests
{
    [Theory]
    [InlineData("apps/*", "apps/web", true)]
    [InlineData("apps/*", "apps/marketing/site", false)]
    [InlineData("apps/*", "apps", false)]
    [InlineData("apps/**", "apps/marketing/site", true)]
    [InlineData("apps/**", "apps/web", true)]
    [InlineData("**", "code/platform/apps/web", true)]
    [InlineData("code/**/web", "code/platform/apps/web", true)]
    [InlineData("code/**/web", "code/web", true)]
    [InlineData("code/**/web", "code/platform/apps/api", false)]
    [InlineData("packages/a", "packages/a", true)]
    [InlineData("packages/a", "packages/ab", false)]
    [InlineData("packages/ui-*", "packages/ui-kit", true)]
    [InlineData("packages/ui-*", "packages/core", false)]
    [InlineData("packages/?", "packages/a", true)]
    [InlineData("packages/?", "packages/ab", false)]
    [InlineData("**/test/**", "packages/foo/test", true)]
    [InlineData("**/test/**", "packages/foo/testing", false)]
    [InlineData("Apps/*", "apps/web", false)] // case-sensitive, like git
    public void IsMatch_IsSegmentAware(string pattern, string path, bool expected)
    {
        Assert.Equal(expected, WorkspaceGlob.IsMatch(pattern, path));
    }

    [Fact]
    public void Expand_HonoursNegation_Fixture24()
    {
        var members = WorkspaceGlob.Expand(
            "",
            ["packages/*", "!packages/legacy"],
            ["packages/a", "packages/b", "packages/legacy"]);

        Assert.Equal(["packages/a", "packages/b"], members);
    }

    [Fact]
    public void Expand_NegationWinsRegardlessOfOrder()
    {
        var members = WorkspaceGlob.Expand(
            "",
            ["!packages/legacy", "packages/*"],
            ["packages/a", "packages/legacy"]);

        Assert.Equal(["packages/a"], members);
    }

    [Fact]
    public void Expand_NeverReachesIntoNodeModules()
    {
        var members = WorkspaceGlob.Expand(
            "",
            ["apps/**"],
            ["apps/web", "apps/web/node_modules/left-pad", "apps/node_modules/x", "apps/marketing/site"]);

        Assert.Equal(["apps/marketing/site", "apps/web"], members);
    }

    [Fact]
    public void Expand_IsRelativeToTheWorkspaceRoot_AndReturnsRepoRelativePaths()
    {
        var members = WorkspaceGlob.Expand(
            "frontend",
            ["./apps/*/", "packages/*"],
            ["frontend/apps/web", "frontend/packages/ui", "apps/other", "frontend"]);

        Assert.Equal(["frontend/apps/web", "frontend/packages/ui"], members);
    }

    [Fact]
    public void Expand_NeverReturnsTheWorkspaceRootItself_OrAPatternThatLeavesIt()
    {
        var members = WorkspaceGlob.Expand(
            "",
            ["**", "../outside/*"],
            ["", "apps/web"]);

        Assert.Equal(["apps/web"], members);
    }
}
