using DeployAI.Core.Deployments;
using DeployAI.Core.Detection;
using DeployAI.Core.Exceptions;
using DeployAI.Core.Security;
using DeployAI.Data;
using DeployAI.Data.Entities;
using Microsoft.EntityFrameworkCore;

namespace DeployAI.Api.Services.Detection;

/// <summary>A project's detection at one ref.</summary>
/// <param name="Snapshot">The repository at the ref, or <c>null</c> when it could not be read.</param>
/// <param name="Result">
/// The detection result with the project's overrides applied, or <c>null</c> when the repository could
/// not be read.
/// </param>
/// <param name="FailureReason">Why there is no result, in words a user can read.</param>
/// <param name="RawResult">
/// The same detection before the project's overrides were applied — what the repository says on its own.
/// A choice's fingerprint is taken from this, so a unit the user chose not to deploy still has the
/// evidence it would deploy from. <c>null</c> when there is no result, or from a caller that never had one.
/// </param>
public sealed record ProjectDetection(
    RepositorySnapshot? Snapshot, DetectionResult? Result, string? FailureReason, DetectionResult? RawResult = null);

/// <summary>A project's detection at one ref, narrowed to the unit one deploy target deploys.</summary>
/// <param name="Snapshot">The repository at the ref, or <c>null</c> when it could not be read.</param>
/// <param name="Result">The project's detection result, overrides applied, or <c>null</c>.</param>
/// <param name="Unit">The deployable the target deploys, or <c>null</c> when none could be bound.</param>
/// <param name="Reason">Why there is no unit, in words a user can read.</param>
/// <param name="BindingChanged">This call stored a new <see cref="DeployTargetConfig.DetectionUnitPath"/>.</param>
public sealed record TargetDetection(
    RepositorySnapshot? Snapshot, DetectionResult? Result, DeployableUnit? Unit, string? Reason, bool BindingChanged);

/// <summary>
/// The one entry point deploy-time consumers call for detection (doc 14 DD-2, plan item 1.14):
/// the repository at a ref, detected once, with the project's own choices applied.
/// </summary>
public interface IDetectionService
{
    /// <summary>
    /// Detects <paramref name="project"/>'s repository at <paramref name="gitRef"/> — the deployment's
    /// pinned SHA when there is one (DD-1) — with the project's overrides applied. Never throws for a
    /// repository it could not read: the result is <c>null</c> with a reason, and callers fall back.
    /// </summary>
    Task<ProjectDetection> DetectAsync(Project project, string gitRef, CancellationToken ct);

    /// <summary>
    /// <see cref="DetectAsync"/>, then binds <paramref name="target"/> to its unit and stores the
    /// binding on the target when it changed.
    /// </summary>
    Task<TargetDetection> DetectForTargetAsync(Project project, DeployTarget target, string gitRef, CancellationToken ct);

    /// <summary>
    /// Detects a repository no project exists for yet -- the wizard creating its first application
    /// (plan item 1.27) -- at <paramref name="gitRef"/>, read with <paramref name="githubToken"/>. There
    /// is no project, so there are no overrides: <see cref="ProjectDetection.Result"/> and
    /// <see cref="ProjectDetection.RawResult"/> are the same override-free result, served from and saved
    /// to the same cache deploys use. Never throws for a repository it could not read.
    /// </summary>
    Task<ProjectDetection> DetectRepositoryAsync(string githubToken, string owner, string repo, string gitRef, CancellationToken ct);
}

/// <inheritdoc cref="IDetectionService"/>
/// <remarks>
/// <para>
/// The cache holds only <c>Detect(snapshot, [])</c>. It is keyed by <c>(repo, sha, pipeline version)</c>
/// and shared by every project on the repository, while overrides belong to one project: a result one
/// project's choices shaped, stored there, would be served to the next project as what the repository
/// says. Overrides are applied on the way out, every time, and the applied result is never saved.
/// </para>
/// <para>
/// Scoped, and memoised per <c>(project, ref)</c> for the scope's lifetime: the orchestrator and the SSR
/// provisioner run in one Hangfire job, and each used to re-read the repository for itself.
/// </para>
/// </remarks>
public sealed class DetectionService : IDetectionService
{
    private readonly DeployAIDbContext _db;
    private readonly IEncryptionService _encryption;
    private readonly IRepositorySnapshotSource _snapshots;
    private readonly IRepositorySnapshotStore _store;
    private readonly IDetectionPipeline _pipeline;
    private readonly ILogger<DetectionService> _logger;
    private readonly Dictionary<(Guid ProjectId, string GitRef), ProjectDetection> _memo = [];

    public DetectionService(
        DeployAIDbContext db,
        IEncryptionService encryption,
        IRepositorySnapshotSource snapshots,
        IRepositorySnapshotStore store,
        IDetectionPipeline pipeline,
        ILogger<DetectionService> logger)
    {
        _db = db;
        _encryption = encryption;
        _snapshots = snapshots;
        _store = store;
        _pipeline = pipeline;
        _logger = logger;
    }

    public async Task<ProjectDetection> DetectAsync(Project project, string gitRef, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentException.ThrowIfNullOrWhiteSpace(gitRef);

        var key = (project.Id, gitRef);
        if (_memo.TryGetValue(key, out var memoised))
            return memoised;

        var detection = await DetectUncachedAsync(project, gitRef, ct);
        _memo[key] = detection;
        return detection;
    }

    public async Task<TargetDetection> DetectForTargetAsync(Project project, DeployTarget target, string gitRef, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(target);
        var detection = await DetectAsync(project, gitRef, ct);
        if (detection.Result is null)
            return new TargetDetection(detection.Snapshot, null, null, detection.FailureReason, BindingChanged: false);

        var config = DeployTargetConfig.Parse(target.ConfigJson);
        var (unit, reason) = DetectionUnitBinding.Bind(config, detection.Result);

        // Never cleared here: no unit means "could not tell" (an inconclusive run, an ambiguity), not
        // "this target has no unit", and a stored binding is the best answer the next deploy has. Only
        // the user moving the target clears it (DeployTargetConfig.MergeUpdate).
        if (unit is null)
            return new TargetDetection(detection.Snapshot, detection.Result, null, reason, BindingChanged: false);

        // Runs on every deploy, so targets created before the binding existed get bound too — an
        // operation that runs only at creation never reaches the resources that already exist. Written
        // only when it changed, so a deploy that changes nothing writes nothing.
        var path = RepositoryPath.Normalize(unit.AppRoot) ?? unit.AppRoot;
        if (config.DetectionUnitPath is not null &&
            string.Equals(RepositoryPath.Normalize(config.DetectionUnitPath), path, StringComparison.Ordinal))
            return new TargetDetection(detection.Snapshot, detection.Result, unit, null, BindingChanged: false);

        _logger.LogInformation(
            "Bound deploy target {TargetId} to detected unit '{UnitPath}' (was '{Previous}')",
            target.Id, path, config.DetectionUnitPath ?? "unbound");
        config.DetectionUnitPath = path;
        await DeployTargetConfigStore.SaveAsync(_db, project, target, config, ct);
        return new TargetDetection(detection.Snapshot, detection.Result, unit, null, BindingChanged: true);
    }

    public async Task<ProjectDetection> DetectRepositoryAsync(
        string githubToken, string owner, string repo, string gitRef, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(githubToken);
        ArgumentException.ThrowIfNullOrWhiteSpace(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(repo);
        ArgumentException.ThrowIfNullOrWhiteSpace(gitRef);

        var (snapshot, failure) = await ReadSnapshotAsync(_ => Task.FromResult(githubToken), owner, repo, gitRef, ct);
        if (snapshot is null)
            return new ProjectDetection(null, null, failure);

        var raw = await RawResultAsync(owner, repo, snapshot, ct);
        return new ProjectDetection(snapshot, raw, null, raw);
    }

    private async Task<ProjectDetection> DetectUncachedAsync(Project project, string gitRef, CancellationToken ct)
    {
        var parts = project.GitHubRepoFullName.Split('/', 2, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2)
            return new ProjectDetection(null, null,
                $"Could not read the repository at {gitRef}: the project's repository '{project.GitHubRepoFullName}' is not an owner/name pair.");
        var (owner, repo) = (parts[0], parts[1]);

        var (snapshot, failure) = await ReadSnapshotAsync(
            async token => _encryption.Decrypt(await OwnerTokenAsync(project, token)), owner, repo, gitRef, ct);
        if (snapshot is null)
            return new ProjectDetection(null, null, failure);

        var overrides = await _db.SpecOverrides.AsNoTracking()
            .Where(o => o.ProjectId == project.Id)
            .Select(o => new SpecOverride(o.UnitPath, o.Field, o.Value, o.EvidenceFingerprint, o.SetBy, o.SetAt))
            .ToListAsync(ct);

        var raw = await RawResultAsync(owner, repo, snapshot, ct);
        return new ProjectDetection(snapshot, DetectionOverrides.Apply(raw, overrides), null, raw);
    }

    /// <summary>
    /// The repository at <paramref name="gitRef"/>, or <c>null</c> with a reason a user can read. The
    /// token is resolved inside the same guard, so an owner who cannot be found is a reason too.
    /// </summary>
    private async Task<(RepositorySnapshot? Snapshot, string? FailureReason)> ReadSnapshotAsync(
        Func<CancellationToken, Task<string>> token, string owner, string repo, string gitRef, CancellationToken ct)
    {
        try
        {
            var accessToken = await token(ct);
            return (await _snapshots.GetAsync(new RepositorySnapshotRequest(accessToken, owner, repo, gitRef), ct), null);
        }
        catch (DeployAIException ex)
        {
            _logger.LogWarning("Detection could not read {Owner}/{Repo}@{Ref}: {Code} {Message}", owner, repo, gitRef, ex.ErrorCode, ex.Message);
            return (null, $"Could not read the repository at {gitRef}: {ex.Message}");
        }
        catch (HttpRequestException ex)
        {
            _logger.LogWarning(ex, "Detection could not reach GitHub for {Owner}/{Repo}@{Ref}", owner, repo, gitRef);
            return (null, $"Could not read the repository at {gitRef}: {ex.Message}");
        }
    }

    /// <summary>The override-free result for the snapshot's commit, from the cache or detected and cached.</summary>
    private async Task<DetectionResult> RawResultAsync(string owner, string repo, RepositorySnapshot snapshot, CancellationToken ct)
    {
        // The cache is an optimisation: a store that fails costs a re-detection, never the deploy.
        try
        {
            var cached = await _store.FindDetectionAsync(owner, repo, snapshot.CommitSha, _pipeline.Version, ct);
            if (cached is not null)
                return cached;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Detection cache unavailable for {Owner}/{Repo}@{Sha}; detecting", owner, repo, snapshot.CommitSha);
        }

        var raw = _pipeline.Detect(snapshot, []);
        try
        {
            await _store.SaveDetectionAsync(owner, repo, snapshot.CommitSha, raw, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not ArgumentException)
        {
            _logger.LogWarning(ex, "Could not cache detection for {Owner}/{Repo}@{Sha}; the next deploy will detect again", owner, repo, snapshot.CommitSha);
        }

        return raw;
    }

    private async Task<byte[]> OwnerTokenAsync(Project project, CancellationToken ct)
    {
        // A project loaded without its owner, as a Hangfire job's may be: read the token, not the user.
        if (project.User is { } user)
            return user.GitHubTokenEncrypted;

        return await _db.Users.AsNoTracking()
            .Where(u => u.Id == project.UserId)
            .Select(u => u.GitHubTokenEncrypted)
            .FirstOrDefaultAsync(ct)
            ?? throw new DeployAIException("not_found", "The project's owner could not be found.");
    }
}
