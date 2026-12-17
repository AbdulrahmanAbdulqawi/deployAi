using System.Text;
using System.Text.RegularExpressions;
using DeployAI.Core.Deployments.Generation;
using DeployAI.Core.Detection;

namespace DeployAI.Infrastructure.Adapters;

/// <summary>
/// Generates a Dockerfile for a server-rendered JavaScript frontend (Next.js, Nuxt, SvelteKit,
/// Remix) that Coolify's Nixpacks build pack cannot configure correctly.
/// <para>
/// The reason this exists rather than letting Nixpacks handle it: Coolify only passes its own
/// <c>NIXPACKS_*</c> and <c>COOLIFY_*</c> variables to a Nixpacks build, never the application's
/// environment. Frameworks in this family compile public values into the bundle at build time
/// (Next.js inlines <c>NEXT_PUBLIC_*</c>, Vite <c>VITE_*</c>), so the build silently bakes in
/// whatever the source's fallback is — typically a localhost URL — and the deployed site then
/// calls the developer's machine. Owning the Dockerfile lets those values be declared as build
/// args, which is the only point at which they can reach the bundle.
/// </para>
/// </summary>
public static class SsrFrontendDockerfile
{
    /// <summary>The port Node frontends listen on by default, and what Coolify's proxy routes to.</summary>
    public const int ContainerPort = 3000;

    private const int DefaultNodeMajor = 22;

    /// <summary>
    /// Prefixes whose values a frontend build compiles into the bundle. Only these are emitted as
    /// build args: a secret has no business in a browser bundle, and anything the server reads at
    /// runtime is already supplied by the container environment.
    /// </summary>
    private static readonly string[] PublicEnvPrefixes =
        ["NEXT_PUBLIC_", "NUXT_PUBLIC_", "PUBLIC_", "VITE_", "REACT_APP_", "GATSBY_"];

    /// <summary>
    /// Packages whose presence means the build output is a Node server that has to be run, rather
    /// than files that have to be served.
    /// </summary>
    /// <remarks>
    /// Evidence, not framework name, because the same framework can be either. A plain Angular app
    /// builds to static files; add <c>@angular/ssr</c> and it builds a server. Deciding by name got
    /// Mirqab a runtime stage that ran <c>npm run start</c> — which for that project is
    /// <c>ng serve</c>, the development server. It bound to localhost:4200 inside the container
    /// while the proxy routed to 3000, so the build succeeded, the container stayed up, and every
    /// request got 502.
    /// </remarks>
    private static readonly string[] ServerRuntimePackages =
    [
        "next", "nuxt", "@nuxt/kit", "@sveltejs/kit", "@remix-run/node", "@remix-run/serve",
        "@angular/ssr", "@nguniversal/express-engine", "@astrojs/node", "@sveltejs/adapter-node"
    ];

    /// <param name="packageJsonContent">Used to pick the Node major from <c>engines.node</c>, to
    /// tell whether a lockfile-based install is safe, and to tell a build that produces a server
    /// from one that produces files.</param>
    /// <param name="hasLockfile"><c>npm ci</c> requires a lockfile and fails without one. Kept for
    /// callers that only know whether <c>package-lock.json</c> exists; a non-null
    /// <paramref name="lockfileName"/> implies it.</param>
    /// <param name="buildTimeEnvKeys">Keys the app's build inlines; non-public ones are ignored.</param>
    /// <param name="installCommand">The repo's own install command when detection found one; it
    /// reflects how the project is actually built, so it wins over anything inferred here.</param>
    /// <param name="outputDirectory">Where the build writes its files. Required to serve a static
    /// build; ignored when the app ships its own server.</param>
    /// <param name="packageManager">The unit's package manager, one of <see cref="PackageManagerNames"/>'
    /// Node values. Anything else builds with npm, as every image did before managers were read.</param>
    /// <param name="lockfileName">The lockfile's file name when one is committed beside the
    /// package.json (<c>pnpm-lock.yaml</c>); null when there is none.</param>
    /// <param name="copyTreeBeforeInstall">The app is its own workspace root and that workspace has
    /// other members: their package.json files have to be in the image before the install runs.</param>
    /// <param name="releaseCommand">The app's migration command detection settled (prisma migrate deploy),
    /// run in the new container before the app starts; a failure stops the start, so the old version keeps
    /// serving. Null starts the app directly.</param>
    public static string Build(
        string? packageJsonContent,
        bool hasLockfile = false,
        IReadOnlyList<string>? buildTimeEnvKeys = null,
        string? buildCommand = null,
        string? startCommand = null,
        string? installCommand = null,
        string? outputDirectory = null,
        string packageManager = PackageManagerNames.Npm,
        string? lockfileName = null,
        bool copyTreeBeforeInstall = false,
        string? releaseCommand = null)
    {
        var manager = NodeManager.For(packageManager);
        hasLockfile = hasLockfile || !string.IsNullOrWhiteSpace(lockfileName);
        var nodeMajor = ResolveNodeMajorOrDefault(packageJsonContent);
        var install = string.IsNullOrWhiteSpace(installCommand)
            ? manager.DefaultInstall(hasLockfile)
            : installCommand.Trim();
        var build = string.IsNullOrWhiteSpace(buildCommand) ? $"{manager.Runner} run build" : buildCommand.Trim();
        var start = string.IsNullOrWhiteSpace(startCommand) ? $"{manager.Runner} run start" : startCommand.Trim();

        var builder = new StringBuilder();
        // First line, so the provisioner can tell this file from one the user wrote. What follows
        // must not repeat the pre-marker header, which GeneratedDockerfile still recognises as ours.
        builder.AppendLine(GeneratedDockerfile.Marker);
        builder.AppendLine("# Coolify's Nixpacks build receives none of the app's environment, so public");
        builder.AppendLine("# values a frontend inlines at build time are declared as build args below —");
        builder.AppendLine("# without them the bundle keeps its source fallback (localhost).");
        builder.AppendLine($"FROM node:{nodeMajor}-alpine AS build");
        builder.AppendLine("WORKDIR /app");
        AppendManagerSetup(builder, manager.Setup, nodeMajor);
        AppendPinnedNpm(builder, manager, packageJsonContent);
        // An app's own install-time script runs inside the install and can read any file: the Next.js test
        // app's postinstall is `prisma generate`, and with only package.json in the image it failed on a
        // missing prisma/schema.prisma (2026-12-15). Same remedy as workspace members.
        if (manager.CopyTreeBeforeInstall || copyTreeBeforeInstall || HasOwnInstallScript(packageJsonContent))
        {
            // Yarn Berry reads .yarnrc.yml and .yarn/ (its pinned release, its plugins) at install
            // time, and neither has to exist: a COPY naming a missing path fails the build. A root app
            // declaring workspaces is the same shape for every manager: the install reads each
            // member's package.json, and which exist depends on the member globs (plan item 2.24).
            // So the whole tree goes in first, and the cached install layer is given up.
            builder.AppendLine("COPY . .");
            builder.AppendLine($"RUN {install}");
        }
        else
        {
            // Dependencies are copied first so an unchanged manifest keeps the install layer cached.
            builder.AppendLine($"COPY package.json {manager.InstallFiles} ./");
            builder.AppendLine($"RUN {install}");
            builder.AppendLine("COPY . .");
        }

        foreach (var key in ResolvePublicKeys(buildTimeEnvKeys))
        {
            // ARG declares it; ENV makes it visible to the build command's process, which is what
            // the framework actually reads. Values are supplied by the builder at build time.
            builder.AppendLine($"ARG {key}");
            builder.AppendLine($"ENV {key}=${key}");
        }

        builder.AppendLine($"RUN {build}");
        builder.AppendLine();

        if (!ShipsOwnServer(packageJsonContent) && !string.IsNullOrWhiteSpace(outputDirectory))
        {
            AppendStaticRuntime(builder, outputDirectory!);
            return Lf(builder);
        }

        // Both runtime stages stay on alpine: DeployAt gates the release on Coolify's health check,
        // which runs curl or wget inside this container, and alpine's busybox wget is what answers.
        // A slim Debian base has neither, and would need one installed or every deploy fails.
        builder.AppendLine($"FROM node:{nodeMajor}-alpine");
        builder.AppendLine("WORKDIR /app");
        builder.AppendLine("ENV NODE_ENV=production");
        // Only what the start command itself runs: a `node server.js` start needs no package manager
        // in the image, and an npm one has it already.
        AppendManagerSetup(builder, RuntimeSetupFor(start, manager), nodeMajor);
        // The whole built tree is carried over rather than a standalone bundle: `output: "standalone"`
        // is opt-in per project, and copying everything works whether or not it is enabled.
        builder.AppendLine("COPY --from=build /app ./");
        if (RuntimeSetupFor(start, manager) == ManagerSetup.Corepack)
        {
            // Corepack's shims fetch the manager the first time it runs. Run it once here, with the
            // app's package.json (and so its packageManager pin) in place, so the container does not
            // download it on every start -- or fail to start where it cannot reach the registry.
            builder.AppendLine($"RUN {FirstToken(start)} --version");
        }
        builder.AppendLine($"ENV PORT={ContainerPort}");
        builder.AppendLine($"EXPOSE {ContainerPort}");
        // The Next.js test app built from this file, which the Nixpacks migration wrapper never reaches, and
        // its tables were never made (2026-12-15). exec keeps the app PID 1, as the exec form does below.
        builder.Append(string.IsNullOrWhiteSpace(releaseCommand)
            ? $"CMD {ToExecForm(start)}"
            : $"CMD [\"sh\", \"-c\", \"{$"{releaseCommand.Trim()} && exec {start}".Replace("\\", "\\\\").Replace("\"", "\\\"")}\"]");

        return Lf(builder);
    }

    /// <summary>
    /// The image for a member of a Node workspace (pnpm, npm, yarn or bun workspaces, usually under
    /// Turborepo or Nx), built with the workspace root as its context.
    /// </summary>
    /// <remarks>
    /// <see cref="Build"/> installs from the app directory alone, which a member cannot do: its
    /// lockfile, its <c>pnpm-workspace.yaml</c> and every <c>workspace:*</c> package it imports sit at
    /// the root. The member's image used to be built from its own directory anyway, and a pnpm/Turbo
    /// site failed before its build started (plan item 2.10). Here the whole workspace goes in, the
    /// manager installs at the root with its lockfile, and the build runs there through the
    /// workspace's own filter; the app then runs from its directory.
    /// </remarks>
    /// <param name="appPackageJsonContent">The member's package.json: its <c>engines.node</c>, and
    /// whether its build output is a server or files.</param>
    /// <param name="rootPackageJsonContent">The workspace root's package.json; its <c>engines.node</c>
    /// is the answer when the member declares none.</param>
    /// <param name="appDirectory">The member's directory relative to the workspace root.</param>
    /// <param name="packageManager">The workspace's manager, one of <see cref="PackageManagerNames"/>'
    /// Node values.</param>
    /// <param name="lockfileName">The root's lockfile name; null when none is committed.</param>
    /// <param name="buildCommand">Run at the workspace root, so already filtered to this member.</param>
    /// <param name="startCommand">Run in the member's directory; the manager's <c>run start</c> when null.</param>
    /// <param name="outputDirectory">The build output relative to the member's directory; served when
    /// the member builds to files.</param>
    public static string BuildWorkspaceMember(
        string? appPackageJsonContent,
        string? rootPackageJsonContent,
        string appDirectory,
        string packageManager,
        string? lockfileName,
        string buildCommand,
        string? startCommand,
        string? outputDirectory,
        IReadOnlyList<string>? buildTimeEnvKeys = null)
    {
        var manager = NodeManager.For(packageManager);
        var appDir = appDirectory.Trim().Replace('\\', '/').Trim('/');
        var (nodeMajor, _) = ResolveWorkspaceNodeMajor(appPackageJsonContent, rootPackageJsonContent, rootReadable: true);
        var start = string.IsNullOrWhiteSpace(startCommand) ? $"{manager.Runner} run start" : startCommand.Trim();

        var builder = new StringBuilder();
        builder.AppendLine(GeneratedDockerfile.Marker);
        builder.AppendLine("# Built from the workspace root: the lockfile and the workspace packages this app");
        builder.AppendLine("# imports live there. Public values a frontend inlines at build time are declared");
        builder.AppendLine("# as build args below -- Coolify's Nixpacks build would never pass them.");
        builder.AppendLine($"FROM node:{nodeMajor}-alpine AS build");
        builder.AppendLine("WORKDIR /app");
        AppendManagerSetup(builder, manager.Setup, nodeMajor);
        // packageManager is a workspace-root field; a member's own is the fallback.
        AppendPinnedNpm(builder, manager, rootPackageJsonContent, appPackageJsonContent);
        // The whole tree before the install, for every manager: which manifests a workspace install
        // reads depends on its member globs, and a COPY naming a missing path fails the build.
        builder.AppendLine("COPY . .");
        builder.AppendLine($"RUN {manager.DefaultInstall(!string.IsNullOrWhiteSpace(lockfileName))}");

        foreach (var key in ResolvePublicKeys(buildTimeEnvKeys))
        {
            builder.AppendLine($"ARG {key}");
            builder.AppendLine($"ENV {key}=${key}");
        }

        builder.AppendLine($"RUN {buildCommand.Trim()}");
        builder.AppendLine();

        if (!ShipsOwnServer(appPackageJsonContent) && !string.IsNullOrWhiteSpace(outputDirectory))
        {
            var output = outputDirectory.Trim().Replace('\\', '/').Trim('/');
            AppendStaticRuntime(builder, appDir.Length == 0 ? output : $"{appDir}/{output}");
            return Lf(builder);
        }

        builder.AppendLine($"FROM node:{nodeMajor}-alpine");
        builder.AppendLine("WORKDIR /app");
        builder.AppendLine("ENV NODE_ENV=production");
        AppendManagerSetup(builder, RuntimeSetupFor(start, manager), nodeMajor);
        // The workspace's node_modules (hoisted, or pnpm's symlinked store) is at the root, and the
        // member's own links point into it: the tree is carried over whole.
        builder.AppendLine("COPY --from=build /app ./");
        builder.AppendLine(appDir.Length == 0 ? "WORKDIR /app" : $"WORKDIR /app/{appDir}");
        if (RuntimeSetupFor(start, manager) == ManagerSetup.Corepack)
        {
            // Run once with the workspace's packageManager pin in reach, so the container does not
            // fetch the manager on every start.
            builder.AppendLine($"RUN {FirstToken(start)} --version");
        }
        builder.AppendLine($"ENV PORT={ContainerPort}");
        builder.AppendLine($"EXPOSE {ContainerPort}");
        builder.Append($"CMD {ToExecForm(start)}");

        return Lf(builder);
    }

    /// <summary>
    /// Whether <paramref name="lockfileName"/> is the lockfile <paramref name="manager"/> reads.
    /// </summary>
    /// <remarks>
    /// A frozen install needs its own manager's lockfile and refuses to run on anyone else's: a
    /// <c>packageManager: pnpm@9</c> repository carrying only package-lock.json ran
    /// <c>pnpm install --frozen-lockfile</c> and failed before its build started (plan item 2.24).
    /// </remarks>
    public static bool LockfileBelongsTo(string manager, string lockfileName) => manager switch
    {
        PackageManagerNames.Npm => lockfileName is "package-lock.json" or "npm-shrinkwrap.json",
        PackageManagerNames.Pnpm => lockfileName == "pnpm-lock.yaml",
        PackageManagerNames.Yarn or PackageManagerNames.YarnBerry => lockfileName == "yarn.lock",
        PackageManagerNames.Bun => lockfileName is "bun.lock" or "bun.lockb",
        _ => false,
    };

    /// <summary>
    /// The builder's text with LF line endings. <c>AppendLine</c> writes the host's newline, so DeployAt
    /// running on Windows wrote CRLF Dockerfiles into users' repositories, and an unchanged file read
    /// back as changed (three tests failed only on Windows for this).
    /// </summary>
    private static string Lf(System.Text.StringBuilder builder) =>
        builder.ToString().Replace("\r\n", "\n", StringComparison.Ordinal);

    /// <summary>The lockfile a repository on <paramref name="manager"/> would commit.</summary>
    public static string LockfileFor(string manager) => manager switch
    {
        PackageManagerNames.Pnpm => "pnpm-lock.yaml",
        PackageManagerNames.Yarn or PackageManagerNames.YarnBerry => "yarn.lock",
        PackageManagerNames.Bun => "bun.lock",
        _ => "package-lock.json",
    };

    /// <summary>What an image has to add before a package manager can run in it.</summary>
    private enum ManagerSetup
    {
        /// <summary>The official node image already has it (npm).</summary>
        None,

        /// <summary>Yarn 1: shipped by node images before 25, not guaranteed from 25 on.</summary>
        YarnClassic,

        /// <summary>pnpm and Yarn Berry, through corepack's shims.</summary>
        Corepack,

        /// <summary>Bun, which no node image ships.</summary>
        Bun,
    }

    /// <summary>
    /// How one package manager installs, builds and runs inside the generated image.
    /// </summary>
    /// <param name="Runner">The executable a default <c>run build</c>/<c>run start</c> goes through.</param>
    /// <param name="InstallFiles">What is copied beside package.json before the install, so an unchanged
    /// manifest keeps the install layer cached. Globs, because each may be absent and a COPY of a
    /// missing literal path fails the build.</param>
    private sealed record NodeManager(
        string Name,
        string Runner,
        ManagerSetup Setup,
        string InstallFiles,
        bool CopyTreeBeforeInstall,
        Func<bool, string> DefaultInstall)
    {
        private static readonly NodeManager Npm = new(
            PackageManagerNames.Npm, "npm", ManagerSetup.None, "package-lock.json*", false,
            hasLockfile => ResolveInstallCommand(null, hasLockfile));

        // pnpm 10 keeps install settings (onlyBuiltDependencies, overrides) in pnpm-workspace.yaml even
        // in a single-package repository, and .npmrc carries the rest; an install without them builds
        // a different dependency tree from the one the lockfile was written against.
        private static readonly NodeManager Pnpm = new(
            PackageManagerNames.Pnpm, "pnpm", ManagerSetup.Corepack, "pnpm-lock.yaml* pnpm-workspace.yaml* .npmrc*", false,
            hasLockfile => hasLockfile ? "pnpm install --frozen-lockfile" : "pnpm install");

        private static readonly NodeManager Yarn = new(
            PackageManagerNames.Yarn, "yarn", ManagerSetup.YarnClassic, "yarn.lock*", false,
            hasLockfile => hasLockfile ? "yarn install --frozen-lockfile" : "yarn install");

        // --immutable refuses to create a lockfile as well as to change one, so it needs one to hold.
        private static readonly NodeManager YarnBerry = new(
            PackageManagerNames.YarnBerry, "yarn", ManagerSetup.Corepack, "", true,
            hasLockfile => hasLockfile ? "yarn install --immutable" : "yarn install");

        private static readonly NodeManager Bun = new(
            PackageManagerNames.Bun, "bun", ManagerSetup.Bun, "bun.lock* bun.lockb*", false,
            hasLockfile => hasLockfile ? "bun install --frozen-lockfile" : "bun install");

        public static NodeManager For(string? name) => name switch
        {
            PackageManagerNames.Pnpm => Pnpm,
            PackageManagerNames.Yarn => Yarn,
            PackageManagerNames.YarnBerry => YarnBerry,
            PackageManagerNames.Bun => Bun,
            _ => Npm,
        };
    }

    /// <summary>
    /// The runtime stage needs a manager only when the start command runs one. Yarn is set up through
    /// corepack only for Berry; Yarn 1 is the one node images before 25 already ship.
    /// </summary>
    private static ManagerSetup RuntimeSetupFor(string start, NodeManager manager) => FirstToken(start) switch
    {
        "pnpm" or "pnpx" => ManagerSetup.Corepack,
        "yarn" when manager.Name == PackageManagerNames.YarnBerry => ManagerSetup.Corepack,
        "yarn" => ManagerSetup.YarnClassic,
        "bun" or "bunx" => ManagerSetup.Bun,
        _ => ManagerSetup.None,
    };

    private static void AppendManagerSetup(StringBuilder builder, ManagerSetup setup, int nodeMajor)
    {
        switch (setup)
        {
            case ManagerSetup.Corepack:
                if (nodeMajor >= FirstNodeWithoutCorepack)
                {
                    // Node 25 stopped bundling corepack; without this `corepack enable` is not found.
                    builder.AppendLine("RUN npm install -g corepack@latest");
                }

                // A build has no terminal to answer corepack's "download pnpm?" prompt.
                builder.AppendLine("ENV COREPACK_ENABLE_DOWNLOAD_PROMPT=0");
                builder.AppendLine("RUN corepack enable");
                break;
            case ManagerSetup.Bun:
                builder.AppendLine("RUN npm install -g bun");
                break;
            case ManagerSetup.YarnClassic when nodeMajor >= FirstNodeWithoutCorepack:
                // Node images from 25 on are not guaranteed to carry Yarn 1, as earlier ones did. Guarded,
                // so an image that still has Yarn 1 keeps it; below 25 nothing is added, and an existing
                // Yarn app's Dockerfile comes back byte for byte (plan item 2.24).
                builder.AppendLine("RUN command -v yarn >/dev/null || npm install -g yarn@1");
                break;
        }
    }

    private const int FirstNodeWithoutCorepack = 25;

    private static string FirstToken(string command) =>
        command.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) is [var first, ..]
            ? first
            : string.Empty;

    /// <summary>
    /// Serves a built single-page app: the files, on the port the proxy routes to, with unknown
    /// paths falling back to index.html so a deep link or a refresh reaches the router instead of a
    /// 404.
    /// </summary>
    private static void AppendStaticRuntime(StringBuilder builder, string outputDirectory)
    {
        var output = outputDirectory.Trim().Replace('\\', '/').Trim('/');

        builder.AppendLine("# This app builds to files, not to a server, so they are served directly.");
        builder.AppendLine("# Running its start script instead would launch the framework's development");
        builder.AppendLine("# server, which listens on its own port and never sees the proxy's traffic.");
        builder.AppendLine("FROM nginx:alpine");
        builder.AppendLine($"COPY --from=build /app/{output} /usr/share/nginx/html");
        // Single-quoted so the shell leaves $uri for nginx rather than expanding it to nothing.
        builder.AppendLine(
            "RUN printf '%s' 'server { listen " + ContainerPort + "; " +
            "root /usr/share/nginx/html; " +
            "location / { try_files $uri $uri/ /index.html; } }' > /etc/nginx/conf.d/default.conf");
        builder.AppendLine($"EXPOSE {ContainerPort}");
        builder.Append("CMD [\"nginx\", \"-g\", \"daemon off;\"]");
    }

    /// <summary>
    /// Whether the build output is a server to run rather than files to serve.
    /// </summary>
    public static bool ShipsOwnServer(string? packageJsonContent)
    {
        if (string.IsNullOrWhiteSpace(packageJsonContent))
        {
            // Nothing to judge by. A Node runtime stage is the safer default: it is what every
            // framework this generator was written for needs, and it fails loudly rather than
            // serving an empty directory.
            return true;
        }

        return ServerRuntimePackages.Any(package => DeclaresDependency(packageJsonContent, package));
    }

    private static bool DeclaresDependency(string packageJsonContent, string package) =>
        Regex.IsMatch(
            packageJsonContent,
            $@"""{Regex.Escape(package)}""\s*:",
            RegexOptions.IgnoreCase);

    /// <summary>
    /// <c>npm ci</c> is the reproducible install, but it refuses to run when package-lock.json has
    /// drifted from package.json — a common state in real repos, and one Nixpacks never surfaced
    /// because it used <c>npm install</c>. Falling back keeps a drifted lockfile from turning a
    /// working deploy into a build failure, while still preferring the locked install when it holds.
    /// </summary>
    /// <summary>
    /// True when the app's package.json declares a script npm, pnpm, yarn or bun runs as part of installing
    /// the app itself (preinstall, install, postinstall, prepare). Unreadable JSON is false: the cached
    /// layout is what every image had before.
    /// </summary>
    internal static bool HasOwnInstallScript(string? packageJsonContent)
    {
        if (string.IsNullOrWhiteSpace(packageJsonContent))
        {
            return false;
        }

        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(packageJsonContent);
            return document.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object
                && document.RootElement.TryGetProperty("scripts", out var scripts)
                && scripts.ValueKind == System.Text.Json.JsonValueKind.Object
                && InstallScripts.Any(name => scripts.TryGetProperty(name, out var value)
                    && value.ValueKind == System.Text.Json.JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(value.GetString()));
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
    }

    private static readonly string[] InstallScripts = ["preinstall", "install", "postinstall", "prepare"];

        public static string ResolveInstallCommand(string? installCommand, bool hasLockfile)
    {
        if (!string.IsNullOrWhiteSpace(installCommand))
        {
            return installCommand.Trim();
        }

        return hasLockfile ? "npm ci || npm install" : "npm install";
    }

    /// <summary>
    /// Reads <c>engines.node</c> (e.g. "&gt;=22.12.0") so the image satisfies what the framework
    /// requires — Next 16 refuses older Node, and a mismatch only surfaces as an install warning.
    /// </summary>
    /// <summary>
    /// The Node major this app should be built on: what it asks for, or a current default.
    /// </summary>
    /// <remarks>
    /// Exposed because the same answer is needed outside the generated Dockerfile. Coolify's
    /// Nixpacks build defaults to Node 18 when a package.json declares no engines, which is older
    /// than Angular, Next and Vite now accept — so a repository that says nothing about Node fails
    /// its build on a version nobody chose. Coolify prints the remedy in the build log and expects a
    /// human to go and set NIXPACKS_NODE_VERSION; DeployAI can set it from here instead.
    /// </remarks>
    public static int ResolveNodeMajorOrDefault(string? packageJsonContent) =>
        ResolveNodeMajor(packageJsonContent) ?? DefaultNodeMajor;

    /// <summary>
    /// The Node major a workspace member is built on -- its own <c>engines.node</c>, else the
    /// workspace root's, else the default -- and, when it is the default, why.
    /// </summary>
    /// <remarks>
    /// The default used to be taken in silence whether the root declared nothing or could not be read
    /// at all (plan item 2.26). Those are different answers: the first is the repository's, the second
    /// is DeployAt not having looked, and only the second can be wrong about what the app needs.
    /// </remarks>
    /// <param name="rootReadable">False when the root's package.json exists but its text could not be
    /// had; a root with no package.json at all is readable and declares nothing.</param>
    /// <returns>The major, and a reason only when it is the default.</returns>
    public static (int Major, string? Reason) ResolveWorkspaceNodeMajor(
        string? appPackageJson, string? rootPackageJson, bool rootReadable)
    {
        if ((ResolveNodeMajor(appPackageJson) ?? ResolveNodeMajor(rootPackageJson)) is { } declared)
        {
            return (declared, null);
        }

        return (DefaultNodeMajor, rootReadable
            ? "neither the app's package.json nor the workspace root's declares engines.node"
            : "the workspace root's package.json could not be read");
    }

    public static int? ResolveNodeMajor(string? packageJsonContent)
    {
        if (string.IsNullOrWhiteSpace(packageJsonContent))
        {
            return null;
        }

        var match = Regex.Match(
            packageJsonContent,
            @"""engines""\s*:\s*\{[^}]*""node""\s*:\s*""[^""\d]*(\d+)",
            RegexOptions.IgnoreCase | RegexOptions.Singleline);

        return match.Success && int.TryParse(match.Groups[1].Value, out var major) ? major : null;
    }

    /// <summary>
    /// The exact npm a <c>packageManager: npm@x.y.z</c> field pins, without corepack's <c>+sha…</c> suffix;
    /// null for any other manager, a range or tag, or a value that is not a plain version.
    /// </summary>
    /// <remarks>
    /// Applyat (2026-12-10): the pin was npm 11, the node:22 image carries npm 10, and <c>npm ci</c> called
    /// the npm-11 lockfile out of sync. Corepack, which honours the field for pnpm and Yarn, does not manage
    /// npm, so the image has to install it. Only a strict version is accepted: the value goes into a
    /// <c>RUN</c> line.
    /// </remarks>
    public static string? ResolvePinnedNpmVersion(string? packageJsonContent)
    {
        if (string.IsNullOrWhiteSpace(packageJsonContent))
        {
            return null;
        }

        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(packageJsonContent);
            if (document.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object
                || !document.RootElement.TryGetProperty("packageManager", out var field)
                || field.ValueKind != System.Text.Json.JsonValueKind.String)
            {
                return null;
            }

            var match = NpmPin.Match(field.GetString()!.Trim());
            return match.Success ? match.Groups[1].Value : null;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private static readonly Regex NpmPin = new(
        @"^npm@(\d+\.\d+\.\d+(?:-[0-9A-Za-z.]+)?)(?:\+[0-9A-Za-z.]+)?$", RegexOptions.CultureInvariant);

    /// <summary>Installs the npm the repository pins, before anything npm runs.</summary>
    private static void AppendPinnedNpm(StringBuilder builder, NodeManager manager, params string?[] packageJsons)
    {
        if (manager.Name != PackageManagerNames.Npm)
        {
            return;
        }

        if (packageJsons.Select(ResolvePinnedNpmVersion).FirstOrDefault(v => v is not null) is { } version)
        {
            builder.AppendLine("# package.json pins this npm; the lockfile was written by it.");
            builder.AppendLine($"RUN npm install -g npm@{version}");
        }
    }

    public static IReadOnlyList<string> ResolvePublicKeys(IReadOnlyList<string>? keys) =>
        (keys ?? [])
            .Where(key => !string.IsNullOrWhiteSpace(key))
            .Select(key => key.Trim())
            .Where(key => PublicEnvPrefixes.Any(prefix => key.StartsWith(prefix, StringComparison.Ordinal)))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(key => key, StringComparer.Ordinal)
            .ToList();

    /// <summary>
    /// Exec form avoids a shell wrapper, so the Node process is PID 1 and receives the stop signal
    /// instead of being killed after a timeout.
    /// </summary>
    private static string ToExecForm(string command)
    {
        var parts = command.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return "[" + string.Join(", ", parts.Select(part => $"\"{part}\"")) + "]";
    }
}
