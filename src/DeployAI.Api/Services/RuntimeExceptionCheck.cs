using System.Text.RegularExpressions;
using DeployAI.Core.Providers;
using DeployAI.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace DeployAI.Api.Services;

/// <summary>One distinct failure the app logged, and how many times it logged it.</summary>
public sealed record RuntimeExceptionFinding(string Summary, int Count);

/// <summary>
/// What an app's own output says about whether it is working.
/// </summary>
/// <param name="Inconclusive">The log could not be read. Never the same as "found nothing" — a
/// container that cannot be reached and a container that is running cleanly produce the same
/// empty list, and only one of them is good news.</param>
/// <param name="Listening">Every line in the same output where the app said which port it
/// listens on (plan item 2.6), read from the text already fetched -- no second provider call.</param>
public sealed record RuntimeExceptionScan(
    IReadOnlyList<RuntimeExceptionFinding> Findings,
    bool Inconclusive,
    string? Reason,
    IReadOnlyList<ListeningAnnouncement>? Listening = null)
{
    /// <summary>The port announcements, never null.</summary>
    public IReadOnlyList<ListeningAnnouncement> Listening { get; init; } = Listening ?? [];
}

public interface IRuntimeExceptionCheck
{
    Task<RuntimeExceptionScan> ScanAsync(DeployTarget target, int lines, CancellationToken cancellationToken);
}

/// <summary>
/// Reads what the application itself printed and reports the failures in it.
/// </summary>
/// <remarks>
/// The generic answer to a specific hole: a deploy can go green on every check DeployAI makes
/// while the app is broken for everyone using it. yemenConnect's <c>/public/stats</c> — the endpoint
/// its landing page calls on every visit — returned 500 on every request for the entire life of the
/// deployment. The build was green, the migration chain valid, <c>/health</c> returned 200, both
/// targets reported success, and the only trace of it anywhere was in the container's own output.
/// <para>
/// Probing routes cannot close this generally. The app's OpenAPI document sits behind the same
/// fallback authorization policy as everything else, so there is nothing to enumerate from outside,
/// and guessing paths produces confident wrong answers. The app's log needs no such guessing: an
/// application that is failing says so, in its own words, whatever language it is written in.
/// </para>
/// <para>
/// Advisory, like every other post-deploy check here. An app can log an error and be perfectly
/// healthy. Reporting is the point — a line a person reads is what turned every silent failure in
/// this codebase into a fixed one.
/// </para>
/// </remarks>
public sealed class RuntimeExceptionCheck : IRuntimeExceptionCheck
{
    private readonly IProviderRuntimeLogsFactory _runtimeLogsFactory;
    private readonly IProviderCredentialTokenService _tokens;
    private readonly ILogger<RuntimeExceptionCheck> _logger;

    public RuntimeExceptionCheck(
        IProviderRuntimeLogsFactory runtimeLogsFactory,
        IProviderCredentialTokenService tokens,
        ILogger<RuntimeExceptionCheck> logger,
        DeployAI.Data.DeployAIDbContext? db = null)
    {
        _runtimeLogsFactory = runtimeLogsFactory;
        _tokens = tokens;
        _logger = logger;
        _db = db;
    }

    /// <summary>Where the deploy log is read from when the container cannot be; null reads none.</summary>
    private readonly DeployAI.Data.DeployAIDbContext? _db;

    /// <summary>How many of the app's latest releases are searched for a kept log.</summary>
    private const int ReleasesSearched = 3;

    /// <summary>The most of Coolify's "Container logs:" block read, which it caps at 100 lines.</summary>
    private const int ContainerLogsBlockLines = 100;

    /// <summary>The header Coolify writes before a failed health check's container output.</summary>
    internal const string CoolifyContainerLogsHeader = "Container logs:";

    public async Task<RuntimeExceptionScan> ScanAsync(
        DeployTarget target,
        int lines,
        CancellationToken cancellationToken)
    {
        var runtimeLogs = _runtimeLogsFactory.GetRuntimeLogs(target.ProviderName);
        if (runtimeLogs is null)
        {
            return new RuntimeExceptionScan([], Inconclusive: true,
                $"{target.ProviderName} does not expose container output");
        }

        if (string.IsNullOrWhiteSpace(target.ProviderProjectId))
        {
            return new RuntimeExceptionScan([], Inconclusive: true, "this app has no container yet");
        }

        string logs;
        try
        {
            var token = await _tokens.GetTokenAsync(target.Credential, cancellationToken);
            logs = await runtimeLogs.GetRuntimeLogsAsync(
                new ProviderCredentials(token), target.ProviderProjectId!, lines, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The common case is a stopped container, which is exactly the state worth naming:
            // an app that is not running is not an app with a clean log.
            _logger.LogInformation(ex, "Could not read container output for target {TargetId}.", target.Id);
            return await FromDeployLogAsync(target, ex.Message, cancellationToken);
        }

        if (string.IsNullOrWhiteSpace(logs))
        {
            return await FromDeployLogAsync(target, "the container returned no output", cancellationToken);
        }

        return new RuntimeExceptionScan(
            RuntimeExceptionPatterns.Find(logs),
            Inconclusive: false,
            null,
            ListeningPortCheck.Parse([logs]));
    }

    /// <summary>
    /// When the container cannot be read, what the app's latest release kept of it: the runtime lines
    /// captured after the deploy (<see cref="RuntimeLogCaptureJob"/>) and Coolify's own
    /// "Container logs:" block, which it writes when the new container fails its health check.
    /// </summary>
    /// <remarks>
    /// The runtime-diagnostics gap: Coolify stops and removes a container that fails its deploy health
    /// check, and its output survives only in that deploy's log, which this check never consulted -- so
    /// the release that crashed read as "could not read the app's output". A failure found there is
    /// reported as one; finding none stays inconclusive with the live read's reason, because a kept log
    /// with no failure in it says nothing about the app now.
    /// </remarks>
    private async Task<RuntimeExceptionScan> FromDeployLogAsync(
        DeployTarget target,
        string reason,
        CancellationToken cancellationToken)
    {
        var inconclusive = new RuntimeExceptionScan([], Inconclusive: true, reason);
        if (_db is null)
        {
            return inconclusive;
        }

        try
        {
            // Ordered in memory: SQLite cannot order by DateTimeOffset, and an app has few releases.
            var releases = (await _db.DeploymentTargets
                    .AsNoTracking()
                    .Where(t => t.DeployTargetId == target.Id)
                    .Select(t => new { t.Id, t.StartedAt, t.CompletedAt, CreatedAt = t.Deployment.CreatedAt })
                    .ToListAsync(cancellationToken))
                .OrderByDescending(t => t.StartedAt ?? t.CompletedAt ?? t.CreatedAt)
                .Take(ReleasesSearched)
                .ToList();

            foreach (var release in releases)
            {
                var lines = await _db.DeploymentLogs
                    .AsNoTracking()
                    .Where(l => l.DeploymentTargetId == release.Id)
                    .OrderBy(l => l.Sequence)
                    .Select(l => l.Line)
                    .ToListAsync(cancellationToken);

                var kept = KeptContainerOutput(lines);
                if (kept.Count == 0)
                {
                    continue;
                }

                // The newest release that kept any output is the answer, clean or not: an older
                // release's crash is not this app's state.
                var text = string.Join('\n', kept);
                var findings = RuntimeExceptionPatterns.Find(text);
                return findings.Count == 0
                    ? inconclusive
                    : new RuntimeExceptionScan(
                        findings,
                        Inconclusive: false,
                        $"read from the latest release's deploy log, because the container could not be read ({reason})",
                        ListeningPortCheck.Parse(kept));
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogInformation(ex, "Could not read the deploy log of target {TargetId}.", target.Id);
        }

        return inconclusive;
    }

    /// <summary>
    /// The container output a deploy log holds: lines <see cref="RuntimeLogCaptureJob"/> kept, without
    /// their prefix, and the lines under Coolify's "Container logs:" header up to its next own line.
    /// </summary>
    internal static IReadOnlyList<string> KeptContainerOutput(IReadOnlyList<string> lines)
    {
        var kept = new List<string>();
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (line.StartsWith(RuntimeLogCaptureJob.Prefix, StringComparison.Ordinal))
            {
                if (!line.StartsWith(RuntimeLogCaptureJob.CouldNotReadPrefix, StringComparison.Ordinal))
                {
                    kept.Add(line[RuntimeLogCaptureJob.Prefix.Length..]);
                }

                continue;
            }

            var header = line.IndexOf(CoolifyContainerLogsHeader, StringComparison.Ordinal);
            if (header < 0)
            {
                continue;
            }

            // Some Coolify versions put the block in the same entry as the header.
            var inline = line[(header + CoolifyContainerLogsHeader.Length)..];
            kept.AddRange(inline.Replace("\r\n", "\n").Split('\n').Where(l => !string.IsNullOrWhiteSpace(l)));

            var end = Math.Min(lines.Count, i + 1 + ContainerLogsBlockLines);
            for (var j = i + 1; j < end && !IsCoolifyOwnLine(lines[j]); j++)
            {
                kept.Add(lines[j]);
                i = j;
            }
        }

        return kept;
    }

    /// <summary>A line Coolify's rollout writes after the container output, which ends the block.</summary>
    private static bool IsCoolifyOwnLine(string line) =>
        line.StartsWith(RuntimeLogCaptureJob.Prefix, StringComparison.Ordinal) ||
        line.Contains("New container", StringComparison.Ordinal) ||
        line.Contains("Rolling back", StringComparison.OrdinalIgnoreCase) ||
        line.StartsWith("Removing ", StringComparison.Ordinal) ||
        line.StartsWith("Deployment ", StringComparison.Ordinal);
}

/// <summary>
/// Finds application failures in raw container output, without knowing what the application is.
/// </summary>
/// <remarks>
/// Every pattern here is matched against output a real deployment actually produced, not against a
/// guess at the format — the first draft of this flagged ASP.NET's <c>warn:</c> lines, of which a
/// healthy yemenConnect logs four at startup (data protection, EF model validation). A check that
/// cries wolf on a working app is worse than no check, because the one time it is right nobody
/// looks.
/// </remarks>
public static partial class RuntimeExceptionPatterns
{
    /// <summary>How far past a header to look for the line naming the exception.</summary>
    private const int DetailWindow = 15;

    /// <summary>Keeps one long message from filling the deploy log.</summary>
    private const int MaxSummaryLength = 300;

    public static IReadOnlyList<RuntimeExceptionFinding> Find(string logs)
    {
        if (string.IsNullOrWhiteSpace(logs))
        {
            return [];
        }

        // Next.js prints a server error as " ⨯ Error: …": its marker, then a plain Node error header. The
        // Next.js test app threw from /api/boom and this check said its output showed no failures
        // (2026-12-15). With the marker taken off, the line reads as the Node error it is.
        var lines = logs.Replace("\r\n", "\n").Split('\n')
            .Select(l => l.TrimStart().StartsWith(NextErrorMarker, StringComparison.Ordinal)
                ? l.TrimStart()[NextErrorMarker.Length..].TrimStart()
                : l)
            .ToArray();
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var order = new List<string>();

        for (var i = 0; i < lines.Length; i++)
        {
            if (!IsFailureHeader(lines, i))
            {
                continue;
            }

            var summary = SummariseFrom(lines, i);
            if (!counts.TryAdd(summary, 1))
            {
                counts[summary]++;
            }
            else
            {
                order.Add(summary);
            }
        }

        return order.Select(s => new RuntimeExceptionFinding(s, counts[s])).ToList();
    }

    private const string NextErrorMarker = "\u2A2F";

    /// <summary>
    /// Whether this line is an application saying something failed.
    /// </summary>
    private static bool IsFailureHeader(string[] lines, int index)
    {
        var line = lines[index];

        // .NET's console logger prefixes by level: "fail:" is Error and "crit:" is Critical, while
        // "warn:", "info:" and "dbug:" are not failures. Level, not text matching -- searching for
        // the word "Exception" would catch a logger category and miss a plain Error.
        if (line.StartsWith("fail: ", StringComparison.Ordinal) ||
            line.StartsWith("crit: ", StringComparison.Ordinal))
        {
            return true;
        }

        // Python prints this exact header before every unhandled traceback.
        if (line.Contains("Traceback (most recent call last)", StringComparison.Ordinal))
        {
            return true;
        }

        // Go's runtime, and anything using the convention.
        if (line.StartsWith("panic: ", StringComparison.Ordinal) ||
            line.StartsWith("fatal error: ", StringComparison.Ordinal))
        {
            return true;
        }

        // Node names these explicitly when it has them.
        if (line.Contains("UnhandledPromiseRejection", StringComparison.Ordinal) ||
            line.Contains("Uncaught Exception", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // A bare Node stack: "TypeError: x is not a function" at column 0, with a frame under it.
        // The following "    at " is what makes this a stack rather than a line of prose that
        // happens to contain a colon.
        if (JsErrorHeader().IsMatch(line) &&
            index + 1 < lines.Length &&
            lines[index + 1].TrimStart().StartsWith("at ", StringComparison.Ordinal))
        {
            return true;
        }

        return false;
    }

    /// <summary>
    /// The most identifying line available: the exception type and its message where there is one,
    /// falling back to the header. Grouping is by this string, so two calls that failed the same way
    /// count as one finding rather than filling the log.
    /// </summary>
    private static string SummariseFrom(string[] lines, int index)
    {
        var limit = Math.Min(lines.Length, index + DetailWindow + 1);
        for (var i = index; i < limit; i++)
        {
            var match = TypedFailure().Match(lines[i]);
            if (match.Success)
            {
                var message = match.Groups[2].Value.Trim() + ContinuationAfter(lines, i);
                return Truncate($"{match.Groups[1].Value}: {message}");
            }
        }

        // A failure with no typed line under it -- still worth reporting, and the header carries
        // the logger category, which names the part of the app that failed.
        return Truncate(lines[index].Trim());
    }

    /// <summary>
    /// The rest of a message that wrapped onto following lines, joined back into one.
    /// </summary>
    /// <remarks>
    /// Not cosmetic. EF Core's translation failures put the query on the first line and the reason
    /// on a later one, so the first real run of this check reported
    /// <c>System.InvalidOperationException: The LINQ expression 'DbSet&lt;Member&gt;()</c> and stopped —
    /// naming the exception but not the thing a person could act on, which was
    /// "Translation of member 'IsDeleted' … failed".
    /// </remarks>
    private static string ContinuationAfter(string[] lines, int index)
    {
        var parts = new List<string>();

        for (var i = index + 1; i < lines.Length; i++)
        {
            var line = lines[i];
            var trimmed = line.Trim();

            // A stack frame ends the message, as does a new log entry or a blank line.
            if (trimmed.Length == 0 ||
                trimmed.StartsWith("at ", StringComparison.Ordinal) ||
                trimmed.StartsWith("--- ", StringComparison.Ordinal) ||
                trimmed.StartsWith("File \"", StringComparison.Ordinal) ||
                LogLevelPrefix().IsMatch(line))
            {
                break;
            }

            parts.Add(trimmed);
            if (parts.Sum(p => p.Length + 1) > MaxSummaryLength)
            {
                break;
            }
        }

        return parts.Count == 0 ? string.Empty : " " + string.Join(' ', parts);
    }

    private static string Truncate(string value) =>
        value.Length <= MaxSummaryLength ? value : value[..MaxSummaryLength].TrimEnd() + "…";

    /// <summary>
    /// A type name ending in Exception or Error, followed by its message. Covers .NET
    /// ("System.InvalidOperationException: …"), Python ("ValueError: …") and JavaScript
    /// ("TypeError: …") without needing to know which one produced the log.
    /// </summary>
    // The leading name is optional: Node's plain Error is just "Error: …", which the Next.js test app threw.
    [GeneratedRegex(@"^\s*((?:[A-Za-z_][\w.]*)?(?:Exception|Error))\s*:\s*(\S.*)$", RegexOptions.Compiled)]
    private static partial Regex TypedFailure();

    [GeneratedRegex(@"^(?:[A-Za-z_][\w.]*)?(?:Exception|Error)\s*:\s*\S", RegexOptions.Compiled)]
    private static partial Regex JsErrorHeader();

    /// <summary>The start of a new .NET console log entry, which ends the previous message.</summary>
    [GeneratedRegex(@"^(?:trce|dbug|info|warn|fail|crit)\s*:\s", RegexOptions.Compiled)]
    private static partial Regex LogLevelPrefix();
}
