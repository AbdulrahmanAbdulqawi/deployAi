using DeployAI.Core.Detection;

namespace DeployAI.Api.Services.Detection;

/// <summary>
/// Which of an app's own source files the settings scan reads for the settings its code asks for, chosen
/// from the tree detection already listed -- no new GitHub listing.
/// </summary>
/// <remarks>
/// Its own code only: tests, vendored and installed dependencies and build output read settings the
/// deployed app never does, and asking for one of those is a question with no right answer. Shallow files
/// first and a cap on how many, because the entry point and its config live near the top and every file
/// read is a GitHub request.
/// </remarks>
public static class AppSourceFiles
{
    public const int MaxFiles = 40;
    private const long MaxBytes = 200_000;

    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".go", ".py", ".js", ".mjs", ".cjs", ".ts", ".mts", ".cts", ".jsx", ".tsx", ".php", ".rb"
    };

    private static readonly HashSet<string> SkippedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "node_modules", "vendor", "dist", "build", "out", ".next", ".nuxt", ".svelte-kit", "coverage",
        "test", "tests", "__tests__", "spec", "specs", "e2e", "testdata", "fixtures", "venv", ".venv",
        "__pycache__", "storage", "public", "bootstrap", "tmp", "log"
    };

    private static readonly string[] SkippedSuffixes =
    [
        "_test.go", ".test.js", ".test.ts", ".test.tsx", ".test.jsx", ".spec.js", ".spec.ts", ".spec.tsx",
        ".spec.jsx", "_test.py", "_spec.rb", ".min.js", ".d.ts", ".config.js", ".config.ts", ".config.mjs"
    ];

    /// <summary>The source files under <paramref name="appRoot"/> worth reading, shallowest first.</summary>
    public static IReadOnlyList<string> Select(PathIndex tree, string appRoot)
    {
        var root = RepositoryPath.Normalize(appRoot) ?? string.Empty;
        var files = root.Length == 0 ? tree.Files : tree.FilesUnder(root);
        return files
            .Where(f => f.Size is null or <= MaxBytes)
            .Select(f => f.Path)
            .Where(path => Extensions.Contains(Path.GetExtension(path)))
            .Where(path => !SkippedSuffixes.Any(s => path.EndsWith(s, StringComparison.OrdinalIgnoreCase)))
            .Where(path => !Path.GetFileName(path).StartsWith("test_", StringComparison.OrdinalIgnoreCase))
            .Where(path => !RelativeDirectories(path, root).Any(SkippedDirectories.Contains))
            .OrderBy(path => path.Count(c => c == '/'))
            .ThenBy(path => path, StringComparer.Ordinal)
            .Take(MaxFiles)
            .ToArray();
    }

    private static IEnumerable<string> RelativeDirectories(string path, string root)
    {
        var relative = root.Length == 0 ? path : path[(root.Length + 1)..];
        var parts = relative.Split('/');
        return parts.Take(parts.Length - 1);
    }
}
