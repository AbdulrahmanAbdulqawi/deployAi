using DeployAI.Core.Detection;

namespace DeployAI.Infrastructure.Detection.Frameworks;

/// <summary>
/// The JavaScript framework table: everything <c>FrontendBuildDetector</c>, <c>ViteAdapter</c>,
/// <c>AngularAdapter</c>, <c>NodeExpressAdapter</c> and the legacy server detector's Node branch knew,
/// as data (doc 14 §2.3, Phase 1 step 3). Order matters only as a tie-break: when two records of the
/// same role both survive, the earlier one is the answer.
/// </summary>
/// <remarks>
/// <para>
/// Three rules here are the reason the table exists rather than another <c>if</c> chain:
/// </para>
/// <list type="bullet">
/// <item><b>A <c>vite</c> devDependency alone is not evidence.</b> Vite needs its config file or a
/// script that runs <c>vite build</c>. D18 in <c>docs/research/deployat-current-detection.md</c>: a
/// NestJS API whose vitest setup pulled in <c>vite</c> was ranked a "vite" website.</item>
/// <item><b>A server framework supersedes React.</b> D5: an Express server that renders React emails
/// was called "not a server" by one detector and claimed by another, because both keyed off
/// <c>react</c> being present.</item>
/// <item><b>Server dependencies must be runtime dependencies with a start script.</b> <c>express</c>
/// in a Vite app's devDependencies is a mock API, not the app.</item>
/// </list>
/// </remarks>
public static class NodeFrameworkRecords
{
    /// <summary>The prefix Vite inlines into the bundle.</summary>
    private const string VitePrefix = "VITE_";

    /// <summary>Every record, in tie-break order.</summary>
    public static IReadOnlyList<FrameworkRecord> All { get; } =
    [
        // ---- Websites that ship their own server --------------------------------------------------
        new("next", UnitRole.Website,
            Every: [],
            Some: [FrameworkRule.Dependency("next")],
            Supersedes: ["react", "vite"],
            Fallback: false,
            new FrameworkDefaults(BuildScript: "next build", OutputDirectory: ".next", StartCommand: "next start", Port: 3000),
            PublicEnvPrefix: "NEXT_PUBLIC_"),

        new("nuxt", UnitRole.Website,
            Every: [],
            Some: [FrameworkRule.Dependency("nuxt"), FrameworkRule.Dependency("@nuxt/kit")],
            Supersedes: ["vite"],
            Fallback: false,
            new FrameworkDefaults(BuildScript: "nuxt build", OutputDirectory: ".output", StartCommand: "node .output/server/index.mjs", Port: 3000),
            PublicEnvPrefix: "NUXT_PUBLIC_"),

        // adapter-node's output; a SvelteKit app on another adapter says so in svelte.config, which
        // a later item can read.
        new("sveltekit", UnitRole.Website,
            Every: [],
            Some: [FrameworkRule.Dependency("@sveltejs/kit")],
            Supersedes: ["vite"],
            Fallback: false,
            new FrameworkDefaults(BuildScript: "vite build", OutputDirectory: "build", StartCommand: "node build", Port: 3000),
            PublicEnvPrefix: "PUBLIC_"),

        // Static output by default; an SSR adapter is the repository's to declare.
        new("astro", UnitRole.Website,
            Every: [],
            Some: [FrameworkRule.Dependency("astro")],
            Supersedes: ["vite", "react"],
            Fallback: false,
            new FrameworkDefaults(BuildScript: "astro build", OutputDirectory: "dist"),
            PublicEnvPrefix: "PUBLIC_"),

        // ---- Static bundles -----------------------------------------------------------------------
        // The output directory comes from angular.json (AngularWorkspaceReader), never a default:
        // Angular CLI never builds to a bare dist/.
        new("angular", UnitRole.Website,
            Every: [],
            Some: [FrameworkRule.Dependency("@angular/core"), FrameworkRule.File("angular.json")],
            Supersedes: ["vite"],
            Fallback: false,
            new FrameworkDefaults(BuildScript: "ng build"),
            PublicEnvPrefix: null),

        // D18: the devDependency alone is deliberately absent from these rules. A vite.config.* still
        // matches when it holds only vitest's test block (vitest reads vite.config by default): beside
        // Nest that is settled by supersedes; beside Express, Fastify or Koa it becomes a role question,
        // never a "vite website" (pinned by ExpressApiWithItsVitestSetupInViteConfig_AsksWhichRole...).
        new("vite", UnitRole.Website,
            Every: [],
            Some: [FrameworkRule.File("vite.config.*"), FrameworkRule.Script("vite build")],
            Supersedes: ["react"],
            Fallback: false,
            new FrameworkDefaults(BuildScript: "vite build", OutputDirectory: "dist"),
            PublicEnvPrefix: VitePrefix),

        new("cra", UnitRole.Website,
            Every: [],
            Some: [FrameworkRule.Dependency("react-scripts")],
            Supersedes: ["react"],
            Fallback: false,
            new FrameworkDefaults(BuildScript: "react-scripts build", OutputDirectory: "build"),
            PublicEnvPrefix: "REACT_APP_"),

        // ---- Servers ------------------------------------------------------------------------------
        // Nest supersedes Vite too: a vite.config.ts beside a Nest app configures vitest.
        new("nest", UnitRole.Server,
            Every: [FrameworkRule.Dependency("@nestjs/core", includeDev: false)],
            Some: [],
            Supersedes: ["express", "fastify", "koa", "react", "vite"],
            Fallback: false,
            new FrameworkDefaults(BuildScript: "nest build", StartCommand: "node dist/main", Port: 3000),
            PublicEnvPrefix: null),

        ServerRecord("express"),
        ServerRecord("fastify"),
        ServerRecord("koa"),

        // ---- Bun servers (plan item 2.25) ---------------------------------------------------------
        // Before 2.25 a `bun create elysia` scaffold matched nothing: it has no start script, because Bun
        // runs its module directly. No start script is required here; StartCommand settles `bun run
        // <module>` only when a Bun lockfile says Nixpacks will install Bun.
        new("elysia", UnitRole.Server,
            Every: [FrameworkRule.Dependency("elysia", includeDev: false)],
            Some: [],
            Supersedes: ["react", "node"],
            Fallback: false,
            new FrameworkDefaults(Port: 3000, StartsEntryWithBun: true),
            PublicEnvPrefix: null),

        // Hono runs on Bun, Node, Deno and Cloudflare Workers alike; Wrangler's config or types mark the
        // last, which has no server to deploy.
        new("hono", UnitRole.Server,
            Every: [FrameworkRule.Dependency("hono", includeDev: false)],
            Some: [],
            Supersedes: ["react", "node"],
            Fallback: false,
            new FrameworkDefaults(Port: 3000, StartsEntryWithBun: true),
            PublicEnvPrefix: null,
            NotDeployedWhen:
            [
                FrameworkRule.File("wrangler.toml"),
                FrameworkRule.File("wrangler.json"),
                FrameworkRule.File("wrangler.jsonc"),
                FrameworkRule.Dependency("wrangler"),
                FrameworkRule.Dependency("@cloudflare/workers-types"),
            ],
            NotDeployedReason: "a Cloudflare Worker; DeployAt does not deploy Workers"),

        // ---- Fallbacks: only when nothing above matched -------------------------------------------
        new("react", UnitRole.Website,
            Every: [],
            Some: [FrameworkRule.Dependency("react-dom")],
            // A React site on Bun carries a module field too; it is still a website, not a Bun server.
            Supersedes: ["node", "bun"],
            Fallback: true,
            new FrameworkDefaults(OutputDirectory: "dist"),
            PublicEnvPrefix: null),

        // The legacy server detector's Node rule: a package that is no front end and can be started — and
        // its HasDevOnlyStartScript guard: a start that runs a front end's dev server is not a server,
        // and deploying it as one serves an unbuilt development bundle in production.
        new("node", UnitRole.Server,
            Every:
            [
                FrameworkRule.StartScript(),
                FrameworkRule.NoScript("vite", "start"),
                FrameworkRule.NoScript("ng serve", "start"),
                FrameworkRule.NoScript("next dev", "start"),
            ],
            Some: [],
            Supersedes: [],
            Fallback: true,
            new FrameworkDefaults(Port: 3000),
            PublicEnvPrefix: null),

        // A Bun server on no framework DeployAI knows: `Bun.serve` in the module, started as Bun starts
        // it. The start script's absence keeps it apart from the node record; the lockfile is what makes
        // Nixpacks install Bun at all. Bun.serve reads PORT, else 3000.
        new("bun", UnitRole.Server,
            Every: [FrameworkRule.PackageManager(PackageManagerNames.Bun), FrameworkRule.EntryFile(), FrameworkRule.NoStartScript()],
            Some: [],
            Supersedes: [],
            Fallback: true,
            new FrameworkDefaults(Port: 3000, StartsEntryWithBun: true),
            PublicEnvPrefix: null),

        new("static", UnitRole.Website,
            Every: [FrameworkRule.File("index.html"), FrameworkRule.NoFile("package.json")],
            Some: [],
            Supersedes: [],
            Fallback: true,
            new FrameworkDefaults(OutputDirectory: "."),
            PublicEnvPrefix: null),
    ];

    /// <summary>
    /// A Node HTTP framework: a runtime dependency plus a start script. Supersedes React (D5) but not
    /// Vite — an Express app with a vite.config may really be serving the bundle it builds, and that
    /// is a question for the user, not a guess.
    /// </summary>
    private static FrameworkRecord ServerRecord(string slug) =>
        new(slug, UnitRole.Server,
            Every: [FrameworkRule.Dependency(slug, includeDev: false), FrameworkRule.StartScript()],
            Some: [],
            Supersedes: ["react"],
            Fallback: false,
            new FrameworkDefaults(Port: 3000),
            PublicEnvPrefix: null);
}
