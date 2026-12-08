# Railway: how it hosts apps, and what DeployAt should copy

Researched 2026-12-08 for DeployAt (DeployAI), which deploys a user's GitHub repo onto
self-hosted Coolify on Hetzner. Sources are Railway's official docs (fetched as the `.md` versions
listed in `docs.railway.com/llms.txt`), the public GraphQL schema committed at
`src/DeployAI.Providers.Railway.GraphQL/schema.graphql`, a live unauthenticated `template(code:"postgres")`
query against `backboard.railway.com/graphql/v2`, and the Railpack source (`railwayapp/railpack`
at commit `4aeabc6`, 2026-12-07).

**Confidence markers.** Statements without a marker come from official docs or the schema.
**[forum]** marks a claim that comes only from Railway's community forum (Central Station),
sometimes from a Railway bot or staff. **[inferred]** marks my own reading, for example of an
enum's ordering. **[unverified]** marks something I could not confirm. Coolify statements in
section 9 come from general Coolify v4 knowledge, not from this research. Check them against our
instance before building on them.

Two headline changes that older material (and DeployAt's own docs) will get wrong:

- **Config as Code (`railway.json` / `railway.toml`) is deprecated.** "New services cannot opt
  into Config as Code", and existing files "stop being read on **2027-01-01** (hard cutoff)". The
  replacement is **Infrastructure as Code**: `.railway/railway.ts` (GA), with `.py` and `.go` in
  beta. It is applied through the CLI (`railway config plan/apply`), not read at deploy time.
  One forum thread quotes an earlier cutoff of 2026-12-01. The docs now say 2027-01-01.
- **Nixpacks is effectively gone for new work.** Config-as-code only accepts `RAILPACK`
  (default) or `DOCKERFILE`. The GraphQL `Builder` enum still lists `NIXPACKS`, `HEROKU` and
  `PAKETO` for legacy services. **[forum]** says staff no longer maintain Nixpacks.

---

## 1. Concepts and data model

| Concept | What it is | Notes |
|---|---|---|
| **Workspace** (was Team) | Billing and membership boundary. Owns projects. | The API deprecates `teamId` in favour of `workspaceId`. Tokens come in account, workspace, project (one environment) and OAuth scopes. |
| **Project** | Container for environments and services, drawn as the "canvas". | Has `prDeploys`, `botPrEnvironments`, `focusedPrEnvironments`, `baseEnvironmentId`, `isMonorepo`. |
| **Environment** | An isolated copy of every service in the project: its own variables, domains and **private network**. | Every project starts with `production`. Kinds: persistent, PR (ephemeral, `isEphemeral`), and the deprecated forked kind. Config is a JSON document (`EnvironmentConfig`, schema at `backboard.railway.com/schema/environment.schema.json`), and changes to it are staged as patches. |
| **Service** | A named deployable unit with a **source**: a GitHub repo (+ branch), a Docker image, or nothing yet. | The name doubles as the private DNS label (`<name>.railway.internal`) and the reference-variable namespace (`${{name.VAR}}`). |
| **ServiceInstance** | A service's **per-environment** settings. | `rootDirectory`, `buildCommand`, `startCommand`, `builder`, `dockerfilePath`, `railwayConfigFile`, `watchPatterns`, `preDeployCommand[]`, `healthcheckPath`/`Timeout`, `restartPolicyType`/`MaxRetries`, `numReplicas`, `multiRegionConfig`, `region`, `cronSchedule`, `sleepApplication`, `overlapSeconds`, `drainingSeconds`, `ipv6EgressEnabled`, `registryCredentials`, plus `latestDeployment`, `activeDeployments`, `domains`, `nextCronRunAt`, `railpackInfo`. |
| **Deployment** | One attempt to build and run a ServiceInstance at one snapshot. | `status`, `meta` (commit, branch, …), `snapshotId`, `canRollback`, `canRedeploy`, `instances[]` (replicas), `diagnosis`, `url`/`staticUrl`. Steps are visible as `DeploymentEvent`s. |
| **Variable** | A key/value pair at one of three scopes: **service**, **shared** (project+environment, referenced as `${{shared.X}}`), or Railway-provided. | Values can be templates. Variables can be **sealed**, which makes them write-only. |
| **Volume / VolumeInstance** | Persistent disk. A Volume exists per project; a VolumeInstance per environment, mounted at `mountPath` on one service. | One volume per service. **No replicas while a volume is attached.** |
| **Bucket** | S3-compatible object storage (newer feature). | Credentials are injected through reference variables, with presets for AWS SDK, Bun, Laravel, FastAPI and others. |
| **Domain** | `ServiceDomain` (Railway-provided `*.up.railway.app`) or `CustomDomain` (CNAME + TXT ownership record, then an automatic certificate). | Each domain has a `targetPort`. A service can expose several HTTP ports through several domains. |
| **TCPProxy** | Public `host.proxy.rlwy.net:<port>` forwarding to an internal `applicationPort`. | This is how a database becomes public. It produces `RAILWAY_TCP_PROXY_*` variables and, on database templates, `DATABASE_PUBLIC_URL`. |
| **Template** | A serialized multi-service config (`serializedConfig`): services, variables (with `${{secret()}}`), volume mounts, networking. | Databases are templates. "Plugins" (the old managed databases) are removed: `plugins` is `@deprecated(reason: "Plugins have been removed")`. |
| **DeploymentTrigger** | Repo + branch → service + environment binding for autodeploy, with `checkSuites` ("wait for CI") and `rootDirectory`. | |

```mermaid
classDiagram
    class Workspace {
        id
        name
    }
    class Project {
        id
        name
        prDeploys
        botPrEnvironments
        focusedPrEnvironments
        baseEnvironmentId
    }
    class Environment {
        id
        name
        isEphemeral
        sourceEnvironment
        unmergedChangesCount
    }
    class Service {
        id
        name
        icon
        source
    }
    class ServiceInstance {
        rootDirectory
        buildCommand
        startCommand
        builder
        dockerfilePath
        watchPatterns[]
        preDeployCommand[]
        healthcheckPath
        healthcheckTimeout
        restartPolicyType
        numReplicas
        region
        cronSchedule
        sleepApplication
        overlapSeconds
        drainingSeconds
    }
    class Deployment {
        id
        status
        meta
        snapshotId
        canRollback
        createdAt
    }
    class DeploymentEvent {
        step
        createdAt
        completedAt
    }
    class DeploymentTrigger {
        repository
        branch
        checkSuites
        rootDirectory
    }
    class Variable {
        name
        valueTemplate
        sealed
    }
    class SharedVariable {
        name
        value
    }
    class Volume {
        id
        name
    }
    class VolumeInstance {
        mountPath
        sizeMB
        region
    }
    class ServiceDomain {
        domain
        targetPort
    }
    class CustomDomain {
        domain
        targetPort
        dnsRecords
        verificationToken
    }
    class TCPProxy {
        domain
        proxyPort
        applicationPort
    }
    class Template {
        code
        serializedConfig
    }
    class Bucket {
        name
        region
    }

    Workspace "1" --> "*" Project
    Project "1" --> "*" Environment
    Project "1" --> "*" Service
    Project "1" --> "*" Volume
    Project "1" --> "*" Bucket
    Service "1" --> "*" ServiceInstance : one per environment
    Environment "1" --> "*" ServiceInstance
    Environment "1" --> "*" SharedVariable
    ServiceInstance "1" --> "*" Variable
    ServiceInstance "1" --> "*" Deployment
    Deployment "1" --> "*" DeploymentEvent
    ServiceInstance "1" --> "0..1" DeploymentTrigger
    Volume "1" --> "*" VolumeInstance : one per environment
    ServiceInstance "1" --> "0..1" VolumeInstance : mounts
    ServiceInstance "1" --> "*" ServiceDomain
    ServiceInstance "1" --> "*" CustomDomain
    ServiceInstance "1" --> "0..1" TCPProxy
    Template ..> Service : instantiates
    Variable ..> Variable : references (Service.VAR)
```

---

## 2. API surface (GraphQL, `https://backboard.railway.com/graphql/v2`)

Auth is `Authorization: Bearer <account|workspace|oauth token>` or `Project-Access-Token: <token>`
(scoped to one environment). Rate limits: Hobby 1000 req/h and 10 RPS, Pro 10000 req/h and 50 RPS,
Free 100 req/h. Responses carry `RateLimit-Policy` and `X-RateLimit-*` headers. The API is the same
one the dashboard uses and supports introspection. The "Used" column shows whether DeployAt's
committed operations (`Operations/**`) already call the field.

| Operation | Key inputs | Returns / notes | Used |
|---|---|---|---|
| `projectCreate(input)` | `name`, `workspaceId`, `defaultEnvironmentName`, `isMonorepo`, `prDeploys`, `repo{fullRepoName, branch}`, `runtime` | `Project`. Passing `repo` creates the project and its service in one call. | yes |
| `serviceCreate(input)` | `projectId`, `name`, `source{repo \| image}`, `branch`, `variables` (initial map), `environmentId`, `registryCredentials`, `templateId`+`templateServiceId` | `Service`. If `environmentId` is a fork, the service is created only there; otherwise it is created in every non-fork environment. With no source you get an empty service. | yes |
| `serviceConnect(id, input)` | `repo`, `branch`, `image` | Attaches a source to an existing service. Good for "create empty, configure, then connect" (Railway's own monorepo walkthrough). | no |
| `serviceInstanceUpdate(serviceId, environmentId?, input)` | `rootDirectory`, `buildCommand`, `startCommand`, `builder` (RAILPACK/…), `dockerfilePath`, `railwayConfigFile`, `watchPatterns[]`, `preDeployCommand[]`, `healthcheckPath`, `healthcheckTimeout` (default 300), `restartPolicyType` (ON_FAILURE default, ALWAYS, NEVER), `restartPolicyMaxRetries` (default 10), `numReplicas`, `multiRegionConfig`, `region`, `cronSchedule`, `sleepApplication`, `overlapSeconds`, `drainingSeconds`, `ipv6EgressEnabled`, `registryCredentials`, `nixpacksPlan`, `source` | `Boolean`. **Writes settings only.** Nothing changes in the running container until the next deploy; the docs state this explicitly for `sleepApplication`. | yes (root dir, build/start cmd, dockerfile path) |
| `serviceInstanceLimitsUpdate(input)` | `memoryGB`, `vCPUs` | Per-instance resource caps. | no |
| `serviceInstanceAutoDeployUpdate(input)` | `enabled` | Toggles GitHub autodeploy. | no |
| `deploymentTriggerCreate(input)` | `repository`, `branch`, `provider`, `rootDirectory`, `checkSuites` (wait for CI) | Binds a repo and branch to a service and environment. | no |
| `variableUpsert(input)` | `projectId`, `environmentId`, `serviceId?` (omit it for a **shared** variable), `name`, `value`, `skipDeploys` | `Boolean`. **Triggers a redeploy unless `skipDeploys: true`.** | yes |
| `variableCollectionUpsert(input)` | same + `variables` map, `replace` (delete every key not in the map) | One write for many keys. The docs' pattern for multi-service changes is to write with `skipDeploys:true`, then deploy once. | no |
| `variables(projectId, environmentId, serviceId?, unrendered?)` | `unrendered:true` returns `${{Postgres.DATABASE_URL}}` instead of the resolved value | JSON map. Sealed values never come back. | yes |
| `serviceInstanceDeployV2(serviceId, environmentId, commitSha?)` | `commitSha` deploys a specific commit, validated against the repo ("Commit not found" otherwise). Without it, deploys the commit already associated with the service. | **Deployment id** (`String`). V1 `serviceInstanceDeploy` returns `Boolean` and has `latestCommit`. | yes (both Deploy and Redeploy use V2) |
| `serviceInstanceRedeploy(serviceId, environmentId)` | | Redeploys the latest deployment's commit. Does not look for new commits. | no |
| `environmentTriggersDeploy(input)` | `projectId`, `environmentId`, `serviceId` | Fires the service's deployment trigger, i.e. latest commit on the tracked branch. | no |
| `deploymentRedeploy(id, usePreviousImageTag?)` | `usePreviousImageTag` reuses the built image instead of rebuilding | New `Deployment`. | no |
| `deploymentRollback(id)` | | `Boolean`. Restores **the image and the custom variables** of that deployment. Not offered once the image falls outside the plan's image-retention window. | yes |
| `deploymentRestart(id)` / `deploymentStop` / `deploymentCancel` / `deploymentRemove` / `deploymentApprove` | | Restart reruns the process in the same container. Cancel aborts an INITIALIZING or BUILDING deployment. Approve releases a `NEEDS_APPROVAL` deploy. | no |
| `deployment(id)`, `deployments(input{projectId, environmentId, serviceId, status})` | | Status polling and history. | yes |
| `deploymentEvents(id)` (query and subscription) | | Steps: `SNAPSHOT_CODE`, `BUILD_IMAGE`, `PUBLISH_IMAGE`, `WAIT_FOR_DEPENDENCIES`, `PRE_DEPLOY_COMMAND`, `MIGRATE_VOLUMES`, `CREATE_CONTAINER`, `CONFIGURE_NETWORK`, `HEALTHCHECK`, `DRAIN_INSTANCES`. Each has `createdAt` and `completedAt`. | yes (query) |
| `buildLogs(deploymentId, filter?, limit≤5000, startDate?, endDate?)` | query **and subscription** | `[Log{message, severity, timestamp, attributes, tags}]` | yes (query) |
| `deploymentLogs(...)` | query **and subscription** | Runtime stdout/stderr for that deployment, **keyed by deployment id, not container**, so a crashed deployment's logs stay readable. | yes (query) |
| `environmentLogs(environmentId, filter, anchorDate, before/afterLimit)` | query and subscription | All services in one stream. Filter syntax such as `@level:error`, `@service:<id>`. | no |
| `httpLogs(deploymentId, …)` | query and subscription | Edge request logs: status, path, duration. | no |
| `metrics(…, measurements[], groupBy[])` | `CPU_USAGE`, `MEMORY_USAGE_GB`, `NETWORK_RX/TX_GB`, `DISK_USAGE_GB`, `EPHEMERAL_DISK_USAGE_GB`, limits | Time series. | no |
| `environmentCreate(input)` | `projectId`, `name`, `sourceEnvironmentId` (duplicate services, volumes, config and variables from it), `ephemeral`, `skipInitialDeploys`, `stageInitialChanges`, `applyChangesInBackground` | `Environment`. An ephemeral environment is the API form of a PR environment. | no |
| `environmentStageChanges(environmentId, input: EnvironmentConfig, merge?)` → `environmentPatchCommitStaged(environmentId, commitMessage?, skipDeploys?)` | | The staged-changes model: build a patch, review it, commit it once. `environmentPatchCommit(environmentId, patch)` does both in one call. | no |
| `environmentUnskipService(environmentId, serviceId)` | | Deploys a service that a focused PR environment skipped. | no |
| `environmentDelete(id)` | | Teardown. | no |
| `volumeCreate(input)` | `projectId`, `serviceId?` (omit for a detached volume), `mountPath`, `environmentId` (`null` means no instances, omitted means all environments), `region` | `Volume`. `volumeInstanceUpdate` handles mountPath and resizing; backups use `volumeInstanceBackupCreate`, `…Restore`, `…ScheduleList`. | yes |
| `serviceDomainCreate(input)` | `serviceId`, `environmentId`, `targetPort?` | `*.up.railway.app`. Port is auto-detected if omitted. | yes |
| `customDomainCreate(input)` | `projectId`, `environmentId`, `serviceId`, `domain`, `targetPort?` | `status.dnsRecords[{hostlabel, requiredValue, status}]` and `status.verificationToken` (the TXT record). Check readiness with `customDomain(id, projectId)`. Also `customDomainAvailable(domain)`. | no |
| `tcpProxyCreate(input)` | `serviceId`, `environmentId`, `applicationPort` | `TCPProxy{domain, proxyPort}`. | no |
| `template(code)` → `templateDeployV2(input)` | `templateId`, `serializedConfig`, `projectId`, `environmentId`, `workspaceId` | `template(code:"postgres")` answers **without auth**, which is useful for reading the canonical variable wiring (section 6). | yes |

---

## 3. Build and detection

### Builder choice

1. **Dockerfile wins whenever one is found.** "Railway will always build with a Dockerfile if it
   finds one." The file must be named exactly `Dockerfile` (capital D) at "the root of the source
   directory". Build logs then say `Using detected Dockerfile!`. **[inferred]** "Source directory"
   means the root directory when one is set. A file anywhere else, or with another name, needs
   `RAILWAY_DOCKERFILE_PATH` (a service variable) or the `dockerfilePath` setting. Build-time
   variables reach the Dockerfile only through explicit `ARG` lines in the stage that uses them.
   Cache mounts must use `id=s/<service-id>-<path>`. For Dockerfiles and images, the start command
   **replaces ENTRYPOINT in exec form** (no `$PORT` expansion unless wrapped in `/bin/sh -c`).
2. **Otherwise Railpack.** It analyzes the code, writes a JSON build plan (steps, caches, secrets,
   deploy start command), and compiles that plan to BuildKit LLB. Providers are tried **in a fixed
   order and the first match wins**: php, go, java, rust, ruby, elixir, python, deno, **dotnet**,
   node, gleam, cpp, zig, staticfile, shell (`core/providers/provider.go`). The .NET provider
   matches on `*.csproj` at the app root. The docs' language list omits .NET, but the source has it.
   Node SPAs (Vite, CRA, Angular, React Router) are served by a generated Caddy config unless a start
   command is set or `NO_SPA` is truthy. A Procfile is read after the provider runs. Configuration
   comes from `RAILPACK_*` variables (`RAILPACK_INSTALL_CMD`, `RAILPACK_PACKAGES`,
   `RAILPACK_BUILD_APT_PACKAGES`, `RAILPACK_DEPLOY_APT_PACKAGES`, `RAILPACK_DISABLE_CACHES`) or
   `railpack.json`. `NO_CACHE=1` disables layer caching. Cache hits are not guaranteed, because build
   machines scale with demand.
3. **Image source:** the build is skipped entirely.

### Config as code, and precedence against the dashboard

- Legacy `railway.json`/`railway.toml`: `build{builder, watchPatterns, buildCommand,
  dockerfilePath, railpackVersion}` and `deploy{startCommand, preDeployCommand[],
  multiRegionConfig, healthcheckPath, healthcheckTimeout, restartPolicyType,
  restartPolicyMaxRetries, cronSchedule, overlapSeconds, drainingSeconds}`.
- The file is read **on every deploy**. Its values **override the dashboard for that deployment
  only**, and the dashboard is never rewritten. Priority: environment block in the file, then the
  file's base config, then service settings. For PR deploys: block named after the ephemeral
  environment, then block `pr`, then the PR's base environment block, then base config, then service
  settings.
- **Provenance is shown.** The deployment details page marks every setting that came from the file
  with an icon. Hovering shows the exact line it came from.
- The config file **does not follow the root directory**. It must be given as an absolute repo path
  (`/backend/railway.toml`).
- **Infrastructure as Code** (the replacement) covers the whole project: services, databases,
  volumes, buckets, domains, variables, replicas and groups. It lives in `.railway/railway.ts`
  (`defineRailway`, `service()`, `postgres()`, `db.env.DATABASE_URL` as a typed reference). It is
  **evaluated by the CLI**: `config pull` imports, `config plan` diffs (with `--detailed-exit-code`:
  0 = no change, 2 = changes pending, for CI drift gates), `config apply` applies with
  confirmation. `--confirm-destructive` is required to delete anything. Apply is rejected if the
  environment changed since the plan was made. Multi-repo projects use `export const partial =
  "api"` for partial ownership. A service cannot be managed by both systems at once.

### Monorepos

- **Isolated monorepo** (`frontend/`, `backend/` sharing nothing): one service per directory, each
  with `rootDirectory`. "Railway will only pull down files from that directory." Every build and
  deploy command runs inside it.
- **Shared monorepo** (workspaces): the build runs from the repo root, and each service gets its own
  start command (and optionally build command), for example `pnpm --filter backend start`.
- **Watch paths** are gitignore-style patterns. A push whose changed files match none of them
  **creates no deployment**; it appears as *skipped* in history behind "Show Skipped". Patterns are
  always relative to `/`, even with a root directory. Negation only works after a positive rule.
  With watch paths set, an empty commit deploys nothing.
- **Automatic import of JS monorepos: confirmed, official.** When a repo is imported on
  `railway.com/new`, Railway detects a pnpm, npm, yarn or bun workspace and **stages one service per
  deployable package**. Each gets a name (from the package name or directory), a workspace-filtered
  start command (`pnpm --filter <pkg> start`), a build command (`pnpm --filter <pkg> build`), watch
  paths of `/packages/<pkg>/**`, and a config file looked up at the package root. Config packages
  (eslint, prettier, tsconfig) and test packages are filtered out. The services are *staged*, so the
  user reviews them before anything deploys. **[unverified]** How "deployable" is decided beyond that
  filter (for example, requiring a `start` script) is not documented.
- The API mirrors this with `projectCreate.isMonorepo`. Railpack itself also understands workspaces
  (`core/providers/node/workspace.go`), and for Nx it uses `RAILPACK_NX_APP` to choose an app.

### When detection fails

- No provider matches: Railpack fails the build with *"Railpack could not determine how to build
  the app."*, followed by **the list of supported languages and a tree of the files it actually
  saw** (`core/validate.go`). The error explains itself.
- Provider matched but no start command: *"No start command detected…"* plus provider-specific help.
  Railpack can treat this as a warning or an error (`ErrorMissingStartCommand`). Railway surfaces it
  as **"No start command could be found"**, and the troubleshooting page lists per-framework start
  commands, all binding `$PORT` and `0.0.0.0`.

---

## 4. Deploy lifecycle

```mermaid
sequenceDiagram
    autonumber
    participant Dev as Developer
    participant GH as GitHub
    participant RW as Railway control plane
    participant B as Builder (Railpack/BuildKit)
    participant PD as Pre-deploy container
    participant New as New deployment
    participant Edge as Edge proxy
    participant Old as Old deployment

    Dev->>GH: git push (branch tracked by DeploymentTrigger)
    GH->>RW: push webhook
    RW->>RW: watch paths match changed files? (no: SKIPPED, stop)
    RW->>RW: author linked to a project member? (private repo, no: NEEDS_APPROVAL)
    opt Wait for CI enabled
        RW->>GH: wait for all Actions check suites (WAITING, 2h max)
        GH-->>RW: any workflow failed: skip deploy
    end
    RW->>RW: SNAPSHOT_CODE (INITIALIZING, queued)
    RW->>B: BUILD_IMAGE with build-time variables (BUILDING)
    B-->>RW: PUBLISH_IMAGE
    RW->>RW: WAIT_FOR_DEPENDENCIES (only in batch deploys: ref-variable order)
    RW->>PD: PRE_DEPLOY_COMMAND (new image, runtime vars, private network, no volumes)
    PD-->>RW: exit 0 (non-zero or timeout: FAILED, old keeps serving)
    RW->>RW: MIGRATE_VOLUMES (stop old first if a volume is attached)
    RW->>New: CREATE_CONTAINER with PORT and RAILWAY_* (DEPLOYING)
    RW->>New: CONFIGURE_NETWORK (private DNS, domains)
    loop until 2xx or healthcheckTimeout (300s default)
        RW->>New: GET healthcheckPath (Host healthcheck.railway.app, port $PORT)
    end
    alt healthy
        RW->>Edge: route traffic to New (SUCCESS / "Active")
        Note over Old,New: overlapSeconds: both serve
        RW->>Old: SIGTERM (DRAIN_INSTANCES), wait drainingSeconds, then SIGKILL
        RW->>Old: REMOVING, then REMOVED
    else timeout
        RW->>New: FAILED, New discarded; Old untouched
    end
```

**[inferred]** The step order follows the order of the `DeploymentEventStep` enum, which is
alphabetical in the schema, mapped onto the documented phases.

```mermaid
stateDiagram-v2
    [*] --> QUEUED : limited-access pause (Free/Hobby)
    QUEUED --> INITIALIZING
    [*] --> WAITING : Wait for CI
    [*] --> NEEDS_APPROVAL : commit author not a member
    [*] --> SKIPPED : watch paths miss / focused PR env
    WAITING --> INITIALIZING : all check suites ok
    WAITING --> SKIPPED : workflow failed or >2h
    NEEDS_APPROVAL --> INITIALIZING : deploymentApprove
    [*] --> INITIALIZING
    INITIALIZING --> BUILDING : accepted by build queue
    INITIALIZING --> REMOVED : abort
    BUILDING --> REMOVED : abort
    BUILDING --> FAILED : build error
    BUILDING --> DEPLOYING : image built
    DEPLOYING --> FAILED : pre-deploy failed / healthcheck timeout
    DEPLOYING --> SUCCESS : healthcheck 2xx (or container started)
    SUCCESS --> CRASHED : exited non-zero, restart budget spent
    CRASHED --> SUCCESS : restart / auto-restart succeeded
    SUCCESS --> SLEEPING : serverless, no outbound traffic 5-10 min
    SLEEPING --> SUCCESS : inbound request wakes it
    SUCCESS --> REMOVING : newer deployment active / remove
    CRASHED --> REMOVING
    REMOVING --> REMOVED
    FAILED --> [*]
    REMOVED --> [*]
```

The dashboard labels these Initializing, Building, Deploying, **Active** (= `SUCCESS`),
**Completed** (exited 0, which also reads `SUCCESS` in the API), Crashed, Failed, Removing and
Removed. **[forum]** `NEEDS_APPROVAL` appears on private repos when the pushing GitHub account is not
linked to a project or workspace member. It cannot be disabled. **[unverified]** The API docs
describe `WAITING` as "waiting for approval", while the autodeploy docs use it for Wait-for-CI. The
CI meaning is the documented one.

**Restart policy.** `ON_FAILURE` with 10 retries is the default. `ALWAYS` and `NEVER` are also
available. Free/trial plans cannot use `ALWAYS` and are capped at 10. With replicas, only the
crashed replica restarts. Once the budget is spent the status becomes `CRASHED`, and webhooks and
emails go to project members. "Restart" reruns the **exact original image**.

**Overlap and draining.** Railway keeps **one active deployment per service** ("singleton
deploys"). `overlapSeconds` (`RAILWAY_DEPLOYMENT_OVERLAP_SECONDS`, default 0) keeps the old
deployment serving after the new one is active. `drainingSeconds`
(`RAILWAY_DEPLOYMENT_DRAINING_SECONDS`, default **0**) is the gap between SIGTERM and SIGKILL. No
other signal is ever sent. The Postgres template sets draining to **60** so the database shuts down
cleanly.

**Railway-initiated deploys.** Host migrations redeploy services without being asked, and a banner
marks them. Apps must survive an unplanned redeploy.

---

## 5. Environments and PR environments

- **Duplicate environment**: copies services, variables and configuration. **Everything arrives as
  staged changes that must be approved before anything deploys.** An empty environment has no
  services. **Sync** pulls changes from another environment and tags cards New, Edited or Removed for
  review. Forked environments (merge-back) were deprecated in January 2024.
- **PR environments** (Project Settings → Environments). Opening a PR against a linked repo creates
  an **ephemeral** environment that replicates the **base environment**. The base defaults to
  production and is configurable, for example to staging. Services, networking and variables are
  copied. Each service gets a new `*.up.railway.app` domain **only if its base counterpart uses a
  Railway-provided domain** (custom domains are not cloned). The environment is **deleted when the PR
  is merged or closed**. Base-environment changes can be synced into a live PR environment.
- **What happens to databases.** The database *service* is replicated. **[forum]** Its volume is a
  **new, empty volume** with **freshly generated credentials**, so the PR app starts on an empty
  schema. The old "copy volume data" option was removed (around May 2025, per the forum).
  **Sealed variables are not copied** into PR environments, duplicated environments or duplicated
  services. A PR deploy can therefore lack a secret its production twin has.
- **Config overrides for PRs**: the `pr` environment block in config-as-code (section 3).
- **Focused PR environments** (Priority Boarding, i.e. early access). Only services whose watch
  paths or root directory match the PR's changed files are deployed, **plus the services they depend
  on through reference variables**. Everything else is marked skipped on the canvas and listed as
  skipped in the PR comment, and can be deployed on demand (`environmentUnskipService`).
  **[unverified]** Railway's guide says a frontend-only PR is served "reusing your production
  backend". The reference docs say only "skipped", so it is not established that a skipped service
  is wired to production.
- **Bot PR environments** are off by default. Turning them on covers Dependabot, Renovate, Copilot,
  Claude Code, Devin, Jules and others.
- **Security gate**: PRs from users outside the workspace are not deployed unless that GitHub
  account was invited to the project.
- **Bot comment**: the Railway GitHub app comments on the PR when the environment is ready, listing
  services, statuses and URLs, including skipped services. One GitHub *deployment* is created per PR
  environment. **[forum]** Its status link points at the project settings, not the preview URL. Also
  **[forum]**: the comment sometimes appears only after a second push.

---

## 6. Wiring

### Reference variables

- Syntax `${{NAMESPACE.VAR}}`: `${{shared.KEY}}`, `${{Postgres.DATABASE_URL}}` (namespace = service
  **name**), `${{KEY}}` (same service). References combine freely with text:
  `API_URL=https://${{backend.RAILWAY_PUBLIC_DOMAIN}}`. Railway-provided variables can be
  referenced, which is the point: `RAILWAY_PUBLIC_DOMAIN` holds a bare host with no scheme.
- Values are **stored unrendered** (`variables(unrendered:true)` shows the template) and **rendered
  per environment at deploy time**. That is why a duplicated or PR environment "just works": the
  same template resolves to that environment's own Postgres host and password. **[inferred]** There
  is no stored snapshot to go stale when a domain changes; the next deploy picks it up.
- **Template functions** run once, when a template is deployed: `${{secret(length?, alphabet?)}}`,
  32 characters by default. The docs show how to produce hex or base64 equivalents of
  `openssl rand`.
- **References order deploys.** In batch deploys (template deploys, applying staged changes,
  duplicating an environment, PR environments), a service that references another **waits for it to
  finish deploying** (`WAIT_FOR_DEPENDENCIES`). The ordering is transitive, and **cycles are broken by
  deploying in parallel**. Plain GitHub push deploys are **not** ordered, even in a monorepo.
- Shared variables reach a service only by being "shared", which creates a reference variable in
  that service. **Sealed** variables are write-only: hidden in the UI, API and CLI, cannot be
  unsealed, and not copied to PR or duplicated environments.
- Variable edits are **staged changes**. Nothing deploys until "Deploy" commits the changeset.
  Alt-click commits without redeploying. Every affected service is redeployed once per changeset.
  Networking changes are not staged.
- `.env*` files at the repo root (`.env`, `.env.example`, `.env.<suffix>`) are scanned and their
  keys **suggested** for import.

### Private networking

- Every service in an environment gets `<service-name>.railway.internal`, carried over WireGuard
  between hosts. Environments and projects are isolated from each other; regions are not (one
  environment spans regions privately).
- Environments created after **2025-10-16** resolve to **IPv4 and IPv6**. Older ("legacy")
  environments are **IPv6 only**, which is why the docs still carry per-library notes: ioredis and
  bullmq need `family=0`, Mongo needs `--bind_ip ::,0.0.0.0`.
- Use `http://` internally. There are no port mappings: the caller uses the app's real port.
- **Runtime only.** The private network does not exist during the build, so anything that needs
  the database (migrations) belongs in the pre-deploy or start command, not the build.

### Injected variables

`PORT` is injected, and the app should listen on it. The healthcheck uses it too. Generating a
domain **detects the port the app is actually listening on** and stores it as the domain's
`targetPort`. If the app listens on several ports, the user picks one; for target ports that differ
from `PORT`, set `PORT` explicitly so the healthcheck hits the right one. Always present:
`RAILWAY_PUBLIC_DOMAIN`, `RAILWAY_PRIVATE_DOMAIN`, `RAILWAY_TCP_PROXY_DOMAIN/PORT`,
`RAILWAY_TCP_APPLICATION_PORT`, `RAILWAY_PROJECT_{NAME,ID}`, `RAILWAY_ENVIRONMENT_{NAME,ID}`,
`RAILWAY_SERVICE_{NAME,ID}`, `RAILWAY_REPLICA_ID`, `RAILWAY_REPLICA_REGION`,
`RAILWAY_DEPLOYMENT_ID`, `RAILWAY_SNAPSHOT_ID`, `RAILWAY_VOLUME_NAME`,
`RAILWAY_VOLUME_MOUNT_PATH`. GitHub-triggered deploys also get `RAILWAY_GIT_{COMMIT_SHA, AUTHOR,
BRANCH, REPO_NAME, REPO_OWNER, COMMIT_MESSAGE}`. With tracing on: `OTEL_EXPORTER_OTLP_*`,
`OTEL_SERVICE_NAME` and `OTEL_SERVICE_VERSION` (= commit SHA). User-settable platform knobs:
`RAILWAY_DOCKERFILE_PATH`, `RAILWAY_HEALTHCHECK_TIMEOUT_SEC`,
`RAILWAY_DEPLOYMENT_OVERLAP_SECONDS`, `RAILWAY_DEPLOYMENT_DRAINING_SECONDS`, `RAILWAY_RUN_UID`
(`0` fixes permission errors on volumes) and `RAILWAY_SHM_SIZE_BYTES` (default 64 MB).

### How the Postgres template exposes `DATABASE_URL`

Taken from the live `template(code:"postgres")` response:

```text
image                    ghcr.io/railwayapp-templates/postgres-ssl:18
volume                   /var/lib/postgresql/data   (requiredMountPath; backups MONTHLY/WEEKLY/DAILY)
POSTGRES_USER            postgres
POSTGRES_DB              railway
POSTGRES_PASSWORD        ${{ secret(32, "a-zA-Z") }}            # generated once, at template deploy
PGHOST                   ${{RAILWAY_PRIVATE_DOMAIN}}
PGPORT                   5432
PGUSER / PGPASSWORD / PGDATABASE  -> references to the POSTGRES_* above
DATABASE_URL             postgresql://${{PGUSER}}:${{POSTGRES_PASSWORD}}@${{RAILWAY_PRIVATE_DOMAIN}}:5432/${{PGDATABASE}}
RAILWAY_DEPLOYMENT_DRAINING_SECONDS 60
```

The consumer sets `DATABASE_URL=${{Postgres.DATABASE_URL}}`. The database is **private by
default**. "Public Access" (Settings → Networking) creates a TCP proxy and **adds a second variable,
`DATABASE_PUBLIC_URL`**, built from `RAILWAY_TCP_PROXY_DOMAIN:RAILWAY_TCP_PROXY_PORT`. The private
URL is unchanged, so apps keep using the private path, and public egress is billed. The template
also declares an HA conversion (Patroni + etcd + HAProxy).

---

## 7. Release safety

- **Healthcheck semantics.** Configured per service (`healthcheckPath`). Railway polls until any
  **2xx**. Only then does the new deployment become active and the old one inactive. Default timeout
  **300 s** (`healthcheckTimeout` or `RAILWAY_HEALTHCHECK_TIMEOUT_SEC`); when it expires, the deploy
  is FAILED and the old deployment keeps serving. Requests come with host
  **`healthcheck.railway.app`**, so apps with a host allow-list fail with "service unavailable" or
  400 unless they allow it. Port = `PORT`. **The healthcheck runs only at deploy time.** There is no
  continuous monitoring (Railway points users to an Uptime Kuma template).
- **Without a healthcheck**, a deployment is "Active" as soon as the container starts. The cutover
  is then only as safe as the app's boot.
- **Zero downtime breaks when a volume is attached.** "To prevent data corruption, we prevent
  multiple deployments from being active and mounted to the same service". The old one stops first,
  so there is a short outage even with a healthcheck. Region changes on a service with a volume
  migrate the volume, which means downtime.
- **Pre-deploy command** (`preDeployCommand[]`). Runs **between build and deploy, in a separate
  container from the new image**, with the app's variables and the private network, but **no
  volumes** and no persisted filesystem. Non-zero exit is **not retried**, and the deployment does not
  proceed. There is no time limit by default. An optional *Pre-deploy Timeout* (1–3600 s) removes the
  container and fails the deploy with `Pre-deploy command timed out after N seconds`. The docs'
  example is migrations. Railway warns against relying on Wait-for-CI for a must-run migration,
  because a cancelled workflow does not block, and recommends the pre-deploy command instead.
- **Wait for CI.** Deploys wait (`WAITING`) for every GitHub Actions check suite on the commit. A
  failed workflow skips the deploy. Skipped or neutral never blocks. A cancelled workflow blocks
  only if no other workflow on the commit passed. After 2 hours the deploy is skipped. Checks from
  other GitHub apps are ignored.
- **Rollback** redeploys an old deployment's **image plus its variables**, within the plan's
  image-retention window. Redeploy reuses the same code and config. `usePreviousImageTag` avoids a
  rebuild.
- **Crash handling.** Auto-restart per policy. After the budget is spent the status is `CRASHED`
  and members are notified. Deploy logs stay addressable by deployment id after the container is
  gone. A deployment that exits 0 is "Completed", not crashed.
- **Approval gate** for unknown committers on private repos (`NEEDS_APPROVAL`, `deploymentApprove`).
- **Webhooks**: project-level and fired for deployment status changes in every environment
  (`type: "Deployment.failed"`, plus workspace, project, environment with `isEphemeral`, service and
  deployment ids, and commit metadata). Delivery is retried 3× with exponential backoff and is
  best-effort, unordered and **unsigned**. Railway's own advice is to add a secret header and to
  "reconcile against the public API" rather than trust the webhook.

---

## 8. Ops

- **Logs.** Separate build, deploy, environment, HTTP and DNS logs. A filter language
  (`@level:error AND "failed to send batch"`, numeric comparisons on JSON attributes). Structured
  JSON logs (one line, `message` + `level` + any attributes) are parsed and normalised. **500 lines
  per second per replica**; anything over is dropped with a visible warning. Retention: Free 3 days,
  Hobby 7, Pro 30, Enterprise up to 90. There is no log drain, so forwarders or OpenTelemetry are
  needed. The newer RailQL observability page merges logs, traces and metrics.
- **Metrics.** CPU, memory, disk and network per service, shown summed or per replica. The API
  `metrics` query also exposes limits, ephemeral disk and backup usage. Database metrics and query
  stats live in the database view. Railway publishes no database SLA and leaves alerting to the user.
- **Replicas.** `numReplicas`, or `multiRegionConfig{region: {numReplicas}}`. Each replica gets the
  plan's full per-replica allowance (Pro: 24 vCPU and 24 GB). Public traffic goes to the nearest
  region, then is spread at random. **No sticky sessions.** Changing replicas is a staged change that
  scales **without a full redeploy**, and removed replicas drain gracefully. Each replica has its own
  `RAILWAY_REPLICA_ID`. **Volumes and replicas are mutually exclusive.**
- **Regions.** `us-west2`, `us-east4-eqdc4a`, `europe-west4-drams3a`, `asia-southeast1-eqsg3a`, all on
  Railway Metal (its own hardware). Changing region is zero-downtime unless a volume has to migrate.
- **Volumes.** One per service, mounted at `mountPath`. Default size Free 0.5 GB, Hobby 5 GB, Pro
  50 GB (self-serve up to 1 TB). Live resize with no downtime, except that **at 100% full Railway does
  an offline resize that restarts the service**. HA databases auto-grow. No downsizing. Scheduled and
  manual backups, plus point-in-time recovery for Postgres and MySQL. A deleted volume can be
  restored for 48 h. A non-root image may need `RAILWAY_RUN_UID=0`.
- **Cron services.** Any service with a `cronSchedule` becomes a job. Five-field crontab in **UTC**,
  at least 5 minutes between runs (`*/7` is rejected because of the hour wrap), and timing can drift
  by a few minutes. **If the previous run is still going, the new run is skipped.** Railway does not
  kill a run that never exits, so the job must exit and close its connections.
  `railway cron list/run` shows runs and triggers one manually. Use cron for short tasks, not
  servers.
- **Serverless (app sleeping).** Inactivity is measured from **outbound** packets only, 5 minutes
  sampled, so a service sleeps 5–10 minutes after its last outbound packet. Inbound requests count
  only through the response they cause. Private-network traffic counts, and DB pools and telemetry
  keep a service awake. The first request wakes the service and **may get a 502**. The setting only
  applies to containers created after it is enabled. Status `SLEEPING`.
- **Ephemeral disk** per deployment: 1 GB Free, 100 GB paid. Exceeding it forces a stop and
  redeploy.

---

## 9. Lessons for DeployAt

Ordered by value to non-technical users. Each lesson says what Railway does, what DeployAt should
build, and where that work lands on Coolify. Coolify specifics are general v4 knowledge, so verify
them against our instance.

1. **Reference variables, resolved by DeployAt at deploy time.** Store env values as *templates*
   per `DeployTarget`, e.g. `ConnectionStrings__Default=${{database.CONNECTION_STRING}}` and
   `Cors__Origins=${{website.PUBLIC_URL}}`. Render them into Coolify env vars on every deploy, per
   environment. Keep an "unrendered" view in the UI, as Railway's `variables(unrendered:true)` does.
   This replaces guessing: the CORS wiring gap ("a guessed key-name list") becomes an explicit
   reference that DeployAt writes and can verify. It also fixes rot, because a changed domain
   re-renders on the next deploy instead of living as a stale literal. Expose a fixed set of
   platform variables for every target (`DEPLOYAT_PUBLIC_URL`, `DEPLOYAT_PRIVATE_HOST`, `PORT`,
   `DEPLOYAT_GIT_COMMIT_SHA`) so templates have something stable to point at. On Coolify, the private
   host is the container's network alias on the shared destination network. Fill it in from the
   Coolify API, never from a hardcoded value.

2. **Order deploys from the reference graph, not from role conventions.** Railway deploys a
   referenced service before the one that references it, follows chains transitively, and breaks
   cycles by deploying in parallel. DeployAt already builds a deployment graph in Core. Derive the
   edges from rendered references (website → server → database) and chain the per-target Hangfire
   jobs with continuations instead of enqueuing them all at once. Railway does *not* order plain push
   deploys. DeployAt can do better, because one DeployAt deploy is always a batch.

3. **Watch paths in our GitHub webhook handler.** `GitHubWebhookHandler.HandlePushAsync` currently
   deploys every project tracking the branch. Add per-target watch patterns (gitignore syntax,
   repo-root-relative, defaulting to the target's root directory plus shared files such as lockfiles
   and `Directory.Build.props`). Match them against the push payload's
   `commits[].added/modified/removed`. Fall back to the compare API when the payload is truncated,
   and treat "could not determine the changed files" as *deploy*, never as *skip*. A skipped deploy
   is recorded with its reason ("nothing under `client/` changed"), as Railway's `SKIPPED` +
   "Show Skipped" does. That keeps "found nothing to deploy" and "could not look" apart.

4. **Healthcheck-gated cutover as the default, with the old container kept on failure.** Railway
   never routes to a deployment that did not answer 2xx within 300 s, and the old one keeps serving.
   DeployAt generates the server's health endpoint and Dockerfile already, so it should always set a
   health check path on the Coolify application. Coolify's rolling update only holds the old
   container when a healthcheck exists and the app has no fixed host-port mapping. Two Railway
   details are worth copying exactly. First, the probe's `Host` header: host-filtering apps (ASP.NET
   `AllowedHosts`) reject probes, so the generated config must allow the probe host. Second, a
   distinct failure reason "new version never became healthy, old version still serving", which the
   failure analyzer should report as different from a build failure.

5. **A pre-deploy step for migrations, using the new image before traffic moves.** Railway runs
   `preDeployCommand` in a throwaway container from the *new* image, with runtime variables and the
   private network, no volumes, no retries and an optional timeout, and refuses to cut over on
   failure. This is the place to apply EF migrations ("Only .NET apps get their schema applied") and
   to run the migration-chain validation the standing rules require, *before* the app boots rather
   than `Migrate()` inside `Program.cs`. On Coolify, check whether the pre-deployment command runs in
   the old or the new container before relying on it **[unverified]**. Otherwise DeployAt can run the
   one-shot step itself through the generated entrypoint, guarded by a migration lock and gated
   before the healthcheck can pass.

6. **Keep runtime logs per deployment, independent of the container.** Railway's `deploymentLogs`
   are keyed by deployment id and retained for days, so a crashed container's last words survive.
   This is exactly our open gap ("`runtime-logs` can't read a stopped container's crash"). Stream the
   first N minutes of runtime output after every deploy into `DeploymentLog`, as is already done for
   build logs, so a crash-loop is captured before Coolify recycles the container. Add Railway's
   post-restart-budget state: after K restarts, mark the target `crashed` and notify once.

7. **Batch variable writes and redeploy once ("staged changes").** Railway turns any variable edit
   into a changeset, applies it with a single redeploy per affected service, and offers
   `variableCollectionUpsert` + `skipDeploys`. DeployAt's gap "env-var upserts still loop one key at a
   time" should be closed this way: collect all writes for a target, upsert them in one Coolify bulk
   call, then deploy once. Show the user the diff (old → new, values redacted) before applying, which
   is the Railway review panel.

8. **Snapshot the resolved config with its provenance on every deployment, and roll back to image
   plus variables.** Railway shows, per deployment, which setting came from the repo file and from
   which line, and a rollback restores *both* the image and the variables. DeployAt should persist on
   each `DeploymentTarget` the rendered env (hashed or encrypted), the generated-file hashes, the
   commit, and a source tag for each setting (`detected` / `generated` / `user` / `repo-file`). That
   makes "what changed since the last good deploy" answerable, and lets rollback be a real button: on
   Coolify, redeploy the previous image tag with the stored env. **[unverified]** How long Coolify
   keeps previous images locally needs checking.

9. **Database wiring: private by default, public as a separate variable.** The Postgres template's
   whole wiring is `DATABASE_URL` built from references to `RAILWAY_PRIVATE_DOMAIN` and a
   `${{secret(32)}}` password generated once. Turning on public access adds `DATABASE_PUBLIC_URL` and
   leaves the private URL alone. DeployAt's gap "a provisioned Coolify database is reachable from
   nothing outside its own container network" should get the same shape. The app always receives the
   internal URL. An explicit "allow outside access" action enables Coolify's public port, emits a
   second `*_PUBLIC_URL`, and is visible in the UI because it costs security. Copy the template
   details as well: a fixed data mount path, a drain period of 60 s for databases, and backups on by
   default.

10. **Stage one target per deployable workspace package (monorepo import).** Railway's import
    detects pnpm, npm, yarn and bun workspaces, *stages* one service per deployable package with
    filtered build and start commands and watch paths, drops config and test packages, and makes the
    user confirm. DeployAt's scanner (`RepositoryLayoutResolver`, and the open
    `ServerBuildProfileDiscovery` sibling-ranking gap) should produce the same output: a staged list
    of candidate targets, each with root directory, commands and watch paths, plus a stated reason for
    every excluded package, which the user confirms in the wizard. For .NET, Railpack's rule is a
    useful floor: a directory with a `*.csproj` is a candidate.

11. **Make "could not build this" explain itself.** Railpack's failure lists the supported
    languages *and the file tree it actually saw*, and a missing start command comes with
    framework-specific advice. DeployAt's scan and Dockerfile generation should fail the same way:
    show what was looked at, what was expected, and the one setting that would fix it. This is the
    standing "an absence must say which absence" rule applied to detection.

12. **PR environments on Coolify preview deployments, Railway-style.** Coolify v4 can build preview
    deployments per PR through its GitHub App **[verify]**. The Railway behaviour worth reproducing on
    top of that:
    - Clone the base environment's targets and render references *against the preview's own* hosts.
    - Give a preview database a fresh empty volume and new credentials. Never point a preview at
      production data.
    - Do not copy DeployAt-generated secrets marked sensitive unless asked, and say which ones were
      withheld.
    - Deploy only targets whose watch paths changed, plus their reference dependencies.
    - Tear everything down on PR close or merge, idempotently and re-run by the hourly sweep. This is
      the "fix must reach existing resources" rule: a missed close event must not leak a preview.
    - Refuse PRs from accounts outside the project.
    - Post one PR comment listing URLs and skipped targets, edited in place rather than re-posted,
      because writes to the user's repo are product surface.

13. **Inject `PORT` and own the port in exactly one place.** Railway injects `PORT`, health-checks
    on it, and *detects* the listening port when a domain is created. DeployAt should set `PORT` on
    every target and write the same value to Coolify's exposed port. It must never write Traefik
    labels by hand, which is the compose-deployments gap ("proxy labels freeze a stale port"). After
    deploy, compare the port the container actually listens on with the declared one and flag a
    mismatch.

14. **Encode Railway's hard constraints as refusals, not advice.** A volume forbids replicas and
    makes every redeploy briefly unavailable. Cron jobs need at least 5-minute spacing in UTC, skip a
    run while the previous one is still going, and must exit. Serverless wakes with a possible 502.
    DeployAt should refuse "2 replicas" on a target with a volume, warn in the deploy log that a
    volume-backed target has a short cutover outage, and map scheduled jobs onto Coolify scheduled
    tasks with the same skip-if-running and must-exit semantics.

15. **Wait for CI before auto-deploying.** Railway's rules are easy to copy into the webhook
    handler: wait for every GitHub Actions check suite on the pushed SHA, skip on failure, ignore
    skipped or neutral runs, ignore a cancelled run if another workflow passed, and give up after 2 h.
    This pairs with the open "can what is in the repo still be deployed" gap. A red CI on the
    deployed branch is visible before DeployAt builds anything.

Railway features that do **not** map well, and that DeployAt should not chase: multi-region
replicas with edge routing, the outbound-traffic serverless model (Coolify has no equivalent
idle-to-zero), and the CLI-applied IaC graph. DeployAt's users will not run a CLI. Its equivalent is
DeployAt's own database and the files it commits.

---

## 10. Sources

Official documentation (the `.md` form of each page was fetched):

- https://docs.railway.com/llms.txt (index)
- https://docs.railway.com/config-as-code and https://docs.railway.com/config-as-code/reference
- https://docs.railway.com/infrastructure-as-code
- https://docs.railway.com/builds/build-configuration
- https://docs.railway.com/builds/railpack
- https://docs.railway.com/guides/dockerfiles (Dockerfile detection, `RAILWAY_DOCKERFILE_PATH`, ARG)
- https://docs.railway.com/deployments/reference
- https://docs.railway.com/deployments/deployment-actions (rollback, restart, dependency ordering)
- https://docs.railway.com/deployments/github-autodeploys (Wait for CI)
- https://docs.railway.com/deployments/pre-deploy-command
- https://docs.railway.com/deployments/start-command
- https://docs.railway.com/deployments/healthchecks
- https://docs.railway.com/deployments/restart-policy
- https://docs.railway.com/deployments/deployment-teardown
- https://docs.railway.com/deployments/monorepo
- https://docs.railway.com/deployments/staged-changes
- https://docs.railway.com/deployments/serverless
- https://docs.railway.com/deployments/regions
- https://docs.railway.com/deployments/scaling
- https://docs.railway.com/deployments/troubleshooting/no-start-command-could-be-found
- https://docs.railway.com/environments
- https://railway.com/guides/preview-deployments-with-pr-environments
- https://docs.railway.com/variables and https://docs.railway.com/variables/reference
- https://docs.railway.com/templates/create (template variable functions, `secret()`)
- https://docs.railway.com/networking/private-networking, …/how-it-works, …/library-configuration
- https://docs.railway.com/networking/tcp-proxy
- https://docs.railway.com/networking/public-networking
- https://docs.railway.com/networking/domains/working-with-domains (target ports, CNAME + TXT)
- https://docs.railway.com/databases and https://docs.railway.com/databases/postgresql
- https://docs.railway.com/volumes/reference
- https://docs.railway.com/storage-buckets
- https://docs.railway.com/cron-jobs
- https://docs.railway.com/observability/logs, …/metrics, …/webhooks
- https://docs.railway.com/projects
- https://docs.railway.com/integrations/api (endpoint, tokens, rate limits)
- https://docs.railway.com/integrations/api/manage-services, …/manage-deployments, …/manage-variables,
  …/manage-environments, …/manage-domains, …/manage-volumes, …/manage-projects, …/api-cookbook

API and source code:

- https://backboard.railway.com/graphql/v2. Schema committed at
  `src/DeployAI.Providers.Railway.GraphQL/schema.graphql`; live `template(code:"postgres")` query
  run unauthenticated on 2026-12-08.
- https://github.com/railwayapp/railpack at `4aeabc6`: `core/core.go`, `core/validate.go`,
  `core/providers/provider.go`, `core/providers/dotnet/dotnet.go`, `core/providers/node/{spa,workspace}.go`
- https://railpack.com/architecture/overview

Community (Central Station), used only for claims marked **[forum]**:

- https://station.railway.com/questions/railway-pr-preview-postgresql-volume-is-673125db (PR env volumes empty, new credentials)
- https://station.railway.com/questions/copy-volume-data-not-available-anymore-31671c4b (copy-volume-data removed)
- https://station.railway.com/questions/railway-environment-new-copy-does-not-f6f74e5a
- https://station.railway.com/questions/user-isn-t-on-the-railway-team-so-their-9251acad (NEEDS_APPROVAL)
- https://station.railway.com/questions/how-to-disable-needs-approval-e88c8974
- https://station.railway.com/questions/will-nixpacks-ever-be-fully-removed-f7984525 (Nixpacks status)
- https://station.railway.com/questions/railway-does-not-comment-pull-request-wh-b8fb35e5 (bot comment timing)
- https://station.railway.com/questions/pr-deployment-preview-url-is-wrong-link-38742cd9 (GitHub deployment status link)
- https://station.railway.com/questions/railway-toml-has-no-effect-what-replac-b623aa81 (cutoff date discussion)
- https://railway.com/changelog/2024-05-10-railway-station (railway-app bot comment improvements)
