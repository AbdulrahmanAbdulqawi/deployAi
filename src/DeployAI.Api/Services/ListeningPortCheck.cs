using System.Globalization;
using System.Text.RegularExpressions;

namespace DeployAI.Api.Services;

/// <summary>Which interfaces an announcement says the app bound.</summary>
public enum ListeningHost
{
    /// <summary>The line names no host.</summary>
    Unstated,

    /// <summary>Every interface (<c>0.0.0.0</c>, <c>[::]</c>, <c>*</c>, <c>+</c>) or a specific address the proxy can reach.</summary>
    Reachable,

    /// <summary>Only the container's loopback (<c>127.0.0.1</c>, <c>localhost</c>, <c>[::1]</c>).</summary>
    Loopback
}

/// <summary>Who printed the announcement, which decides how far it is believed.</summary>
public enum ListeningSource
{
    /// <summary>A server framework reporting its own bind: port and host are both what it bound.</summary>
    FrameworkBind,

    /// <summary>A line the app's own code printed: the port is believed, the host is not.</summary>
    AppMessage,

    /// <summary>A URL printed for a person to click (Next's <c>- Local:</c>), used only when nothing better was said.</summary>
    UrlHint
}

/// <summary>One line in which an app said which port it listens on.</summary>
public sealed record ListeningAnnouncement(int Port, ListeningHost Host, ListeningSource Source, string Line);

public enum PortVerdictKind
{
    /// <summary>The app listens, reachably, on the port the proxy routes to.</summary>
    Matches,

    /// <summary>The app listens on another port; <see cref="PortVerdict.Port"/> names it.</summary>
    Mismatch,

    /// <summary>The app bound only the container's loopback, which the proxy cannot reach.</summary>
    LoopbackOnly,

    /// <summary>Nothing was announced, or the announcements disagree. Never reported.</summary>
    Unknown
}

/// <summary>How the port an app announced compares with the port the proxy routes to.</summary>
public sealed record PortVerdict(PortVerdictKind Kind, int? Port)
{
    public static readonly PortVerdict Unknown = new(PortVerdictKind.Unknown, null);
    public static PortVerdict Matches(int port) => new(PortVerdictKind.Matches, port);
    public static PortVerdict Mismatch(int port) => new(PortVerdictKind.Mismatch, port);
    public static PortVerdict LoopbackOnly(int port) => new(PortVerdictKind.LoopbackOnly, port);
}

/// <summary>
/// Reads which port an app says it listens on, from its own output, and compares it with the port
/// the proxy routes to (plan item 2.6, render.md recommendation 6).
/// </summary>
/// <remarks>
/// A Node, Python or Go app that listens on a port other than the routed one runs a perfectly
/// healthy container behind a 502, and nothing DeployAt checked said why: the build was green, the
/// container was up, and the only evidence was the app's own startup line naming a different port.
/// Every server framework prints that line, so reading it needs no knowledge of the app.
/// <para>
/// Pure: no I/O. The caller hands it text it already has -- the runtime log it fetched for
/// <see cref="RuntimeExceptionCheck"/>, or the deploy log a failed release left behind.
/// </para>
/// </remarks>
public static partial class ListeningPortCheck
{
    public static IReadOnlyList<ListeningAnnouncement> Parse(IEnumerable<string> lines)
    {
        var found = new List<ListeningAnnouncement>();
        foreach (var chunk in lines)
        {
            if (string.IsNullOrEmpty(chunk))
            {
                continue;
            }

            foreach (var raw in chunk.Replace("\r\n", "\n").Split('\n'))
            {
                // uvicorn colours its URL; the escape codes sit between "on " and "http".
                var line = AnsiEscape().Replace(raw, string.Empty);
                if (Read(line) is { } announcement)
                {
                    found.Add(announcement);
                }
            }
        }

        return found;
    }

    /// <summary>
    /// What the announcements say about <paramref name="routedPort"/>.
    /// </summary>
    /// <remarks>
    /// Explicit lines -- a framework's bind or the app's own "listening on" -- are preferred, and
    /// Next's URL hints count only when nothing explicit was said. Next prints
    /// <c>- Local: http://localhost:3000</c> while binding every interface, so treating that host as
    /// evidence would tell every working Next app it is unreachable; its port is still right, which
    /// is why the hint is kept at all.
    /// <para>
    /// Any reachable announcement on the routed port is a match even beside others: Kestrel bound to
    /// two URLs is reached on one of them. Otherwise two different ports is a conflict and says
    /// nothing, rather than naming one of them as the app's port at random.
    /// </para>
    /// </remarks>
    public static PortVerdict Judge(IReadOnlyList<ListeningAnnouncement> announcements, int routedPort)
    {
        var candidates = announcements.Where(a => a.Source != ListeningSource.UrlHint).ToList();
        if (candidates.Count == 0)
        {
            candidates = announcements.ToList();
        }

        if (candidates.Count == 0)
        {
            return PortVerdict.Unknown;
        }

        if (candidates.Any(a => a.Port == routedPort && !IsLoopbackEvidence(a)))
        {
            return PortVerdict.Matches(routedPort);
        }

        var ports = candidates.Select(a => a.Port).Distinct().ToList();
        if (ports.Count != 1)
        {
            return PortVerdict.Unknown;
        }

        var port = ports[0];

        // Only a framework's own bind line proves loopback. An app's console.log of
        // "http://localhost:3000" is the URL its author clicks while app.listen(3000) binds everything.
        if (candidates.All(IsLoopbackEvidence))
        {
            return PortVerdict.LoopbackOnly(port);
        }

        return port == routedPort ? PortVerdict.Matches(port) : PortVerdict.Mismatch(port);
    }

    private static bool IsLoopbackEvidence(ListeningAnnouncement a) =>
        a.Source == ListeningSource.FrameworkBind && a.Host == ListeningHost.Loopback;

    private static ListeningAnnouncement? Read(string line)
    {
        // Framework binds first: their wording is fixed, and the generic patterns below would also
        // match some of them ("Now listening on:") while losing what the host means.
        foreach (var pattern in FrameworkBinds)
        {
            if (pattern.Match(line) is { Success: true } match &&
                TryPort(match, out var port))
            {
                return new ListeningAnnouncement(port, HostOf(match), ListeningSource.FrameworkBind, line.Trim());
            }
        }

        if (NextUrlHint().Match(line) is { Success: true } hint && TryPort(hint, out var hintPort))
        {
            return new ListeningAnnouncement(hintPort, HostOf(hint), ListeningSource.UrlHint, line.Trim());
        }

        foreach (var pattern in AppMessages)
        {
            if (pattern.Match(line) is { Success: true } match && TryPort(match, out var port))
            {
                return new ListeningAnnouncement(port, HostOf(match), ListeningSource.AppMessage, line.Trim());
            }
        }

        return null;
    }

    private static bool TryPort(Match match, out int port) =>
        int.TryParse(match.Groups["port"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out port) &&
        port is > 0 and <= 65535;

    private static ListeningHost HostOf(Match match)
    {
        var group = match.Groups["host"];
        if (!group.Success || string.IsNullOrWhiteSpace(group.Value))
        {
            return ListeningHost.Unstated;
        }

        var host = group.Value.Trim('[', ']').ToLowerInvariant();
        return host is "127.0.0.1" or "localhost" or "::1" || host.StartsWith("127.", StringComparison.Ordinal)
            ? ListeningHost.Loopback
            : ListeningHost.Reachable;
    }

    private const string Host = @"(?<host>\[[0-9a-fA-F:.]*\]|[\w.\-*+]+)";

    private static readonly Regex[] FrameworkBinds =
    [
        // ASP.NET Core (Kestrel): "Now listening on: http://[::]:8080"
        new(@"Now listening on:\s*https?://" + Host + @":(?<port>\d+)", RegexOptions.CultureInvariant),
        // uvicorn: "Uvicorn running on http://0.0.0.0:8000"
        new(@"Uvicorn running on\s+https?://" + Host + @":(?<port>\d+)", RegexOptions.CultureInvariant),
        // gunicorn: "[INFO] Listening at: http://0.0.0.0:8000 (1)"
        new(@"Listening at:\s*https?://" + Host + @":(?<port>\d+)", RegexOptions.CultureInvariant),
        // Next.js before 13: "ready - started server on 0.0.0.0:3000, url: http://localhost:3000"
        new(@"started server on\s+" + Host + @":(?<port>\d+)", RegexOptions.CultureInvariant),
    ];

    private static readonly Regex[] AppMessages =
    [
        // "listening on http://localhost:4000", "listening on 0.0.0.0:8080", "listening on :8080",
        // "Listening on port 3000", "listening on 3000"
        // The host is taken only when a colon follows it, or "3000" would split into host and port.
        // A number followed by a dot or another digit is not a port: "listening on 192.168.1.5"
        // once read as port 192.
        new(@"listening on\s+(?:port\s+|(?:https?://)?(?:" + Host + @")?:)?(?<port>\d{2,5})(?![.\d])\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
        // "Server running on http://localhost:5001", "Server is running on port 7000"
        // The port must follow "port" or a colon: "Server running on 16 cores" once read as port 16.
        new(@"server (?:is )?running on\s+(?:port\s+|\S*:)(?<port>\d{2,5})(?![.\d])\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
    ];

    /// <summary>Next 13+: "- Local: http://localhost:3000" / "- Network: http://172.18.0.5:3000".</summary>
    [GeneratedRegex(@"-\s+(?:Local|Network):\s+https?://(?<host>\[[0-9a-fA-F:.]*\]|[\w.\-]+):(?<port>\d+)", RegexOptions.CultureInvariant)]
    private static partial Regex NextUrlHint();

    [GeneratedRegex(@"\x1B\[[0-9;]*[A-Za-z]", RegexOptions.CultureInvariant)]
    private static partial Regex AnsiEscape();
}
