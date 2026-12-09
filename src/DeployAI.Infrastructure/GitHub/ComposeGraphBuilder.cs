using System.Text.RegularExpressions;
using DeployAI.Core.Deployments.Adapters;
using DeployAI.Core.Deployments.Graph;
using DeployAI.Infrastructure.Adapters;

namespace DeployAI.Infrastructure.GitHub;

/// <summary>
/// Builds a <see cref="DeploymentGraph"/> from a repository's own compose file.
/// </summary>
/// <remarks>
/// <para>
/// This is the link that was missing. <see cref="DeploymentGraph"/>, its transforms,
/// <c>ComposeGenerator</c> and <c>CoolifyComposePlanner</c> were written, tested, and reachable
/// from nothing, because no production code ever built a graph — so the framework-agnostic
/// deployment path existed only in its own tests while the shipping path stayed keyed to
/// Angular + .NET.
/// </para>
/// <para>
/// Deliberately pure: the caller assembles <see cref="RepositorySignals"/> for each build context
/// (which is I/O) and hands them in. That keeps the rules here testable against a compose file
/// and a dictionary, and it is why the reel-hub shape could be pinned before any of it ran
/// against GitHub.
/// </para>
/// </remarks>
public static class ComposeGraphBuilder
{
    /// <summary>Images whose presence names the service, since no adapter inspects a pulled image.</summary>
    private static readonly (string Fragment, ServiceCapability Capability)[] KnownImages =
    [
        ("postgres", ServiceCapability.Database),
        ("mysql", ServiceCapability.Database),
        ("mariadb", ServiceCapability.Database),
        ("mongo", ServiceCapability.Database),
        ("redis", ServiceCapability.Cache),
        ("keydb", ServiceCapability.Cache),
        ("valkey", ServiceCapability.Cache),
        ("memcached", ServiceCapability.Cache)
    ];

    /// <summary>
    /// <see cref="Build(ComposeFile, IReadOnlyDictionary{string, RepositorySignals}, IReadOnlyList{IFrameworkAdapter})"/>
    /// with each service's build context replaced by the caller's already-resolved one, keyed by
    /// service name. A service missing from the map keeps the context the file wrote.
    /// </summary>
    /// <remarks>
    /// Plan item 1.34 (D13). The file writes contexts relative to itself; this builder's own rule
    /// (<see cref="NormalizeContext"/>) only tidies spelling, so a nested file's <c>build: .</c> became
    /// the repository root. The caller that knows where the file is resolves them, and this keeps
    /// building from what it is handed.
    /// </remarks>
    public static DeploymentGraph Build(
        ComposeFile compose,
        IReadOnlyDictionary<string, string> contextsByService,
        IReadOnlyDictionary<string, RepositorySignals> signalsByDirectory,
        IReadOnlyList<IFrameworkAdapter> adapters)
    {
        var resolved = compose with
        {
            Services = compose.Services
                .Select(service => service.BuildContext is not null
                                   && contextsByService.TryGetValue(service.Name, out var context)
                    // The root is "" in repository form, and an empty context reads below as "this
                    // service is pulled, not built" — "." keeps it built and normalises to "".
                    ? service with { BuildContext = context.Length == 0 ? "." : context }
                    : service)
                .ToList()
        };
        return Build(resolved, signalsByDirectory, adapters);
    }

    public static DeploymentGraph Build(
        ComposeFile compose,
        IReadOnlyDictionary<string, RepositorySignals> signalsByDirectory,
        IReadOnlyList<IFrameworkAdapter> adapters)
    {
        // A file that could not be read describes nothing. The caller checks IsInconclusive and
        // says so; returning a confident empty graph here would be the absence bug in miniature.
        if (compose.IsInconclusive)
        {
            return DeploymentGraph.Empty;
        }

        var graph = DeploymentGraph.Empty;
        foreach (var service in compose.Services)
        {
            graph = graph.WithService(BuildNode(service, signalsByDirectory, adapters));
        }

        foreach (var service in compose.Services)
        {
            foreach (var dependency in service.DependsOn)
            {
                var target = compose.Services.FirstOrDefault(s =>
                    string.Equals(s.Name, dependency, StringComparison.OrdinalIgnoreCase));

                // A dependency that declares a healthcheck can be waited on properly; one that
                // does not can only be waited on for "started", which is what lets an API reach a
                // database that is up but not yet accepting connections.
                graph = graph.WithEdge(new DependsOnEdge(
                    service.Name,
                    dependency,
                    HealthGated: target?.HasHealthcheck ?? false));
            }
        }

        return graph;
    }

    private static ServiceNode BuildNode(
        ComposeService service,
        IReadOnlyDictionary<string, RepositorySignals> signalsByDirectory,
        IReadOnlyList<IFrameworkAdapter> adapters)
    {
        var volumes = service.Volumes
            .Select(volume => new VolumeMount(volume.Name, volume.MountPath))
            .ToList();

        if (!string.IsNullOrWhiteSpace(service.Image) && string.IsNullOrWhiteSpace(service.BuildContext))
        {
            return new ServiceNode(
                service.Name,
                CapabilityForImage(service.Image),
                ServiceSource.FromImage(service.Image),
                Ports: service.ExposedPorts,
                Volumes: volumes,
                Command: service.Command);
        }

        var node = BuildNodeForDirectory(
            service.Name,
            service.BuildContext,
            signalsByDirectory,
            adapters,
            service.ExposedPorts);

        // Compose's own `dockerfile:` key names the file the build uses, and it is regularly not
        // `Dockerfile` in the context root — reel-hub builds its api from the repository root with
        // `dockerfile: ReelHub.Server/Dockerfile`. Whatever the adapter would have written, the
        // repository has already answered, so the node carries the repository's path and no
        // content of ours.
        if (!string.IsNullOrWhiteSpace(service.DockerfilePath))
        {
            node = node with
            {
                Source = node.Source with
                {
                    Dockerfile = new DockerfileSpec(
                        Content: null,
                        ExistingPath: service.DockerfilePath!.Replace('\\', '/').TrimStart('/'),
                        ExposedPort: node.Source.Dockerfile?.ExposedPort
                                     ?? (service.ExposedPorts.Count > 0 ? service.ExposedPorts[0] : DefaultServicePort))
                }
            };
        }

        // The compose file is evidence about *this service*; the adapter only ever saw a
        // directory, and two services can build from one directory (api and worker do).
        var capabilities = ResolveCapabilities(service, node.Capabilities);

        return node with
        {
            Capabilities = capabilities,
            // A worker takes no inbound traffic, so it keeps no port even though the adapter that
            // built the node offered one: the generator would otherwise expose 8080 on a service
            // that never listens, and the deployment would look like it had two APIs.
            Ports = service.ExposedPorts.Count > 0
                ? service.ExposedPorts
                : capabilities.HasCapability(ServiceCapability.Worker) ? [] : node.ListenPorts,
            Volumes = volumes.Count > 0 ? volumes : node.VolumeMounts,
            Command = service.Command ?? node.Command
        };
    }

    /// <summary>
    /// The node for one build context: whichever adapter claims the directory most confidently
    /// builds it, and nothing does when none of them recognises it.
    /// </summary>
    /// <remarks>
    /// Public because the setup path has no compose file to read and still has to reach the same
    /// answer for the same directory. A second copy of the ranking would drift — and would drift
    /// invisibly, since both copies produce a plausible node and only the Dockerfile inside it
    /// would differ.
    /// </remarks>
    /// <param name="declaredPorts">Ports the caller already knows this service listens on
    /// (compose's <c>expose</c>); empty when only the directory is known.</param>
    public static ServiceNode BuildNodeForDirectory(
        string serviceId,
        string? buildContext,
        IReadOnlyDictionary<string, RepositorySignals> signalsByDirectory,
        IReadOnlyList<IFrameworkAdapter> adapters,
        IReadOnlyList<int>? declaredPorts = null)
    {
        var directory = NormalizeContext(buildContext);
        signalsByDirectory.TryGetValue(directory, out var signals);
        signals ??= new RepositorySignals(directory);

        var claim = adapters
            .Select(adapter => (Adapter: adapter, Detection: adapter.Detect(signals)))
            .Where(candidate => candidate.Detection is not null)
            .OrderByDescending(candidate => candidate.Detection!.Confidence)
            .FirstOrDefault();

        var node = claim.Adapter is not null
            ? claim.Adapter.CreateServiceNode(serviceId, signals)
            // Nothing claimed it, and the service still exists. A node with no framework builds
            // from its own context; what it cannot get is a *generated* Dockerfile, which is a
            // separate answer from "this service is not here".
            : UnclaimedNode(serviceId, directory, signals, declaredPorts ?? []);

        // An adapter derives the context from the signals it was handed, which is the same
        // directory — but the graph's contract is that it is normalised, and only here is that
        // guaranteed.
        return node with { Source = node.Source with { BuildContext = directory } };
    }

    /// <summary>
    /// The node for a build context no adapter recognised.
    /// </summary>
    /// <remarks>
    /// The distinction that matters here is between a directory DeployAI cannot write a Dockerfile
    /// for and one that cannot be built at all. A repository that brought its own Dockerfile is in
    /// the first group and deploys perfectly well; losing that makes the readiness evaluator refuse
    /// it and tell the user to add a file that is already sitting there. Mirqab is the shape that
    /// does it — a root-context Dockerfile with its source three levels down, so no csproj is where
    /// <see cref="DotnetAdapter"/> looks.
    /// </remarks>
    private static ServiceNode UnclaimedNode(
        string serviceId,
        string directory,
        RepositorySignals signals,
        IReadOnlyList<int> composePorts)
    {
        if (!signals.HasDockerfile)
        {
            return new ServiceNode(serviceId, ServiceCapability.HttpService, ServiceSource.FromBuild(directory));
        }

        // Compose's own `expose` wins: it is what this deployment actually routes to, while the
        // Dockerfile's EXPOSE only describes the image. 8080 is the last resort, and only reached
        // when neither says anything.
        var port = composePorts.Count > 0
            ? composePorts[0]
            : ReadExposedPort(signals.DockerfileContent) ?? DefaultServicePort;

        return new ServiceNode(
            serviceId,
            ServiceCapability.HttpService,
            // Content stays null: DeployAI did not write this Dockerfile and must not claim it can
            // regenerate it. ExistingPath is what says "there is one, and it is not ours".
            ServiceSource.FromBuild(directory, new DockerfileSpec(Content: null, ExistingPath: "Dockerfile", ExposedPort: port)),
            Ports: [port]);
    }

    private const int DefaultServicePort = 8080;

    /// <summary>The first port a Dockerfile declares with EXPOSE; null when it declares none.</summary>
    private static int? ReadExposedPort(string? dockerfile)
    {
        if (string.IsNullOrWhiteSpace(dockerfile))
        {
            return null;
        }

        var match = Regex.Match(dockerfile, @"^\s*EXPOSE\s+(\d+)", RegexOptions.Multiline | RegexOptions.IgnoreCase);
        return match.Success && int.TryParse(match.Groups[1].Value, out var port) ? port : null;
    }

    /// <summary>
    /// A built service that exposes no port and carries its own command is not serving traffic,
    /// whatever the adapter concluded from the directory. reel-hub builds its API and its worker
    /// from the same csproj, so directory-level detection cannot tell them apart and the compose
    /// file can.
    /// </summary>
    private static ServiceCapability ResolveCapabilities(ComposeService service, ServiceCapability detected) =>
        service.ExposedPorts.Count == 0 && !string.IsNullOrWhiteSpace(service.Command)
            ? ServiceCapability.Worker
            : detected;

    private static ServiceCapability CapabilityForImage(string image)
    {
        foreach (var (fragment, capability) in KnownImages)
        {
            if (image.Contains(fragment, StringComparison.OrdinalIgnoreCase))
            {
                return capability;
            }
        }

        // An unrecognised image is still something that runs and may answer requests. Guessing
        // HttpService keeps it deployable; guessing nothing would drop it from every loop.
        return ServiceCapability.HttpService;
    }

    /// <summary>
    /// Compose contexts are written relative to the compose file (<c>./server</c>, <c>./</c>);
    /// every layout in DeployAI is repository-relative with no leading or trailing slash.
    /// </summary>
    /// <remarks>
    /// Public because the caller that fetches signals has to key its dictionary by exactly what
    /// this produces. Two copies of the rule would mean the dictionary is filled under one
    /// spelling and read under another, and every service would silently lose its framework —
    /// a failure that looks like "no adapter claimed it" rather than like a mismatch.
    /// </remarks>
    public static string NormalizeContext(string? context)
    {
        var trimmed = (context ?? string.Empty).Trim().Replace('\\', '/');
        if (trimmed.StartsWith("./", StringComparison.Ordinal))
        {
            trimmed = trimmed[2..];
        }

        return trimmed.Trim('/') == "." ? string.Empty : trimmed.Trim('/');
    }
}
