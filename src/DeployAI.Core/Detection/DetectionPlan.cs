using DeployAI.Core.Deployments;

namespace DeployAI.Core.Detection;

/// <summary>What <see cref="DetectionPlan.Choose"/> concluded about how the deployables deploy together.</summary>
/// <param name="Shape">The plan shape, or null when nothing is a website or a server.</param>
/// <param name="ComposePath">The compose file the plan deploys, for <see cref="DeploymentPlanKind.CoolifyCompose"/>.</param>
/// <param name="Ambiguities">The plan-level questions choosing raised; never the per-unit ones it read.</param>
public sealed record PlanChoice(DeploymentPlanKind? Shape, string? ComposePath, IReadOnlyList<Ambiguity> Ambiguities);

/// <summary>
/// Chooses <see cref="DetectionResult.PlanShape"/> from a set of deployables (research §6.1 step 10).
/// A pure function of the deployables, so it runs twice: once in detection, over the override-free
/// result, and again in <see cref="DetectionOverrides.Apply"/>, over the deployables the user's answers
/// leave.
/// </summary>
/// <remarks>
/// The first pipeline chose the shape once, before overrides, and nothing chose it again: the user
/// answered "which website is the one you deploy" and the plan went on saying it was waiting for the
/// answer; turning off a full-stack app's server left a full-stack plan with no server in it.
/// </remarks>
public static class DetectionPlan
{
    /// <summary>
    /// Two candidates for one role whose confidences are at least this far apart are not a question:
    /// the stronger one deploys (research §6.1 step 11(a)).
    /// </summary>
    public const double CompetingConfidenceGap = 0.2;

    /// <summary>The reason on the question two websites of similar confidence raise.</summary>
    public const string MoreThanOneWebsite = "more than one website could be the one you deploy";

    /// <summary>The reason on the question two servers of similar confidence raise.</summary>
    public const string MoreThanOneServer = "more than one server could be the one you deploy";

    /// <summary>
    /// The plan for <paramref name="deployables"/>.
    /// </summary>
    /// <param name="deployables">The deployables, in result order.</param>
    /// <param name="units">Every unit of the result: says which deployables are an example or have no app behind them.</param>
    /// <param name="ambiguities">The questions already open; an open role question keeps a plan of two or more waiting.</param>
    /// <param name="chosenByUser">App roots the user said deploy (<c>deploy=true</c>): each is the answer for its role.</param>
    /// <param name="composeCovering">
    /// The compose file that builds every one of the plan's members as its own service, or null. Only
    /// asked when the plan has two or more members.
    /// </param>
    public static PlanChoice Choose(
        IReadOnlyList<DeployableUnit> deployables,
        IReadOnlyList<Unit> units,
        IReadOnlyList<Ambiguity> ambiguities,
        IReadOnlySet<string> chosenByUser,
        Func<IReadOnlyList<DeployableUnit>, string?> composeCovering)
    {
        ArgumentNullException.ThrowIfNull(deployables);
        ArgumentNullException.ThrowIfNull(units);
        ArgumentNullException.ThrowIfNull(ambiguities);
        ArgumentNullException.ThrowIfNull(chosenByUser);
        ArgumentNullException.ThrowIfNull(composeCovering);

        var members = Members(deployables, units, chosenByUser);
        if (members.Count == 0)
            return new PlanChoice(null, null, []);
        if (members.Count == 1)
            return new PlanChoice(DeploymentPlanKind.CoolifySingle, null, []);

        // A confidence-0 placeholder (its matches disagreed on the role) would otherwise lose to any
        // detected website and vanish from the plan without a word. Until its role is answered, the
        // plan cannot be chosen: the role question already open says why.
        if (members.Any(d => ambiguities.Any(a => a.Field == SpecOverrideFields.Role && SamePath(a.UnitPath, d.AppRoot))))
            return new PlanChoice(DeploymentPlanKind.Default, null, []);

        if (composeCovering(members) is { } composePath)
            return new PlanChoice(DeploymentPlanKind.CoolifyCompose, composePath, []);

        var asked = new List<Ambiguity>();
        var askedAboutServer = new List<Ambiguity>();
        var server = ChooseOne(members, UnitRole.Server, chosenByUser, MoreThanOneServer, askedAboutServer);
        // A server that builds and serves its own SPA is the app's website as well; another website in
        // the repository is a different app. iDaara.Server serves ../idaara.client, and the plan paired it
        // with idaara.website.client, a separate site that never calls it. A website the user chose is kept.
        var website = server is not null && ServesOwnWebsite(server, units)
                      && !members.Any(d => d.Role == UnitRole.Website && chosenByUser.Contains(d.AppRoot))
            ? null
            : ChooseOne(members, UnitRole.Website, chosenByUser, MoreThanOneWebsite, asked);
        asked.AddRange(askedAboutServer);
        if (asked.Count > 0)
            return new PlanChoice(DeploymentPlanKind.Default, null, asked);

        if (website is null || server is null)
            return new PlanChoice(DeploymentPlanKind.CoolifySingle, null, []);

        if (website.AppRoot != server.AppRoot)
            return new PlanChoice(DeploymentPlanKind.CoolifyFullStack, null, []);

        // Two parts on two origins need two directories; a website and a server in one are one app
        // DeployAt cannot split yet, and "full stack" would deploy the directory twice. Say which.
        var where = website.AppRoot.Length == 0 ? "the repository root" : website.AppRoot;
        var candidates = new[] { website.ManifestPath ?? website.AppRoot, server.ManifestPath ?? server.AppRoot }
            .Distinct(StringComparer.Ordinal)
            .OrderBy(c => c, StringComparer.Ordinal)
            .ToArray();
        return new PlanChoice(DeploymentPlanKind.Default, null,
        [
            new Ambiguity(SpecOverrideFields.Deploy, RepositoryPath.Root, candidates,
                $"a website and a server are both in {where}, and DeployAt cannot deploy one directory as two parts yet"),
        ]);
    }

    /// <summary>
    /// The websites and servers that may shape a plan without the user saying so. Left out — still
    /// deployables, which a <c>deploy=true</c> brings in — are those under an examples-style directory
    /// and those with no app DeployAt detected behind them (a Dockerfile alone): a real app beside them
    /// is what the repository deploys. When nothing else is left, they are the plan.
    /// </summary>
    public static IReadOnlyList<DeployableUnit> Members(
        IReadOnlyList<DeployableUnit> deployables, IReadOnlyList<Unit> units, IReadOnlySet<string> chosenByUser)
    {
        var primary = deployables.Where(d => d.Role is UnitRole.Website or UnitRole.Server).ToList();
        var settled = primary.Where(d => !Tentative(d, units, chosenByUser)).ToList();
        return settled.Count > 0 ? settled : primary;
    }

    /// <summary>
    /// Whether <paramref name="server"/>'s project builds a website as part of itself (an ASP.NET SPA
    /// template's <c>SpaRoot</c>), so the server serves that website's pages.
    /// </summary>
    public static bool ServesOwnWebsite(DeployableUnit server, IReadOnlyList<Unit> units) =>
        server.Role == UnitRole.Server
        && server.ManifestPath is { } manifest
        && units.Any(u => SamePath(u.BuiltByManifest, manifest));

    private static bool Tentative(DeployableUnit deployable, IReadOnlyList<Unit> units, IReadOnlySet<string> chosenByUser)
    {
        if (chosenByUser.Contains(deployable.AppRoot) || deployable.Confidence >= 1)
            return false;
        var there = units.Where(u => SamePath(u.AppRoot, deployable.AppRoot)).ToList();
        return there.Count == 0
               || there.Any(u => u.InExampleDirectory)
               || there.All(u => u.Kind is not (UnitKind.Application or UnitKind.Unknown));
    }

    /// <summary>
    /// The one deployable of <paramref name="role"/> the plan uses. The user's choice is the answer;
    /// otherwise candidates within <see cref="CompetingConfidenceGap"/> of the strongest are a question
    /// (fixture 3), and weaker ones are not asked about at all.
    /// </summary>
    private static DeployableUnit? ChooseOne(
        IReadOnlyList<DeployableUnit> members, UnitRole role, IReadOnlySet<string> chosenByUser, string reason, List<Ambiguity> asked)
    {
        var group = members
            .Where(d => d.Role == role)
            .OrderByDescending(d => d.Confidence)
            .ThenBy(d => d.AppRoot, StringComparer.Ordinal)
            .ThenBy(d => d.ManifestPath ?? string.Empty, StringComparer.Ordinal)
            .ToList();
        if (group.Count == 0)
            return null;

        var chosen = group.Where(d => chosenByUser.Contains(d.AppRoot)).ToList();
        // The user's answer first; failing one, the repository's own deploy config naming one of them.
        if (chosen.Count == 0)
            chosen = group.Where(d => d.NamedByDeployConfig).ToList();
        var contenders = chosen.Count > 0
            ? chosen
            // The epsilon keeps 0.5 - 0.3, which is 0.19999999999999998 in binary, on the side of "apart".
            : group.Where(d => group[0].Confidence - d.Confidence < CompetingConfidenceGap - 1e-9).ToList();
        if (contenders.Count == 1)
            return contenders[0];

        var candidates = contenders.Select(d => d.AppRoot).Distinct(StringComparer.Ordinal).ToList();
        if (candidates.Count == 1)
            candidates = contenders.Select(d => d.ManifestPath ?? d.AppRoot).Distinct(StringComparer.Ordinal).ToList();
        candidates.Sort(StringComparer.Ordinal);
        asked.Add(new Ambiguity(SpecOverrideFields.Deploy, RepositoryPath.Root, candidates, reason));
        return null;
    }

    private static bool SamePath(string? a, string? b) =>
        string.Equals(RepositoryPath.Normalize(a) ?? a, RepositoryPath.Normalize(b) ?? b, StringComparison.Ordinal);
}
