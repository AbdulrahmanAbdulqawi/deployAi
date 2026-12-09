using DeployAI.Core.Deployments;
using DeployAI.Core.Detection;
using DeployAI.Infrastructure.Detection;

namespace DeployAI.Api.Services.Detection;

/// <summary>
/// The deploy-log lines detection owes the user before the provider builds (plan item 1.26): the
/// static preflight's findings, one notice per choice of theirs the repository changed under
/// (DD-5's deploy-time half), and, for a server, what is wrong with its committed migration chain
/// (plan item 2.9). Pure.
/// </summary>
/// <remarks>
/// <para>
/// All are advisory — deploys are not blocked, by choice; blocking is an owner decision — but all are things DeployAt knew before
/// the build started and the user otherwise learned only from the provider's build log, or never.
/// D12's <c>COPY apps/api/package.json</c> from an <c>apps/api</c> context failed minutes into the
/// build; a kept choice the repository moved away from builds the old answer silently.
/// </para>
/// <para>
/// The preflight checks what the provider will build, not what detection would choose: the context and
/// Dockerfile are read off the config the sync sent, resolved the way Coolify resolves them
/// (<c>base_directory</c> + <c>dockerfile_location</c>).
/// </para>
/// </remarks>
internal static class DeployDetectionReport
{
    /// <summary>The lines to log for <paramref name="detection"/>'s unit built as <paramref name="config"/> describes.</summary>
    /// <param name="detection">The target's detection at the commit being built.</param>
    /// <param name="config">The target's config as the provider will build it.</param>
    public static IReadOnlyList<string> Lines(TargetDetection detection, DeployTargetConfig config)
    {
        ArgumentNullException.ThrowIfNull(detection);
        ArgumentNullException.ThrowIfNull(config);

        // No unit: the reason was already logged by the step that tried to bind one.
        if (detection.Unit is not { } unit)
            return [];

        var lines = new List<string>();
        lines.AddRange(ChangedChoiceNotices(detection.Result, unit));

        if (detection.Snapshot is null)
        {
            lines.Add($"Preflight could not check the build: {detection.Reason ?? "the repository could not be read at this commit"}.");
            return lines;
        }

        var (context, dockerfile) = EffectiveBuild(config);
        foreach (var finding in StaticPreflight.Check(detection.Snapshot, unit, context, dockerfile))
        {
            lines.Add(finding.Outcome == PreflightOutcome.Missing
                ? $"Preflight: {finding.Message}"
                : $"Preflight could not check {finding.Path}: {finding.Message}.");
        }

        // Plan item 2.9: a server's committed migration chain, read off the same snapshot. A clean
        // chain adds nothing; "migrations fine" on every deploy of a healthy app is noise.
        if (unit.Role == UnitRole.Server)
        {
            foreach (var finding in MigrationChainCheck.Check(detection.Snapshot, unit))
            {
                lines.Add(finding.Outcome == PreflightOutcome.Missing
                    ? $"Migration check: {finding.Message}"
                    : $"Migration check could not check {finding.Path}: {finding.Message}.");
            }
        }

        return lines;
    }

    /// <summary>
    /// The context and Dockerfile Coolify builds from <paramref name="config"/>, as repository paths:
    /// the recorded build context for a Dockerfile build, else the root, and the Dockerfile read below
    /// it (Coolify's default <c>/Dockerfile</c> when none is named). The Dockerfile is <c>null</c> when
    /// the build is not a Dockerfile build, by the same rule the provider resolves the build pack.
    /// </summary>
    internal static (string Context, string? Dockerfile) EffectiveBuild(DeployTargetConfig config)
    {
        var isDockerfileBuild = !string.IsNullOrWhiteSpace(config.DockerfilePath) ||
                                string.Equals(config.Framework, "docker", StringComparison.OrdinalIgnoreCase);
        var directory = isDockerfileBuild && !string.IsNullOrWhiteSpace(config.BuildContextDirectory)
            ? config.BuildContextDirectory
            : config.RootDirectory;
        var context = RepositoryPath.Normalize(directory) ?? directory!;
        if (!isDockerfileBuild)
            return (context, null);

        var location = string.IsNullOrWhiteSpace(config.DockerfilePath) ? "Dockerfile" : config.DockerfilePath;
        return (context, RepositoryPath.Combine(context, location) ?? $"{context}/{location}");
    }

    private static IEnumerable<string> ChangedChoiceNotices(DetectionResult? result, DeployableUnit unit)
    {
        if (result is null)
            yield break;

        var unitPath = RepositoryPath.Normalize(unit.AppRoot);
        foreach (var choice in result.OverridesApplied)
        {
            if (!string.Equals(RepositoryPath.Normalize(choice.UnitPath), unitPath, StringComparison.Ordinal))
                continue;
            if (StateOf(unit, choice.Field) is not { Status: DetectionStatus.UserSet, RepositoryChangedSinceChosen: true } state)
                continue;

            var facts = state.Evidence
                .Select(e => e.Fact)
                .Where(f => !string.IsNullOrWhiteSpace(f))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            var what = facts.Count > 0
                ? string.Join("; ", facts)
                : "detection no longer finds what it found when you chose";
            yield return $"You chose {choice.Value} for {FieldLabel(choice.Field)} of {UnitLabel(unitPath)}; "
                         + $"the repository changed since you chose this ({what}). DeployAt kept your choice — check it still fits.";
        }
    }

    private static DetectedFieldState? StateOf(DeployableUnit unit, string field)
    {
        if (field == SpecOverrideFields.ReleaseCommand)
        {
            return unit.Run.ReleaseCommand is { } release
                ? new DetectedFieldState(release.Evidence ?? [], release.Status, release.RepositoryChangedSinceChosen)
                : null;
        }

        try
        {
            return DetectionOverrides.FieldState(unit, field);
        }
        catch (ArgumentException)
        {
            // A field this build of DeployAt does not know: nothing to say about it, and no reason to
            // lose the rest of the report.
            return null;
        }
    }

    private static string FieldLabel(string field) => field switch
    {
        SpecOverrideFields.Framework => "the framework",
        SpecOverrideFields.BuildContext => "the build context",
        SpecOverrideFields.WorkingDirectory => "the working directory",
        SpecOverrideFields.InstallCommand => "the install command",
        SpecOverrideFields.BuildCommand => "the build command",
        SpecOverrideFields.OutputDirectory => "the output directory",
        SpecOverrideFields.DockerfilePath => "the Dockerfile path",
        SpecOverrideFields.StartCommand => "the start command",
        SpecOverrideFields.Port => "the port",
        SpecOverrideFields.HealthPath => "the health check path",
        SpecOverrideFields.ReleaseCommand => "the release command",
        _ => field,
    };

    private static string UnitLabel(string? unitPath) =>
        string.IsNullOrEmpty(unitPath) ? "the app at the repository root" : unitPath;
}
