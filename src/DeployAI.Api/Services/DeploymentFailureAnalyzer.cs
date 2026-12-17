using System.Text.RegularExpressions;
using DeployAI.Core.Deployments;
using DeployAI.Core.Deployments.Generation;

namespace DeployAI.Api.Services;

/// <summary>Pattern-matches build/deploy log lines against known compiler/build-tool error markers (tsc, Angular, MSBuild, NuGet, etc.) to classify a failure as CodeBuild vs. Infrastructure and extract referenced file paths.</summary>
/// <remarks>
/// Every analysis also carries a <see cref="ReleaseFailureReason"/> (plan item 2.1). The first match
/// wins, in this order: DeployAt's preflight-blocked line (plan item 4.33), DeployAt's port-mismatch
/// line, DeployAt's migration-failed marker, DeployAt's crash-loop and early-exit lines, Coolify's
/// never-healthy line, an out-of-memory signature, a provider/credential failure, a code build error,
/// an image build error, and otherwise <see cref="ReleaseFailureReason.Inconclusive"/>. The order is
/// cause before symptom: a wrong port or a failed migration is *why* the container never became
/// healthy, and reporting the health check would send the user to the wrong place.
/// <see cref="ReleaseFailureReason.EarlyExit"/> and <see cref="ReleaseFailureReason.CrashLoop"/>
/// come only from DeployAt's own lines, written by <see cref="ContainerFailureCheck"/> from Coolify's
/// container state (plan item 4.35): Coolify's own deploy log cannot tell them apart.
/// </remarks>
public sealed class DeploymentFailureAnalyzer : IDeploymentFailureAnalyzer
{
    private const int MaxExcerptChars = 16384;
    private const int MaxExcerptLines = 120;
    private const int MaxFixExcerptChars = 65536;
    private const int MaxFixExcerptLines = 300;
    private const int MaxReferencedFiles = 25;

    private static readonly string[] CodeBuildMarkers =
    [
        "error TS",
        "error NG",
        "error CS",
        "error MSB",
        "error NU",
        "BUILD FAILED",
        "Failed to compile",
        "Module not found",
        "Cannot find module",
        "Cannot find package",
        "npm ERR!",
        "npm error",
        "ERR_PNPM",
        "ELIFECYCLE",
        "error during build",
        "Build error occurred",
        "Compilation failed",
        "SyntaxError:",
        "Type error:",
        "Build failed",
        "Could not resolve",
        "Rollup failed to resolve",
        "Transform failed",
        // Deliberately not a bare "esbuild": Angular builds *with* esbuild, so it names itself
        // in the log of every successful build. Matching the tool's name rather than an error
        // from it classified every green Angular deployment as a code failure.
        "esbuild: error",
        "[esbuild] Error",
        "Command failed with exit code",
        "command not found",
        "exited with 1",
        "[ERROR]",
        "\u2718",
        "Application bundle generation failed"
    ];

    // A process killed by the kernel for memory: Docker's state flag, the 128+SIGKILL exit status,
    // and Node's own message when its heap limit is hit mid-build. "Killed" counts only as a line on
    // its own -- that is what a shell prints for a SIGKILLed child; inside a sentence it is just a word.
    private static readonly string[] OutOfMemoryMarkers =
    [
        "OOMKilled",
        "JavaScript heap out of memory"
    ];

    private static readonly Regex OutOfMemoryExitCodeRegex = new(
        @"\bexit(?:ed with)? code 137\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>
    /// The kernel's bare "Killed" as BuildKit prints it inside a RUN step: prefixed with the step
    /// number and, usually, the seconds elapsed (<c>#12 45.31 Killed</c>). A small server running out
    /// of memory mid-build printed exactly this, and the unanchored bare-line check missed it, so the
    /// failure was classified as anything but memory. Anchored at both ends so a sentence that merely
    /// contains "Killed" still is not one. Exit code 137 alone stays ambiguous (a <c>docker stop</c>
    /// sends SIGKILL too) and is still read as memory; that is recorded as open, not settled here.
    /// </summary>
    private static readonly Regex BuildKitKilledLineRegex = new(
        @"^#\d+\s+(\d+(\.\d+)?\s+)?Killed\s*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly string[] DockerBuildMarkers =
    [
        "dockerfile invalid",
        "invalid dockerfile",
        "failed to solve",
        "error building docker",
        "docker build failed"
    ];

    private static readonly string[] HardInfrastructureMarkers =
    [
        "not linked to GitHub",
        "Reconnect it in settings",
        "Cross-provider environment sync",
        "rate limit",
        "unauthorized",
        "gitHub_auth",
        "provider_token_invalid",
        "invalid_credential",
        // Railway opaque builder/image failures with no actionable compiler output.
        "Failed to build an image",
        "Please check the build logs for more details"
    ];

    private static readonly string[] GenericFailureMarkers =
    [
        "Something went wrong while publishing",
        "Publishing did not go through",
        "Waiting for activity from Vercel"
    ];

    // Vercel/config failures that carry no compiler output but are typically fixable by editing
    // repository config (usually vercel.json), e.g. an env var pointing at a Secret that was
    // never created, or an invalid vercel.json schema. These must be matched explicitly because
    // none of them contain a build-error marker or a compiler diagnostic line.
    private static readonly string[] FixableConfigMarkers =
    [
        "references Secret",
        "references a secret",
        "Invalid vercel.json",
        "should NOT have additional property",
        "Function Runtimes must have a valid version",
        "cannot be used in conjunction with",
        "has invalid `source` pattern",
        "Header at index"
    ];

    private static readonly Regex TypeScriptPathRegex = new(
        @"(?<path>[^\s:(]+?\.(?:ts|tsx|js|jsx|mjs|cjs)):(?<line>\d+)(?::\d+)?",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex CSharpPathRegex = new(
        @"(?<path>[^\s(]+?\.cs)\((?<line>\d+)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex WarningLineRegex = new(
        @"(^\s*warning[\s\[]|: warning |warning CS|warning TS|warning NG|warning MSB|warning NU|\bnpm warn\b|\bWARN(?:ING)?:|\[WARNING\]|\bWarning\b.*\bCS\d+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // Matches both the classic tsc format ("... - error TS2304: ...") and the esbuild/Angular
    // diagnostic format ("\u2718 [ERROR] TS2339: ..."), where "error" is bracketed and the code is
    // not contiguous with the word "error".
    private static readonly Regex ErrorLineRegex = new(
        @"(\berror TS|\berror NG|\berror CS|\berror MSB|\berror NU|: error |\(error |\[ERROR\]|\u2718|\bTS\d{3,}\b|\bNG\d{2,}\b|npm ERR!|npm error|ERR_PNPM|ELIFECYCLE|Failed to compile|Compilation failed|SyntaxError:|Type error:|BUILD FAILED|Module not found|Cannot find module|Cannot find package|Could not resolve|Rollup failed to resolve|Transform failed|Command failed with exit code|command not found|Build error occurred|Build failed|\bFAILED\b)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public DeploymentFailureAnalysis Analyze(string providerName, IReadOnlyList<string> logLines) =>
        AnalyzeInternal(providerName, logLines, MaxExcerptLines, MaxExcerptChars);

    public DeploymentFailureAnalysis AnalyzeForFix(string providerName, IReadOnlyList<string> logLines) =>
        AnalyzeInternal(providerName, logLines, MaxFixExcerptLines, MaxFixExcerptChars);

    private DeploymentFailureAnalysis AnalyzeInternal(
        string providerName,
        IReadOnlyList<string> logLines,
        int maxExcerptLines,
        int maxExcerptChars)
    {
        _ = providerName;
        if (logLines.Count == 0)
        {
            return new DeploymentFailureAnalysis(
                DeploymentFailureCategory.Unknown,
                "No build logs were captured for this deployment.",
                null,
                [],
                false,
                Reason: ReleaseFailureReason.Inconclusive);
        }

        // Owner decision D-I (plan item 4.33): DeployAt stopped this before the provider built anything,
        // so no other line can be the cause; and it is the one failure "Deploy anyway" applies to. Only a
        // whole line DeployAt wrote counts, as for the port line below.
        var blockedLines = logLines
            .Where(line => line.TrimStart().StartsWith(ReleaseLogMarkers.PreflightBlockedPrefix, StringComparison.Ordinal))
            .ToList();
        if (blockedLines.Count > 0)
        {
            return new DeploymentFailureAnalysis(
                DeploymentFailureCategory.Unknown,
                "DeployAt stopped this update before building it, because it is certain to fail. Nothing was "
                + "built, and whatever was running keeps running. Fix what the log names in your repository, or "
                + "choose Deploy anyway to build it regardless.",
                BuildExcerpt(blockedLines, maxExcerptLines, maxExcerptChars),
                [],
                false,
                Reason: ReleaseFailureReason.PreflightBlocked);
        }

        var joined = string.Join('\n', logLines);
        var neverHealthy = joined.Contains(ReleaseLogMarkers.CoolifyNeverHealthy, StringComparison.OrdinalIgnoreCase);

        // DeployAt's own lines come first, because each names the cause of what Coolify reports
        // next: a container on the wrong port, or one whose migrations failed, never answers its
        // health check either, and "never became healthy" would point the user at their handlers.
        // Only a line that starts with the prefix is DeployAt's own: ListeningPortCheck's verdict is
        // written as a whole line. Matched anywhere, an app's own build output that echoed the phrase
        // (a test named after it, a lint message) classified the deploy as a port mismatch.
        var portLines = logLines
            .Where(line => line.TrimStart().StartsWith(ReleaseLogMarkers.PortMismatchPrefix, StringComparison.Ordinal))
            .ToList();
        if (portLines.Count > 0)
        {
            return new DeploymentFailureAnalysis(
                DeploymentFailureCategory.Unknown,
                "The new version did not go live: the port the app listens on is not the port traffic "
                + "is sent to, so nothing could reach it." + (neverHealthy
                    ? " The previous version is still serving."
                    : string.Empty),
                BuildExcerpt(portLines, maxExcerptLines, maxExcerptChars),
                [],
                false,
                Reason: ReleaseFailureReason.PortMismatch);
        }

        var migrationMarkerAt = IndexOfLine(logLines, ReleaseLogMarkers.MigrationFailed);
        if (migrationMarkerAt >= 0)
        {
            // "Still serving" only when Coolify's health gate says it kept the old container. With
            // the gate off, a container that exits on a failed migration has already replaced it.
            var summary = neverHealthy
                ? "The new version did not go live: its database migrations failed, so it never started; "
                  + "the previous version is still serving."
                : "The new version did not go live: its database migrations failed, so it did not start.";
            summary += " The lines just before the release-command message in the log say which migration "
                       + "failed and why.";
            return new DeploymentFailureAnalysis(
                DeploymentFailureCategory.Unknown,
                summary,
                BuildExcerpt(
                    logLines.Take(migrationMarkerAt + 1).TakeLast(maxExcerptLines).ToList(),
                    maxExcerptLines,
                    maxExcerptChars),
                [],
                false,
                Reason: ReleaseFailureReason.MigrationFailed);
        }

        // DeployAt's reading of the container after Coolify called the deploy finished (plan 4.35).
        // After port and migration, which are why a container dies; before the build markers,
        // because a container that ran at all was built, and its build log's noise is not why.
        var crashLines = LinesStartingWith(logLines, ReleaseLogMarkers.CrashLoopPrefix);
        if (crashLines.Count > 0)
        {
            return new DeploymentFailureAnalysis(
                DeploymentFailureCategory.Unknown,
                "The new version did not stay up: it crashed every time it started and was restarted over and over. "
                + "Coolify does not report exit codes or out-of-memory kills, so the app's runtime log is where it says why.",
                BuildExcerpt(crashLines, maxExcerptLines, maxExcerptChars),
                [],
                false,
                Reason: ReleaseFailureReason.CrashLoop);
        }

        var exitLines = LinesStartingWith(logLines, ReleaseLogMarkers.EarlyExitPrefix);
        if (exitLines.Count > 0)
        {
            return new DeploymentFailureAnalysis(
                DeploymentFailureCategory.Unknown,
                "The new version stopped on its own right after it started, so nothing is serving. "
                + "Coolify does not report exit codes or out-of-memory kills, so the app's runtime log is where it says why.",
                BuildExcerpt(exitLines, maxExcerptLines, maxExcerptChars),
                [],
                false,
                Reason: ReleaseFailureReason.EarlyExit);
        }

        // Before every build marker: Coolify reaches its health check only after the image built, so whatever
        // the build log said on the way is not why this failed. Doc 14 DD-9 -- with the check on,
        // a new container that never answers is removed and the old one keeps serving, and read as
        // a generic failure that was reported to the user as their app going down.
        if (neverHealthy)
        {
            var healthLines = logLines
                .Where(line => line.Contains("health", StringComparison.OrdinalIgnoreCase))
                .ToList();
            return new DeploymentFailureAnalysis(
                DeploymentFailureCategory.Unknown,
                "The new version never became healthy: it did not answer its health check in time, so "
                + "it was removed. The previous version is still serving, so nothing went down. Check "
                + "the app's runtime logs for why it did not start or answer.",
                BuildExcerpt(healthLines.Count > 0 ? healthLines : logLines.TakeLast(maxExcerptLines).ToList(),
                    maxExcerptLines, maxExcerptChars),
                [],
                false,
                Reason: ReleaseFailureReason.NeverHealthy);
        }

        // Before the build markers: a build killed for memory dies mid-step, often after printing
        // something that looks like a compiler error, and no edit to the code makes it fit.
        var memoryLines = logLines.Where(IsOutOfMemoryLine).ToList();
        if (memoryLines.Count > 0)
        {
            return new DeploymentFailureAnalysis(
                DeploymentFailureCategory.Infrastructure,
                "The deployment ran out of memory: the process was killed because it used more memory "
                + "than the server allows. A larger server, or a lower memory limit for the build or the "
                + "app, fixes this; the code itself is not the problem.",
                BuildExcerpt(memoryLines, maxExcerptLines, maxExcerptChars),
                [],
                false,
                logLines.Count(IsErrorOrFailureLine),
                ReleaseFailureReason.OomKilled);
        }

        var hardInfrastructureHit = HardInfrastructureMarkers.FirstOrDefault(marker =>
            joined.Contains(marker, StringComparison.OrdinalIgnoreCase));
        var codeHit = CodeBuildMarkers.FirstOrDefault(marker =>
            joined.Contains(marker, StringComparison.OrdinalIgnoreCase));
        var dockerHit = DockerBuildMarkers.FirstOrDefault(marker =>
            joined.Contains(marker, StringComparison.OrdinalIgnoreCase));

        var errorLines = SelectErrorLines(logLines);
        var errorCount = logLines.Count(IsErrorOrFailureLine);
        var referencedFiles = ExtractReferencedFiles(errorLines);

        // Genuine infrastructure/auth problems cannot be resolved by editing repository code.
        if (!string.IsNullOrWhiteSpace(hardInfrastructureHit) && string.IsNullOrWhiteSpace(codeHit))
        {
            var infraExcerpt = BuildExcerpt(
                ResolveInfraExcerptLines(logLines, HardInfrastructureMarkers, errorLines),
                maxExcerptLines,
                maxExcerptChars);
            return new DeploymentFailureAnalysis(
                DeploymentFailureCategory.Infrastructure,
                SummarizeInfrastructure(hardInfrastructureHit),
                infraExcerpt,
                referencedFiles,
                false,
                errorCount,
                ReleaseFailureReason.ProviderError);
        }

        // A recognized build marker OR any concrete error output means Claude can attempt a fix.
        // The error-line fallback covers Vite/esbuild/Rollup/Angular client builds whose exact
        // wording is not in the marker list (e.g. a bare stack trace ending in "FAILED").
        if (!string.IsNullOrWhiteSpace(codeHit) || !string.IsNullOrWhiteSpace(dockerHit) || errorLines.Count > 0)
        {
            var excerpt = BuildExcerpt(
                errorLines.Count > 0 ? errorLines : logLines.TakeLast(maxExcerptLines).ToList(),
                maxExcerptLines,
                maxExcerptChars);
            var fixMarker = codeHit ?? dockerHit ?? "build error";
            var fixFiles = referencedFiles.Count > 0
                ? referencedFiles
                : !string.IsNullOrWhiteSpace(dockerHit)
                    ? (IReadOnlyList<string>)["Dockerfile"]
                    : referencedFiles;
            return new DeploymentFailureAnalysis(
                DeploymentFailureCategory.CodeBuild,
                SummarizeCodeBuild(fixMarker, fixFiles, errorCount),
                excerpt,
                fixFiles,
                !string.IsNullOrWhiteSpace(excerpt),
                errorCount,
                // The image failed to build with nothing from a compiler in the log: the Dockerfile or
                // its base image, not the app's code. Category and fix flow stay as they were -- the
                // Dockerfile is in the repository, so it is still fixable there.
                string.IsNullOrWhiteSpace(codeHit) && !string.IsNullOrWhiteSpace(dockerHit)
                    ? ReleaseFailureReason.ImageBuild
                    : ReleaseFailureReason.CodeBuild);
        }

        // Repo-fixable Vercel/config errors (e.g. an env var referencing a missing Secret). These
        // have no compiler output, so they are matched explicitly and routed to the fix pipeline
        // with a vercel.json hint so the fix agent knows where to look.
        var configHit = FixableConfigMarkers.FirstOrDefault(marker =>
            joined.Contains(marker, StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(configHit))
        {
            var configLines = logLines
                .Where(line => FixableConfigMarkers.Any(marker =>
                    line.Contains(marker, StringComparison.OrdinalIgnoreCase)))
                .ToList();
            var configExcerpt = BuildExcerpt(
                configLines.Count > 0 ? configLines : logLines.TakeLast(maxExcerptLines).ToList(),
                maxExcerptLines,
                maxExcerptChars);
            var configFiles = referencedFiles.Count > 0 ? referencedFiles : ["vercel.json"];
            return new DeploymentFailureAnalysis(
                DeploymentFailureCategory.CodeBuild,
                SummarizeConfiguration(configHit),
                configExcerpt,
                configFiles,
                !string.IsNullOrWhiteSpace(configExcerpt),
                errorCount,
                ReleaseFailureReason.CodeBuild);
        }

        // Only low-signal, generic failure messages were captured — surface the failure but do
        // not offer an automated code fix, since there is no build output to act on.
        var genericHit = GenericFailureMarkers.FirstOrDefault(marker =>
            joined.Contains(marker, StringComparison.OrdinalIgnoreCase));
        var fallbackExcerpt = BuildExcerpt(
            logLines.TakeLast(maxExcerptLines).ToList(),
            maxExcerptLines,
            maxExcerptChars);
        return new DeploymentFailureAnalysis(
            string.IsNullOrWhiteSpace(genericHit)
                ? DeploymentFailureCategory.Unknown
                : DeploymentFailureCategory.Infrastructure,
            string.IsNullOrWhiteSpace(genericHit)
                ? "The deployment failed, but the logs do not show a clear code or build error."
                : SummarizeInfrastructure(genericHit),
            fallbackExcerpt,
            referencedFiles,
            false,
            errorCount,
            ReleaseFailureReason.Inconclusive);
    }

    // A whole-line prefix only, as for the port line: an app's own output that echoes the phrase is not DeployAt's verdict.
    private static List<string> LinesStartingWith(IReadOnlyList<string> logLines, string prefix) =>
        logLines.Where(line => line.TrimStart().StartsWith(prefix, StringComparison.Ordinal)).ToList();

    private static bool IsOutOfMemoryLine(string line) =>
        !string.IsNullOrWhiteSpace(line) &&
        (OutOfMemoryMarkers.Any(marker => line.Contains(marker, StringComparison.OrdinalIgnoreCase)) ||
         OutOfMemoryExitCodeRegex.IsMatch(line) ||
         string.Equals(line.Trim(), "Killed", StringComparison.Ordinal) ||
         BuildKitKilledLineRegex.IsMatch(line.Trim()));

    private static int IndexOfLine(IReadOnlyList<string> logLines, string marker)
    {
        for (var i = 0; i < logLines.Count; i++)
        {
            if (logLines[i].Contains(marker, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return -1;
    }

    internal static bool IsWarningLine(string line) =>
        !string.IsNullOrWhiteSpace(line) && WarningLineRegex.IsMatch(line);

    internal static bool IsErrorOrFailureLine(string line) =>
        !string.IsNullOrWhiteSpace(line) &&
        !IsWarningLine(line) &&
        ErrorLineRegex.IsMatch(line);

    private const int MaxForwardContextLines = 8;

    private static List<string> SelectErrorLines(IReadOnlyList<string> logLines)
    {
        var selected = new List<string>();
        for (var i = 0; i < logLines.Count; i++)
        {
            var line = logLines[i];
            if (!IsErrorOrFailureLine(line))
            {
                continue;
            }

            if (i > 0)
            {
                var previous = logLines[i - 1];
                if (!IsWarningLine(previous) &&
                    !IsErrorOrFailureLine(previous) &&
                    !selected.Contains(previous, StringComparer.Ordinal))
                {
                    selected.Add(previous);
                }
            }

            if (!selected.Contains(line, StringComparer.Ordinal))
            {
                selected.Add(line);
            }

            // The esbuild/Angular diagnostic format puts the file location and code frame on the
            // lines *after* the error header (e.g. "    src/app/foo.ts:65:34:"). Capture those so
            // the excerpt is actionable and referenced-file extraction can see the paths.
            var contextCount = 0;
            for (var j = i + 1; j < logLines.Count && contextCount < MaxForwardContextLines; j++)
            {
                var next = logLines[j];
                if (IsErrorOrFailureLine(next) || !IsDiagnosticContinuationLine(next))
                {
                    break;
                }

                if (!IsWarningLine(next) && !selected.Contains(next, StringComparer.Ordinal))
                {
                    selected.Add(next);
                }

                contextCount++;
            }
        }

        return selected;
    }

    private static bool IsDiagnosticContinuationLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return false;
        }

        // Indented continuation lines (file location and code frame) or a bare "path:line:col".
        return char.IsWhiteSpace(line[0]) ||
               TypeScriptPathRegex.IsMatch(line) ||
               CSharpPathRegex.IsMatch(line);
    }

    private static IReadOnlyList<string> ResolveInfraExcerptLines(
        IReadOnlyList<string> logLines,
        IReadOnlyList<string> markers,
        IReadOnlyList<string> errorLines)
    {
        var infrastructureLines = logLines
            .Where(line => markers.Any(marker =>
                line.Contains(marker, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        if (infrastructureLines.Count > 0)
        {
            return infrastructureLines;
        }

        return errorLines.Count > 0 ? errorLines : logLines.TakeLast(MaxExcerptLines).ToList();
    }

    private static string SummarizeCodeBuild(string marker, IReadOnlyList<string> referencedFiles, int errorCount)
    {
        if (errorCount > 1)
        {
            if (referencedFiles.Count > 1)
            {
                return $"Build failed with {errorCount} errors across {referencedFiles.Count} files ({marker.Trim()}).";
            }

            return $"Build failed with {errorCount} errors ({marker.Trim()}).";
        }

        if (referencedFiles.Count > 0)
        {
            return $"Build failed ({marker.Trim()}) in {referencedFiles[0]}.";
        }

        return $"Build failed with a code error ({marker.Trim()}).";
    }

    private static string SummarizeConfiguration(string marker)
    {
        if (marker.Contains("Secret", StringComparison.OrdinalIgnoreCase))
        {
            return "Deployment failed: an environment variable references a Vercel Secret that does not exist. This is usually fixed by removing the '@secret' reference in vercel.json (use a plain value or a normal Environment Variable).";
        }

        if (marker.Contains("invalid `source` pattern", StringComparison.OrdinalIgnoreCase) ||
            marker.Contains("Header at index", StringComparison.OrdinalIgnoreCase))
        {
            return "Deployment failed: vercel.json has an invalid headers source pattern. Vercel header sources do not support regex alternation like .(js|css|...) — use separate header rules per extension or remove the headers block.";
        }

        return "Deployment failed due to an invalid Vercel configuration (vercel.json).";
    }

    private static string SummarizeInfrastructure(string marker) =>
        marker switch
        {
            var m when m.Contains("GitHub", StringComparison.OrdinalIgnoreCase) =>
                "Deployment failed due to a GitHub or repository link issue.",
            var m when m.Contains("rate limit", StringComparison.OrdinalIgnoreCase) =>
                "Deployment failed because a provider rate limit was hit.",
            var m when m.Contains("credential", StringComparison.OrdinalIgnoreCase) ||
                       m.Contains("unauthorized", StringComparison.OrdinalIgnoreCase) =>
                "Deployment failed due to a hosting connection or permission issue.",
            var m when m.Contains("Failed to build an image", StringComparison.OrdinalIgnoreCase) ||
                       m.Contains("check the build logs", StringComparison.OrdinalIgnoreCase) =>
                "Railway failed to build the container image and did not return actionable build logs. Try Redeploy, or inspect the build in the Railway dashboard.",
            _ => "Deployment failed due to an infrastructure or configuration issue."
        };

    private static IReadOnlyList<string> ExtractReferencedFiles(IReadOnlyList<string> logLines)
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in logLines)
        {
            foreach (Match match in TypeScriptPathRegex.Matches(line))
            {
                var path = NormalizePath(match.Groups["path"].Value);
                if (!string.IsNullOrWhiteSpace(path))
                {
                    paths.Add(path);
                }
            }

            foreach (Match match in CSharpPathRegex.Matches(line))
            {
                var path = NormalizePath(match.Groups["path"].Value);
                if (!string.IsNullOrWhiteSpace(path))
                {
                    paths.Add(path);
                }
            }
        }

        return paths.Take(MaxReferencedFiles).ToArray();
    }

    private static string? BuildExcerpt(
        IReadOnlyList<string> errorLines,
        int maxExcerptLines,
        int maxExcerptChars)
    {
        if (errorLines.Count == 0)
        {
            return null;
        }

        var lines = errorLines.Count > maxExcerptLines
            ? errorLines.Take(maxExcerptLines).ToList()
            : errorLines;

        var excerpt = string.Join(Environment.NewLine, lines).Trim();
        if (errorLines.Count > maxExcerptLines)
        {
            excerpt += Environment.NewLine +
                       $"[... {errorLines.Count - maxExcerptLines} additional error lines omitted from excerpt ...]";
        }

        if (excerpt.Length > maxExcerptChars)
        {
            excerpt = excerpt[..maxExcerptChars] + Environment.NewLine +
                      $"[... excerpt truncated to {maxExcerptChars} characters; {errorLines.Count} error lines total ...]";
        }

        return string.IsNullOrWhiteSpace(excerpt) ? null : excerpt;
    }

    private static string NormalizePath(string path) =>
        path.Replace('\\', '/').Trim().TrimStart('/');
}
