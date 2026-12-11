using DeployAI.Core.AppSpec;
using DeployAI.Core.Deployments;
using DeployAI.Data.Entities;

namespace DeployAI.Tests.Deployments;

/// <summary>
/// Plan items 5.4 and 5.8 (owner decision D-O): a preview is named after its pull request, lives seven days
/// after its last push, and is reached at <c>pr-&lt;n&gt;-&lt;app&gt;.&lt;server-ip&gt;.sslip.io</c> until a
/// platform domain exists.
/// </summary>
public class PreviewEnvironmentsTests
{
    [Fact]
    public void TheEnvironmentIsNamedAfterThePullRequest() =>
        Assert.Equal("pr-12", PreviewEnvironments.EnvironmentName(12));

    [Fact]
    public void APreviewExpiresSevenDaysAfterItsLastPush()
    {
        var push = new DateTimeOffset(2026, 12, 11, 10, 0, 0, TimeSpan.Zero);
        Assert.Equal(push.AddDays(7), PreviewEnvironments.ExpiresAt(push));
    }

    [Fact]
    public void TheAddressIsTheFreeSslipNameOfTheServer() =>
        Assert.Equal("http://pr-12-web.203.0.113.7.sslip.io", PreviewEnvironments.Address(12, "web", "203.0.113.7"));

    [Fact]
    public void AServiceNameIsMadeIntoOneHostnameLabel() =>
        Assert.Equal("http://pr-3-my-api.203.0.113.7.sslip.io", PreviewEnvironments.Address(3, "My_API", "203.0.113.7"));

    [Fact]
    public void ALongServiceNameIsCut_NeverThePullRequestNumber()
    {
        var address = PreviewEnvironments.Address(4711, new string('a', 80), "203.0.113.7")!;
        var label = new Uri(address).Host.Split('.')[0];
        Assert.Equal(63, label.Length);
        Assert.StartsWith("pr-4711-", label);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("coolify.example.com")]
    [InlineData("2001:db8::1")]
    public void NoAddressIsMadeUpWhenTheServerHasNoPlainIp(string? server) =>
        Assert.Null(PreviewEnvironments.Address(12, "web", server));

    [Fact]
    public void TheDataLayersPreviewKind_IsCoresPreviewValue() =>
        Assert.Equal(EnvironmentKindValues.Preview, DeployEnvironment.PreviewKind);
}
