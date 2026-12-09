using DeployAI.Core.Deployments;
using DeployAI.Core.Detection;
using DeployAI.Data.Entities;
using DeployAI.Infrastructure.GitHub;

namespace DeployAI.Api.Services.Detection;

/// <summary>Where a <see cref="BoundUnitLayout"/>'s layout came from.</summary>
public enum BoundLayoutSource
{
    /// <summary>The deployable detection bound the target to, at the pinned ref.</summary>
    Detection,

    /// <summary>
    /// Detection had no unit to give -- it could not read the repository, threw, or could not tell which
    /// app the target is. The layout is <see cref="RepositoryLayout.Unread"/> at the configured
    /// directory: inconclusive, so every reader says it could not look, with
    /// <see cref="BoundUnitLayout.FallbackReason"/> saying why.
    /// </summary>
    /// <remarks>
    /// Was <c>Resolver</c> until plan item 1.41: the layout resolver's one-level descent answered
    /// instead, and a descent that missed the app read as "no requirement".
    /// </remarks>
    Unbound,
}

/// <summary>The layout a deploy-time file reader reads a target's files through.</summary>
/// <param name="Layout">The layout, in the shape the existing readers already take.</param>
/// <param name="Source">Whether detection bound a unit, or could not tell which app this is.</param>
/// <param name="Unit">The bound unit, when <paramref name="Source"/> is <see cref="BoundLayoutSource.Detection"/>.</param>
/// <param name="FallbackReason">Why detection gave no unit, in words a user can read; null for a bound unit.</param>
public sealed record BoundUnitLayout(RepositoryLayout Layout, BoundLayoutSource Source, DeployableUnit? Unit, string? FallbackReason);

/// <summary>
/// The layout the server-side deploy-time file readers (required configuration, storage
/// auto-provisioning, Railway database detection) read through, taken from the unit detection bound
/// the target to at the pinned ref (plan item 1.19, doc 14 DD-2).
/// </summary>
public interface IBoundUnitLayoutSource
{
    /// <summary>
    /// The layout for <paramref name="target"/>'s server code at <paramref name="gitRef"/>. Never writes
    /// the target's binding: that is <see cref="IDetectionService.DetectForTargetAsync"/>'s job, run once
    /// per deploy by the orchestrator.
    /// </summary>
    Task<BoundUnitLayout> ResolveAsync(Project project, DeployTarget target, string gitRef, string githubToken, CancellationToken ct);
}

/// <inheritdoc cref="IBoundUnitLayoutSource"/>
/// <remarks>
/// <para>
/// The resolver looks in the configured directory and one level below it. An API at
/// <c>backend/src/Api</c> configured as <c>backend</c> is two levels down, so each reader on it found
/// nothing and reported "no requirement" for an app that had one — the blind scan that turned into a
/// confident negative. Detection already knows where the unit is and what its build context is; this
/// hands that to the readers as a <see cref="RepositoryLayout"/> so their reading code does not change.
/// </para>
/// <para>
/// With no unit at all -- detection could not read the repository, threw, or could not tell which app
/// the target is -- the answer is an explicit "could not tell": an unread, inconclusive layout and the
/// reason (plan item 1.41). The resolver used to be the fallback here, and the same descent that missed
/// a nested API turned "could not tell" back into "no requirement".
/// </para>
/// </remarks>
public sealed class BoundUnitLayoutSource : IBoundUnitLayoutSource
{
    private readonly IDetectionService _detection;
    private readonly ILogger<BoundUnitLayoutSource> _logger;

    public BoundUnitLayoutSource(IDetectionService detection, ILogger<BoundUnitLayoutSource> logger)
    {
        _detection = detection;
        _logger = logger;
    }

    public async Task<BoundUnitLayout> ResolveAsync(
        Project project, DeployTarget target, string gitRef, string githubToken, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(target);

        var stored = DeployTargetConfig.Parse(target.ConfigJson);
        var binding = ServerBinding(stored);

        string? reason;
        try
        {
            // DetectAsync, not DetectForTargetAsync: this is a read for a reader, and a binding built
            // from the server-half copy below must never be stored on a compose target's website half.
            var detection = await _detection.DetectAsync(project, gitRef, ct);
            if (detection.Result is null || detection.Snapshot is null)
            {
                reason = detection.FailureReason ?? $"Detection could not read the repository at {gitRef}.";
            }
            else
            {
                var (unit, why) = DetectionUnitBinding.Bind(binding, detection.Result);
                if (unit is not null)
                    return new BoundUnitLayout(LayoutFor(unit), BoundLayoutSource.Detection, unit, null);
                reason = why ?? "Detection bound no unit to this target.";
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Detection failed for deploy target {TargetId} at {Ref}; its files are not read", target.Id, gitRef);
            reason = $"Detection failed: {ex.Message}";
        }

        _logger.LogInformation(
            "Deploy target {TargetId} has no detected unit at {Ref} ({Reason}); its files are not read",
            target.Id, gitRef, reason);
        return new BoundUnitLayout(
            RepositoryLayout.Unread(ConfiguredDirectory(stored), reason), BoundLayoutSource.Unbound, null, reason);
    }

    /// <summary>
    /// The config to bind the server half with. A compose target's own root is the website half — the
    /// folder that faces the browser — because that is what its persisted role describes; the server
    /// code compose deploys alongside it lives at <see cref="DeployTargetConfig.ComposeServerDirectory"/>.
    /// Binding the stored config as-is would hand the database scan the website's directory, which is
    /// exactly how it once reported no database requirement for an app that needed one.
    /// </summary>
    internal static DeployTargetConfig ServerBinding(DeployTargetConfig stored)
    {
        if (!stored.IsComposeTarget)
            return stored;

        var copy = DeployTargetConfig.Parse(stored.ToJson());
        copy.Role = DeploymentPartRoles.Server;
        copy.RootDirectory = stored.ComposeServerDirectory ?? stored.ComposeServerRootDirectory;
        copy.ServiceDirectory = null;
        copy.DetectionUnitPath = null;
        return copy;
    }

    /// <summary>Where the target says its server code is: what an unread layout names.</summary>
    private static string? ConfiguredDirectory(DeployTargetConfig stored) =>
        stored.IsComposeTarget ? stored.ComposeServerDirectory : stored.ServiceDirectory ?? stored.RootDirectory;

    internal static RepositoryLayout LayoutFor(DeployableUnit unit)
    {
        var appRoot = RepositoryPath.Normalize(unit.AppRoot) ?? RepositoryPath.Root;
        var context = unit.Build.BuildContext;
        var buildRoot = context.Status is DetectionStatus.Detected or DetectionStatus.UserSet
            && RepositoryPath.Normalize(context.Value) is { } detected
                ? detected
                : appRoot;

        return new RepositoryLayout(
            BuildRoot: buildRoot,
            ProjectDirectory: appRoot,
            EntryProjectPath: unit.ManifestPath is null ? null : RepositoryPath.Normalize(unit.ManifestPath),
            SearchPath: SearchPath(appRoot, buildRoot),
            // The unit's own directory was read by detection; a non-empty list is what keeps
            // IsInconclusive false, and it is true — detection saw this unit's manifest.
            DirectoriesRead: [appRoot]);
    }

    /// <summary>
    /// Nearest first: the app's own directory, every directory between it and the build root, the build
    /// root, then the repository root — the order <see cref="RepositoryLayoutResolver"/> produces, so a
    /// file in more than one place still resolves to the copy closest to the app.
    /// </summary>
    private static IReadOnlyList<string> SearchPath(string appRoot, string buildRoot)
    {
        var path = new List<string> { appRoot };
        if (RepositoryPath.IsUnder(appRoot, buildRoot))
        {
            for (var dir = appRoot; dir != buildRoot && RepositoryPath.Parent(dir) is { } parent; dir = parent)
                path.Add(parent);
        }
        else
        {
            path.Add(buildRoot);
        }

        path.Add(RepositoryPath.Root);
        return path.Distinct(StringComparer.Ordinal).ToList();
    }
}
