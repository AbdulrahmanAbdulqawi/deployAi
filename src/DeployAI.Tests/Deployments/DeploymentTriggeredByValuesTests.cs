using DeployAI.Core.Deployments;

namespace DeployAI.Tests.Deployments;

/// <summary>
/// The stored "who started this deployment" value. A rollback (plan item 4.1) has to be stored as
/// itself: read back as a user deploy, a rollback is indistinguishable from the release it undid.
/// </summary>
public class DeploymentTriggeredByValuesTests
{
    [Theory]
    [InlineData(DeploymentTriggeredBy.User, "user")]
    [InlineData(DeploymentTriggeredBy.Webhook, "webhook")]
    [InlineData(DeploymentTriggeredBy.Rollback, "rollback")]
    public void ToApiValue_WritesTheStoredName(DeploymentTriggeredBy triggeredBy, string expected)
    {
        Assert.Equal(expected, DeploymentTriggeredByValues.ToApiValue(triggeredBy));
    }

    [Fact]
    public void EveryTrigger_RoundTripsThroughItsStoredValue()
    {
        foreach (var triggeredBy in Enum.GetValues<DeploymentTriggeredBy>())
        {
            Assert.Equal(
                triggeredBy,
                DeploymentTriggeredByValues.FromApiValue(DeploymentTriggeredByValues.ToApiValue(triggeredBy)));
        }
    }

    [Fact]
    public void FromApiValue_ReadsRollbackWhateverItsCase()
    {
        Assert.Equal(DeploymentTriggeredBy.Rollback, DeploymentTriggeredByValues.FromApiValue("ROLLBACK"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("something-else")]
    public void FromApiValue_DefaultsAnUnknownValueToUser(string? value)
    {
        Assert.Equal(DeploymentTriggeredBy.User, DeploymentTriggeredByValues.FromApiValue(value));
    }
}
