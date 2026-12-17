using DeployAI.Api.Services;
using DeployAI.Core.Deployments;
using DeployAI.Core.Deployments.Generation;

namespace DeployAI.Tests.Services;

public class DeploymentFailureAnalyzerTests
{
    [Fact]
    public void Analyze_CoolifyHealthCheckRollback_SaysTheOldVersionIsStillServing()
    {
        // Doc 14 DD-9. With the health check on, a new container that never answers is removed and
        // the old one keeps serving. Read as a generic failure, that is reported as an outage.
        var analyzer = new DeploymentFailureAnalyzer();
        var logs = new[]
        {
            "#12 exporting to image",
            "Rolling update started.",
            "Waiting for healthcheck to pass on the new container.",
            "Healthcheck status: \"unhealthy\"",
            "New container is not healthy, rolling back to the old container.",
            "Deployment failed. Removing the new version of your application."
        };

        var result = analyzer.Analyze("coolify", logs);

        Assert.Contains("never became healthy", result.Summary);
        Assert.Contains("still serving", result.Summary);
        Assert.False(result.CanRequestClaudeFix);
    }

    [Fact]
    public void Analyze_TypeScriptError_ClassifiesAsCodeBuild()
    {
        var analyzer = new DeploymentFailureAnalyzer();
        var logs = new[]
        {
            "Running npm run build",
            "src/app/app.component.ts:12:5 - error TS2304: Cannot find name 'foo'.",
            "Build failed."
        };

        var result = analyzer.Analyze("vercel", logs);

        Assert.Equal(DeploymentFailureCategory.CodeBuild, result.Category);
        Assert.True(result.CanRequestClaudeFix);
        Assert.Contains("src/app/app.component.ts", result.ReferencedFiles);
    }

    [Fact]
    public void Analyze_InfrastructureMessage_DoesNotOfferClaudeFix()
    {
        var analyzer = new DeploymentFailureAnalyzer();
        var logs = new[]
        {
            "This Vercel app is not linked to GitHub. Reconnect the repository in Vercel, then try publishing again."
        };

        var result = analyzer.Analyze("vercel", logs);

        Assert.Equal(DeploymentFailureCategory.Infrastructure, result.Category);
        Assert.False(result.CanRequestClaudeFix);
    }

    [Fact]
    public void Analyze_CSharpError_ClassifiesAsCodeBuild()
    {
        var analyzer = new DeploymentFailureAnalyzer();
        var logs = new[]
        {
            "dotnet build",
            "Program.cs(42,9): error CS1002: ; expected"
        };

        var result = analyzer.Analyze("railway", logs);

        Assert.Equal(DeploymentFailureCategory.CodeBuild, result.Category);
        Assert.True(result.CanRequestClaudeFix);
    }

    [Fact]
    public void Analyze_MultipleTypeScriptErrors_IncludesAllInExcerptAndCountsErrors()
    {
        var analyzer = new DeploymentFailureAnalyzer();
        var logs = new[]
        {
            "Running npm run build",
            "src/app/a.component.ts:1:1 - error TS2304: Cannot find name 'A'.",
            "src/app/b.component.ts:2:3 - error TS2304: Cannot find name 'B'.",
            "src/app/c.component.ts:3:5 - error TS2304: Cannot find name 'C'.",
            "Build failed."
        };

        var result = analyzer.Analyze("vercel", logs);

        Assert.Equal(DeploymentFailureCategory.CodeBuild, result.Category);
        Assert.Equal(4, result.ErrorCount);
        Assert.Contains("4 errors", result.Summary);
        Assert.NotNull(result.ErrorExcerpt);
        Assert.Contains("a.component.ts", result.ErrorExcerpt);
        Assert.Contains("b.component.ts", result.ErrorExcerpt);
        Assert.Contains("c.component.ts", result.ErrorExcerpt);
        Assert.Equal(3, result.ReferencedFiles.Count);
    }

    [Fact]
    public void AnalyzeForFix_IncludesMoreErrorLinesThanStandardAnalyze()
    {
        var analyzer = new DeploymentFailureAnalyzer();
        var logs = Enumerable.Range(1, 150)
            .Select(i => $"src/app/file{i}.ts:1:1 - error TS2304: Cannot find name 'X{i}'.")
            .Concat(["Build failed."])
            .ToArray();

        var standard = analyzer.Analyze("vercel", logs);
        var fix = analyzer.AnalyzeForFix("vercel", logs);

        Assert.NotNull(standard.ErrorExcerpt);
        Assert.NotNull(fix.ErrorExcerpt);
        Assert.Contains("additional error lines omitted", standard.ErrorExcerpt);
        Assert.DoesNotContain("additional error lines omitted", fix.ErrorExcerpt);
        Assert.True(fix.ErrorExcerpt!.Length > standard.ErrorExcerpt!.Length);
    }

    [Fact]
    public void Analyze_AngularEsbuildErrorFormat_ExtractsFilesAndExcerpt()
    {
        var analyzer = new DeploymentFailureAnalyzer();
        var logs = new[]
        {
            "\u2714 Building...",
            "Application bundle generation failed. [20.091 seconds]",
            "\u2718 [ERROR] TS2339: Property 'apiUrl' does not exist on type '{ production: boolean; apiBaseUrl: string; }'. [plugin angular-compiler]",
            "    src/app/core/admin.service.ts:65:34:",
            "      65 \u2502   private apiUrl = `${environment.apiUrl}/admin`;",
            "\u2718 [ERROR] TS2339: Property 'apiUrl' does not exist. [plugin angular-compiler]",
            "    src/app/core/analytics.service.ts:64:34:",
            "Error: Command \"node scripts/write-api-env.mjs && npm run build\" exited with 1"
        };

        var result = analyzer.Analyze("vercel", logs);

        Assert.Equal(DeploymentFailureCategory.CodeBuild, result.Category);
        Assert.True(result.CanRequestClaudeFix);
        Assert.Contains("src/app/core/admin.service.ts", result.ReferencedFiles);
        Assert.Contains("src/app/core/analytics.service.ts", result.ReferencedFiles);
        Assert.NotNull(result.ErrorExcerpt);
        Assert.Contains("TS2339", result.ErrorExcerpt);
        Assert.Contains("admin.service.ts", result.ErrorExcerpt);
    }

    [Fact]
    public void Analyze_VercelMissingSecretReference_OffersClaudeFix()
    {
        var analyzer = new DeploymentFailureAnalyzer();
        var logs = new[]
        {
            "Deploying...",
            "Environment Variable \"API_BASE_URL\" references Secret \"api_base_url\", which does not exist."
        };

        var result = analyzer.Analyze("vercel", logs);

        Assert.True(result.CanRequestClaudeFix);
        Assert.Contains("vercel.json", result.ReferencedFiles);
        Assert.NotNull(result.ErrorExcerpt);
        Assert.Contains("references Secret", result.ErrorExcerpt);
    }

    [Fact]
    public void Analyze_VercelInvalidHeaderSourcePattern_OffersClaudeFix()
    {
        var analyzer = new DeploymentFailureAnalyzer();
        var logs = new[]
        {
            "Deploying...",
            "Header at index 1 has invalid `source` pattern \"/(.*\\.(js|css|woff|woff2|ttf|eot|svg|png|jpg|jpeg|gif|ico|webp))\"."
        };

        var result = analyzer.Analyze("vercel", logs);

        Assert.Equal(DeploymentFailureCategory.CodeBuild, result.Category);
        Assert.True(result.CanRequestClaudeFix);
        Assert.Contains("vercel.json", result.ReferencedFiles);
        Assert.NotNull(result.ErrorExcerpt);
        Assert.Contains("invalid headers source pattern", result.Summary);
        Assert.Contains("invalid `source` pattern", result.ErrorExcerpt);
    }

    [Fact]
    public void Analyze_ExcludesWarningsFromErrorExcerpt()
    {
        var analyzer = new DeploymentFailureAnalyzer();
        var logs = new[]
        {
            "Running dotnet build",
            "src/TicketHub.Server/Program.cs(10,1): warning CS8618: Non-nullable field 'x' must contain a non-null value.",
            "src/TicketHub.Server/Program.cs(12,5): error CS0246: The type or namespace name 'MissingType' could not be found",
            "Build failed."
        };

        var result = analyzer.Analyze("railway", logs);

        Assert.NotNull(result.ErrorExcerpt);
        Assert.Contains("error CS0246", result.ErrorExcerpt);
        Assert.Contains("Build failed", result.ErrorExcerpt);
        Assert.DoesNotContain("warning CS8618", result.ErrorExcerpt);
    }

    [Fact]
    public void Analyze_RailwayDockerfileInvalid_OffersClaudeFix()
    {
        var analyzer = new DeploymentFailureAnalyzer();
        var logs = new[]
        {
            "scheduling build on Metal builder \"builder-jlbdir\"",
            "unpacking archive",
            "dockerfile invalid: flag '--mount=type=cache,target=/root/.cache/uv' is missing an id argument at Line 15",
            "Publishing did not go through on Railway."
        };

        var result = analyzer.Analyze("railway", logs);

        Assert.Equal(DeploymentFailureCategory.CodeBuild, result.Category);
        Assert.True(result.CanRequestClaudeFix);
        Assert.Contains("Dockerfile", result.ReferencedFiles);
        Assert.NotNull(result.ErrorExcerpt);
        Assert.Contains("dockerfile invalid", result.ErrorExcerpt, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Analyze_RailwayOpaqueImageFailure_DoesNotOfferClaudeFix()
    {
        var analyzer = new DeploymentFailureAnalyzer();
        var logs = new[]
        {
            "scheduling build on Metal builder \"builder-peybnn\"",
            "Railway BuildImage: Failed to build an image. Please check the build logs for more details."
        };

        var result = analyzer.Analyze("railway", logs);

        Assert.Equal(DeploymentFailureCategory.Infrastructure, result.Category);
        Assert.False(result.CanRequestClaudeFix);
    }

    [Fact]
    public void IsWarningLine_DetectsCommonWarningFormats()
    {
        Assert.True(DeploymentFailureAnalyzer.IsWarningLine("warning CS8618: field is null"));
        Assert.True(DeploymentFailureAnalyzer.IsWarningLine("src/app.ts:10:1 - warning TS1234: something"));
        Assert.False(DeploymentFailureAnalyzer.IsWarningLine("src/app.ts:10:1 - error TS1234: something"));
    }
}

public class DeploymentFailureAnalyzerEsbuildTests
{
    // Taken verbatim from a Coolify log of a deployment that built and started both containers.
    // "esbuild" used to be a bare marker, so this npm *warning* classified the whole thing as a
    // code failure — every green Angular build reported as broken, because Angular builds with
    // esbuild and therefore names it on success.
    [Fact]
    public void Analyze_NpmWarningAboutEsbuild_IsNotACodeFailure()
    {
        var analyzer = new DeploymentFailureAnalyzer();
        var logs = new[]
        {
            "npm warn allow-scripts esbuild@0.28.1 (postinstall: node install.js)",
            "Application bundle generation complete. [21.610 seconds]",
            "web  Built",
            " api  Built",
            "New container started."
        };

        var result = analyzer.Analyze("coolify", logs);

        Assert.NotEqual(DeploymentFailureCategory.CodeBuild, result.Category);
    }

    [Fact]
    public void Analyze_RealEsbuildError_IsStillACodeFailure()
    {
        var analyzer = new DeploymentFailureAnalyzer();
        var logs = new[]
        {
            "npm warn allow-scripts esbuild@0.28.1 (postinstall: node install.js)",
            "esbuild: error: Could not resolve \"./missing-module\""
        };

        var result = analyzer.Analyze("coolify", logs);

        Assert.Equal(DeploymentFailureCategory.CodeBuild, result.Category);
    }
}

/// <summary>
/// Release failure reasons (plan item 2.1, doc 14 section 2.4). The category says who can fix a
/// failure; the reason says what happened. Every analysis carries one, so the Phase 2 failure
/// statuses never have to re-read the log to find out.
/// </summary>
public class DeploymentFailureAnalyzerReleaseReasonTests
{
    private static readonly string[] HealthCheckRollbackLines =
    [
        "Rolling update started.",
        "Waiting for healthcheck to pass on the new container.",
        "Healthcheck status: \"unhealthy\"",
        "New container is not healthy, rolling back to the old container.",
        "Deployment failed. Removing the new version of your application."
    ];

    [Fact]
    public void Analyze_CoolifyHealthCheckRollback_ReasonIsNeverHealthy_AndTheSummaryIsKept()
    {
        var result = new DeploymentFailureAnalyzer().Analyze("coolify", HealthCheckRollbackLines);

        Assert.Equal(ReleaseFailureReason.NeverHealthy, result.Reason);
        Assert.Equal(DeploymentFailureCategory.Unknown, result.Category);
        Assert.Contains("never became healthy", result.Summary);
        Assert.False(result.CanRequestClaudeFix);
    }

    [Fact]
    public void Analyze_MigrationMarkerBehindTheHealthGate_IsMigrationFailed_AndTheOldVersionIsServing()
    {
        // The generated .NET entrypoint prints the marker and exits; with the health check on,
        // Coolify then reports the new container unhealthy and keeps the old one. The migration is
        // why -- "never healthy" alone would send the user looking at their HTTP handlers.
        var logs = new List<string> { "Applying migration '20261201_AddEvents'.", ReleaseLogMarkers.MigrationFailed };
        logs.AddRange(HealthCheckRollbackLines);

        var result = new DeploymentFailureAnalyzer().Analyze("coolify", logs);

        Assert.Equal(ReleaseFailureReason.MigrationFailed, result.Reason);
        Assert.Contains("database migrations failed, so it never started", result.Summary);
        Assert.Contains("previous version is still serving", result.Summary);
        Assert.False(result.CanRequestClaudeFix);
    }

    [Fact]
    public void Analyze_MigrationMarkerWithoutTheHealthGate_DoesNotClaimTheOldVersionIsServing()
    {
        // Without the gate nothing kept the old container, so saying it is still serving would be
        // a reassurance DeployAt has no grounds for.
        var logs = new[] { "Starting container.", ReleaseLogMarkers.MigrationFailed, "Container exited with code 1." };

        var result = new DeploymentFailureAnalyzer().Analyze("coolify", logs);

        Assert.Equal(ReleaseFailureReason.MigrationFailed, result.Reason);
        Assert.Contains("database migrations failed, so it did not start", result.Summary);
        Assert.DoesNotContain("still serving", result.Summary);
    }

    [Fact]
    public void Analyze_PortMismatchLine_WinsOverNeverHealthy()
    {
        // A container listening on the wrong port never answers its health check, so the rollback
        // line is a symptom; the port line DeployAt wrote names the cause.
        var logs = new List<string> { $"{ReleaseLogMarkers.PortMismatchPrefix} the app listens on 3000 but traffic is sent to 8080." };
        logs.AddRange(HealthCheckRollbackLines);

        var result = new DeploymentFailureAnalyzer().Analyze("coolify", logs);

        Assert.Equal(ReleaseFailureReason.PortMismatch, result.Reason);
        Assert.Equal(DeploymentFailureCategory.Unknown, result.Category);
        Assert.False(result.CanRequestClaudeFix);
    }

    // Plan item 4.33: a deploy DeployAt stopped before building is preflight_blocked, which is what the
    // dashboard offers "Deploy anyway" for, and never a Claude code fix.
    [Fact]
    public void Analyze_PreflightBlockedLine_IsPreflightBlocked_WithTheLineAsItsExcerpt()
    {
        var blocked = $"{ReleaseLogMarkers.PreflightBlockedPrefix} this update is certain to fail, so DeployAt did not start it: two migrations share the id 1.";
        var logs = new[] { "Migration check: two migrations share the id 1.", "error CS0101: duplicate", blocked };

        var result = new DeploymentFailureAnalyzer().Analyze("coolify", logs);

        Assert.Equal(ReleaseFailureReason.PreflightBlocked, result.Reason);
        Assert.Equal(blocked, result.ErrorExcerpt?.Trim());
        Assert.False(result.CanRequestClaudeFix);
    }

    [Fact]
    public void Analyze_PortMismatchLine_WinsOverAMigrationMarker()
    {
        var logs = new[]
        {
            ReleaseLogMarkers.MigrationFailed,
            $"{ReleaseLogMarkers.PortMismatchPrefix} the app listens on 3000 but traffic is sent to 8080."
        };

        var result = new DeploymentFailureAnalyzer().Analyze("coolify", logs);

        Assert.Equal(ReleaseFailureReason.PortMismatch, result.Reason);
    }

    [Theory]
    [InlineData("State.OOMKilled: true")]
    [InlineData("Container exited with code 137")]
    [InlineData("process finished with exit code 137")]
    [InlineData("FATAL ERROR: Reached heap limit Allocation failed - JavaScript heap out of memory")]
    [InlineData("Killed")]
    public void Analyze_OutOfMemory_IsOomKilled_AndNamesMemory(string line)
    {
        var logs = new[] { "Running npm run build", line };

        var result = new DeploymentFailureAnalyzer().Analyze("coolify", logs);

        Assert.Equal(ReleaseFailureReason.OomKilled, result.Reason);
        Assert.Equal(DeploymentFailureCategory.Infrastructure, result.Category);
        Assert.Contains("memory", result.Summary, StringComparison.OrdinalIgnoreCase);
        Assert.False(result.CanRequestClaudeFix);
    }

    [Fact]
    public void Analyze_KilledInsideASentence_IsNotOutOfMemory()
    {
        // Only a bare "Killed" line is the kernel's OOM signature; the word inside a sentence is not.
        var logs = new[] { "Killed 3 stale worker processes before starting." };

        var result = new DeploymentFailureAnalyzer().Analyze("coolify", logs);

        Assert.NotNull(result.Reason);
        Assert.NotEqual(ReleaseFailureReason.OomKilled, result.Reason);
    }

    // Plan item 2.18: BuildKit prefixes every line of a RUN step with its step number and elapsed
    // seconds, so the kernel's bare "Killed" arrives as "#12 45.31 Killed" when a small server runs out
    // of memory mid-build -- and fell through to a build failure the user was told to fix in code.
    [Theory]
    [InlineData("#12 45.31 Killed")]
    [InlineData("#7 Killed")]
    [InlineData("#12 45.31 Killed   ")]
    public void Analyze_BuildKitStepKilledLine_IsOomKilled(string line)
    {
        var logs = new[] { "#12 [build 5/7] RUN npm run build", line };

        var result = new DeploymentFailureAnalyzer().Analyze("coolify", logs);

        Assert.Equal(ReleaseFailureReason.OomKilled, result.Reason);
    }

    [Theory]
    [InlineData("#12 45.31 Process Killed by user")]
    [InlineData("Process Killed by user")]
    [InlineData("#12 45.31 Killed 3 stale workers")]
    public void Analyze_KilledInsideABuildKitSentence_IsNotOutOfMemory(string line)
    {
        var logs = new[] { "#12 [build 5/7] RUN npm run build", line };

        var result = new DeploymentFailureAnalyzer().Analyze("coolify", logs);

        Assert.NotEqual(ReleaseFailureReason.OomKilled, result.Reason);
    }

    // Plan item 2.18: the port rule matched the prefix anywhere in a line, so an app whose own build
    // output echoed "Port mismatch:" (a test name, a lint message) was told its port was wrong.
    [Fact]
    public void Analyze_PortMismatchPrefixMidLine_IsNotAPortMismatch()
    {
        var logs = new[]
        {
            $"#12 3.20 PASS test/server.test.ts > reports {ReleaseLogMarkers.PortMismatchPrefix} when PORT differs",
            "src/app.ts:4:1 - error TS2304: Cannot find name 'bar'.",
            "Build failed."
        };

        var result = new DeploymentFailureAnalyzer().Analyze("coolify", logs);

        Assert.NotEqual(ReleaseFailureReason.PortMismatch, result.Reason);
    }

    [Fact]
    public void Analyze_PortMismatchPrefixAtLineStart_AfterWhitespace_IsAPortMismatch()
    {
        var logs = new[] { $"   {ReleaseLogMarkers.PortMismatchPrefix} the app listens on 3000 but traffic is sent to 8080." };

        var result = new DeploymentFailureAnalyzer().Analyze("coolify", logs);

        Assert.Equal(ReleaseFailureReason.PortMismatch, result.Reason);
    }

    [Fact]
    public void Analyze_TypeScriptError_ReasonIsCodeBuild_AndTheFixFlowStaysAvailable()
    {
        var logs = new[]
        {
            "Running npm run build",
            "src/app/app.component.ts:12:5 - error TS2304: Cannot find name 'foo'.",
            "Build failed."
        };

        var result = new DeploymentFailureAnalyzer().Analyze("coolify", logs);

        Assert.Equal(ReleaseFailureReason.CodeBuild, result.Reason);
        Assert.Equal(DeploymentFailureCategory.CodeBuild, result.Category);
        Assert.True(result.CanRequestClaudeFix);
    }

    [Fact]
    public void Analyze_FailedToSolveAlone_IsImageBuild_WithTheCategoryUnchanged()
    {
        var logs = new[]
        {
            "#8 [build 3/6] RUN apt-get install -y nonexistent-package",
            "ERROR: failed to solve: process \"/bin/sh -c apt-get install -y nonexistent-package\" did not complete successfully"
        };

        var result = new DeploymentFailureAnalyzer().Analyze("coolify", logs);

        Assert.Equal(ReleaseFailureReason.ImageBuild, result.Reason);
        // The category and the fix flow are as before this item: a Dockerfile is in the repository.
        Assert.Equal(DeploymentFailureCategory.CodeBuild, result.Category);
        Assert.True(result.CanRequestClaudeFix);
    }

    [Fact]
    public void Analyze_Unauthorized_IsProviderError()
    {
        var logs = new[] { "Request to provider failed: 401 Unauthorized" };

        var result = new DeploymentFailureAnalyzer().Analyze("vercel", logs);

        Assert.Equal(ReleaseFailureReason.ProviderError, result.Reason);
        Assert.Equal(DeploymentFailureCategory.Infrastructure, result.Category);
        Assert.False(result.CanRequestClaudeFix);
    }

    [Fact]
    public void Analyze_NoLogs_IsInconclusive()
    {
        var result = new DeploymentFailureAnalyzer().Analyze("coolify", []);

        Assert.Equal(ReleaseFailureReason.Inconclusive, result.Reason);
        Assert.Equal(DeploymentFailureCategory.Unknown, result.Category);
    }

    [Fact]
    public void Analyze_NothingRecognisable_IsInconclusive()
    {
        var result = new DeploymentFailureAnalyzer().Analyze("coolify", ["Deployment started.", "Deployment stopped."]);

        Assert.Equal(ReleaseFailureReason.Inconclusive, result.Reason);
    }

    [Theory]
    [InlineData("Something went wrong while publishing")]
    [InlineData("Railway BuildImage: Failed to build an image. Please check the build logs for more details.")]
    [InlineData("Error: Environment Variable \"API\" references Secret \"api\", which does not exist.")]
    [InlineData("Build failed.")]
    [InlineData("dockerfile invalid: unknown instruction")]
    public void Analyze_EveryPathReturnsAReason(string line)
    {
        var analyzer = new DeploymentFailureAnalyzer();

        Assert.NotNull(analyzer.Analyze("coolify", [line]).Reason);
        Assert.NotNull(analyzer.AnalyzeForFix("coolify", [line]).Reason);
    }

    // Plan item 4.35: DeployAt writes these lines when Coolify says the deploy finished but the
    // container state says the new version is not up. EarlyExit and CrashLoop were defined for
    // months with nothing producing them.
    [Fact]
    public void Analyze_CrashLoopLine_IsCrashLoop_AndSaysExitCodesAreNotReported()
    {
        var logs = new[]
        {
            "#12 exporting to image",
            $"{ReleaseLogMarkers.CrashLoopPrefix} the app crashed and restarted 7 times; Coolify stopped it after its restart limit of 10."
        };

        var result = new DeploymentFailureAnalyzer().Analyze("coolify", logs);

        Assert.Equal(ReleaseFailureReason.CrashLoop, result.Reason);
        Assert.False(result.CanRequestClaudeFix);
        Assert.Contains("exit codes", result.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public void Analyze_EarlyExitLine_IsEarlyExit()
    {
        var logs = new[] { $"{ReleaseLogMarkers.EarlyExitPrefix} the app stopped on its own right after Coolify finished the deploy." };

        var result = new DeploymentFailureAnalyzer().Analyze("coolify", logs);

        Assert.Equal(ReleaseFailureReason.EarlyExit, result.Reason);
    }

    // The cause outranks the symptom: a container on the wrong port restarts too, but the port is why.
    [Fact]
    public void Analyze_PortMismatch_WinsOverACrashLoopLine()
    {
        var logs = new[]
        {
            $"{ReleaseLogMarkers.CrashLoopPrefix} the app crashed and restarted 4 times since this deploy started.",
            $"{ReleaseLogMarkers.PortMismatchPrefix} the app listens on port 8000 but DeployAt routes to 3000."
        };

        Assert.Equal(ReleaseFailureReason.PortMismatch, new DeploymentFailureAnalyzer().Analyze("coolify", logs).Reason);
    }

    [Fact]
    public void Analyze_CrashLoopPrefixMidLine_IsNotACrashLoop()
    {
        var logs = new[]
        {
            $"#12 3.20 PASS test/supervisor.test.ts > logs {ReleaseLogMarkers.CrashLoopPrefix} on repeated failure",
            "src/app.ts:4:1 - error TS2304: Cannot find name 'bar'."
        };

        Assert.Equal(ReleaseFailureReason.CodeBuild, new DeploymentFailureAnalyzer().Analyze("coolify", logs).Reason);
    }
}
