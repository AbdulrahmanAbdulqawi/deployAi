using DeployAI.Core.Deployments;
using DeployAI.Core.Deployments.Generation;
using DeployAI.Core.Detection;
using DeployAI.Infrastructure.Detection;

namespace DeployAI.Api.Services.Detection;

/// <summary>One deploy-log line of the preflight report, and what it does to the deploy (owner decision D-I).</summary>
/// <param name="Line">The line as the deploy log shows it.</param>
/// <param name="Message">The finding itself, without the line's prefix, for the line that stops or overrides the deploy.</param>
/// <param name="Severity">Whether the deploy is certain to fail on it.</param>
internal sealed record PreflightReportLine(string Line, string Message, PreflightSeverity Severity);

/// <summary>
/// The deploy-log lines detection owes the user before the provider builds (plan item 1.26): the
/// static preflight's findings, one notice per choice of theirs the repository changed under
/// (DD-5's deploy-time half), and, for a server, what is wrong with its committed migration chain
/// (plan item 2.9). Pure.
/// </summary>
/// <remarks>
/// <para>
/// Advisory unless certain (owner decision D-I, plan item 4.33): a finding the deploy is certain to fail
/// on stops it before the provider builds, unless the user chose "Deploy anyway"; every other line is
/// logged and the deploy goes on. All are things DeployAt knew before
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
    public static IReadOnlyList<string> Lines(TargetDetection detection, DeployTargetConfig config) =>
        Findings(detection, config).Select(f => f.Line).ToList();

    /// <summary>
    /// <see cref="Lines"/>, each with whether the deploy is certain to fail on it (owner decision D-I).
    /// A changed-choice notice and every could-not-check are warnings: neither says the build will fail.
    /// </summary>
    public static IReadOnlyList<PreflightReportLine> Findings(TargetDetection detection, DeployTargetConfig config)
    {
        ArgumentNullException.ThrowIfNull(detection);
        ArgumentNullException.ThrowIfNull(config);

        // No unit: the reason was already logged by the step that tried to bind one.
        if (detection.Unit is not { } unit)
            return [];

        var lines = new List<PreflightReportLine>();
        lines.AddRange(ChangedChoiceNotices(detection.Result, unit).Select(Warning));

        if (detection.Snapshot is null)
        {
            lines.Add(Warning($"Preflight could not check the build: {detection.Reason ?? "the repository could not be read at this commit"}."));
            return lines;
        }

        var (context, dockerfile) = EffectiveBuild(config);
        foreach (var finding in StaticPreflight.Check(detection.Snapshot, unit, context, dockerfile))
        {
            lines.Add(finding.Outcome == PreflightOutcome.Missing
                ? new($"Preflight: {finding.Message}", finding.Message, finding.Severity)
                : Warning($"Preflight could not check {finding.Path}: {finding.Message}."));
        }

        // Plan item 2.9: a server's committed migration chain, read off the same snapshot. A clean
        // chain adds nothing; "migrations fine" on every deploy of a healthy app is noise.
        if (unit.Role == UnitRole.Server)
        {
            foreach (var finding in MigrationChainCheck.Check(detection.Snapshot, unit))
            {
                lines.Add(finding.Outcome == PreflightOutcome.Missing
                    ? new($"Migration check: {finding.Message}", finding.Message, finding.Severity)
                    : Warning($"Migration check could not check {finding.Path}: {finding.Message}."));
            }
        }

        return lines;
    }

    /// <summary>
    /// The deploy-log line that says the deploy was stopped before building (owner decision D-I): what
    /// makes it certain to fail, that nothing was built, and the way past it.
    /// </summary>
    public static string BlockedLine(IReadOnlyList<PreflightReportLine> certain) =>
        $"{ReleaseLogMarkers.PreflightBlockedPrefix} this update is certain to fail, so DeployAt did not start it: "
        + Reasons(certain)
        + " Nothing was built, and whatever is running now keeps running. Fix this in your repository and publish again, "
        + "or choose Deploy anyway to build it regardless.";

    /// <summary>The deploy-log line that says the user chose to build past a certain-failure finding.</summary>
    public static string OverriddenLine(IReadOnlyList<PreflightReportLine> certain) =>
        $"{ReleaseLogMarkers.DeployAnywayPrefix} you chose to deploy this update even though DeployAt found it is certain to fail: "
        + Reasons(certain);

    /// <summary>The findings' messages as sentences: the first continues the line's colon, the rest start their own.</summary>
    private static string Reasons(IReadOnlyList<PreflightReportLine> certain) =>
        string.Join(" ", certain.Select((c, i) => Sentence(c.Message, capitalise: i > 0)));

    private static string Sentence(string message, bool capitalise)
    {
        var trimmed = message.Trim();
        if (trimmed.Length == 0)
            return trimmed;
        if (capitalise)
            trimmed = char.ToUpperInvariant(trimmed[0]) + trimmed[1..];
        return trimmed.EndsWith('.') ? trimmed : trimmed + ".";
    }

    private static PreflightReportLine Warning(string line) => new(line, line, PreflightSeverity.Warning);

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
