using System.Text.RegularExpressions;
using DeployAI.Core.Detection;

namespace DeployAI.Api.Services.Detection;

/// <summary>
/// The files a .NET server names its database in, beyond its own project file: the projects it
/// references, where the driver package often lives, and its entry source files, where an app with no
/// appsettings entry names its connection string in <c>GetConnectionString("…")</c>.
/// </summary>
/// <remarks>
/// Internhub, the first app deployed onto DeployAt's servers (2026-12-11), had both: Npgsql in the
/// Infrastructure library its API references, and <c>GetConnectionString("Database")</c> only in Program.cs.
/// Its plan offered no database and its API crash-looped on "Set ConnectionStrings__Database." Shared by the
/// plan and the deploy-time scan so the two cannot disagree again, as they did over TicketHub's csproj.
/// </remarks>
internal static partial class DotnetDatabaseEvidence
{
    private const int MaxProjectFilesRead = 8;

    private static readonly string[] EntrySourceFiles = ["Program.cs", "Startup.cs"];

    /// <summary>
    /// The project file at <paramref name="manifest"/> and the projects it references (up to eight files,
    /// never outside the repository), and the entry source files beside it. <paramref name="read"/> answers
    /// a repository path with its content, or null when the file is absent or unreadable.
    /// </summary>
    public static async Task<(IReadOnlyList<string> ProjectFiles, IReadOnlyList<string> SourceFiles)> ReadAsync(
        string manifest, Func<string, Task<string?>> read)
    {
        var projectFiles = new List<string>();
        var sourceFiles = new List<string>();
        if (!manifest.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            return (projectFiles, sourceFiles);

        var pending = new Queue<string>([manifest]);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { manifest };
        while (pending.Count > 0 && projectFiles.Count < MaxProjectFilesRead)
        {
            var path = pending.Dequeue();
            if (await read(path) is not { } content)
                continue;
            projectFiles.Add(content);
            foreach (var reference in ProjectReferences(path, content))
            {
                if (seen.Add(reference))
                    pending.Enqueue(reference);
            }
        }

        var projectDirectory = RepositoryPath.Parent(manifest) ?? RepositoryPath.Root;
        foreach (var entryFile in EntrySourceFiles)
        {
            if (RepositoryPath.Combine(projectDirectory, entryFile) is { } sourcePath
                && await read(sourcePath) is { } source)
            {
                sourceFiles.Add(source);
            }
        }

        return (projectFiles, sourceFiles);
    }

    /// <summary>
    /// The repository paths of the projects <paramref name="projectPath"/> references, resolved against
    /// its own directory. A reference that climbs out of the repository is dropped.
    /// </summary>
    internal static IEnumerable<string> ProjectReferences(string projectPath, string content)
    {
        var directory = RepositoryPath.Parent(projectPath) ?? RepositoryPath.Root;
        foreach (Match match in ProjectReferenceRegex().Matches(content))
        {
            var segments = new List<string>(directory.Split('/', StringSplitOptions.RemoveEmptyEntries));
            var escaped = false;
            foreach (var segment in match.Groups["path"].Value.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                if (segment == "..")
                {
                    if (segments.Count == 0) { escaped = true; break; }
                    segments.RemoveAt(segments.Count - 1);
                }
                else if (segment != ".")
                {
                    segments.Add(segment);
                }
            }

            if (!escaped && segments.Count > 0)
                yield return string.Join('/', segments);
        }
    }

    [GeneratedRegex("<ProjectReference\\s+Include\\s*=\\s*\"(?<path>[^\"]+\\.csproj)\"", RegexOptions.IgnoreCase)]
    private static partial Regex ProjectReferenceRegex();
}
