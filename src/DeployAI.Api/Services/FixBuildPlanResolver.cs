using DeployAI.Core.Deployments;
using DeployAI.Core.Detection;

namespace DeployAI.Api.Services;

/// <summary>Combines <see cref="FixBuildCommandResolver"/> and <see cref="FixBuildPlanRefiner"/> - reads the Dockerfile from disk if present, then resolves and refines the build plan.</summary>
internal static class FixBuildPlanResolver
{
    internal static FixBuildPlan Resolve(
        string repoRoot,
        string providerName,
        DeployTargetConfig targetConfig,
        string? framework,
        DeploymentFailureAnalysis failureAnalysis,
        DeployableUnit? unit = null)
    {
        // D20: the role-only guess below verified a Node server with `dotnet build` and named a .NET
        // project after its folder. A bound unit says what the code actually is; the guess is only for
        // when detection had no unit to give, or one in an ecosystem the sandbox cannot build.
        if (unit is not null && FixBuildCommandResolver.FromUnit(unit, targetConfig) is { } fromUnit)
        {
            return FixBuildPlanRefiner.Refine(repoRoot, fromUnit);
        }

        var dockerfile = FindDockerfile(repoRoot, targetConfig);
        var dockerfileContent = dockerfile is null ? null : File.ReadAllText(dockerfile);

        var plan = FixBuildCommandResolver.Resolve(
            providerName,
            targetConfig,
            framework,
            failureAnalysis.ReferencedFiles,
            dockerfileContent);

        return FixBuildPlanRefiner.Refine(repoRoot, plan);
    }

    /// <summary>
    /// The target's Dockerfile in the checkout, or null when there is none to read. A configured path
    /// is relative to where the build runs: the recorded build context, else the configured root,
    /// else the repository root — the first that holds the file wins, and no candidate may leave the
    /// checkout.
    /// </summary>
    /// <remarks>
    /// This used to be <c>Path.Combine(repoRoot, dockerfilePath)</c>. Every Dockerfile DeployAt
    /// records is rooted — <c>/Dockerfile</c>, relative to the build context — and a rooted second
    /// argument makes Path.Combine discard the first, so the sandbox looked for the host's own
    /// <c>/Dockerfile</c>, never found it, and built every DeployAt-provisioned server as a bare
    /// <c>dotnet build</c> at the repository root instead of the project its Dockerfile publishes.
    /// The same combine also followed <c>../</c> out of the checkout.
    /// </remarks>
    internal static string? FindDockerfile(string repoRoot, DeployTargetConfig targetConfig)
    {
        var root = Path.GetFullPath(repoRoot);
        var configured = Relative(targetConfig.DockerfilePath);
        var fileName = configured ?? "Dockerfile";

        var directories = new List<string>();
        if (!string.IsNullOrWhiteSpace(targetConfig.BuildContextDirectory))
        {
            directories.Add(Relative(targetConfig.BuildContextDirectory) ?? string.Empty);
        }

        if (!string.IsNullOrWhiteSpace(targetConfig.RootDirectory))
        {
            directories.Add(Relative(targetConfig.RootDirectory) ?? string.Empty);
        }

        directories.Add(string.Empty);

        foreach (var directory in directories)
        {
            var candidate = Path.GetFullPath(Path.Combine(root, directory, fileName));
            if (IsUnder(root, candidate) && File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    private static string? Relative(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var trimmed = path.Trim().Replace('\\', '/').TrimStart('/').Replace('/', Path.DirectorySeparatorChar);
        return string.IsNullOrWhiteSpace(trimmed) ? null : trimmed;
    }

    private static bool IsUnder(string root, string candidate)
    {
        var rootWithSeparator = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        return candidate.StartsWith(rootWithSeparator, StringComparison.Ordinal);
    }
}
