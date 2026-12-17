using DeployAI.Core.Deployments;
using DeployAI.Core.Providers;

namespace DeployAI.Infrastructure.GitHub;

/// <summary>
/// The deployment plan's shared shapes and wording: the plan kind for a set of parts, the "pages or a
/// server?" question, where a server goes, and the one-sentence summary.
/// </summary>
/// <remarks>
/// These lived on the scan-time classifier, and the detection projection (plan item 1.31)
/// called them there so the wizard read one question and one summary whichever answered the scan.
/// Plan item 1.43 retired the classifier as an answer, so they moved here, where the projection can
/// keep using them; plan item 1.45 deleted the classifier itself.
/// </remarks>
public static class DeploymentPlanShapes
{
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

    internal static string BuildPlainSummary(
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

    internal static string DescribeFrontend(string? framework) => framework switch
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
        // Detection's Python framework slugs pass through to the plan (plan item 1.43), so a Flask API
        // is described as what it is rather than as "a server".
        "python" or "django" or "fastapi" or "flask" => "a Python server",
        "go" => "a Go server",
        "rust" => "a Rust server",
        // Detection's PHP slugs (plan item 2.8).
        "php" or "laravel" or "symfony" => "a PHP server",
        "rails" or "rack" => "a Ruby server",
        // Detection's Java slugs (plan item 2.13).
        "spring-boot" or "java" => "a Java server",
        // Detection's Elixir slugs (plan item 2.20).
        "phoenix" or "plug" or "elixir" => "an Elixir server",
        // Detection's Deno slugs (plan item 2.23).
        "fresh" or "deno" => "a Deno server",
        // Detection's Bun slugs (plan item 2.25). Hono also runs on Node, so it is named for itself.
        "elysia" or "bun" => "a Bun server",
        "hono" => "a Hono server",
        "docker" => "a containerized service",
        _ => "a server"
    };
}
