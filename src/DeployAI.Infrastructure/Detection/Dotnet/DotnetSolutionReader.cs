using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using DeployAI.Core.Detection;

namespace DeployAI.Infrastructure.Detection.Dotnet;

/// <summary>
/// Reads which projects a solution file lists (doc 14 §2.3, the Heroku-style solution reader): a
/// classic <c>.sln</c> and the XML <c>.slnx</c>.
/// </summary>
/// <remarks>
/// The legacy .NET project locator only ever matched <c>.sln</c>, so a repository that had moved to
/// <c>.slnx</c> read as having no solution at all, and setup refused it (D14 in
/// <c>docs/research/deployat-current-detection.md</c>). Both formats are read here, and both answer in
/// repository paths, so nothing downstream needs to know which one the repository used.
/// </remarks>
public static class DotnetSolutionReader
{
    /// <summary>The project-type GUID of a solution folder: a grouping in the IDE, not a project.</summary>
    private const string SolutionFolderType = "2150E333-8FDC-42A3-9474-1A3956D46DE8";

    /// <summary>The first line of every classic solution file.</summary>
    private const string SlnHeader = "Microsoft Visual Studio Solution File";

    private static readonly Regex SlnProjectLine = new(
        @"^\s*Project\(""\{(?<type>[0-9A-Fa-f-]+)\}""\)\s*=\s*""(?<name>[^""]*)""\s*,\s*""(?<path>[^""]*)""",
        RegexOptions.Multiline | RegexOptions.CultureInvariant);

    /// <summary>Whether <paramref name="path"/> is a <c>.sln</c> or <c>.slnx</c> file.</summary>
    public static bool IsSolutionFile(string path) =>
        path.EndsWith(".sln", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The projects <paramref name="text"/> lists, as repository paths resolved against the directory
    /// of <paramref name="solutionPath"/>, in the order the file lists them. Solution folders are not
    /// projects and are skipped; a path that leaves the repository is dropped. Null when a
    /// <c>.slnx</c> is not well-formed XML, or a <c>.sln</c> has neither the solution-file header nor a
    /// project line — an unreadable solution is not an empty one.
    /// </summary>
    public static IReadOnlyList<string>? ReadProjects(string solutionPath, string text)
    {
        ArgumentNullException.ThrowIfNull(solutionPath);
        ArgumentNullException.ThrowIfNull(text);
        if (!IsSolutionFile(solutionPath))
            throw new ArgumentException($"'{solutionPath}' is not a .sln or .slnx file.", nameof(solutionPath));

        var listed = solutionPath.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase) ? ReadSlnx(text) : ReadSln(text);
        if (listed is null)
            return null;

        var directory = RepositoryPath.Parent(solutionPath) ?? RepositoryPath.Root;
        return listed
            .Select(p => MsBuildPath.Resolve(directory, p))
            .Where(p => p is not null)
            .Select(p => p!)
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    private static IEnumerable<string>? ReadSln(string text)
    {
        var matches = SlnProjectLine.Matches(text);

        // A Git LFS pointer or stray text named .sln has neither the format header nor a Project line.
        // Reading it as "lists 0 projects" made a phantom workspace with no units and no word of doubt.
        if (matches.Count == 0 && !text.Contains(SlnHeader, StringComparison.Ordinal))
            return null;

        return matches
            .Where(m => !m.Groups["type"].Value.Equals(SolutionFolderType, StringComparison.OrdinalIgnoreCase))
            .Select(m => m.Groups["path"].Value)
            // A web-site project is listed by URL; it has no project file in the repository.
            .Where(p => p.Length > 0 && !p.Contains("://", StringComparison.Ordinal))
            .ToList();
    }

    private static IEnumerable<string>? ReadSlnx(string text)
    {
        XDocument doc;
        try
        {
            doc = XDocument.Parse(text);
        }
        catch (XmlException)
        {
            return null;
        }

        if (doc.Root is not { } root || root.Name.LocalName != "Solution")
            return null;

        // Projects sit directly under <Solution> or inside <Folder>s nested to any depth.
        return root.Descendants()
            .Where(e => e.Name.LocalName == "Project")
            .Select(e => (string?)e.Attribute("Path"))
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p!)
            .ToList();
    }
}
