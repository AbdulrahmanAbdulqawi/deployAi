using DeployAI.Core.Deployments;
using DeployAI.Core.Deployments.Generation;
using DeployAI.Core.Providers;

namespace DeployAI.Api.Services;

/// <summary>What the container state says about a release: a reason when it failed, and the line for the deploy log.</summary>
/// <param name="Reason">Why the release is not serving; null when the reading does not show a failure.</param>
/// <param name="Line">The plain-words line for the deploy log; null when there is nothing worth saying.</param>
/// <param name="StillSettling">The app was restarting or degraded without enough crashes yet to call it a crash
/// loop: worth reading again before the release is called live.</param>
public sealed record ContainerFailureVerdict(ReleaseFailureReason? Reason, string? Line, bool StillSettling = false);

/// <summary>
/// Judges a provider's container state just after a deploy it called finished (plan item 4.35): a
/// crash loop, an early exit, a check that could not be made, or nothing to say.
/// </summary>
/// <remarks>
/// <para>
/// With its health check off, Coolify answers "finished" as soon as the new container is started.
/// What the container does next was invisible: a release that crashed on every start was recorded
/// live, promoted, and its app's <c>restarting:unknown</c> status read as running. These are the
/// only two failure reasons nothing produced before.
/// </para>
/// <para>
/// Exit codes and out-of-memory kills are not reported by Coolify on any version, so no verdict
/// claims either; every failure line says so and points at the app's own log instead.
/// </para>
/// <para>
/// Silent only for a reading that was taken and shows a settled app. "Could not read" and "this
/// Coolify does not report restarts" each get a line: neither is "no crash".
/// </para>
/// </remarks>
public static class ContainerFailureCheck
{
    /// <summary>
    /// Crash restarts since the deploy started that make a crash loop. One or two are the shape of a
    /// dependency (a database still starting) that the restart policy recovers from by itself; a
    /// third crash inside the few minutes a deploy takes is no longer a slow neighbour.
    /// </summary>
    internal const int CrashLoopRestarts = 3;

    private const string NoExitCodes = "Coolify does not report exit codes or out-of-memory kills, so the app's own log is where it says why";

    /// <summary>Judges <paramref name="reading"/> for a release whose deploy started at <paramref name="deployStartedAt"/>.</summary>
    public static ContainerFailureVerdict Judge(ContainerHealthReading reading, DateTimeOffset deployStartedAt)
    {
        if (!reading.Readable)
        {
            return new ContainerFailureVerdict(
                null,
                $"Could not read the app's container state from Coolify ({reading.UnreadableReason}), so whether it crashed after starting is unknown.");
        }

        // Evidence dated before this deploy belongs to the container this release replaced. A
        // missing date is not stale: Coolify clears it once the app is fully exited.
        var fresh = reading.LastRestartAt is not { } at || at >= deployStartedAt;
        var restarts = reading.RestartCount ?? 0;

        // The limit flag on a running app is left over from whatever the new container replaced.
        if (reading.RestartLimitReached == true && fresh && reading.State != ContainerRunState.Running)
        {
            var limit = reading.MaxRestartCount is > 0 and var max ? $" of {max}" : string.Empty;
            var line = restarts > 0
                ? $"{ReleaseLogMarkers.CrashLoopPrefix} the app crashed and restarted {restarts} times; Coolify stopped it after its restart limit{limit}. "
                : $"{ReleaseLogMarkers.CrashLoopPrefix} the app kept crashing until Coolify stopped it at its restart limit{limit}. ";
            return new ContainerFailureVerdict(ReleaseFailureReason.CrashLoop, line + NoExitCodes + " it crashed.");
        }

        if (reading.LastRestartWasCrash == true && restarts >= CrashLoopRestarts && reading.LastRestartAt is { } lastAt && lastAt >= deployStartedAt)
        {
            return new ContainerFailureVerdict(
                ReleaseFailureReason.CrashLoop,
                $"{ReleaseLogMarkers.CrashLoopPrefix} the app crashed and restarted {restarts} times since this deploy started. "
                + NoExitCodes + " it crashed.");
        }

        if (reading.State == ContainerRunState.Exited)
        {
            return new ContainerFailureVerdict(
                ReleaseFailureReason.EarlyExit,
                $"{ReleaseLogMarkers.EarlyExitPrefix} the app stopped on its own right after Coolify finished the deploy, and nothing is running. "
                + NoExitCodes + " it stopped.");
        }

        var unsettled = reading.State is ContainerRunState.Restarting or ContainerRunState.Degraded;
        if (!reading.ReportsRestarts)
        {
            return new ContainerFailureVerdict(
                null,
                unsettled
                    ? $"Coolify reports the app as {reading.RawStatus} right after the deploy, but this Coolify version does not report "
                      + "container restarts, so DeployAt could not check whether it is crash-looping."
                    : "This Coolify version does not report container restarts, so DeployAt could not check whether the app is crash-looping.");
        }

        if (unsettled)
        {
            return new ContainerFailureVerdict(
                null,
                $"Coolify reports the app as {reading.RawStatus} right after the deploy, without enough crashes since it started to call it "
                + "a crash loop. If it does not settle, the app's own log says why.",
                StillSettling: true);
        }

        return new ContainerFailureVerdict(null, null);
    }
}
