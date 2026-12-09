using DeployAI.Core.Deployments;
using DeployAI.Core.Deployments.Generation;
using DeployAI.Core.Detection;
using DeployAI.Core.Providers;
using DeployAI.Providers.Coolify;

namespace DeployAI.Api.Services.Detection;

/// <summary>
/// What the Coolify config sync before a deploy sends, built from the unit detection bound to the
/// target at the commit being built (doc 14 plan item 1.22). Paths are in Coolify's form: a leading
/// <c>/</c>, <c>/</c> for the repository root, and <see cref="DockerfileLocation"/> and
/// <see cref="PublishDirectory"/> read relative to <see cref="BaseDirectory"/>.
/// </summary>
/// <remarks>
/// <para>
/// Before this, the sync was built from the stored target alone, so a user's Dockerfile at
/// <c>apps/api/Dockerfile</c> whose COPY lines need <c>packages/shared</c> was still built with
/// <c>base_directory</c> set to the configured <c>apps/api</c> -- a context that does not hold
/// <c>packages/</c> -- and failed on a path the build could not see (D8/D12 in
/// <c>docs/research/deployat-current-detection.md</c>). Detection already knew the context it needs.
/// </para>
/// <para>
/// Per deploy, never stored on the target (DD-7): the next deploy decides again from what its commit holds.
/// </para>
/// </remarks>
/// <param name="BuildPack">Coolify's build pack: <c>dockerfile</c>, <c>static</c> or <c>nixpacks</c>.</param>
/// <param name="BaseDirectory">Coolify's <c>base_directory</c>.</param>
/// <param name="DockerfileLocation">Coolify's <c>dockerfile_location</c>, for a Dockerfile build.</param>
/// <param name="PublishDirectory">Coolify's <c>publish_directory</c>, for a static build.</param>
/// <param name="InstallCommand">The unit's install command, only where the target has none.</param>
/// <param name="BuildCommand">The unit's build command, only where the target has none.</param>
/// <param name="StartCommand">
/// The unit's start command, only where the target has none; for a Nixpacks build with a settled release
/// command, the effective start wrapped to run that release first (plan item 2.5), for this deploy only.
/// </param>
/// <param name="ExposedPort">The unit's port, only where the target has none recorded.</param>
/// <param name="LogLine">The deploy-log line naming what is built, from where, and why.</param>
public sealed record CoolifyUnitBuild(
    string BuildPack,
    string BaseDirectory,
    string? DockerfileLocation,
    string? PublishDirectory,
    string? InstallCommand,
    string? BuildCommand,
    string? StartCommand,
    string? ExposedPort,
    string LogLine)
{
    /// <summary>
    /// The confidence <c>BuildContextResolver</c> gives a build context it read completely; below it,
    /// something that decides the context could not be read, and the sync does not move the build on it.
    /// Same threshold as the orchestrator's bound .NET path.
    /// </summary>
    internal const double FullyReadBuildContextConfidence = 0.9;

    private const string Dockerfile = CoolifyBuildPackValues.Dockerfile;
    private const string Static = CoolifyBuildPackValues.Static;
    private const string Nixpacks = CoolifyBuildPackValues.Nixpacks;

    /// <summary>
    /// The build the sync should send for <paramref name="unit"/>, or <c>null</c> when the sync should
    /// send what the target records, with <paramref name="why"/> saying why.
    /// </summary>
    /// <param name="unit">The unit detection bound to the target.</param>
    /// <param name="config">The target's stored config.</param>
    /// <param name="why">Why no build was produced; <c>null</c> when one was.</param>
    /// <param name="commitSha">The commit detection read, for the log line.</param>
    public static CoolifyUnitBuild? From(DeployableUnit unit, DeployTargetConfig config, out string? why, string? commitSha = null)
    {
        ArgumentNullException.ThrowIfNull(unit);
        ArgumentNullException.ThrowIfNull(config);

        if (config.IsComposeTarget)
        {
            why = "a compose application builds from its compose file";
            return null;
        }

        // What 1.16/1.17/0.6's provisioners recorded this deploy: they consumed the unit already, and
        // their answer is the one Coolify must build.
        if (!string.IsNullOrWhiteSpace(config.BuildContextDirectory) && !string.IsNullOrWhiteSpace(config.DockerfilePath))
        {
            why = "DeployAt's own Dockerfile build is recorded on the target";
            return null;
        }

        var builder = unit.Build.Builder;
        if (!IsSettled(builder))
        {
            why = builder.Reason ?? $"detection could not decide how {DisplayDirectory(unit.AppRoot)} is built";
            return null;
        }

        var suffix = string.IsNullOrWhiteSpace(commitSha) ? string.Empty : $" (detected at {ShortSha(commitSha)})";
        return builder.Value switch
        {
            Builder.UserDockerfile => FromUserDockerfile(unit, config, suffix, out why),
            Builder.Static => FromStatic(unit, config, suffix, out why),
            Builder.Nixpacks => FromNixpacks(unit, config, suffix, out why),
            // OwnedDockerfile reaches here only when the provisioner declined or failed and recorded
            // nothing; the sync has no Dockerfile to point at. Railpack is not a pack the sync sends.
            _ => Decline($"the sync does not build {builder.Value} from detection alone", out why),
        };
    }

    private static CoolifyUnitBuild? FromUserDockerfile(DeployableUnit unit, DeployTargetConfig config, string suffix, out string? why)
    {
        var context = unit.Build.BuildContext;
        var contextSettled = context.Status == DetectionStatus.UserSet ||
                             (context.Status == DetectionStatus.Detected && context.Confidence >= FullyReadBuildContextConfidence);
        if (!contextSettled || RepositoryPath.Normalize(context.Value) is not { } contextPath)
        {
            return Decline(context.Reason ?? $"the build context of {DisplayDirectory(unit.AppRoot)} is not settled", out why);
        }

        var dockerfile = unit.Build.DockerfilePath;
        if (!IsSettled(dockerfile) || RepositoryPath.Normalize(dockerfile.Value) is not { Length: > 0 } dockerfilePath)
        {
            return Decline(dockerfile.Reason ?? "detection did not settle which Dockerfile to build", out why);
        }

        // Coolify reads dockerfile_location below base_directory, as 1.16 sends /src/Api/Dockerfile
        // under base /.
        if (RepositoryPath.RelativeTo(dockerfilePath, contextPath) is not { } relative)
        {
            return Decline($"{dockerfilePath} is outside its build context {DisplayDirectory(contextPath)}", out why);
        }

        var port = string.IsNullOrWhiteSpace(config.ExposedPort) && IsSettled(unit.Run.Port)
            ? unit.Run.Port.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : null;

        var because = context.Status == DetectionStatus.UserSet ? "you chose it" : Because(context);
        var line = $"Coolify builds {dockerfilePath} from {DisplayDirectory(contextPath)}, because {because}{suffix}."
                   + NotTheConfiguredFolder(config, contextPath);

        // Plan item 2.5: the image's own entrypoint is the only place a release step can run before
        // a user's Dockerfile build starts; DeployAt does not rewrite a Dockerfile it did not write.
        if (SettledRelease(unit) is { } release)
        {
            line += $" Your Dockerfile builds this app, so DeployAt cannot run {release.Value} before it starts;"
                    + " run it in your image's entrypoint.";
        }

        why = null;
        return new CoolifyUnitBuild(
            Dockerfile, ToCoolify(contextPath), "/" + relative, null, null, null, null, port, line);
    }

    private static CoolifyUnitBuild? FromStatic(DeployableUnit unit, DeployTargetConfig config, string suffix, out string? why)
    {
        // Coolify's static pack copies the tree into nginx unbuilt; a build command on the target is a
        // build that would never run.
        if (!string.IsNullOrWhiteSpace(config.BuildCommand))
        {
            return Decline("the target has a build command, which Coolify's static pack would not run", out why);
        }

        if (RepositoryPath.Normalize(unit.AppRoot) is not { } appRoot)
        {
            return Decline($"{unit.AppRoot} is not a repository path", out why);
        }

        var publish = "/";
        var output = unit.Build.OutputDirectory;
        if (IsSettled(output))
        {
            if (RepositoryPath.RelativeTo(output.Value, appRoot) is not { } relative)
            {
                return Decline($"its output {output.Value} is outside {DisplayDirectory(appRoot)}", out why);
            }

            publish = "/" + relative;
        }

        var line = $"Coolify serves {DisplayDirectory(appRoot)} as static files{suffix}." + NotTheConfiguredFolder(config, appRoot);
        why = null;
        return new CoolifyUnitBuild(Static, ToCoolify(appRoot), null, publish, null, null, null, null, line);
    }

    private static CoolifyUnitBuild? FromNixpacks(DeployableUnit unit, DeployTargetConfig config, string suffix, out string? why)
    {
        var working = unit.Build.WorkingDirectory;
        var baseDirectory = IsSettled(working) ? RepositoryPath.Normalize(working.Value) : RepositoryPath.Normalize(unit.AppRoot);
        if (baseDirectory is null)
        {
            return Decline($"{unit.AppRoot} is not a repository path", out why);
        }

        // The target's own values win, as in 1.17: they are what the user saw and could change.
        string? FromUnit(DetectedValue<string> value, string? configured) =>
            string.IsNullOrWhiteSpace(configured) && IsSettled(value) && !string.IsNullOrWhiteSpace(value.Value)
                ? value.Value
                : null;

        var line = $"Coolify builds {DisplayDirectory(RepositoryPath.Normalize(unit.AppRoot) ?? unit.AppRoot)} with Nixpacks "
                   + $"from {DisplayDirectory(baseDirectory)}{suffix}." + NotTheConfiguredFolder(config, baseDirectory);
        var startCommand = FromUnit(unit.Run.StartCommand, config.StartCommand);

        var (wrapped, sentence) = NixpacksReleaseStart(unit, config);
        startCommand = wrapped ?? startCommand;
        line += sentence;

        why = null;
        return new CoolifyUnitBuild(
            Nixpacks,
            ToCoolify(baseDirectory),
            null,
            null,
            FromUnit(unit.Build.InstallCommand, config.InstallCommand),
            FromUnit(unit.Build.BuildCommand, config.BuildCommand),
            startCommand,
            null,
            line);
    }

    /// <summary>
    /// For a Nixpacks build, the start command wrapped to run the unit's settled release command first,
    /// and the deploy-log sentence saying what happened to the release: wrapped, not run for want of a
    /// start command, already run by the start, or not run because Coolify would refuse the quoting.
    /// </summary>
    /// <returns>
    /// The wrapped start, or <c>null</c> when nothing is wrapped; the sentence (with a leading space), or
    /// <c>null</c> when the unit has no settled release command.
    /// </returns>
    /// <remarks>
    /// Shared by <see cref="FromNixpacks"/> and, since plan item 2.19, by the orchestrator for a unit whose
    /// Nixpacks builder is only Defaulted but which the config sync still sends to Nixpacks.
    /// </remarks>
    internal static (string? StartCommand, string? LogSentence) NixpacksReleaseStart(DeployableUnit unit, DeployTargetConfig config)
    {
        ArgumentNullException.ThrowIfNull(unit);
        ArgumentNullException.ThrowIfNull(config);

        // Plan item 2.5 (DD-10): Coolify's pre_deployment_command runs in the OLD container, so a
        // repository's release command (a Procfile's release:, prisma migrate deploy) never ran
        // against the code being deployed. The start command is the only hook a Nixpacks build gives
        // DeployAt, so the migration becomes the first thing the new container does. The wrapped
        // command goes out for this deploy only and is never written back to the target (DD-7); the
        // configured start, when there is one, is what gets wrapped.
        if (SettledRelease(unit) is not { } release)
        {
            return (null, null);
        }

        var effectiveStart = !string.IsNullOrWhiteSpace(config.StartCommand)
            ? config.StartCommand
            : IsSettled(unit.Run.StartCommand) && !string.IsNullOrWhiteSpace(unit.Run.StartCommand.Value)
                ? unit.Run.StartCommand.Value
                : null;

        if (effectiveStart is null)
        {
            return (null, $" The release command {release.Value} is not run: DeployAt knows no start command to run it before."
                          + " Set a start command for this app to have it run on every deploy.");
        }

        if (ReleaseCommandWrapper.AlreadyRuns(effectiveStart, release.Value!))
        {
            // Found it already wired: say so, so it never reads like "no release command found".
            return (null, $" Your start command already runs {release.Value}, so DeployAt leaves it as it is.");
        }

        if (ReleaseCommandWrapper.Wrap(release.Value!, effectiveStart) is var wrapped
            && CoolifyCommandRules.IsAccepted(wrapped))
        {
            return (wrapped, $" Before the new version starts it runs {release.Value} ({ReleaseBecause(release)});"
                             + " if that fails, the new version does not start.");
        }

        // A single quote in either command can only be carried into the wrapper's quoted string as
        // '\'', and Coolify's API refuses any backslash in start_command (422). Sending it would turn a
        // start command Coolify accepted into one that fails every deploy, so the start goes out
        // unwrapped and the log says why the release did not run.
        return (null, $" The release command {release.Value} is not run: running it before the start command"
                      + " needs quoting Coolify does not accept in a start command (a single quote in either command,"
                      + " or a command too long). Run it at the start of your own start command to have it run on every deploy.");
    }

    /// <summary>The unit's release command when detection or the user settled one; otherwise <c>null</c>.</summary>
    internal static DetectedValue<string>? SettledRelease(DeployableUnit unit) =>
        unit.Run.ReleaseCommand is { } release && IsSettled(release) && !string.IsNullOrWhiteSpace(release.Value)
            ? release
            : null;

    /// <summary>Why the release command is what it is, for a deploy-log line: its evidence, or that the user chose it.</summary>
    internal static string ReleaseBecause(DetectedValue<string> release) =>
        release.Status == DetectionStatus.UserSet ? "you chose it" : Because(release);

    private static bool IsSettled<T>(DetectedValue<T> value) =>
        value.Status is DetectionStatus.Detected or DetectionStatus.UserSet;

    private static CoolifyUnitBuild? Decline(string reason, out string? why)
    {
        why = reason;
        return null;
    }

    private static string Because(DetectedValue<string> context)
    {
        var facts = (context.Evidence ?? [])
            .Select(e => e.Fact)
            .Where(f => !string.IsNullOrWhiteSpace(f))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        return facts.Count > 0 ? string.Join("; ", facts) : "detection found everything it needs there";
    }

    private static string NotTheConfiguredFolder(DeployTargetConfig config, string chosen)
    {
        var configured = RepositoryPath.Normalize(config.RootDirectory) ?? string.Empty;
        return string.Equals(configured, chosen, StringComparison.Ordinal)
            ? string.Empty
            : $" The configured folder {DisplayDirectory(configured)} was not used for this build.";
    }

    private static string ToCoolify(string repositoryPath) => "/" + repositoryPath;

    private static string DisplayDirectory(string directory) =>
        string.IsNullOrEmpty(directory) ? "the repository root" : directory;

    private static string ShortSha(string commitSha) =>
        commitSha.Length > 7 ? commitSha[..7] : commitSha;
}
