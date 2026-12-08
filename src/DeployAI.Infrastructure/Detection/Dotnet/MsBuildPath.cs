using DeployAI.Core.Detection;

namespace DeployAI.Infrastructure.Detection.Dotnet;

/// <summary>
/// Resolves a path as MSBuild and solution files write it — backslashes, <c>..</c> segments,
/// <c>$(MSBuildThisFileDirectory)</c> — against the directory of the file that wrote it, into
/// <see cref="RepositoryPath"/> form.
/// </summary>
internal static class MsBuildPath
{
    /// <summary>Properties that mean "the directory of the file this is written in".</summary>
    private static readonly string[] OwnDirectoryProperties = ["$(MSBuildThisFileDirectory)", "$(MSBuildProjectDirectory)"];

    /// <summary>
    /// <paramref name="relative"/> resolved below <paramref name="baseDirectory"/>, or null when it
    /// cannot be named as one repository path: it leaves the repository, is absolute, or depends on a
    /// property such as <c>$(SolutionDir)</c> whose value is not in the file.
    /// </summary>
    public static string? Resolve(string baseDirectory, string relative)
    {
        var path = relative.Trim();
        foreach (var property in OwnDirectoryProperties)
        {
            if (path.StartsWith(property, StringComparison.OrdinalIgnoreCase))
            {
                path = path[property.Length..].TrimStart('/', '\\');
                break;
            }
        }

        if (path.Length == 0
            || path.Contains("$(", StringComparison.Ordinal)
            || path.Contains("%(", StringComparison.Ordinal)
            || path.Contains("@(", StringComparison.Ordinal)
            || path.Contains(':')
            || path[0] is '/' or '\\')
            return null;

        var segments = new List<string>(
            (RepositoryPath.Normalize(baseDirectory) ?? "").Split('/', StringSplitOptions.RemoveEmptyEntries));
        foreach (var segment in path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == ".")
                continue;
            if (segment == "..")
            {
                if (segments.Count == 0)
                    return null;
                segments.RemoveAt(segments.Count - 1);
                continue;
            }

            segments.Add(segment);
        }

        return segments.Count == 0 ? null : string.Join('/', segments);
    }
}
