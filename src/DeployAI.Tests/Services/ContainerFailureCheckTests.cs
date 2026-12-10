using DeployAI.Api.Services;
using DeployAI.Core.Deployments;
using DeployAI.Core.Deployments.Generation;
using DeployAI.Core.Providers;

namespace DeployAI.Tests.Services;

/// <summary>
/// Plan item 4.35. Coolify answers "finished" for a deploy whose new container then crash-loops or
/// exits (with its health check off nothing waits for the app), and its status string
/// <c>restarting:unknown</c> was read as running. These tests pin what the container state is
/// allowed to conclude, and that a Coolify too old to report restarts gets "could not check", not
/// a clean bill.
/// </summary>
public class ContainerFailureCheckTests
{
    private static readonly DateTimeOffset DeployStarted = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    private static ContainerHealthReading Reading(
        ContainerRunState state,
        string raw,
        int? restarts = 0,
        bool? crash = false,
        DateTimeOffset? lastRestartAt = null,
        int? max = 10,
        bool? limitReached = false) =>
        new(true, null, state, raw, restarts, crash, lastRestartAt, max, limitReached);

    [Fact]
    public void RestartLimitReached_IsCrashLoop_AndNamesTheCountAndTheLimit()
    {
        var reading = Reading(ContainerRunState.Restarting, "restarting:unknown", restarts: 7, crash: true,
            lastRestartAt: DeployStarted.AddMinutes(2), limitReached: true);

        var verdict = ContainerFailureCheck.Judge(reading, DeployStarted);

        Assert.Equal(ReleaseFailureReason.CrashLoop, verdict.Reason);
        Assert.Equal(
            $"{ReleaseLogMarkers.CrashLoopPrefix} the app crashed and restarted 7 times; Coolify stopped it after its restart limit of 10. "
            + "Coolify does not report exit codes or out-of-memory kills, so the app's own log is where it says why it crashed.",
            verdict.Line);
    }

    // Coolify resets the count and timestamp once the app is fully exited, but keeps the flag.
    [Fact]
    public void RestartLimitReached_AfterCoolifyResetTheCount_IsStillCrashLoop()
    {
        var reading = Reading(ContainerRunState.Exited, "exited", restarts: 0, crash: false, lastRestartAt: null, limitReached: true);

        var verdict = ContainerFailureCheck.Judge(reading, DeployStarted);

        Assert.Equal(ReleaseFailureReason.CrashLoop, verdict.Reason);
        Assert.StartsWith($"{ReleaseLogMarkers.CrashLoopPrefix} the app kept crashing until Coolify stopped it at its restart limit of 10.", verdict.Line);
    }

    [Fact]
    public void ThreeCrashRestartsSinceTheDeploy_IsCrashLoop()
    {
        var reading = Reading(ContainerRunState.Running, "running:unhealthy", restarts: 3, crash: true,
            lastRestartAt: DeployStarted.AddSeconds(40));

        var verdict = ContainerFailureCheck.Judge(reading, DeployStarted);

        Assert.Equal(ReleaseFailureReason.CrashLoop, verdict.Reason);
        Assert.StartsWith($"{ReleaseLogMarkers.CrashLoopPrefix} the app crashed and restarted 3 times since this deploy started.", verdict.Line);
    }

    // One or two restarts is the shape of a dependency not ready at boot, which a restart recovers.
    [Fact]
    public void TwoCrashRestarts_IsNotYetACrashLoop()
    {
        var reading = Reading(ContainerRunState.Running, "running:healthy", restarts: 2, crash: true,
            lastRestartAt: DeployStarted.AddSeconds(40));

        var verdict = ContainerFailureCheck.Judge(reading, DeployStarted);

        Assert.Null(verdict.Reason);
    }

    // The previous container's crashes are not this release's.
    [Fact]
    public void CrashRestartsFromBeforeTheDeploy_AreNotThisReleasesCrashLoop()
    {
        var reading = Reading(ContainerRunState.Running, "running:healthy", restarts: 9, crash: true,
            lastRestartAt: DeployStarted.AddHours(-3));

        var verdict = ContainerFailureCheck.Judge(reading, DeployStarted);

        Assert.Null(verdict.Reason);
    }

    // A running container with a stale flag: the new one replaced whatever hit the limit.
    [Fact]
    public void RestartLimitFlag_OnARunningApp_IsNotACrashLoop()
    {
        var reading = Reading(ContainerRunState.Running, "running:healthy", restarts: 0, crash: false,
            lastRestartAt: null, limitReached: true);

        Assert.Null(ContainerFailureCheck.Judge(reading, DeployStarted).Reason);
    }

    [Fact]
    public void Exited_IsEarlyExit_AndSaysExitCodesAreNotReported()
    {
        var verdict = ContainerFailureCheck.Judge(Reading(ContainerRunState.Exited, "exited"), DeployStarted);

        Assert.Equal(ReleaseFailureReason.EarlyExit, verdict.Reason);
        Assert.Equal(
            $"{ReleaseLogMarkers.EarlyExitPrefix} the app stopped on its own right after Coolify finished the deploy, and nothing is running. "
            + "Coolify does not report exit codes or out-of-memory kills, so the app's own log is where it says why it stopped.",
            verdict.Line);
    }

    [Fact]
    public void RunningWithNoRestarts_SaysNothing()
    {
        var verdict = ContainerFailureCheck.Judge(Reading(ContainerRunState.Running, "running:healthy"), DeployStarted);

        Assert.Null(verdict.Reason);
        Assert.Null(verdict.Line);
    }

    // Coolify before v4.0.0-beta.443 sends no restart fields: that is not "no crashes".
    [Fact]
    public void NoRestartFields_SaysItCouldNotCheck()
    {
        var reading = Reading(ContainerRunState.Running, "running", restarts: null, crash: null, max: null, limitReached: null);

        var verdict = ContainerFailureCheck.Judge(reading, DeployStarted);

        Assert.Null(verdict.Reason);
        Assert.Equal(
            "This Coolify version does not report container restarts, so DeployAt could not check whether the app is crash-looping.",
            verdict.Line);
    }

    [Fact]
    public void RestartingWithNoRestartFields_NamesTheStateAndSaysItCouldNotCheck()
    {
        var reading = Reading(ContainerRunState.Restarting, "restarting:unknown", restarts: null, crash: null, max: null, limitReached: null);

        var verdict = ContainerFailureCheck.Judge(reading, DeployStarted);

        Assert.Null(verdict.Reason);
        Assert.Equal(
            "Coolify reports the app as restarting:unknown right after the deploy, but this Coolify version does not report "
            + "container restarts, so DeployAt could not check whether it is crash-looping.",
            verdict.Line);
    }

    [Fact]
    public void Unreadable_SaysWhyAndThatItIsUnknown()
    {
        var verdict = ContainerFailureCheck.Judge(ContainerHealthReading.Unreadable("Coolify answered 500"), DeployStarted);

        Assert.Null(verdict.Reason);
        Assert.Equal(
            "Could not read the app's container state from Coolify (Coolify answered 500), so whether it crashed after starting is unknown.",
            verdict.Line);
    }
}
