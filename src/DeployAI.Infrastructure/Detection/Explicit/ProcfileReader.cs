using System.Text.RegularExpressions;
using DeployAI.Core.Detection;

namespace DeployAI.Infrastructure.Detection.Explicit;

/// <summary>One process a Procfile declares.</summary>
/// <param name="Name">The process type, e.g. <c>web</c>, <c>worker</c>, <c>release</c>.</param>
/// <param name="Command">The command, trimmed.</param>
/// <param name="Evidence">The line it was read from, at the explicit-config tier.</param>
public sealed record ProcfileProcess(string Name, string Command, Evidence Evidence);

/// <summary>A Procfile in the repository, read as explicit-config evidence.</summary>
/// <param name="Path">Where the Procfile is.</param>
/// <param name="Directory">Its directory, which is the app root the processes run in.</param>
/// <param name="Processes">The processes it declares, in file order; empty when inconclusive.</param>
/// <param name="IsInconclusive">
/// The file could not be read, or no line in it is a process declaration. Never reported as a
/// Procfile that declares no processes.
/// </param>
/// <param name="Reason">
/// Why it is inconclusive, or, on a file that was read, what was set aside (a process name declared
/// twice). Names the file.
/// </param>
public sealed record ExplicitProcfile(string Path, string Directory, IReadOnlyList<ProcfileProcess> Processes, bool IsInconclusive, string? Reason);

/// <summary>
/// Reads a Procfile with Heroku's grammar: one <c>name: command</c> per line, where the name is
/// letters, digits, <c>_</c> and <c>-</c>. Lines starting with <c>#</c> and blank lines are skipped.
/// Pure: reads only the snapshot. Read, never written (doc 14 open question 5).
/// </summary>
public static class ProcfileReader
{
    /// <summary>The file name Heroku and its buildpack successors read.</summary>
    public const string FileName = "Procfile";

    private static readonly Regex ProcessLine = new(@"^([A-Za-z0-9_-]+):\s*(.+)$", RegexOptions.CultureInvariant);

    /// <summary>The Procfile at <paramref name="path"/>, read as evidence.</summary>
    public static ExplicitProcfile Read(RepositorySnapshot snapshot, string path)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        path = RepositoryPath.Normalize(path)
               ?? throw new ArgumentException($"'{path}' leaves the repository.", nameof(path));
        var directory = RepositoryPath.Parent(path) ?? RepositoryPath.Root;

        // "Could not look" must never become "declares no processes": a server with an unread Procfile
        // is not a server with no start command.
        if (!snapshot.TryReadText(path, out var text))
            return new ExplicitProcfile(path, directory, [], true,
                $"{ExplicitConfig.NotReadReason(snapshot, path)}, so the processes it declares are unknown");

        var processes = new List<ProcfileProcess>();
        var duplicates = new List<string>();
        var lines = text.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (line.Length == 0 || line.StartsWith('#'))
                continue;

            var match = ProcessLine.Match(line);
            if (!match.Success)
                continue;

            var name = match.Groups[1].Value;
            var command = match.Groups[2].Value.Trim();
            var process = new ProcfileProcess(name, command,
                ExplicitConfig.Evidence(path, $"{path} {name}: {command} (line {i + 1})"));

            // Heroku keeps the last declaration of a name; so does this, and says the first was set aside.
            var existing = processes.FindIndex(p => string.Equals(p.Name, name, StringComparison.Ordinal));
            if (existing >= 0)
            {
                processes.RemoveAt(existing);
                duplicates.Add(name);
            }

            processes.Add(process);
        }

        if (processes.Count == 0)
            return new ExplicitProcfile(path, directory, [], true,
                $"{path} has no line of the form 'name: command', so the processes it declares are unknown");

        var note = duplicates.Count == 0
            ? null
            : $"{path} declares {string.Join(", ", duplicates.Distinct(StringComparer.Ordinal).Select(d => $"'{d}'"))} more than once; the last declaration is kept";
        return new ExplicitProcfile(path, directory, processes, false, note);
    }
}
