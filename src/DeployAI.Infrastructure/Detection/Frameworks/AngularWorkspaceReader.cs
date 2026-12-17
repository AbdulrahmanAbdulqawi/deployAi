using System.Text.Json;
using DeployAI.Core.Detection;

namespace DeployAI.Infrastructure.Detection.Frameworks;

/// <summary>One application project in an <c>angular.json</c>.</summary>
/// <param name="Name">The project's key.</param>
/// <param name="OutputDirectory">Its browser output as a path from the repository root; <c>null</c> when it points outside.</param>
/// <param name="IsDefault">No <c>outputPath</c> is written, so Angular's own default was used.</param>
/// <param name="Fact">What was read, for the evidence.</param>
internal sealed record AngularApplication(string Name, string? OutputDirectory, bool IsDefault, string Fact);

/// <summary>What an <c>angular.json</c> says, or why it could not be read.</summary>
/// <param name="Path">The file.</param>
/// <param name="UnreadReason">Why its text is unusable; <c>null</c> when it was read.</param>
/// <param name="Applications">Its application projects, in file order. Libraries are never here.</param>
internal sealed record AngularWorkspaceRead(string Path, string? UnreadReason, IReadOnlyList<AngularApplication> Applications);

/// <summary>
/// Reads the application projects of the Angular workspace at an app root and where each builds to.
/// </summary>
/// <remarks>
/// D17 in <c>docs/research/deployat-current-detection.md</c>: <c>FrontendBuildDetector</c> took the
/// first project in <c>angular.json</c> that had an <c>outputPath</c>, whatever its type, so a
/// workspace that listed its library first published the library. Only
/// <c>projectType: "application"</c> counts here, and two applications are a question for the user,
/// not a first-one-wins.
/// </remarks>
internal static class AngularWorkspaceReader
{
    private const string FileName = "angular.json";

    /// <summary>
    /// The workspace at <paramref name="appRoot"/>, or <c>null</c> when it has no <c>angular.json</c>
    /// and the listing is complete enough to say so.
    /// </summary>
    internal static AngularWorkspaceRead? Read(RepositorySnapshot snapshot, string appRoot)
    {
        var path = RepositoryPath.Combine(appRoot, FileName)!;
        if (!SnapshotManifests.FileExists(snapshot, path))
        {
            return SnapshotManifests.CouldNotLook(snapshot, path)
                ? new AngularWorkspaceRead(path, $"the listing could not show whether '{path}' exists", [])
                : null;
        }

        if (!snapshot.TryReadText(path, out var text))
            return new AngularWorkspaceRead(path, $"'{path}' could not be read", []);
        if (SnapshotManifests.ParseJsonObject(text) is not { } root)
            return new AngularWorkspaceRead(path, $"'{path}' could not be parsed as JSON", []);

        var applications = new List<AngularApplication>();
        if (root.TryGetProperty("projects", out var projects) && projects.ValueKind == JsonValueKind.Object)
        {
            foreach (var project in projects.EnumerateObject())
            {
                if (project.Value.ValueKind != JsonValueKind.Object
                    || SnapshotManifests.StringProperty(project.Value, "projectType") != "application")
                    continue;
                applications.Add(ReadApplication(appRoot, project.Name, project.Value));
            }
        }

        return new AngularWorkspaceRead(path, null, applications);
    }

    private static AngularApplication ReadApplication(string appRoot, string name, JsonElement project)
    {
        // "targets" is the newer alias the CLI accepts for "architect".
        JsonElement build = default;
        var hasBuild = (project.TryGetProperty("architect", out var targets) || project.TryGetProperty("targets", out targets))
                       && targets.ValueKind == JsonValueKind.Object
                       && targets.TryGetProperty("build", out build)
                       && build.ValueKind == JsonValueKind.Object;

        var builder = hasBuild ? SnapshotManifests.StringProperty(build, "builder") ?? "" : "";
        // The esbuild "application" builder writes the browser bundle one level down, in browser/.
        var applicationBuilder = builder.EndsWith(":application", StringComparison.Ordinal);

        JsonElement outputPath = default;
        var hasOutput = hasBuild
                        && build.TryGetProperty("options", out var options)
                        && options.ValueKind == JsonValueKind.Object
                        && options.TryGetProperty("outputPath", out outputPath);

        string relative;
        string fact;
        var isDefault = false;
        if (hasOutput && outputPath.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(outputPath.GetString()))
        {
            var written = outputPath.GetString()!;
            relative = applicationBuilder ? $"{written.TrimEnd('/', '\\')}/browser" : written;
            fact = $"project '{name}' builds with {Describe(builder)} to outputPath '{written}'";
        }
        else if (hasOutput && outputPath.ValueKind == JsonValueKind.Object
                 && SnapshotManifests.StringProperty(outputPath, "base") is { Length: > 0 } baseDir)
        {
            // { base, browser }: browser defaults to "browser"; an empty one means the base itself.
            var browser = SnapshotManifests.StringProperty(outputPath, "browser") ?? "browser";
            relative = browser.Length == 0 ? baseDir : $"{baseDir.TrimEnd('/', '\\')}/{browser}";
            fact = $"project '{name}' builds with {Describe(builder)} to outputPath base '{baseDir}', browser '{browser}'";
        }
        else
        {
            relative = applicationBuilder ? $"dist/{name}/browser" : $"dist/{name}";
            isDefault = true;
            fact = $"project '{name}' builds with {Describe(builder)} and sets no outputPath";
        }

        return new AngularApplication(name, AppRootPath.Resolve(appRoot, relative), isDefault, fact);
    }

    private static string Describe(string builder) => builder.Length == 0 ? "no named builder" : builder;
}
