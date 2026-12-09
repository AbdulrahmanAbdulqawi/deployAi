using System.Text.Json;
using DeployAI.Core.Deployments;
using DeployAI.Core.Providers;

namespace DeployAI.Infrastructure.GitHub;

public interface IRepositoryClassifier
{
    Task<DeploymentPlan> ClassifyAsync(
        string accessToken,
        string owner,
        string repo,
        string? gitRef,
        RepositoryClassificationOptions? options,
        CancellationToken cancellationToken);
}

public sealed class RepositoryClassifier : IRepositoryClassifier
{
    private readonly IGitHubService _gitHubService;
    private readonly IWebsiteBuildProfileDiscovery _websiteDiscovery;
    private readonly IServerBuildProfileDiscovery _serverDiscovery;
    private readonly IDatabaseRequirementDetector _databaseRequirementDetector;
    private readonly IDotnetProjectLocator _projectLocator;
    private readonly IRepositoryLayoutResolver _layoutResolver;
    private readonly IRepositoryReader _reader;

    public RepositoryClassifier(
        IGitHubService gitHubService,
        IWebsiteBuildProfileDiscovery websiteDiscovery,
        IServerBuildProfileDiscovery serverDiscovery,
        IDatabaseRequirementDetector databaseRequirementDetector,
        IDotnetProjectLocator projectLocator,
        IRepositoryLayoutResolver layoutResolver,
        IRepositoryReader reader)
    {
        _projectLocator = projectLocator;
        _gitHubService = gitHubService;
        _websiteDiscovery = websiteDiscovery;
        _serverDiscovery = serverDiscovery;
        _databaseRequirementDetector = databaseRequirementDetector;
        _layoutResolver = layoutResolver;
        _reader = reader;
    }

    public async Task<DeploymentPlan> ClassifyAsync(
        string accessToken,
        string owner,
        string repo,
        string? gitRef,
        RepositoryClassificationOptions? options,
        CancellationToken cancellationToken)
    {
        // Coolify is the default target; Vercel/Railway only when explicitly opted into.
        var preferCoolify = options?.PreferVercelRailway != true;
        var websiteProfile = await _websiteDiscovery.DiscoverAsync(
            accessToken, owner, repo, string.Empty, gitRef, cancellationToken);
        var serverProfile = await _serverDiscovery.DiscoverAsync(
            accessToken, owner, repo, string.Empty, gitRef, cancellationToken);

        var websiteRoot = websiteProfile?.RootDirectory ?? string.Empty;
        var serverRoot = serverProfile.ServiceDirectory ?? serverProfile.RootDirectory ?? string.Empty;

        var hasWebsite = websiteProfile?.Framework is not null ||
                         await HasStaticIndexHtmlAsync(
                             accessToken, owner, repo, websiteRoot, gitRef, cancellationToken);
        var hasServer = serverProfile.Framework is not null;

        if (hasWebsite && hasServer &&
            string.Equals(websiteRoot, serverRoot, StringComparison.OrdinalIgnoreCase))
        {
            return BuildSameRootAmbiguousPlan(websiteProfile!, serverProfile, preferCoolify);
        }

        if (!hasWebsite && !hasServer)
        {
            return DeploymentPlanShapes.BuildLowConfidencePlan(preferCoolify);
        }

        if (hasWebsite && !hasServer && websiteProfile is not null && IsAmbiguousFrontendOnly(websiteProfile))
        {
            return BuildAmbiguousFrontendPlan(websiteProfile, preferCoolify);
        }

        var databaseProfile = hasServer
            ? await DetectDatabaseRequirementsAsync(accessToken, owner, repo, serverRoot, gitRef, cancellationToken)
            : new DatabaseRequirementProfile(false, false, []);

        var parts = BuildParts(websiteProfile, serverProfile, databaseProfile, hasWebsite, hasServer, preferCoolify);
        var summary = BuildPlainSummary(websiteProfile, serverProfile, databaseProfile, hasWebsite, hasServer, preferCoolify);
        var planKind = DeploymentPlanShapes.ResolvePlanKind(parts, hasWebsite, hasServer, preferCoolify);

        return new DeploymentPlan(parts, "high", summary, PlanKind: planKind);
    }


    private static DeploymentPlan BuildSameRootAmbiguousPlan(
        FrontendBuildProfile websiteProfile,
        ServerBuildProfile serverProfile,
        bool preferCoolify) =>
        DeploymentPlanShapes.BuildRoleQuestionPlan(
            [ToWebsitePart(websiteProfile, preferCoolify)],
            [ToServerPart(serverProfile, preferCoolify)]);


    private static IReadOnlyList<DeploymentPlanPart> BuildParts(
        FrontendBuildProfile? websiteProfile,
        ServerBuildProfile serverProfile,
        DatabaseRequirementProfile databaseProfile,
        bool hasWebsite,
        bool hasServer,
        bool preferCoolify)
    {
        var parts = new List<DeploymentPlanPart>();

        if (hasWebsite && websiteProfile is not null)
        {
            parts.Add(ToWebsitePart(websiteProfile, preferCoolify));
        }

        if (hasServer)
        {
            parts.Add(ToServerPart(serverProfile, preferCoolify));
        }

        if (databaseProfile.RequiresPostgres)
        {
            parts.Add(new DeploymentPlanPart(
                "database",
                preferCoolify ? ProviderNameValues.Coolify : ProviderNameValues.Railway,
                DatabaseEngine: "postgres"));
        }

        if (databaseProfile.RequiresRedis)
        {
            parts.Add(new DeploymentPlanPart(
                "database",
                preferCoolify ? ProviderNameValues.Coolify : ProviderNameValues.Railway,
                DatabaseEngine: "redis"));
        }

        return parts;
    }

    private static DeploymentPlanPart ToWebsitePart(FrontendBuildProfile profile, bool preferCoolify) =>
        new(
            "website",
            preferCoolify ? ProviderNameValues.Coolify : ProviderNameValues.Vercel,
            RootDirectory: profile.RootDirectory,
            BuildCommand: profile.BuildCommand,
            InstallCommand: profile.InstallCommand,
            OutputDirectory: profile.OutputDirectory,
            Framework: profile.Framework);

    private static DeploymentPlanPart ToServerPart(ServerBuildProfile profile, bool preferCoolify) =>
        new(
            "server",
            ShouldUseCoolifyForServer(profile, preferCoolify)
                ? ProviderNameValues.Coolify
                : ProviderNameValues.Railway,
            RootDirectory: profile.RootDirectory,
            ServiceDirectory: profile.ServiceDirectory ?? profile.RootDirectory,
            BuildCommand: profile.BuildCommand,
            InstallCommand: profile.InstallCommand,
            StartCommand: profile.StartCommand,
            Framework: profile.Framework,
            DockerfilePath: profile.DockerfilePath);

    private static bool ShouldUseCoolifyForServer(ServerBuildProfile profile, bool preferCoolify) =>
        DeploymentPlanShapes.ShouldUseCoolifyForServer(profile.Framework, profile.DockerfilePath, preferCoolify);


    private static DeploymentPlan BuildAmbiguousFrontendPlan(
        FrontendBuildProfile websiteProfile,
        bool preferCoolify)
    {
        var websitePart = ToWebsitePart(websiteProfile, preferCoolify);
        var serverPart = new DeploymentPlanPart(
            "server",
            preferCoolify ? ProviderNameValues.Coolify : ProviderNameValues.Railway,
            RootDirectory: string.Empty,
            ServiceDirectory: string.Empty,
            Framework: null);

        var question = new ClarifyingQuestion(
            "Does your app need to run code on a server, or is it just pages?",
            [
                new ClarifyingQuestionOption(
                    "pages",
                    "Just pages",
                    "The site can be served as static or hosted pages without a separate backend.",
                    [websitePart]),
                new ClarifyingQuestionOption(
                    "server",
                    "It needs a server",
                    "The app runs server-side code that must stay online.",
                    [serverPart])
            ]);

        return new DeploymentPlan(
            [],
            "low",
            DeploymentPlanShapes.DescribeFrontend(websiteProfile.Framework) + " We want to make sure we host it the right way.",
            question);
    }

    private static bool IsAmbiguousFrontendOnly(FrontendBuildProfile profile) =>
        profile.Framework is "vite" or "react" or "angular";

    private async Task<bool> HasStaticIndexHtmlAsync(
        string accessToken,
        string owner,
        string repo,
        string path,
        string? gitRef,
        CancellationToken cancellationToken)
    {
        var indexPath = string.IsNullOrEmpty(path) ? "index.html" : $"{path}/index.html";
        var content = await _gitHubService.GetFileContentAsync(
            accessToken, owner, repo, indexPath, gitRef, cancellationToken);
        return !string.IsNullOrWhiteSpace(content);
    }

    /// <summary>
    /// Whether the app needs a database, read from wherever it actually lives.
    /// </summary>
    /// <remarks>
    /// This looked in two fixed places: the repository root, and one <c>appsettings.json</c> directly
    /// under the detected server path. A .NET modular monolith keeps its connection strings inside the
    /// startup project, one level below the build context, so the classifier saw none and the plan it
    /// produced offered no database at all — the user was then asked to know they needed one.
    /// </remarks>
    private async Task<DatabaseRequirementProfile> DetectDatabaseRequirementsAsync(
        string accessToken,
        string owner,
        string repo,
        string serverPath,
        string? gitRef,
        CancellationToken cancellationToken)
    {
        var layout = await _layoutResolver.ResolveAsync(
            accessToken, owner, repo, gitRef, serverPath, cancellationToken);

        if (layout.IsInconclusive)
        {
            // The plan is a proposal a user confirms, so an unreadable repository is worth carrying
            // as its own answer rather than as "no database" — the caller decides what to show.
            return new DatabaseRequirementProfile(false, false, [], IsInconclusive: true);
        }

        var dockerCompose =
            await _reader.FindAsync(accessToken, owner, repo, gitRef, layout, "docker-compose.yml", cancellationToken)
            ?? await _reader.FindAsync(accessToken, owner, repo, gitRef, layout, "docker-compose.yaml", cancellationToken);
        var appsettings = await _reader.FindAsync(
            accessToken, owner, repo, gitRef, layout, "appsettings.json", cancellationToken);
        var prismaSchema = await _reader.FindAsync(
            accessToken, owner, repo, gitRef, layout, "prisma/schema.prisma", cancellationToken);

        // The driver package, which is where a .NET app names its database when the connection
        // string it commits is empty — and an empty one is the only kind worth committing.
        // TicketHub ships `"DefaultConnection": ""` and runs migrations at startup; without this
        // the plan offered no database and the API would have crash-looped against nothing.
        var project = await _projectLocator.LocateAsync(
            accessToken, owner, repo, gitRef, serverPath, cancellationToken);

        return _databaseRequirementDetector.Detect(
            dockerCompose?.Content,
            appsettings?.Content,
            prismaSchema?.Content,
            project is null ? null : [project.Content]);
    }

    public static string BuildPlainSummary(
        FrontendBuildProfile? websiteProfile,
        ServerBuildProfile serverProfile,
        DatabaseRequirementProfile databaseProfile,
        bool hasWebsite,
        bool hasServer,
        bool preferCoolify = false) =>
        DeploymentPlanShapes.BuildPlainSummary(
            websiteProfile?.Framework,
            serverProfile.Framework,
            serverProfile.DockerfilePath,
            databaseProfile,
            hasWebsite,
            hasWebsite && websiteProfile is not null,
            hasServer,
            preferCoolify);
}
