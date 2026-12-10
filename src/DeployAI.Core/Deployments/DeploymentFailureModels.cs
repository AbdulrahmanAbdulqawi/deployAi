using System.Text.Json;
using System.Text.Json.Serialization;

namespace DeployAI.Core.Deployments;

/// <summary>Coarse classification of why a deployment failed - a code/build problem vs. an infra issue Claude can't fix by editing the repo.</summary>
public enum DeploymentFailureCategory
{
    CodeBuild,
    Infrastructure,
    Unknown
}

/// <summary>
/// Why a release did not end up serving, finer than <see cref="DeploymentFailureCategory"/>: the
/// category says who can fix it, the reason says what happened (doc 14 section 2.4).
/// </summary>
/// <remarks>
/// Persisted and sent over the wire as the snake_case strings in <see cref="ReleaseFailureReasonValues"/>.
/// <see cref="EarlyExit"/> and <see cref="CrashLoop"/> come from the provider's container state read
/// after a deploy it called finished (plan item 4.35): Coolify's status and restart count. Nothing in
/// a deploy log distinguishes them, and no exit code is available (Coolify reports none).
/// </remarks>
public enum ReleaseFailureReason
{
    /// <summary>The app's own code did not compile or bundle.</summary>
    CodeBuild,

    /// <summary>The image failed to build for a reason outside the app's code (the Dockerfile, a base image).</summary>
    ImageBuild,

    /// <summary>The release command (database migrations) failed, so the new version did not start.</summary>
    MigrationFailed,

    /// <summary>The new container started but never answered its health check.</summary>
    NeverHealthy,

    /// <summary>The app listens on a port other than the one the proxy routes to.</summary>
    PortMismatch,

    /// <summary>The container or the build ran out of memory and was killed.</summary>
    OomKilled,

    /// <summary>The process exited on its own shortly after starting: Coolify reports the app exited right after a finished deploy.</summary>
    EarlyExit,

    /// <summary>The container keeps crashing and restarting: Coolify's restart limit was reached, or it crashed repeatedly since the deploy.</summary>
    CrashLoop,

    /// <summary>The provider or a connection to it failed: credentials, rate limits, its own builder.</summary>
    ProviderError,

    /// <summary>The logs did not say why; DeployAt cannot tell.</summary>
    Inconclusive,

    /// <summary>
    /// DeployAt stopped the release before building because a preflight finding made it certain to fail,
    /// such as duplicate migration ids (owner decision D-I). Produced from the deploy log's
    /// <c>ReleaseLogMarkers.PreflightBlockedPrefix</c> line (plan item 4.33); the dashboard offers
    /// "Deploy anyway" for it and for nothing else.
    /// </summary>
    PreflightBlocked
}

/// <summary>The persisted and wire form of each <see cref="ReleaseFailureReason"/>.</summary>
public static class ReleaseFailureReasonValues
{
    public const string CodeBuild = "code_build";
    public const string ImageBuild = "image_build";
    public const string MigrationFailed = "migration_failed";
    public const string NeverHealthy = "never_healthy";
    public const string PortMismatch = "port_mismatch";
    public const string OomKilled = "oom_killed";
    public const string EarlyExit = "early_exit";
    public const string CrashLoop = "crash_loop";
    public const string ProviderError = "provider_error";
    public const string Inconclusive = "inconclusive";
    public const string PreflightBlocked = "preflight_blocked";

    /// <summary>The snake_case string for <paramref name="reason"/>; null for null.</summary>
    public static string? ToValue(ReleaseFailureReason? reason) => reason switch
    {
        null => null,
        ReleaseFailureReason.CodeBuild => CodeBuild,
        ReleaseFailureReason.ImageBuild => ImageBuild,
        ReleaseFailureReason.MigrationFailed => MigrationFailed,
        ReleaseFailureReason.NeverHealthy => NeverHealthy,
        ReleaseFailureReason.PortMismatch => PortMismatch,
        ReleaseFailureReason.OomKilled => OomKilled,
        ReleaseFailureReason.EarlyExit => EarlyExit,
        ReleaseFailureReason.CrashLoop => CrashLoop,
        ReleaseFailureReason.ProviderError => ProviderError,
        ReleaseFailureReason.Inconclusive => Inconclusive,
        ReleaseFailureReason.PreflightBlocked => PreflightBlocked,
        _ => null
    };

    /// <summary>The reason a stored string names; null for null, empty or an unknown string, never an exception.</summary>
    /// <remarks>
    /// Lenient on purpose: an analysis is rendered long after it was written, possibly by a newer
    /// DeployAt with a reason this one does not know. That must read as "no reason", not as a
    /// failed page load for a deployment the user is trying to understand.
    /// </remarks>
    public static ReleaseFailureReason? Parse(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        CodeBuild => ReleaseFailureReason.CodeBuild,
        ImageBuild => ReleaseFailureReason.ImageBuild,
        MigrationFailed => ReleaseFailureReason.MigrationFailed,
        NeverHealthy => ReleaseFailureReason.NeverHealthy,
        PortMismatch => ReleaseFailureReason.PortMismatch,
        OomKilled => ReleaseFailureReason.OomKilled,
        EarlyExit => ReleaseFailureReason.EarlyExit,
        CrashLoop => ReleaseFailureReason.CrashLoop,
        ProviderError => ReleaseFailureReason.ProviderError,
        Inconclusive => ReleaseFailureReason.Inconclusive,
        PreflightBlocked => ReleaseFailureReason.PreflightBlocked,
        _ => null
    };
}

/// <summary>Claude's analysis of a failed deployment target, persisted as JSON on the target and surfaced in the UI.</summary>
public sealed record DeploymentFailureAnalysis(
    DeploymentFailureCategory Category,
    string Summary,
    string? ErrorExcerpt,
    IReadOnlyList<string> ReferencedFiles,
    bool CanRequestClaudeFix,
    int ErrorCount = 0,
    ReleaseFailureReason? Reason = null);

/// <summary>The pull request Claude opened with a fix, and which files it committed.</summary>
public sealed record DeploymentFixResult(
    string BranchName,
    int PullRequestNumber,
    string PullRequestUrl,
    IReadOnlyList<string> CommittedFiles);

/// <summary>Serializes/deserializes <see cref="DeploymentFailureAnalysis"/> to/from the JSON stored on a deployment target.</summary>
public static class DeploymentFailureAnalysisJson
{
    /// <summary>Parses a stored analysis JSON blob, returning null for null/empty input.</summary>
    public static DeploymentFailureAnalysis? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        var state = JsonSerializer.Deserialize<DeploymentFailureAnalysisState>(json);
        if (state is null)
        {
            return null;
        }

        var category = state.Category?.ToLowerInvariant() switch
        {
            "code_build" => DeploymentFailureCategory.CodeBuild,
            "infrastructure" => DeploymentFailureCategory.Infrastructure,
            _ => DeploymentFailureCategory.Unknown
        };

        return new DeploymentFailureAnalysis(
            category,
            state.Summary ?? string.Empty,
            state.ErrorExcerpt,
            state.ReferencedFiles ?? [],
            state.CanRequestClaudeFix,
            state.ErrorCount,
            ReleaseFailureReasonValues.Parse(state.Reason));
    }

    /// <summary>Serializes an analysis to JSON for storage on a deployment target.</summary>
    public static string ToJson(DeploymentFailureAnalysis analysis) =>
        JsonSerializer.Serialize(new DeploymentFailureAnalysisState
        {
            Category = analysis.Category switch
            {
                DeploymentFailureCategory.CodeBuild => "code_build",
                DeploymentFailureCategory.Infrastructure => "infrastructure",
                _ => "unknown"
            },
            Summary = analysis.Summary,
            ErrorExcerpt = analysis.ErrorExcerpt,
            ReferencedFiles = analysis.ReferencedFiles.ToList(),
            CanRequestClaudeFix = analysis.CanRequestClaudeFix,
            ErrorCount = analysis.ErrorCount,
            Reason = ReleaseFailureReasonValues.ToValue(analysis.Reason)
        }, new JsonSerializerOptions
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
        });

    private sealed class DeploymentFailureAnalysisState
    {
        public string? Category { get; set; }
        public string? Summary { get; set; }
        public string? ErrorExcerpt { get; set; }
        public List<string>? ReferencedFiles { get; set; }
        public bool CanRequestClaudeFix { get; set; }
        public int ErrorCount { get; set; }

        // Lower-case unlike its siblings: the item that added it names the stored field `reason`,
        // and every row written before it simply lacks the property (read as null).
        [JsonPropertyName("reason")]
        public string? Reason { get; set; }
    }
}
