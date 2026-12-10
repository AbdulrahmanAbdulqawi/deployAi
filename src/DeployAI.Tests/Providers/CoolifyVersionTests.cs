using DeployAI.Providers.Coolify;

namespace DeployAI.Tests.Providers;

/// <summary>
/// Reading Coolify's <c>GET /version</c> answer (plan item 3.32). Anything DeployAt cannot read as a
/// version is false, never a guessed version: a guess would either send a field an old instance
/// rejects or withhold one a new instance would have taken.
/// </summary>
public class CoolifyVersionTests
{
    [Theory]
    [InlineData("4.6.0", 4, 6, 0)]
    [InlineData("v4.7.10", 4, 7, 10)]
    [InlineData("\"4.6.0\"", 4, 6, 0)]
    [InlineData("4.0.0-beta.420", 4, 0, 0)]
    [InlineData("  4.5.2\n", 4, 5, 2)]
    public void TryParse_ReadsTheVersion(string raw, int major, int minor, int build)
    {
        Assert.True(CoolifyVersion.TryParse(raw, out var version));
        Assert.Equal(new Version(major, minor, build), version);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("<html>Not Found</html>")]
    [InlineData("{\"message\":\"Unauthenticated.\"}")]
    [InlineData("four point six")]
    public void TryParse_RefusesWhatIsNotAVersion(string? raw)
    {
        Assert.False(CoolifyVersion.TryParse(raw, out _));
    }

    [Fact]
    public void DockerfileTargetBuild_ArrivedInFourSix()
    {
        Assert.Equal(new Version(4, 6, 0), CoolifyVersion.DockerfileTargetBuild);
    }
}
