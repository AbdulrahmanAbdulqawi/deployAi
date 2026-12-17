namespace DeployAI.Core.Deployments;

/// <summary>
/// Where one service's release stands within one deployment run (docs/14-hosting-platform-design.md
/// §3.5). A release moves forward through <see cref="Queued"/>, <see cref="Preparing"/>,
/// <see cref="Building"/> and <see cref="HealthChecking"/> to one outcome.
/// </summary>
/// <remarks>
/// Doc 14 §3.5 also names <c>Starting</c>, <c>Migrating</c>, <c>Verifying</c> and <c>Degraded</c>. They
/// are left out on purpose: Coolify reports a deployment as one queued/in-progress/finished status, so
/// nothing DeployAI can read tells a container that is starting from one that is running its migration
/// or being verified. A stage nothing can observe would only ever be guessed, and a guessed stage on the
/// progress screen is a confident wrong answer. Add one when a provider can report it.
/// </remarks>
public enum ServiceReleaseStage
{
    /// <summary>Accepted for this run, not yet started.</summary>
    Queued,

    /// <summary>Not released in this run because nothing it depends on changed.</summary>
    Skipped,

    /// <summary>Abandoned because a newer run for the same service took its place before it finished.</summary>
    Superseded,

    /// <summary>DeployAI's own pre-provider work: generated files, settings and environment sync.</summary>
    Preparing,

    /// <summary>The provider is building the image.</summary>
    Building,

    /// <summary>The new container exists and the provider is waiting on its health check before switching traffic.</summary>
    HealthChecking,

    /// <summary>Serving traffic. Terminal for the run that produced it, but a later run can move it to
    /// <see cref="Replaced"/> or <see cref="RolledBack"/>.</summary>
    Live,

    /// <summary>The release did not reach <see cref="Live"/>.</summary>
    Failed,

    /// <summary>Was live, and a newer release of the same service went live in its place.</summary>
    Replaced,

    /// <summary>Was live, and a rollback restored an earlier release in its place.</summary>
    RolledBack
}

/// <summary>String constants and conversions for <see cref="ServiceReleaseStage"/> values as stored and sent over the wire.</summary>
public static class ServiceReleaseStageValues
{
    public const string Queued = "queued";
    public const string Skipped = "skipped";
    public const string Superseded = "superseded";
    public const string Preparing = "preparing";
    public const string Building = "building";
    public const string HealthChecking = "health_checking";
    public const string Live = "live";
    public const string Failed = "failed";
    public const string Replaced = "replaced";
    public const string RolledBack = "rolled_back";

    /// <summary>Converts a <see cref="ServiceReleaseStage"/> to its stored string.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not a defined stage.</exception>
    public static string ToValue(ServiceReleaseStage stage) => stage switch
    {
        ServiceReleaseStage.Queued => Queued,
        ServiceReleaseStage.Skipped => Skipped,
        ServiceReleaseStage.Superseded => Superseded,
        ServiceReleaseStage.Preparing => Preparing,
        ServiceReleaseStage.Building => Building,
        ServiceReleaseStage.HealthChecking => HealthChecking,
        ServiceReleaseStage.Live => Live,
        ServiceReleaseStage.Failed => Failed,
        ServiceReleaseStage.Replaced => Replaced,
        ServiceReleaseStage.RolledBack => RolledBack,
        _ => throw new ArgumentOutOfRangeException(nameof(stage), stage, "Unknown service release stage.")
    };

    /// <summary>
    /// Parses a stored string (case-insensitive) into a <see cref="ServiceReleaseStage"/>. Returns
    /// <c>false</c> for null, blank or unknown values rather than defaulting, so a value DeployAI cannot
    /// read is never mistaken for a stage it can.
    /// </summary>
    public static bool TryParse(string? value, out ServiceReleaseStage stage)
    {
        foreach (var candidate in Enum.GetValues<ServiceReleaseStage>())
        {
            if (string.Equals(value, ToValue(candidate), StringComparison.OrdinalIgnoreCase))
            {
                stage = candidate;
                return true;
            }
        }

        stage = default;
        return false;
    }

    /// <summary>
    /// Whether a run has finished with this release: <see cref="ServiceReleaseStage.Skipped"/>,
    /// <see cref="ServiceReleaseStage.Superseded"/>, <see cref="ServiceReleaseStage.Failed"/>,
    /// <see cref="ServiceReleaseStage.Replaced"/>, <see cref="ServiceReleaseStage.RolledBack"/> and
    /// <see cref="ServiceReleaseStage.Live"/>. Live is terminal for the run only — a later run can still
    /// move a live release to Replaced or RolledBack.
    /// </summary>
    public static bool IsTerminal(ServiceReleaseStage stage) => stage is
        ServiceReleaseStage.Skipped or
        ServiceReleaseStage.Superseded or
        ServiceReleaseStage.Failed or
        ServiceReleaseStage.Replaced or
        ServiceReleaseStage.RolledBack or
        ServiceReleaseStage.Live;
}
