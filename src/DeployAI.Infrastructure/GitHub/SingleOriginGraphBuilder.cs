using DeployAI.Core.Deployments;
using DeployAI.Core.Deployments.Adapters;
using DeployAI.Core.Deployments.Graph;
using DeployAI.Core.Deployments.Graph.Transforms;

namespace DeployAI.Infrastructure.GitHub;

/// <summary>
/// Builds the single-origin deployment graph for a website + server plan, for a repository that
/// has no compose file yet.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="ComposeGraphBuilder"/> reads a graph out of a compose file the repository already
/// wrote. Setup is the other direction: the repository has nothing, and the plan's two parts are
/// the whole statement of what to deploy. Both reach a node the same way — through
/// <see cref="ComposeGraphBuilder.BuildNodeForDirectory"/> — so a directory is read identically
/// whichever path arrives at it.
/// </para>
/// <para>
/// The service ids are fixed, and deliberately: <c>nginx.conf</c> proxies to the API by service
/// name over the compose network, the existing readiness gate looks for <c>api</c> and <c>web</c>,
/// and every app already deployed from the templates runs containers with those names. Generating
/// different ones would rename the containers on the next deploy for no benefit.
/// </para>
/// </remarks>
public static class SingleOriginGraphBuilder
{
    public const string WebServiceId = "web";
    public const string ApiServiceId = "api";

    /// <summary>
    /// What the templates have always written. nginx's own default is 1 MB, which rejects real
    /// uploads with a 413 at the proxy before the API ever sees the request.
    /// </summary>
    public const string DefaultMaxBodySize = "25m";

    /// <param name="realtimePaths">Hub paths the API maps for itself (see <see cref="RealtimeEndpoints"/>).
    /// The proxy routed <c>/api</c> and nothing else, so a hub anywhere else fell through to the
    /// SPA's index.html — a 200 with HTML, which no client reports as an error.</param>
    /// <param name="apiEnvironment">Settings the API reads from its environment. A compose container
    /// receives only the variables its compose file names; without these the api service starts
    /// with none of its configuration.</param>
    public static DeploymentGraph Build(
        DeploymentPlanPart websitePart,
        DeploymentPlanPart serverPart,
        IReadOnlyDictionary<string, RepositorySignals> signalsByDirectory,
        IReadOnlyList<IFrameworkAdapter> adapters,
        IReadOnlyCollection<string>? realtimePaths = null,
        IReadOnlyList<DetectedEnvVar>? apiEnvironment = null) =>
        Build(websitePart.RootDirectory ?? string.Empty, serverPart.RootDirectory ?? string.Empty,
            signalsByDirectory, adapters, realtimePaths, apiEnvironment);

    /// <summary>
    /// The same graph from two build contexts rather than two plan parts. The contexts come from
    /// detection (plan item 1.32): the plan part's root is where the user pointed, which for an API
    /// whose sibling projects sit beside it (D14) is not where it can be built from.
    /// </summary>
    /// <param name="realtimePaths">Hub paths the API maps for itself (see <see cref="RealtimeEndpoints"/>).
    /// The proxy routed <c>/api</c> and nothing else, so a hub anywhere else fell through to the
    /// SPA's index.html — a 200 with HTML, which no client reports as an error.</param>
    /// <param name="apiEnvironment">Settings the API reads from its environment. A compose container
    /// receives only the variables its compose file names; without these the api service starts
    /// with none of its configuration.</param>
    public static DeploymentGraph Build(
        string webContext,
        string apiContext,
        IReadOnlyDictionary<string, RepositorySignals> signalsByDirectory,
        IReadOnlyList<IFrameworkAdapter> adapters,
        IReadOnlyCollection<string>? realtimePaths = null,
        IReadOnlyList<DetectedEnvVar>? apiEnvironment = null)
    {
        var api = ComposeGraphBuilder.BuildNodeForDirectory(
            ApiServiceId, apiContext, signalsByDirectory, adapters);
        if (apiEnvironment is { Count: > 0 })
        {
            api = api with { EnvRequirements = apiEnvironment };
        }

        var graph = DeploymentGraph.Empty
            .WithService(ComposeGraphBuilder.BuildNodeForDirectory(
                WebServiceId, webContext, signalsByDirectory, adapters))
            .WithService(api);

        var apiPrefix = SingleOriginTransform.DefaultPathPrefix;
        var hubs = realtimePaths ?? [];

        // A hub under /api is already reached by the /api route; that route only needs the upgrade.
        var hubUnderApi = hubs.Any(path => path.StartsWith(apiPrefix + "/", StringComparison.OrdinalIgnoreCase));

        // A no-op when the pair is ambiguous — which is why the caller must check rather than
        // assume. An un-transformed graph has no ingress and no proxy route: it would render a
        // compose file that deploys green and answers nothing.
        graph = SingleOriginTransform.Apply(
            graph,
            new SingleOriginTransform.Options(MaxBodySize: DefaultMaxBodySize, WebSockets: hubUnderApi));

        if (!SingleOriginTransform.CanApply(graph))
        {
            return graph;
        }

        foreach (var hub in hubs.Where(path => !path.StartsWith(apiPrefix + "/", StringComparison.OrdinalIgnoreCase)))
        {
            graph = graph.WithEdge(new ProxyRouteEdge(
                WebServiceId,
                ApiServiceId,
                hub,
                WebSockets: true,
                MatchesBarePrefix: true));
        }

        return graph;
    }

    /// <summary>
    /// The directories that must be read before <see cref="Build"/> can recognise either part.
    /// </summary>
    public static IReadOnlyList<string> DirectoriesToRead(
        DeploymentPlanPart websitePart,
        DeploymentPlanPart serverPart) =>
    [
        ..new[] { websitePart.RootDirectory, serverPart.RootDirectory }
            .Select(ComposeGraphBuilder.NormalizeContext)
            .Distinct(StringComparer.OrdinalIgnoreCase)
    ];
}
