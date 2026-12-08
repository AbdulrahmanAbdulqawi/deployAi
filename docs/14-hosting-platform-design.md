# 14 — Hosting platform design: outcomes, architecture, UML and plan

**Status:** design, 2026-12-08. It supersedes the plan section (Part 4) of
[`13-hosting-parity-plan.md`](13-hosting-parity-plan.md). That doc's Parts 1–3 still stand as the
short overview, except for the corrections listed in §0.3.

**Built from six studies in [`docs/research/`](research/):**

| Study | What it holds |
|---|---|
| [`vercel.md`](research/vercel.md) | Vercel's model, REST API, framework detection, promote/rollback, domains |
| [`railway.md`](research/railway.md) | Railway's GraphQL API, Railpack, monorepo import, reference variables, PR environments |
| [`render.md`](research/render.md) | Render's REST API, Blueprint (`render.yaml`), deploy pipeline and statuses, previews |
| [`detection-and-root-resolution.md`](research/detection-and-root-resolution.md) | How Vercel, Netlify, Railpack, Nixpacks and Heroku find "the app", read from their source code |
| [`coolify-api.md`](research/coolify-api.md) | Coolify v4.7.10's API, checked against its source: what we can build on and what we must work around |
| [`deployat-current-detection.md`](research/deployat-current-detection.md) | How DeployAt decides roots today, and the ~20 places where two answers disagree |

Claims in this doc carry the evidence of those studies. Where a study marked something unverified,
it stays unverified here.

---

## 0. Outcomes

### 0.1 The answer in one paragraph

None of the three platforms is the model on its own. Each is best at one layer:

- **Vercel** — *the release model.* A deployment is an immutable, commit-pinned value, and
  "production" is a pointer that can be moved back instantly.
- **Railway** — *the wiring and monorepo model.* Reference variables are resolved at every deploy;
  workspace packages are staged as services for the user to confirm; watch paths decide what
  redeploys; cutover is health-gated.
- **Render** — *the app description and the pipeline.* Typed services (web, private, worker, cron,
  static), references instead of copied strings, and a deploy pipeline with distinct failure states.
- **Netlify and Heroku**, not on the list, turned out to have the best *detection* ideas: Netlify
  keeps "workspace root" and "app root" apart, and Heroku reads a `.sln` and sorts its projects into
  web, worker and library.

DeployAt should combine these four ideas on top of Coolify. Coolify supplies nearly every runtime
primitive needed, but its defaults are unsafe for a platform: no health gating, no network isolation,
and environment-variable "preview twins" that copy production secrets. So DeployAt must set every
one of those explicitly.

### 0.2 Best approach per concern

| Concern | Vercel | Railway | Render | **DeployAt takes** | On Coolify via |
|---|---|---|---|---|---|
| Finding the app ("root") | One Root Directory + framework detectors in an ordered data table | Root dir per service; JS workspace auto-import, staged for confirmation | User types root dir and commands; no detection | **Netlify/Heroku-style workspace map → units → per-unit detectors with evidence; Railway-style staged confirmation; seven separate roots** | `base_directory`, `dockerfile_location`, `publish_directory` written from one `DetectionResult` |
| Reading the repo | Clones | Clones | Clones | **Pin a commit SHA, one recursive git-tree call, batch-read manifests (~3–4 requests); cache by (repo, sha)** | — |
| Build | Framework presets; plain `Dockerfile` never beats a detected framework | Dockerfile, else Railpack (first-match provider order) | Native runtime or Docker, chosen by the user | **Explicit user Dockerfile/compose, then DeployAt-owned Dockerfile (.NET, build-time-env frontends), then Railpack (after a spike), then static** | `build_pack` |
| App description | `vercel.json` (partial) | `railway.json` — deprecated, read until 2027-01-01 | `render.yaml` Blueprint | **Internal, generated `AppSpec` shaped like a Blueprint; never written into the user's repo; reconciled both ways** | Reconciler over the applications/databases/storages/scheduled-tasks APIs |
| Service kinds | Static + functions (+ beta containers) | Service (+ cron schedule) | web, pserv, worker, cron, static | **Render's five kinds + datastores + storage** | App with or without domain, scheduled task, `databases/{engine}` |
| Wiring | Related Projects, system env vars | `${{Service.VAR}}` references, private DNS | `fromService` / `fromDatabase` / `generateValue` | **References stored, resolved on every deploy, plus `DEPLOYAT_*` system variables and `PORT`** | `envs/bulk`, container name on the tenant's network |
| Env vars | Per target, batch upsert, write-only secrets | Changesets, one redeploy | Full replace, three save modes | **One batched write per service per deploy, snapshot hash on the release, build-time flag from the framework's public prefix** | `PATCH envs/bulk`, `is_buildtime`, explicit `is_preview` |
| Release record | Immutable deployment + alias pointer | Image + variables | Artifact + env per deploy | **Release = sha + image tag + settings hash + env hash + provenance; production pointer per service** | Image `<uuid>:<sha>` |
| Cutover | Alias move | Health check 2xx within 300 s, old keeps serving | Health check, all instances healthy | **Always-on health check, rolling update, never compose for zero-downtime apps** | `health_check_*`, rolling update |
| Migrations | n/a | Pre-deploy container from the new image | Pre-deploy instance from the new artifact | **Migrate-then-start in the new image's entrypoint, under a lock, behind the health check; chain validated before deploy** | Entrypoint (Coolify's pre-deploy runs in the *old* container) |
| Rollback | Instant re-alias; holds new pushes | Image + variables | Old artifact + old env; dashboard pauses auto-deploy | **Redeploy release N's sha with its env snapshot; pause auto-deploy until resumed** | `POST /applications/{uuid}/rollback {commit}` or pinned `git_commit_sha` |
| Previews | Every push/PR | PR environment clones project; fresh DB volume | Preview environments with fresh DBs, expiry | **DeployAt-managed PR environments: fresh datastores, no production secrets, expiry, idempotent teardown** | Coolify environment per PR |
| Monorepo triggers | Skip unaffected projects; ignored-build step | Watch paths, `SKIPPED` shown | `buildFilter` paths | **Watch paths per service, computed from the reference closure; skipped deploys recorded with a reason** | DeployAt's own webhook handler |
| Overlapping deploys | Dedupe by sha | — | Run newest, skip intermediates | **One running + one pending per service, newest replaces pending; dedupe by (sha, settings, env)** | `cancel_previous` (v4.7) + Hangfire mutex |
| Failure reasons | Typed readyState | Step-level statuses | `build_failed` / `pre_deploy_failed` / `update_failed` + typed events | **Distinct statuses per stage + structured reasons (OOM, early exit, unhealthy, port mismatch)** | Deployment log + `docker inspect` facts |
| Domains | Config-check endpoint, TXT only when contested | Generated + custom | AAAA/CAA warnings | **Keep DeployAt's DNS-gated flow; add AAAA/CAA checks and one config-check shape** | `domains` |
| Capacity & tenancy | Managed | Managed | Managed | **Network per tenant on shared servers; dedicated server for untrusted tenants; limits always set** | `POST /servers/{uuid}/destinations`, `POST /servers/hetzner`, `limits_*` |

### 0.3 What the research changed

These are corrections to doc 13, or new facts that change priorities.

1. **Coolify's pre-deployment command runs in the old container, before the build.** Doc 13 assumed
   it ran in the new one. It cannot be the migration step. Migrations stay in the new image's
   entrypoint, behind the health check, which is what DeployAt already generates for .NET.
2. **Tenant isolation is answered, and the answer is "none by default".**
   - Every app and standalone database on a server joins the shared `coolify` network, reachable by
     container name.
   - Isolation needs one destination (Docker network) per tenant.
   - Even then, builds run with `--network host`.
   - So it is fine for a trusted tier, and untrusted tenants need their own server.
3. **Coolify already provisions Hetzner servers through its API** (`POST /cloud-tokens`,
   `POST /servers/hetzner`). DeployAt does not need its own Hetzner Cloud client.
4. **Exact-commit deploys need care.**
   - `POST /deploy` has no commit parameter.
   - `git_commit_sha` persists on the app once set, so it must be reset to `HEAD`, and deploys
     serialised per app.
   - `POST …/rollback {commit}` (v4.3+) works only for previously deployed commits.
   - Only ~2 images per server are kept, so a deep rollback rebuilds.
5. **Health checks are off by default in Coolify.** Without one, a container that crashes two
   seconds after start replaces a working one. Compose apps always have downtime.
6. **Environment-variable preview twins.**
   - Coolify creates a preview copy of every production variable, with the same key and value
     (`EnvironmentVariable.php:152`).
   - This is a strong lead for the "new app born with 14 duplicate variables" gap. Unconfirmed until
     read against a live app: DeployAt sets `is_preview` when writing, but its read path has not
     been checked.
   - It also means Coolify-native previews receive production secrets.
7. **Nixpacks — Coolify's default build pack — finds a `.csproj` anywhere in the tree and takes the
   first.** That can be a test project. It also defaults the port to 3000. .NET must never fall
   through to Nixpacks.
8. **Railway is dropping `railway.json` / `railway.toml`** (read until 2027-01-01). DeployAt's
   split-origin template wrote a `railway.toml` (`DeploymentTemplates/catalog.json:30`); those
   settings must move to Railway's API. *Done in item 0.7: the template is gone, and the Dockerfile
   path and restart policy are set through `serviceInstanceUpdate` on every deploy.*
9. **On Coolify v4.4+, `/logs` reads stopped containers and selects compose services.** Two
   runtime-diagnostics gaps are narrower than CLAUDE.md says. One case remains: a container that
   failed its health check during deploy is removed, and its output survives only in the deployment
   log.
10. **DeployAt's own root problems are structural, not a missing rule.**
    - App discovery and build context each have two or three independent answers.
    - Nothing persists the answer.
    - Deploy-time code re-derives it differently.
    - The settings panel overwrites stored config wholesale (verified:
      `project-config-panel.component.ts:371-404`, `ProjectsController.cs:466-470`).

    More detectors will not fix this. One snapshot and one result, consumed everywhere, will.

---

## 1. Design decisions

Each decision is written so that a future change can be checked against it.

**DD-1 · Every deploy is pinned to a commit SHA, and every read of the repository happens at that
SHA.**
- The branch is resolved to a SHA once, at the start.
- Detection, Dockerfile generation, env scanning, the Coolify build and verification all use that
  SHA.
- The SHA is stored on the release.
- *Why:* today the scan, the generated Dockerfile and Coolify's build can each see a different
  commit, and Coolify always builds HEAD.

**DD-2 · One snapshot, one detection result, consumed everywhere.**
- `RepositorySnapshot` (tree + manifests at a SHA, cached by `(repo, sha)`) feeds one
  `DetectionPipeline`, which produces one `DetectionResult`.
- No other component may answer "where is the app", "what is the build context" or "what is the
  entry project" by reading GitHub itself.
- *Why:* D1–D17 in the current-detection map are all two components answering the same question
  differently.

**DD-3 · Seven roots are separate fields: repository, workspace, app, build context, working
directory, output, start.**
- No field is reused for another meaning.
- The build context is derived from the reference closure: the lowest directory containing the app
  and every unit it depends on, extended to the workspace root when install runs there.

**DD-4 · Every detected value carries a status and evidence.**
- Status is one of `Detected`, `Defaulted`, `Inconclusive`, `UserSet`, `NotApplicable`.
- Evidence records the file and the fact that produced the value.
- *Why:* "found nothing" and "could not look" stay distinct, the standing rule, and the user sees
  *why* a choice was made.

**DD-5 · A user's choice is an override with a fingerprint, and it survives re-detection.**
- Overrides are stored per `(app, unit path, field)`, with the evidence fingerprint at the time.
- Detection re-runs on every deploy.
- If the evidence changed since the override was set, DeployAt keeps the override and tells the user
  "your repository changed since you chose this".
- Overrides are written field by field, never as a wholesale replace.

**DD-6 · The app is described by an internal `AppSpec`, generated from detection plus overrides,
never written into the user's repository.**
- It is shaped like Render's Blueprint: typed services, datastores, storage, env bindings as
  references, environments.
- It can be *exported* for the curious. A repo file such as `deployat.json` or `render.yaml` is read
  as explicit evidence, never written.

**DD-7 · A reconciler makes Coolify match the `AppSpec` on every deploy, in both directions.**
- It creates, updates and — with the user's consent shown in the plan — deletes.
- Nothing happens "only at creation", so a fix always reaches existing resources.

**DD-8 · A release is immutable, and production is a pointer.**
- A release records: SHA, image tag, settings hash, env snapshot hash, and the provenance of each
  setting.
- Each service has a `CurrentReleaseId`.
- Rollback moves the pointer by redeploying the release's SHA with its env snapshot, and pauses
  auto-deploy until the user resumes it.

**DD-9 · Health-gated rolling cutover is always on.**
- Every web or private service gets a health check: a generated endpoint, a framework default, or
  `/` for static and SSR.
- The image is guaranteed to have curl/wget, or a `cmd` check is used.
- Apps that need zero downtime are not deployed as compose.
- A failed health check is reported as "new version never became healthy, old version still
  serving", never as an outage.

**DD-10 · Migrations run in the new image, under a lock, before it reports healthy.**
- Migrations happen in the entrypoint (migrate-then-start), ahead of the health check, under a
  database advisory lock.
- The migration chain is validated before the deploy starts.
- *Why:* Coolify has no "run on the new image before traffic" hook.

**DD-11 · Environments are first-class; previews are DeployAt-managed.**
- Each environment maps to one Coolify environment.
- A PR environment gets fresh datastores, its own references, no production secrets, and an expiry.
- Teardown is idempotent and re-run by the hourly sweep.
- Every env write states `is_preview` explicitly.

**DD-12 · Tenancy is a placement decision.**
- **Trusted tier:** shared server, one Coolify destination per tenant, `include_network_hosts_in_build=false`.
- **Untrusted or paying-isolated tier:** dedicated server via `POST /servers/hetzner`.
- **Always:** `limits_*` set, never `custom_docker_run_options` or `fs_path` from user input.

**DD-13 · Coolify features are gated on `GET /version`.**
- Rollback (v4.3), previews API (v4.4), logs by service (v4.4), scoped tokens (v4.6),
  `cancel_previous` (v4.7).
- An unsupported instance gets the fallback path, said plainly.

**DD-14 · One deploy per service at a time.**
- At most one running and one pending deploy; the newest pending replaces the older one.
- A deploy whose `(sha, settings hash, env hash)` already has a live release is a no-op, reported as
  such.

---

## 2. Architecture

### 2.1 Components

```mermaid
flowchart LR
    subgraph GH[GitHub]
        Repo[(User repository)]
        Hooks[push / pull_request webhooks]
        Checks[Deployments + commit statuses]
    end

    subgraph DA[DeployAt API]
        WH[WebhookHandler<br/>watch paths, CI wait]
        SNAP[RepositorySnapshotService<br/>SHA pin, git tree, batch reads, cache]
        DET[DetectionPipeline<br/>workspace map → units → detectors]
        SPEC[AppSpecService<br/>detection + overrides + references]
        PLAN[DeployPlanner<br/>diff spec vs live, order by references]
        REL[ReleaseEngine<br/>coalesce, pin, deploy, gate, pointer]
        GEN[GeneratedFileService<br/>owned Dockerfiles, health endpoint, markers]
        VER[Verification + FleetSweep]
        ENV[EnvironmentService<br/>production, staging, PR envs]
        CAP[PlacementService<br/>servers, destinations, limits]
        DB[(PostgreSQL)]
    end

    subgraph CO[Coolify v4]
        CAPI[Coolify API]
        Q[Deploy queue + build]
        TR[Traefik + Let's Encrypt]
    end

    subgraph HZ[Hetzner]
        S1[Server A<br/>destination per tenant]
        S2[Server B<br/>dedicated tenant]
        OS[(Object storage)]
    end

    DNS[DNS providers<br/>Cloudflare / Porkbun]

    Hooks --> WH --> REL
    Repo --> SNAP --> DET --> SPEC
    SPEC --> PLAN --> REL
    REL --> GEN --> Repo
    REL --> CAPI
    ENV --> SPEC
    CAP --> CAPI
    CAPI --> Q --> S1
    CAPI --> S2
    TR --> S1
    REL --> VER
    VER --> CAPI
    REL --> Checks
    REL --> DNS
    SPEC --> OS
    SNAP --- DB
    SPEC --- DB
    REL --- DB
```

Layering is unchanged (`Api → Infrastructure + Providers → Core`):
- **Core:** the `AppSpec`, `DetectionResult` and `Release` types, and the provider interfaces.
- **Infrastructure:** snapshot and detectors.
- **Providers/Coolify:** reconciler partials.
- **Api:** the pipeline orchestration and jobs.

### 2.2 Domain model — the `AppSpec`

```mermaid
classDiagram
    class App {
        +Guid Id
        +string RepoFullName
        +string DefaultBranch
        +bool AutoDeploy
        +bool AutoDeployPausedByRollback
    }
    class Environment {
        +Guid Id
        +string Name
        +EnvironmentKind Kind
        +string Branch
        +int? PullRequestNumber
        +DateTime? ExpiresAt
        +string CoolifyEnvironmentUuid
        +EnvironmentState State
    }
    class Service {
        +Guid Id
        +string Name
        +ServiceKind Kind
        +string AppRoot
        +BuildSpec Build
        +RunSpec Run
        +string[] WatchPaths
        +ResourceLimits Limits
    }
    class ServiceInstance {
        +Guid Id
        +string CoolifyAppUuid
        +string CoolifyDestinationUuid
        +string CoolifyServerUuid
        +Guid? CurrentReleaseId
    }
    class BuildSpec {
        +Builder Builder
        +string BuildContext
        +string WorkingDirectory
        +string InstallCommand
        +string BuildCommand
        +string OutputDirectory
        +string DockerfilePath
        +bool DockerfileOwnedByDeployAt
    }
    class RunSpec {
        +string StartCommand
        +int Port
        +string HealthPath
        +string MigrateCommand
        +string CronSchedule
    }
    class EnvBinding {
        +string Key
        +ValueSource Source
        +bool BuildTime
        +bool Secret
        +string LiteralOrRef
    }
    class Datastore {
        +string Name
        +Engine Engine
        +string Version
        +bool PublicAccess
    }
    class StorageBucket {
        +string Name
        +string[] CorsOrigins
    }
    class SpecOverride {
        +string UnitPath
        +string Field
        +string Value
        +string EvidenceFingerprint
        +string SetBy
    }
    App "1" --> "*" Environment
    App "1" --> "*" Service
    App "1" --> "*" Datastore
    App "1" --> "*" StorageBucket
    App "1" --> "*" SpecOverride
    Service "1" --> "*" EnvBinding
    Service "1" --> "*" ServiceInstance : one per environment
    Environment "1" --> "*" ServiceInstance
    Service --> BuildSpec
    Service --> RunSpec
```

Enumerations:

| Enum | Values |
|---|---|
| `ServiceKind` | `Static` · `Web` · `Private` · `Worker` · `Cron` |
| `Builder` | `UserDockerfile` · `UserCompose` · `OwnedDockerfile` · `Railpack` · `Static` · `Nixpacks` (never for .NET) |
| `ValueSource` | `Literal` · `Secret` · `Generated` (once, kept if present) · `Reference` (`${{api.PUBLIC_URL}}`, `${{db.DATABASE_URL}}`) · `System` (`PORT`, `DEPLOYAT_*`) |
| `EnvironmentKind` | `Production` · `Staging` · `Preview` |
| `Engine` | `Postgres` · `Redis` · `MySql` · `MariaDb` · `MongoDb` |

**How the existing entities evolve.** They are extended, not renamed, to keep migrations and churn
small:

| Today | Becomes |
|---|---|
| `Project` | `App` (add `AutoDeployPausedByRollback`) |
| `DeployTarget` | `ServiceInstance`. Add `EnvironmentId`, `ServiceId`, the persisted Coolify project/environment/server/destination uuids, and `CurrentReleaseId`. `ConfigJson` splits into `Service.Build`/`Run` plus `SpecOverride` rows. |
| `Deployment` | `Release` (add `TriggerKind`, `CommitSha` made mandatory) |
| `DeploymentTarget` | `ServiceRelease` (add `ImageTag`, `SettingsHash`, `EnvHash`, `ProvenanceJson`, `Stage`, `FailureReason`) |
| new | `Environment`, `Service`, `SpecOverride`, `RepositorySnapshot` |

### 2.3 Detection model

This is the `DetectionResult` from [`detection-and-root-resolution.md` §1.1](research/detection-and-root-resolution.md),
shown here with the stages that produce it.

```mermaid
classDiagram
    class RepositorySnapshot {
        +string Owner
        +string Repo
        +string CommitSha
        +PathIndex Tree
        +Map~string,Blob~ Manifests
        +bool Truncated
        +string[] UnreadablePaths
        +int RequestsSpent
    }
    class DetectionResult {
        +WorkspaceRoot[] Workspaces
        +Unit[] Units
        +DeployableUnit[] Deployables
        +Ambiguity[] Ambiguities
        +bool IsInconclusive
    }
    class WorkspaceRoot {
        +string Path
        +Ecosystem Ecosystem
        +string Manager
        +string LockfilePath
        +string[] MemberGlobs
    }
    class Unit {
        +string AppRoot
        +UnitKind Kind
        +string ManifestPath
        +string[] DependsOn
    }
    class DeployableUnit {
        +ServiceKind Role
        +DetectedValue Framework
        +DetectedValue BuildContext
        +DetectedValue WorkingDirectory
        +DetectedValue BuildCommand
        +DetectedValue StartCommand
        +DetectedValue OutputDirectory
        +DetectedValue Port
        +DetectedValue HealthPath
    }
    class DetectedValue {
        +object Value
        +DetectionStatus Status
        +double Confidence
        +Evidence[] Evidence
    }
    class Evidence {
        +string Path
        +string Fact
        +string Detector
        +int Tier
    }
    class IDetector {
        <<interface>>
        +string Slug
        +Ecosystem Ecosystem
        +Match(Unit, RepositorySnapshot) DetectorMatch
    }
    class FrameworkRecord {
        +string Slug
        +Rule[] Every
        +Rule[] Some
        +string[] Supersedes
        +bool Fallback
        +Defaults Defaults
        +string PublicEnvPrefix
    }
    RepositorySnapshot <.. DetectionResult : built from
    DetectionResult --> "*" WorkspaceRoot
    DetectionResult --> "*" Unit
    DetectionResult --> "*" DeployableUnit
    DeployableUnit --> Unit
    DeployableUnit --> "*" DetectedValue
    DetectedValue --> "*" Evidence
    IDetector <|.. FrameworkRecord : data-driven
```

Evidence tiers, strongest first: explicit config (5) > own-manifest dependency (4) > config file only
(3) > dependency hoisted from a parent manifest (1).

Detectors are data records in a Vercel-style table (`every`/`some`, `supersedes`, `fallback`,
`publicEnvPrefix`). A plain record per framework is the "one class plus a registration" principle
applied to detection. .NET uses a Heroku-style solution reader: parse `.sln`/`.slnx`, classify each
project by SDK and `OutputType`, and treat referenced projects as libraries that widen the build
context.

### 2.4 Release model

```mermaid
classDiagram
    class Release {
        +Guid Id
        +Guid EnvironmentId
        +string CommitSha
        +string CommitMessage
        +TriggerKind Trigger
        +ReleaseStatus Status
        +DateTime CreatedAt
    }
    class ServiceRelease {
        +Guid Id
        +Guid ServiceInstanceId
        +ServiceReleaseStage Stage
        +string CoolifyDeploymentUuid
        +string ImageTag
        +string SettingsHash
        +string EnvHash
        +string ProvenanceJson
        +FailureReason? Failure
        +string SkipReason
    }
    class ServiceInstance {
        +Guid? CurrentReleaseId
    }
    class EnvSnapshot {
        +string Hash
        +byte[] EncryptedValues
    }
    Release "1" --> "*" ServiceRelease
    ServiceRelease --> EnvSnapshot
    ServiceInstance --> ServiceRelease : current (pointer)
```

| Enum | Values |
|---|---|
| `TriggerKind` | `Push` · `Manual` · `Rollback` · `ConfigChange` · `SpecChange` · `PullRequest` · `Platform` |
| `FailureReason` | `CodeBuild` · `ImageBuild` · `MigrationFailed` · `NeverHealthy` · `PortMismatch` · `OomKilled` · `EarlyExit` · `CrashLoop` · `ProviderError` · `Inconclusive` |

`FailureReason` extends `DeploymentFailureAnalyzer`'s categories.

### 2.5 Provider seam

New Core interfaces follow the existing pattern: one interface per capability, implemented as a
partial on `CoolifyProvider`.

```mermaid
classDiagram
    class IRepositorySnapshotSource {
        <<interface>>
        +GetAsync(repo, ref) RepositorySnapshot
    }
    class IDetectionPipeline {
        <<interface>>
        +Detect(RepositorySnapshot, SpecOverride[]) DetectionResult
    }
    class IAppSpecService {
        +Build(DetectionResult, SpecOverride[], Environment) AppSpec
        +ResolveReferences(AppSpec, LiveState) ResolvedSpec
    }
    class IProviderAppReconciler {
        <<interface>>
        +ReadLiveState(Environment) LiveState
        +Plan(ResolvedSpec, LiveState) ReconcilePlan
        +Apply(ReconcilePlan) ApplyResult
    }
    class IProviderReleases {
        <<interface>>
        +DeployCommit(ServiceInstance, sha, force) string
        +Rollback(ServiceInstance, sha) string
        +GetStage(deploymentId) ServiceReleaseStage
    }
    class IProviderScheduledTasks {
        <<interface>>
        +Upsert(ServiceInstance, CronSpec)
        +Remove(ServiceInstance, name)
    }
    class IProviderStorages {
        <<interface>>
        +Ensure(ServiceInstance, VolumeSpec)
    }
    class IProviderPlacement {
        <<interface>>
        +EnsureDestination(server, tenant) string
        +ProvisionServer(spec) string
    }
    class CoolifyProvider {
        <<partial>>
    }
    IProviderAppReconciler <|.. CoolifyProvider : .Reconcile.cs
    IProviderReleases <|.. CoolifyProvider : .Releases.cs
    IProviderScheduledTasks <|.. CoolifyProvider : .ScheduledTasks.cs
    IProviderStorages <|.. CoolifyProvider : .Storages.cs
    IProviderPlacement <|.. CoolifyProvider : .Placement.cs
    IDetectionPipeline ..> IRepositorySnapshotSource
    IAppSpecService ..> IDetectionPipeline
```

Dispatch stays on `ServiceKind`/role, never on provider name. Railway and Vercel keep their current
interfaces. They implement the new ones only where their APIs can: Railway has rollback and
scheduled jobs; Vercel has promote.

---

## 3. Behaviour

### 3.1 Scan and confirm (first connection)

```mermaid
sequenceDiagram
    actor User
    participant UI as Wizard
    participant API as DeployAt API
    participant SN as SnapshotService
    participant GH as GitHub
    participant DP as DetectionPipeline
    participant SP as AppSpecService
    participant DB as DeployAt DB

    User->>UI: Pick repository
    UI->>API: GET deployment-plan
    API->>SN: Snapshot(repo, defaultBranch)
    SN->>GH: GET branch → SHA
    SN->>DB: cached (repo, SHA)?
    alt miss
        SN->>GH: GET git/trees/SHA?recursive=1
        SN->>GH: GraphQL batch read of manifests
        SN->>DB: store snapshot
    end
    API->>DP: Detect(snapshot, overrides=∅)
    DP-->>API: units, deployables, evidence, ambiguities
    API->>SP: Build AppSpec (Production)
    SP-->>API: staged services, datastores, references
    API-->>UI: "We found: website in client/ (Angular, because angular.json),<br/>API in server/Shop.Api (.NET web project in Shop.sln), Postgres (Npgsql)"
    alt ambiguity
        UI-->>User: one plain question with a folder picker
        User->>UI: answer
        UI->>API: PUT override(field, value)
        API->>DB: SpecOverride + evidence fingerprint
    end
    User->>UI: Confirm
    UI->>API: POST from-plan
    API->>DB: App, Services, Environment(production), ServiceInstances
```

### 3.2 Deploy (push to production)

```mermaid
sequenceDiagram
    participant GH as GitHub
    participant WH as WebhookHandler
    participant RE as ReleaseEngine
    participant SN as Snapshot+Detection
    participant SP as AppSpec+Planner
    participant GF as GeneratedFiles
    participant CO as Coolify
    participant VE as Verification

    GH->>WH: push(sha, changed files)
    WH->>WH: match watch paths per service
    WH->>RE: Release(env=production, sha, services=affected)
    Note over WH,RE: unaffected services recorded as Skipped with a reason
    RE->>RE: coalesce per service (one running + one pending)
    RE->>SN: snapshot + detect at sha (cached)
    SN-->>RE: DetectionResult
    RE->>SP: build spec, resolve references against live state
    SP-->>RE: ReconcilePlan (creates / updates / deletes-needing-consent)
    RE->>GF: ensure owned files at sha (marker-checked, never overwrite a user file)
    GF-->>RE: unchanged / one commit (rare)
    RE->>CO: apply plan: PATCH app settings, envs/bulk (is_preview explicit), health check, limits
    loop services in reference order
        RE->>CO: PATCH git_branch + git_commit_sha=sha
        RE->>CO: POST deploy(uuid) [force only if build-time env changed]
        CO-->>RE: deployment uuid
        RE->>CO: poll deployment (build → health → swap)
        alt healthy
            RE->>RE: ServiceRelease=Live, pointer → this release
        else never healthy
            RE->>RE: Failed(NeverHealthy), old release still serving
        end
        RE->>CO: PATCH git_commit_sha=HEAD (reset)
    end
    RE->>VE: verify real usage
    RE->>GH: deployment status + commit status with URL
```

### 3.3 Rollback

```mermaid
sequenceDiagram
    actor User
    participant UI
    participant RE as ReleaseEngine
    participant DB
    participant CO as Coolify

    User->>UI: "Go back to Tuesday's version"
    UI->>RE: Rollback(service, releaseN)
    RE->>DB: load releaseN (sha, env snapshot, settings hash)
    RE->>DB: App.AutoDeployPausedByRollback = true
    RE->>CO: envs/bulk = releaseN env snapshot
    alt Coolify ≥ 4.3 and image retained
        RE->>CO: POST applications/{uuid}/rollback {commit: sha}
    else
        RE->>CO: PATCH git_commit_sha=sha, POST deploy (rebuild)
    end
    CO-->>RE: healthy
    RE->>DB: pointer → new ServiceRelease(trigger=Rollback)
    RE-->>UI: "Live again on <commit>. New pushes are held until you resume."
    Note over UI: Warns that database migrations are not undone
```

### 3.4 Pull-request preview

```mermaid
sequenceDiagram
    participant GH as GitHub
    participant WH as WebhookHandler
    participant EN as EnvironmentService
    participant RE as ReleaseEngine
    participant CO as Coolify
    participant SW as FleetSweep

    GH->>WH: pull_request opened (PR 42, head sha)
    WH->>EN: EnsurePreview(app, 42)
    EN->>CO: POST projects/{p}/environments {name: pr-42}
    EN->>CO: create datastores (fresh, empty) in pr-42
    EN->>CO: create apps per service (destination = tenant network)
    EN-->>RE: Release(env=pr-42, sha)
    RE->>CO: deploy with references resolved against pr-42 hosts
    RE->>GH: deployment status: pr-42-app.<platform-domain>
    GH->>WH: pull_request synchronize
    WH->>RE: Release(env=pr-42, new sha, affected services only)
    GH->>WH: pull_request closed
    WH->>EN: Teardown(pr-42)
    EN->>CO: delete apps, datastores, environment
    SW->>EN: hourly: any preview past expiry or with a closed PR → Teardown
```

### 3.5 Service release lifecycle

```mermaid
stateDiagram-v2
    [*] --> Queued
    Queued --> Skipped: watch paths unaffected / identical live release
    Queued --> Superseded: newer pending deploy arrived
    Queued --> Preparing: snapshot, spec, owned files, settings applied
    Preparing --> Building
    Preparing --> Failed: config / provider error
    Building --> Starting: image ready (or reused for this sha)
    Building --> Failed: CodeBuild / ImageBuild
    Starting --> Migrating: entrypoint migrate step
    Migrating --> HealthChecking
    Migrating --> Failed: MigrationFailed (old still serving)
    Starting --> HealthChecking
    HealthChecking --> Live: healthy, traffic switched, pointer moved
    HealthChecking --> Failed: NeverHealthy / PortMismatch (old still serving)
    Live --> Verifying
    Verifying --> Live: real-usage checks pass
    Verifying --> Degraded: checks fail (offer rollback)
    Live --> Replaced: a newer release went live
    Degraded --> Replaced
    Live --> RolledBack: user rolled back past it
    Failed --> [*]
    Skipped --> [*]
    Superseded --> [*]
    Replaced --> [*]
    RolledBack --> [*]
```

### 3.6 Environment lifecycle

```mermaid
stateDiagram-v2
    [*] --> Provisioning: production at app creation / PR opened
    Provisioning --> Active: resources created, first release live
    Provisioning --> Failed: provider error (retried by sweep)
    Active --> Active: releases
    Active --> Expiring: preview idle past ExpiresAt / PR closed or merged
    Expiring --> TearingDown
    TearingDown --> Gone: all Coolify resources deleted (verified by listing)
    TearingDown --> TearingDown: partial delete, retried by sweep
    Failed --> Provisioning: retry
    Gone --> [*]
```

### 3.7 Data model (persistence)

```mermaid
erDiagram
    PROJECT ||--o{ ENVIRONMENT : has
    PROJECT ||--o{ SERVICE : defines
    PROJECT ||--o{ SPEC_OVERRIDE : pins
    PROJECT ||--o{ DATASTORE : uses
    SERVICE ||--o{ DEPLOY_TARGET : "instance per environment"
    ENVIRONMENT ||--o{ DEPLOY_TARGET : contains
    ENVIRONMENT ||--o{ DEPLOYMENT : "release"
    DEPLOYMENT ||--o{ DEPLOYMENT_TARGET : "service release"
    DEPLOY_TARGET ||--o{ DEPLOYMENT_TARGET : runs
    DEPLOY_TARGET |o--o| DEPLOYMENT_TARGET : "current (pointer)"
    REPOSITORY_SNAPSHOT }o--|| PROJECT : "cached by repo+sha"

    PROJECT { guid Id string GitHubRepoFullName string DefaultBranch bool AutoDeployEnabled bool AutoDeployPausedByRollback }
    ENVIRONMENT { guid Id guid ProjectId string Name string Kind string Branch int PullRequestNumber datetime ExpiresAt string CoolifyEnvironmentUuid string State }
    SERVICE { guid Id guid ProjectId string Name string Kind string AppRoot jsonb Build jsonb Run jsonb EnvBindings jsonb WatchPaths jsonb Limits }
    DEPLOY_TARGET { guid Id guid ServiceId guid EnvironmentId string ProviderName string ProviderProjectId string CoolifyServerUuid string CoolifyDestinationUuid guid CurrentReleaseId }
    DEPLOYMENT { guid Id guid EnvironmentId string GitCommitSha string Trigger string Status }
    DEPLOYMENT_TARGET { guid Id guid DeploymentId guid DeployTargetId string Stage string ImageTag string SettingsHash string EnvHash jsonb Provenance string FailureReason string SkipReason }
    SPEC_OVERRIDE { guid Id guid ProjectId string UnitPath string Field string Value string EvidenceFingerprint string SetBy datetime SetAt }
    DATASTORE { guid Id guid ProjectId string Name string Engine string Version bool PublicAccess }
    REPOSITORY_SNAPSHOT { string Repo string CommitSha jsonb Tree jsonb Manifests jsonb DetectionResult datetime CreatedAt }
```

---

## 4. How the `AppSpec` lands on Coolify

| AppSpec | Coolify | Endpoint | Notes |
|---|---|---|---|
| Environment | Environment in the app's Coolify project | `POST /projects/{uuid}/environments` | uuids persisted on `DeployTarget` (today re-derived) |
| `Web` service | Application with `domains` | `POST /applications/private-github-app` + `PATCH` | `health_check_enabled=true`, path/port/interval/retries/start period |
| `Private` service | Application, no `domains` | same | reached by container name on the tenant's destination |
| `Worker` | Application, no domain, `health_check_type=cmd` | same | `start_command` from Procfile `worker:` or detection |
| `Cron` | Scheduled task on the owning service | `POST /applications/{uuid}/scheduled-tasks` | runs `docker exec` in the running container; DeployAt adds overlap lock and history |
| `Static` | Application `build_pack=static` | same | `publish_directory` from `DetectedValue` |
| Builder | `build_pack` + `base_directory` + `dockerfile_location` | `PATCH /applications/{uuid}` | `railpack` only after the spike; never `nixpacks` for .NET |
| Exact commit | `git_branch`, `git_commit_sha` | `PATCH`, then `POST /deploy`, then reset to `HEAD` | serialised per app (DD-14) |
| Rollback | Retained image `<uuid>:<sha>` | `POST /applications/{uuid}/rollback {commit}` (v4.3+) | fallback: pinned rebuild |
| Env binding | Env var | `PATCH /applications/{uuid}/envs/bulk` | always send `is_preview`, `is_buildtime`, `is_literal`; read path ignores preview twins |
| Datastore | Standalone database | `POST /databases/{engine}` | on the tenant destination; public port only on request |
| Volume | Persistent storage | `POST /applications/{uuid}/storages` | blocks multi-server and zero-downtime; prefer object storage |
| Limits | `limits_memory`, `limits_cpus` | `PATCH /applications/{uuid}` | defaults by kind; never "0" |
| Tenant network | Destination | `POST /servers/{uuid}/destinations`, `destination_uuid` on create | `include_network_hosts_in_build=false` |
| Dedicated server | Hetzner server | `POST /cloud-tokens`, `POST /servers/hetzner` | async validate; poll `is_usable` |
| Superseded deploy | Cancel | `POST /deploy cancel_previous` (v4.7) / `POST /deployments/{uuid}/cancel` | plus DeployAt's own coalescing |

---

## 5. Plan

This replaces doc 13's Part 4. The order changes: **detection comes first**, because it is the
failure the owner hits most, and because every later phase consumes its output.

**Every phase obeys the standing rules:**
- tests shown failing before a bug fix;
- provider work tested at the boundary (MockHttp asserting request bodies);
- no operation that runs only at creation;
- "done" means the nightly reference corpus (§5.9) is green for that phase's rows.

### Phase 0 — Stop the bleeding (≈1 week)

| # | Fix | Where | Evidence |
|---|---|---|---|
| 0.1 | Never overwrite a Dockerfile DeployAt didn't write. Add a marker header to generated files; regenerate only if absent or marked. | `ServerDockerfileProvisioner`, `SsrWebsiteBuildProvisioner`, `GeneratedDeploymentFilePathRules` | Verified: upsert on any content difference |
| 0.2 | The settings panel writes only the fields the user changed, and the server merges instead of replacing. A folder pick applies to one target, not every target with the same provider. | `project-config-panel.component.ts:167-177, 371-404`, `ProjectsController.cs:466-470` | Verified |
| 0.3 | Pin and reset the commit on Coolify: PATCH `git_branch` + `git_commit_sha` before deploy, reset to `HEAD` after; serialise per app. | `CoolifyProvider.TriggerDeploymentAsync`, orchestrator commit-SHA block | `/deploy` has no commit parameter |
| 0.4 | Turn on health checks for every non-compose Coolify app with a known path; make generated images include curl, or use a `cmd` check. | config sync, `DotnetServerDockerfile`, `SsrFrontendDockerfile` | Off by default in Coolify |
| 0.5 | Read the Coolify env list honouring `is_preview`; confirm or refute the preview-twin cause of duplicate variables against a live app, then record the result in the gap doc. | `CoolifyProvider.Management` env read, `docs/gaps/provisioning-and-env-vars.md` | Strong lead, unconfirmed |
| 0.6 | Stop the SSR base-directory revert: the config sync must not undo the provisioner on the same deploy. | `SsrWebsiteBuildProvisioner`, `Management.cs` sync | D11 in the detection map |
| 0.7 | Move `railway.toml` settings (Dockerfile builder, restart policy) to Railway's API; stop generating the file. | `catalog.json:30`, `RailwayProvider.Settings` | Read until 2027-01-01 |
| 0.8 | Correct stale docs and comments: rollback comment; "can't create a Coolify project"; migration count; runtime-logs gaps on v4.4+. | `CLAUDE.md`, `docs/gaps/*` | — |

### Phase 1 — One snapshot, one detection result (≈3–4 weeks)

This phase is the root-resolution fix.

1. **`RepositorySnapshotService`:**
   - SHA pin, then one recursive git-tree call, then a GraphQL batch read of manifests.
   - Truncation and unreadable-path handling.
   - Cache by `(repo, sha)` in `REPOSITORY_SNAPSHOT`.
   - Rate-limit 403s reported as rate limits, not "access denied".
2. **`DetectionPipeline`:** workspace map (pnpm/npm/yarn/bun workspaces, Nx, Turbo, Lerna, Rush,
   `.sln`/`.slnx`, `go.work`, uv), then units and reference edges, then data-driven detectors with
   evidence and status, then kind and role, then build context from the reference closure, then
   ambiguities.
3. **Port the existing knowledge into detector records** — none is lost:
   - `FrontendBuildDetector`, `ServerBuildDetector` and the adapters;
   - `CsprojBuildAnalyzer`, `DockerfileBuildAnalyzer`.
4. **Re-point every consumer to the `DetectionResult`:**
   - classifier, discoverers, profile discovery, deploy-time provisioners, env/DB/storage scans;
   - compose graph, `FixBuildCommandResolver`.

   Delete the independent answers (D1–D20).
5. **`SpecOverride`** with evidence fingerprints. The wizard shows evidence ("because `angular.json`")
   and asks only on ambiguity, with a folder picker.
6. **Fixtures:** the 38 repo shapes in
   [`detection-and-root-resolution.md` §6.4](research/detection-and-root-resolution.md), plus every
   layout in the current-detection map's §3, as frozen trees with expected results. No network in CI.
7. **Preflight** (cheap): after detection, check that the `COPY` paths, the entry project and the
   build context exist in the snapshot. A full Docker build preflight waits for Phase 7.

**Done when:**
- all fixtures pass;
- a scan costs ≤ 5 GitHub requests uncached;
- no code outside the pipeline reads GitHub to answer a layout question (enforced by an architecture
  test on references).

### Phase 2 — Build ladder and safe cutover (≈2 weeks)

- The builder ladder from DD-6/§0.2.
- **Railpack spike:** Node, Python, Go, PHP, Ruby and Java corpus repos on our Coolify, and build-time
  variables for Vite/Next. Adopt per ecosystem only where it passes. .NET stays on the owned
  Dockerfile.
- **New detectors:** PHP/Laravel, Ruby/Rails, Java/Spring, Elixir/Phoenix, Deno, Bun, Django start;
  `Procfile` `web:`/`worker:`/`release:`; package manager from the lockfile, walking up to the
  workspace root.
- **Port:** inject `PORT` (and `ASPNETCORE_HTTP_PORTS`); after start, compare the listening port
  with `ports_exposes` and report `PortMismatch` by name.
- **Health and migrations:** a health endpoint generated where DeployAt owns the Dockerfile.
  Migrate-then-start entrypoint for Prisma, Django, Rails, Laravel, Alembic and EF, under an
  advisory lock (DD-10). Migration-chain validation for EF and Prisma before deploy.

**Done when:** matrix rows 1–9 of doc 13 §3.2 pass on staging.

### Phase 3 — The `AppSpec`, service kinds and references (≈4 weeks)

- `Service`, `Environment` (production only for now), `ServiceInstance` (`DeployTarget` extended) and
  the reconciler (`CoolifyProvider.Reconcile.cs`), applied on every deploy.
- Service kinds:
  - **Worker:** an app with no domain.
  - **Cron:** a scheduled task, with DeployAt adding overlap lock and history.
  - **Private service:** no domain.
- **References and system variables:** `${{service.PUBLIC_URL}}`, `${{service.PRIVATE_URL}}`,
  `${{db.DATABASE_URL}}`, `DEPLOYAT_*`. Resolved every deploy and written in one batched call per
  service.
  - This replaces the guessed CORS key list and the hard-coded database keys.
  - It closes the batched-upsert gap.
- **Datastores:** MySQL, MariaDB, MongoDB; Railway gets `DATABASE_URL` too.
- **Volumes**, with a plain warning that one blocks zero-downtime; object storage preferred.
- **Deploy order** from the reference graph.
- **Watch paths** in `GitHubWebhookHandler`, with skipped services recorded and a reason given.
- **Deletions** shown in the plan and applied only with consent.

**Done when:** doc 13 matrix rows 10–18 pass, including a 3-app monorepo with a worker, a cron job,
Postgres and Redis.

### Phase 4 — Releases and rollback (≈2 weeks)

- `Release`/`ServiceRelease` fields: sha, image tag, hashes, provenance, stage, failure reason.
- `CurrentReleaseId` pointer.
- Coalescing and dedupe (DD-14), using `cancel_previous` on v4.7+.
- Rollback to any retained release (DD-8):
  - pauses auto-deploy, with a resume banner;
  - warns that migrations are not undone.
- Structured failure reasons from the deployment log and `docker inspect` (OOM, early exit, never
  healthy).
- Capture the first minutes of runtime logs per release into `DeploymentLog`, so a crash that removed
  the container is still readable.
- GitHub Deployments and commit statuses with the live URL.

**Done when:** a deliberately broken release on staging leaves the old one serving, with the reason
in plain words, and one click returns to any of the last N releases.

### Phase 5 — Environments and previews (≈3 weeks)

- `Environment` with kinds `Production`, `Staging`, `Preview`.
- `pull_request` webhook handling, with:
  - fresh datastores;
  - references resolved against the preview's own hosts;
  - no production secrets (explicit `is_preview` rows);
  - expiry, and teardown verified by listing, re-run hourly.
- Preview URL `pr-<n>-<app>.<platform-domain>`.
- Divergence warning before a non-default branch deploys to production (standing rule).
- Optional wait-for-CI before auto-deploy.

**Done when:** a PR on a corpus repo yields an isolated preview within one deploy time, and closing
it leaves nothing behind.

### Phase 6 — Platform mode on our Hetzner fleet (≈3–4 weeks; can run beside Phase 3)

- The operator-owned Coolify is the default target. Its credentials come from a secret store, and
  validation proves *writes*.
- `PlacementService` (DD-12):
  - **Trusted tier:** one destination per tenant on shared servers.
  - **Isolated tier:** a dedicated server via `POST /servers/hetzner` with cloud-init.
  - Limits on every container.
  - Builds isolated from tenant networks.
- Per-app DNS records on the platform domain, replacing the single wildcard.
- One DeployAt GitHub App, registered once as the Coolify source. This is the only operator step,
  documented, because Coolify has no API for it.
- The sweep asserts isolation with a real connection attempt between two tenants' containers.

**Done when:** a user with only a GitHub account deploys onto a server DeployAt created, and the
isolation check passes.

### Phase 7 — Optional: own the build

Build servers (`server_role=build`) plus a registry give:
- immutable images beyond Coolify's ~2 retained per server, so deep rollback without rebuilds;
- a full Docker-build preflight;
- builds that never compete with running apps.

Decide after Phase 4 on evidence: rebuild-on-rollback frequency, build contention.

### 5.9 Reference corpus

- One small public repo per matrix row in doc 13 §3.2, plus the 38 detection fixtures that are worth
  a real deploy.
- Deployed nightly to a staging Coolify on its own Hetzner box.
- Verified the `verify-deploy` way, with a real request per app.
- Each row's green or red is the published "supported" status.

```mermaid
gantt
    dateFormat  YYYY-MM-DD
    title Indicative sequence (weeks, one team)
    section Correctness
    Phase 0 Stop the bleeding        :p0, 2026-12-14, 7d
    section Foundations
    Phase 1 Snapshot + detection     :p1, after p0, 25d
    Phase 2 Build ladder + cutover   :p2, after p1, 14d
    section App model
    Phase 3 AppSpec + kinds + refs   :p3, after p2, 28d
    Phase 4 Releases + rollback      :p4, after p3, 14d
    Phase 5 Environments + previews  :p5, after p4, 21d
    section Platform
    Phase 6 Platform mode (parallel) :p6, after p2, 25d
```

---

## 6. Open questions

| # | Question | How to settle it |
|---|---|---|
| 1 | Does Railpack on our Coolify build our corpus and pass build-time variables to Vite/Next? | Phase 2 spike |
| 2 | Are Coolify's preview twins the cause of the duplicate variables? | Phase 0.5, read a live app's env list |
| 3 | Is inter-destination isolation enforced by Docker's default bridge isolation on our hosts? The study found no Coolify firewall rules. | Phase 6 connection test |
| 4 | How many releases back does rollback need to be instant? This decides Phase 7. | Release data after Phase 4 |
| 5 | Should a repo-provided `render.yaml`, `railway.json` or `deployat.json` be honoured as explicit evidence from day one? Recommended: yes, read-only. | Owner decision |
| 6 | Trusted vs isolated tier: which users get a dedicated server, and who pays for it? | Product decision before Phase 6 |
