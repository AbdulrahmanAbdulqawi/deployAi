using DeployAI.Core.Detection;

namespace DeployAI.Infrastructure.GitHub;

public static class DockerBuildEnvironmentResolver
{
    public static IReadOnlyDictionary<string, string> Resolve(
        string? dockerfileContent,
        string serviceDirectory,
        string? configuredDockerfilePath = null)
    {
        var normalizedServiceDirectory = string.IsNullOrWhiteSpace(serviceDirectory)
            ? string.Empty
            : serviceDirectory.Trim().Trim('/');

        var layout = DockerfileBuildAnalyzer.ResolveDockerBuildLayout(dockerfileContent, normalizedServiceDirectory);
        var entries = new Dictionary<string, string>
        {
            ["rootDirectory"] = layout.RootDirectory,
            ["dockerUsesRepositoryRoot"] = string.Equals(layout.RootDirectory, ".", StringComparison.Ordinal)
                ? "true"
                : "false"
        };

        if (!string.IsNullOrEmpty(normalizedServiceDirectory))
        {
            entries["serviceDirectory"] = normalizedServiceDirectory;
        }

        if (string.Equals(layout.RootDirectory, ".", StringComparison.Ordinal))
        {
            entries["dockerfilePath"] = layout.DockerfilePath;
        }
        else if (!string.IsNullOrWhiteSpace(configuredDockerfilePath) &&
                 !configuredDockerfilePath.Contains('/', StringComparison.Ordinal))
        {
            entries["dockerfilePath"] = configuredDockerfilePath.Trim().Trim('/');
        }
        else
        {
            entries["dockerfilePath"] = layout.DockerfilePath;
        }

        return entries;
    }

    /// <summary>
    /// The same entries <see cref="Resolve"/> produces, taken from the unit detection bound to the
    /// target instead of re-guessed from the Dockerfile's COPY lines (plan item 1.29). <c>null</c>
    /// when the unit does not build from a Dockerfile, or its build context or Dockerfile is not
    /// settled; the caller then falls back to <see cref="Resolve"/>.
    /// </summary>
    /// <remarks>
    /// D12: <c>apps/api/Dockerfile</c> with <c>COPY apps/api/package.json ./</c> names paths from the
    /// repository root, but the heuristic handed it the context <c>apps/api</c>, where no
    /// <c>apps/api/package.json</c> exists, and the Railway build failed on it. Detection already
    /// decided the context (DD-3); this only spells that decision in the keys
    /// <c>RailwayProvider.ResolveDockerBuildPaths</c> reads: a root context is
    /// <c>rootDirectory "."</c> with the repo-relative Dockerfile, any other is that directory with the
    /// Dockerfile relative to it.
    /// </remarks>
    public static IReadOnlyDictionary<string, string>? FromUnit(DeployableUnit unit)
    {
        var builder = unit.Build.Builder;
        if (!IsSettled(builder) ||
            builder.Value is not (Builder.UserDockerfile or Builder.OwnedDockerfile))
        {
            return null;
        }

        var context = unit.Build.BuildContext;
        if (!IsSettled(context) || RepositoryPath.Normalize(context.Value) is not { } contextPath)
        {
            return null;
        }

        var dockerfile = unit.Build.DockerfilePath;
        if (!IsSettled(dockerfile) ||
            RepositoryPath.Normalize(dockerfile.Value) is not { Length: > 0 } dockerfilePath ||
            RepositoryPath.RelativeTo(dockerfilePath, contextPath) is not { Length: > 0 } relativeDockerfile)
        {
            return null;
        }

        var serviceDirectory = RepositoryPath.Normalize(unit.AppRoot) ?? RepositoryPath.Root;
        var entries = new Dictionary<string, string>();
        if (serviceDirectory.Length > 0)
        {
            entries["serviceDirectory"] = serviceDirectory;
        }

        if (contextPath.Length == 0)
        {
            entries["rootDirectory"] = ".";
            entries["dockerUsesRepositoryRoot"] = "true";
            entries["dockerfilePath"] = dockerfilePath;
            return entries;
        }

        // The provider reads "<serviceDirectory>/Dockerfile" with the flag off as "the Dockerfile in
        // the service folder, build from there" and moves the root to the service folder. A path
        // relative to a different context that happens to spell the same string would be moved too;
        // the heuristic path is the safer answer for that one shape.
        if (serviceDirectory.Length > 0 &&
            string.Equals(relativeDockerfile, $"{serviceDirectory}/Dockerfile", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        entries["rootDirectory"] = contextPath;
        entries["dockerUsesRepositoryRoot"] = "false";
        entries["dockerfilePath"] = relativeDockerfile;
        return entries;
    }

    private static bool IsSettled<T>(DetectedValue<T> value) =>
        value.Status is DetectionStatus.Detected or DetectionStatus.UserSet;
}
