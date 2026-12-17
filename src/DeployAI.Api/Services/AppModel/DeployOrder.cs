using DeployAI.Core.AppSpec;
using DeployAI.Core.Deployments;
using DeployAI.Core.Providers;
using DeployAI.Data.Entities;

namespace DeployAI.Api.Services.AppModel;

/// <summary>The order a run's deploy targets go in, and every reference cycle broken to get it.</summary>
/// <param name="DeployTargetIds">The run's deploy target ids, first to deploy first.</param>
/// <param name="BrokenCycles">Each broken cycle's service names, in deploy order: the head deploys first.</param>
public sealed record DeployOrderResult(
    IReadOnlyList<Guid> DeployTargetIds,
    IReadOnlyList<IReadOnlyList<string>> BrokenCycles);

/// <summary>
/// Orders one run's deploy targets by the references between their services (plan item 3.10; doc 14 §2.2),
/// using <see cref="ReferenceGraph.Order"/> over the bindings plan item 3.9 stored. Pure: it reads no
/// repository and no provider, so the order is decided at trigger time from what the database holds.
/// </summary>
/// <remarks>
/// <para>
/// This replaced a rank of role and provider name (server, then website, ties by target id), which knew
/// nothing about what a service reads: a worker that reads the API's private address could deploy first by
/// id and start against an address that did not exist yet.
/// </para>
/// <para>
/// Where nothing is known — a first deploy before any bindings are stored, a target with no service, a kind
/// or bindings that do not parse — the kind is derived from the target's role, so the old order holds:
/// server before website. A website whose service is <see cref="ServiceKind.Web"/> (server-rendered) is
/// ranked as <see cref="ServiceKind.Static"/> here, because Web ties with the server and the tie would then
/// fall to the service names; the kind only breaks ties, a reference still decides.
/// </para>
/// </remarks>
public static class DeployOrder
{
    /// <summary>
    /// Prefix of the stand-in names given to run targets that belong to no service. Reference names cannot
    /// contain it (<see cref="EnvReference.NamePattern"/>), so nothing can reference a stand-in, and it sorts
    /// after every real name, so at an equal kind those targets follow the services, by id.
    /// </summary>
    private const string StandInPrefix = "~target-";

    public static DeployOrderResult Order(
        IReadOnlyList<DeployTarget> targets,
        IReadOnlyList<Service> services,
        IReadOnlyList<Guid> deployTargetIdsInRun)
    {
        ArgumentNullException.ThrowIfNull(targets);
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(deployTargetIdsInRun);

        var targetsById = targets.ToDictionary(t => t.Id);
        var servicesById = services.ToDictionary(s => s.Id);
        var runTargets = deployTargetIdsInRun
            .Distinct()
            .Select(id => targetsById[id])
            .OrderBy(t => t.Id)
            .ToList();

        var specs = new List<ServiceSpec>();
        var targetsByName = new Dictionary<string, List<Guid>>(StringComparer.Ordinal);
        var realNames = new HashSet<string>(StringComparer.Ordinal);

        foreach (var group in runTargets
                     .Where(t => t.ServiceId is { } id && servicesById.ContainsKey(id))
                     .GroupBy(t => t.ServiceId!.Value))
        {
            var service = servicesById[group.Key];
            var first = group.First();
            if (!targetsByName.TryAdd(service.Name, group.Select(t => t.Id).ToList()))
            {
                // A second service under a name already placed would be dropped by the graph; its targets
                // are placed as targets with no service instead.
                continue;
            }

            realNames.Add(service.Name);
            specs.Add(new ServiceSpec(
                service.Name,
                KindOf(service, first),
                service.UnitPath,
                StoredBindings.TryParse(service.EnvBindingsJson, out var bindings) ? bindings : []));
        }

        var placed = targetsByName.Values.SelectMany(ids => ids).ToHashSet();
        var standIn = 0;
        foreach (var target in runTargets.Where(t => !placed.Contains(t.Id)))
        {
            var name = $"{StandInPrefix}{standIn++:D6}";
            targetsByName[name] = [target.Id];
            specs.Add(new ServiceSpec(name, FallbackKind(target), null, []));
        }

        var graph = ReferenceGraph.Order(new Core.AppSpec.AppSpec("production", EnvironmentKind.Production, specs, []));
        var ordered = graph.Order.SelectMany(name => targetsByName[name]).ToList();
        var position = graph.Order
            .Select((name, index) => (name, index))
            .ToDictionary(x => x.name, x => x.index, StringComparer.Ordinal);

        var cycles = graph.BrokenCycles
            .Select(cycle => (IReadOnlyList<string>)cycle
                .Where(realNames.Contains)
                .OrderBy(name => position[name])
                .ToList())
            .Where(cycle => cycle.Count > 1)
            .ToList();

        return new DeployOrderResult(ordered, cycles);
    }

    /// <summary>The deploy-log line for one broken cycle; <paramref name="members"/> in deploy order.</summary>
    public static string CycleLine(IReadOnlyList<string> members)
    {
        ArgumentNullException.ThrowIfNull(members);
        if (members.Count == 2)
        {
            return $"{members[0]} and {members[1]} read each other's addresses, so DeployAt deploys {members[0]} first; " +
                   $"on a first deploy {members[0]} picks up {members[1]}'s address from its next deploy.";
        }

        var named = string.Join(", ", members.Take(members.Count - 1)) + " and " + members[^1];
        return $"{named} read each other's addresses, so DeployAt deploys {members[0]} first; " +
               $"on a first deploy {members[0]} picks up the others' addresses from its next deploy.";
    }

    private static ServiceKind KindOf(Service service, DeployTarget target)
    {
        if (!ServiceKindValues.TryParse(service.Kind, out var kind))
        {
            return FallbackKind(target);
        }

        return kind == ServiceKind.Web && IsRole(target, DeploymentPartRoles.Website) ? ServiceKind.Static : kind;
    }

    /// <summary>
    /// The kind a target ranks as when its service tells nothing: server before website, as the role rank
    /// did. A target with neither role keeps where the old rank put it: a Railway target with the servers,
    /// a Vercel one with the websites, anything else between them. Between is <see cref="ServiceKind.Worker"/>,
    /// the only kinds ranked between Web and Static being Worker and Cron; <see cref="ServiceKind.Private"/>
    /// would rank it ahead of every server.
    /// </summary>
    private static ServiceKind FallbackKind(DeployTarget target)
    {
        if (IsRole(target, DeploymentPartRoles.Server))
        {
            return ServiceKind.Web;
        }

        if (IsRole(target, DeploymentPartRoles.Website))
        {
            return ServiceKind.Static;
        }

        return ProviderNameValues.TryParse(target.ProviderName, out var provider) ? provider switch
        {
            ProviderName.Railway => ServiceKind.Web,
            ProviderName.Vercel => ServiceKind.Static,
            _ => ServiceKind.Worker
        } : ServiceKind.Worker;
    }

    private static bool IsRole(DeployTarget target, string role) =>
        string.Equals(DeployTargetConfig.Parse(target.ConfigJson).Role, role, StringComparison.OrdinalIgnoreCase);
}
