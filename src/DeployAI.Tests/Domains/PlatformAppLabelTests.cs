using DeployAI.Core.Deployments;
using DeployAI.Core.Domains;

namespace DeployAI.Tests.Domains;

/// <summary>
/// The naming rule for an app's address on DeployAt's own domain (plan item 6.6, D-R). Every user shares
/// one zone, so a name chosen from the project name alone would hand the second "shop" the first one's
/// address, or let anyone claim a name that reads as someone else's. The label carries a suffix derived
/// from the deploy target's id, is stored when first given, and is never derived again.
/// </summary>
public class PlatformAppLabelTests
{
    private static readonly Guid TargetA = Guid.Parse("6f1c1f0e-8a8e-4f62-9d55-0d0f8a1c2b3d");
    private static readonly Guid TargetB = Guid.Parse("0b9d2c7a-1e44-4b3f-8f7e-5c6a9d8e7f10");

    [Fact]
    public void TheLabelIsTheProjectSlug_ThenASuffixFromTheTarget()
    {
        var label = PlatformAppLabel.Build("My Shop", TargetA, DeploymentPartRoles.Website);

        Assert.Matches("^my-shop-[a-z2-7]{6}$", label);
    }

    [Fact]
    public void TheSameTarget_AlwaysGetsTheSameLabel()
    {
        Assert.Equal(
            PlatformAppLabel.Build("shop", TargetA, DeploymentPartRoles.Website),
            PlatformAppLabel.Build("shop", TargetA, DeploymentPartRoles.Website));
    }

    [Fact]
    public void TwoUsersCallingTheirAppShop_GetDifferentLabels()
    {
        Assert.NotEqual(
            PlatformAppLabel.Build("shop", TargetA, DeploymentPartRoles.Website),
            PlatformAppLabel.Build("shop", TargetB, DeploymentPartRoles.Website));
    }

    [Fact]
    public void AServer_IsMarkedAsTheApi_SoTheTwoHalvesOfOneAppCanBeToldApart()
    {
        Assert.Matches("^shop-api-[a-z2-7]{6}$", PlatformAppLabel.Build("shop", TargetA, DeploymentPartRoles.Server));
    }

    [Theory]
    [InlineData("متجري")]
    [InlineData("---")]
    [InlineData("")]
    public void ANameWithNothingUsable_StillGetsAValidLabel(string projectName)
    {
        Assert.Matches("^app-[a-z2-7]{6}$", PlatformAppLabel.Build(projectName, TargetA, DeploymentPartRoles.Website));
    }

    [Fact]
    public void AVeryLongName_IsCutSoTheLabelStaysWithinSixtyThreeCharacters()
    {
        var label = PlatformAppLabel.Build(new string('a', 200), TargetA, DeploymentPartRoles.Server, suffixLength: 16);

        Assert.True(label.Length <= 63, label);
        Assert.True(PlatformAppLabel.IsValid(label), label);
    }

    [Fact]
    public void ALongerSuffix_ExtendsTheShorterOne_SoACollisionCanBeResolvedWithoutRenaming()
    {
        var shortLabel = PlatformAppLabel.Build("shop", TargetA, DeploymentPartRoles.Website);
        var longLabel = PlatformAppLabel.Build("shop", TargetA, DeploymentPartRoles.Website, suffixLength: 10);

        Assert.StartsWith(shortLabel, longLabel);
        Assert.Equal(shortLabel.Length + 4, longLabel.Length);
    }

    [Theory]
    [InlineData("shop-abc123", true)]
    [InlineData("-shop", false)]
    [InlineData("shop-", false)]
    [InlineData("xn--shop", false)]
    [InlineData("Shop", false)]
    [InlineData("shop.app", false)]
    [InlineData("", false)]
    public void IsValid_AcceptsOnlyALowercaseLdhLabel(string label, bool valid)
    {
        Assert.Equal(valid, PlatformAppLabel.IsValid(label));
    }

    [Theory]
    [InlineData("shop-abc123.deployat.com", "deployat.com", true)]
    [InlineData("SHOP.DEPLOYAT.COM", "deployat.com", true)]
    [InlineData("deployat.com", "deployat.com", true)]
    [InlineData("a.b.deployat.com", "deployat.com", true)]
    [InlineData("notdeployat.com", "deployat.com", false)]
    [InlineData("shop.example.com", "deployat.com", false)]
    [InlineData("shop.deployat.com", "", false)]
    public void IsUnder_MatchesTheDomainAndEverythingBelowIt(string hostname, string domain, bool under)
    {
        Assert.Equal(under, PlatformAppLabel.IsUnder(hostname, domain));
    }
}
