# Detection and root resolution — how hosting platforms work out what a repository is

**Status:** research, written 2026-12-08. Nothing in DeployAt changes because of this file; it is
input to the scanning work tracked in `docs/12-repository-scanning.md` and `docs/gaps/`.

**Question:** given a Git repository the platform has never seen, how do Vercel, Netlify,
Railpack, Nixpacks and Cloud Native Buildpacks decide *where the app is*, *what it is*, and *how
to build and run it* — and what should DeployAt, which reads repositories through the GitHub API
without cloning them, copy, avoid, and add?

Every excerpt below was read from source at a pinned commit (see [Sources](#7-sources)). Excerpts
are trimmed but not paraphrased.

---

## 1. The problem decomposed

"Root directory" is the single setting every platform exposes, and it is overloaded. In a
non-trivial repository it stands for at least seven different paths, and every bug class in this
area comes from two of them being assumed equal.

| # | Concept | What it answers | Typical value in a pnpm + Turbo monorepo | Typical value in a .NET solution |
|---|---|---|---|---|
| 1 | **Repository root** | Where `.git` is | `/` | `/` |
| 2 | **Workspace root** | Where install / restore must run; where the lockfile and workspace manifest live | `/` (`pnpm-workspace.yaml`, `pnpm-lock.yaml`) | `/` or `backend/` (the `.sln`/`.slnx`, `Directory.Build.props`, `global.json`) |
| 3 | **App (package) root** | Where *this* app's manifest is | `apps/web` (`package.json`) | `backend/src/Shop.Api` (`Shop.Api.csproj`) |
| 4 | **Build context** | What files the build can see (Docker context) | `/` — the app imports `packages/ui` | `backend/` — the Api references `../Shop.Domain` |
| 5 | **Command working directory** | Where `build`/`start` are executed | `/` for `turbo run build --filter=web`, or `apps/web` for `next build` | `backend/` for `dotnet publish src/Shop.Api` |
| 6 | **Output directory** | Where the built static artefacts land (websites only) | `apps/web/.next` or `apps/web/dist` | `out/` or `bin/publish` |
| 7 | **Start location / entrypoint** | What process runs, from where | `apps/web` running `next start` | `out/Shop.Api` (the AssemblyName, not the folder name) |

Two further "roots" exist only for configuration: **where platform config is read from**
(Railway's docs warn that "the Railway Config File does not follow the Root Directory path"; Railpack
reads `railpack.json` relative to the app source; Netlify tries `netlify.toml` in the base directory
then the repository root), and **what triggers a redeploy** (Render and Railway both scope auto-deploy
watching to the root directory plus explicit build filters / watch paths).

How each tool models them:

| Concept | Vercel | Netlify `build-info` | Railpack | Nixpacks | CNB / Heroku | Render / Railway | Coolify (DeployAt's target) |
|---|---|---|---|---|---|---|---|
| Repository root | implicit | `Project.root` ("where to stop looking up") | — | — | — | implicit | implicit |
| Workspace root | `Workspace.rootPath` from `getWorkspaces()` | `Project.jsWorkspaceRoot` (top-most `package.json` found by `findUpMultiple`) | `Workspace.Root` — only when the build dir *is* the workspace root | — | — | — | — |
| App root | project "Root Directory"; per-service `root` | `baseDirectory` / `packagePath` ("package directory") | the directory handed to `railpack build <dir>` | the path handed to `nixpacks build` | the app dir; Paketo `BP_*_PROJECT_PATH`; Heroku `SOLUTION_FILE` | `rootDir` / "Root Directory" | `base_directory` |
| Build context | the root dir, unless "include files outside root directory" is enabled | base directory | the app source dir | the path | the app dir | Render: Docker services "can't access files in your repo outside their root directory" | `base_directory` |
| Command cwd | root dir; Turbo builds become `cd <relativeToRoot> && turbo run build --filter=…` | `baseDirectory`, but `''` (repo root) when the build system has `runFromRoot` | `/app` | `/app` | app dir | root dir | `base_directory` |
| Output dir | `outputDirectory` + framework `getOutputDirName()` | `dist` (`build.publish`) | SPA output dir (`RAILPACK_SPA_OUTPUT_DIR`) | — | — | Render static `staticPublishPath` | `publish_directory` |
| Start | serverless entrypoint per service | — (static/functions) | `deploy.startCommand` | start phase | launch processes (`launch.toml`) | `startCommand` | `start_command` |

**The lesson:** only Netlify models workspace root and app root as two separate fields, and only
Netlify (via `runFromRoot`) models "the command runs somewhere other than the app root". Every
platform that flattens these into one "root directory" needs a second escape hatch (Vercel's
"include files outside the root directory" toggle, Render's build filters, Railway's "shared vs
isolated monorepo") to recover the distinction it threw away. DeployAt's `RepositoryLayout` already
separates `BuildRoot` from `ProjectDirectory`; the model below keeps all seven.

### 1.1 A synthesised `DetectionResult`

Taking the best idea from each tool — Vercel's evidence-and-supersedes detectors, Netlify's
per-package settings list and accuracy levels, Railpack's "detected vs. used provider" split and
plan validation, Heroku's per-project process inference, CNB's requires/provides plan — gives this
shape. Every detected value carries its *status* and *evidence*, so "found nothing" and "could not
look" never collapse into one answer.

```mermaid
classDiagram
    class DetectionResult {
        +RepositorySnapshot snapshot
        +WorkspaceRoot[] workspaces
        +Unit[] units
        +DeployableUnit[] deployables
        +Ambiguity[] ambiguities
        +UserOverride[] overridesApplied
        +bool isInconclusive
    }
    class RepositorySnapshot {
        +string owner
        +string repo
        +string requestedRef
        +string commitSha
        +bool treeTruncated
        +string[] unreadableSubtrees
        +int apiRequestsSpent
    }
    class WorkspaceRoot {
        +string path
        +Ecosystem ecosystem
        +string manager
        +string manifestPath
        +string lockfilePath
        +string[] memberGlobs
        +string[] orchestrators
    }
    class Unit {
        +string appRoot
        +string name
        +Ecosystem ecosystem
        +string manifestPath
        +string workspaceRootPath
        +UnitKind kind
        +string[] dependsOnUnits
    }
    class DeployableUnit {
        +Role role
        +DetectedValue framework
        +DetectedValue runtimeVersion
        +BuildSpec build
        +RunSpec run
        +double confidence
    }
    class BuildSpec {
        +Builder builder
        +DetectedValue buildContext
        +DetectedValue workingDirectory
        +DetectedValue installCommand
        +DetectedValue buildCommand
        +DetectedValue outputDirectory
        +DetectedValue dockerfilePath
    }
    class RunSpec {
        +ProcessType processType
        +DetectedValue startCommand
        +DetectedValue entrypoint
        +DetectedValue port
        +DetectedValue healthPath
    }
    class DetectedValue {
        +object value
        +DetectionStatus status
        +double confidence
        +Evidence[] evidence
    }
    class Evidence {
        +string path
        +string fact
        +string detector
        +int weight
    }
    class Ambiguity {
        +string field
        +string unitPath
        +string[] candidates
        +string reason
    }
    class UserOverride {
        +string unitPath
        +string field
        +string value
        +string evidenceFingerprintAtSet
    }
    DetectionResult --> RepositorySnapshot
    DetectionResult --> "*" WorkspaceRoot
    DetectionResult --> "*" Unit
    DetectionResult --> "*" DeployableUnit
    DetectionResult --> "*" Ambiguity
    DetectionResult --> "*" UserOverride
    WorkspaceRoot --> "*" Unit : members
    DeployableUnit --> Unit : is
    DeployableUnit --> BuildSpec
    DeployableUnit --> RunSpec
    BuildSpec --> DetectedValue
    RunSpec --> DetectedValue
    DetectedValue --> "*" Evidence
```

`DetectionStatus` is `Detected | Defaulted | Inconclusive | UserSet | NotApplicable`. `UnitKind` is
`Application | Library | Test | Tooling | Unknown`. `Role` maps onto DeployAt's existing roles
(`website`, `server`) plus `worker` and `job`, which DeployAt does not yet deploy but must recognise so
it can say "found, not deployed" rather than "not found". `Builder` is `Dockerfile | Compose |
Static | Railpack | Nixpacks` — the Coolify build packs.

---

## 2. Per tool

### 2.1 Vercel — `@vercel/fs-detectors` + `@vercel/frameworks`

**Algorithm (project import and build):**

1. Abstract the repository behind `DetectorFilesystem` — `hasPath`, `isFile`, `readFile`,
   `readdir`, `chdir`, every call memoised. The class comment explicitly anticipates "HTTP
   filesystem, which implements the FS operations over an HTTP server and does not require a local
   copy of the files" — the same constraint DeployAt has.
2. **Workspace discovery** — `getWorkspaces()` runs the *workspace manager list* (yarn, pnpm, npm,
   nx, rush, default) through the same `detectFramework` matcher; if nothing matches at this
   directory it recurses into every child directory, to `MAX_DEPTH_TRAVERSE = 3`.
3. **Workspace members** — `getWorkspacePackagePaths()` reads the globs (`pnpm-workspace.yaml`
   `packages`, `package.json` `workspaces` array or `.packages`, legacy Nx `workspace.json`
   `projects`, `rush.json` `projects[].projectFolder`) and expands each as
   `<glob>/package.json` with `node-glob` over the virtual filesystem.
4. **Project discovery for the import UI** — `getProjectPaths()` walks the tree to depth 3 and keeps
   every directory where *any* framework matches; the user then picks one as Root Directory.
5. **Framework detection per directory** — every framework in `frameworks.ts` (~80 entries) is
   matched concurrently; matches are ordered (non-fallback before fallback, `supersedes` applied).
   `detectFramework` takes the first; `detectFrameworks` returns all.
6. **Monorepo defaults** — `getMonorepoDefaultSettings()` detects Turbo/Nx/Rush and rewrites
   build/install commands to run from the workspace root.
7. **Services (newer)** — `detectServices()` tries, in order, Railway config, Render config,
   Procfile, then layout conventions (`frontend/`, `apps/web/`, `backend/`, `services/*`).

**Data structures.** A framework is data, not code:

```ts
// packages/frameworks/src/types.ts
export interface FrameworkDetectionItem {
  path?: string;          // a file that must exist
  matchContent?: string;  // regex over the whole file
  matchPackage?: string;  // shorthand: dependency in package.json; captures version
  fallback?: boolean;     // "only wins when no non-fallback framework detector matches"
}
export interface Framework {
  slug: string | null;
  detectors?: { every?: FrameworkDetectionItem[]; some?: FrameworkDetectionItem[] };
  supersedes?: string[];              // e.g. Next supersedes nothing; FastAPI supersedes 'python'
  useRuntime?: { src: string; use: string };
  settings: { installCommand; buildCommand; devCommand; outputDirectory };
  getOutputDirName: (dirPrefix: string) => Promise<string>;
  detectionConfidence?: 'weak' | 'strong';   // Storybook is 'weak'
  runtimeFramework?: boolean;          // python, node, go, rust: generic runtimes
}
```

```ts
// packages/frameworks/src/frameworks.ts — the container entry
detectors: { some: [
  { path: 'Dockerfile.vercel' }, { path: 'Containerfile.vercel' },
  { path: 'Dockerfile', fallback: true },      // a plain Dockerfile never beats a real framework
  { path: 'Containerfile', fallback: true },
]},
// Go: needs go.mod AND one of the conventional mains
detectors: { every: [{ path: 'go.mod' }],
             some:  [{ path: 'main.go' }, { path: 'cmd/api/main.go' }, { path: 'cmd/server/main.go' }] },
// Express: dependency AND an entry file that imports it
detectors: { every: [{ matchPackage: 'express' }],
             some:  [{ path: 'app.js', matchContent: '(?:from|require|import)\\s*…["\']express["\']' }, …] },
```

`matchPackage` is compiled into a regex over the raw `package.json` text:

```ts
// packages/fs-detectors/src/detect-framework.ts
if (matchPackage) {
  matchContent = `"(dev)?(d|D)ependencies":\\s*{[^}]*"${matchPackage}":\\s*"(.+?)"[^}]*}`;
}
```

**Ordering and precedence.**

- List order in `frameworks.ts` is the tiebreak (`container` first, then Blitz, Next, Gatsby, Remix…,
  generic `python`/`node`/`go` near the end).
- `supersedes` removes the generic match: `express` supersedes `node`, `fastapi` supersedes
  `python`, `sveltekit` supersedes `vite`.
- `fallback` detectors lose to any non-fallback match (`orderFrameworkMatches`).
- Services: explicit `vercel.json` services, else Railway → Render → Procfile → layout. **Vercel
  reads other platforms' configuration files as evidence** (`detect-railway.ts` scans
  `railway.json`/`railway.toml` to depth 5; `detect-render.ts` reads `render.yaml`).
- Monorepo: when Turbo is detected and the project is not at `/`, the build command becomes
  `cd ${relativeToRoot} && turbo run build --filter={${projectPath}}...` (or `turbo run build` for
  turbo ≥ 1.8, which infers the package from cwd); missing `build` task is a hard error
  (`MissingBuildPipeline`).

**Ambiguity handling** is explicit and refuses rather than guessing:

```ts
// packages/fs-detectors/src/services/auto-detect.ts
if (rootFrameworks.length > 1) {
  return { services: null, warnings: [], errors: [{
    code: 'MULTIPLE_FRAMEWORKS_ROOT',
    message: `Multiple frameworks detected at root: ${frameworkNames}. Use explicit services config.` }] };
}
```

**Known failure modes.**

- Depth cap of 3 for both workspace and project discovery — `code/platform/apps/web` is invisible.
- Each workspace glob is expanded independently and the results concatenated, so a `!packages/legacy`
  negation cannot subtract from `packages/*`.
- Nx is recognised as a *workspace manager* only through the legacy `workspace.json`; a modern Nx
  repo (`nx.json` + `project.json` files) is found only if it also has package-manager workspaces.
- `yarn` as workspace manager requires `yarn.lock`; a workspace with no lockfile falls to the
  `default` entry (also slug `yarn`).
- Regex-over-JSON: a dependency declared in `peerDependencies` or via a catalog/protocol is missed;
  formatting is irrelevant only because the regex is whitespace-tolerant.
- The import UI surfaces every directory with *any* framework match — an `examples/` folder full of
  starters produces dozens of candidates.

### 2.2 Netlify — `@netlify/build-info`

Netlify's library is the most complete model of "one repository, many packages, a settings row
per package". It is also the only one shipped with a browser implementation that reads GitHub over
the REST contents API.

**Algorithm** (`Project` methods, each memoised, each depending on the previous):

1. `detectPackageManager()` — in order: `packageManager` field of any `package.json` from the base
   directory up to the root; a forcing env var (`NETLIFY_USE_YARN`, `NETLIFY_USE_PNPM`); the nearest
   lockfile walking *up*; otherwise **npm**.
2. `detectWorkspaces()` — needs the package manager first (pnpm reads `pnpm-workspace.yaml`,
   everything else reads `package.json#workspaces`); expands globs; returns `null` if the base
   directory is neither the workspace root nor one of its packages; Redwood is special-cased to "no
   workspace".
3. `detectBuildSystem()` — every build system (Nx, Turbo, Lerna, Lage, Rush, Moon, Bazel, Buck,
   Gradle, Pants, Nix, Vite+) is probed with `findUp` of its config file. Nx additionally reads
   `workspace.json` / `project.json` and can *force* a framework from the build executor.
4. `detectFrameworks()` — **per workspace package, in parallel**; each framework class detects via
   `npmDependencies` (+ `excludedNpmDependencies`) and/or `configFiles`; results ranked by accuracy.
5. `getBuildSettings()` — one `Settings` row per (package × detected framework), then build-system
   overrides (`nx run app:build`, `turbo run build --filter app`) and `runFromRoot`.
6. `netlify.toml` (`build.command`, `build.publish`, `dev.port`…) overlays detected settings.

**Data structures.**

```ts
// workspaces/detect-workspace.ts
export type WorkspacePackage = {
  path: string
  name?: string
  /** For some workspaces like Nx Integrated the build system is aware of the framework */
  forcedFramework?: FrameworkName
}
export class WorkspaceInfo { isRoot: boolean; rootDir: string; packages: WorkspacePackage[] = [] }

// frameworks/framework.ts
export enum Accuracy {
  Forced = 5,     // set by the user's toml or the build system (Nx executor)
  NPM = 4,        // matched the npm dependency in this package's package.json
  ConfigOnly = 3, // only a config file was specified and matched
  Config = 2,     // has npm deps specified but only the config file matched
  NPMHoisted = 1, // matched the npm dependency in a package.json further up
}
export enum Category { BackendFramework, FrontendFramework, SSG, BuildTool }

// settings/get-build-settings.ts
export type Settings = {
  name: string; buildCommand?: string; devCommand?: string; frameworkPort?: number
  framework: { id: string; name: string }; buildSystem?: { id: string; name: string }
  dist: string; baseDirectory?: string; packagePath?: string; /* … */
}
```

**Glob expansion without a glob library** — this is the part worth copying for an API-backed
filesystem. Instead of matching every path, it takes the static prefix of the pattern, lists that
directory, and descends one level for `*` or recursively for `**`, recognising a package by the
presence of `package.json`. Negated patterns are applied afterwards with `minimatch`:

```ts
// workspaces/get-workspace-packages.ts
function getDirFromPattern(pattern: Minimatch): { dir: string; depth?: string } {
  const dir: string[] = []
  const parts = pattern.globParts[0]
  for (let i = 0, max = parts.length; i < max; i++) {
    if (parts[i].includes('*')) return { dir: dir.join('/'), depth: parts[i] }  // '*' or '**'
    dir.push(parts[i])
  }
  return { dir: dir.join('/') }
}
…
for (const result of results) for (const pattern of patterns) {
  const matcher = new Minimatch(cleanedPattern)
  if (minimatch(result.path, matcher.pattern)) {
    filtered.set(project.fs.join(result.path), result)
    if (matcher.negate) filtered.delete(project.fs.join(result.path))
  }
}
```

**Ordering and precedence.**

```ts
// frameworks/framework.ts — keep only the highest-accuracy tier, tie-break on category
export function filterByRelevance(detected: DetectedFramework[]) {
  const filtered: DetectedFramework[] = []
  for (const framework of detected.sort(sortFrameworksBasedOnAccuracy)) {
    if (filtered.length === 0 || filtered[0].detected.accuracy === framework.detected.accuracy) {
      filtered.push(framework)
    }
  }
  return filtered
}
// categoryRanking = [BackendFramework, FrontendFramework, BuildTool, SSG] → SSG sorts first
```

Build commands prefer a `package.json` script whose *value contains* the framework's command, then
any script named `build` (or `*:build`), then the framework default:

```ts
// get-commands.ts
export const NPM_DEV_SCRIPTS = ['dev', 'serve', 'develop', 'start', 'run', 'web']
export const NPM_BUILD_SCRIPTS = ['build']
const preferredScripts = Object.entries(scripts)
  .filter(([, scriptValue]) => scriptValue.includes(frameworkBuildCommand)) …
```

Nx integrated workspaces decide "app vs library" from Nx's own metadata and skip e2e projects:

```ts
// build-systems/nx.ts — detectWorkspaceFile()
for (const [key, { root, projectType, architect }] of Object.entries(projects || {})) {
  if (!root || key.endsWith('-e2e') || projectType !== 'application') continue
  const forcedFramework = await this.detectFramework(targets)   // from the build executor
```

…and map executors to frameworks (`@nx/next:build` → next, `@angular-devkit/build-angular:browser`
→ angular, `@nrwl/node:build` → *not deployable*).

**Known failure modes.**

- Package manager falls back to npm with no signal — the source carries
  `// TODO: add some reporting here to log that we fall backe to NPM`.
- The GitHub-backed `WebFS.fileExists()` is `readFile` in a try/catch, so a 403, a rate-limit and
  a timeout all read as "file does not exist" — a confident negative from a blind look.
- `findUp` from the package towards the root means a dependency in the *root* `package.json`
  detects a framework in *every* package (that is what `NPMHoisted` exists to down-rank).
- Language runtimes are probed with `findUp` of marker files only. .NET is
  `configFiles = ['Program.cs', 'appsettings.json']` — no project file, no solution, nothing deeper
  than "a .NET thing exists above here".
- Several frameworks in the same accuracy tier are all returned; the caller takes `[0]`.

### 2.3 Railpack — `railwayapp/railpack`

Railpack is Railway's successor to Nixpacks (Nixpacks' README now points to it). It answers a
narrower question — "given *this* directory, produce a BuildKit plan" — and leaves root
selection entirely to the caller.

**Algorithm** (`core.GenerateBuildPlan`):

1. Merge config: CLI options, then `RAILPACK_*` environment variables, then `railpack.json` (path
   overridable by `RAILPACK_CONFIG_FILE`, always relative to the app source). `MergeStructs` copies
   non-zero fields in order, so **the file wins over env, which wins over CLI options**.
2. Run every provider's `Detect` *in a fixed order* and stop at the first match. Record it as the
   *detected* provider even if the config names a different one.
3. If `railpack.json` sets `provider`, use that instead (detection still ran, for metadata).
4. `provider.Plan(ctx)` builds steps (`packages:mise` → `install` → `build` → deploy layers) and a
   start command.
5. The Procfile provider runs *after* the language provider; if no start command came from config,
   a Procfile `web:` line replaces the provider's start command.
6. `ValidatePlan` — on Railway `ErrorMissingStartCommand` is enabled, so a plan with no start command
   fails the build rather than producing an image that exits.

```go
// core/providers/provider.go
func GetLanguageProviders() []Provider {
	// Order is important here. The first provider that returns true from Detect() will be used.
	return []Provider{
		&php.PhpProvider{}, &golang.GoProvider{}, &java.JavaProvider{}, &rust.RustProvider{},
		&ruby.RubyProvider{}, &elixir.ElixirProvider{}, &python.PythonProvider{},
		&deno.DenoProvider{}, &dotnet.DotnetProvider{}, &node.NodeProvider{},
		&gleam.GleamProvider{}, &cpp.CppProvider{}, &zig.ZigProvider{},
		&staticfile.StaticfileProvider{}, &shell.ShellProvider{},
	}
}
type Provider interface {
	Name() string
	Detect(ctx *generate.GenerateContext) (bool, error)
	Initialize(ctx *generate.GenerateContext) error
	Plan(ctx *generate.GenerateContext) error
	CleansePlan(buildPlan *plan.BuildPlan)
	StartCommandHelp() string
}
```

Detection functions are one-liners over the root directory:

```go
func (p *DotnetProvider) Detect(ctx *generate.GenerateContext) (bool, error) {
	return ctx.App.HasMatch("*.csproj"), nil            // doublestar glob: root only
}
func (p *GoProvider) Detect(ctx *generate.GenerateContext) (bool, error) {
	return p.isGoMod(ctx) || p.isGoWorkspace(ctx) || ctx.App.HasFile("main.go"), nil
}
func (p *PythonProvider) Detect(ctx *generate.GenerateContext) (bool, error) {
	return p.getMainPythonFile(ctx) != "" || p.hasRequirements(ctx) || p.hasPyproject(ctx) || p.hasPipfile(ctx), nil
}
func (p *NodeProvider) Detect(ctx *generate.GenerateContext) (bool, error) {
	return findPackageManifest(ctx.App) != "", nil
}
```

**Start command selection** is a precedence chain, per provider:

```go
// core/providers/node/node.go
func (p *NodeProvider) GetStartCommand(ctx *generate.GenerateContext) string {
	if start := p.getScripts(p.packageJson, "start"); start != "" { return p.packageManager.RunCmd("start")
	} else if main := p.packageJson.Main; main != "" { return p.packageManager.RunScriptCommand(main)
	} else if files, err := ctx.App.FindFiles("{index.js,index.ts}"); err == nil && len(files) > 0 { …
	} else if p.isNuxt() { return "node .output/server/index.mjs"
	} else if start := p.getTanstackStartCommand(ctx); start != "" { …
	} else if start := p.getSvelteKitStartCommand(); start != "" { …
	} else if pkg, _, ok := p.resolveNxDeployPackage(ctx); ok { … }
	return ""
}
// core/providers/dotnet/dotnet.go — the executable is named after AssemblyName, not the folder
return fmt.Sprintf("ASPNETCORE_URLS=http://0.0.0.0:${PORT:-3000} ./out/%s", projName)
```

Static SPAs (Vite, Angular, CRA, Astro static, Next export, Expo web) are detected and served by
Caddy *unless* the app has a custom start command — `isSPA()` returns false as soon as
`hasCustomStartCommand`. The package manager comes from `packageManager` → mise idiomatic files →
lockfile (`pnpm-lock.yaml`, `bun.lock[b]`, `.yarnrc.yml` ⇒ Yarn Berry, `yarn.lock` ⇒ Yarn 1) →
`engines` → npm.

**Monorepos.** Workspaces are read (`pnpm-workspace.yaml` first, then `package.json#workspaces`)
only to install and link correctly — the *app* is still the root `package.json`'s scripts. The one
place Railpack chooses an app inside a workspace is Nx with Next.js, and it refuses to guess:

```go
// core/providers/node/nx.go
if len(packages) == 1 { return pkg, nxProjectName(pkg), true }
ctx.Logger.LogWarn("Multiple Next.js apps found in Nx workspace (%s). Set RAILPACK_NX_APP to choose one.", …)
return nil, "", false
```

**Output** — `BuildResult{ Plan *plan.BuildPlan; DetectedProviders []string; Metadata; Logs; Success }`,
where `BuildPlan{ Steps []Step; Caches; Secrets; Deploy{ Base Layer; Inputs []Layer; StartCmd;
Variables; Paths } }`. Failure is a value (`Success: false` plus logs), and transient failures are
distinguished from deterministic ones (`mise.IsTemporary`).

**Known failure modes.**

- First match wins, and the order is opinionated: Go, Rust, Ruby and Python all beat Node. A Next
  app with a root `requirements.txt` for tooling, or a root `Cargo.toml` for a helper crate, is
  built as Python or Rust.
- Root-only detection: `*.csproj` under `src/Api/` is not seen, and a `.sln` is never read. With
  several `.csproj` at root, `findCsprojFile` returns `projFiles[0]` — alphabetical, so `Api.Tests`
  can beat `Api` only by luck of naming.
- `convertWorkspacePattern` handles `x/*`, `x/**` and literal paths; `!negations` and mid-pattern
  globs are passed through unchanged.
- Default port 3000 when `PORT` is absent.

### 2.4 Nixpacks — `railwayapp/nixpacks` (maintenance mode)

Nixpacks is still Coolify's default build pack, so its behaviour is DeployAt's behaviour whenever
DeployAt does not generate a Dockerfile. Its README now says it "is currently in maintenance mode…
We recommend using Railpack as a replacement".

- **Provider order:** Crystal, **C#**, Dart, Elixir, Deno, F#, Clojure, Gleam, Go, Haskell, Haunt,
  Java, Lunatic, Scala, PHP, Ruby, **Node**, **Python**, Rust, Swift, Staticfile, Zig, Cobol. Node
  beats Python here; Python beats Node in Railpack. Two tools from the same company disagree — the
  order encodes no truth about repositories.
- **One provider only:**

  ```rust
  // src/nixpacks/plan/generator.rs
  for provider in self.providers {
      if provider.detect(app, env)? {
          providers.push(provider.name().to_string());
          // Only match a single provider... for now
          break;
      }
  }
  ```

  An ASP.NET API with an Angular client in the same directory is built as C# only.
- **C# picks the first `.csproj` anywhere.** `find_files("*.csproj")` walks the whole tree
  (sorted by file name, `.gitignore`-aware) and matches with `globset`, whose `*` crosses `/` by
  default; `get_build_plan` then takes `[0]` as the project to start. A test project or a class
  library can become the "app". The start port is hard-coded: `ASPNETCORE_URLS=http://0.0.0.0:3000`.
- **Turborepo start without an app name** falls back to `npx turbo run start` — every app in the
  monorepo started in one container. `NIXPACKS_TURBO_APP_NAME` selects one.
- **Config precedence:** `nixpacks.toml` (or `NIXPACKS_CONFIG_FILE`) → env plan → CLI plan, merged.
- Build sees only the build-time env Coolify passes; DeployAt's CLAUDE.md already records that
  Nixpacks builds "see none of the app's environment" for frameworks that inline env at build time.

### 2.5 Cloud Native Buildpacks — the detect phase (brief)

CNB turns detection into a protocol rather than a list:

1. A builder carries an **order**: a list of **groups**, each an ordered list of buildpacks, some
   marked `optional`.
2. For each group in order, the lifecycle runs every buildpack's `/bin/detect` against the app
   directory. Exit 0 = pass, 100 = fail, anything else = error.
3. A buildpack may write a **build plan** of `[[requires]]` and `[[provides]]` (optionally several
   alternatives under `[[or]]`). The group passes only if some combination of alternatives
   satisfies every requirement from an earlier-or-same buildpack and every provision is consumed.
4. The first group that passes is selected, filtered to the buildpacks that passed. "If a buildpack
   order entry within a group has the parameter `optional = true`, then a copy of the group without
   the entry MUST be repeated after the original group."

This is the only design here where *two* detectors cooperate on one app (Node provides `node`, the
.NET SDK buildpack requires `node` for a SPA build step) instead of one provider winning. The root
is whatever directory the platform passes; buildpacks expose sub-paths by env var (Paketo
`BP_DOTNET_PROJECT_PATH`, `BP_NODE_PROJECT_PATH`).

**Heroku's .NET CNB is the reference for .NET solutions.** It detects `.sln`, `.slnx`, `.csproj`,
`.vbproj`, `.fsproj` or `.cs` *in the root*, prefers a solution over a project, requires
`SOLUTION_FILE` (env or `project.toml`) when there are several solutions, parses both solution
formats, classifies every project, and registers one launch process per runnable project:

```rust
// buildpacks/dotnet/src/dotnet/project.rs
fn infer_project_type(sdk_id: &str, output_type: Option<&str>) -> ProjectType {
    match sdk_id {
        "Microsoft.NET.Sdk" => match output_type { Some("Exe") => ProjectType::ConsoleApplication, _ => ProjectType::Unknown },
        "Microsoft.NET.Sdk.Web" | "Microsoft.NET.Sdk.Razor" => ProjectType::WebApplication,
        "Microsoft.NET.Sdk.Worker" => ProjectType::WorkerService,
        _ => ProjectType::Unknown,
    }
}
// buildpacks/dotnet/src/launch_process.rs
let has_single_web_app = solution.projects.iter()
    .filter(|p| p.project_type == ProjectType::WebApplication).count() == 1;
… if has_single_web_app && project.project_type == ProjectType::WebApplication {
      process.r#type = process_type!("web"); process.default = true; }
// command: "cd <bin/publish dir>; ./<AssemblyName>" + " --urls http://*:$PORT" for web apps
```

```rust
// buildpacks/dotnet/src/dotnet/solution.rs — classic .sln
Regex::new(r#"Project\("\{[^}]+\}"\) = "[^"]+", "([^"]+\.[^"]+)", "\{[^}]+\}""#)
// buildpacks/dotnet/src/dotnet/slnx.rs — <Solution><Project Path=…/><Folder><Project Path=…/></Folder>
```

The SDK version comes from `TargetFramework` (walking up to `Directory.Build.props` when a project
omits it), the newest across the solution, overridden by `global.json`.

### 2.6 Procfile, `app.json`, and the "ask with a suggestion" UX (brief)

- **Procfile** (Heroku): a root file of `<process type>: <command>` lines. `web` is "the only process
  type that can receive external HTTP traffic", `release` runs in the release phase, and commands
  may reference `$PORT`. Railpack, Vercel and Nixpacks all honour it. It is the oldest and most
  portable *explicit* answer to "what is the start command and which process is the web one".
- **`app.json`** (Heroku): describes an app for one-click setup — `env` (with `required`,
  `generator: "secret"`), `addons`, `formation`, `buildpacks`, `scripts.postdeploy`. It is a
  declaration of *requirements*, not of layout.
- **Render**: Root Directory per service ("Docker-based services can't access files in your repo
  outside their root directory"), plus build filters for files outside it; `rootDir` in
  `render.yaml` and the API.
- **Railway**: distinguishes an **isolated monorepo** ("components that are completely isolated to
  the directory they are contained in") from a **shared monorepo** ("components that share code or
  configuration from the root directory"). Isolated → set Root Directory. Shared → keep root, set
  per-service `pnpm --filter <pkg> build|start` commands. On import of a JavaScript monorepo
  Railway "automatically detect[s] if it's a monorepo and stage[s] a service for each deployable
  package", and "filters out non-deployable packages such as configuration packages (eslint,
  prettier, tsconfig) and test packages" — then the user confirms the staged services.

That staged-services-then-confirm flow is the UX DeployAt should reproduce: detection proposes,
the human confirms only what detection could not settle.

---

## 3. Comparison

| Concern | Vercel | Netlify `build-info` | Railpack | Nixpacks | CNB (Paketo / Heroku) |
|---|---|---|---|---|---|
| **Workspace discovery** | Workspace-manager list matched per directory, recursing to depth 3; pnpm, npm, yarn, bun, legacy Nx `workspace.json`, Rush | `findUp` of top `package.json`; pnpm yaml or `workspaces`; Nx/Turbo/Lerna/Rush/Moon… as *build systems* | Reads pnpm/npm workspaces to install correctly; does not pick an app (except Nx+Next) | Turbo/Nx/Moon helpers only; no general model | None; platform passes one dir. Heroku .NET reads `.sln`/`.slnx` |
| **Per-package framework detection** | ~80 data-driven detectors (`every`/`some`, `matchPackage`, `matchContent`) | Class per framework: npm deps, excluded deps, config files; accuracy tiers | One provider per language + sub-detection (Next, Vite, Angular…) inside Node | One provider, sub-detection inside | `/bin/detect` per buildpack; groups |
| **Package manager** | Lockfile or `packageManager` (`some`), yarn as catch-all | `packageManager` → env → nearest lockfile up the tree → npm | `packageManager` → mise → lockfile → `engines` → npm | Lockfile | Buildpack-specific |
| **Build command** | Framework default; Turbo/Nx rewrite from root | Script containing framework command → `build` script → framework default → build-system override | `build` script → Nx inferred `nx build <p>` → none | `build` script / turbo pipeline | Buildpack (e.g. `dotnet publish`) |
| **Start command** | N/A (serverless) / service entrypoint | N/A (static + functions) | Config → Procfile `web` → `start` script → `main` → `index.js` → framework default | `start` script → turbo → `main` | Launch processes; Procfile buildpack |
| **Port** | N/A | Framework *dev* port only (4200, 3000…) | `$PORT` with default 3000 | Hard-coded 3000 for C# | `$PORT` injected (Heroku) |
| **Output dir** | `getOutputDirName()` per framework (Angular reads `dist/<only-child>/browser`) | Framework default, Angular reads `angular.json` `outputPath` (+`/browser` for `:application` builder), Nx reads target `outputs` | SPA output dir per framework, env override | Static provider only | N/A |
| **Config-file overrides** | `vercel.json` (and reads `railway.*`, `render.yaml`, Procfile as evidence) | `netlify.toml` (base dir, then root) | `railpack.json` > env > CLI | `nixpacks.toml` > env > CLI | `project.toml`, env (`BP_*`, `SOLUTION_FILE`) |
| **Ambiguity handling** | Errors: `MULTIPLE_FRAMEWORKS_ROOT`, `SERVICE_NAME_CONFLICT`; supersedes/fallback | Returns all tied frameworks; caller takes first | Warn + require env var (`RAILPACK_NX_APP`); first provider wins | First provider wins; silent | Order groups; Heroku requires `SOLUTION_FILE` for >1 solution |
| **User confirmation** | Import UI lists detected projects, user sets Root Directory + overrides | UI pre-fills per-package settings, user edits | None (CLI); Railway UI stages services for JS monorepos | None | None |

What none of them do, and DeployAt needs: report *which reads failed* (all treat an unreadable file
as an absent one), carry per-field evidence to the UI, or persist a user's choice together with
the evidence it overrode.

---

## 4. Monorepo workspace discovery, in depth

### 4.1 Reading the manifests

| Manifest | Where members are declared | Glob semantics | Notes |
|---|---|---|---|
| `pnpm-workspace.yaml` | `packages: [ "apps/*", "packages/**", "!**/test/**" ]` | micromatch-style; `!` excludes; `**` recursive | Root package is always included. Also carries `catalog:` (versions) — a dependency on `"catalog:"` defeats regex version capture. |
| `package.json#workspaces` (npm, yarn, bun) | `"workspaces": ["apps/*"]` or yarn classic `{"packages": [...], "nohoist": [...]}` | npm: path globs incl. `!`; yarn berry adds no new syntax | Distinguish yarn 1 vs berry by `.yarnrc.yml` / `packageManager`. |
| `lerna.json` | `"packages": ["packages/*"]` (default when absent) | glob | Modern Lerna defers to package-manager workspaces; treat `lerna.json` as an orchestrator, members from workspaces if present. |
| `nx.json` | **No member list.** Projects are inferred from `project.json` files and `package.json` workspaces. Legacy `workspace.json` has `projects: { name: path }`. | — | `project.json#projectType` is `application` or `library` — the best app/lib signal in the JS world. Netlify also skips `*-e2e`. |
| `turbo.json` | **No member list.** Uses package-manager workspaces. | — | Tells you the build orchestrator and whether a `build` task exists (`tasks.build` / legacy `pipeline.build`). |
| `rush.json` | `projects: [{ packageName, projectFolder }]` (JSON5 with comments) | explicit, no globs | Explicit list — no expansion needed. |
| `angular.json` | `projects: { name: { root, projectType, architect.build.options.outputPath } }` | explicit | One Angular workspace can hold several applications and libraries. |
| `.moon/workspace.yml` | `projects:` map or globs | glob | Rare; Netlify supports it. |

**Expanding globs once the full tree is in memory** is trivial and exact: compile each pattern
(after stripping a leading `./`), match it against every *directory* path in the tree index, keep
directories that contain the ecosystem's manifest (`package.json`), then remove anything matched by
a `!` pattern. Netlify's prefix-walk is the right algorithm only when every listing is a network
call; Vercel's per-pattern independent expansion and Railpack's suffix rewrite both lose negations.
Always exclude `node_modules/`, and treat matches under `examples/`, `templates/`, `fixtures/`,
`test*/`, `e2e/` as low-prior candidates rather than members.

### 4.2 Deployable app or library?

No platform has a single rule; each uses a few signals. Combined, ordered by strength:

1. **Explicit declaration** — Nx `projectType: application`, `angular.json` `projectType`,
   Procfile entries, compose `services`, `railway.json`/`render.yaml` per directory, DeployAt's own
   override file.
2. **Runtime entrypoint evidence** — a `start` script; a framework that produces an app (Next,
   Nuxt, SvelteKit, Remix, Astro, Vite + `index.html`, Angular application builder); a server
   framework dependency *and* an entry file importing it (Vercel's Express detector requires both).
3. **Library evidence** — `main`/`module`/`exports`/`types` fields with no `start`; `publishConfig`;
   no `private: true`; names like `@scope/ui`, `eslint-config-*`, `tsconfig`, `*-config`; Railway's
   filter of configuration and test packages; directory conventions `packages/`, `libs/` versus
   `apps/`, `services/`.
4. **Graph position** — a package depended on by other workspace packages and depending on none of
   them as an app is a library; a package nobody depends on with a start script is an app.

### 4.3 The same model for other ecosystems

The model is: *a workspace root declares members; each member is a unit with a manifest; each unit
is classified; units reference each other.* It maps without strain:

| Ecosystem | Workspace root marker | Member declaration | Unit manifest | App vs library signal | Reference graph |
|---|---|---|---|---|---|
| JS/TS | `pnpm-workspace.yaml`, `package.json#workspaces` | globs | `package.json` | §4.2 | `dependencies` with `workspace:*` / matching names |
| **.NET** | `*.sln`, `*.slnx` (plus `Directory.Build.props`, `Directory.Packages.props`, `global.json` as workspace-level config) | sln `Project(...) = "Name", "path\X.csproj"` lines; slnx `<Project Path>` incl. inside `<Folder>` | `*.csproj` / `*.fsproj` / `*.vbproj` | `Sdk="Microsoft.NET.Sdk.Web"`/`.Razor` → server (or website for Blazor WASM `Microsoft.NET.Sdk.BlazorWebAssembly`); `.Worker` → worker; `Sdk` + `OutputType=Exe` → job/console; `IsTestProject`, a `Microsoft.NET.Test.Sdk` reference, or `*.Tests` → test; otherwise library | `<ProjectReference Include="..\X\X.csproj" />` |
| Python | `[tool.uv.workspace] members = [...]` in root `pyproject.toml`; otherwise none (directories with their own `pyproject.toml`/`requirements.txt`) | globs (uv) or directory scan | `pyproject.toml`, `requirements.txt`, `Pipfile`, `manage.py` | `manage.py` → Django server; `FastAPI(`/`Flask(` in `main.py`/`app.py`; Procfile `web:`; Celery/Dramatiq → worker (Vercel's Procfile importer recognises `celery`, `dramatiq`); `[project.scripts]` only → CLI/library | path dependencies, uv workspace sources |
| Go | `go.work` | `use ./api ./worker` (explicit, no globs) | `go.mod` | each directory containing `package main` (conventionally `cmd/<name>/main.go`, or `main.go` at module root) is one binary → server or job; `internal/`, `pkg/` are libraries | `replace` directives, `go.work` |
| Rust | `[workspace] members = ["crates/*"]`, `exclude` in root `Cargo.toml` | globs | `Cargo.toml` | `[[bin]]` / `src/main.rs` → binary; `[lib]` only → library | path dependencies |
| JVM | `settings.gradle(.kts)` `include(":api")`; Maven `<modules>` | explicit | `build.gradle`, `pom.xml` | Spring Boot plugin / `application` plugin → app | project dependencies |
| Compose | `docker-compose.yml`, `compose.yaml` | `services:` | each service's `build.context` + `dockerfile` | services with `build:` are units; `image:` only services are infrastructure (db, redis) | `depends_on`, env URLs |

**Proposal for .NET** (no hosting platform does this except Heroku's CNB, and only for a solution
in the repository root):

1. Find every `*.sln` / `*.slnx` anywhere in the tree (excluding `bin/`, `obj/`, `node_modules/`).
   A solution is a workspace root. If several exist, prefer the one whose project set is a
   superset of the others; if two are disjoint, both are real workspaces; if they overlap without
   containment, that is an ambiguity to ask about (Heroku's `SOLUTION_FILE` case).
2. Parse members from the solution. Any `*.csproj` not in any solution is its own single-project
   workspace (common for small apps and for the YemenHub-style `backend/src/X.Api` layouts).
3. Read every member's project file (small XML): `Sdk`, `OutputType`, `AssemblyName`,
   `TargetFramework(s)`, `IsTestProject`, `IsPackable`, `ProjectReference`s, `PackageReference`s
   (EF Core design/tools → has migrations; `Microsoft.AspNetCore.SpaServices.Extensions` /
   `SpaProxy` → bundled SPA). Walk up for `Directory.Build.props` when properties are missing.
4. Classify per §4.3; one `Microsoft.NET.Sdk.Web` project → that is the server, as Heroku does
   with `has_single_web_app`. Several → one deployable per web project; ask which is primary only if
   the plan shape needs a single server.
5. **Build context = the directory that contains every project in the deployable's
   `ProjectReference` closure** (usually the solution directory), not the web project's folder;
   **working directory** = that context; **build** = `dotnet publish <relative csproj> -c Release
   -o /app/out`; **start** = `dotnet /app/out/<AssemblyName>.dll` (the assembly name, not the
   folder name — Railpack's `getAssemblyName` exists because they differ).
6. **Port**: never inferred from `Properties/launchSettings.json` (development only). Set it:
   `ASPNETCORE_HTTP_PORTS` / `ASPNETCORE_URLS` from the port DeployAt chooses, and record that the
   value is *set*, not *detected*.

---

## 5. Doing this through the API, without cloning

### 5.1 What each question needs

| Question | Needs the full path list? | Needs file contents? |
|---|---|---|
| Which manifests / lockfiles / Dockerfiles / solution files exist, and where | **Yes** — any depth | No |
| Expand workspace globs | **Yes** | The workspace manifest only |
| Framework and dependencies of a unit | No | Its manifest (`package.json`, `*.csproj`, `pyproject.toml`) |
| Angular / Nx / Turbo specifics | No | `angular.json`, `project.json`, `turbo.json`, `nx.json` |
| Start command, process types | No | `package.json` scripts, Procfile, compose file, Dockerfile `CMD`/`EXPOSE` |
| Env var usage, port literals in code | No | **Many source files** — a different cost class |

Everything except the last row is answered by *one tree listing plus a few dozen small reads*.

### 5.2 Request cost of each strategy

GitHub REST, per the GitHub docs: `GET /repos/{o}/{r}/git/trees/{sha}?recursive=1` returns every
blob and tree path with `type`, `mode`, `sha` and `size` in one response, capped at 100,000 entries
or 7 MB (beyond that it returns `truncated: true`). The contents API lists at most 1,000 entries per
directory and is one request per directory or file. Authenticated user tokens get 5,000 REST
requests/hour; conditional requests answered `304 Not Modified` do not count against the primary
limit. GraphQL is point-based (5,000 points/hour) and one query can fetch many blobs by alias:

```graphql
query($owner:String!,$name:String!) {
  repository(owner:$owner, name:$name) {
    a: object(expression: "3f9c2e1:package.json")            { ... on Blob { text byteSize isBinary isTruncated } }
    b: object(expression: "3f9c2e1:apps/web/package.json")   { ... on Blob { text byteSize isBinary isTruncated } }
    c: object(expression: "3f9c2e1:backend/Shop.slnx")       { ... on Blob { text byteSize isBinary isTruncated } }
    # … up to a few dozen per query
  }
}
```

For a typical monorepo (≈40 directories within reach, 6 units, 25 manifest-class files worth
reading):

| Strategy | Requests | Characteristics |
|---|---|---|
| **A. Contents-API walk** (what Netlify's `WebFS` and a depth-limited Vercel walk do over HTTP) | ~40 directory listings + ~25 reads + one request per negative probe (`findUp` of 4 lockfiles × N levels) ⇒ **150–400** | Depth-capped by cost; every probe for an absent file is a 404 that a careless implementation cannot tell from a 403 |
| **B. Tree + REST reads** | 1 (resolve ref → commit SHA) + 1 (recursive tree) + 25 reads ⇒ **~27** | Complete path list; no negative probes (absence is read from the index); reads can be `If-None-Match` conditional |
| **C. Tree + GraphQL batch** | 1 + 1 + ⌈25/40⌉ ⇒ **3–4** | Same completeness as B; one round trip for all manifests |
| **D. Tarball** (`GET /repos/{o}/{r}/tarball/{sha}`, redirect to codeload) | **1** API request + full archive download | Everything readable locally in memory; bandwidth and size proportional to the repository; the right tool only for source-wide scans |

### 5.3 Recommendation

1. **Pin the commit first.** Resolve the branch to a commit SHA and do every read at that SHA. The
   result is then immutable and cacheable forever by `(repo, sha)`; every later stage of a deploy
   (Dockerfile regeneration, env scan, verification) reads the *same* snapshot the plan was built
   from. This also gives the "deployed ref" the divergence check needs.
2. **One recursive tree call** builds the path index. Absence of `pnpm-lock.yaml` is then a fact
   read from a complete listing, not an inference from a 404.
3. **If `truncated: true`**: fetch the root tree non-recursively, then recursive trees per top-level
   subtree, skipping vendored directories; record any subtree that could not be listed in
   `RepositorySnapshot.unreadableSubtrees` and mark affected units inconclusive.
4. **Batch-read manifest-class files** (≤ 256 KB each, by `size` from the tree) with one or two
   GraphQL queries; fall back to REST reads per file if GraphQL is unavailable. A read failure is
   recorded per path, never converted to "absent".
5. **Escalate to the tarball only for source-wide scans** (env-var usage, `app.listen(…)`, EF
   `DbContext` discovery) with a size cap; above the cap, scan only the deployable units' own
   directories via targeted reads and say so in the result.
6. Treat tree entries of type `commit` (submodules) as *unreadable*, not as empty directories.

---

## 6. Recommended algorithm for DeployAt

### 6.1 Steps

1. **Snapshot.** Resolve ref → SHA; fetch the recursive tree; build an in-memory path index
   (directories, files, sizes, submodules). Record truncation and unreadable subtrees.
2. **Overrides first, as evidence.** Read DeployAt's own persisted overrides for this repository,
   and any explicit configuration found in the tree: `Procfile`, compose files, `Dockerfile*`,
   `railway.json|toml`, `render.yaml`, `vercel.json`, `netlify.toml`, `nixpacks.toml`,
   `railpack.json`, `app.json`. Explicit configuration is the strongest evidence class (Vercel already
   imports Railway/Render/Procfile; Railpack's config beats detection).
3. **Marker scan (no reads).** From the index, find every workspace marker, unit manifest, lockfile
   and build-system config listed in §4. Discard `node_modules/`, `bin/`, `obj/`, `dist/`, `.git/`,
   vendored trees; down-rank `examples/`, `templates/`, `fixtures/`, `test*/`, `docs/`.
4. **Batch read** the manifests found in step 3 (§5.3 step 4).
5. **Workspace map.** Build `WorkspaceRoot`s per ecosystem and expand members against the index
   (negations honoured). Manifests not claimed by any workspace become single-unit workspaces. This
   answers concepts 2 and 3 of §1 for every unit before any framework is considered.
6. **Candidate units.** One `Unit` per member, with ecosystem, manifest path and its reference
   edges (workspace deps, `ProjectReference`, compose `depends_on`).
7. **Per-unit detectors with evidence.** Data-driven, Vercel-style detectors (`every`/`some`,
   `supersedes`, `fallback`, `weak|strong`) evaluated *per unit*, each emitting `Evidence` with a
   Netlify-style accuracy tier: explicit config (5) > own-manifest dependency (4) > config file only
   (3) > dependency hoisted from a parent manifest (1). Detectors fill framework, runtime version,
   package manager (from the unit's workspace root, never npm by silent default), install/build/start
   commands, output directory, Dockerfile, and port evidence. Each field gets a `DetectionStatus`.
8. **Classify** each unit (`Application`/`Library`/`Test`/`Tooling`) and assign a **role**
   (`website`, `server`, `worker`, `job`) using §4.2–4.3. Libraries and tests are kept in the result
   — they shape the build context — but never become targets.
9. **Derive build context and working directory** from the reference closure: the lowest common
   directory containing the unit and every workspace unit it depends on, extended to the workspace
   root whenever install must run there (lockfile at root). This is the step every single-root
   platform gets wrong.
10. **Choose the plan shape** from the deployable set: one unit → `coolify-single`; one website +
    one server, separate units → `coolify-fullstack`; a compose file whose services cover the units
    → `coolify-compose`. Port: DeployAt *sets* it (and injects `PORT` / `ASPNETCORE_HTTP_PORTS`);
    `EXPOSE`, compose `ports`, Procfile `$PORT`, and framework defaults are evidence for the value to
    set, and the result says which one was used.
11. **Ask only on ambiguity.** Generate an `Ambiguity` only when (a) two candidates compete for the
    same role and their confidence differs by less than a threshold, (b) a field the chosen plan
    needs is `Inconclusive`, or (c) explicit configuration contradicts detected evidence. Everything
    else is pre-filled and shown with its evidence, Railway-style "staged services" for the user to
    confirm in one click.
12. **Persist overrides with their evidence.** Store `(repo, unitPath, field, value,
    evidenceFingerprintAtSet)`. Re-run detection on every deploy (a fix must reach resources that
    already exist); if the fresh evidence fingerprint differs from the one the override was set
    against, keep the override but surface "your repository changed since you chose this" instead of
    silently applying either answer.

### 6.2 Flow

```mermaid
flowchart TD
    A[Resolve ref to commit SHA] --> B[Recursive tree listing]
    B --> C{Truncated or submodules?}
    C -- yes --> C1[List subtrees individually<br/>record unreadable paths]
    C -- no --> D
    C1 --> D[Path index]
    D --> E[Load persisted overrides<br/>+ explicit config files]
    D --> F[Marker scan: manifests, lockfiles,<br/>solutions, workspaces, Dockerfiles]
    F --> G[Batch-read manifests via GraphQL]
    G --> H[Workspace map:<br/>roots and expanded members]
    E --> I
    H --> I[Candidate units + reference graph]
    I --> J[Per-unit detectors<br/>evidence + accuracy + status]
    J --> K[Classify kind and role]
    K --> L[Derive build context,<br/>working dir, output, start, port]
    L --> M[Choose plan shape]
    M --> N{Ambiguity or inconclusive<br/>field the plan needs?}
    N -- no --> O[Pre-filled proposal with evidence]
    N -- yes --> P[Ask only those questions]
    P --> Q[Persist override + evidence fingerprint]
    O --> R[User confirms staged targets]
    Q --> R
    R --> S[Project and DeployTargets written]
    S -. every deploy .-> A
```

### 6.3 Sequence

```mermaid
sequenceDiagram
    actor User
    participant Wizard as Angular wizard
    participant Api as DeployAt API
    participant Det as Detection service
    participant Rest as GitHub REST
    participant Gql as GitHub GraphQL
    participant Db as DeployAt DB

    User->>Wizard: Pick repository and branch
    Wizard->>Api: GET deployment-plan
    Api->>Det: Detect(owner, repo, ref)
    Det->>Rest: GET branches/{ref}
    Rest-->>Det: commit SHA
    Det->>Db: Cached result for (repo, SHA)?
    alt cache hit
        Db-->>Det: DetectionResult
    else cache miss
        Det->>Rest: GET git/trees/{SHA}?recursive=1
        Rest-->>Det: path index (truncated flag)
        Det->>Gql: object(expression) x N manifests
        Gql-->>Det: blob texts, per-path errors
        Det->>Db: Load overrides for repo
        Db-->>Det: overrides + fingerprints
        Det->>Det: workspace map, units, detectors, roles
        Det->>Db: Store DetectionResult keyed by SHA
    end
    Det-->>Api: DetectionResult (evidence, ambiguities)
    Api-->>Wizard: Staged targets + questions
    Wizard-->>User: Confirm, answer only the ambiguous fields
    User->>Wizard: Confirm / override
    Wizard->>Api: POST from-plan (choices)
    Api->>Db: Project, DeployTargets, overrides with fingerprints
```

### 6.4 Regression fixtures

Each fixture is a frozen tree listing plus the few file bodies the detector reads, with the expected
`DetectionResult` (units, kinds, roles, build context, working directory, commands, statuses,
ambiguities). They cost no network in CI and are exactly the "test at the boundary" seam the
project rules ask for.

1. Next.js app at the repository root, npm, nothing else.
2. pnpm + Turborepo: Next app in `apps/web` importing `packages/ui` and `packages/tsconfig` → one website, build context `/`, `turbo run build --filter=web`.
3. Turborepo with `apps/web` (Next), `apps/docs` (Next) and `apps/api` (Express) → three deployables; ambiguity only on which website is primary.
4. Nx integrated: `apps/shop` (Angular, `project.json` `projectType: application`), `apps/shop-e2e`, `libs/*` → one website; e2e and libs excluded.
5. Nx package-based with inferred targets and no `build` script anywhere → build `nx build <project>`, status `Detected` with Nx evidence.
6. Angular CLI app at root whose `angular.json` has one application and one library → output `dist/<app>/browser` for the `:application` builder.
7. Angular workspace with two applications in `angular.json` → ambiguity on which to deploy.
8. `.slnx` with `Api` (Web SDK), `Worker` (Worker SDK), `Domain` and `Infrastructure` (libraries), `Api.Tests` → server + worker; libraries widen the build context; tests excluded.
9. Classic `.sln` at root, projects under `src/Api/Api.csproj` and `tests/Api.Tests`, no csproj at root (Railpack and Nixpacks both misjudge this).
10. ASP.NET Core with an Angular `ClientApp/` inside the web project (SPA proxy template) → one unit, server role, SPA built by MSBuild; not two targets.
11. `backend/src/X.Api` + `backend/src/X.Modules` + `frontend/` (Angular), no solution file → split-origin; build context `backend/src`, project `backend/src/X.Api`.
12. Two solutions at root, one a subset of the other → choose the superset; disjoint overlap variant → ambiguity.
13. Root `Cargo.toml` workspace for a helper CLI plus a Next app in root `package.json` → website; Rust unit classified tooling/binary, not chosen by provider order.
14. Root `requirements.txt` used only for MkDocs plus a Node server → server is Node; Python unit is tooling.
15. Python `services/api` (FastAPI, `pyproject.toml`) and `services/worker` (Celery) with a root Procfile naming both → server + worker, commands from the Procfile.
16. uv workspace (`[tool.uv.workspace] members = ["packages/*"]`) with one FastAPI app and two libraries.
17. Django with `manage.py` in `src/` → app root `src/`, start via gunicorn on the WSGI module found in settings.
18. `go.work` using `./api`, `./worker`, `./shared` → two binaries, one library.
19. One Go module with `cmd/api/main.go` and `cmd/migrate/main.go` → server + job, not two servers.
20. `compose.yaml` with `web` and `api` (both `build:`), `db` and `redis` (`image:` only) → compose shape; db/redis become database/infrastructure, not deploy targets.
21. Next.js app with a hand-written `Dockerfile` at root → Dockerfile is honoured (explicit config tier) and the result says so; contrast Vercel's `fallback: true`.
22. Plain static site: `index.html` and assets at root, no manifest → website, static builder.
23. Isolated monorepo: Vite React SPA in `client/`, Express in `server/`, no workspaces → two units, each its own build context.
24. npm workspaces `["packages/*", "!packages/legacy"]` → `legacy` excluded.
25. Yarn Berry workspace with `.yarnrc.yml`, no `packageManager` field, no `yarn.lock` committed → manager Yarn Berry from `.yarnrc.yml`; lockfile absence reported, not defaulted to npm.
26. pnpm `apps/**` with an app at `apps/marketing/site` → found at depth 3+.
27. Legacy Lerna repo: `lerna.json` `packages`, no `workspaces` field.
28. Rush monorepo: `rush.json` (with comments) listing `projectFolder`s.
29. App four levels deep, `code/platform/apps/web` → found (Vercel's depth cap would miss it).
30. Starter-template repository with 20 `examples/*/package.json` and one real app → one candidate, examples down-ranked, no 20-way question.
31. Per-service `railway.json` in `api/` and `web/`, plus a `render.yaml` → imported as explicit evidence.
32. Tree listing returns `truncated: true` → affected units `Inconclusive`, result `isInconclusive`, never "no app found".
33. The app directory is a Git submodule (tree entry type `commit`) → unreadable, said plainly.
34. Laravel: `composer.json` plus `package.json` used only for Vite assets → PHP server; Node is a build step, not a second target.
35. Procfile with `web:` and `release:` → start from `web`, `release` recorded as a pre-deploy command.
36. Blazor WebAssembly standalone (`Microsoft.NET.Sdk.BlazorWebAssembly`) → website with static output `wwwroot`, not a server.
37. `Microsoft.NET.Sdk` with `OutputType=Exe` only (a console tool beside a Web API) → job, never chosen as the server.
38. A GraphQL batch where one manifest read fails with 403 → that unit's fields are `Inconclusive` with the failing path; other units unaffected.

---

## 7. Sources

Repositories were read at these commits (shallow clones of the public repositories, 2026-12-08):

- `vercel/vercel` @ `155eacfa16840e68ae54bc50ee72fc8e16733857`
  - https://github.com/vercel/vercel/blob/155eacfa16840e68ae54bc50ee72fc8e16733857/packages/fs-detectors/src/detect-framework.ts (`matches` L79, `orderFrameworkMatches` L224, `detectFrameworks` L278)
  - https://github.com/vercel/vercel/blob/155eacfa16840e68ae54bc50ee72fc8e16733857/packages/fs-detectors/src/detectors/filesystem.ts
  - https://github.com/vercel/vercel/blob/155eacfa16840e68ae54bc50ee72fc8e16733857/packages/fs-detectors/src/get-project-paths.ts
  - https://github.com/vercel/vercel/blob/155eacfa16840e68ae54bc50ee72fc8e16733857/packages/fs-detectors/src/workspaces/get-workspaces.ts
  - https://github.com/vercel/vercel/blob/155eacfa16840e68ae54bc50ee72fc8e16733857/packages/fs-detectors/src/workspaces/workspace-managers.ts
  - https://github.com/vercel/vercel/blob/155eacfa16840e68ae54bc50ee72fc8e16733857/packages/fs-detectors/src/workspaces/get-workspace-package-paths.ts
  - https://github.com/vercel/vercel/blob/155eacfa16840e68ae54bc50ee72fc8e16733857/packages/fs-detectors/src/monorepos/monorepo-managers.ts
  - https://github.com/vercel/vercel/blob/155eacfa16840e68ae54bc50ee72fc8e16733857/packages/fs-detectors/src/monorepos/get-monorepo-default-settings.ts
  - https://github.com/vercel/vercel/blob/155eacfa16840e68ae54bc50ee72fc8e16733857/packages/fs-detectors/src/package-managers/package-managers.ts
  - https://github.com/vercel/vercel/blob/155eacfa16840e68ae54bc50ee72fc8e16733857/packages/fs-detectors/src/services/auto-detect.ts
  - https://github.com/vercel/vercel/blob/155eacfa16840e68ae54bc50ee72fc8e16733857/packages/fs-detectors/src/services/detect-services.ts (detector order L273)
  - https://github.com/vercel/vercel/blob/155eacfa16840e68ae54bc50ee72fc8e16733857/packages/fs-detectors/src/services/detect-procfile.ts
  - https://github.com/vercel/vercel/blob/155eacfa16840e68ae54bc50ee72fc8e16733857/packages/fs-detectors/src/services/detect-railway.ts
  - https://github.com/vercel/vercel/blob/155eacfa16840e68ae54bc50ee72fc8e16733857/packages/fs-detectors/src/services/types.ts
  - https://github.com/vercel/vercel/blob/155eacfa16840e68ae54bc50ee72fc8e16733857/packages/frameworks/src/types.ts
  - https://github.com/vercel/vercel/blob/155eacfa16840e68ae54bc50ee72fc8e16733857/packages/frameworks/src/frameworks.ts
- `netlify/build` @ `2df38f0546139af6f7c55f1f29455d934646cb5a`, package `packages/build-info/src/`
  - https://github.com/netlify/build/blob/2df38f0546139af6f7c55f1f29455d934646cb5a/packages/build-info/src/project.ts
  - https://github.com/netlify/build/blob/2df38f0546139af6f7c55f1f29455d934646cb5a/packages/build-info/src/workspaces/detect-workspace.ts
  - https://github.com/netlify/build/blob/2df38f0546139af6f7c55f1f29455d934646cb5a/packages/build-info/src/workspaces/get-workspace-packages.ts (`getDirFromPattern` L10, `getWorkspacePackages` L95)
  - https://github.com/netlify/build/blob/2df38f0546139af6f7c55f1f29455d934646cb5a/packages/build-info/src/package-managers/detect-package-manager.ts (L128)
  - https://github.com/netlify/build/blob/2df38f0546139af6f7c55f1f29455d934646cb5a/packages/build-info/src/frameworks/framework.ts (`Accuracy` L15, `filterByRelevance` L127)
  - https://github.com/netlify/build/blob/2df38f0546139af6f7c55f1f29455d934646cb5a/packages/build-info/src/frameworks/angular.ts
  - https://github.com/netlify/build/blob/2df38f0546139af6f7c55f1f29455d934646cb5a/packages/build-info/src/frameworks/next.ts
  - https://github.com/netlify/build/blob/2df38f0546139af6f7c55f1f29455d934646cb5a/packages/build-info/src/get-commands.ts
  - https://github.com/netlify/build/blob/2df38f0546139af6f7c55f1f29455d934646cb5a/packages/build-info/src/settings/get-build-settings.ts
  - https://github.com/netlify/build/blob/2df38f0546139af6f7c55f1f29455d934646cb5a/packages/build-info/src/settings/get-toml-settings.ts
  - https://github.com/netlify/build/blob/2df38f0546139af6f7c55f1f29455d934646cb5a/packages/build-info/src/build-systems/build-system.ts
  - https://github.com/netlify/build/blob/2df38f0546139af6f7c55f1f29455d934646cb5a/packages/build-info/src/build-systems/nx.ts (`detectWorkspaceFile` L238)
  - https://github.com/netlify/build/blob/2df38f0546139af6f7c55f1f29455d934646cb5a/packages/build-info/src/build-systems/turbo.ts
  - https://github.com/netlify/build/blob/2df38f0546139af6f7c55f1f29455d934646cb5a/packages/build-info/src/browser/file-system.ts
  - https://github.com/netlify/build/blob/2df38f0546139af6f7c55f1f29455d934646cb5a/packages/build-info/src/runtime/dotnet.ts
  - https://github.com/netlify/build/blob/2df38f0546139af6f7c55f1f29455d934646cb5a/packages/build-info/src/node/get-build-info.ts
- `railwayapp/railpack` @ `4aeabc639d0db4dd48ad8fcb51549d42f55e609a`
  - https://github.com/railwayapp/railpack/blob/4aeabc639d0db4dd48ad8fcb51549d42f55e609a/core/core.go (`getProviders` L327)
  - https://github.com/railwayapp/railpack/blob/4aeabc639d0db4dd48ad8fcb51549d42f55e609a/core/providers/provider.go (L34)
  - https://github.com/railwayapp/railpack/blob/4aeabc639d0db4dd48ad8fcb51549d42f55e609a/core/config/config.go
  - https://github.com/railwayapp/railpack/blob/4aeabc639d0db4dd48ad8fcb51549d42f55e609a/internal/utils/merge.go
  - https://github.com/railwayapp/railpack/blob/4aeabc639d0db4dd48ad8fcb51549d42f55e609a/core/app/app.go
  - https://github.com/railwayapp/railpack/blob/4aeabc639d0db4dd48ad8fcb51549d42f55e609a/core/plan/plan.go
  - https://github.com/railwayapp/railpack/blob/4aeabc639d0db4dd48ad8fcb51549d42f55e609a/core/providers/dotnet/dotnet.go
  - https://github.com/railwayapp/railpack/blob/4aeabc639d0db4dd48ad8fcb51549d42f55e609a/core/providers/node/node.go
  - https://github.com/railwayapp/railpack/blob/4aeabc639d0db4dd48ad8fcb51549d42f55e609a/core/providers/node/workspace.go (`convertWorkspacePattern` L87)
  - https://github.com/railwayapp/railpack/blob/4aeabc639d0db4dd48ad8fcb51549d42f55e609a/core/providers/node/nx.go
  - https://github.com/railwayapp/railpack/blob/4aeabc639d0db4dd48ad8fcb51549d42f55e609a/core/providers/node/spa.go
  - https://github.com/railwayapp/railpack/blob/4aeabc639d0db4dd48ad8fcb51549d42f55e609a/core/providers/golang/golang.go
  - https://github.com/railwayapp/railpack/blob/4aeabc639d0db4dd48ad8fcb51549d42f55e609a/core/providers/python/python.go
  - https://github.com/railwayapp/railpack/blob/4aeabc639d0db4dd48ad8fcb51549d42f55e609a/core/providers/procfile/procfile.go
  - https://github.com/railwayapp/railpack/blob/4aeabc639d0db4dd48ad8fcb51549d42f55e609a/docs/src/content/docs/config/file.mdx
  - https://github.com/railwayapp/railpack/blob/4aeabc639d0db4dd48ad8fcb51549d42f55e609a/docs/src/content/docs/languages/node.md
- `railwayapp/nixpacks` @ `144b4f9ab1c3943af4dfe76d3c79d91263f5b465`
  - https://github.com/railwayapp/nixpacks/blob/144b4f9ab1c3943af4dfe76d3c79d91263f5b465/src/lib.rs (`get_providers` L53)
  - https://github.com/railwayapp/nixpacks/blob/144b4f9ab1c3943af4dfe76d3c79d91263f5b465/src/nixpacks/plan/generator.rs (`get_detected_providers` L109)
  - https://github.com/railwayapp/nixpacks/blob/144b4f9ab1c3943af4dfe76d3c79d91263f5b465/src/nixpacks/app.rs
  - https://github.com/railwayapp/nixpacks/blob/144b4f9ab1c3943af4dfe76d3c79d91263f5b465/src/providers/csharp.rs
  - https://github.com/railwayapp/nixpacks/blob/144b4f9ab1c3943af4dfe76d3c79d91263f5b465/src/providers/node/mod.rs
  - https://github.com/railwayapp/nixpacks/blob/144b4f9ab1c3943af4dfe76d3c79d91263f5b465/src/providers/node/turborepo.rs
  - https://github.com/railwayapp/nixpacks/blob/144b4f9ab1c3943af4dfe76d3c79d91263f5b465/src/providers/python.rs
  - https://github.com/railwayapp/nixpacks/blob/144b4f9ab1c3943af4dfe76d3c79d91263f5b465/README.md
- `heroku/buildpacks-dotnet` @ `7108ea2931687863af6d5569e2dd5cfc433690d9`
  - https://github.com/heroku/buildpacks-dotnet/blob/7108ea2931687863af6d5569e2dd5cfc433690d9/README.md
  - https://github.com/heroku/buildpacks-dotnet/blob/7108ea2931687863af6d5569e2dd5cfc433690d9/buildpacks/dotnet/src/main.rs
  - https://github.com/heroku/buildpacks-dotnet/blob/7108ea2931687863af6d5569e2dd5cfc433690d9/buildpacks/dotnet/src/launch_process.rs (L11)
  - https://github.com/heroku/buildpacks-dotnet/blob/7108ea2931687863af6d5569e2dd5cfc433690d9/buildpacks/dotnet/src/dotnet/project.rs (`infer_project_type` L193)
  - https://github.com/heroku/buildpacks-dotnet/blob/7108ea2931687863af6d5569e2dd5cfc433690d9/buildpacks/dotnet/src/dotnet/solution.rs
  - https://github.com/heroku/buildpacks-dotnet/blob/7108ea2931687863af6d5569e2dd5cfc433690d9/buildpacks/dotnet/src/dotnet/slnx.rs
- Cloud Native Buildpacks and Paketo
  - https://github.com/buildpacks/spec/blob/main/buildpack.md (Detection, Order Resolution, Build Plan)
  - https://github.com/buildpacks/spec/blob/main/platform.md
  - https://github.com/paketo-buildpacks/dotnet-execute/blob/main/detect.go
- Platform documentation
  - https://render.com/docs/monorepo-support
  - https://docs.railway.com/guides/monorepo
  - https://docs.railway.com/reference/config-as-code
  - https://devcenter.heroku.com/articles/procfile
  - https://devcenter.heroku.com/articles/app-json-schema
  - GitHub REST "Git trees", "Repository contents" and "Rate limits", and GraphQL `Repository.object` / `Blob` references (limits quoted in §5.2 are as documented by GitHub; re-check before relying on exact numbers)
- DeployAt context read for alignment: `docs/12-repository-scanning.md`, `CLAUDE.md`, the Coolify
  field names used in `src/DeployAI.Providers` (`base_directory`, `publish_directory`,
  `ports_exposes`, `dockerfile_location`, `docker_compose_location`, `build_pack`).
