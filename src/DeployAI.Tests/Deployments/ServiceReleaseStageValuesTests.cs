using DeployAI.Core.Deployments;

namespace DeployAI.Tests.Deployments;

/// <summary>
/// The stored names of a service release's stages (plan item 4.1). These strings are persisted and
/// sent over the wire, so a renamed constant or a stage missing from the switch reads an existing
/// release back as a different stage.
/// </summary>
public class ServiceReleaseStageValuesTests
{
    public static TheoryData<ServiceReleaseStage, string> Stages => new()
    {
        { ServiceReleaseStage.Queued, "queued" },
        { ServiceReleaseStage.Skipped, "skipped" },
        { ServiceReleaseStage.Superseded, "superseded" },
        { ServiceReleaseStage.Preparing, "preparing" },
        { ServiceReleaseStage.Building, "building" },
        { ServiceReleaseStage.HealthChecking, "health_checking" },
        { ServiceReleaseStage.Live, "live" },
        { ServiceReleaseStage.Failed, "failed" },
        { ServiceReleaseStage.Replaced, "replaced" },
        { ServiceReleaseStage.RolledBack, "rolled_back" },
    };

    [Theory]
    [MemberData(nameof(Stages))]
    public void ToValue_WritesTheSnakeCaseName(ServiceReleaseStage stage, string expected)
    {
        Assert.Equal(expected, ServiceReleaseStageValues.ToValue(stage));
    }

    [Fact]
    public void EveryStage_RoundTripsThroughItsStoredValue()
    {
        foreach (var stage in Enum.GetValues<ServiceReleaseStage>())
        {
            Assert.True(ServiceReleaseStageValues.TryParse(ServiceReleaseStageValues.ToValue(stage), out var parsed));
            Assert.Equal(stage, parsed);
        }
    }

    [Fact]
    public void EveryStage_HasADistinctValue()
    {
        var values = Enum.GetValues<ServiceReleaseStage>().Select(ServiceReleaseStageValues.ToValue).ToList();
        Assert.Equal(values.Count, values.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public void TryParse_IgnoresCase()
    {
        Assert.True(ServiceReleaseStageValues.TryParse("HEALTH_CHECKING", out var stage));
        Assert.Equal(ServiceReleaseStage.HealthChecking, stage);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("starting")]
    [InlineData("HealthChecking")]
    [InlineData("rolledback")]
    [InlineData("9")]
    public void TryParse_RefusesAnUnknownValue(string? value)
    {
        Assert.False(ServiceReleaseStageValues.TryParse(value, out _));
    }

    [Theory]
    [InlineData(ServiceReleaseStage.Skipped, true)]
    [InlineData(ServiceReleaseStage.Superseded, true)]
    [InlineData(ServiceReleaseStage.Failed, true)]
    [InlineData(ServiceReleaseStage.Replaced, true)]
    [InlineData(ServiceReleaseStage.RolledBack, true)]
    [InlineData(ServiceReleaseStage.Live, true)]
    [InlineData(ServiceReleaseStage.Queued, false)]
    [InlineData(ServiceReleaseStage.Preparing, false)]
    [InlineData(ServiceReleaseStage.Building, false)]
    [InlineData(ServiceReleaseStage.HealthChecking, false)]
    public void IsTerminal_EndsARunOnlyAtAnOutcome(ServiceReleaseStage stage, bool expected)
    {
        Assert.Equal(expected, ServiceReleaseStageValues.IsTerminal(stage));
    }
}
