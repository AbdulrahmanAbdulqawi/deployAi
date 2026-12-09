namespace DeployAI.Core.Deployments.Generation;

/// <summary>
/// Builds the start command that runs an app's release command (database migrations) in the new
/// container before the app itself starts, for builds where the start command is the only hook
/// DeployAt controls (a Nixpacks build on Coolify, plan item 2.5).
/// </summary>
/// <remarks>
/// <para>
/// Coolify's <c>pre_deployment_command</c> runs in the <em>old</em> container (DD-10,
/// <c>docs/research/coolify-api.md</c> §4): a migration declared by the repository either ran against
/// the previous version's code or, on a first deploy, had no container to run in at all. Wrapping the
/// start command makes the migration part of the new container's start, so it runs against the code
/// being deployed, and behind the health check where one is on.
/// </para>
/// <para>
/// On failure the wrapper prints <see cref="ReleaseLogMarkers.MigrationFailed"/> and exits non-zero,
/// which is what lets the failure analyzer classify the deploy as <c>migration_failed</c>.
/// </para>
/// <para>Pure string building, no I/O.</para>
/// </remarks>
public static class ReleaseCommandWrapper
{
    /// <summary>
    /// <c>sh -c '&lt;release&gt; || { echo "&lt;marker&gt;"; exit 1; }; exec &lt;start&gt;'</c>, with both commands
    /// escaped for the single-quoted string (<c>'</c> becomes <c>'\''</c>). <c>exec</c> is used only when
    /// the start command is one simple command (see <see cref="IsOneSimpleCommand"/>); otherwise the start
    /// runs as written after the release step, without <c>exec</c>.
    /// </summary>
    /// <remarks>
    /// <c>exec</c> replaces the shell with the first simple command only, so <c>exec cd api &amp;&amp; node x</c>
    /// fails with <c>exec: cd: not found</c> and <c>exec npm run build &amp;&amp; npm start</c> runs the build and
    /// exits 0 without ever starting the app. Both start commands worked before they were wrapped; the
    /// review of plan item 2.5 reproduced each with <c>sh</c>. Without <c>exec</c> the shell stays PID 1 and
    /// does not forward signals, which costs a graceful shutdown but never the app itself.
    /// </remarks>
    /// <param name="releaseCommand">The command to run first, as the repository declares it.</param>
    /// <param name="startCommand">The command that starts the app once the release command succeeded.</param>
    /// <returns>A single shell command line.</returns>
    public static string Wrap(string releaseCommand, string startCommand)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(releaseCommand);
        ArgumentException.ThrowIfNullOrWhiteSpace(startCommand);

        var start = startCommand.Trim();
        var run = IsOneSimpleCommand(start) ? "exec " + start : start;
        var script = releaseCommand.Trim() + FailureBlock + run;
        return WrapperPrefix + EscapeForSingleQuotes(script) + "'";
    }

    /// <summary>
    /// Whether <paramref name="command"/> has the exact shape <see cref="Wrap"/> produces: <c>sh -c '</c>,
    /// a release step followed by this wrapper's own failure block printing
    /// <see cref="ReleaseLogMarkers.MigrationFailed"/>, then a start, closed by <c>'</c>. A user's own
    /// <c>sh -c 'npm start'</c>, or a hand-written migrate-then-start without the marker, is false.
    /// </summary>
    /// <remarks>
    /// Plan item 2.22: Coolify keeps a start command until it is sent another, so a wrapped start
    /// outlived the start it wrapped. This is what decides that a held command is DeployAt's to take
    /// back; anything it does not recognise belongs to the user and is never touched.
    /// </remarks>
    /// <param name="command">The start command an application holds.</param>
    public static bool IsWrapper(string? command)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return false;
        }

        var text = command.Trim();
        if (!text.StartsWith(WrapperPrefix, StringComparison.Ordinal) ||
            !text.EndsWith('\'') ||
            text.Length <= WrapperPrefix.Length + 1)
        {
            return false;
        }

        var script = text[WrapperPrefix.Length..^1];
        var failure = script.IndexOf(FailureBlock, StringComparison.Ordinal);

        // A release before the block and a start after it, both non-empty, as Wrap requires.
        return failure > 0 && failure + FailureBlock.Length < script.Length;
    }

    private const string WrapperPrefix = "sh -c '";

    private static readonly string FailureBlock = $" || {{ echo \"{ReleaseLogMarkers.MigrationFailed}\"; exit 1; }}; ";

    /// <summary>
    /// Whether <paramref name="startCommand"/> already contains <paramref name="releaseCommand"/>
    /// verbatim, as a whole command: the user wired the release into their start themselves (or this
    /// wrapper already did), and wrapping again would run it twice.
    /// </summary>
    /// <remarks>
    /// "As a whole command" means the match is bounded on both sides by the start or end of the text,
    /// whitespace, a quote, or a shell operator (<c>; &amp; | ( ) { }</c>). A plain substring test took
    /// <c>npm run migrate:prod &amp;&amp; node x</c> to already run <c>npm run migrate</c>, which is a different
    /// command, and skipped the release without a word.
    /// </remarks>
    /// <param name="startCommand">The start command that would be wrapped.</param>
    /// <param name="releaseCommand">The release command.</param>
    public static bool AlreadyRuns(string startCommand, string releaseCommand)
    {
        if (string.IsNullOrWhiteSpace(startCommand) || string.IsNullOrWhiteSpace(releaseCommand))
        {
            return false;
        }

        var release = releaseCommand.Trim();
        for (var at = startCommand.IndexOf(release, StringComparison.Ordinal);
             at >= 0;
             at = startCommand.IndexOf(release, at + 1, StringComparison.Ordinal))
        {
            var end = at + release.Length;
            if ((at == 0 || IsCommandBoundary(startCommand[at - 1]))
                && (end == startCommand.Length || IsCommandBoundary(startCommand[end])))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Whether <paramref name="startCommand"/> is one simple command that <c>exec</c> can replace the shell
    /// with: no command separators or grouping outside quotes (<c>&amp;&amp; || ; | &amp; ( )</c>, a newline), no
    /// leading variable assignment, and not starting with a shell builtin or keyword such as <c>cd</c> or
    /// <c>export</c>, which <c>exec</c> cannot run.
    /// </summary>
    /// <param name="startCommand">The start command.</param>
    public static bool IsOneSimpleCommand(string startCommand)
    {
        if (string.IsNullOrWhiteSpace(startCommand))
        {
            return false;
        }

        var text = startCommand.Trim();
        char? quote = null;
        foreach (var c in text)
        {
            if (quote is { } open)
            {
                if (c == open)
                {
                    quote = null;
                }

                continue;
            }

            switch (c)
            {
                case '\'' or '"':
                    quote = c;
                    break;
                case ';' or '&' or '|' or '(' or ')' or '\n' or '\r' or '`':
                    return false;
            }
        }

        var firstWord = text.Split([' ', '\t'], 2)[0];
        return !firstWord.Contains('=', StringComparison.Ordinal) && !ShellBuiltins.Contains(firstWord);
    }

    // Words exec cannot run as a program: builtins with no binary on PATH in a slim image, and the
    // grammar's reserved words.
    private static readonly HashSet<string> ShellBuiltins = new(StringComparer.Ordinal)
    {
        "cd", "export", "set", "unset", "source", ".", "eval", "exec", "ulimit", "umask", "alias", "trap",
        "shift", "readonly", "local", "if", "for", "while", "until", "case", "!", "{", "[[",
    };

    private static bool IsCommandBoundary(char c) =>
        char.IsWhiteSpace(c) || c is '\'' or '"' or ';' or '&' or '|' or '(' or ')' or '{' or '}';

    private static string EscapeForSingleQuotes(string text) => text.Replace("'", "'\\''", StringComparison.Ordinal);
}
