using System.Text.RegularExpressions;
using DeployAI.Core.Detection;

namespace DeployAI.Infrastructure.Detection.Frameworks;

/// <summary>
/// A Vite app's build output, from <c>build.outDir</c> in its <c>vite.config.*</c> when the config
/// spells it out literally, otherwise Vite's own <c>dist</c> — always as a path from the repository
/// root.
/// </summary>
/// <remarks>
/// D17 in <c>docs/research/deployat-current-detection.md</c>: for a Vite app at <c>web/</c> the
/// classifier said <c>dist/web</c>, <c>ViteAdapter</c> said <c>dist</c>, and Coolify was sent
/// <c>/dist/web</c>, a directory no build ever wrote. The answer here is <c>web/dist</c>. The config is
/// a TypeScript module and cannot be run, so it is read textually, the way <c>ViteAdapter</c> did; a
/// config that computes its <c>outDir</c> is reported as unknown rather than as the default it
/// overrides.
/// </remarks>
internal static class ViteConfigReader
{
    /// <summary>The config file names Vite looks for, in its own lookup order.</summary>
    private static readonly string[] ConfigNames =
    [
        "vite.config.js", "vite.config.mjs", "vite.config.ts", "vite.config.cjs", "vite.config.mts", "vite.config.cts",
    ];

    private static readonly Regex LiteralOutDir = new(@"\boutDir\s*:\s*(['""`])([^'""`\r\n]+)\1", RegexOptions.CultureInvariant);
    private static readonly Regex AnyOutDir = new(@"\boutDir\s*:", RegexOptions.CultureInvariant);

    /// <summary>The app's vite.config, when the snapshot knows it exists.</summary>
    internal static string? FindConfig(RepositorySnapshot snapshot, string appRoot) =>
        ConfigNames
            .Select(name => RepositoryPath.Combine(appRoot, name)!)
            .FirstOrDefault(path => SnapshotManifests.FileExists(snapshot, path));

    /// <summary>The literal <c>build.outDir</c> a config sets, or <c>null</c>.</summary>
    internal static string? ReadOutDir(string configText)
    {
        var match = LiteralOutDir.Match(configText ?? string.Empty);
        if (!match.Success)
            return null;
        var value = match.Groups[2].Value.Trim();
        // A template literal with a substitution (`${root}/out`) is computed, not literal; reporting
        // its text as a path would send the provider a directory no build wrote — D17 again.
        if (match.Groups[1].Value == "`" && value.Contains("${", StringComparison.Ordinal))
            return null;
        return value.Length == 0 ? null : value;
    }

    /// <summary>
    /// The output directory of the Vite app at <paramref name="appRoot"/>.
    /// <paramref name="frameworkEvidence"/> is what made it a Vite app, carried by a default when there
    /// is no config to point at.
    /// </summary>
    internal static DetectedValue<string> OutputDirectory(
        RepositorySnapshot snapshot,
        string appRoot,
        IReadOnlyList<Evidence> frameworkEvidence)
    {
        var defaultOutput = RepositoryPath.Combine(appRoot, "dist")!;
        var config = FindConfig(snapshot, appRoot);
        if (config is null)
        {
            // A listing cut short over the app root cannot vouch that no config exists, and an
            // unseen config may set build.outDir: "could not look" is not "found nothing".
            var unseen = ConfigNames
                .Select(name => RepositoryPath.Combine(appRoot, name)!)
                .Where(path => SnapshotManifests.CouldNotLook(snapshot, path))
                .ToList();
            if (unseen.Count > 0)
                return DetectedValue<string>.Inconclusive(
                    $"the repository listing could not show whether a vite.config exists in "
                    + $"{(appRoot.Length == 0 ? "the repository root" : $"'{appRoot}'")}, and one may set build.outDir",
                    frameworkEvidence.ToArray());

            return DetectedValue<string>.Defaulted(defaultOutput,
                "no vite.config is committed, so Vite builds to its default dist", frameworkEvidence.ToArray());
        }

        if (!snapshot.TryReadText(config, out var text))
            return DetectedValue<string>.Inconclusive(
                $"'{config}' could not be read, and it may set build.outDir",
                new Evidence(config, "vite.config is committed but was not read", NodeFrameworkDetector.DetectorName, EvidenceTiers.ConfigFileOnly));

        var outDir = ReadOutDir(text);
        if (outDir is null)
        {
            if (AnyOutDir.IsMatch(text))
                return DetectedValue<string>.Inconclusive(
                    $"'{config}' computes build.outDir, and DeployAI reads only a literal value",
                    new Evidence(config, "build.outDir is set by an expression", NodeFrameworkDetector.DetectorName, EvidenceTiers.ExplicitConfig));

            return DetectedValue<string>.Defaulted(defaultOutput,
                $"'{config}' sets no build.outDir, so Vite builds to its default dist",
                new Evidence(config, "vite.config sets no build.outDir", NodeFrameworkDetector.DetectorName, EvidenceTiers.ConfigFileOnly));
        }

        var evidence = new Evidence(config, $"build.outDir is '{outDir}'", NodeFrameworkDetector.DetectorName, EvidenceTiers.ExplicitConfig);
        var resolved = AppRootPath.Resolve(appRoot, outDir);
        return resolved is null
            ? DetectedValue<string>.Inconclusive(
                $"build.outDir '{outDir}' in '{config}' points outside the repository", evidence)
            : DetectedValue<string>.Detected(resolved, 0.95, evidence);
    }
}
