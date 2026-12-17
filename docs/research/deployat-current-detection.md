# DeployAt today: how it decides where an app lives and how to build it

**Status:** research snapshot, 2026-12-08, at `e66c96d`. Read-only survey of the code. Nothing here
changes behaviour. Paths are relative to `src/` unless they start with `client/` or `docs/`.
Line numbers are for this commit.

Written to plan a redesign after repeated "wrong root" bugs. It maps every place that decides
*where* an app is and *how* to build it, where those decisions disagree, and what a redesign has
to work with. `docs/12-repository-scanning.md` describes the 2026-07 resolver work. That work
unified *config-file lookup* (appsettings, compose, .env). It did **not** unify *app discovery*
(which directory is the website or the server) or *build-context* resolution. Most of the
disagreements below are in those two areas.

---

## 1. Entry points

### 1.1 Wizard time: `GET /api/github/repos/{owner}/{repo}/deployment-plan`

`DeployAI.Api/Controllers/GitHubController.cs:168-235` calls `IRepositoryClassifier.ClassifyAsync`
with a default `RepositoryClassificationOptions` (Coolify is preferred). It projects
`DeploymentPlanPart`s to JSON. The response carries `rootDirectory`, `serviceDirectory`,
`dockerfilePath`, `outputDirectory`, commands and `framework`. It does **not** carry
`DockerUsesRepositoryRoot`, any compose path or the entry-project path, so those facts cannot
outlive the response.

`RepositoryClassifier.ClassifyAsync` (`DeployAI.Infrastructure/GitHub/RepositoryClassifier.cs:46-94`) runs these steps:

1. `WebsiteBuildProfileDiscovery.DiscoverAsync(path: "")` (`:56`).
2. `ServerBuildProfileDiscovery.DiscoverAsync(path: "")` (`:58`). It runs separately from step 1 and does not see its result.
3. `websiteRoot = website.RootDirectory` and `serverRoot = server.ServiceDirectory ?? server.RootDirectory` (`:61-62`).
4. `hasWebsite` is true when there is a framework, or when `{websiteRoot}/index.html` exists (`:64-66`, `:307-319`). `hasServer` is true when there is a framework (`:67`).
5. If both roots are the same path, the result is an "is it pages or a server?" `ClarifyingQuestion` (`:69-73`, `:132-160`). If neither is found, it is a low-confidence question (`:75-78`). If the only result is a vite/react/angular website, it is a question too (`:80-83`, `:304-305`).
6. Database detection goes through `RepositoryLayoutResolver` + `IRepositoryReader`, plus `DotnetProjectLocator` for the csproj driver package (`:330-368`).
7. `ResolvePlanKind` (`:96-127`): a Coolify website plus a Coolify server gives `CoolifyCompose` if `SingleOriginComposeShape.Supports(...)`, otherwise `CoolifyFullStack`. Any other Coolify plan gives `CoolifySingle`, and everything else gives `Default`.

At most **one** website and **one** server can come out of this. A repo with two frontends or two
APIs loses the second one without saying so.

**Website discovery.** `WebsiteBuildProfileDiscovery` is in
`DeployAI.Infrastructure/GitHub/WebsiteBuildProfileDiscovery.cs`.
- It first tries the named path (`:35-46`). Then it lists that path for `index.html` (`:48-53`).
- With a non-empty path it stops there and returns `null`. It never descends (`:55-58`).
- At the root it lists the root **again** (`:60-70`). It ranks *every* root directory with
  `WebsiteProjectDiscoverer.RankCandidates` (`WebsiteProjectDiscoverer.cs:44-54`). Scores: `client` 100,
  `web` 89, `frontend` 88, `app` 77, plus +20 if the name contains "client" and +10 if it contains
  "web" or "frontend". Ties sort alphabetically. **Nothing is excluded**: `api/`, `server/` and
  `backend/` are all candidates.
- Each candidate is probed with `DiscoverAtCandidateAsync` (`:105-149`), with nested depth 2. It
  descends only into container names (`apps`, `packages`, `projects`, `services`, `src`;
  `WebsiteProjectDiscoverer.cs:15-22`).
- The first candidate whose `package.json` or `angular.json` yields a framework wins. A root
  `index.html` is the last fallback (`:90-95`). The root is listed a fourth time to check it.
- `BuildWebsiteProfileAtPathAsync` (`:151-179`) only reads files when the listing shows a website
  signal (`WebsiteProjectDiscoverer.HasWebsiteSignals`, `:63-87`). It then calls
  `FrontendBuildDetector.Detect`.

**`FrontendBuildDetector`** (`FrontendBuildDetector.cs`):
- Framework is the first dependency match in this order: next, nuxt, @nuxt/kit, @sveltejs/kit,
  astro, @angular/core, vite, react, react-dom (`:13-24`, `:42-77`). Any `angular.json` means
  Angular.
- Output directory comes from the *first* `angular.json` project that has `outputPath`. `/browser` is
  appended for `:application` builders (`:79-133`).
- Otherwise the output directory is a hard-coded fallback by framework or folder name (`:185-208`).
  Vite and React get **`dist/{folderName}`**, but Vite actually writes `{folder}/dist`.
- Commands are always `npm install` / `npm run build` (`:32-39`, `:160-183`). Lockfiles (pnpm,
  yarn) and workspaces are ignored.

**Server discovery.** `ServerBuildProfileDiscovery` is in
`DeployAI.Infrastructure/GitHub/ServerBuildProfileDiscovery.cs`.
- It tries the named path first (`:40-51`).
- A **named** non-empty path delegates to the shared resolver (`:53-61`, `DiscoverBelowAsync`
  `:108-130`). This is the only discoverer that uses the resolver.
- The **root** case lists the root again and ranks with `ServerProjectDiscoverer.RankCandidates`
  (`ServerProjectDiscoverer.cs:29-38`).
  - It *excludes* `client`, `web`, `frontend` and `app` (`:13-19`).
  - Scores: `*.Server` +100, `*.Api` +90, `server` 80, `api` 79, `backend` 78, `src` 77, +20 if the
    name contains "server", +10 if it contains "api".
  - It descends only into `src`, `backend`, `server` and `apps` (`:21-27`), to depth 2.
- The first candidate with any framework wins (`:75-91`).
- `BuildServerProfileAtPathAsync` (`:189-249`) lists the directory. It takes the **first** file
  (in alphabetical listing order) of each kind: Dockerfile, package.json, `*.csproj`,
  requirements.txt, pyproject.toml, go.mod, Cargo.toml. It reads each one it finds, then calls
  `ServerBuildDetector.Detect`.

**`ServerBuildDetector`** (`ServerBuildDetector.cs:22-145`) applies a fixed precedence:
- **Dockerfile** comes first (`:35-65`). `DockerfileBuildAnalyzer` decides whether the build context
  is the repo root or the service directory. `ServiceDirectory` comes from the ENTRYPOINT-named
  csproj (`DockerfileBuildAnalyzer.cs:77-107`), or else the directory itself.
- **csproj** comes next (`:67-88`). If the csproj contains `ProjectReference Include=".."`, the build
  root is the **parent** directory (`CsprojBuildAnalyzer.cs:255-269`). The publish command assumes
  `{folder}/{folder}.csproj` (`CsprojBuildAnalyzer.cs:271-305`).
- **package.json** follows (`:90-104`). It is rejected as a server if
  `FrontendBuildDetector.DetectFramework` finds *any* frontend dependency, or if `start` runs ng
  serve, vite or next dev (`:184-219`).
- Then Python (`:106-118`, always `main:app`), Go and Rust.

**`DockerfileBuildAnalyzer.ResolveDockerBuildLayout`** (`DockerfileBuildAnalyzer.cs:15-51`) picks
the repo root as context in two cases:
- some `COPY`/`ADD` source contains `../`;
- some COPY source's **first path segment** equals the **whole** service directory.

Otherwise it uses the service directory. A Dockerfile in `apps/api` that does
`COPY apps/api/package.json .` has first segment `apps`, which is not `apps/api`, so the analyzer
picks the wrong context.

**`DotnetProjectLocator`** (`DotnetProjectLocator.cs:75-148`) finds a web or worker csproj in the
directory. If there is none, it parses the **first `*.sln`** with a regex, ranks projects whose
names contain server/api/web, and reads at most 12. It does **not** recognise `.slnx`: `EndsWith(".sln")`
is false for `DeployAI.slnx` itself (`:111`).

**`RepositoryLayoutResolver`** (`RepositoryLayoutResolver.cs:83-130`):
- It lists the configured directory and looks for an entry manifest (`FindEntryProjectAsync`,
  `:193-223`). The checks run in this order: `manage.py`, `go.mod`, `package.json` (by name, any
  content), then a `*.csproj` with `Sdk.Web` or `Sdk.Worker`.
- If none is found, it lists each immediate subdirectory **in alphabetical order** and takes the
  first one with an entry manifest. Depth is exactly one (`:103-119`).
- `SearchPath` is `[ProjectDirectory, BuildRoot, ""]`. When nothing is found, it is
  `[BuildRoot, every subdir, ""]` (`:124-129`, `:234-244`).
- `IsInconclusive` is true only when `DirectoriesRead` is empty (`:26`). A missing path still
  counts as read, because `ListAllContentsAsync` returns `[]` on 404 and the resolver records it
  (`GitHubService.cs:346-349`, `RepositoryLayoutResolver.cs:252-260`). So a configured directory that
  does not exist reads as "looked, found nothing", which is the absence bug the resolver was meant to
  prevent.
- The resolver does not recognise a Dockerfile, `requirements.txt`, `pyproject.toml` (without
  `manage.py`) or `Cargo.toml` as an app.

**Graph path.** This path is not used by the plan endpoint. It is used by readiness, and setup
reaches it through `GraphComposeFileGenerator`.
- `RepositoryGraphScanner.ScanAsync` (`RepositoryGraphScanner.cs:73-134`) resolves the layout at the
  **repo root**, with `configuredDirectory: null`. It then finds the nearest compose file in the
  order `docker-compose.coolify.yml`, `.coolify.yaml`, `docker-compose.yml`, `.yaml` (`:65-71`).
- It parses the file with `ComposeFileReader` and reads signals for each build context with
  `ComposeSignalsReader` (`ComposeSignalsReader.cs:49-130`).
- `ComposeGraphBuilder.Build` (`ComposeGraphBuilder.cs:41-77`) turns each service into a node via
  `BuildNodeForDirectory`. The adapter with the highest confidence claims the directory (`:156-184`).
- The adapters are registered in `DeployAI.Infrastructure/Adapters/`:
  - `AngularAdapter`: 0.95 with angular.json, 0.9 with only the dependency.
  - `ViteAdapter`: 0.95 with vite.config, 0.9 with only the dependency. Returns null for Angular or SSR packages.
  - `DotnetAdapter`: 0.95 for any csproj content.
  - `NodeExpressAdapter`: 0.8 with express/fastify/koa/nest, 0.4 with only a start script. Returns null if any frontend framework is present.
- There are **no** adapters for Next, Nuxt, SvelteKit, Astro, React-without-Vite, Python, Go or
  Rust. The classifier detects all of these.
- `ComposeGraphBuilder.NormalizeContext` (`:274-283`) states that contexts are relative to the
  compose file. It nevertheless returns them **unchanged as repo-relative**. The compose file's own
  directory is never joined in (`RepositoryGraphScanner.cs:116-125`).
- `SingleOriginGraphBuilder.Build` (`SingleOriginGraphBuilder.cs:38-55`) is the setup-time version.
  It uses `websitePart.RootDirectory` and **`serverPart.RootDirectory`** (the build root, not the
  service directory) as the two contexts.

### 1.2 Other wizard endpoints that answer the same questions again

| Endpoint | File:line | How it finds the directory |
|---|---|---|
| `build-profile?path=` | `GitHubController.cs:549-574` | Reads exactly `{path}/angular.json` and `{path}/package.json`. No resolver, no descent. Used by the settings panel's re-detect (`client/.../project-config-panel.component.ts:179-186`). |
| `server-build-profile?path=` | `GitHubController.cs:584-607` | `ServerBuildProfileDiscovery`: the resolver for a named path, ranking for root. Used by "auto-detect server folder" (`project-config-panel.component.ts:188-200`). |
| `database-requirements?path=` | `GitHubController.cs:617-676` | Compose at the **repo root only** (`:628-634`). `DotnetProjectLocator` for appsettings. Prisma at root or `{path}`. No resolver, so this is a third answer next to the classifier and the deploy path. |
| `env-schema?serverPath=&composePath=` | `GitHubController.cs:243-341` | Resolver + `FindNearest`, with a `DotnetProjectLocator.ReadProjectFileAsync` fallback (`:282-283`). |

### 1.3 Deploy time: roots are re-derived on every run

`DeploymentOrchestrator.TriggerAsync` (`DeployAI.Api/Services/DeploymentOrchestrator.cs:96`)
creates one Hangfire job per deployable target. `RunAsync` then re-parses `ConfigJson` and runs the
steps below for each target.
- **Website on Coolify** (`:451-478`):
  - `FrontendEnvironmentWiringService.WireWebsiteTargetBeforeDeployAsync`.
  - `SsrWebsiteBuildProvisioner.EnsureAsync` (`SsrWebsiteBuildProvisioner.cs:56-165`). It skips
    compose targets and frameworks that do not inline env. Otherwise it uses
    `appDirectory = ServiceDirectory ?? RootDirectory` and calls
    `ServerDockerfileProvisioner.EnsureSsrWebsiteDockerfileAsync` (`ServerDockerfileProvisioner.cs:163-284`).
  - That method **re-resolves through the resolver**. It may descend one level, but only when the
    package.json it finds there declares the configured framework (`:219-228`).
  - It writes `{appDir}/Dockerfile` and calls `ConfigureDockerfileBuildAsync(base=appDir)`. It
    persists `DockerfilePath` and `ExposedPort` (`SsrWebsiteBuildProvisioner.cs:142-163`). It does
    **not** persist `RootDirectory = appDir`.
- **Server on Coolify** (`:479-566`):
  - `EnsureServerDockerfileAsync` (`:924-947`) calls
    `ServerDockerfileProvisioner.EnsureDockerfileAsync(RootDirectory, ServiceDirectory)`
    (`ServerDockerfileProvisioner.cs:78-161`). That method resolves `ServiceDirectory` with the
    resolver, requires an entry csproj, and writes `{RootDirectory}/Dockerfile` from
    `DotnetServerDockerfile.Build`. It runs for **every** Coolify server and does not check
    `Framework` or `DockerfilePath`.
  - `RequiredConfigurationCheck.CheckAsync` (`RequiredConfigurationCheck.cs:150-153`) and
    `ObjectStorageAutoProvisioner.EnsureAsync` (`ObjectStorageAutoProvisioner.cs:110-117`) each
    resolve `ServiceDirectory ?? RootDirectory` again.
  - `RailwayDatabaseProvisioningService.EnsureFromRepoAsync` (`:638-667`; service
    `RailwayDatabaseProvisioningService.cs:163-201`) resolves it again. For a compose target it uses
    `ComposeServerDirectory`.
- **Railway docker** (`:676-684`, `:1298-1345`): `ApplyResolvedDockerBuildEnvironmentAsync` reads
  `{ServiceDirectory ?? RootDirectory}/Dockerfile`, or `DockerfilePath`. It re-runs
  `DockerfileBuildAnalyzer` through `DockerBuildEnvironmentResolver.Resolve`
  (`DeployAI.Infrastructure/GitHub/DockerBuildEnvironmentResolver.cs:5-43`). That call overwrites the
  `rootDirectory`, `dockerUsesRepositoryRoot` and `dockerfilePath` env entries.
- **Coolify config sync before every deploy** (`:703-733`) calls
  `CoolifyProvider.UpdateApplicationConfigAsync` (`DeployAI.Providers/Coolify/CoolifyProvider.Management.cs:17-133`).
  - `base_directory` is `/` for compose, otherwise `RootDirectory` if it is non-empty (`:70-77`).
  - `docker_compose_location`, `publish_directory`, `dockerfile_location`, the commands and
    `build_pack` come from `ResolveBuildPack` (`CoolifyApiSupport.cs:219-261`): compose, then
    Dockerfile (`DockerfilePath` or framework `docker`), then static, then nixpacks.
- **Vercel** (`FrontendEnvironmentWiringService.cs:1383-1600`) writes `vercel.json` at
  `{RootDirectory}/vercel.json`, or tries `vercel.json` then `client/vercel.json`
  (`VercelJsonRewrites.cs:19-37`). It writes on **`project.DefaultBranch`**, not the branch being
  deployed (`:1397`, `:1465`, `:1542`).
- **Coolify app creation** (`DeployAI.Api/Controllers/CoolifyManagementController.cs:110-177`): for
  framework `dotnet` with no Dockerfile and no compose, it generates the Dockerfile and creates the
  app with `base_directory = RootDirectory`, `dockerfile_location=/Dockerfile` and port 8080. Those
  values are **not** written back to the target config (see §3, D9).

---

## 2. Every notion of "root"

| Notion | Computed in | Stored as (`DeployTargetConfig`) | Consumed by | Sent to Coolify as |
|---|---|---|---|---|
| Repo root | implicit `""` everywhere | none | `SearchPath` tail (`RepositoryLayoutResolver.cs:241`) | `base_directory="/"` for compose (`CoolifyProvider.Management.cs:70-73`) |
| **Website root** (app dir) | `FrontendBuildDetector.Detect` (`FrontendBuildDetector.cs:26-40`) through `WebsiteBuildProfileDiscovery` | `RootDirectory` (`DeployTargetConfig.cs:14-15`, `FromProfile` `:190-199`) | SSR provisioner, Vercel `vercel.json` path, readiness `clientPrefix` (`SingleOriginComposeReadinessEvaluator.cs:37,111`), graph `web` context (`SingleOriginGraphBuilder.cs:42`), FixBuild working directory (`FixBuildCommandResolver.cs:24-30`) | `base_directory` (`CoolifyProvider.Management.cs:74-77`) |
| **Server build root** (Docker context) | `CsprojBuildAnalyzer.ResolveBuildRootDirectory` (parent dir), or the Dockerfile layout (`ServerBuildDetector.cs:37-43,72-75`) | `RootDirectory` | `ServerDockerfileProvisioner` (Dockerfile written at `{RootDirectory}/Dockerfile`, `:127`), `SingleOriginGraphBuilder` api context, compose `ComposeServerRootDirectory` | `base_directory` |
| **Service / project directory** (where the csproj, appsettings and Program.cs are) | `ServerBuildDetector` (`normalizedRoot`, or the ENTRYPOINT csproj dir `:53-54`); re-derived as `RepositoryLayout.ProjectDirectory` | `ServiceDirectory` (`:45-46`); for compose, `ComposeServerDirectory` (`:96-97`) | Resolver seed for env, storage, required config and DB scans; Railway docker resolver; FixBuild | not sent to Coolify (Railway env `serviceDirectory`, `ToEnvironmentEntries` `:222`) |
| `RepositoryLayout.BuildRoot` | resolver's `configuredDirectory` (`RepositoryLayoutResolver.cs:91`) | not stored | search path only | none |
| `RepositoryLayout.ProjectDirectory` | the directory holding the entry manifest (`:97-118`) | not stored (re-derived on each call) | `ServerDockerfileProvisioner` (csproj path), SSR provisioner (`appDir`), `ServerBuildProfileDiscovery.DiscoverBelowAsync` | indirectly, as the SSR `base_directory` |
| Build context (graph) | `ComposeGraphBuilder.NormalizeContext(service.BuildContext)` | `ServiceSource.BuildContext` (in memory) | `ComposeGenerator`, readiness | inside the generated compose file |
| Compose server source dir | wizard: `server.serviceDirectory ?? rootDirectory` (`client/src/app/project/project-wizard.component.ts:700`) | `ComposeServerDirectory` | `RailwayDatabaseProvisioningService.cs:169-170` | none |
| Compose server build root | wizard: `server.rootDirectory` (`project-wizard.component.ts:701`) | `ComposeServerRootDirectory` (`:106-107`) | compose readiness / generation | none |
| Output / publish dir | `FrontendBuildDetector` (angular.json, else hard-coded); `ViteAdapter.ReadOutputDirectory` (vite.config `outDir`, else `dist`); `VercelApiSupport.ResolveAngularOutputDirectory` (`DeployAI.Providers/Vercel/VercelApiSupport.cs:47-56`) | `OutputDirectory` | Coolify static/nixpacks, Vercel, SSR Dockerfile | `publish_directory` (`CoolifyProvider.Management.cs:98-101`) |
| .NET publish output | `CsprojBuildAnalyzer` `-o out` / `dotnet out/X.dll`; generated Dockerfiles use `/app` | `BuildCommand`/`StartCommand` | Nixpacks/Railway only | `build_command`/`start_command` |
| Dockerfile location | `ServerBuildDetector` (only when the context is the repo root: `{svc}/Dockerfile`), `DockerfileBuildAnalyzer.BuildDockerfilePath`, provisioners (`"/Dockerfile"` relative to base), compose `dockerfile:` (`ComposeGraphBuilder.cs:111-124`) | `DockerfilePath` (`:36-37`) | `ResolveBuildPack`, Railway `RAILWAY_DOCKERFILE_PATH`, FixBuild | `dockerfile_location` (`CoolifyProvider.Management.cs:118-121`) |
| `DockerUsesRepositoryRoot` | `ServerBuildDetector.cs:64` | `DockerUsesRepositoryRoot` (`:121-122`), but **always false from the plan** (`ProjectsController.cs:663-672` never sets it, and the plan JSON omits it) | Railway settings (`RailwayProvider.Settings.cs:119`) | none |
| Compose file location | wizard constant `docker-compose.coolify.yml` (`project-wizard.component.ts:1373`), `ComposeGenerator.ComposeFileName` | `ComposeFileLocation` (`:61-62`) | config sync, SSR skip, DB scan | `docker_compose_location` (`:89`) |
| Compose file *found* | `RepositoryGraphScanner` nearest along the search path; env-schema `FindNearest` | not stored (`RepositoryGraphScan.ComposePath`, in memory) | readiness (`DeploymentReadinessService.cs:212`, override `null`) | none |
| Entry project path | resolver `EntryProjectPath`; `DotnetProjectLocator.LocatedDotnetProject.Path`; `RepositorySignals.ProjectFilePath` | not stored | Dockerfile generation | none |
| FixBuild working directory | `FixBuildCommandResolver.Resolve` (`:32-35`), then corrected on disk by `FixBuildPlanRefiner` | none | `FixBuildSession.RunBuildAsync` | none |

`ExposedPort` (`DeployTargetConfig.cs:43`) has no `[JsonPropertyName]`, so it is stored as
`"ExposedPort"`. Every other key is camelCase.

---

## 3. Questions answered independently, and where the answers disagree

Each row below is a pair of code paths that answer the same question independently and can
disagree. "Verified" means the disagreement follows directly from the cited lines. "Inferred"
means it needs a live check.

**Where is the server?**

| # | Code paths | Disagreement scenario | Status |
|---|---|---|---|
| D1 | Server discovery (ranking + `ServerBuildDetector` precedence) vs `RepositoryLayoutResolver` (`package.json` wins by name) vs `DotnetProjectLocator` (SDK + `.sln`) | `.NET` repo with a root `package.json` for husky/commitlint plus `MyApp.sln` and `src/MyApp.Api/`. At the root, discovery reads `package.json` → **node server at repo root**, start `npm start` (`ServerBuildDetector.cs:90-104`), and never descends. The locator, if asked, would find `src/MyApp.Api` via the sln. | Verified |
| D2 | Server discovery root probe vs ranking | Root `Dockerfile` (e.g. the frontend's nginx image, or a leftover) plus `server/` .NET. Root profile = `docker` (`ServerBuildProfileDiscovery.cs:40-51` returns before ranking), so `server/` is never considered. | Verified |
| D3 | Server vs website container lists | `apps/web` (Next) + `services/api` (Express). Website containers include `services`; server containers do not (`ServerProjectDiscoverer.cs:21-27`). The server is not found → website-only plan with no question. `packages/api` is the same. | Verified |
| D4 | Turbo/Nx workspace root | Root `package.json` with `workspaces` and scripts `{build:"turbo build", dev:"turbo dev"}`. Server = **repo root, node, start `npm run dev`** (`ServerBuildDetector.cs:231-238`). Website = `apps/web`. The roots differ, so no question is asked and the plan is confidently wrong. The resolver also nominates the root as `ProjectDirectory` for every config scan. | Verified |
| D5 | `ServerBuildDetector.IsFrontendSpaPackageJson` vs `NodeExpressAdapter` | Express server that depends on `react` (SSR emails, react-pdf). The classifier says not a server (`:184-192`). The graph adapter also returns null when any frontend framework is present, but its list differs (no react, has vite). An Express + `vite` dev-server app is rejected by both. Express + `react` is rejected by the classifier and claimed (0.8) by the graph. | Verified |
| D6 | First-csproj (`ServerBuildProfileDiscovery.cs:211`) vs SDK-based (resolver, locator, `ComposeSignalsReader.ResolveCsprojAsync`) | A directory holding `App.Tests.csproj` and `App.csproj` (tests beside the app). Discovery takes `App.Tests.csproj` (alphabetical) and builds the publish command from the folder name. The resolver takes the Web SDK one. | Verified |
| D7 | `CsprojBuildAnalyzer` vs real references | The API references `../../shared/Lib/Lib.csproj`. The build root is still only the parent (`CsprojBuildAnalyzer.cs:259-269`). The generated Dockerfile `COPY . .` misses `shared/`. A folder `Api/` holding `Company.Api.csproj` gets publish command `dotnet publish Api/Api.csproj` (`:287`), which is wrong. | Verified |

**What is the build context?**

| # | Code paths | Disagreement scenario | Status |
|---|---|---|---|
| D8 | `DockerfileBuildAnalyzer.ResolveEntryProjectDirectory` vs everything that treats `ServiceDirectory` as repo-relative | `backend/Dockerfile` with context `backend` and `COPY src/Api/Api.csproj src/Api/` plus `ENTRYPOINT dotnet Api.dll`. The result is `"src/Api"`, which is **context-relative**, but it is stored as the repo-relative `ServiceDirectory` (`ServerBuildDetector.cs:53-54`). Env, storage, DB and required-config scans then resolve `src/Api` at the repo root and find nothing, or the wrong thing. It is correct only when the context is the repo root (Mirqab). | Verified |
| D9 | Coolify creation vs per-deploy config sync | A `.NET` server with no Dockerfile. Creation generates one and creates the app with the Dockerfile build pack (`CoolifyManagementController.cs:126-150`). The persisted target keeps `Framework="dotnet"` and `DockerfilePath=null` (`ProjectsController.cs:663-672`; the wizard never copies back the provisioned location, `project-wizard.component.ts:846-874`). Before each deploy `ResolveBuildPack` sees no Dockerfile and not `docker`, so it **sends `nixpacks`** (`CoolifyApiSupport.cs:219-261`) plus the `dotnet publish … -o out` build command. That reverses the decision made at creation. | Confirmed in code: the deploy-time step regenerated the Dockerfile but never recorded it, so the sync sent nixpacks. Fixed by plan item 0.6 (the step now records `buildContextDirectory`, `DockerfilePath`, port); live check pending |
| D10 | `ServerDockerfileProvisioner` at deploy vs a repo's own Dockerfile | `framework: docker` .NET server whose own `api/Dockerfile` sits next to a Web csproj. `RootDirectory=api`. The orchestrator calls `EnsureDockerfileAsync` with no framework guard (`DeploymentOrchestrator.cs:479-500`). The resolver finds the csproj, and the provisioner **overwrites `api/Dockerfile`** with the generated one and commits "Update Dockerfile…" (`ServerDockerfileProvisioner.cs:122-154`). For the Mirqab shape (`RootDirectory=""`, root Dockerfile) it would overwrite the root `Dockerfile`. Creation guards on `dotnet && no DockerfilePath`; deploy does not. | Verified; fixed by plan item 0.1 (`8cda7e0`): a Dockerfile without DeployAt's marker is the user's and is never rewritten. Its `EXPOSE` port is not pushed on the server deploy path |
| D11 | SSR provisioner `base_directory` vs config sync | The website target is configured at `apps`, and the Next app is at `apps/web`. The SSR provisioner sets `base_directory=/apps/web` and persists `DockerfilePath` but not `RootDirectory` (`SsrWebsiteBuildProvisioner.cs:131-163`). The config sync a few lines later sends `base_directory=/apps` (`CoolifyProvider.Management.cs:74-77`), and `/apps/Dockerfile` does not exist. Worse through the job runner: `DetachDeployTargetChanges` restored job-start values, so the sync also sent `nixpacks`. | Verified; fixed by plan item 0.6 (`buildContextDirectory`) |
| D12 | `DockerfileBuildAnalyzer` heuristic vs real context | `apps/api/Dockerfile` with `COPY apps/api/package.json ./`. The first segment `apps` is not `apps/api`, so context = `apps/api` (`DockerfileBuildAnalyzer.cs:43-50`) and the build fails on a missing path. | Verified |
| D13 | `ComposeGraphBuilder.NormalizeContext` vs compose semantics | The compose file is found at `backend/docker-compose.yml` (search path) with `build: .`. The context becomes `""` (repo root), not `backend` (`RepositoryGraphScanner.cs:116-125`). `deploy/docker-compose.yml` with `build: ../server` gives the context `../server`, which is an unreadable directory. | Verified |
| D14 | `SingleOriginGraphBuilder` (uses `serverPart.RootDirectory`) vs `ServerDockerfileProvisioner` (resolves `ServiceDirectory`) | YemenHub shape: `backend/src` holds only project directories and no `.sln`. The graph reads `backend/src` (`SingleOriginGraphBuilder.cs:43-44,60-62`). `ComposeSignalsReader` lists no files there, marks it unreadable (`ComposeSignalsReader.cs:75-79`), and `GraphComposeFileGenerator` **refuses setup** (`GraphComposeFileGenerator.cs:76-82`). The same repo deploys fine as a CoolifyFullStack server. With `.slnx` instead of `.sln` the same refusal happens. | Verified |

**Which compose file?**

| # | Code paths | Disagreement scenario | Status |
|---|---|---|---|
| D15 | Readiness (`RepositoryGraphScanner`, override `null`) vs the Coolify app (`docker-compose.coolify.yml` hard-coded in the wizard) vs env-schema `FindNearest` | A repo with only `docker-compose.yml` (dev stack). Readiness judges that file (`DeploymentReadinessService.cs:212-213`). Coolify is pointed at `docker-compose.coolify.yml`, which does not exist until setup writes it. If `client/docker-compose.yml` exists and the resolver nominated `client` as `ProjectDirectory`, the scanner prefers that file over the root one. | Verified |
| D16 | DB detection: classifier (resolver + csproj driver, `RepositoryClassifier.cs:360-367`) vs deploy (`RailwayDatabaseProvisioningService.cs:190-200`, **no project files**) vs `/database-requirements` (root compose only, `GitHubController.cs:628-634`) | TicketHub: an empty connection string plus Npgsql in the csproj. The plan offers Postgres, but the deploy-time `EnsureFromRepoAsync` detects none. A compose file under `backend/` is seen by the classifier and missed by the endpoint. | Verified |

**What is the output directory?**

| # | Code paths | Disagreement scenario | Status |
|---|---|---|---|
| D17 | Output directory: three answers | A Vite app at `web/` gets `dist/web` from the classifier (`FrontendBuildDetector.cs:204-207`), `dist` from `ViteAdapter` (`ViteAdapter.cs:79`), and Vercel's own fallback on a missing value (`VercelApiSupport.cs:47-56`). Coolify `publish_directory=/dist/web` is wrong. An Angular workspace whose first `angular.json` project is a library takes the library's `outputPath` (`FrontendBuildDetector.cs:94-124`). | Verified |

**What else is re-derived?**

| # | Code paths | Disagreement scenario | Status |
|---|---|---|---|
| D18 | Website ranking has no exclusions | A NestJS API at `api/` with `vite` in devDependencies (vitest setups). Website discovery ranks every root directory and accepts `api` as a "vite" website (`WebsiteBuildProfileDiscovery.cs:67-88`) whenever no better-named directory has a frontend. | Verified |
| D19 | Settings panel vs the stored config | "Change how this deploys" (the settings panel) rebuilds `ConfigJson` from scratch with only root, role, service, output, commands, framework and Dockerfile (`project-config-panel.component.ts:371-404`). `ApplyTargetUpdates` replaces the JSON wholesale (`ProjectsController.cs:466-470`). Saving drops `composeFileLocation`, `composeServer*`, `customDomain`, `domainServiceName`, `ExposedPort` and `dockerUsesRepositoryRoot`, so a compose app reverts to a plain website target. `onFolderSelected` sets `rootDirectory = serviceDirectory = path` for every target with that **provider name** (`:167-177`). On CoolifyFullStack that is both the website and the server, and it collapses the build-root/service split. | Closed by plan item 0.2: the page sends only changed fields with the target's id, the server merges through `DeployTargetConfig.MergeUpdate`, and a folder pick moves one target. Keys `DeployTargetConfig` does not model (`coolifyGitBranch`, `coolifyBuildPack`) were still dropped by any round-trip writer until plan item 1.6 kept them in `AdditionalProperties`. |
| D20 | FixBuild vs everything else | `FixBuildCommandResolver` treats any `role=website` as Vercel/npm. Any other role runs `dotnet build`, including a Node or Python server (`FixBuildCommandResolver.cs:21-44`). It infers the csproj as `{dir}/{leaf}.csproj` (`:124-129`), which is yet another rule. Only `FixBuildPlanRefiner` checks the disk. | Verified |

### Example layouts

Each layout produces a wrong or inconsistent answer today.

```
A  husky-dotnet/                 D1: server = "" (node). DB/env scans resolve "" → package.json
   package.json  (husky only)        is the entry → appsettings searched at root, not src/Api
   MyApp.sln
   src/MyApp.Api/MyApp.Api.csproj (Sdk.Web)
   client/ (Angular)

B  turbo/                        D4 + D3: server = "" node "npm run dev"; with services/ instead
   package.json (workspaces)         of apps/api the API is not found at all
   apps/web (next)  apps/api (express) | services/api (express)

C  root-dockerfile/              D2: server = root Dockerfile (framework docker), server/ ignored
   Dockerfile  (nginx for client/)
   client/  server/Api.csproj

D  nested-compose/               D13 + D15: graph contexts read at repo root, readiness judges
   backend/docker-compose.yml       this file while Coolify is told docker-compose.coolify.yml
     services.api.build: .

E  yemenhub/                     D14: graph setup refuses ("could not read backend/src");
   apps/web (next)                  D17 n/a; D11 if the website is configured at "apps"
   backend/src/{Api,Modules,Persistence}/ (no .sln, or .slnx)

F  docker-in-subdir/             D8 + D10: ServiceDirectory = "src/Api" (context-relative);
   backend/Dockerfile (COPY src/Api/Api.csproj …; ENTRYPOINT dotnet Api.dll)
   backend/src/Api/Api.csproj        the deploy may overwrite backend/Dockerfile
```

---

## 4. Search limits, GitHub cost and caching

| Scanner | Depth | Ranked names | Excluded |
|---|---|---|---|
| `WebsiteBuildProfileDiscovery` (root) | root + candidate + 2 nested levels, only under `apps/packages/projects/services/src` | client 100, web 89, frontend 88, app 77; +20 "client", +10 "web"/"frontend"; then alphabetical | none |
| `WebsiteBuildProfileDiscovery` (named path) | that directory only | none | none |
| `ServerBuildProfileDiscovery` (root) | root + candidate + 2 nested levels, only under `src/backend/server/apps` | `*.Server` 100, `*.Api` 90, server 80, api 79, backend 78, src 77; +20 "server", +10 "api" | client, web, frontend, app |
| `ServerBuildProfileDiscovery` (named path) | the resolver: the directory + 1 | none | none |
| `RepositoryLayoutResolver` | configured directory + 1 level, alphabetical, first hit wins | none (by evidence: manage.py > go.mod > package.json > Web/Worker csproj) | none |
| `DotnetProjectLocator` | the directory + projects listed in the first `.sln`, at most 12 read | names containing server/api/web first | `.slnx` ignored |
| `ComposeSignalsReader` | exactly each compose context | none | none |
| `IRepositoryReader.FindAsync` | each `SearchPath` entry, nearest first | none | none |

**API calls.** Everything goes through the **contents API**, one request per directory listing or
file (`GitHubService.cs:296-406`). The git trees API is used only to *write* commits
(`CommitFilesAsync`, `:538`). There is no `?recursive=1` tree fetch. A missing file still costs a
404 round trip. Directory listings are not paginated, and GitHub caps a contents listing at 1000
entries.

**Caching.** There is **none**. `GitHubService` is a typed `HttpClient` with no `IMemoryCache`,
ETag or conditional requests (`DeployAI.Infrastructure/DependencyInjection.cs:33`). Within one plan
request the repo root is listed at least five times: three in website discovery
(`WebsiteBuildProfileDiscovery.cs:35,48,60`, a fourth at `:90` on the fallback) and two in server
discovery (`ServerBuildProfileDiscovery.cs:40,63`).

**Cost of one `deployment-plan` call** on the shape `client/` (Angular) + `backend/src/App.Api` (+
siblings), traced by hand:
- website: 6 requests (root ×3, `client` list, angular.json, package.json);
- server: 8 requests (root ×2, backend ×2, backend/src ×2, App.Api list, csproj);
- database: about 11 requests (resolver list + csproj, compose.yml/yaml × 2 paths, appsettings,
  prisma × 2, locator list + csproj).

That is **about 25 sequential requests**, none in parallel. Deploy time is similar. One Coolify
server deploy re-resolves the same layout four times: Dockerfile, required config, storage and DB.
Each step costs a resolver listing plus up to about four `FindAsync` walks of up to three paths. The
total is roughly 30–40 requests per server deploy.

**Rate limits and errors.**
- 429 maps to `github_rate_limited`.
- GitHub's *primary* rate limit answers **403**, which maps to `github_access_denied`, "check that
  your account has access" (`GitHubService.cs:737-777`). So a throttled scan is reported as a
  permissions problem.
- The resolver swallows listing exceptions as "not read" (`RepositoryLayoutResolver.cs:262-267`).
- The website and server discoverers do not catch anything, so one failure fails the whole plan
  endpoint.

---

## 5. Persisted vs re-computed, and whether corrections stick

**Persisted** in `DeployTarget.ConfigJson`, written at `POST /api/projects/from-plan` →
`BuildConfigFromPlanPart` (`ProjectsController.cs:636-676`):
- `RootDirectory`, `ServiceDirectory`, `OutputDirectory`, the commands, `Framework`, `DockerfilePath`;
- for compose: `ComposeFileLocation`, `DomainServiceName`, `CustomDomain`, `ComposeServerDirectory`,
  `ComposeServerRootDirectory`, `ComposeServerFramework`.

The plan kind is **not** persisted. `Project` has no such column (`DeployAI.Data/Entities/Project.cs`),
so later readers re-infer the shape from the target fields (`IsComposeTarget`, role). Later writers
to the config:
- the SSR provisioner (`DockerfilePath`, `ExposedPort`);
- Railway DB linking (`RailwayDatabaseProvisioningService.cs:279-287,599-607`);
- the settings panel (a merge since plan item 0.2; a wholesale replace before it, see D19).

**Re-computed on every deploy**, never stored:
- the resolved `ProjectDirectory` and entry csproj;
- the generated server Dockerfile, rewritten from the current tree;
- the SSR website directory, Dockerfile and base directory;
- the Railway docker context and Dockerfile path (env entries overwritten by
  `DockerBuildEnvironmentResolver`);
- the Coolify build pack, which the config sync derives again from `Framework`, `DockerfilePath` and
  `OutputDirectory`;
- DB, storage and required-configuration inputs.

**Do user corrections stick?**
- The deploy never calls the classifier again. A stored `RootDirectory` / `ServiceDirectory` is the
  seed for every deploy-time scan, so the *seed* is respected.
- The resolver may still descend one level below it (server side, always). The SSR provisioner may
  descend too, but only when the framework matches.
- The Dockerfile at `{RootDirectory}/Dockerfile` is regenerated on every deploy whatever the user
  put there (D10).
- The base directory the SSR provisioner chose is undone by the config sync (D11).
- ~~The settings panel itself loses fields on save (D19).~~ Closed by plan item 0.2.
- There is no field that means "the user pinned this; do not re-derive". Every value is equally
  overwritable.

---

## 6. Test coverage

Fixtures are **Moq `IGitHubService` fakes** wired per directory and per file. There are 21 files
using `Mock<IGitHubService>`. Typical helpers are `SetupRootContents`, `SetupDirectoryContents`,
`SetupDirectorySubdirectories` and `SetupFile` (`DeployAI.Tests/GitHub/RepositoryClassifierTests.cs:401-460`).
There is no on-disk fixture repo and no recorded tree. Pure analyzers are tested on strings.

| Test class | Facts | Shapes covered |
|---|---|---|
| `GitHub/RepositoryClassifierTests` | 16 | static site; .NET server at root; monorepo (single-origin compose vs legacy split); DeployAI layout (`client/` + `src/DeployAI.Api` with sibling refs); yemenConnect (`apps/web` Next + `backend/src/YemenHub.Api`); Node server + Postgres via appsettings; empty repo; ambiguous React; compose beside the backend; Docker server |
| `GitHub/TicketHubClassificationTests` | 3 | Angular `client/` + root `.sln` + API beside libraries; driver-package DB detection |
| `GitHub/MirqabClassificationTests` | – | Angular `client/` + `src/` solution with the API beside 5 libraries + compose with Postgres |
| `Services/RepositoryLayoutResolverTests` | 8 | one level down with library-first ordering; nearest-first; stays put; refuses a library; blind vs empty; Node app; `FindAll` |
| `GitHub/ServerBuildProfileDiscoveryTests` | 4 | named directory descent; stays put; nothing below; root picks the backend over `client/` |
| `GitHub/ServerProjectDiscovererTests` / `WebsiteProjectDiscovererTests` | 6 / 2 | ranking only |
| `GitHub/ServerBuildDetectorTests` | 12 | Dockerfile (root vs service context, ENTRYPOINT resolution), csproj (+ sibling refs), node, python, go, rust, Angular rejected |
| `GitHub/DockerfileBuildAnalyzerTests` / `CsprojBuildAnalyzerTests` / `FrontendBuildDetectorTests` / `DotnetProjectLocatorTests` | 9 / 5 / 6 / 5 | string-level rules; `.sln` only |
| `Graph/RepositoryGraphScannerTests` | 7 | coolify-vs-dev compose preference; none; blind; parse failure; unreadable contexts; reads only named contexts. All compose files are at the root |
| `Graph/ComposeGraphBuilderTests` / `ComposeSignalsReaderTests` | 14 / 9 | per-service nodes, DB/cache images, worker inference, adapter ranking, compose `dockerfile:`, context normalisation (`./x` → `x`), via-solution project path |
| `Graph/EnvScanLayoutTests` | 4 | env scan one level below the server path |
| `Adapters/FrameworkAdapterDetectionTests`, `ViteAdapterTests` | 11 / – | adapter claims and confidence |
| `Services/ServerDockerfileProvisionerTests` / `SsrWebsiteBuildProvisionerTests` | 11 / 9 | entry one level down; no entry; idempotency; SSR descent only on framework match; compose targets left alone |
| `Services/FixBuildCommandResolverTests` / `FixBuildPlanRefinerTests` / `ProcessBuildRunnerTests` | 5 / 2 / 1 | command inference; on-disk correction; one runner fact |

**Not covered:**
- `WebsiteBuildProfileDiscovery` on its own (only through the classifier);
- the four HTTP endpoints (no integration test references `deployment-plan`, `build-profile` or
  `server-build-profile`);
- root `package.json` in a .NET or workspace repo (D1, D4);
- a root Dockerfile beside a server directory (D2);
- `services/` or `packages/` servers (D3);
- a compose file outside the root (D13), and a Dockerfile in a subdirectory with a context-relative
  ENTRYPOINT csproj (D8);
- `.slnx` and pnpm/yarn workspaces;
- the config sync after Dockerfile generation at creation (D9);
- a user Dockerfile being overwritten at deploy (D10);
- the SSR base directory vs the config sync (D11);
- the settings panel round-trip (D19);
- a missing configured directory (resolver returns conclusive-empty).

---

## 7. Existing build-running capability: could it run a preflight?

- **`ProcessBuildRunner`** (`DeployAI.Api/Services/ProcessBuildRunner.cs`):
  - It runs `/bin/bash -c` or `cmd.exe /c` in a working directory (`:98-140`), with a timeout and a
    process-tree kill (`:150-180`).
  - Output is capped by `maxOutputChars`.
  - The environment is scrubbed to an allow-list (PATH, HOME, …), with shared npm, yarn, pnpm and
    NuGet caches under `$TMP/deployai-build-cache` (`:195-240`).
  - There is **no container or sandbox**: it runs on the API host.
- **`FixBuildWorkspaceService`** (`FixBuildWorkspaceService.cs:90-128`):
  - It downloads the **zipball** at a ref (`GitHubService.DownloadRepositoryZipballAsync`, `:647`),
    so no git clone and no credentials on disk. It extracts to `$TMP/deployai-fix-{guid}` and
    deletes on dispose.
  - `RunBuildAsync` (`:409-479`) applies patches, resolves a plan (`FixBuildPlanResolver` →
    `FixBuildCommandResolver` → `FixBuildPlanRefiner`), and skips the install when the manifest hash
    is unchanged.
  - Options (`DeployAI.Infrastructure/Options/FixBuildOptions.cs`): `AllowAgentBuildCommands=true`,
    `VerifyOnSubmitLocally=false`, `TimeoutMinutes=10`, `MaxOutputChars=32000`.
- **The host toolchain** is the API image `src/Dockerfile:31-50`: `dotnet/sdk:8.0` + Node 20.
  - It cannot build net9 or net10 projects, and it has no Python, Go or Rust.
  - There is **no Docker daemon**, so it cannot run `docker build` and cannot prove a Dockerfile or
    build context. That is the exact thing the root bugs break.

**As a preflight.** The zipball + extract step is reusable as is, and a local copy unlocks
something better than building. Once extracted, the tree is on disk, so discovery could run against
the **real filesystem** in one download instead of 25–40 contents calls. `FixBuildPlanRefiner`
already corrects roots this way (`FixBuildPlanRefiner.cs:12-60`).

A real "does it build with these roots" check needs:
1. **A Docker-capable builder.** This could be a BuildKit sidecar, or Coolify's own build server
   triggered as a throwaway build. It is the only way to test `base_directory` +
   `dockerfile_location` + `COPY` paths.
2. **Pinned SDK images per framework**, instead of the host toolchain.
3. **A Hangfire job**, not a request, because a timeout of minutes is realistic.
4. **The command resolver generalised beyond `dotnet build`/npm** (D20).

A cheap middle step needs no Docker. It is a **static** preflight over the extracted tree: check
that every `COPY` source in the chosen Dockerfile exists relative to the chosen context, that the
publish csproj exists, and that the output directory is plausible. That would have caught D7, D8,
D11 and D12.

---

## 8. Data model

```mermaid
classDiagram
    class DeploymentPlan {
      +IReadOnlyList~DeploymentPlanPart~ Parts
      +string Confidence
      +string PlainSummary
      +ClarifyingQuestion? ClarifyingQuestion
      +DeploymentPlanKind PlanKind
    }
    class DeploymentPlanPart {
      +string Role
      +string ProviderName
      +string? RootDirectory
      +string? ServiceDirectory
      +string? BuildCommand
      +string? InstallCommand
      +string? StartCommand
      +string? OutputDirectory
      +string? Framework
      +string? DockerfilePath
      +string? DatabaseEngine
    }
    class ClarifyingQuestion { +string Prompt; +Options }
    class ClarifyingQuestionOption { +Id; +Label; +Description; +ResolvesToParts }
    class DeploymentPlanKind { <<enum>> Default; CoolifyFullStack; CoolifyCompose; CoolifySingle }
    class FrontendBuildProfile { +RootDirectory; +BuildCommand; +InstallCommand; +OutputDirectory; +Framework }
    class ServerBuildProfile { +RootDirectory; +BuildCommand; +InstallCommand; +StartCommand; +Framework; +DockerfilePath; +ServiceDirectory; +DockerUsesRepositoryRoot }
    class DatabaseRequirementProfile { +RequiresPostgres; +RequiresRedis; +ConnectionStringKeys; +PostgresDatabaseName; +IsInconclusive }
    class RepositoryLayout { +BuildRoot; +ProjectDirectory; +EntryProjectPath; +SearchPath; +DirectoriesRead; +IsInconclusive }
    class DeployTargetConfig {
      +RootDirectory; +Role; +OutputDirectory; +BuildCommand; +InstallCommand
      +Framework; +StartCommand; +DockerfilePath; +ExposedPort; +ServiceDirectory
      +ComposeFileLocation; +DomainServiceName; +CustomDomain
      +ComposeServerDirectory; +ComposeServerRootDirectory; +ComposeServerFramework
      +DockerUsesRepositoryRoot; +DatabaseEngine; +RailwayProjectId; +LinkedServiceName
      +IsComposeTarget(); +IsDeployableTarget(); +FromProfile(); +FromServerProfile(); +ToEnvironmentEntries()
    }
    class DeployTarget { <<entity>> +ProviderName; +ProviderProjectId; +ConfigJson }
    class DeploymentGraph { +Services; +Edges; +Ingress }
    class ServiceNode { +Id; +Capabilities; +Source; +Framework; +Ports; +HealthPath; +Volumes; +Command }
    class ServiceSource { +BuildContext; +Dockerfile; +PrebuiltImage }
    class DockerfileSpec { +Content; +ExistingPath; +ExposedPort }
    class ServiceEdge { <<abstract>> +FromServiceId; +ToServiceId }
    class IngressRule { +ServiceId; +Domain; +PathPrefix; +Tls }
    class RepositorySignals { +Directory; +PackageJson; +AngularJson; +CsprojContent; +HasDockerfile; +DockerfileContent; +ViteConfig; +ProjectFilePath; ... }
    class IFrameworkAdapter { <<interface>> +Id; +Detect(signals); +CreateServiceNode() }

    DeploymentPlan "1" *-- "*" DeploymentPlanPart
    DeploymentPlan --> ClarifyingQuestion
    ClarifyingQuestion *-- ClarifyingQuestionOption
    ClarifyingQuestionOption --> DeploymentPlanPart
    DeploymentPlan --> DeploymentPlanKind
    FrontendBuildProfile ..> DeploymentPlanPart : ToWebsitePart
    ServerBuildProfile ..> DeploymentPlanPart : ToServerPart
    DeploymentPlanPart ..> DeployTargetConfig : BuildConfigFromPlanPart
    DeployTarget --> DeployTargetConfig : ConfigJson (parsed)
    DeploymentGraph *-- ServiceNode
    DeploymentGraph *-- ServiceEdge
    DeploymentGraph *-- IngressRule
    ServiceNode *-- ServiceSource
    ServiceSource *-- DockerfileSpec
    IFrameworkAdapter ..> RepositorySignals : reads
    IFrameworkAdapter ..> ServiceNode : creates
```

There are two parallel models with no conversion between them. `DeploymentPlan` → `DeployTargetConfig`
is the shipping path. `DeploymentGraph` is used only for compose readiness and compose generation.
Neither carries `RepositoryLayout`, which is recomputed by every caller.

```mermaid
sequenceDiagram
    participant UI as Wizard (Angular)
    participant C as GitHubController
    participant RC as RepositoryClassifier
    participant W as WebsiteBuildProfileDiscovery
    participant S as ServerBuildProfileDiscovery
    participant L as RepositoryLayoutResolver/Reader
    participant P as DotnetProjectLocator
    participant GH as GitHub contents API
    UI->>C: GET deployment-plan?ref
    C->>RC: ClassifyAsync(token, owner, repo, ref)
    RC->>W: DiscoverAsync("")
    W->>GH: list "" (x3), rank all dirs
    loop ranked candidates (+2 nested under apps/packages/projects/services/src)
        W->>GH: list dir, get angular.json, package.json
    end
    W-->>RC: FrontendBuildProfile (first framework)
    RC->>S: DiscoverAsync("")
    S->>GH: list "" (x2), rank dirs minus client/web/frontend/app
    loop ranked candidates (+2 nested under src/backend/server/apps)
        S->>GH: list dir, get Dockerfile/package.json/first csproj/...
    end
    S-->>RC: ServerBuildProfile (Root, Service, Dockerfile)
    alt same root
        RC-->>C: low-confidence plan + ClarifyingQuestion
    else
        RC->>L: ResolveAsync(serverRoot)
        L->>GH: list dir (+1 level), read csproj SDK
        RC->>L: FindAsync compose.yml/.yaml, appsettings, prisma (nearest-first)
        L->>GH: get file per search-path entry
        RC->>P: LocateAsync(serverRoot)
        P->>GH: list, read csproj / .sln
        RC-->>C: DeploymentPlan(parts, planKind)
    end
    C-->>UI: parts (no DockerUsesRepositoryRoot, no compose path)
    UI->>UI: user may edit; POST /api/credentials/coolify/projects (generates .NET Dockerfile)
    UI->>C: POST /api/projects/from-plan → DeployTargetConfig per part
```

---

## Summary for the redesign

1. **Discovery and lookup are separate systems.** The 2026-07 resolver unified file *lookup*. App
   *discovery* (classifier ranking) and build *context* (Docker analyzer, csproj analyzer, graph
   contexts) each still have two or three independent answers.
2. **Nothing records the facts that were found.** The entry project, the build context, the compose
   path, whether the user pinned a value, and the plan kind are all re-derived later. Different
   re-derivations reach different answers (D8–D11, D14–D16).
3. **Discovery reads only the contents API, one call at a time, with no cache.** A single zipball or
   git-trees fetch would let one in-memory tree answer every question consistently, and would
   reproduce what a builder actually sees.
