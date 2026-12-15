using DeployAI.Core.Deployments.Generation;

namespace DeployAI.Api.Services;

/// <summary>
/// Reads, from the output of a release that crashed or stopped right after starting, the settings the app
/// itself said it is missing, and words the deploy-log line that names them.
/// </summary>
/// <remarks>
/// A Go test app that refused to start without ADMIN_EMAIL and ADMIN_PASSWORD (2026-12-15) ended as a plain
/// "Failed", its reason nine lines down the log. Nothing in its code or build was wrong. A release whose own
/// output names what it lacks is therefore reported as needing settings, not as failed. Only names the app
/// printed count: <see cref="MissingConfigurationDetector"/> prefers a missed name to a wrong one.
/// </remarks>
public static class MissingSettingsAfterStart
{
    private static readonly MissingConfigurationDetector Detector = new();

    /// <summary>The setting names <paramref name="output"/> says are missing, in the order it said them.</summary>
    public static IReadOnlyList<string> Names(string? output)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return [];
        }

        var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return Detector.Detect(lines).Select(m => m.Name).ToArray();
    }

    /// <summary>The deploy-log line naming <paramref name="names"/>, for the person who has to set them.</summary>
    public static string Line(IReadOnlyList<string> names)
    {
        var list = names.Count == 1
            ? names[0]
            : string.Join(", ", names.Take(names.Count - 1)) + " and " + names[^1];
        var noun = names.Count == 1 ? "this setting" : "these settings";
        return $"{ReleaseLogMarkers.NeedsSettingsPrefix} the app built and started, then stopped because it is missing {list}. "
            + $"Nothing in the code needs to change: add {noun} in Settings, Environment variables, and publish again.";
    }
}
