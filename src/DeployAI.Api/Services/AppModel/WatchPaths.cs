using DeployAI.Core.AppSpec;
using DeployAI.Core.Deployments;
using DeployAI.Data.Entities;

namespace DeployAI.Api.Services.AppModel;

/// <summary>What one deploy target's build can read, as repository path prefixes.</summary>
/// <param name="Prefixes">Folders (no trailing slash) and single files the build reads, beside the shared root files.</param>
/// <param name="Everything">True when any change can affect the build; such a target is never skipped.</param>
/// <param name="Describe">The watched place in the user's words, e.g. <c>api/</c>.</param>
public sealed record WatchSet(IReadOnlyList<string> Prefixes, bool Everything, string Describe);

/// <summary>Whether a push affects a target, and the plain reason either way.</summary>
public sealed record WatchDecision(bool Affected, string Reason);

/// <summary>
/// Watch paths (plan item 3.46; doc 14 §3.2 and §0.2 "Monorepo triggers"): a push rebuilds only the deploy
/// targets whose build can see what it changed. Pure: it reads stored config and the push's file list.
/// </summary>
/// <remarks>
/// <para>
/// The watch set is everything the build can read — the build context, the Dockerfile, and the root files
/// a workspace or solution shares (lockfiles, workspace manifests, <c>Directory.Build.props</c>). That is
/// the reference closure the doc asks for without walking any references: a workspace member, or a .NET
/// project with a <c>ProjectReference</c> outside its folder, already builds from a wider context, so its
/// shared code is inside the set by construction.
/// </para>
/// <para>
/// Every doubt resolves to deploying. A root context or unit, a unit nobody has bound, a compose target
/// (one resource builds every service) all watch everything: a skip the user did not expect costs a
/// release that silently never happened, while a redundant rebuild costs a minute.
/// </para>
/// </remarks>
public static class WatchPaths
{
    private static readonly HashSet<string> SharedRootFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "package.json", "package-lock.json", "pnpm-lock.yaml", "pnpm-workspace.yaml", "yarn.lock", "bun.lock",
        "bun.lockb", "turbo.json", "nx.json", "Directory.Build.props", "Directory.Packages.props", "global.json",
        "NuGet.config", "go.work", "go.work.sum", "Cargo.toml", "Cargo.lock", "render.yaml", "Procfile",
        ".dockerignore"
    };

    /// <summary>What the build of a target with <paramref name="config"/>, deploying <paramref name="service"/>, can read.</summary>
    public static WatchSet For(DeployTargetConfig config, Service? service)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (config.IsComposeTarget)
        {
            return EverythingSet;
        }

        // An unbound unit is "could not tell where this app lives", never "it lives nowhere".
        if (service?.UnitPath is null)
        {
            return EverythingSet;
        }

        // Where the build runs: the decided build context, else — as the provider does when none was
        // decided — the target's root directory, else the unit. The unit is watched as well, in case the
        // context is narrower than it; any of them at the repository root means everything is read.
        var context = Normalize(config.BuildContextDirectory
            ?? (string.IsNullOrWhiteSpace(config.RootDirectory) ? service.UnitPath : config.RootDirectory));
        var unit = Normalize(service.UnitPath);
        if (context.Length == 0 || unit.Length == 0)
        {
            return EverythingSet;
        }

        var prefixes = new List<string> { context };
        var describe = context + "/";
        if (!IsUnder(unit, context))
        {
            prefixes.Add(unit);
            describe += " or " + unit + "/";
        }
        if (!string.IsNullOrWhiteSpace(config.DockerfilePath))
        {
            var dockerfile = Normalize(config.DockerfilePath);
            if (dockerfile.Length > 0 && !IsUnder(dockerfile, context))
            {
                prefixes.Add(dockerfile);
                describe += " or " + dockerfile;
            }
        }

        return new WatchSet(prefixes, false, describe);
    }

    /// <summary>Whether any of <paramref name="changedPaths"/> is something the build reads.</summary>
    public static WatchDecision Affected(WatchSet watchSet, IReadOnlyCollection<string> changedPaths)
    {
        ArgumentNullException.ThrowIfNull(watchSet);
        ArgumentNullException.ThrowIfNull(changedPaths);
        if (watchSet.Everything)
        {
            return new WatchDecision(true, "it builds from the whole repository");
        }

        foreach (var raw in changedPaths)
        {
            var path = Normalize(raw);
            if (path.Length == 0)
            {
                continue;
            }

            if (IsSharedRootFile(path))
            {
                return new WatchDecision(true, $"{path} changed, which every service builds from");
            }

            if (watchSet.Prefixes.Any(prefix => IsUnder(path, prefix)))
            {
                return new WatchDecision(true, $"{path} changed");
            }
        }

        return new WatchDecision(false, $"nothing under {watchSet.Describe} changed");
    }

    /// <summary>
    /// The affected targets plus every target whose service an affected service references, transitively,
    /// that has never deployed successfully: its address must exist before the service reading it starts. A
    /// service that references an affected one is not added — a change to the API's code does not change
    /// the API's address, so the website reading it has nothing new to pick up.
    /// </summary>
    public static IReadOnlyList<Guid> WithDependencies(
        IReadOnlyCollection<Guid> affectedDeployTargetIds,
        IReadOnlyList<DeployTarget> targets,
        IReadOnlyList<Service> services,
        IReadOnlySet<Guid> everDeployedTargetIds)
    {
        ArgumentNullException.ThrowIfNull(affectedDeployTargetIds);
        ArgumentNullException.ThrowIfNull(targets);
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(everDeployedTargetIds);

        var servicesById = services.ToDictionary(s => s.Id);
        var servicesByName = services
            .GroupBy(s => s.Name, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var targetsByService = targets
            .Where(t => t.ServiceId is not null)
            .GroupBy(t => t.ServiceId!.Value)
            .ToDictionary(g => g.Key, g => g.ToList());
        var targetsById = targets.ToDictionary(t => t.Id);

        var result = new List<Guid>();
        var seen = new HashSet<Guid>();
        var queue = new Queue<Guid>();
        foreach (var id in affectedDeployTargetIds)
        {
            if (seen.Add(id))
            {
                result.Add(id);
                queue.Enqueue(id);
            }
        }

        while (queue.Count > 0)
        {
            if (!targetsById.TryGetValue(queue.Dequeue(), out var target) ||
                target.ServiceId is not { } serviceId ||
                !servicesById.TryGetValue(serviceId, out var service) ||
                !StoredBindings.TryParse(service.EnvBindingsJson, out var bindings))
            {
                continue;
            }

            foreach (var name in ReferencedNames(bindings, service.Name))
            {
                if (!servicesByName.TryGetValue(name, out var dependency) ||
                    !targetsByService.TryGetValue(dependency.Id, out var dependencyTargets))
                {
                    continue;
                }

                foreach (var dependencyTarget in dependencyTargets)
                {
                    if (!everDeployedTargetIds.Contains(dependencyTarget.Id) && seen.Add(dependencyTarget.Id))
                    {
                        result.Add(dependencyTarget.Id);
                        queue.Enqueue(dependencyTarget.Id);
                    }
                }
            }
        }

        return result;
    }

    private static readonly WatchSet EverythingSet = new([], true, "the whole repository");

    private static IEnumerable<string> ReferencedNames(IReadOnlyList<EnvBinding> bindings, string self) =>
        bindings
            .Where(b => b.Source == ValueSource.Reference)
            .SelectMany(b => EnvReference.Parse(b.Value).Tokens)
            .Select(t => t.Name)
            .Where(name => !string.Equals(name, self, StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal);

    private static bool IsSharedRootFile(string path)
    {
        if (path.Contains('/'))
        {
            return false;
        }

        if (SharedRootFiles.Contains(path))
        {
            return true;
        }

        var lower = path.ToLowerInvariant();
        return lower.EndsWith(".sln", StringComparison.Ordinal) ||
               lower.EndsWith(".slnx", StringComparison.Ordinal) ||
               (lower.StartsWith("docker-compose", StringComparison.Ordinal) &&
                (lower.EndsWith(".yml", StringComparison.Ordinal) || lower.EndsWith(".yaml", StringComparison.Ordinal)));
    }

    private static bool IsUnder(string path, string prefix) =>
        string.Equals(path, prefix, StringComparison.Ordinal) ||
        path.StartsWith(prefix + "/", StringComparison.Ordinal);

    /// <summary>Repository-relative, forward slashes, no leading <c>./</c> or <c>/</c>, no trailing slash; root is <c>""</c>.</summary>
    private static string Normalize(string? path)
    {
        var value = (path ?? string.Empty).Trim().Replace('\\', '/');
        while (value.StartsWith("./", StringComparison.Ordinal))
        {
            value = value[2..];
        }

        value = value.Trim('/');
        return value == "." ? string.Empty : value;
    }
}
