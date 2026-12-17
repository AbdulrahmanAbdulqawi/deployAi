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
    private readonly IFrameworkAdapterFactory _adapters;
    private readonly TemplateDeploymentFileGenerator _templates;
    private readonly ComposeGenerator _compose = new();

    private readonly IDetectionService _detection;
    private readonly IGitHubService _gitHub;
    private readonly IEnvVarDetector _envVarDetector;
    private readonly IDatabaseRequirementDetector _databaseDetector;

    public GraphComposeFileGenerator(
        IFrameworkAdapterFactory adapters,
        TemplateDeploymentFileGenerator templates,
        IDetectionService detection,
        IGitHubService gitHub,
        IEnvVarDetector envVarDetector,
        IDatabaseRequirementDetector databaseDetector)
    {
        _detection = detection;
        _adapters = adapters;
        _templates = templates;
        _gitHub = gitHub;
        _envVarDetector = envVarDetector;
        _databaseDetector = databaseDetector;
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

        var graph = await BuildFromDetectionAsync(
            owner, repo, gitRef, githubAccessToken, website, server, reportActivity, cancellationToken);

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
            .Where(file => !IsSupersededTopologyFile(file.Path, graph))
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
    /// detection took (plan item 1.32). Throws <c>setup_generation_failed</c>, saying why, whenever
    /// detection cannot answer: there is no second reader to ask (plan item 1.39).
    /// </summary>
    /// <remarks>
    /// <para>
    /// D14: the listing path read the plan's server root, and YemenHub's <c>backend/src</c> lists only
    /// project directories, so it was called unreadable and setup refused a repository that deploys fine
    /// as two apps. Detection knows the API is <c>backend/src/YemenHub.Api</c> and builds from
    /// <c>backend/src</c>, where its sibling projects are.
    /// </para>
    /// <para>
    /// Until 1.39 every case below that detection could not answer fell back to that listing reader —
    /// an independent answer to "what is here", built on the very guesses detection replaced. An
    /// unreadable repository now gets an explicit could-not-read refusal instead: "could not look" stays
    /// distinct from "nothing there", and nothing is generated from a guess.
    /// </para>
    /// </remarks>
    private async Task<DeploymentGraph> BuildFromDetectionAsync(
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
        catch (Exception ex) when (ex is not OperationCanceledException and not DeployAIException)
        {
            // The exception's text can name internal hosts, so it is not shown.
            throw CouldNotRead(gitRef, "it failed while reading the repository");
        }

        if (detected is not { Snapshot: { } snapshot, Result: { } result })
        {
            throw CouldNotRead(gitRef, detected?.FailureReason ?? "the repository could not be read");
        }

        var (webUnit, webUnbound) = DetectionUnitBinding.Bind(ConfigFor(website), result);
        var (apiUnit, apiUnbound) = DetectionUnitBinding.Bind(ConfigFor(server), result);
        if (webUnit is null || apiUnit is null)
        {
            var (part, reason) = webUnit is null
                ? (website, webUnbound ?? "detection found no app there")
                : (server, apiUnbound ?? "detection found no app there");
            throw new DeployAIException(
                "setup_generation_failed",
                $"DeployAt could not find the {part.Role} at {Describe(RepositoryPath.Normalize(part.RootDirectory) ?? RepositoryPath.Root)} "
                + $"on `{gitRef}`: {reason.TrimEnd('.')}. Nothing was generated. Point the plan at the directory that holds it.");
        }

        var webContext = RepositoryPath.Normalize(webUnit.AppRoot) ?? RepositoryPath.Root;
        var apiContext = ServerContext(apiUnit);
        if (string.Equals(webContext, apiContext, StringComparison.Ordinal))
        {
            // One directory, two services: the signals are keyed by directory, so the two would be read
            // as one, and the compose file would build both from the same Dockerfile.
            throw new DeployAIException(
                "setup_generation_failed",
                $"The site and the API both build from {Describe(webContext)}, so a single-origin deployment "
                + "cannot give each its own image. Nothing was generated. Point the plan at the directories "
                + "that hold the site and the API.");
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

        // A listing cut short (a repository too large for one request, a committed node_modules, a
        // submodule) cannot say whether these exist. That is "could not look" — not "not there", which
        // would generate a deployment over files the repository may well have, and not "could not
        // read", which told the user to check the size of files the repository never had. Before 1.39
        // a second reader listed the directory itself; now the refusal names what could not be seen.
        var unlisted = web.Unlisted.Concat(api.Unlisted).Distinct(StringComparer.Ordinal).ToList();
        if (unlisted.Count > 0)
        {
            throw new DeployAIException("setup_generation_failed", DescribeUnlisted(snapshot, unlisted, gitRef));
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

        var apiRoot = RepositoryPath.Normalize(apiUnit.AppRoot) ?? RepositoryPath.Root;
        var programCs = await ReadApiFileAsync(githubAccessToken, owner, repo, gitRef, snapshot, apiRoot, "Program.cs", cancellationToken);
        var hubs = RealtimeEndpoints.Read(programCs);
        if (hubs.Count > 0)
        {
            await ReportAsync(reportActivity,
                $"The API serves real-time endpoints at {string.Join(", ", hubs)}; routing them through the proxy with WebSocket upgrade.");
        }

        var appsettings = await ReadApiFileAsync(githubAccessToken, owner, repo, gitRef, snapshot, apiRoot, "appsettings.json", cancellationToken);
        var apiEnvironment = ApiEnvironment(appsettings);
        if (apiEnvironment.Count > 0)
        {
            await ReportAsync(reportActivity,
                $"Passing {apiEnvironment.Count} setting(s) through to the API container: {string.Join(", ", apiEnvironment.Select(v => v.Name))}.");
        }

        return SingleOriginGraphBuilder.Build(webContext, apiContext, signals, _adapters.All, hubs, apiEnvironment);
    }

    /// <summary>
    /// A file in the detected API's own folder — a repository path, so no guessing between the
    /// build context and the repository. From the snapshot when detection read it; from GitHub at the
    /// same ref only when the tree lists a file detection did not read. Absent is not an error: an API
    /// with no hubs, or no appsettings.json, is ordinary.
    /// </summary>
    private async Task<string?> ReadApiFileAsync(
        string token,
        string owner,
        string repo,
        string gitRef,
        RepositorySnapshot snapshot,
        string apiRoot,
        string fileName,
        CancellationToken cancellationToken)
    {
        var path = RepositoryPath.Combine(apiRoot, fileName)!;
        if (snapshot.TryReadText(path, out var text))
        {
            return text;
        }

        return snapshot.Lookup(path) == PathState.FileNotRead
            ? await _gitHub.GetFileContentAsync(token, owner, repo, path, gitRef, cancellationToken)
            : null;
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

    /// <summary>
    /// The settings the API's container has to be handed, by the names .NET reads them from.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A compose container receives only the variables its compose file names. Settings entered in
    /// Coolify become a .env file that compose uses for substitution and nothing more, so an api
    /// service with no <c>environment:</c> block starts with none of its configuration — which is
    /// what this generator wrote, and what the template it replaced wrote before it.
    /// </para>
    /// <para>
    /// Two sources, both rules that already exist elsewhere. The env scan reports settings committed
    /// empty — the ones the app declares and cannot run without. Connection strings are added by
    /// key whatever their committed value, because database linking writes
    /// <c>ConnectionStrings__{key}</c> for every key the app declares, and a key committed with a
    /// local development value is exactly the one the deployment has to override: DeployAt's own
    /// API commits <c>Host=localhost</c> and would otherwise have connected to nothing.
    /// </para>
    /// </remarks>
    private IReadOnlyList<DetectedEnvVar> ApiEnvironment(string? appsettings)
    {
        if (string.IsNullOrWhiteSpace(appsettings))
        {
            return [];
        }

        var detected = _envVarDetector.Detect(new EnvScanInputs(AppsettingsContent: appsettings)).Variables;
        var connections = _databaseDetector.Detect(null, appsettings).ConnectionStringKeys
            .Select(key => new DetectedEnvVar(
                $"ConnectionStrings__{key}",
                IsSecret: true,
                Category: EnvVarCategory.Database,
                Sources: ["appsettings"]));

        return detected
            .Concat(connections)
            .GroupBy(variable => variable.Name, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .OrderBy(variable => variable.Name, StringComparer.Ordinal)
            .ToList();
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

    private static DeployAIException CouldNotRead(string gitRef, string why) =>
        new("setup_generation_failed",
            $"DeployAt could not read this repository at `{gitRef}` ({why.TrimEnd('.')}), so it cannot tell what "
            + "to build. Nothing was generated. Try again; if it keeps happening, check DeployAt can still reach the repository.");

    /// <summary>
    /// The refusal for files a cut-short listing cannot vouch for: the region GitHub did not list —
    /// the truncated subtree or submodule covering the first such file — and why, so the user reads
    /// which directory could not be looked at rather than a list of files that may not exist.
    /// </summary>
    private static string DescribeUnlisted(RepositorySnapshot snapshot, IReadOnlyList<string> unlisted, string gitRef)
    {
        var covering = unlisted
            .Select(path => snapshot.Unreadable
                .Where(u => u.Reason is UnreadableReason.TreeTruncated or UnreadableReason.Submodule
                            && RepositoryPath.IsUnder(path, RepositoryPath.Normalize(u.Path) ?? RepositoryPath.Root))
                .OrderByDescending(u => u.Path.Length)
                .FirstOrDefault())
            .FirstOrDefault(u => u is not null);

        const string outcome = "so DeployAt cannot tell what to build there. Nothing was generated.";
        if (covering is { Reason: UnreadableReason.Submodule })
        {
            return $"{Describe(RepositoryPath.Normalize(covering.Path) ?? RepositoryPath.Root)} on `{gitRef}` is a submodule "
                   + $"(its files live in another repository, which GitHub does not list here), {outcome}";
        }

        var region = covering is null ? RepositoryPath.Root : RepositoryPath.Normalize(covering.Path) ?? RepositoryPath.Root;
        var where = string.IsNullOrEmpty(region) ? "the repository" : $"`{region}`";
        return $"GitHub listed only part of {where} on `{gitRef}` (the repository is too large to list in one request), {outcome}";
    }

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
