using DeployAI.Core.Detection;
using DeployAI.Infrastructure.GitHub;

namespace DeployAI.Api.Services.Detection;

/// <summary>
/// The detected unit a scan endpoint's <c>path</c> names (plan item 1.35): the wizard and the settings
/// panel ask about a folder, and detection already knows which app lives at or below it.
/// </summary>
/// <remarks>
/// <para>
/// Before this, build-profile, server-build-profile, database-requirements and env-schema each answered
/// "where is the app" independently (<c>docs/research/deployat-current-detection.md</c> §1.2). A folder
/// holding an API and its tests became whichever project sorted first (D6), and a server two levels
/// below its configured folder was invisible to the one-level resolver.
/// </para>
/// <para>
/// Several candidates is no answer. Picking the first is exactly how a test project got deployed as the
/// server; the caller falls back to its older reading and says why instead.
/// </para>
/// </remarks>
public static class UnitAtPath
{
    /// <summary>
    /// The deployable at <paramref name="path"/>, in order: one whose app root is the path; else the
    /// single one of <paramref name="role"/> below it (narrowed, when there are several, to the one whose
    /// build context is the path); else one whose build context is the path.
    /// </summary>
    /// <param name="result">The repository's detection.</param>
    /// <param name="path">The folder asked about; <c>null</c> or blank is the repository root.</param>
    /// <param name="role">Only units of this role; <c>null</c> for any.</param>
    /// <returns>The unit, or <c>null</c> and why, in words a user can read.</returns>
    public static (DeployableUnit? Unit, string? Reason) Find(DetectionResult result, string? path, UnitRole? role)
    {
        ArgumentNullException.ThrowIfNull(result);

        var normalized = RepositoryPath.Normalize(path);
        if (normalized is null)
            return (null, $"'{path}' is not a folder inside the repository.");
        var shown = normalized.Length == 0 ? "the repository root" : normalized;

        var candidates = result.Deployables.Where(d => role is null || d.Role == role).ToList();

        var exact = candidates.Where(d => AppRoot(d) == normalized).ToList();
        if (exact.Count == 1)
            return (exact[0], null);
        if (exact.Count > 1)
            return (null, $"more than one app at {shown}");

        var under = candidates.Where(d => RepositoryPath.IsUnder(AppRoot(d), normalized)).ToList();
        if (under.Count == 1)
            return (under[0], null);

        // A server configured at its build root (backend for backend/src/Api) is named by its context.
        var builtHere = (under.Count > 1 ? under : candidates).Where(d => BuildContext(d) == normalized).ToList();
        if (builtHere.Count == 1)
            return (builtHere[0], null);

        if (under.Count > 1 || builtHere.Count > 1)
            return (null, $"more than one app under {shown}");

        var what = role switch
        {
            UnitRole.Website => "website",
            UnitRole.Server => "server",
            UnitRole.Worker => "worker",
            UnitRole.Job => "job",
            _ => "app",
        };
        return (null, $"Detection found no {what} at or under {shown}.");
    }

    /// <summary>
    /// The layout a scan endpoint reads <paramref name="unit"/>'s files through: the unit's own
    /// (<see cref="BoundUnitLayoutSource.LayoutFor"/>), searching also every directory between the app
    /// and the folder the user asked about.
    /// </summary>
    /// <remarks>
    /// The unit's layout climbs from the app only as far as its build context, then jumps to the root.
    /// An API at <c>backend/src/Api</c> with no project references builds from its own directory, so a
    /// <c>backend/docker-compose.yml</c> declaring its Postgres was skipped — the very file D16 was the
    /// endpoint missing. The folder the user configured is evidence of where the app's files live, so
    /// the search covers it, nearest first, without moving the build context.
    /// </remarks>
    internal static RepositoryLayout LayoutFor(DeployableUnit unit, string? path)
    {
        var layout = BoundUnitLayoutSource.LayoutFor(unit);
        var asked = RepositoryPath.Normalize(path);
        var appRoot = layout.ProjectDirectory;
        if (asked is null || asked.Length == 0 || asked == appRoot || !RepositoryPath.IsUnder(appRoot, asked))
            return layout;

        var between = new List<string>();
        for (var dir = RepositoryPath.Parent(appRoot); dir is not null; dir = RepositoryPath.Parent(dir))
        {
            between.Add(dir);
            if (dir == asked)
                break;
        }

        // Nearest first: the app, then each directory up to the asked folder, then the rest as before.
        var search = new List<string> { appRoot };
        search.AddRange(between);
        search.AddRange(layout.SearchPath);
        return layout with { SearchPath = search.Distinct(StringComparer.Ordinal).ToList() };
    }

    private static string AppRoot(DeployableUnit unit) => RepositoryPath.Normalize(unit.AppRoot) ?? unit.AppRoot;

    /// <summary>The settled build context, or <c>null</c> when detection did not settle one.</summary>
    private static string? BuildContext(DeployableUnit unit) =>
        unit.Build.BuildContext is { Status: DetectionStatus.Detected or DetectionStatus.UserSet, Value: { } value }
            ? RepositoryPath.Normalize(value)
            : null;
}
