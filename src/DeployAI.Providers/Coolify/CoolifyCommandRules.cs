using System.Text.RegularExpressions;

namespace DeployAI.Providers.Coolify;

/// <summary>
/// What Coolify's API accepts in a command field (<c>install_command</c>, <c>build_command</c>,
/// <c>start_command</c>), so DeployAt can decline to send a command Coolify would refuse instead of
/// learning it from a 422 in the middle of a deploy.
/// </summary>
/// <remarks>
/// A port of <c>ValidationPatterns::SHELL_SAFE_COMMAND_PATTERN</c> and <c>shellSafeCommandRules()</c>
/// (max 1000 characters) in coollabsio/coolify v4.x, applied to <c>start_command</c> in
/// <c>bootstrap/helpers/api.php</c> (read at commit <c>41fe331</c>, 2026-12-07). The pattern accepts
/// runs of word characters, whitespace, <c>&amp;&amp;</c>, <c>||</c>, single-quoted strings, and double-quoted
/// strings free of <c>$ ` \</c>; it never accepts a backslash outside quotes, so the POSIX <c>'\''</c>
/// escape for a single quote inside a single-quoted string is refused. Plan item 2.5's migrate-then-start
/// wrapper produced exactly that for any command containing a quote, turning a start command Coolify
/// accepted into one it rejected on every deploy.
/// </remarks>
public static class CoolifyCommandRules
{
    /// <summary>The longest command Coolify's API accepts in a command field.</summary>
    public const int MaxCommandLength = 1000;

    // NonBacktracking: the pattern nests quantified alternatives, which backtracks exponentially on a
    // long word that fails at its last character.
    private static readonly Regex ShellSafeCommand = new(
        """^(?:[ \t]+|&&|\|\||"[^"$`\\\n\r]*"|'[^'\n\r]*'|[a-zA-Z0-9._\-/=:@,+\[\]{}#%^~*?!]+)+$""",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    /// <summary>
    /// Whether Coolify's API would accept <paramref name="command"/> as a <c>start_command</c> (and the
    /// other command fields, which share the rule).
    /// </summary>
    /// <param name="command">The command as it would be sent.</param>
    public static bool IsAccepted(string command) =>
        !string.IsNullOrEmpty(command)
        && command.Length <= MaxCommandLength
        && ShellSafeCommand.IsMatch(command);

    /// <summary>
    /// <paramref name="command"/> in a form Coolify's API accepts, when one exists without changing what runs:
    /// a command refused only for a <c>$</c> (the routed port, <c>$PORT</c>) goes out as <c>sh -c '…'</c>,
    /// inside which Coolify accepts it and the shell still expands it. The FastAPI test app (2026-12-15) could
    /// not be created at all: its detected <c>uvicorn … --port $PORT</c> was answered "The start command field
    /// format is invalid". A command Coolify accepts, or one holding a single quote, goes out unchanged.
    /// </summary>
    public static string ForCoolify(string command)
    {
        if (string.IsNullOrWhiteSpace(command) || IsAccepted(command) || command.Contains('\''))
            return command;

        var quoted = $"sh -c '{command}'";
        return IsAccepted(quoted) ? quoted : command;
    }
}
