using DeployAI.Core.AppSpec;
using DeployAI.Core.Providers;

namespace DeployAI.Tests.AppSpec;

/// <summary>
/// The outcome wording of an applied reconcile plan (plan item 3.22). 3.16 wrote the plan's
/// <c>Describe()</c> lines into the deploy log after applying them, so a worker DeployAI had just
/// created read "Would create 'worker'…" — the log said what might happen after it had happened.
/// An applied action is worded as what was done; everything else keeps the plan's own line.
/// </summary>
public class ReconcilePlanOutcomeTests
{
    private static string Applied(ReconcileAction action) =>
        ReconcilePlan.DescribeOutcome(new ActionOutcome(action, ReconcileActionStatus.Applied));

    [Fact]
    public void EnsureEnvironment_Applied_SaysItWasMadeSure()
    {
        var line = Applied(new ReconcileAction.EnsureEnvironment("proj-1", "production"));

        Assert.Equal("Made sure the environment 'production' exists.", line);
    }

    [Fact]
    public void CreateApplication_Applied_SaysItWasCreated_WithItsCommand()
    {
        var line = Applied(new ReconcileAction.CreateApplication("worker", ServiceKind.Worker, "app-api", "node worker.js"));

        Assert.Equal("Created 'worker' as a worker service, built the same way as its sibling. It runs: node worker.js", line);
    }

    [Fact]
    public void CreateApplication_Applied_WithoutACommand_SaysNothingAboutOne()
    {
        var line = Applied(new ReconcileAction.CreateApplication("internal", ServiceKind.Private, "app-api", null));

        Assert.Equal("Created 'internal' as a private service, built the same way as its sibling.", line);
    }

    [Fact]
    public void ApplyKindSettings_Applied_HealthOff_SaysWhatWasSet()
    {
        var line = Applied(new ReconcileAction.ApplyKindSettings(
            "worker", "app-w", ServiceKind.Worker, true, new KindHealth.Off("a worker listens on nothing")));

        Assert.Equal(
            "Set 'worker' up as a worker service: removed any public address; turned its health check off (a worker listens on nothing).",
            line);
    }

    [Fact]
    public void ApplyKindSettings_Applied_HealthCommand_SaysWhatWasSet()
    {
        var line = Applied(new ReconcileAction.ApplyKindSettings(
            "worker", "app-w", ServiceKind.Worker, false, new KindHealth.Command("pgrep node")));

        Assert.Equal("Set 'worker' up as a worker service: checks its health by running: pgrep node.", line);
    }

    [Fact]
    public void DeleteApplication_Applied_SaysItWasRemovedAsApproved()
    {
        var line = Applied(new ReconcileAction.DeleteApplication(
            "old-worker", "app-old", "the spec no longer declares it", RequiresConsent: false));

        Assert.Equal("Removed 'old-worker' (the spec no longer declares it), as you approved.", line);
    }

    [Fact]
    public void EveryAppliedAction_IsWordedAsDone_NotAsAPlan()
    {
        ReconcileAction[] actions =
        [
            new ReconcileAction.EnsureEnvironment("p", "production"),
            new ReconcileAction.CreateApplication("w", ServiceKind.Worker, "t", "run"),
            new ReconcileAction.ApplyKindSettings("w", "a", ServiceKind.Worker, true, new KindHealth.Off("x")),
            new ReconcileAction.DeleteApplication("w", "a", "gone", RequiresConsent: false)
        ];

        Assert.All(actions, action =>
            Assert.False(Applied(action).StartsWith("Would", StringComparison.Ordinal), Applied(action)));
    }

    [Theory]
    [InlineData(ReconcileActionStatus.Unchanged)]
    [InlineData(ReconcileActionStatus.Refused)]
    [InlineData(ReconcileActionStatus.SkippedNeedsConsent)]
    [InlineData(ReconcileActionStatus.Failed)]
    public void NonAppliedStatuses_FallBackToThePlanLine(ReconcileActionStatus status)
    {
        ReconcileAction[] actions =
        [
            new ReconcileAction.EnsureEnvironment("p", "production"),
            new ReconcileAction.CreateApplication("w", ServiceKind.Worker, "t", "run"),
            new ReconcileAction.ApplyKindSettings("w", "a", ServiceKind.Worker, true, new KindHealth.Off("x")),
            new ReconcileAction.DeleteApplication("w", "a", "gone", RequiresConsent: false),
            new ReconcileAction.Note("Nothing to do.")
        ];
        var planLines = new ReconcilePlan(actions).Describe();

        for (var i = 0; i < actions.Length; i++)
        {
            Assert.Equal(planLines[i], ReconcilePlan.DescribeOutcome(new ActionOutcome(actions[i], status, "why")));
        }
    }

    [Fact]
    public void ConsentWaitingDelete_StillSaysItIsWaitingForTheGoAhead()
    {
        var line = ReconcilePlan.DescribeOutcome(new ActionOutcome(
            new ReconcileAction.DeleteApplication("old-worker", "app-old", "the spec no longer declares it"),
            ReconcileActionStatus.SkippedNeedsConsent,
            "the spec no longer declares it"));

        Assert.Contains("waiting for your go-ahead", line);
    }

    [Fact]
    public void Note_Applied_IsTheNoteItself()
    {
        Assert.Equal("Nothing to do.", Applied(new ReconcileAction.Note("Nothing to do.")));
    }
}
