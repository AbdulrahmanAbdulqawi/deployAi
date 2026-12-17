using DeployAI.Core.Deployments.Generation;
using DeployAI.Core.Detection;
using DeployAI.Infrastructure.Adapters;

namespace DeployAI.Tests.Adapters;

public class SsrFrontendDockerfileTests
{
    private const string PackageJsonWithEngines = """
        {
          "name": "web",
          "engines": { "node": ">=22.12.0" },
          "dependencies": { "next": "16.2.10" }
        }
        """;

    [Fact]
    // The whole point of owning this Dockerfile: Coolify's Nixpacks build never passes the app's
    // env to `npm run build`, so a Next.js bundle keeps its localhost fallback. The public keys
    // have to be declared as build args and exported before the build command runs.
    public void Build_DeclaresPublicKeysAsBuildArgsBeforeTheBuildCommand()
    {
        var dockerfile = SsrFrontendDockerfile.Build(
            PackageJsonWithEngines,
            hasLockfile: true,
            buildTimeEnvKeys: ["NEXT_PUBLIC_API_URL"]);

        Assert.Contains("ARG NEXT_PUBLIC_API_URL", dockerfile);
        Assert.Contains("ENV NEXT_PUBLIC_API_URL=$NEXT_PUBLIC_API_URL", dockerfile);

        var argIndex = dockerfile.IndexOf("ARG NEXT_PUBLIC_API_URL", StringComparison.Ordinal);
        var buildIndex = dockerfile.IndexOf("RUN npm run build", StringComparison.Ordinal);
        Assert.True(argIndex < buildIndex, "the build arg must be set before the build runs, or it is not inlined");
    }

    [Fact]
    // Secrets and server-only runtime settings must not become build args: a build arg for a
    // browser bundle is public by definition, and runtime values already come from the container.
    public void Build_IgnoresKeysThatAreNotPublicBuildTimeValues()
    {
        var dockerfile = SsrFrontendDockerfile.Build(
            PackageJsonWithEngines,
            hasLockfile: true,
            buildTimeEnvKeys: ["NEXT_PUBLIC_API_URL", "Tickets__SigningKey", "DATABASE_URL"]);

        Assert.Contains("ARG NEXT_PUBLIC_API_URL", dockerfile);
        Assert.DoesNotContain("Tickets__SigningKey", dockerfile);
        Assert.DoesNotContain("DATABASE_URL", dockerfile);
    }

    [Fact]
    // Next 16 refuses to run on older Node, and the mismatch otherwise shows up only as an
    // EBADENGINE warning during install — then fails later in a way that reads as a build error.
    public void Build_UsesTheNodeMajorTheProjectRequires()
    {
        var dockerfile = SsrFrontendDockerfile.Build(PackageJsonWithEngines, hasLockfile: true);

        Assert.Contains("FROM node:22-alpine AS build", dockerfile);
    }

    [Fact]
    public void Build_FallsBackToADefaultNodeMajor_WhenEnginesAreUnspecified()
    {
        var dockerfile = SsrFrontendDockerfile.Build("""{ "name": "web" }""", hasLockfile: true);

        Assert.Contains("FROM node:22-alpine", dockerfile);
    }

    [Fact]
    // npm ci requires a lockfile and hard-fails without one, which would turn a deployable repo
    // into a build error for no reason.
    public void Build_UsesNpmInstall_WhenThereIsNoLockfile()
    {
        var dockerfile = SsrFrontendDockerfile.Build(PackageJsonWithEngines, hasLockfile: false);

        Assert.Contains("RUN npm install", dockerfile);
        Assert.DoesNotContain("npm ci", dockerfile);
    }

    [Fact]
    // A lockfile that has drifted from package.json makes `npm ci` exit 1 — real repos drift, and
    // Nixpacks never showed it because it ran `npm install`. Prefer the locked install, but don't
    // let drift break a deploy that would otherwise succeed.
    public void Build_FallsBackFromNpmCi_WhenTheLockfileHasDrifted()
    {
        var dockerfile = SsrFrontendDockerfile.Build(PackageJsonWithEngines, hasLockfile: true);

        Assert.Contains("RUN npm ci || npm install", dockerfile);
    }

    [Fact]
    // Detection already worked out how this project installs; that beats anything inferred here.
    public void Build_PrefersTheProjectsOwnInstallCommand()
    {
        var dockerfile = SsrFrontendDockerfile.Build(
            PackageJsonWithEngines,
            hasLockfile: true,
            installCommand: "pnpm install --frozen-lockfile");

        Assert.Contains("RUN pnpm install --frozen-lockfile", dockerfile);
        Assert.DoesNotContain("npm ci", dockerfile);
    }

    [Fact]
    // Exec form keeps the Node process as PID 1 so it receives the stop signal directly.
    public void Build_EmitsStartCommandInExecForm()
    {
        var dockerfile = SsrFrontendDockerfile.Build(
            PackageJsonWithEngines,
            hasLockfile: true,
            startCommand: "npm run start");

        Assert.Contains("""CMD ["npm", "run", "start"]""", dockerfile);
    }

    [Fact]
    public void Build_ExposesTheProxyPort()
    {
        var dockerfile = SsrFrontendDockerfile.Build(PackageJsonWithEngines, hasLockfile: true);

        Assert.Contains($"EXPOSE {SsrFrontendDockerfile.ContainerPort}", dockerfile);
        Assert.Contains($"ENV PORT={SsrFrontendDockerfile.ContainerPort}", dockerfile);
    }

    [Theory]
    [InlineData("NEXT_PUBLIC_API_URL", true)]
    [InlineData("VITE_API_BASE", true)]
    [InlineData("PUBLIC_API_URL", true)]
    [InlineData("REACT_APP_API", true)]
    [InlineData("API_URL", false)]
    [InlineData("Cors__Origins__0", false)]
    public void ResolvePublicKeys_KeepsOnlyBundleInlinedPrefixes(string key, bool expected)
    {
        var resolved = SsrFrontendDockerfile.ResolvePublicKeys([key]);

        Assert.Equal(expected, resolved.Contains(key));
    }

    /// <summary>Mirqab's client: Angular 20, no SSR package, start script is the dev server.</summary>
    private const string StaticAngularPackageJson = """
        {
          "name": "client",
          "dependencies": { "@angular/core": "^20.3.0" },
          "devDependencies": { "@angular/cli": "^20.3.32" },
          "scripts": { "start": "ng serve", "build": "ng build" }
        }
        """;

    [Fact]
    public void Build_ServesAStaticAppInsteadOfRunningItsStartScript()
    {
        // Mirqab built successfully and then returned 502 on every request. The runtime stage ran
        // `npm run start`, which for a plain Angular app is `ng serve` -- the development server. It
        // bound to localhost:4200 inside the container while the proxy routed to 3000, so nothing
        // was listening where the traffic arrived and the container stayed happily up.
        var dockerfile = SsrFrontendDockerfile.Build(
            StaticAngularPackageJson,
            hasLockfile: true,
            outputDirectory: "dist/client/browser");

        Assert.Contains("FROM nginx:alpine", dockerfile);
        Assert.Contains("COPY --from=build /app/dist/client/browser /usr/share/nginx/html", dockerfile);
        Assert.DoesNotContain("npm\", \"run\", \"start", dockerfile);

        // Deep links and refreshes have to reach the router, not a 404 from the file server.
        Assert.Contains("try_files $uri $uri/ /index.html", dockerfile);
        Assert.Contains($"listen {SsrFrontendDockerfile.ContainerPort}", dockerfile);
    }

    [Fact]
    public void Build_StillRunsTheServerForAFrameworkThatShipsOne()
    {
        // The case the generator was written for must not regress: Next.js builds a server, and
        // serving its output as files gets a blank page.
        var dockerfile = SsrFrontendDockerfile.Build(
            PackageJsonWithEngines,
            hasLockfile: true,
            outputDirectory: ".next");

        Assert.DoesNotContain("nginx", dockerfile);
        Assert.Contains("CMD [\"npm\", \"run\", \"start\"]", dockerfile);
    }

    [Theory]
    // Angular is server-rendered only when it is told to be, which is why this reads the
    // dependencies rather than the framework name.
    [InlineData("""{ "dependencies": { "@angular/core": "20.0.0" } }""", false)]
    [InlineData("""{ "dependencies": { "@angular/core": "20.0.0", "@angular/ssr": "20.0.0" } }""", true)]
    [InlineData("""{ "dependencies": { "next": "16.0.0" } }""", true)]
    [InlineData("""{ "dependencies": { "@sveltejs/kit": "2.0.0" } }""", true)]
    [InlineData("""{ "dependencies": { "vue": "3.0.0" } }""", false)]
    public void ShipsOwnServer_ReadsTheDependenciesNotTheName(string packageJson, bool expected) =>
        Assert.Equal(expected, SsrFrontendDockerfile.ShipsOwnServer(packageJson));

    [Fact]
    public void ShipsOwnServer_AssumesAServerWhenThereIsNothingToJudgeBy()
    {
        // A Node runtime that fails loudly beats an nginx image serving an empty directory.
        Assert.True(SsrFrontendDockerfile.ShipsOwnServer(null));
    }

    [Fact]
    public void Build_KeepsTheNodeRuntimeWhenAStaticAppHasNoKnownOutputDirectory()
    {
        // Nowhere to copy from, so the static image would serve an empty root. The provisioner
        // declines to generate at all in this case; the generator must not invent a path either.
        var dockerfile = SsrFrontendDockerfile.Build(StaticAngularPackageJson, hasLockfile: true);

        Assert.DoesNotContain("nginx", dockerfile);
    }

    [Theory]
    // Coolify's HTTP health check runs curl or wget inside the running container, and DeployAt turns
    // it on for every image this generator writes. Alpine images ship busybox wget, which Coolify
    // falls back to when curl is absent; a slim Debian base ships neither, so moving off alpine must
    // come with an install line or every deploy fails its health check.
    [InlineData("""{ "dependencies": { "next": "16.0.0" } }""", null)]
    [InlineData("""{ "dependencies": { "@angular/core": "20.0.0" } }""", "dist/web/browser")]
    public void Build_RuntimeStageHasAnHttpClientForTheHealthCheck(string packageJson, string? outputDirectory)
    {
        var dockerfile = SsrFrontendDockerfile.Build(packageJson, hasLockfile: true, outputDirectory: outputDirectory);

        var lines = dockerfile.Replace("\r\n", "\n").Split('\n');
        var runtimeStageAt = Array.FindLastIndex(lines, line => line.StartsWith("FROM ", StringComparison.Ordinal));
        var runtimeStage = string.Join('\n', lines[runtimeStageAt..]);

        Assert.True(
            lines[runtimeStageAt].Contains("-alpine", StringComparison.Ordinal) ||
            lines[runtimeStageAt].Contains(":alpine", StringComparison.Ordinal) ||
            runtimeStage.Contains("curl", StringComparison.Ordinal),
            $"The runtime stage '{lines[runtimeStageAt]}' has no curl or wget for Coolify's health check.");
    }

    // ---- Plan item 2.3: the unit's package manager, not always npm. ----

    /// <summary>
    /// What the generator wrote for a Next.js app on npm before package managers were read. An npm app
    /// that already carries this file must get exactly it back, or every existing npm app receives a
    /// "regenerated" commit for nothing on its next deploy.
    /// </summary>
    private static readonly string PinnedNpmNextDockerfile = GeneratedDockerfile.Marker + "\n" + """
        # Coolify's Nixpacks build receives none of the app's environment, so public
        # values a frontend inlines at build time are declared as build args below —
        # without them the bundle keeps its source fallback (localhost).
        FROM node:22-alpine AS build
        WORKDIR /app
        COPY package.json package-lock.json* ./
        RUN npm ci || npm install
        COPY . .
        ARG NEXT_PUBLIC_API_URL
        ENV NEXT_PUBLIC_API_URL=$NEXT_PUBLIC_API_URL
        RUN npm run build

        FROM node:22-alpine
        WORKDIR /app
        ENV NODE_ENV=production
        COPY --from=build /app ./
        ENV PORT=3000
        EXPOSE 3000
        CMD ["npm", "run", "start"]
        """;

    /// <summary>The same, for a Vite app built to static files and served by nginx.</summary>
    private static readonly string PinnedNpmViteDockerfile = GeneratedDockerfile.Marker + "\n" + """
        # Coolify's Nixpacks build receives none of the app's environment, so public
        # values a frontend inlines at build time are declared as build args below —
        # without them the bundle keeps its source fallback (localhost).
        FROM node:22-alpine AS build
        WORKDIR /app
        COPY package.json package-lock.json* ./
        RUN npm install
        COPY . .
        ARG VITE_API_URL
        ENV VITE_API_URL=$VITE_API_URL
        RUN npm run build

        # This app builds to files, not to a server, so they are served directly.
        # Running its start script instead would launch the framework's development
        # server, which listens on its own port and never sees the proxy's traffic.
        FROM nginx:alpine
        COPY --from=build /app/dist /usr/share/nginx/html
        RUN printf '%s' 'server { listen 3000; root /usr/share/nginx/html; location / { try_files $uri $uri/ /index.html; } }' > /etc/nginx/conf.d/default.conf
        EXPOSE 3000
        CMD ["nginx", "-g", "daemon off;"]
        """;

    private const string VitePackageJson = """{ "name": "site", "dependencies": { "vite": "6.0.0" } }""";

    private static string Normalized(string text) => text.Replace("\r\n", "\n");

    // Applyat (2026-12-10): package.json pinned npm@11.8.0 and its lockfile was written by npm 11. The
    // node:22 image carries npm 10, and `npm ci` refused the lockfile as out of sync — a failure the
    // repository had already said how to avoid.
    private const string NpmPinnedPackageJson =
        """{ "name": "web", "packageManager": "npm@11.8.0", "dependencies": { "@angular/core": "^20.0.0" }, "scripts": { "build": "ng build" } }""";

    [Fact]
    public void Build_NpmPinnedByPackageManager_InstallsThatNpmBeforeTheInstall()
    {
        var dockerfile = Normalized(SsrFrontendDockerfile.Build(NpmPinnedPackageJson, hasLockfile: true, outputDirectory: "dist/web/browser"));

        var pin = dockerfile.IndexOf("RUN npm install -g npm@11.8.0", StringComparison.Ordinal);
        var install = dockerfile.IndexOf("RUN npm ci", StringComparison.Ordinal);
        Assert.True(pin > 0, "the pinned npm is never installed");
        Assert.True(pin < install, "the pinned npm is installed after the install that needs it");
    }

    [Fact]
    public void BuildWorkspaceMember_NpmPinnedAtTheRoot_InstallsThatNpm()
    {
        var dockerfile = Normalized(SsrFrontendDockerfile.BuildWorkspaceMember(
            VitePackageJson,
            """{ "name": "root", "private": true, "workspaces": ["apps/*"], "packageManager": "npm@11.8.0+sha512.abc" }""",
            appDirectory: "apps/site",
            packageManager: PackageManagerNames.Npm,
            lockfileName: "package-lock.json",
            buildCommand: "npm run build -w apps/site",
            startCommand: null,
            outputDirectory: "dist"));

        Assert.Contains("RUN npm install -g npm@11.8.0\n", dockerfile);
    }

    [Theory]
    [InlineData("""{ "packageManager": "pnpm@9.0.0" }""")]
    [InlineData("""{ "packageManager": "npm@latest" }""")]
    [InlineData("""{ "packageManager": "npm@11.8.0 && curl evil" }""")]
    [InlineData("""{ "packageManager": 11 }""")]
    [InlineData("not json")]
    public void Build_NoUsableNpmPin_AddsNoNpmInstall(string packageJson)
    {
        var dockerfile = SsrFrontendDockerfile.Build(packageJson, hasLockfile: true, outputDirectory: "dist");

        Assert.DoesNotContain("npm install -g npm@", dockerfile);
    }

    [Fact]
    public void Build_Npm_IsByteIdenticalToWhatWasGeneratedBefore_ForANextApp()
    {
        var legacy = SsrFrontendDockerfile.Build(
            PackageJsonWithEngines, hasLockfile: true, buildTimeEnvKeys: ["NEXT_PUBLIC_API_URL"]);
        var detected = SsrFrontendDockerfile.Build(
            PackageJsonWithEngines,
            buildTimeEnvKeys: ["NEXT_PUBLIC_API_URL"],
            packageManager: PackageManagerNames.Npm,
            lockfileName: "package-lock.json");

        Assert.Equal(PinnedNpmNextDockerfile, Normalized(legacy));
        Assert.Equal(PinnedNpmNextDockerfile, Normalized(detected));
    }

    [Fact]
    public void Build_Npm_IsByteIdenticalToWhatWasGeneratedBefore_ForAStaticViteApp()
    {
        var legacy = SsrFrontendDockerfile.Build(
            VitePackageJson, hasLockfile: false, buildTimeEnvKeys: ["VITE_API_URL"], outputDirectory: "dist");
        var detected = SsrFrontendDockerfile.Build(
            VitePackageJson,
            buildTimeEnvKeys: ["VITE_API_URL"],
            outputDirectory: "dist",
            packageManager: PackageManagerNames.Npm,
            lockfileName: null);

        Assert.Equal(PinnedNpmViteDockerfile, Normalized(legacy));
        Assert.Equal(PinnedNpmViteDockerfile, Normalized(detected));
    }

    [Fact]
    public void Build_Pnpm_InstallsWithPnpmFromItsOwnLockfile()
    {
        var dockerfile = SsrFrontendDockerfile.Build(
            PackageJsonWithEngines, packageManager: PackageManagerNames.Pnpm, lockfileName: "pnpm-lock.yaml");

        Assert.Contains("RUN corepack enable", dockerfile);
        Assert.Contains("COPY package.json pnpm-lock.yaml* pnpm-workspace.yaml* .npmrc* ./", dockerfile);
        Assert.Contains("RUN pnpm install --frozen-lockfile", dockerfile);
        Assert.Contains("RUN pnpm run build", dockerfile);
        Assert.Contains("""CMD ["pnpm", "run", "start"]""", dockerfile);
        Assert.DoesNotContain("package-lock.json", dockerfile);
        Assert.DoesNotContain("npm ci", dockerfile);
        Assert.True(
            dockerfile.IndexOf("RUN corepack enable", StringComparison.Ordinal)
            < dockerfile.IndexOf("RUN pnpm install", StringComparison.Ordinal),
            "corepack has to put pnpm on the PATH before the install runs");
    }

    [Fact]
    public void Build_Pnpm_WithoutALockfile_DoesNotAskForAFrozenOne()
    {
        // --frozen-lockfile with no lockfile fails the install; there is nothing to freeze.
        var dockerfile = SsrFrontendDockerfile.Build(
            PackageJsonWithEngines, packageManager: PackageManagerNames.Pnpm, lockfileName: null);

        Assert.Contains("RUN pnpm install\n", Normalized(dockerfile));
        Assert.DoesNotContain("--frozen-lockfile", dockerfile);
    }

    [Fact]
    public void Build_YarnClassic_UsesTheYarnTheNodeImageShips()
    {
        var dockerfile = SsrFrontendDockerfile.Build(
            PackageJsonWithEngines, packageManager: PackageManagerNames.Yarn, lockfileName: "yarn.lock");

        Assert.Contains("COPY package.json yarn.lock* ./", dockerfile);
        Assert.Contains("RUN yarn install --frozen-lockfile", dockerfile);
        Assert.Contains("RUN yarn run build", dockerfile);
        Assert.Contains("""CMD ["yarn", "run", "start"]""", dockerfile);
        Assert.DoesNotContain("corepack", dockerfile);
    }

    [Fact]
    public void Build_YarnBerry_CopiesTheTreeBeforeInstalling()
    {
        // Berry reads .yarnrc.yml and .yarn/ (its release, its plugins) at install time; neither need
        // exist, and a COPY naming a missing path fails the build -- so the whole tree goes in first.
        var dockerfile = Normalized(SsrFrontendDockerfile.Build(
            PackageJsonWithEngines, packageManager: PackageManagerNames.YarnBerry, lockfileName: "yarn.lock"));

        Assert.Contains("RUN corepack enable", dockerfile);
        Assert.Contains("RUN yarn install --immutable", dockerfile);
        Assert.DoesNotContain("COPY package.json", dockerfile);
        var copyAt = dockerfile.IndexOf("COPY . .", StringComparison.Ordinal);
        var installAt = dockerfile.IndexOf("RUN yarn install", StringComparison.Ordinal);
        Assert.True(copyAt >= 0 && copyAt < installAt, "the tree must be in the image before yarn install runs");
    }

    [Fact]
    public void Build_Bun_InstallsBunAndItsLockfile()
    {
        var dockerfile = SsrFrontendDockerfile.Build(
            PackageJsonWithEngines, packageManager: PackageManagerNames.Bun, lockfileName: "bun.lock");

        Assert.Contains("RUN npm install -g bun", dockerfile);
        Assert.Contains("COPY package.json bun.lock* bun.lockb* ./", dockerfile);
        Assert.Contains("RUN bun install --frozen-lockfile", dockerfile);
        Assert.Contains("RUN bun run build", dockerfile);
        Assert.Contains("""CMD ["bun", "run", "start"]""", dockerfile);
    }

    [Fact]
    public void Build_Bun_WithoutALockfile_InstallsPlainly()
    {
        var dockerfile = Normalized(SsrFrontendDockerfile.Build(
            PackageJsonWithEngines, packageManager: PackageManagerNames.Bun, lockfileName: null));

        Assert.Contains("RUN bun install\n", dockerfile);
        Assert.DoesNotContain("--frozen-lockfile", dockerfile);
    }

    [Fact]
    public void Build_OnNode25_InstallsCorepackBeforeEnablingIt()
    {
        // Node 25 stopped bundling corepack, so `corepack enable` alone is "command not found".
        var dockerfile = Normalized(SsrFrontendDockerfile.Build(
            """{ "engines": { "node": ">=25" }, "dependencies": { "next": "16.0.0" } }""",
            packageManager: PackageManagerNames.Pnpm,
            lockfileName: "pnpm-lock.yaml"));

        var installAt = dockerfile.IndexOf("RUN npm install -g corepack@latest", StringComparison.Ordinal);
        var enableAt = dockerfile.IndexOf("RUN corepack enable", StringComparison.Ordinal);
        Assert.True(installAt >= 0 && installAt < enableAt, "corepack has to be installed before it is enabled");
    }

    [Fact]
    public void Build_OnNode22_UsesTheBundledCorepack()
    {
        var dockerfile = SsrFrontendDockerfile.Build(
            PackageJsonWithEngines, packageManager: PackageManagerNames.Pnpm, lockfileName: "pnpm-lock.yaml");

        Assert.Contains("RUN corepack enable", dockerfile);
        Assert.DoesNotContain("corepack@latest", dockerfile);
    }

    [Fact]
    public void Build_RuntimeStage_EnablesCorepack_OnlyWhenTheStartCommandNeedsIt()
    {
        var pnpmStart = RuntimeStage(SsrFrontendDockerfile.Build(
            PackageJsonWithEngines, packageManager: PackageManagerNames.Pnpm, lockfileName: "pnpm-lock.yaml"));
        var nodeStart = RuntimeStage(SsrFrontendDockerfile.Build(
            PackageJsonWithEngines,
            startCommand: "node server.js",
            packageManager: PackageManagerNames.Pnpm,
            lockfileName: "pnpm-lock.yaml"));

        Assert.Contains("RUN corepack enable", pnpmStart);
        Assert.DoesNotContain("corepack", nodeStart);
    }

    [Fact]
    public void Build_RuntimeStage_InstallsBun_OnlyWhenTheStartCommandNeedsIt()
    {
        var bunStart = RuntimeStage(SsrFrontendDockerfile.Build(
            PackageJsonWithEngines, packageManager: PackageManagerNames.Bun, lockfileName: "bun.lock"));
        var nodeStart = RuntimeStage(SsrFrontendDockerfile.Build(
            PackageJsonWithEngines,
            startCommand: "node server.js",
            packageManager: PackageManagerNames.Bun,
            lockfileName: "bun.lock"));

        Assert.Contains("RUN npm install -g bun", bunStart);
        Assert.DoesNotContain("install -g bun", nodeStart);
    }

    [Fact]
    public void Build_StaticRuntime_IsUnchangedByThePackageManager()
    {
        var npm = RuntimeStage(SsrFrontendDockerfile.Build(VitePackageJson, hasLockfile: false, outputDirectory: "dist"));
        var pnpm = RuntimeStage(SsrFrontendDockerfile.Build(
            VitePackageJson, outputDirectory: "dist", packageManager: PackageManagerNames.Pnpm, lockfileName: "pnpm-lock.yaml"));

        Assert.Equal(npm, pnpm);
    }

    [Theory]
    [InlineData(PackageManagerNames.Pnpm)]
    [InlineData(PackageManagerNames.Yarn)]
    [InlineData(PackageManagerNames.YarnBerry)]
    [InlineData(PackageManagerNames.Bun)]
    public void Build_TheMarkerIsStillTheFirstLine(string manager)
    {
        var dockerfile = SsrFrontendDockerfile.Build(PackageJsonWithEngines, packageManager: manager, lockfileName: null);

        Assert.StartsWith(GeneratedDockerfile.Marker + "\n", Normalized(dockerfile), StringComparison.Ordinal);
    }

    // ---- Plan item 2.10: a workspace member is built from its workspace root. ----

    private const string TurboRootPackageJson = """
        { "name": "mono", "private": true, "packageManager": "pnpm@9.12.0",
          "engines": { "node": ">=20" }, "devDependencies": { "turbo": "2.3.0" } }
        """;

    private const string NextMemberPackageJson = """
        { "name": "web", "scripts": { "build": "next build", "start": "next start" },
          "dependencies": { "next": "15.0.0" } }
        """;

    [Fact]
    public void BuildWorkspaceMember_PnpmTurboNextApp_InstallsAtTheRootAndRunsFromTheAppDirectory()
    {
        // A pnpm + Turborepo member cannot install from its own directory: its lockfile, its
        // pnpm-workspace.yaml and every workspace:* package it imports live at the root. The image
        // used to be built from apps/web alone and failed before the build started.
        var dockerfile = Normalized(SsrFrontendDockerfile.BuildWorkspaceMember(
            NextMemberPackageJson,
            TurboRootPackageJson,
            appDirectory: "apps/web",
            packageManager: PackageManagerNames.Pnpm,
            lockfileName: "pnpm-lock.yaml",
            buildCommand: "pnpm exec turbo run build --filter=web",
            startCommand: "pnpm run start",
            outputDirectory: ".next",
            buildTimeEnvKeys: ["NEXT_PUBLIC_API_URL", "DATABASE_URL"]));

        Assert.StartsWith(GeneratedDockerfile.Marker + "\n", dockerfile, StringComparison.Ordinal);
        // The member declares no engines; the root's >=20 is the workspace's answer.
        Assert.Contains("FROM node:20-alpine AS build", dockerfile);
        Assert.Contains("RUN corepack enable", dockerfile);
        Assert.Contains("COPY . .", dockerfile);
        Assert.Contains("RUN pnpm install --frozen-lockfile", dockerfile);
        Assert.Contains("ARG NEXT_PUBLIC_API_URL", dockerfile);
        Assert.DoesNotContain("DATABASE_URL", dockerfile);
        Assert.Contains("RUN pnpm exec turbo run build --filter=web", dockerfile);
        Assert.True(
            dockerfile.IndexOf("COPY . .", StringComparison.Ordinal)
            < dockerfile.IndexOf("RUN pnpm install", StringComparison.Ordinal),
            "the whole workspace has to be in the image before the root install reads it");
        Assert.True(
            dockerfile.IndexOf("ARG NEXT_PUBLIC_API_URL", StringComparison.Ordinal)
            < dockerfile.IndexOf("RUN pnpm exec turbo", StringComparison.Ordinal),
            "public keys must be in the build's environment before it runs");

        var runtime = RuntimeStage(dockerfile);
        Assert.StartsWith("FROM node:20-alpine", runtime, StringComparison.Ordinal);
        Assert.Contains("COPY --from=build /app ./", runtime);
        Assert.Contains("WORKDIR /app/apps/web", runtime);
        Assert.Contains("RUN pnpm --version", runtime);
        Assert.Contains("EXPOSE 3000", runtime);
        Assert.EndsWith("""CMD ["pnpm", "run", "start"]""", runtime, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildWorkspaceMember_NpmWorkspacesViteApp_ServesTheMembersOutput()
    {
        var dockerfile = Normalized(SsrFrontendDockerfile.BuildWorkspaceMember(
            VitePackageJson,
            """{ "name": "mono", "private": true, "workspaces": ["apps/*"] }""",
            appDirectory: "apps/site",
            packageManager: PackageManagerNames.Npm,
            lockfileName: "package-lock.json",
            buildCommand: "npm run build --workspace=apps/site",
            startCommand: null,
            outputDirectory: "dist",
            buildTimeEnvKeys: ["VITE_API_URL"]));

        Assert.Contains("FROM node:22-alpine AS build", dockerfile);
        Assert.Contains("COPY . .", dockerfile);
        Assert.Contains("RUN npm ci || npm install", dockerfile);
        Assert.Contains("ARG VITE_API_URL", dockerfile);
        Assert.Contains("RUN npm run build --workspace=apps/site", dockerfile);
        Assert.Contains("FROM nginx:alpine", dockerfile);
        Assert.Contains("COPY --from=build /app/apps/site/dist /usr/share/nginx/html", dockerfile);
        Assert.DoesNotContain("corepack", dockerfile);
    }

    [Fact]
    public void BuildWorkspaceMember_YarnBerry_CopiesTheTreeBeforeInstalling()
    {
        var dockerfile = Normalized(SsrFrontendDockerfile.BuildWorkspaceMember(
            NextMemberPackageJson,
            """{ "name": "mono", "private": true, "workspaces": ["apps/*"], "packageManager": "yarn@4.5.0" }""",
            appDirectory: "apps/web",
            packageManager: PackageManagerNames.YarnBerry,
            lockfileName: "yarn.lock",
            buildCommand: "yarn workspace web run build",
            startCommand: "yarn run start",
            outputDirectory: null));

        Assert.Contains("RUN corepack enable", dockerfile);
        Assert.True(
            dockerfile.IndexOf("COPY . .", StringComparison.Ordinal) is >= 0 and var copy
            && copy < dockerfile.IndexOf("RUN yarn install --immutable", StringComparison.Ordinal),
            "Yarn Berry reads .yarnrc.yml and .yarn/ at install time");
        Assert.Contains("RUN yarn workspace web run build", dockerfile);
        Assert.Contains("WORKDIR /app/apps/web", RuntimeStage(dockerfile));
        Assert.Contains("""CMD ["yarn", "run", "start"]""", dockerfile);
    }

    [Fact]
    public void BuildWorkspaceMember_TheAppsOwnEngineWinsOverTheRoots()
    {
        var dockerfile = SsrFrontendDockerfile.BuildWorkspaceMember(
            PackageJsonWithEngines,
            TurboRootPackageJson,
            appDirectory: "apps/web",
            packageManager: PackageManagerNames.Pnpm,
            lockfileName: "pnpm-lock.yaml",
            buildCommand: "pnpm exec turbo run build --filter=web",
            startCommand: null,
            outputDirectory: null);

        Assert.Contains("FROM node:22-alpine AS build", dockerfile);
        Assert.Contains("""CMD ["pnpm", "run", "start"]""", dockerfile);
    }

    /// <summary>
    /// A single-package pnpm app's image, pinned before plan item 2.10 added the workspace-member
    /// generator beside it: an existing app must get no Dockerfile commit from that change.
    /// </summary>
    private const string PinnedPnpmNextDockerfileAfterMarker = """
        # Coolify's Nixpacks build receives none of the app's environment, so public
        # values a frontend inlines at build time are declared as build args below —
        # without them the bundle keeps its source fallback (localhost).
        FROM node:22-alpine AS build
        WORKDIR /app
        ENV COREPACK_ENABLE_DOWNLOAD_PROMPT=0
        RUN corepack enable
        COPY package.json pnpm-lock.yaml* pnpm-workspace.yaml* .npmrc* ./
        RUN pnpm install --frozen-lockfile
        COPY . .
        ARG NEXT_PUBLIC_API_URL
        ENV NEXT_PUBLIC_API_URL=$NEXT_PUBLIC_API_URL
        RUN pnpm run build

        FROM node:22-alpine
        WORKDIR /app
        ENV NODE_ENV=production
        ENV COREPACK_ENABLE_DOWNLOAD_PROMPT=0
        RUN corepack enable
        COPY --from=build /app ./
        RUN pnpm --version
        ENV PORT=3000
        EXPOSE 3000
        CMD ["pnpm", "run", "start"]
        """;

    [Fact]
    public void Build_Pnpm_SinglePackage_IsByteIdenticalToWhatWasGeneratedBefore()
    {
        var dockerfile = SsrFrontendDockerfile.Build(
            PackageJsonWithEngines,
            buildTimeEnvKeys: ["NEXT_PUBLIC_API_URL"],
            packageManager: PackageManagerNames.Pnpm,
            lockfileName: "pnpm-lock.yaml");

        Assert.Equal(GeneratedDockerfile.Marker + "\n" + PinnedPnpmNextDockerfileAfterMarker, Normalized(dockerfile));
    }

    // ---- Plan item 2.24: the open clauses of 2.3. ----

    [Theory]
    [InlineData(PackageManagerNames.Npm, "package-lock.json", true)]
    [InlineData(PackageManagerNames.Npm, "npm-shrinkwrap.json", true)]
    [InlineData(PackageManagerNames.Npm, "yarn.lock", false)]
    [InlineData(PackageManagerNames.Npm, "pnpm-lock.yaml", false)]
    [InlineData(PackageManagerNames.Pnpm, "pnpm-lock.yaml", true)]
    [InlineData(PackageManagerNames.Pnpm, "package-lock.json", false)]
    [InlineData(PackageManagerNames.Yarn, "yarn.lock", true)]
    [InlineData(PackageManagerNames.Yarn, "package-lock.json", false)]
    [InlineData(PackageManagerNames.YarnBerry, "yarn.lock", true)]
    [InlineData(PackageManagerNames.YarnBerry, "pnpm-lock.yaml", false)]
    [InlineData(PackageManagerNames.Bun, "bun.lock", true)]
    [InlineData(PackageManagerNames.Bun, "bun.lockb", true)]
    [InlineData(PackageManagerNames.Bun, "package-lock.json", false)]
    [InlineData("something-else", "package-lock.json", false)]
    public void LockfileBelongsTo_OnlyTheManagersOwnLockfile(string manager, string lockfile, bool belongs)
    {
        // A pnpm repository carrying only package-lock.json ran `pnpm install --frozen-lockfile`,
        // which refuses to run without pnpm-lock.yaml: the build failed before it started.
        Assert.Equal(belongs, SsrFrontendDockerfile.LockfileBelongsTo(manager, lockfile));
    }

    [Theory]
    [InlineData(PackageManagerNames.Npm, "RUN npm ci || npm install")]
    [InlineData(PackageManagerNames.Pnpm, "RUN pnpm install --frozen-lockfile")]
    [InlineData(PackageManagerNames.Yarn, "RUN yarn install --frozen-lockfile")]
    [InlineData(PackageManagerNames.Bun, "RUN bun install --frozen-lockfile")]
    public void Build_ARootAppWithWorkspaceMembers_CopiesTheTreeBeforeInstalling(string manager, string install)
    {
        // The app is its own workspace root and declares members: an install from package.json and
        // the lockfile alone finds workspaces declared and no member package.json to satisfy them.
        var lockfile = manager switch
        {
            PackageManagerNames.Pnpm => "pnpm-lock.yaml",
            PackageManagerNames.Yarn => "yarn.lock",
            PackageManagerNames.Bun => "bun.lock",
            _ => "package-lock.json",
        };
        var dockerfile = Normalized(SsrFrontendDockerfile.Build(
            PackageJsonWithEngines, packageManager: manager, lockfileName: lockfile, copyTreeBeforeInstall: true));

        var copyAt = dockerfile.IndexOf("COPY . .", StringComparison.Ordinal);
        var installAt = dockerfile.IndexOf(install, StringComparison.Ordinal);
        Assert.True(copyAt >= 0 && installAt > copyAt, "the members must be in the image before the install runs");
        Assert.DoesNotContain("COPY package.json", dockerfile);
        Assert.Single(dockerfile.Split('\n'), line => line == "COPY . .");
    }

    /// <summary>
    /// The Next.js test app's postinstall is `prisma generate`, which reads prisma/schema.prisma (2026-12-15):
    /// the install ran with only package.json in the image and the build failed on a missing schema. An
    /// app's own install-time script can read any file, so the tree goes in first.
    /// </summary>
    [Theory]
    [InlineData("postinstall")]
    [InlineData("preinstall")]
    [InlineData("install")]
    [InlineData("prepare")]
    public void Build_AnAppWithItsOwnInstallScript_CopiesTheTreeBeforeInstalling(string script)
    {
        var packageJson = $$"""{ "name": "web", "scripts": { "{{script}}": "prisma generate" }, "dependencies": { "next": "15.2.4" } }""";

        var dockerfile = Normalized(SsrFrontendDockerfile.Build(packageJson, lockfileName: "package-lock.json"));

        var copyAt = dockerfile.IndexOf("COPY . .", StringComparison.Ordinal);
        var installAt = dockerfile.IndexOf("RUN npm ci", StringComparison.Ordinal);
        Assert.True(copyAt >= 0 && installAt > copyAt, "the files the script reads must be in the image before the install runs");
        Assert.DoesNotContain("COPY package.json", dockerfile);
    }

    /// <summary>
    /// The Next.js test app commits Prisma migrations (2026-12-15). It builds from this Dockerfile, which the
    /// Nixpacks migration wrapper never reaches, so its tables were never made. The migration runs first.
    /// </summary>
    [Fact]
    public void Build_WithAReleaseCommand_RunsItBeforeTheAppStarts()
    {
        var dockerfile = Normalized(SsrFrontendDockerfile.Build(
            """{ "name": "web", "scripts": { "start": "next start" }, "dependencies": { "next": "15.2.4" } }""",
            lockfileName: "package-lock.json",
            releaseCommand: "npx prisma migrate deploy"));

        Assert.EndsWith("""CMD ["sh", "-c", "npx prisma migrate deploy && exec npm run start"]""", dockerfile);
    }

    [Fact]
    public void Build_WithoutAReleaseCommand_StartsTheAppDirectly()
    {
        var dockerfile = Normalized(SsrFrontendDockerfile.Build(
            """{ "name": "web", "scripts": { "start": "next start" }, "dependencies": { "next": "15.2.4" } }""",
            lockfileName: "package-lock.json"));

        Assert.EndsWith("""CMD ["npm", "run", "start"]""", dockerfile);
    }

    [Fact]
    public void Build_AnAppWhoseScriptsRunOnlyLater_KeepsTheCachedInstallLayer()
    {
        var packageJson = """{ "name": "web", "scripts": { "build": "prisma generate && next build", "postbuild": "x" }, "dependencies": { "next": "15.2.4" } }""";

        var dockerfile = Normalized(SsrFrontendDockerfile.Build(packageJson, lockfileName: "package-lock.json"));

        Assert.Contains("COPY package.json package-lock.json* ./", dockerfile);
    }

    [Fact]
    public void Build_WithoutWorkspaceMembers_KeepsTheCachedInstallLayer()
    {
        var dockerfile = SsrFrontendDockerfile.Build(
            PackageJsonWithEngines,
            buildTimeEnvKeys: ["NEXT_PUBLIC_API_URL"],
            packageManager: PackageManagerNames.Npm,
            lockfileName: "package-lock.json",
            copyTreeBeforeInstall: false);

        Assert.Equal(PinnedNpmNextDockerfile, Normalized(dockerfile));
    }

    private const string Node25PackageJson = """
        { "name": "web", "engines": { "node": ">=25" }, "dependencies": { "next": "16.2.10" } }
        """;

    private const string YarnGuard = "RUN command -v yarn >/dev/null || npm install -g yarn@1";

    [Fact]
    public void Build_Yarn1_OnNode25_InstallsYarnWhereTheImageHasNone_InBothStages()
    {
        // Node 25 images stopped bundling corepack, and with it the yarn shim: `yarn install` is
        // not found. The guard installs Yarn 1 only when the image lacks it.
        var dockerfile = Normalized(SsrFrontendDockerfile.Build(
            Node25PackageJson, packageManager: PackageManagerNames.Yarn, lockfileName: "yarn.lock"));

        Assert.Contains("FROM node:25-alpine AS build", dockerfile);
        var build = dockerfile[..dockerfile.IndexOf("FROM node:25-alpine\n", StringComparison.Ordinal)];
        Assert.True(build.IndexOf(YarnGuard, StringComparison.Ordinal) is var guard and >= 0
                    && guard < build.IndexOf("RUN yarn install", StringComparison.Ordinal),
            "the build stage needs yarn before it installs");
        var runtime = RuntimeStage(dockerfile);
        Assert.Contains(YarnGuard, runtime);
        Assert.True(runtime.IndexOf(YarnGuard, StringComparison.Ordinal) < runtime.IndexOf("CMD", StringComparison.Ordinal));
    }

    [Fact]
    public void Build_Yarn1_OnNode25_WithANodeStart_LeavesTheRuntimeStageAlone()
    {
        var dockerfile = Normalized(SsrFrontendDockerfile.Build(
            Node25PackageJson, packageManager: PackageManagerNames.Yarn, lockfileName: "yarn.lock",
            startCommand: "node server.js"));

        Assert.Contains(YarnGuard, dockerfile[..dockerfile.IndexOf("FROM node:25-alpine\n", StringComparison.Ordinal)]);
        Assert.DoesNotContain(YarnGuard, RuntimeStage(dockerfile));
    }

    [Fact]
    public void BuildWorkspaceMember_Yarn1_OnNode25_InstallsYarnWhereTheImageHasNone()
    {
        var dockerfile = Normalized(SsrFrontendDockerfile.BuildWorkspaceMember(
            Node25PackageJson,
            """{ "name": "mono", "private": true, "workspaces": ["apps/*"] }""",
            appDirectory: "apps/web",
            packageManager: PackageManagerNames.Yarn,
            lockfileName: "yarn.lock",
            buildCommand: "yarn workspace web run build",
            startCommand: "yarn run start",
            outputDirectory: null));

        Assert.Equal(2, dockerfile.Split('\n').Count(line => line == YarnGuard));
    }

    /// <summary>A Yarn 1 app on Node 22, pinned before plan item 2.24: it must gain no line.</summary>
    private const string PinnedYarnNextDockerfileAfterMarker = """
        # Coolify's Nixpacks build receives none of the app's environment, so public
        # values a frontend inlines at build time are declared as build args below —
        # without them the bundle keeps its source fallback (localhost).
        FROM node:22-alpine AS build
        WORKDIR /app
        COPY package.json yarn.lock* ./
        RUN yarn install --frozen-lockfile
        COPY . .
        RUN yarn run build

        FROM node:22-alpine
        WORKDIR /app
        ENV NODE_ENV=production
        COPY --from=build /app ./
        ENV PORT=3000
        EXPOSE 3000
        CMD ["yarn", "run", "start"]
        """;

    [Fact]
    public void Build_Yarn1_BelowNode25_IsByteIdenticalToWhatWasGeneratedBefore()
    {
        var dockerfile = SsrFrontendDockerfile.Build(
            PackageJsonWithEngines, packageManager: PackageManagerNames.Yarn, lockfileName: "yarn.lock");

        Assert.Equal(GeneratedDockerfile.Marker + "\n" + PinnedYarnNextDockerfileAfterMarker, Normalized(dockerfile));
    }

    // ---- Plan item 2.26: which Node a workspace member gets, and why when it is the default. ----

    private const string NoEngines = """{ "name": "web", "dependencies": { "next": "15.0.0" } }""";
    private const string Engines20 = """{ "name": "web", "engines": { "node": ">=20" } }""";
    private const string Engines24 = """{ "name": "mono", "private": true, "engines": { "node": "24.x" } }""";

    [Theory]
    // The member's own engines win, whatever the root says or whether it could be read.
    [InlineData(Engines20, Engines24, true, 20, null)]
    [InlineData(Engines20, null, false, 20, null)]
    // The root answers for a member that declares none.
    [InlineData(NoEngines, Engines24, true, 24, null)]
    // Neither declares one: the default, because nothing asked for another.
    [InlineData(NoEngines, NoEngines, true, 22, "neither")]
    [InlineData(null, NoEngines, true, 22, "neither")]
    // A root with no package.json declares nothing: found nothing, not could-not-look.
    [InlineData(NoEngines, null, true, 22, "neither")]
    // The root could not be read: the default, because DeployAt could not look.
    [InlineData(NoEngines, null, false, 22, "could not be read")]
    public void ResolveWorkspaceNodeMajor_SaysWhyItFellBack(
        string? app, string? root, bool rootReadable, int expectedMajor, string? expectedReason)
    {
        var (major, reason) = SsrFrontendDockerfile.ResolveWorkspaceNodeMajor(app, root, rootReadable);

        Assert.Equal(expectedMajor, major);
        if (expectedReason is null)
        {
            Assert.Null(reason);
        }
        else
        {
            Assert.NotNull(reason);
            Assert.Contains(expectedReason, reason);
        }
    }

    private const string PinnedPnpmTurboMemberAfterMarker = """
        # Built from the workspace root: the lockfile and the workspace packages this app
        # imports live there. Public values a frontend inlines at build time are declared
        # as build args below -- Coolify's Nixpacks build would never pass them.
        FROM node:20-alpine AS build
        WORKDIR /app
        ENV COREPACK_ENABLE_DOWNLOAD_PROMPT=0
        RUN corepack enable
        COPY . .
        RUN pnpm install --frozen-lockfile
        ARG NEXT_PUBLIC_API_URL
        ENV NEXT_PUBLIC_API_URL=$NEXT_PUBLIC_API_URL
        RUN pnpm exec turbo run build --filter=web

        FROM node:20-alpine
        WORKDIR /app
        ENV NODE_ENV=production
        ENV COREPACK_ENABLE_DOWNLOAD_PROMPT=0
        RUN corepack enable
        COPY --from=build /app ./
        WORKDIR /app/apps/web
        RUN pnpm --version
        ENV PORT=3000
        EXPOSE 3000
        CMD ["pnpm", "run", "start"]
        """;

    private const string PinnedNpmViteMemberAfterMarker = """
        # Built from the workspace root: the lockfile and the workspace packages this app
        # imports live there. Public values a frontend inlines at build time are declared
        # as build args below -- Coolify's Nixpacks build would never pass them.
        FROM node:22-alpine AS build
        WORKDIR /app
        COPY . .
        RUN npm ci || npm install
        ARG VITE_API_URL
        ENV VITE_API_URL=$VITE_API_URL
        RUN npm run build --workspace=packages/site

        # This app builds to files, not to a server, so they are served directly.
        # Running its start script instead would launch the framework's development
        # server, which listens on its own port and never sees the proxy's traffic.
        FROM nginx:alpine
        COPY --from=build /app/packages/site/dist /usr/share/nginx/html
        RUN printf '%s' 'server { listen 3000; root /usr/share/nginx/html; location / { try_files $uri $uri/ /index.html; } }' > /etc/nginx/conf.d/default.conf
        EXPOSE 3000
        CMD ["nginx", "-g", "daemon off;"]
        """;

    [Fact]
    public void BuildWorkspaceMember_RootEngines_IsByteIdenticalToWhatWasGeneratedBefore()
    {
        // Plan item 2.26 moved the Node choice into ResolveWorkspaceNodeMajor; the image must not move.
        var dockerfile = SsrFrontendDockerfile.BuildWorkspaceMember(
            NoEngines,
            """{ "name": "mono", "private": true, "engines": { "node": ">=20" } }""",
            "apps/web", PackageManagerNames.Pnpm, "pnpm-lock.yaml", "pnpm exec turbo run build --filter=web",
            startCommand: null, outputDirectory: ".next", buildTimeEnvKeys: ["NEXT_PUBLIC_API_URL"]);

        Assert.Equal(GeneratedDockerfile.Marker + "\n" + PinnedPnpmTurboMemberAfterMarker, Normalized(dockerfile));
    }

    [Fact]
    public void BuildWorkspaceMember_NoEnginesAnywhere_IsByteIdenticalToWhatWasGeneratedBefore()
    {
        var dockerfile = SsrFrontendDockerfile.BuildWorkspaceMember(
            """{ "name": "web", "dependencies": { "vite": "5.0.0" } }""",
            rootPackageJsonContent: null,
            "packages/site", PackageManagerNames.Npm, "package-lock.json", "npm run build --workspace=packages/site",
            startCommand: null, outputDirectory: "dist", buildTimeEnvKeys: ["VITE_API_URL"]);

        Assert.Equal(GeneratedDockerfile.Marker + "\n" + PinnedNpmViteMemberAfterMarker, Normalized(dockerfile));
    }

    /// <summary>Everything from the last FROM line on.</summary>
    private static string RuntimeStage(string dockerfile)
    {
        var lines = Normalized(dockerfile).Split('\n');
        var at = Array.FindLastIndex(lines, line => line.StartsWith("FROM ", StringComparison.Ordinal));
        return string.Join('\n', lines[at..]);
    }
}
