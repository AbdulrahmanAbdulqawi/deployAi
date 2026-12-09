using DeployAI.Api.Services.Detection;
using DeployAI.Core.Deployments;
using DeployAI.Core.Deployments.Adapters;
using DeployAI.Core.Deployments.Generation;
using DeployAI.Core.Deployments.Graph;
using DeployAI.Core.Deployments.Graph.Transforms;
using DeployAI.Core.Detection;
using DeployAI.Core.Exceptions;
using DeployAI.Infrastructure.GitHub;

namespace DeployAI.Api.Services;

/// <summary>
/// Generates a single-origin compose deployment from the graph instead of from framework-keyed
/// templates.
/// </summary>
/// <remarks>
/// <para>
/// Every layer of the template path is hardcoded to Angular plus .NET: the scenario name, the
/// framework match, and five files of literal YAML. The graph path contains no framework name at
/// all — an adapter claims a directory, the graph says what the deployment is, and
/// <see cref="ComposeGenerator"/> renders it. That the output still satisfies the gate the
/// templates were written for is not assumed here; it is pinned in
/// <c>ComposeGeneratorParityTests</c>.
/// </para>
/// <para>
/// Only the topology files are this generator's: the compose file, each service's Dockerfile, and
/// the proxy's nginx.conf. <c>docs/DEPLOYMENT.md</c> and a health controller are content, not
/// topology, and are still scaffolded from templates — dropping them would quietly lose two
/// Recommended files the previous path delivered.
/// </para>
/// </remarks>
public sealed class GraphComposeFileGenerator : IDeploymentFileGenerator
{
    private readonly IComposeSignalsReader _signalsReader;
    private readonly IFrameworkAdapterFactory _adapters;
    private readonly TemplateDeploymentFileGenerator _templates;
    private readonly ComposeGenerator _compose = new();

    private readonly IDetectionService _detection;

    public GraphComposeFileGenerator(
        IComposeSignalsReader signalsReader,
        IFrameworkAdapterFactory adapters,
        TemplateDeploymentFileGenerator templates,
        IDetectionService detection)
    {
        _detection = detection;
        _signalsReader = signalsReader;
        _adapters = adapters;
        _templates = templates;
    }

    public async Task<IReadOnlyList<GeneratedDeploymentFile>> GenerateMissingFilesAsync(
        string owner,
        string repo,
        string gitRef,
        string githubAccessToken,
        IReadOnlyList<DeploymentPlanPart> parts,
        IReadOnlyList<MissingDeploymentFile> missingFiles,
        Func<string, Task>? reportActivity,
        CancellationToken cancellationToken)
    {
        var website = SplitOriginDetection.FindWebsitePart(parts);
        var server = SplitOriginDetection.FindServerPart(parts);
        if (website is null || server is null)
        {
            throw new DeployAIException(
                "setup_generation_failed",
                "A single-origin compose deployment needs both a website part and a server part.");
        }

        await ReportAsync(reportActivity, "Reading the repository to work out what this deployment is made of…");

        var detectedGraph = await BuildFromDetectionAsync(
            owner, repo, gitRef, githubAccessToken, website, server, reportActivity, cancellationToken);
        var graph = detectedGraph
                    ?? await BuildFromListingsAsync(
                        owner, repo, gitRef, githubAccessToken, website, server, cancellationToken);

        if (!SingleOriginTransform.CanApply(graph))
        {
            throw new DeployAIException("setup_generation_failed", DescribeAmbiguity(graph));
        }

        var artifacts = _compose.Generate(graph);
        var generated = artifacts.Files
            .Select(file => new GeneratedDeploymentFile(file.Path, file.Content))
            .ToList();

        await ReportAsync(
            reportActivity,
            $"Generated {generated.Count} deployment file(s) from the repository's own structure: "
            + string.Join(", ", generated.Select(file => file.Path)));

        // Whatever the graph did not write is still wanted — the docs and health-endpoint files the
        // template path produced. Asking by difference rather than by a remembered list means a file
        // the generator starts producing stops being asked for, without a second place to update.
        var remaining = missingFiles
            .Where(file => !generated.Any(g => string.Equals(g.Path, file.Path, StringComparison.OrdinalIgnoreCase)))
            .Where(file => detectedGraph is null || !IsSupersededTopologyFile(file.Path, detectedGraph))
            .ToArray();

        if (remaining.Length == 0)
        {
            return generated;
        }

        var scaffolded = await _templates.GenerateMissingFilesAsync(
            owner, repo, gitRef, githubAccessToken, parts, remaining, reportActivity, cancellationToken);

        generated.AddRange(scaffolded.Where(file =>
            !generated.Any(g => string.Equals(g.Path, file.Path, StringComparison.OrdinalIgnoreCase))));

        return generated;
    }

    /// <summary>
    /// Whether <paramref name="path"/> is a topology file — a Dockerfile or nginx.conf, which the graph
    /// owns — in a directory no service of <paramref name="graph"/> builds from. On the detected path a
    /// service's build context can sit somewhere other than the plan part's directory readiness asked
    /// about, and the template would then scaffold a second Dockerfile at the old place: a root
    /// <c>Directory.Build.props</c> moved an API's context to the repository root, and setup committed a
    /// <c>server/Dockerfile</c> nothing built from, naming the wrong dll, into the user's history.
    /// </summary>
    private static bool IsSupersededTopologyFile(string path, DeploymentGraph graph)
    {
        var name = RepositoryPath.FileName(path);
        if (!string.Equals(name, "Dockerfile", StringComparison.Ordinal)
            && !string.Equals(name, "nginx.conf", StringComparison.Ordinal))
            return false;

        var directory = RepositoryPath.Parent(path) ?? RepositoryPath.Root;
        return !graph.Services.Any(node =>
            node.Source.IsBuilt
            && string.Equals(RepositoryPath.Normalize(node.Source.BuildContext) ?? RepositoryPath.Root, directory, StringComparison.Ordinal));
    }

    /// <summary>
    /// The graph from the detected units the two parts bind to, with signals read from the snapshot
    /// detection took (plan item 1.32), or <c>null</c> — with an activity line saying why — when
    /// detection cannot answer and the listing path should.
    /// </summary>
    /// <remarks>
    /// D14: the listing path reads the plan's server root, and YemenHub's <c>backend/src</c> lists only
    /// project directories, so it was called unreadable and setup refused a repository that deploys fine
    /// as two apps. Detection knows the API is <c>backend/src/YemenHub.Api</c> and builds from
    /// <c>backend/src</c>, where its sibling projects are.
    /// </remarks>
    private async Task<DeploymentGraph?> BuildFromDetectionAsync(
        string owner,
        string repo,
        string gitRef,
        string githubAccessToken,
        DeploymentPlanPart website,
        DeploymentPlanPart server,
        Func<string, Task>? reportActivity,
        CancellationToken cancellationToken)
    {
        ProjectDetection detected;
        try
        {
            detected = await _detection.DetectRepositoryAsync(githubAccessToken, owner, repo, gitRef, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Advisory, like every other consumer of detection: failing costs the detected graph, never
            // the setup. The exception's text can name internal hosts, so it is not shown.
            await NotUsedAsync(reportActivity, "it failed while reading the repository");
            return null;
        }

        if (detected is not { Snapshot: { } snapshot, Result: { } result })
        {
            await NotUsedAsync(reportActivity, detected?.FailureReason ?? "the repository could not be read");
            return null;
        }

        var (webUnit, webUnbound) = DetectionUnitBinding.Bind(ConfigFor(website), result);
        var (apiUnit, apiUnbound) = DetectionUnitBinding.Bind(ConfigFor(server), result);
        if (webUnit is null || apiUnit is null)
        {
            await NotUsedAsync(reportActivity, webUnbound ?? apiUnbound ?? "it found no app for one of the parts");
            return null;
        }

        var webContext = RepositoryPath.Normalize(webUnit.AppRoot) ?? RepositoryPath.Root;
        var apiContext = ServerContext(apiUnit);
        if (string.Equals(webContext, apiContext, StringComparison.Ordinal))
        {
            // One directory, two services: the signals are keyed by directory, so the two would be
            // read as one. The listing path has always refused that pair with a reason the user can act on.
            await NotUsedAsync(reportActivity, $"the site and the API both build from {Describe(webContext)}");
            return null;
        }

        var web = SnapshotSignals.For(snapshot, webUnit, webContext);
        var api = SnapshotSignals.For(snapshot, apiUnit, apiContext);
        var unreadable = web.Unreadable.Concat(api.Unreadable).Distinct(StringComparer.Ordinal).ToList();

        // Unreadable is not absent: an adapter handed a null package.json writes a deployment for a
        // directory with nothing in it, which deploys green and fails at build. These are files the
        // tree lists, so the listing reader would hit the same wall: refuse, naming them.
        if (unreadable.Count > 0)
        {
            throw new DeployAIException(
                "setup_generation_failed",
                $"{string.Join(" and ", unreadable.Select(path => $"`{path}`"))} "
                + $"{(unreadable.Count == 1 ? "is" : "are")} in the repository at `{gitRef}` but could not be read, "
                + "so there is nothing to work out what to build there. Try again; if it keeps happening, "
                + "the file may be too large or not plain text.");
        }

        // A listing cut short (a committed node_modules, a submodule) cannot say whether these exist.
        // That is "could not look", not "not there" and not "could not read": the listing reader looks
        // at the directory itself, so it answers instead.
        var unlisted = web.Unlisted.Concat(api.Unlisted).Distinct(StringComparer.Ordinal).ToList();
        if (unlisted.Count > 0)
        {
            await NotUsedAsync(
                reportActivity,
                $"the repository listing was cut short, so it cannot tell whether {Describe(unlisted[0])}"
                + (unlisted.Count > 1 ? $" and {unlisted.Count - 1} other file(s) exist" : " exists"));
            return null;
        }

        foreach (var notUsed in new[] { web.DockerfileNotUsed, api.DockerfileNotUsed }.OfType<string>())
        {
            await ReportAsync(
                reportActivity,
                $"Not building from {Describe(notUsed)}: the deployment builds from {Describe(notUsed == web.DockerfileNotUsed ? webContext : apiContext)}, "
                + "and a Dockerfile is only used from the directory it builds, named `Dockerfile`. A new one is generated there instead.");
        }

        await ReportAsync(
            reportActivity,
            $"Using the detected apps: the site at {Describe(webContext)}, the API at {Describe(RepositoryPath.Normalize(apiUnit.AppRoot) ?? string.Empty)}"
            + (string.Equals(apiContext, RepositoryPath.Normalize(apiUnit.AppRoot), StringComparison.Ordinal)
                ? "."
                : $", built from {Describe(apiContext)} where the projects it references are."));

        var signals = new Dictionary<string, RepositorySignals>(StringComparer.OrdinalIgnoreCase)
        {
            [web.Signals.Directory] = web.Signals,
            [api.Signals.Directory] = api.Signals,
        };
        return SingleOriginGraphBuilder.Build(webContext, apiContext, signals, _adapters.All);
    }

    /// <summary>The graph from GitHub listings of the plan parts' own directories — the path before 1.32.</summary>
    private async Task<DeploymentGraph> BuildFromListingsAsync(
        string owner,
        string repo,
        string gitRef,
        string githubAccessToken,
        DeploymentPlanPart website,
        DeploymentPlanPart server,
        CancellationToken cancellationToken)
    {
        var directories = SingleOriginGraphBuilder.DirectoriesToRead(website, server);
        var signals = await _signalsReader.ReadAsync(
            githubAccessToken, owner, repo, gitRef, directories, cancellationToken);

        // Unreadable is not empty. Generating from signals nobody could read produces a compose
        // file whose services have no Dockerfile, which deploys green and fails at build — so the
        // refusal happens here, where it can still name the directory.
        if (signals.UnreadableDirectories.Count > 0)
        {
            throw new DeployAIException(
                "setup_generation_failed",
                $"Could not read {string.Join(" or ", signals.UnreadableDirectories.Select(Describe))} on `{gitRef}`, "
                + "so there is nothing to work out what to build there. Check the directories on the plan.");
        }

        return SingleOriginGraphBuilder.Build(website, server, signals.SignalsByDirectory, _adapters.All);
    }

    /// <summary>
    /// Where the API builds from: detection's build context when it has one and the unit is a project
    /// file, else its app root.
    /// </summary>
    /// <remarks>
    /// Only a project file gets a context above its app root. The .NET adapter is told where the
    /// project sits inside the context (<see cref="RepositorySignals.ProjectFilePath"/>); the Node
    /// adapters are not, and would write a Dockerfile copying a package.json from a directory that
    /// holds none. Those keep their app root, which is what the listing path built them from.
    /// </remarks>
    private static string ServerContext(DeployableUnit unit)
    {
        var appRoot = RepositoryPath.Normalize(unit.AppRoot) ?? RepositoryPath.Root;
        var isProjectFile = unit.ManifestPath is { } manifest
                            && (manifest.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)
                                || manifest.EndsWith(".fsproj", StringComparison.OrdinalIgnoreCase));
        if (!isProjectFile
            || unit.Build.BuildContext is not { Status: DetectionStatus.Detected or DetectionStatus.UserSet, Value: { } value }
            || RepositoryPath.Normalize(value) is not { } context
            || !RepositoryPath.IsUnder(appRoot, context))
        {
            return appRoot;
        }

        return context;
    }

    /// <summary>The deploy-target config a plan part would become, for binding it to a detected unit.</summary>
    private static DeployTargetConfig ConfigFor(DeploymentPlanPart part) => new()
    {
        Role = part.Role,
        RootDirectory = part.RootDirectory,
        ServiceDirectory = part.ServiceDirectory,
        BuildCommand = part.BuildCommand,
        InstallCommand = part.InstallCommand,
        StartCommand = part.StartCommand,
        OutputDirectory = part.OutputDirectory,
        Framework = part.Framework,
        DockerfilePath = part.DockerfilePath,
    };

    private static Task NotUsedAsync(Func<string, Task>? reportActivity, string why) =>
        ReportAsync(reportActivity, $"Not using detection for this setup ({why}); reading the plan's directories instead.");

    /// <summary>
    /// Says which part could not be placed and what was found instead. "Could not generate
    /// deployment files" is true and useless; the user can act on "nothing recognised `client`".
    /// </summary>
    private static string DescribeAmbiguity(DeploymentGraph graph)
    {
        var found = graph.Services
            .Select(node => $"`{node.Source.BuildContext ?? node.Id}` looks like "
                            + (node.Framework is null ? "nothing DeployAt recognises" : node.Framework))
            .ToArray();

        return "This deployment needs exactly one static site fronting exactly one API, and that is not "
               + $"what the repository shows: {string.Join("; ", found)}. Point the plan at the directories "
               + "that hold the site and the API, or add a Dockerfile to each.";
    }

    private static string Describe(string directory) =>
        string.IsNullOrEmpty(directory) ? "the repository root" : $"`{directory}`";

    private static Task ReportAsync(Func<string, Task>? reportActivity, string message) =>
        reportActivity is null ? Task.CompletedTask : reportActivity(message);
}
