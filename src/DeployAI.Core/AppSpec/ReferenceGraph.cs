namespace DeployAI.Core.AppSpec;

/// <summary>
/// The order to bring an <see cref="AppSpec"/>'s resources up in, and every reference cycle that
/// had to be broken to get it. Each broken cycle lists its members with the one deployed first at
/// the head.
/// </summary>
public sealed record ReferenceOrder(
    IReadOnlyList<string> Order,
    IReadOnlyList<IReadOnlyList<string>> BrokenCycles);

/// <summary>
/// Orders an <see cref="AppSpec"/> by the references between its services (doc 14 §2.2): a service
/// whose env references another comes after it, so the address it needs exists first.
/// </summary>
public static class ReferenceGraph
{
    /// <summary>
    /// Datastores first, by name; then services by Kahn's algorithm over the edges "A references B".
    /// Ties are broken by kind rank — Private, Web, Worker, Cron, Static — then by name, which keeps
    /// the server-before-website order the role rank gave before plan item 3.10, when the API's
    /// <c>DeployOrder</c> started ordering every run with this. A cycle is broken at its best-ranked
    /// member and reported, never thrown: a website that reads <c>${{api.PUBLIC_URL}}</c> while the API's CORS reads <c>${{web.PUBLIC_ORIGINS}}</c> is the
    /// normal split-origin shape, not an error. Self references, references to unknown names and
    /// malformed tokens add no edge (the <see cref="AppSpecValidator"/> reports those).
    /// </summary>
    public static ReferenceOrder Order(AppSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);

        var datastoreNames = spec.Datastores
            .Select(d => d.Name ?? string.Empty)
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();
        var datastoreSet = new HashSet<string>(datastoreNames, StringComparer.Ordinal);

        // First occurrence of a name wins; a name shared with a datastore is already placed.
        var services = new Dictionary<string, ServiceSpec>(StringComparer.Ordinal);
        foreach (var service in spec.Services)
        {
            var name = service.Name ?? string.Empty;
            if (!datastoreSet.Contains(name))
            {
                services.TryAdd(name, service);
            }
        }

        var dependencies = services.ToDictionary(
            pair => pair.Key,
            pair => DependenciesOf(pair.Value, services),
            StringComparer.Ordinal);

        var order = new List<string>(datastoreNames);
        var brokenCycles = new List<IReadOnlyList<string>>();
        var placed = new HashSet<string>(StringComparer.Ordinal);
        var remaining = new SortedSet<string>(services.Keys, new RankComparer(services));

        while (remaining.Count > 0)
        {
            // SortedSet iterates in (rank, name) order, so the first ready node is the best one.
            var next = remaining.FirstOrDefault(name => dependencies[name].All(placed.Contains));
            if (next is null)
            {
                var cycle = SourceCycle(remaining, dependencies);
                brokenCycles.Add(cycle);
                next = cycle[0];
            }

            remaining.Remove(next);
            placed.Add(next);
            order.Add(next);
        }

        return new ReferenceOrder(order, brokenCycles);
    }

    private static HashSet<string> DependenciesOf(ServiceSpec service, IReadOnlyDictionary<string, ServiceSpec> services)
    {
        var dependencies = new HashSet<string>(StringComparer.Ordinal);
        foreach (var binding in service.Env ?? [])
        {
            if (binding.Source != ValueSource.Reference)
            {
                continue;
            }

            foreach (var token in EnvReference.Parse(binding.Value).Tokens)
            {
                if (token.Name != service.Name && services.ContainsKey(token.Name))
                {
                    dependencies.Add(token.Name);
                }
            }
        }

        return dependencies;
    }

    /// <summary>
    /// With no node ready, every remaining node waits on another remaining node, so at least one
    /// strongly connected component waits on nothing outside itself. Breaking any other cycle first
    /// would deploy a service before something it needs that is not part of its cycle; this returns
    /// the best-ranked such source component, its members in rank order.
    /// </summary>
    private static IReadOnlyList<string> SourceCycle(
        SortedSet<string> remaining,
        IReadOnlyDictionary<string, HashSet<string>> dependencies)
    {
        var reach = remaining.ToDictionary(
            name => name,
            name => Reachable(name, remaining, dependencies),
            StringComparer.Ordinal);

        foreach (var candidate in remaining)
        {
            var component = reach[candidate].Where(other => reach[other].Contains(candidate)).ToHashSet(StringComparer.Ordinal);
            if (reach[candidate].All(component.Contains))
            {
                return remaining.Where(component.Contains).ToList();
            }
        }

        // Unreachable: a finite graph always has a source component. Fall back rather than throw.
        return [remaining.Min!];
    }

    private static HashSet<string> Reachable(
        string start,
        SortedSet<string> remaining,
        IReadOnlyDictionary<string, HashSet<string>> dependencies)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal) { start };
        var stack = new Stack<string>([start]);
        while (stack.Count > 0)
        {
            foreach (var next in dependencies[stack.Pop()])
            {
                if (remaining.Contains(next) && seen.Add(next))
                {
                    stack.Push(next);
                }
            }
        }

        return seen;
    }

    private static int KindRank(ServiceKind kind) => kind switch
    {
        ServiceKind.Private => 0,
        ServiceKind.Web => 1,
        ServiceKind.Worker => 2,
        ServiceKind.Cron => 3,
        ServiceKind.Static => 4,
        _ => 5
    };

    private sealed class RankComparer(IReadOnlyDictionary<string, ServiceSpec> services) : IComparer<string>
    {
        public int Compare(string? x, string? y)
        {
            var byRank = KindRank(services[x!].Kind).CompareTo(KindRank(services[y!].Kind));
            return byRank != 0 ? byRank : string.CompareOrdinal(x, y);
        }
    }
}
