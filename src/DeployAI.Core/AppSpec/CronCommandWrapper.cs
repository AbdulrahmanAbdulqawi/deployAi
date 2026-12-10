using System.Globalization;
using System.Text;

namespace DeployAI.Core.AppSpec;

/// <summary>
/// Wraps a cron service's command in a POSIX <c>sh</c> script that refuses to overlap itself. A
/// provider's scheduler starts a run on every tick whether or not the previous one finished, so a
/// job slower than its schedule doubles up silently — two imports writing the same rows. The
/// wrapper takes a lock directory (<c>mkdir</c> is atomic), and a run that finds it taken logs one
/// line and exits 0, so a skipped tick reads as a skip, not a failure.
/// </summary>
/// <remarks>
/// A run killed outright by the provider's timeout never reaches its <c>EXIT</c> trap, which would
/// leave the lock behind and skip every later run forever; so each run first removes a lock older
/// than the timeout plus a minute. The output is byte-identical for the same inputs, so a sync that
/// writes it every deploy sees no change when nothing changed. The command runs in the same shell,
/// so one that starts with <c>exec</c> (which replaces the shell and drops its traps) or sets its own
/// <c>trap ... EXIT</c> (which replaces the release trap) leaves the lock to the stale-lock cleanup
/// above: the next runs are skipped until the lock is older than the timeout plus a minute.
/// </remarks>
public static class CronCommandWrapper
{
    /// <summary>The first line of every wrapped script, which <see cref="IsWrapped"/> looks for.</summary>
    public const string Marker = "# deployat-cron-lock v1";

    /// <summary>Wraps <paramref name="command"/>, passed through verbatim, for the cron service <paramref name="serviceName"/>.</summary>
    /// <param name="serviceName">The cron service; must match <see cref="EnvReference.NamePattern"/>, which keeps it safe unquoted in a path.</param>
    /// <param name="command">The command to run, as the user wrote it.</param>
    /// <param name="timeoutSeconds">How long the provider lets one run take.</param>
    /// <exception cref="ArgumentException">The name is outside the grammar, or the command is blank.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The timeout is not positive.</exception>
    public static string Wrap(string serviceName, string command, int timeoutSeconds)
    {
        if (!EnvReference.IsValidName(serviceName))
        {
            throw new ArgumentException(
                $"'{serviceName}' is not a valid service name ({EnvReference.NamePattern}).", nameof(serviceName));
        }

        if (string.IsNullOrWhiteSpace(command))
        {
            throw new ArgumentException("A cron service needs a command to run.", nameof(command));
        }

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(timeoutSeconds);

        var lockName = $"deployat-cron-{serviceName}.lock";
        var lockDir = "/tmp/" + lockName;
        var staleMinutes = (((long)timeoutSeconds + 60 + 59) / 60).ToString(CultureInfo.InvariantCulture);

        var script = new StringBuilder();
        script.Append(Marker).Append('\n');
        script.Append($"find /tmp -maxdepth 1 -name {lockName} -mmin +{staleMinutes} -exec rmdir {{}} + 2>/dev/null").Append('\n');
        script.Append($"mkdir {lockDir} 2>/dev/null || {{ echo 'DeployAt: the previous run of {serviceName} is still going; this run was skipped.'; exit 0; }}").Append('\n');
        script.Append($"trap 'rmdir {lockDir}' EXIT").Append('\n');
        // dash runs no EXIT trap on a signal; turning INT and TERM into an exit lets it release the lock.
        script.Append("trap 'exit 130' INT").Append('\n');
        script.Append("trap 'exit 143' TERM").Append('\n');
        script.Append(command).Append('\n');
        return script.ToString();
    }

    /// <summary>True when <paramref name="command"/> is a script <see cref="Wrap"/> produced.</summary>
    public static bool IsWrapped(string? command) =>
        command is not null && command.StartsWith(Marker + "\n", StringComparison.Ordinal);
}
