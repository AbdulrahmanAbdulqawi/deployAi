using System.Globalization;
using DeployAI.Core.Detection;
using DeployAI.Data;
using DeployAI.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace DeployAI.Api.Services.Detection;

/// <summary>
/// Stores repository snapshots, and the detection results computed from them, in
/// <c>repository_snapshots</c>, one row per <c>(repo, sha)</c> (doc 14 DD-1, DD-2, §3.1).
/// </summary>
/// <remarks>
/// <para>
/// Lives in the API rather than Infrastructure because Infrastructure does not reference Data.
/// </para>
/// <para>
/// Each call works in its own short-lived <see cref="DeployAIDbContext"/> rather than the request's.
/// A scan can run in the middle of a request that has a half-built <c>Project</c> or <c>DeployTarget</c>
/// tracked on the shared context; a <c>SaveChanges</c> here would commit that half-built row as a
/// side effect of caching a tree listing, and a unique-index failure here would fail the caller's own
/// pending changes with it. This store writes snapshot rows and nothing else.
/// </para>
/// <para>
/// A stored row that does not read back as a whole snapshot is a miss, never an empty repository:
/// the commit is re-read and the next save replaces the broken row, which the unique index would
/// otherwise keep forever.
/// </para>
/// </remarks>
public sealed class EfRepositorySnapshotStore : IRepositorySnapshotStore
{
    private readonly DbContextOptions<DeployAIDbContext> _options;
    private readonly ILogger<EfRepositorySnapshotStore> _logger;
    private readonly TimeProvider _timeProvider;

    public EfRepositorySnapshotStore(
        DbContextOptions<DeployAIDbContext> options, ILogger<EfRepositorySnapshotStore> logger, TimeProvider? timeProvider = null)
    {
        _options = options;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<RepositorySnapshot?> FindAsync(string owner, string repo, string commitSha, CancellationToken ct)
    {
        var (repoKey, sha) = Key(owner, repo, commitSha);
        await using var db = new DeployAIDbContext(_options);
        var row = await db.RepositorySnapshots.FirstOrDefaultAsync(r => r.RepoFullName == repoKey && r.CommitSha == sha, ct);
        if (row is null)
            return null;

        var snapshot = DetectionJson.DeserializeSnapshot(row.SnapshotJson);
        if (snapshot is null)
        {
            _logger.LogWarning(
                "Stored snapshot of {Repo}@{Sha} could not be read back; treating it as a cache miss and re-reading the commit",
                repoKey, sha);
            return null;
        }

        row.LastUsedAt = _timeProvider.GetUtcNow();
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex)
        {
            // Only the retention clock; the snapshot itself was read and is good.
            _logger.LogDebug(ex, "Could not record use of snapshot {Repo}@{Sha}", repoKey, sha);
        }

        return snapshot;
    }

    public async Task SaveAsync(RepositorySnapshot snapshot, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var (repoKey, sha) = Key(snapshot.Owner, snapshot.Repo, snapshot.CommitSha);
        var now = _timeProvider.GetUtcNow();
        var json = DetectionJson.SerializeSnapshot(snapshot);

        await using var db = new DeployAIDbContext(_options);
        var row = await db.RepositorySnapshots.FirstOrDefaultAsync(r => r.RepoFullName == repoKey && r.CommitSha == sha, ct);
        if (row is null)
        {
            row = new RepositorySnapshotRecord
            {
                Id = Guid.NewGuid(),
                RepoFullName = repoKey,
                CommitSha = sha,
                CreatedAt = now,
            };
            db.RepositorySnapshots.Add(row);
        }
        else
        {
            // Replacing the snapshot means a detection result computed from the previous copy is no
            // longer known to be computed from this one; it is recomputed rather than trusted.
            row.DetectionResultJson = null;
            row.DetectionPipelineVersion = null;
        }

        row.RequestedRef = Truncate(snapshot.RequestedRef ?? sha, 255);
        row.SnapshotJson = json;
        row.Truncated = snapshot.Truncated;
        row.RequestsSpent = snapshot.RequestsSpent;
        row.LastUsedAt = now;

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex)
        {
            db.Entry(row).State = EntityState.Detached;

            // Two scans of one commit both missed and both read GitHub; the other one stored first and
            // the unique index refused this insert. A commit's tree never changes, so what is stored is
            // what this call would have stored: not an error. Anything else the database refused is,
            // and it is thrown rather than read as that race: swallowed, it would recur on every scan
            // and the repository would miss the cache forever with nothing in the log at warning level.
            if (!await IsStoredAsync(repoKey, sha, ct))
                throw;

            _logger.LogDebug(ex, "Snapshot of {Repo}@{Sha} was stored concurrently by another scan", repoKey, sha);
        }
    }

    private async Task<bool> IsStoredAsync(string repoKey, string sha, CancellationToken ct)
    {
        await using var db = new DeployAIDbContext(_options);
        return await db.RepositorySnapshots.AsNoTracking().AnyAsync(r => r.RepoFullName == repoKey && r.CommitSha == sha, ct);
    }

    public async Task<DetectionResult?> FindDetectionAsync(
        string owner, string repo, string commitSha, int pipelineVersion, CancellationToken ct)
    {
        var (repoKey, sha) = Key(owner, repo, commitSha);
        var version = Version(pipelineVersion);
        await using var db = new DeployAIDbContext(_options);
        var json = await db.RepositorySnapshots.AsNoTracking()
            .Where(r => r.RepoFullName == repoKey && r.CommitSha == sha && r.DetectionPipelineVersion == version)
            .Select(r => r.DetectionResultJson)
            .FirstOrDefaultAsync(ct);
        if (json is null)
            return null;

        var result = DetectionJson.DeserializeResult(json);
        if (result is null || result.PipelineVersion != pipelineVersion)
        {
            _logger.LogWarning(
                "Stored detection result for {Repo}@{Sha} (pipeline {Version}) could not be read back; it will be recomputed",
                repoKey, sha, pipelineVersion);
            return null;
        }

        return result;
    }

    public async Task SaveDetectionAsync(string owner, string repo, string commitSha, DetectionResult result, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(result);

        // The row is keyed by (repo, sha) and read by every project on the repository, while overrides
        // belong to one project. A result one project's choices shaped, stored here, would be served to
        // the next project as what the repository says (1.1 review finding: the cache key ignored
        // overrides). Thrown rather than skipped: a caller doing this has the pipeline contract wrong.
        if (result.OverridesApplied is { Count: > 0 })
            throw new ArgumentException(
                "Only an override-free detection result can be cached: it is shared by every project on the repository. "
                + "Cache Detect(snapshot, []) and apply overrides with DetectionOverrides.Apply after reading it.",
                nameof(result));

        var (repoKey, sha) = Key(owner, repo, commitSha);
        await using var db = new DeployAIDbContext(_options);
        var row = await db.RepositorySnapshots.FirstOrDefaultAsync(r => r.RepoFullName == repoKey && r.CommitSha == sha, ct);
        if (row is null)
        {
            // A result with no snapshot beside it could never be recomputed when the pipeline moves on.
            _logger.LogDebug("No stored snapshot of {Repo}@{Sha}; detection result not cached", repoKey, sha);
            return;
        }

        row.DetectionResultJson = DetectionJson.SerializeResult(result);
        row.DetectionPipelineVersion = Version(result.PipelineVersion);
        row.LastUsedAt = _timeProvider.GetUtcNow();
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Rows deleted per statement when pruning.</summary>
    internal const int PruneBatchSize = 500;

    public async Task<int> PruneAsync(DateTimeOffset unusedSince, CancellationToken ct)
    {
        // In batches by id rather than one DELETE ... WHERE LastUsedAt < x: the first sweep after
        // retention shipped meets every row the cache has ever written, and one statement over all of
        // them would hold its locks for as long as that takes while scans are trying to save.
        var total = 0;
        while (true)
        {
            await using var db = new DeployAIDbContext(_options);
            var ids = await db.RepositorySnapshots.AsNoTracking()
                .Where(r => r.LastUsedAt < unusedSince)
                .OrderBy(r => r.LastUsedAt)
                .Select(r => r.Id)
                .Take(PruneBatchSize)
                .ToListAsync(ct);
            if (ids.Count == 0)
                break;

            total += await db.RepositorySnapshots.Where(r => ids.Contains(r.Id)).ExecuteDeleteAsync(ct);
            if (ids.Count < PruneBatchSize)
                break;
        }

        if (total > 0)
            _logger.LogInformation(
                "Pruned {Count} repository snapshot(s) unused since {UnusedSince:O}", total, unusedSince);
        else
            _logger.LogDebug("No repository snapshots unused since {UnusedSince:O}", unusedSince);

        return total;
    }

    private static (string RepoFullName, string Sha) Key(string owner, string repo, string commitSha) =>
        ($"{owner}/{repo}".ToLowerInvariant(), commitSha.ToLowerInvariant());

    private static string Version(int pipelineVersion) => pipelineVersion.ToString(CultureInfo.InvariantCulture);

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max];
}
