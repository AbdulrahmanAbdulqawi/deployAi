using System.Text.RegularExpressions;
using DeployAI.Api.Services.Detection;
using DeployAI.Core.Deployments;
using DeployAI.Core.Detection;
using DeployAI.Infrastructure.GitHub;

namespace DeployAI.Api.Services;

/// <summary>Resolves the install/build/run commands a fix-generation build sandbox should use for a target, inferring the .csproj path from referenced files/Dockerfile when it isn't explicitly configured.</summary>
public static class FixBuildCommandResolver
{
    private static readonly Regex DotnetProjectRegex = new(
        @"dotnet\s+(?:build|publish|restore)\s+[""']?(?<path>[^""'\s]+\.csproj)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static FixBuildPlan Resolve(
        string providerName,
        DeployTargetConfig config,
        string? framework,
        IReadOnlyList<string> referencedFiles,
        string? dockerfileContent)
    {
        var isVercel = string.Equals(providerName, "vercel", StringComparison.OrdinalIgnoreCase) ||
                       string.Equals(config.Role, "website", StringComparison.OrdinalIgnoreCase);

        if (isVercel)
        {
            var root = NormalizeDir(config.RootDirectory) ?? ".";
            var install = string.IsNullOrWhiteSpace(config.InstallCommand) ? "npm install" : config.InstallCommand!;
            var build = string.IsNullOrWhiteSpace(config.BuildCommand) ? "npm run build" : config.BuildCommand!;
            return new FixBuildPlan(root, install, build);
        }

        var serviceDir = NormalizeDir(config.ServiceDirectory) ??
                         NormalizeDir(config.RootDirectory) ??
                         InferServiceDirectory(referencedFiles) ??
                         ".";

        var csproj = InferCsprojPath(config, referencedFiles, dockerfileContent);
        var csprojRelativeToWorkingDir = NormalizeCsprojForWorkingDirectory(csproj, serviceDir);
        var dotnetBuild = string.IsNullOrWhiteSpace(csprojRelativeToWorkingDir)
            ? "dotnet build"
            : $"dotnet build \"{csprojRelativeToWorkingDir}\"";

        _ = framework;
        return new FixBuildPlan(serviceDir, null, dotnetBuild);
    }

    /// <summary>
    /// The verification build for the unit detection bound the failed target to, or <c>null</c> when the
    /// unit's ecosystem is not one this sandbox knows how to build (no manifest, Python, Go, …) — the
    /// caller then falls back to <see cref="Resolve"/>.
    /// </summary>
    /// <remarks>
    /// D20: <see cref="Resolve"/> picks npm for a website and <c>dotnet build</c> for everything else, and
    /// guesses the project as <c>{dir}/{leaf}.csproj</c>. A Node server's fix was therefore verified with
    /// <c>dotnet build</c>, which can never pass, and a .NET API whose folder is not named after its
    /// project (D7: <c>Api/Company.Api.csproj</c>) was built against a file that does not exist. Detection
    /// already read the manifest and knows where the build runs; this takes both from it. Configured
    /// commands still win over the unit's, as they do for the website build (plan item 1.17) — but only
    /// when they describe this unit, never a compose target's website commands on its server half.
    /// </remarks>
    public static FixBuildPlan? FromUnit(DeployableUnit unit, DeployTargetConfig config)
    {
        ArgumentNullException.ThrowIfNull(unit);
        ArgumentNullException.ThrowIfNull(config);

        var workingDirectory = UnitWorkingDirectory(unit);

        if (DotnetUnitBuild.IsDotnetManifest(unit.ManifestPath))
        {
            // Never a ".." path: a manifest outside the working directory is not something this
            // command can name, so the legacy resolver (and the refiner's search) answers instead.
            var project = RepositoryPath.RelativeTo(unit.ManifestPath, workingDirectory);
            if (string.IsNullOrEmpty(project))
                return null;
            return new FixBuildPlan(Display(workingDirectory), null, $"dotnet build \"{project}\"");
        }

        if (unit.ManifestPath is not null &&
            string.Equals(RepositoryPath.FileName(unit.ManifestPath), "package.json", StringComparison.OrdinalIgnoreCase))
        {
            var ownCommands = ConfigDescribes(config, unit);
            var install = (ownCommands ? Configured(config.InstallCommand) : null)
                          ?? Answer(unit.Build.InstallCommand) ?? "npm install";
            var build = (ownCommands ? Configured(config.BuildCommand) : null)
                        ?? Answer(unit.Build.BuildCommand) ?? NodeBuildFallback(unit.Build.BuildCommand);
            return new FixBuildPlan(Display(workingDirectory), install, build);
        }

        return null;
    }

    /// <summary>
    /// Whether the target's configured install/build commands are this unit's to run. A compose target
    /// is stored as its website half, so its commands are the website's; when the fix binds the server
    /// half, <c>ng build --configuration production</c> would run in the Express folder, fail, and reject
    /// every fix (review of plan item 1.28). The same holds for any config whose role is not the unit's.
    /// </summary>
    private static bool ConfigDescribes(DeployTargetConfig config, DeployableUnit unit)
    {
        if (!string.IsNullOrWhiteSpace(config.Role))
        {
            var configIsWebsite = string.Equals(config.Role, DeploymentPartRoles.Website, StringComparison.OrdinalIgnoreCase);
            if (configIsWebsite != (unit.Role == UnitRole.Website))
                return false;
        }

        if (config.IsComposeTarget)
        {
            var configuredRoot = RepositoryPath.Normalize(config.RootDirectory) ?? RepositoryPath.Root;
            var unitRoot = RepositoryPath.Normalize(unit.AppRoot) ?? RepositoryPath.Root;
            return string.Equals(configuredRoot, unitRoot, StringComparison.Ordinal);
        }

        return true;
    }

    /// <summary>
    /// Detection said the unit needs no build (an Express server with no <c>build</c> script): a bare
    /// <c>npm run build</c> would fail on the missing script and reject every fix, so it only runs one
    /// if a fix added it.
    /// </summary>
    private static string NodeBuildFallback(DetectedValue<string> build) =>
        build.Status == DetectionStatus.NotApplicable ? "npm run build --if-present" : "npm run build";

    private static string UnitWorkingDirectory(DeployableUnit unit)
    {
        var detected = unit.Build.WorkingDirectory;
        if (detected.Status is DetectionStatus.Detected or DetectionStatus.UserSet &&
            RepositoryPath.Normalize(detected.Value) is { } workingDirectory)
            return workingDirectory;
        return RepositoryPath.Normalize(unit.AppRoot) ?? RepositoryPath.Root;
    }

    private static string Display(string repositoryPath) =>
        string.IsNullOrEmpty(repositoryPath) ? "." : repositoryPath;

    private static string? Configured(string? command) =>
        string.IsNullOrWhiteSpace(command) ? null : command.Trim();

    private static string? Answer(DetectedValue<string> value) =>
        value.Status is DetectionStatus.Inconclusive or DetectionStatus.NotApplicable || string.IsNullOrWhiteSpace(value.Value)
            ? null
            : value.Value;

    internal static string? NormalizeCsprojForWorkingDirectory(string? csprojPath, string workingDirectory)
    {
        if (string.IsNullOrWhiteSpace(csprojPath))
        {
            return null;
        }

        var path = csprojPath.Replace('\\', '/').Trim();
        if (path.StartsWith("./", StringComparison.Ordinal))
        {
            path = path[2..];
        }

        var workingDir = NormalizeDir(workingDirectory) ?? ".";
        if (string.Equals(workingDir, ".", StringComparison.Ordinal))
        {
            return path;
        }

        if (path.StartsWith($"{workingDir}/", StringComparison.OrdinalIgnoreCase))
        {
            return path[(workingDir.Length + 1)..];
        }

        var fileName = path.Split('/').Last();
        if (string.Equals(path, $"{workingDir}/{fileName}", StringComparison.OrdinalIgnoreCase))
        {
            return fileName;
        }

        return path.Contains('/', StringComparison.Ordinal) ? path : fileName;
    }

    private static string? InferServiceDirectory(IReadOnlyList<string> referencedFiles)
    {
        foreach (var path in referencedFiles)
        {
            var slash = path.IndexOf('/', StringComparison.Ordinal);
            if (slash > 0)
            {
                return path[..slash];
            }
        }

        return null;
    }

    private static string? InferCsprojPath(
        DeployTargetConfig config,
        IReadOnlyList<string> referencedFiles,
        string? dockerfileContent)
    {
        if (!string.IsNullOrWhiteSpace(dockerfileContent))
        {
            foreach (Match match in DotnetProjectRegex.Matches(dockerfileContent))
            {
                return match.Groups["path"].Value.Replace('\\', '/');
            }

            var layout = DockerfileBuildAnalyzer.ResolveDockerBuildLayout(
                dockerfileContent,
                config.ServiceDirectory ?? config.RootDirectory ?? string.Empty);
            if (!string.Equals(layout.RootDirectory, ".", StringComparison.Ordinal))
            {
                var dir = layout.RootDirectory;
                return $"{dir}/{dir.Split('/').Last()}.csproj";
            }
        }

        foreach (var path in referencedFiles)
        {
            if (path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            {
                return path;
            }
        }

        var serviceDir = NormalizeDir(config.ServiceDirectory) ?? NormalizeDir(config.RootDirectory);
        if (!string.IsNullOrWhiteSpace(serviceDir))
        {
            var folderName = serviceDir.Split('/').Last();
            return $"{serviceDir}/{folderName}.csproj";
        }

        return null;
    }

    private static string? NormalizeDir(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            return null;
        }

        var normalized = directory.Trim().Trim('/');
        return string.IsNullOrWhiteSpace(normalized) ? null : normalized;
    }
}
