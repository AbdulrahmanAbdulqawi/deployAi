namespace DeployAI.Api.Services.Detection;

/// <summary>How long an unused repository snapshot stays in the cache (plan 1.21).</summary>
public static class RepositorySnapshotRetention
{
    /// <summary>
    /// A snapshot not read or written for this long is pruned by the hourly sweep. Long enough that a
    /// rollback or redeploy of a recent SHA still hits the cache; short enough that the table tracks
    /// the repositories people are actually deploying rather than every commit ever scanned. Measured
    /// from <c>LastUsedAt</c>, so a commit saved long ago but deployed again yesterday stays.
    /// </summary>
    public static readonly TimeSpan Unused = TimeSpan.FromDays(30);
}
