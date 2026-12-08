namespace DeployAI.Data.Entities;

/// <summary>
/// What DeployAI read from one repository at one commit, and what detection concluded from it.
/// </summary>
/// <remarks>
/// <para>
/// Every read of a repository went through GitHub's contents API one request at a time, with no cache
/// anywhere: about 25 sequential requests for one deployment plan, and 30–40 for one server deploy,
/// which re-resolves the same layout four times — Dockerfile, required configuration, storage and
/// database (<c>docs/research/deployat-current-detection.md</c> §4). The same answers were re-derived
/// on every plan and every deploy of a commit nothing had changed.
/// </para>
/// <para>
/// A commit's tree never changes, so <c>(repo, sha)</c> is cacheable forever: one row per pair,
/// enforced by a unique index. The detection result cached beside it is not forever — it is only as
/// good as the pipeline that produced it, so it carries that pipeline's version and is recomputed
/// from the stored snapshot when the version moves on.
/// </para>
/// </remarks>
public class RepositorySnapshotRecord
{
    public Guid Id { get; set; }

    /// <summary><c>owner/repo</c>, lowercased: GitHub names are case-insensitive, a cache key must not be.</summary>
    public string RepoFullName { get; set; } = string.Empty;

    /// <summary>The full 40-character commit SHA the snapshot was read at.</summary>
    public string CommitSha { get; set; } = string.Empty;

    /// <summary>The branch or ref that was asked for and resolved to <see cref="CommitSha"/>.</summary>
    public string RequestedRef { get; set; } = string.Empty;

    /// <summary>The tree and the manifest files read from it, as JSON.</summary>
    public string SnapshotJson { get; set; } = string.Empty;

    /// <summary>The detection result computed from the snapshot, as JSON, or null if not yet computed.</summary>
    public string? DetectionResultJson { get; set; }

    /// <summary>
    /// The detection pipeline version that produced <see cref="DetectionResultJson"/>. A cached result
    /// from any other version is stale and must be recomputed, not served.
    /// </summary>
    public string? DetectionPipelineVersion { get; set; }

    /// <summary>
    /// GitHub truncated the tree listing. Kept so a partial read keeps saying it was partial rather
    /// than hardening into a confident "the repository contains nothing else".
    /// </summary>
    public bool Truncated { get; set; }

    /// <summary>GitHub requests spent building the snapshot — the cost the cache exists to stop paying.</summary>
    public int RequestsSpent { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>Touched on every cache hit, for a retention sweep to age rows out by.</summary>
    public DateTimeOffset LastUsedAt { get; set; }
}
