# How Vercel hosts apps — research for DeployAt

Researched 2026-12-08 from Vercel's own documentation (fetched as Markdown from `vercel.com/docs/*.md`),
the machine-readable REST spec (`openapi.vercel.sh`, the same file the REST reference renders), and the
open-source `vercel/vercel` repository (`packages/frameworks`, `packages/fs-detectors`,
`packages/build-utils`, `main` branch). Anything not confirmed from one of those is marked **unverified**.
Claims about Coolify behaviour in section 9 come from general knowledge, not from this research, and
are marked the same way.

Scope note: Vercel is a build-then-serve-from-CDN/serverless platform. DeployAt runs long-lived Docker
containers on Coolify. The parts worth copying are the **data model, the detection pipeline, the
deployment/alias split and the release-safety semantics**, not the runtime.

---

## 1. Concepts & data model

| Concept | What it is | Notes that matter for DeployAt |
|---|---|---|
| **Team** (scope) | Owner of projects, domains, shared env vars, billing. Every API call takes `teamId` or `slug`. | Domains live at team level; projects reference them. |
| **Project** | One deployable app: linked Git repo (`gitRepository {type, repo}`), `rootDirectory`, `framework`, `buildCommand`/`installCommand`/`outputDirectory`/`devCommand` (each `null` = auto-detect), `commandForIgnoringBuildStep`, Node version, protection settings, production branch. | Many projects may point at the same repo (monorepo = N projects with different `rootDirectory`). |
| **Deployment** | Immutable result of one build: `id` (`dpl_…`), unique `url`, `target` (`production` / `null` = preview / custom env), `gitSource` (repoId/ref/sha/prId), `meta` (commit info), `readyState`, `readySubstate`, `aliasAssigned`/`aliasError`, `errorCode`/`errorMessage`, `checksState`/`checksConclusion`, `oomReport`, a snapshot of build config and env. | Env-var and setting changes never mutate an existing deployment: "changes … only apply to new deployments". |
| **Environment** | `production`, `preview`, `development` (local only), plus **custom environments** (Pro/Ent; `slug`, optional `branchMatcher {type: equals\|startsWith\|endsWith, pattern}`, `copyEnvVarsFrom`, optional domain). | `VERCEL_ENV` is `preview` inside a custom env; `VERCEL_TARGET_ENV` carries the real name. |
| **Production branch** | Picked at project creation: `main`, else `master`, else (Bitbucket) repo setting, else the repo default branch. Editable under Environments → Branch Tracking. | Push to it = production deployment; any other branch/PR = preview. |
| **Alias / Domain** | An alias is a hostname pointing at one deployment. Project domains (`/v9/projects/{id}/domains`) are aliases Vercel moves automatically on promotion; they can be scoped to a `gitBranch` or a `customEnvironmentId`, or be a redirect (`redirect` + `redirectStatusCode` 301/302/307/308). | "Promote" and "rollback" are nothing more than moving aliases. |
| **Env var** | `key`, `value`, `type` (`plain` / `encrypted` / `sensitive` / `system`), `target[]` (`production`/`preview`/`development`), optional `gitBranch` (preview only), `customEnvironmentIds[]`, `comment`. UI now says **Config** (readable) vs **Secret** (write-only after save). Also team-level **shared env vars** linked into projects. | 64 KB total per deployment. Secrets ≥32 chars are replaced with `[REDACTED]` in build logs. |
| **System env vars** | Injected when "Automatically expose System Environment Variables" (`autoExposeSystemEnvs`, default on). See list below. | The mechanism that makes every deployment self-describing. |
| **Function** | Serverless/Fluid compute unit produced by the build (`.vercel/output/functions/*.func`). | Not relevant to containers except as contrast. |
| **Cron job** | `crons: [{ path, schedule }]` in `vercel.json` or Build Output `config.json`. Vercel sends `GET https://<production deployment>/<path>` with UA `vercel-cron/1.0`, header `x-vercel-cron-schedule`, and `Authorization: Bearer $CRON_SECRET` if set. UTC only, production only, **no retries**, no overlap protection. Now labelled "legacy, to be migrated to Schedules". | Crons are a property of the deployment, so rollback restores the old cron set. |
| **Daemon** (beta) | Long-running container with no inbound traffic (queue consumers etc.), built from a Dockerfile, pushed to Vercel Container Registry, `instances` per region, optional `livenessProbe.httpGet`, `SIGTERM` on rollout. Production only during beta. | The closest Vercel gets to DeployAt's world; health-probe and "rolled out on promotion, previous instances drained" semantics worth noting. |
| **Service** (beta) | Several frontends/backends in one project and one deployment, routed by `rewrites` with `destination: { service }`; services are internal unless a rewrite exposes them. | Same idea as DeployAt's single-origin compose plan. |

System environment variables (all from `/docs/environment-variables/system-environment-variables`):
`VERCEL=1`, `CI=1` (build only), `VERCEL_ENV`, `VERCEL_TARGET_ENV`, `VERCEL_URL` (unique deployment host, no
scheme), `VERCEL_BRANCH_URL`, `VERCEL_PROJECT_PRODUCTION_URL` (shortest production custom domain, set even
in previews), `VERCEL_REGION` (runtime only), `VERCEL_DEPLOYMENT_ID`, `VERCEL_PROJECT_ID`,
`VERCEL_PROJECT_NAME`, `VERCEL_SKEW_PROTECTION_ENABLED`, `VERCEL_AUTOMATION_BYPASS_SECRET`,
`VERCEL_OIDC_TOKEN`, `VERCEL_HASH_SALT`, `VERCEL_GIT_PROVIDER`, `VERCEL_GIT_REPO_SLUG`,
`VERCEL_GIT_REPO_OWNER`, `VERCEL_GIT_REPO_ID`, `VERCEL_GIT_COMMIT_REF`, `VERCEL_GIT_COMMIT_SHA`,
`VERCEL_GIT_COMMIT_MESSAGE` (truncated at 2048 bytes), `VERCEL_GIT_COMMIT_AUTHOR_LOGIN`,
`VERCEL_GIT_COMMIT_AUTHOR_NAME`, `VERCEL_GIT_PREVIOUS_SHA`, `VERCEL_GIT_PULL_REQUEST_ID`. Frameworks get
prefixed copies (`NEXT_PUBLIC_VERCEL_URL`, `NUXT_ENV_VERCEL_URL`, …) so they reach the browser bundle.

```mermaid
classDiagram
    class Team {
      id
      slug
    }
    class Project {
      id
      name
      framework
      rootDirectory
      buildCommand
      installCommand
      outputDirectory
      commandForIgnoringBuildStep
      productionBranch
      autoAssignCustomDomains
    }
    class GitRepository {
      type
      repo
      repoId
    }
    class Deployment {
      id
      url
      target
      readyState
      readySubstate
      createdAt
      configSnapshot
    }
    class GitSource {
      type
      repoId
      ref
      sha
      prId
    }
    class Environment {
      slug
      branchMatcher
    }
    class EnvVar {
      key
      value
      type
      target
      gitBranch
    }
    class SharedEnvVar {
      key
      type
      target
    }
    class Domain {
      name
      verified
      nameservers
    }
    class ProjectDomain {
      name
      gitBranch
      customEnvironmentId
      redirect
      verified
    }
    class Alias {
      alias
      deploymentId
    }
    class Function {
      runtime
      memory
      maxDuration
      regions
    }
    class CronJob {
      path
      schedule
    }
    class Check {
      name
      blocking
      conclusion
    }
    Team "1" --> "*" Project : owns
    Team "1" --> "*" Domain : owns
    Team "1" --> "*" SharedEnvVar : owns
    SharedEnvVar "*" --> "*" Project : linked into
    Project "1" --> "0..1" GitRepository : linked to
    Project "1" --> "*" Environment : production, preview, custom
    Project "1" --> "*" EnvVar : scoped by target and branch
    Project "1" --> "*" ProjectDomain : assigned
    ProjectDomain "*" --> "1" Domain : under apex
    Project "1" --> "*" Deployment : history
    Project "1" --> "0..1" Deployment : current production pointer
    Deployment "1" --> "0..1" GitSource : built from
    Deployment "*" --> "1" Environment : target
    Deployment "1" --> "*" Alias : reachable at
    Deployment "1" --> "*" Function : contains
    Deployment "1" --> "*" CronJob : declares
    Deployment "1" --> "*" Check : gated by
```

The key structural fact: **a project's "production" is not a field on a deployment, it is which
deployment the production aliases point at**. `readySubstate` (`STAGED` / `ROLLING` / `PROMOTED`) is how
the API exposes that, and `GET /v9/projects/{id}?rollbackInfo=true` exposes the in-flight alias job.

---

## 2. API surface

Base `https://api.vercel.com`, bearer token, `?teamId=` on every call. Versions are per-endpoint (the
version in the path is part of the contract — e.g. `v13` deployments, `v11` project create).

### Projects

| Method | Path | Important fields |
|---|---|---|
| POST | `/v11/projects` | `name` (required); `framework` (slug, or `null` = "Other", omitted = detect on first deploy); `gitRepository {type: github\|github-limited\|gitlab\|bitbucket\|…, repo: "owner/name"}`; `rootDirectory`; `buildCommand`/`installCommand`/`outputDirectory`/`devCommand` (`null` = auto-detect); `commandForIgnoringBuildStep`; `environmentVariables[] {key, value, target, type, gitBranch}`; `enableAffectedProjectsDeployments`; `previewDeploymentsDisabled`; `previewDeploymentSuffix`; `ssoProtection {deploymentType}`; `resourceConfig`. |
| GET / PATCH / DELETE | `/v9/projects/{idOrName}` | PATCH adds `autoExposeSystemEnvs`, `autoAssignCustomDomains`, `nodeVersion`, `sourceFilesOutsideRootDirectory`, `gitForkProtection`, `gitComments`, `gitProviderOptions`, `passwordProtection`, `trustedIps`, `optionsAllowlist`, `skewProtectionMaxAge`, `skewProtectionBoundaryAt`. GET accepts `rollbackInfo=true` → `lastAliasRequest.jobStatus` (`pending`/`in-progress`/`succeeded`/`failed`/`skipped`). |
| GET | `/v10/projects` | List. |
| POST / GET / PATCH / DELETE | `/v9/projects/{idOrName}/custom-environments[/{slugOrId}]` | `slug` (≤32), `description`, `branchMatcher {type, pattern}`, `copyEnvVarsFrom`. |

### Deployments

| Method | Path | Important fields |
|---|---|---|
| POST | `/v13/deployments` | **From git:** `name`, `project`, `target` (`production` / `staging` / custom env id; omitted = inferred from branch), `gitSource` — variants `{type:"github", repoId, ref, sha?}`, `{type:"github", org, repo, ref, sha?}`, plus gitlab/bitbucket/`github-limited`/`vercel` variants. **From files:** `files[]` of `{file, data, encoding}` (inline) or `{file, sha, size}` (pre-uploaded); `files` and `gitSource` are mutually exclusive. **Redeploy:** `deploymentId` (inherits everything) + `withLatestCommit` (drop the old sha, take branch head). Also `projectSettings` (required for a project's first files-based deployment, then persisted), `customEnvironmentSlugOrId`, `meta` (free-form key/values), `gitMetadata` (commit info for CLI/CI deploys, incl. `dirty`). Query: `forceNew=1` (bypass dedupe), `skipAutoDetectionConfirmation=1` (else **400** if detected framework ≠ project setting). |
| POST | `/v2/files` | Raw body; headers `Content-Length`, `x-vercel-digest` (SHA-1). Upload-once-by-hash, then reference by `sha`. |
| GET | `/v13/deployments/{idOrUrl}` | `readyState`, `readySubstate`, `readyStateReason`, `errorCode`, `errorMessage`, `aliasAssigned`, `aliasError`, `checksState`, `checksConclusion`, `gitSource`, `oomReport`, build timing. |
| GET | `/v7/deployments` | Filters: `projectId(s)`, `target`, `state`, `branch`, `sha`, `rollbackCandidate`, `since`/`until`, `limit`. |
| GET | `/v3/deployments/{idOrUrl}/events` | **Build log**. `follow=1` streams live; `limit=-1` all; `since`/`until`, `direction`, `builds`. Build logs are kept indefinitely. |
| GET | `/v1/projects/{projectId}/deployments/{deploymentId}/runtime-logs` | Streamed runtime logs (retention 1 h Hobby / 1 day Pro / 3 days Ent). |
| PATCH | `/v12/deployments/{id}/cancel` | Cancel a queued/building deployment. |
| DELETE | `/v13/deployments/{id}` | Delete (also removes it as a rollback target). |
| GET | `/v6/deployments/{id}/files`, `/v8/deployments/{id}/files/{fileId}` | Inspect what was actually deployed (source/output tree). |
| — | Deploy Hook: `POST https://api.vercel.com/v1/integrations/deploy/{projectId}/{hookId}[?buildCache=false]` | Secret-URL trigger bound to one branch; created in project Git settings. |

### Promotion, rollback, aliases

| Method | Path | Semantics |
|---|---|---|
| POST | `/v10/projects/{projectId}/promote/{deploymentId}` | Point production at an **existing `target: production` deployment without rebuilding** (staged build, or undoing a rollback). A preview id returns **422**; to ship a preview to prod you `POST /v13/deployments` with `target: "production", deploymentId: <preview>` — which **rebuilds with production env**. |
| GET | `/v1/projects/{projectId}/promote/aliases` | Per-alias status of the current promote job. |
| POST | `/v1/projects/{projectId}/rollback/{deploymentId}?description=` | Instant rollback: re-point production aliases at a deployment that **previously served production**. Returns **409** while another rollback/promote job runs. |
| PATCH | `/v1/projects/{projectId}/rollback/{deploymentId}/update-description` | Record why. |
| POST / GET | `/v2/deployments/{id}/aliases` | Assign an arbitrary alias `{alias, redirect?}`; if the alias is on another deployment it is moved. |
| GET / DELETE | `/v4/aliases[/{idOrAlias}]`, `/v2/aliases/{aliasId}` | List / remove. |
| GET / PATCH | `/v1/projects/{id}/rolling-release/config` | Stages (ascending %, last = 100), auto-advance duration. |
| POST | `/v1/projects/{id}/rolling-release/start` · `/approve-stage` · `/complete`; GET `/v1/projects/{id}/rolling-release` | Drive a canary. `start` is idempotent. |

### Environment variables

| Method | Path | Important fields |
|---|---|---|
| POST | `/v10/projects/{idOrName}/env[?upsert=true]` | Body is **one object or an array** → batch create. With `upsert=true` an existing key (same key+target+branch) is updated instead of erroring. Fields: `key`, `value`, `type` (`plain`/`encrypted`/`sensitive`/`system`), `target[]`, `gitBranch` (only with `target: preview`), `customEnvironmentIds[]`, `comment`. |
| GET | `/v10/projects/{idOrName}/env` | List (values of sensitive vars not returned). |
| GET | `/v1/projects/{idOrName}/env/{id}` | Decrypted value (non-sensitive only). |
| PATCH / DELETE | `/v9/projects/{idOrName}/env/{id}` | Edit / remove one. |
| DELETE | `/v1/projects/{idOrName}/env` | **Batch** remove. |
| POST / GET / PATCH / DELETE | `/v1/env` | Team-level shared env vars; `PATCH /v1/env/{id}/unlink/{projectId}`. |

### Domains

| Method | Path | Important fields |
|---|---|---|
| POST | `/v10/projects/{idOrName}/domains` | `name`, `gitBranch` (preview-branch domain), `customEnvironmentId`, `redirect`, `redirectStatusCode`. Response `verified: false` + `verification[] {type: "TXT", domain: "_vercel.<apex>", value, reason}` when the apex is claimed elsewhere; 409 if already on project. |
| POST | `/v9/projects/{idOrName}/domains/{domain}/verify` | Re-check the TXT challenge. |
| GET / PATCH / DELETE | `/v9/projects/{idOrName}/domains/{domain}` | Change branch/redirect, remove. |
| POST | `/v1/projects/{idOrName}/domains/{domain}/move` | Move between projects. |
| GET | `/v6/domains/{domain}/config` | **The DNS diagnosis:** `misconfigured` (bool: "configured AND we can generate a TLS cert"), `configuredBy` (`A`/`CNAME`/`http`/`dns-01`/`null`), `recommendedIPv4[] {rank, value[]}`, `recommendedCNAME[] {rank, value}`, `acceptedChallenges` (`http-01`/`dns-01`). |
| POST / GET | `/v7/domains`, `/v5/domains[/{domain}]`, `/v9/domains/{domain}/verification`, `/v5\|v2/domains/{domain}/records` | Team domains and Vercel-DNS records. Registrar API under `/v1/registrar/*` (search, price, buy, renew, transfer, nameservers). |

### Previews, protection, crons, checks, events

| Area | How |
|---|---|
| Preview settings | `PATCH /v9/projects/{id}`: `previewDeploymentsDisabled`, `previewDeploymentSuffix`, `gitForkProtection`, `gitComments`. Per-branch preview env via env var `gitBranch`; per-branch domains via project-domain `gitBranch`; long-lived pre-prod via custom environments. `vercel.json` `git.deploymentEnabled` turns auto-deploys off per branch pattern; `github.autoJobCancelation` controls superseding queued builds. |
| Deployment protection | `PATCH /v9/projects/{id}`: `ssoProtection {deploymentType: all \| preview \| prod_deployment_urls_and_all_previews \| all_except_custom_domains}`, `passwordProtection`, `trustedIps`, `optionsAllowlist` (CORS preflight paths left open). `PATCH /v1/projects/{id}/protection-bypass` generates/revokes the automation bypass secret (header `x-vercel-protection-bypass`); `PATCH /aliases/{id}/protection-bypass` makes shareable links. |
| Crons | **No CRUD REST endpoint found** — crons are declared in `vercel.json`/`config.json` and therefore versioned with the deployment. A project-level "Disable Cron Jobs" toggle exists (webhook type `project-cron-jobs-toggled` is in the spec; the toggling endpoint itself is unverified). |
| Daemons | `GET /v1/projects/{id}/daemons`, `PUT …/daemons/{name}/instances` (scale override without redeploy), `POST …/instances/{instanceId}/restart`. |
| Checks | `POST/GET/PATCH /v1/deployments/{id}/checks[/{checkId}]` (integration-provided checks with `blocking`), `…/rerequest`; newer `/v2/projects/{id}/checks` + `/v2/deployments/{id}/check-runs`. |
| Webhooks | `POST /v1/webhooks {url, events[], projectIds[]}`. Deployment events: `deployment.created`, `.build-requested`, `.blocked`, `.error`, `.canceled`, `.succeeded`, `.ready`, `.promoted`, `.rollback`, `.checks.failed`, `.checks.succeeded`, `.cleanup`; project: `project.env-variable.*`, `project.domain.{created,updated,deleted,verified,unverified,moved}`, `project.rolling-release.*`; domain: `domain.certificate.{add,add.failed,renew,renew.failed,deleted}`, `domain.dns.records.changed`. |

---

## 3. Build & detection

### 3.1 Framework detection (source: `packages/fs-detectors/src/detect-framework.ts`, `packages/frameworks/src/frameworks.ts`)

The framework list is **data**: an array of records, each with `slug`, `detectors`, `settings`
(default install/build/dev/output with `value` and UI `placeholder`), `envPrefix`, `useRuntime`,
`supersedes`, `getOutputDirName`, `defaultRoutes`, optional `experimental`, `runtimeFramework`.

A detector is `{ every?: Item[], some?: Item[] }` where an `Item` is one of:

- `{ path }` — file/dir exists;
- `{ path, matchContent }` — file exists and its content matches a multiline regex;
- `{ matchPackage: "next" }` — shorthand for `path: package.json` + regex
  `"(dev)?(d|D)ependencies":\s*{[^}]*"next":\s*"(.+?)"[^}]*}`; capture group 3 becomes `detectedVersion`;
- `fallback: true` on any item — a match that only counts if nothing better matched.

Algorithm:

1. Drop `experimental` frameworks unless opted in (env `VERCEL_USE_EXPERIMENTAL_FRAMEWORKS`).
2. Evaluate **every** framework in parallel. A framework matches when all `every` items match **and**
   at least one `some` item matches (first hit wins within `some`).
3. Split matches into *normal* and *fallback*. Apply `supersedes`: a matched framework removes the
   frameworks it supersedes (recursively) — e.g. `remix`/`react-router` supersede `hydrogen`,`vite`,`node`;
   `sveltekit`, `hydrogen`, `tanstack-start` supersede `vite`; `nuxtjs` supersedes `nitro`; `vite`
   supersedes `ionic-react`. Normal matches also knock superseded entries out of the fallback list.
4. Order = normal matches in **list order**, then fallback matches in list order. `detectFramework`
   returns the first slug; `detectFrameworks` returns all (used by the import UI).
5. No match → `null` → the **"Other"** preset.

List order is therefore the tiebreaker of last resort. It starts `container, blitzjs, nextjs, gatsby,
remix, react-router, astro, …, angular, …, vite, …, fastapi, flask, django, …, hono, express, h3, koa,
nestjs, elysia, fastify, …, python, ruby, rust, …, bun, node, go, services, mastra`, ending with `Other`
(`slug: null`). Generic runtimes (`node`: `server.{js,ts,mjs,…}` or `src/server.*`; `python`:
`requirements.txt`/`pyproject.toml`/`Pipfile`; `go`: `go.mod` + `main.go`|`cmd/api/main.go`|`cmd/server/main.go`)
sit late so specific frameworks win.

**Containers** (directly relevant): the `container` preset matches `Dockerfile.vercel` or
`Containerfile.vercel` eagerly, but plain `Dockerfile`/`Containerfile` only as `fallback: true` — the
source comment: *"Plain Dockerfile and Containerfile matches are fallback-only so they do not override
a project's actual framework preset."* Docs: a root Dockerfile is enough when nothing else is detected;
the image listens on `PORT` (default 80).

Angular example (from the list): detector `matchPackage: '@angular/cli'`, build `ng build`, output
`dist`, and `getOutputDirName` descends into `dist/<single-dir>/browser` when present — i.e. the
output directory is re-resolved **after** the build by looking at what was produced.

Root-directory discovery for the import UI: `getProjectPaths` runs `detectFramework` on the repo root and
recursively on child directories to depth 3, returning every directory that looks like an app.
`autoDetectServices` (beta Services) recognises layouts like `frontend/` + `backend/`,
root frontend + `backend/`, `apps/web` + `services/*`.

### 3.2 Monorepos

- **One Vercel project per deployable directory**, each with its own `rootDirectory`. Every push builds
  every connected project unless skipped. By default the build can read files outside the root
  (`sourceFilesOutsideRootDirectory`, toggle "Include files outside the root directory").
- **Monorepo manager detection** (`monorepo-managers.ts`): `turbo` (`turbo.json`, `turbo.jsonc`, or a
  `"turbo"` key in `package.json`), `nx` (`nx.json`), `rush` (`rush.json`). Workspace managers: yarn/npm
  (`workspaces` in `package.json`), pnpm (`pnpm-workspace.yaml`), nx (`workspace.json`), rush.
- **Default settings** (`get-monorepo-default-settings.ts`): Turborepo → build `turbo run build`
  (turbo ≥1.8, filter inferred from root dir) or `cd <root> && turbo run build --filter={<path>}...`,
  install `<pm> install` at the repo root, ignore command `npx turbo-ignore`. Nx → `cd <root> && npx nx
  build <project>`. Rush support is commented out.
- **Skip unaffected projects** (`enableAffectedProjectsDeployments`, GitHub only): a project is
  "changed" if its source changed, an internal workspace dependency changed, or a lockfile change
  touches its deps. Requires npm/yarn/pnpm/bun workspaces, unique package names and explicit inter-package
  deps; changes outside the workspace definition count as global. The skip happens **before** a build
  slot is taken (deployment shows as skipped; `vercel.deployment.skipped` dispatch event).
- **Ignored Build Step** (`commandForIgnoringBuildStep` / `vercel.json ignoreCommand`): runs inside the
  root directory once the deployment is `BUILDING`, with build-time system env vars
  (`VERCEL_GIT_PREVIOUS_SHA` etc.). **Exit 1 = build, exit 0 = skip** (deployment → `CANCELED`; still
  counts against quotas). Presets: only production, only preview, only if changed, only if a folder
  changed, never, custom (`npx nx-ignore <app>`, `turbo query affected --base=$VERCEL_GIT_PREVIOUS_SHA
  --packages <name> --exit-code`).
- **SHA dedupe**: "If the SHA of the commit was already deployed in the past, no new Deployment is
  created … the last Deployment matching that SHA is returned instead." (`forceNew=1` overrides.)
- **Related projects** (≤3, same repo, not CLI): `"relatedProjects": ["prj_…"]` in the frontend's
  `vercel.json` → next deployment gets `VERCEL_RELATED_PROJECTS` (JSON with the related project's preview
  and production hosts); `@vercel/related-projects` `withRelatedProject({projectName, defaultHost})`
  picks the host matching the current environment, so a frontend preview talks to the matching backend
  preview without hand-set URLs.

### 3.3 Package manager selection (`build-utils/src/fs/run-user-scripts.ts` `scanParentDirs`)

Walk **from the root directory up to the repo root** looking for lockfiles, then pick by priority:

`bun.lock(b)` **together with** `yarn.lock` → bun ▸ `yarn.lock` → yarn ▸ `pnpm-lock.yaml` → pnpm ▸
`package-lock.json` → npm ▸ `bun.lock`/`bun.lockb` → bun ▸ `vlt-lock.json` → vlt ▸ none → npm (or
`package.json#packageManager` if present).

Version comes from the lockfile, not the latest release: pnpm `lockfileVersion` 9.0 → pnpm 9 or 10, 7.0 →
9, 6.x → 8, 5.4 → 7, else 6; yarn version parsed from lockfile metadata (none → yarn 1); bun text
lockfile v2+ requires Bun ≥1.4; npm version follows the Node version (Node 22 → npm 10, 24/26 → npm 11).
With `ENABLE_EXPERIMENTAL_COREPACK=1`, `package.json#packageManager` (e.g. `pnpm@7.5.1`) wins. An override
install command like `pnpm install` still takes its version from the lockfile; without one it uses the
oldest available (pnpm 6).

### 3.4 Precedence

For each of framework / build / install / output / dev / ignore command:

1. **`vercel.json` in the deployed commit** (per-deployment override; `""` for `installCommand` skips the
   step, empty build command with "Other" skips the build).
2. **Project settings with the Override toggle on** (API: non-null value).
3. **Framework preset default** (`settings.*.value`) — e.g. Next.js uses `package.json` `scripts.build` if
   present, else `next build`.
4. **Auto-detection** when the project setting is `null`.

`framework` itself: project setting unless `vercel.json` sets it; if detection at deploy time disagrees
with the project setting, the API demands confirmation (400 unless `skipAutoDetectionConfirmation=1`).
Settings changes apply from the next deployment. A redeploy (`deploymentId`) inherits the original's
settings unless overridden.

### 3.5 When nothing is detected

Preset **"Other"** (`slug: null`): no build command (Override toggle pre-enabled in the UI so the user is
prompted to type one), output directory `public` if it exists, else `.` (serve repo as static files).
Empty build command + Other = "skip build step". Through the API, `framework: null` means Other
explicitly; omitting it means "detect on first deploy".

### 3.6 Build-time vs runtime env

- Builds run in an isolated container (shallow `git clone --depth=10`, 45-min limit, 8 GB RAM, 2–4 vCPU,
  64 GB disk, build cache kept one month / 5 GB). System env vars marked "build" exist only there (`CI`).
- Project env vars for the deployment's target are available at build **and** to functions at runtime;
  the deployment **snapshots** them. Editing a var changes nothing until the next deployment; the docs'
  first troubleshooting row is "A change in the dashboard has no effect → Redeploy".
- Client-visible values are inlined at build by the framework, keyed by `envPrefix` in the framework
  record (`NEXT_PUBLIC_`, `VITE_`, `NUXT_ENV_`, `PUBLIC_`, …). Dynamic lookups are not inlined.
- The **first deployment of a project is always production** and builds with production vars only.
- Instant rollback restores the old deployment's env snapshot too (including `CRON_SECRET`); a redeploy
  captures *current* settings.

---

## 4. Deploy lifecycle

```mermaid
sequenceDiagram
    autonumber
    actor Dev as Developer
    participant GH as GitHub
    participant VG as Vercel Git integration
    participant Q as Build queue
    participant B as Build container
    participant S as Deployment store / CDN
    participant A as Alias service
    Dev->>GH: git push (branch or PR)
    GH->>VG: push / pull_request webhook (GitHub App)
    VG->>VG: find every project linked to repo
    VG->>VG: per project: git.deploymentEnabled? fork PR needs authorization?<br/>sha already deployed? affected by diff?
    alt skipped (unaffected / dedupe)
        VG-->>GH: commit status "skipped" (or returns existing deployment)
    else build
        VG->>Q: create Deployment (target = production if branch == production branch, else preview)<br/>readyState QUEUED
        VG-->>GH: GitHub Deployment + commit status pending
        Q->>Q: newer commit on same branch cancels older queued build
        Q->>B: INITIALIZING (allocate build machine, restore cache)
        B->>B: BUILDING: clone --depth=10, run ignoreCommand (exit 0 = CANCELED)
        B->>B: detect framework / package manager, install, build
        B->>S: upload .vercel/output (static, functions, config.json, crons)
        alt build failed
            B-->>VG: readyState ERROR (errorCode, errorMessage, build log)
            VG-->>GH: status failure + PR comment
        else build ok
            S-->>VG: readyState READY, unique URL live
            VG->>A: assign automatic aliases (branch URL, author URL)
            opt production target
                VG->>VG: wait for blocking Deployment Checks
                VG->>A: move production domains (readySubstate STAGED -> PROMOTED)<br/>or start rolling release (ROLLING)
            end
            VG-->>GH: deployment status success + environment URL, PR comment
            VG-->>GH: repository_dispatch vercel.deployment.success / .promoted
        end
    end
```

```mermaid
stateDiagram-v2
    [*] --> QUEUED : deployment created
    [*] --> BLOCKED : creation held (see note)
    BLOCKED --> QUEUED : unblocked
    QUEUED --> INITIALIZING : build slot acquired
    QUEUED --> CANCELED : superseded by newer commit or cancel API
    INITIALIZING --> BUILDING
    INITIALIZING --> ERROR
    BUILDING --> CANCELED : ignored build step exit 0 or cancel
    BUILDING --> ERROR : build or upload failed, timeout, OOM
    BUILDING --> READY : output uploaded
    state READY {
        [*] --> STAGED : production, not yet serving
        STAGED --> ROLLING : rolling release stage
        ROLLING --> PROMOTED : final stage 100 percent
        STAGED --> PROMOTED : auto-assign or promote API
    }
    READY --> [*] : deleted by retention
    ERROR --> [*]
    CANCELED --> [*]
```

Notes on the states (from the OpenAPI spec): the enum is exactly `BLOCKED, BUILDING, CANCELED, ERROR,
INITIALIZING, QUEUED, READY`; create-deployment documents the happy path `QUEUED → INITIALIZING →
BUILDING → READY|ERROR`. **`READY` does not mean "serving production"** — the spec says production
traffic starts when `readySubstate` becomes `PROMOTED`, and `PROMOTED` stays set after a newer
deployment takes over (it means "has served production", which is exactly the rollback-eligibility
rule). Preview deployments have no meaningful substate. What puts a deployment in `BLOCKED` is not
documented on the pages read (likely fork-PR authorization or deployment policy — **unverified**); there
is a matching `deployment.blocked` webhook.

### Immutable deployments: why "every deploy gets its own URL" matters

- Each deployment gets `<project>-<9-char-hash>-<scope>.vercel.app` forever (until retention deletes
  it); branches get a stable `<project>-git-<branch>-<scope>.vercel.app`; production gets
  `<project>-<scope>.vercel.app` plus custom domains. Domains are **pointers**, deployments are **values**.
- Consequences: promotion and rollback are alias moves (seconds, no rebuild, no new risk); a reviewer can
  test the exact artefact that will go live; a bug report can name the exact deployment; e2e tests run
  against the unique URL before promotion; nothing ever "half-updates" a running deployment.
- The cost: config and env are frozen into the artefact, so rotating a secret needs a new deployment,
  and rolling back restores old secrets (Vercel documents this explicitly for `CRON_SECRET`).
- Retention (default 30 days on Hobby/Pro for every state; Ent 1 year production) deletes old
  deployments, and a deleted deployment can no longer be a rollback target.

---

## 5. Environments & previews

- **Per-commit and per-branch previews**: any push to a non-production branch and any PR builds a preview
  with `target: null`; the commit URL is immutable, the branch URL follows the branch head.
- **GitHub integration** (GitHub App with Checks, Contents, Deployments, Pull Requests, Issues,
  Commit Statuses, Webhooks write): creates GitHub **Deployments** with environment URLs, sets **commit
  statuses** (deployed / failed / skipped; monorepos can use one consolidated status, with some projects
  marked "soft failure"), posts and updates a **PR comment** with preview links (silence with
  `gitComments` / legacy `github.silent`), and emits **`repository_dispatch`** events
  (`vercel.deployment.{pending,ready,success,error,failed,canceled,ignored,skipped,promoted}`) carrying
  `url` and `environment` so Actions can run e2e tests against the preview.
- **Queueing**: while a branch builds, later pushes queue; when it finishes only the newest queued commit
  builds, the rest are cancelled (`github.autoJobCancelation`).
- **Fork PRs** need a team member's authorization before building (`gitForkProtection`), because a build
  would expose env vars and the OIDC token.
- **Preview env vars**: target `preview` applies to all non-production branches; a `gitBranch`-scoped var
  overrides the generic preview value of the same key ("only add the values that differ"). Custom
  environments (`staging`, `qa`) have their own vars (optionally copied from another env, then detached),
  branch tracking and domain.
- **Staging patterns** offered: custom environment; a preview branch with a branch-scoped domain; or a
  **staged production build** (turn off auto-assign of production domains, test the unique URL with
  production config, then `promote` without rebuild).
- **Preview protection**: Standard Protection (all plans) protects everything except production domains
  with Vercel Authentication; Password (paid add-on), Trusted IPs and Passport (Enterprise). Bypass for
  automation via `x-vercel-protection-bypass` header with a per-project secret; shareable links per alias.
  Gotcha they document: protection breaks server-side fetches to `VERCEL_URL`; use relative URLs.

---

## 6. Release safety

- **Instant rollback**: re-points production domains to a deployment that previously served production
  (Hobby: only the immediately previous one). No rebuild, takes seconds; env/config/crons are those of
  the target. **After a rollback Vercel turns off auto-assignment of production domains**, so the next
  push to `main` does *not* silently undo the rollback; the project shows a rolled-back state until
  someone promotes a deployment ("undo rollback"), which re-enables auto-assign.
- **One alias job per project**: a rollback is rejected (409) while a promote/rollback is in flight; a
  new promote supersedes an in-flight promote; jobs older than 3 minutes are treated as stale.
- **Promotion variants**: (a) instant rollback — existing, previously-promoted deployment, no rebuild;
  (b) promote a preview — always a **rebuild** with production env (preview env can never reach prod);
  (c) promote a staged production build — no rebuild.
- **Rolling releases** (Pro/Ent): stages of ascending traffic %, last = 100; sticky cookie decides which
  deployment a visitor gets; manual or time-based advance; abort = instant rollback; config is
  snapshotted when a release starts; Vercel compares Speed-Insights metrics between canary and base.
- **Skew protection**: framework-managed requests (assets, client navigations, server actions) carry the
  deployment id (`?dpl=`, `x-deployment-id`, or `__vdpl` cookie) and are routed to the deployment that
  served the page; full page loads always get the latest. Bounded by `skewProtectionMaxAge`. Recommended
  together with rolling releases.
- **Deployment Checks**: production deployments are held (`STAGED`) until required checks pass —
  Vercel CI tasks, native checks (runs `lint` / `typecheck` scripts; skipped if the script doesn't
  exist), imported GitHub Actions statuses, or marketplace integration checks (`blocking: true`). E2E
  against the deployment itself is supported by making a task depend on the deployment.
- **Health checks**: none for web deployments in the container sense — a static/serverless deployment is
  "ready" when its output uploads. Daemons have `livenessProbe.httpGet` (restart on consecutive
  failures) and crash-restart; the Container runtime expects an HTTP server on `PORT`.
- **Failure reporting**: `readyState: ERROR` with `errorCode`, `errorMessage`, `readyStateReason`,
  `oomReport: "out-of-memory"`; the build log via `/v3/deployments/{id}/events`; GitHub commit status +
  PR comment; dashboard/email notifications; `deployment.error` webhook and `vercel.deployment.error`
  dispatch. Build logs auto-redact long secrets and record an Activity Log entry per redacted key.
  A failed production build never touches the production domains — the previous deployment keeps serving.

---

## 7. Domains & TLS

- **Automatic hosts**: every deployment, branch and project gets a `*.vercel.app` host with a wildcard
  certificate; nothing for the user to configure. Teams can set a custom `previewDeploymentSuffix`.
- **Custom domains**: added to a project (optionally scoped to a branch or custom environment, or as a
  redirect — Vercel nudges apex → `www` redirect). Three ways to point it:
  - apex: **A record** to the IP shown in the project's Domains page (docs use `76.76.21.21` as an
    example and say to use the value shown);
  - subdomain: **CNAME** to a **project-specific** target such as `d1d4fc829fe7bc7c.vercel-dns-017.com`;
  - **nameservers** delegated to Vercel DNS (required for wildcards unless `_acme-challenge` is delegated).
- **Ownership verification** only when the domain is in use by another Vercel account: a TXT record at
  `_vercel.<apex>` with a per-project value (re-generated if the domain is removed and re-added), then
  `POST …/domains/{domain}/verify`.
- **Configuration check**: `GET /v6/domains/{domain}/config` returns `misconfigured`, how Vercel sees it
  (`configuredBy`), and ranked recommended A/CNAME values. The dashboard renders this per domain.
- **Certificates**: Let's Encrypt; HTTP-01 for normal domains (`/.well-known/acme-challenge` is reserved
  and cannot be rewritten), DNS-01 for wildcards. Issued automatically once the domain resolves to
  Vercel; renewal attempted 14–30 days before expiry; owners notified on renewal failure; webhooks
  `domain.certificate.add.failed` / `renew.failed`. Custom certificates are Enterprise-only and not
  auto-renewed.
- Vercel is also a registrar (`/v1/registrar/*`): search, price, buy, renew, transfer, nameservers.

---

## 8. Runtime & ops (brief)

- Output is static files on the CDN plus Functions (Node, Python, Go, Ruby, Rust, Bun, Edge) produced
  per route; the **Build Output API v3** (`.vercel/output/{config.json, static/, functions/*.func,
  daemons/}`) is the contract every framework adapter emits, so the platform never needs to understand a
  framework at runtime.
- **Fluid compute** (default for new projects since 2025-04-23): function instances serve many concurrent
  requests, `waitUntil` background work, pre-warming, AZ/region failover. Max duration 300 s on Hobby,
  default 300 s / max 800 s on Pro (1800 s in beta).
- **Container Runtime** (beta): OCI image from a root `Dockerfile` run as an autoscaled function behind
  `PORT`; **Daemons** (beta): always-on containers, production only. Vercel is converging on containers
  but still scales them per request, not as one long-lived box.
- **Logs**: build logs stored indefinitely and streamable; runtime logs streamed, 256 KB per line,
  retained 1 h / 1 day / 3 days by plan; drains to external sinks.
- Limits worth noting: 45-min build; 64 KB env per deployment; projects per repo limited by plan; ≤3
  related projects.

---

## 9. Lessons for DeployAt

Coolify facts used below (images tagged per commit, rollback to a retained image, health-check-gated
container swap, PR preview deployments, deploy-by-commit) are from general knowledge of Coolify v4 and
are **unverified** here — check against `docs/coolify-smoke-test.md` and the Coolify API before relying
on them.

**Copy**

1. **A deployment is an immutable value; production is a pointer.** Every DeployAt `Deployment` /
   `DeploymentTarget` should record `gitSource {repo, ref, sha}` (the resolved sha, never just a branch
   name), the resolved build settings with their *source* (repo file / user override / preset / detected),
   a hash of the env snapshot, and the image tag Coolify built. Keep `Project.CurrentProductionDeploymentId`
   (per target) as a separate pointer instead of "latest successful". This is what makes the "detect
   divergence" and "diagnose from the deployed artifact" standing rules mechanical: the deployed sha is a
   column, not a guess. Coolify mapping: tag images by sha and keep the last N; a rollback is "run image
   X again", not "rebuild branch".

2. **Split "built" from "serving".** Vercel's `readyState=READY` vs `readySubstate=PROMOTED` is the
   distinction DeployAt's verification already wants. Model per-target states `Queued → Building →
   Built → Verifying → Serving | Failed`, and only move the production pointer (and tell the user "live")
   after verification passes. On a single Coolify app this pointer move is the container swap; if Coolify's
   health-check-gated rollout is configured, a failing new container never takes traffic — make DeployAt
   always set the health-check path so that is true by default.

3. **Rollback disables auto-promotion until someone un-does it.** After a user (or DeployAt) rolls back,
   the next push must not silently redeploy the broken code. Copy Vercel's rule exactly: rollback flips a
   project flag `AutoPromote = false`, the UI shows "Rolled back to <commit>, new pushes are held", and
   "Resume" promotes a chosen deployment and re-enables it. Also copy "one alias/promote job per project at
   a time, 409 otherwise, stale after N minutes" — a Hangfire mutex per project.

4. **Detection as an ordered, testable data table with `every/some/fallback/supersedes`.** Rewrite the
   C# detectors' framework knowledge as records: `{slug, detectors, defaults{install,build,output,start},
   envPrefix, supersedes, outputDirResolver}`. Evaluate all, return *all* matches ranked (normal before
   fallback, list order as tiebreaker), and persist the ranked list on the scan. This gives one place to
   add a framework (CLAUDE.md's "one class plus a registration" principle) and table tests per record.
   Treat "Other" as an explicit outcome distinct from "could not read the repo" — Vercel's `null` vs
   *omitted* `framework` is the same distinction as `IsInconclusive`.

5. **Explicit user Dockerfile wins only when explicit.** Vercel treats a bare `Dockerfile` as a
   *fallback* (it never overrides a detected framework) and `Dockerfile.vercel` as an eager opt-in. DeployAt
   regenerates the server Dockerfile every deploy; give users the same escape hatch — e.g. a
   `Dockerfile.deployat` (or a marker comment) that means "use mine, don't regenerate" — and record which
   path was taken in the deploy log.

6. **Precedence: repo file > user override > preset default > detection, with `null` meaning detect.**
   Store each setting as nullable on `DeployTargetConfig` and resolve at deploy time, writing the winning
   source next to the value. Re-resolve output directories *after* the build (Vercel's Angular
   `dist/<app>/browser` probe) instead of guessing before it.

7. **Package manager from lockfiles, walking up from the app root to the repo root, with Vercel's
   priority order** (bun+yarn → yarn → pnpm → npm → bun → vlt → npm default, `packageManager` field when
   Corepack is on), and the tool version taken from the lockfile (`pnpm lockfileVersion` → major). Put this
   in the generated Dockerfile so `npm ci` vs `pnpm install --frozen-lockfile` is right for monorepos whose
   lockfile is above the app directory.

8. **Env vars: per-target, branch-overridable, batch upsert, snapshot per deployment, "redeploy to
   apply".** Copy `POST /env?upsert=true` taking an array (closes the "upserts loop one key at a time"
   gap on DeployAt's side of the API), the write-only Secret type, log redaction of secret values ≥32
   chars, and the UI rule that a changed var shows "pending — applies on next deploy" until a deployment
   whose env hash includes it is serving. The drift job can then compare the serving deployment's env hash
   with the store instead of re-reading Coolify key by key.

9. **Use `envPrefix` to decide build-time injection.** Vercel knows `NEXT_PUBLIC_`, `VITE_`, `NUXT_ENV_`,
   `PUBLIC_`… per framework record. DeployAt's "framework inlines env at build time → generate a Dockerfile
   with build args" decision should key off the same table, so only prefixed keys become `ARG`s and secrets
   never get baked into an image layer.

10. **Inject DeployAt system env vars into every container**: `DEPLOYAT_ENV`, `DEPLOYAT_DEPLOYMENT_ID`,
    `DEPLOYAT_GIT_COMMIT_SHA`, `DEPLOYAT_GIT_COMMIT_REF`, `DEPLOYAT_URL`, `DEPLOYAT_PRODUCTION_URL`, and for
    split-origin apps the peer's URL (`DEPLOYAT_RELATED_<ROLE>_URL`). It is platform code no app has to
    write, it lets `RuntimeExceptionCheck`/verification confirm *which commit is answering*, and it replaces
    the guessed CORS / API-URL key-name list with a value DeployAt owns — the Related Projects idea applied
    to website ↔ server targets.

11. **Dedupe by sha and skip unaffected targets.** If `(target, sha, settings hash, env hash)` already has
    a successful deployment, return it instead of rebuilding (Vercel's SHA dedupe; `forceNew` to override).
    For multi-target projects, store `PreviousDeployedSha` per target and skip a target whose root
    directory and its declared dependencies are untouched between the two shas — but record the skip
    visibly ("server unchanged, kept deployment X"), as Vercel does with a `skipped` status.

12. **Report into GitHub, not only into DeployAt.** Use the GitHub App DeployAt already has to create
    GitHub Deployments + commit statuses (pending/success/failure with the live URL) and one updated PR
    comment for the PR that DeployAt opened. Non-technical users see "deployed" where their code is, and the
    deployed sha becomes visible in GitHub history — another divergence signal for free.

13. **Domains: one config-check shape, and keep re-checking.** Mirror `GET /domains/{d}/config`
    (`misconfigured`, `configuredBy`, ranked recommended records, accepted challenges) as the single answer
    the wizard, the sweep and the email all render. Copy the "TXT at `_<platform>.<apex>` only when another
    tenant already claimed the apex" rule rather than always demanding verification, and Vercel's renewal
    window (14–30 days) plus "notify on renewal failure" — Traefik/Let's Encrypt on Coolify renews silently,
    so DeployAt must be the one that notices.

14. **First deploy is production, and every project gets a working URL immediately.** Vercel never leaves
    a new project without a production URL. DeployAt's equivalent: always assign the platform subdomain on
    first deploy, then add the user's domain once DNS proves it — which DeployAt already does for custom
    domains; keep it as a rule, not a path.

**Do not copy (or not yet)**

15. **Per-PR previews for full-stack containers.** Cheap on Vercel (static + functions), expensive here: each
    preview is a container plus, usually, a database and object storage that must not be production's.
    If added, make it opt-in per project, branch-scoped env overrides mandatory for database/storage keys, and
    auto-delete on PR close; Coolify's PR preview feature (unverified) would host it. Until then the
    "staged production build" pattern (build, verify on a private URL, then promote) gives most of the
    safety without per-PR infrastructure.

16. **Serverless-specific machinery** — Build Output API, Functions, Fluid compute, Edge, per-request
    scaling, rolling-release traffic splitting and Skew Protection. On one Traefik-routed container these
    either don't apply or need infrastructure DeployAt does not have. The one skew lesson that *does* apply
    to split-origin apps: an SPA tab still holding the old bundle will call the new API, so verification
    should treat a breaking API change between consecutive deployments as a risk worth flagging, and the
    website target should deploy after the server target it depends on.

17. **Crons that silently don't retry.** Vercel's crons have no retries and no overlap protection, and
    the docs push locking onto the user. If DeployAt ever schedules app endpoints, it should own the retry
    and the overlap lock (Hangfire already gives both) rather than copy that gap.

---

## 10. Sources

Documentation (fetched as Markdown by appending `.md`):
- https://vercel.com/docs/deployments
- https://vercel.com/docs/deployments/environments
- https://vercel.com/docs/deployments/generated-urls
- https://vercel.com/docs/deployments/promoting-a-deployment
- https://vercel.com/docs/deployments/managing-deployments
- https://vercel.com/docs/deployments/deployment-retention
- https://vercel.com/docs/deployment-checks
- https://vercel.com/docs/instant-rollback
- https://vercel.com/docs/rolling-releases
- https://vercel.com/docs/skew-protection
- https://vercel.com/docs/builds
- https://vercel.com/docs/builds/configure-a-build
- https://vercel.com/docs/package-managers
- https://vercel.com/docs/monorepos
- https://vercel.com/docs/monorepos/turborepo
- https://vercel.com/docs/monorepos/nx
- https://vercel.com/docs/project-configuration/vercel-json
- https://vercel.com/docs/project-configuration/project-settings
- https://vercel.com/docs/project-configuration/git-configuration
- https://vercel.com/docs/environment-variables
- https://vercel.com/docs/environment-variables/system-environment-variables
- https://vercel.com/docs/environment-variables/sensitive-environment-variables
- https://vercel.com/docs/environment-variables/framework-environment-variables
- https://vercel.com/docs/git
- https://vercel.com/docs/git/vercel-for-github
- https://vercel.com/docs/deploy-hooks
- https://vercel.com/docs/deployment-protection
- https://vercel.com/docs/domains
- https://vercel.com/docs/domains/working-with-domains
- https://vercel.com/docs/domains/working-with-domains/add-a-domain
- https://vercel.com/docs/domains/working-with-ssl
- https://vercel.com/docs/cron-jobs
- https://vercel.com/docs/cron-jobs/manage-cron-jobs
- https://vercel.com/docs/build-output-api
- https://vercel.com/docs/build-output-api/configuration
- https://vercel.com/docs/build-output-api/primitives
- https://vercel.com/docs/build-output-api/daemons
- https://vercel.com/docs/daemons
- https://vercel.com/docs/services
- https://vercel.com/docs/functions/runtimes/container
- https://vercel.com/docs/fluid-compute
- https://vercel.com/docs/observability/runtime-logs
- https://vercel.com/docs/limits

REST API:
- https://vercel.com/docs/rest-api (reference index)
- https://vercel.com/docs/rest-api/reference/endpoints/projects/create-a-new-project
- https://vercel.com/docs/rest-api/reference/endpoints/deployments/create-a-new-deployment
- https://openapi.vercel.sh/ (full OpenAPI 3.0.3 spec; all paths, request bodies and enums above were read from it)

Source code (github.com/vercel/vercel, `main`):
- https://github.com/vercel/vercel/blob/main/packages/fs-detectors/src/detect-framework.ts
- https://github.com/vercel/vercel/blob/main/packages/frameworks/src/frameworks.ts
- https://github.com/vercel/vercel/blob/main/packages/fs-detectors/src/get-project-paths.ts
- https://github.com/vercel/vercel/blob/main/packages/fs-detectors/src/monorepos/monorepo-managers.ts
- https://github.com/vercel/vercel/blob/main/packages/fs-detectors/src/monorepos/get-monorepo-default-settings.ts
- https://github.com/vercel/vercel/blob/main/packages/fs-detectors/src/workspaces/workspace-managers.ts
- https://github.com/vercel/vercel/blob/main/packages/fs-detectors/src/services/auto-detect.ts
- https://github.com/vercel/vercel/blob/main/packages/build-utils/src/fs/run-user-scripts.ts
- https://github.com/vercel/repository-dispatch (dispatch payload schema, referenced by the GitHub docs; not read)
