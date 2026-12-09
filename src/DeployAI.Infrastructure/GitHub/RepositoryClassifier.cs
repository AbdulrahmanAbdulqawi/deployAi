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
            return BuildLowConfidencePlan(preferCoolify);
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
        var planKind = ResolvePlanKind(parts, hasWebsite, hasServer, preferCoolify);

        return new DeploymentPlan(parts, "high", summary, PlanKind: planKind);
    }

    /// <summary>
    /// The plan kind for <paramref name="parts"/>. Public so the detection projection (plan item 1.31)
    /// chooses the same shape from the same parts rather than keeping its own copy of the rule.
    /// </summary>
    public static DeploymentPlanKind ResolvePlanKind(
        IReadOnlyList<DeploymentPlanPart> parts,
        bool hasWebsite,
        bool hasServer,
        bool preferCoolify)
    {
        // Deliberately keyed off the resolved parts rather than the preference: a repo with a
        // Dockerfile routes its server to Coolify even on the legacy path, and the plan kind
        // must reflect what was actually chosen.
        var website = parts.FirstOrDefault(part => part.Role == "website");
        var server = parts.FirstOrDefault(part => part.Role == "server");

        if (hasWebsite && hasServer &&
            website is not null && IsCoolifyProvider(website.ProviderName) &&
            server is not null && IsCoolifyProvider(server.ProviderName))
        {
            // One server hosting both halves has no reason to split them across two domains
            // and wire them back together with CORS. Compose is the default full-stack shape;
            // CoolifyFullStack stays reachable for stacks compose templates don't cover.
            return SingleOriginComposeShape.Supports(
                website.Framework, server.Framework, website.ProviderName, server.ProviderName)
                ? DeploymentPlanKind.CoolifyCompose
                : DeploymentPlanKind.CoolifyFullStack;
        }

        if (parts.Any(part => IsCoolifyProvider(part.ProviderName)))
        {
            return DeploymentPlanKind.CoolifySingle;
        }

        return DeploymentPlanKind.Default;
    }

    private static bool IsCoolifyProvider(string providerName) =>
        string.Equals(providerName, ProviderNameValues.Coolify, StringComparison.OrdinalIgnoreCase);

    private static DeploymentPlan BuildSameRootAmbiguousPlan(
        FrontendBuildProfile websiteProfile,
        ServerBuildProfile serverProfile,
        bool preferCoolify) =>
        BuildRoleQuestionPlan(
            [ToWebsitePart(websiteProfile, preferCoolify)],
            [ToServerPart(serverProfile, preferCoolify)]);

    /// <summary>
    /// "Pages or a server?" for one app that could be either, answered by replacing the plan's parts
    /// with <paramref name="asPages"/> or <paramref name="asServer"/>. Shared with the detection
    /// projection (plan item 1.31) so the wizard reads one question whichever answered the scan.
    /// </summary>
    public static DeploymentPlan BuildRoleQuestionPlan(
        IReadOnlyList<DeploymentPlanPart> asPages,
        IReadOnlyList<DeploymentPlanPart> asServer)
    {
        var question = new ClarifyingQuestion(
            "Does your app need to run code on a server, or is it just pages?",
            [
                new ClarifyingQuestionOption(
                    "pages",
                    "Just pages",
                    "Host the web experience without treating the whole repo as a backend service.",
                    asPages),
                new ClarifyingQuestionOption(
                    "server",
                    "It needs a server",
                    "Run the backend or service code and keep it online.",
                    asServer)
            ]);

        return new DeploymentPlan(
            [],
            "low",
            "This repo looks like it could be a website, a server, or both in one place. We want to get that right.",
            question);
    }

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
        ShouldUseCoolifyForServer(profile.Framework, profile.DockerfilePath, preferCoolify);

    /// <summary>
    /// Whether a server goes to Coolify: always by default, and on the legacy Vercel/Railway path still
    /// whenever it builds from a Dockerfile.
    /// </summary>
    public static bool ShouldUseCoolifyForServer(string? framework, string? dockerfilePath, bool preferCoolify) =>
        preferCoolify ||
        !string.IsNullOrWhiteSpace(dockerfilePath) ||
        string.Equals(framework, "docker", StringComparison.OrdinalIgnoreCase);

    /// <summary>The plan for a repository where nothing deployable was found: ask what it is.</summary>
    public static DeploymentPlan BuildLowConfidencePlan(bool preferCoolify)
    {
        var websitePart = new DeploymentPlanPart(
            "website",
            preferCoolify ? ProviderNameValues.Coolify : ProviderNameValues.Vercel,
            RootDirectory: string.Empty,
            BuildCommand: "npm run build",
            InstallCommand: "npm install",
            OutputDirectory: "dist",
            Framework: null);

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
                    "Static files or a site that doesn't need its own always-on server.",
                    [websitePart]),
                new ClarifyingQuestionOption(
                    "server",
                    "It needs a server",
                    "An API, background jobs, or other code that must keep running.",
                    [serverPart])
            ]);

        return new DeploymentPlan(
            [],
            "low",
            "We couldn't tell exactly what kind of app this is yet.",
            question);
    }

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
            DescribeFrontend(websiteProfile.Framework) + " We want to make sure we host it the right way.",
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
        BuildPlainSummary(
            websiteProfile?.Framework,
            serverProfile.Framework,
            serverProfile.DockerfilePath,
            databaseProfile,
            hasWebsite,
            hasWebsite && websiteProfile is not null,
            hasServer,
            preferCoolify);

    /// <summary>
    /// The plan's one-sentence summary from the frameworks alone, so the detection projection (plan
    /// item 1.31) says the same thing the classifier said for the same app.
    /// </summary>
    public static string BuildPlainSummary(
        string? websiteFramework,
        string? serverFramework,
        string? serverDockerfilePath,
        DatabaseRequirementProfile databaseProfile,
        bool hasWebsite,
        bool hasServer,
        bool preferCoolify) =>
        BuildPlainSummary(
            websiteFramework, serverFramework, serverDockerfilePath, databaseProfile,
            hasWebsite, hasWebsite, hasServer, preferCoolify);

    private static string BuildPlainSummary(
        string? websiteFramework,
        string? serverFramework,
        string? serverDockerfilePath,
        DatabaseRequirementProfile databaseProfile,
        bool hasWebsite,
        bool hasWebsiteProfile,
        bool hasServer,
        bool preferCoolify)
    {
        var needsDatabase = databaseProfile.RequiresPostgres || databaseProfile.RequiresRedis;
        var databaseNote = needsDatabase
            ? " We also found it needs a database, so we'll set that up too."
            : string.Empty;

        if (preferCoolify && hasWebsite && hasServer)
        {
            var site = DescribeFrontend(websiteFramework);
            var api = DescribeServer(serverFramework);
            return $"Looks like an app with {site} and {api}. We'll deploy everything to your Coolify server.{databaseNote}";
        }

        if (preferCoolify && hasServer && ShouldUseCoolifyForServer(serverFramework, serverDockerfilePath, preferCoolify: true))
        {
            return $"Looks like {DescribeServer(serverFramework)}. We'll run it on your Coolify server.{databaseNote}";
        }

        if (hasWebsite && hasServer)
        {
            var site = DescribeFrontend(websiteFramework);
            var api = DescribeServer(serverFramework);
            return $"Looks like an app with {site} and {api}. We'll put your site on fast global hosting and your server on a host that keeps it running.{databaseNote}";
        }

        if (hasWebsite && hasWebsiteProfile)
        {
            return $"Looks like {DescribeFrontend(websiteFramework)}. We'll put it on fast global hosting.";
        }

        if (hasServer)
        {
            return $"Looks like {DescribeServer(serverFramework)}. We'll run it on a server that keeps it online.{databaseNote}";
        }

        return "We'll figure out the best way to put this app live.";
    }

    private static string DescribeFrontend(string? framework) => framework switch
    {
        "angular" => "an Angular website",
        "next" => "a Next.js app",
        "nuxt" => "a Nuxt app",
        "sveltekit" => "a SvelteKit app",
        "astro" => "an Astro site",
        "vite" => "a Vite web app",
        "react" => "a React web app",
        _ => "a website"
    };

    private static string DescribeServer(string? framework) => framework switch
    {
        "dotnet" => "a .NET API",
        "node" => "a Node server",
        "python" => "a Python server",
        "go" => "a Go server",
        "rust" => "a Rust server",
        "docker" => "a containerized service",
        _ => "a server"
    };
}
