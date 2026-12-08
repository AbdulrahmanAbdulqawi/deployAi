# Render (render.com): how it hosts apps, and what DeployAt should copy

Research date: 2026-12-08. Sources are Render's own docs (render.com/docs) and the API reference
(api-docs.render.com, whose pages embed the OpenAPI 3.0.2 spec, the source for the endpoint table).
The legend used throughout:

- **[doc]**: stated in a Render doc page or the OpenAPI spec.
- **[inferred]**: put together from documented facts. Render does not state it as written here.
- **[unverified]**: commonly reported, or my recollection, and not confirmed in a primary source during this research.
- **[Coolify]**: a claim about Coolify v4 made for the mapping. It comes from general Coolify knowledge
  and was **not** re-verified here. Check it against the Coolify version DeployAt targets before you rely on it.

---

## 1. Concepts & data model

| Concept | What it is | Notes |
|---|---|---|
| **Workspace** (API: `owner`, `ownerId`) | The billing and tenancy boundary. In the API it is called an "owner" (a team or a personal user). | Service names must be unique across the whole workspace, even across projects [doc]. The private network is per workspace **and** per region [doc]. |
| **Project** | A grouping of one application's resources. | Deleting a project deletes all its environments and services [doc]. |
| **Environment** | Sits inside a project (e.g. staging, production). | Can be *protected* (only admins can do destructive work or read secrets) and *network-isolated* (no private traffic crosses its boundary) [doc]. A name like "Production" gets no special behaviour [doc]. Hobby plans allow at most 2 environments per project [doc]. |
| **Service** | A deployable unit. `type` ∈ `web_service`, `private_service`, `background_worker`, `cron_job`, `static_site` (API) / `web`, `pserv`, `worker`, `cron`, `static`-runtime (Blueprint). Also `workflow` and `keyvalue` in Blueprints. | `type` is immutable after creation [doc]. |
| ├─ web service | Public HTTP behind Render's load balancer, with an `*.onrender.com` subdomain, TLS and HTTP to HTTPS redirect. | Must bind `0.0.0.0:$PORT` (default 10000) [doc]. |
| ├─ private service (`pserv`) | Reachable only on the private network. Any protocol, up to 75 ports. | Only TCP health checks [doc]. |
| ├─ background worker | Receives no traffic, typically polls a queue. | No health checks [doc]. |
| ├─ cron job | Runs a command on a UTC cron schedule. At most one run at a time, killed after 12 h. | Can't have a disk [doc]. |
| └─ static site | A build output served from a CDN, with `routes` (redirect/rewrite) and `headers`. | Not on the private network [doc]. |
| **Render Postgres** | Managed Postgres with internal and external URLs, PITR on paid plans, optional HA, read replicas and PgBouncer. | `databaseName`, `user`, `region` and the major version are immutable [doc]. Free tier expires after 30 days, with a 14-day grace period [doc]. |
| **Key Value** | A Redis-compatible store (`type: keyvalue`; `redis` is a deprecated alias). | `ipAllowList` is **required** in Blueprints. Free tier has no persistence [doc]. |
| **Env Group** | A named set of env vars and secret files that can be linked to many services. | A service-level var always wins over a group var. If two groups define the same key, the winner is "not guaranteed" (currently the newest group) [doc]. A group can be scoped to one environment [doc]. |
| **Secret file** | A plaintext file mounted at `/etc/secrets/<name>`, and also copied into the repo root for native runtimes. | 1 MB total per service or group [doc]. |
| **Disk** | A persistent block volume attached to **one** service, mounted at `mountPath`. | Disables zero-downtime deploys and horizontal scaling. Snapshotted daily, kept 7 days [doc]. |
| **Deploy** | One attempt to put a commit, image or build live on a service. | Status and trigger enums are in §4. A restart is a special deploy with the same commit and config, and it does **not** pick up env changes [doc]. |
| **Build / Build Source** | The artifact a deploy runs. Rollbacks reuse it. | Build Sources are beta and decouple building from deploying (`buildId` on a deploy) [doc]. |
| **One-off Job** | A short process that runs on a snapshot of a service's latest successful build and its env. | Killed after 30 days. Can't use the disk [doc]. |
| **Custom Domain** | A hostname attached to a web service or static site. `domainType` is `apex` or `subdomain`, `verificationStatus` is `verified` or `unverified`. | Adding the apex auto-adds `www` as a redirect, and vice versa (`redirectForName`) [doc]. |
| **Blueprint** | The link between a git repo/branch/path (`render.yaml`) and the resources it manages. Status ∈ `created`, `paused`, `in_sync`, `syncing`, `error`. | Each sync records the commit, `state` ∈ `created`, `pending`, `running`, `error`, `success` [doc]. |
| **Event** | A typed timeline entry per service (see §8). | Also delivered by webhooks [doc]. |

```mermaid
classDiagram
    class Workspace {
      ownerId
      plan
      overlappingDeployPolicy
    }
    class Project {
      id
      name
    }
    class Environment {
      id
      name
      protectedEnvironment
      networkIsolation
    }
    class Service {
      id srv-xxx
      type
      name
      repo
      branch
      rootDir
      autoDeployTrigger
      buildFilter
      runtime
      plan
      region
      numInstances
      healthCheckPath
      preDeployCommand
      maxShutdownDelaySeconds
    }
    class EnvSpecificDetails {
      buildCommand
      startCommand
      dockerfilePath
      dockerContext
      dockerCommand
      registryCredentialId
    }
    class EnvVar {
      key
      value
      generateValue
    }
    class SecretFile {
      name
      content
    }
    class EnvGroup {
      id
      name
      environmentId
    }
    class Disk {
      id
      name
      mountPath
      sizeGB
    }
    class Deploy {
      id
      commit
      image
      status
      trigger
      startedAt
      finishedAt
    }
    class CustomDomain {
      id
      name
      domainType
      verificationStatus
      redirectForName
    }
    class Job {
      id
      startCommand
      planId
      status
    }
    class Postgres {
      id dpg-xxx
      plan
      version
      databaseName
      databaseUser
      diskSizeGB
      highAvailability
      readReplicas
    }
    class KeyValue {
      id
      plan
      maxmemoryPolicy
      ipAllowList
    }
    class Blueprint {
      id exs-xxx
      repo
      branch
      path
      autoSync
      status
    }
    class BlueprintSync {
      id
      commit
      state
    }
    Workspace "1" --> "*" Project
    Project "1" --> "1..*" Environment
    Environment "1" --> "*" Service
    Environment "1" --> "*" Postgres
    Environment "1" --> "*" KeyValue
    Environment "1" --> "*" EnvGroup
    Service "1" --> "1" EnvSpecificDetails
    Service "1" --> "*" EnvVar
    Service "1" --> "*" SecretFile
    Service "*" --> "*" EnvGroup : linked
    Service "1" --> "0..1" Disk
    Service "1" --> "*" Deploy
    Service "1" --> "*" CustomDomain
    Service "1" --> "*" Job : runs on latest build
    Blueprint "1" --> "*" Service : manages
    Blueprint "1" --> "*" Postgres : manages
    Blueprint "1" --> "*" EnvGroup : manages
    Blueprint "1" --> "*" BlueprintSync
```

---

## 2. API surface

Base URL is `https://api.render.com/v1`. Auth is `Authorization: Bearer <API key>`. Scoped tokens fail with
`403 insufficient_token_scope`, and the error message lists the scopes they need. Rate-limit headers are
`RateLimit-Limit`, `RateLimit-Remaining`, `RateLimit-Reset`, plus `Retry-After` on a 429. List endpoints use
cursor pagination (`cursor`, `limit` ≤ 100) and return `[{<object>, cursor}]` wrappers [doc].

| Purpose | Method & path | Important body / query fields |
|---|---|---|
| **Create service** | `POST /services` | `type`, `name`, `ownerId` (all required). Also `repo`, `branch`, `rootDir`, `autoDeployTrigger` (`commit`, `checksPass`, `off`; can't be combined with deprecated `autoDeploy` `yes`/`no`), `buildFilter {paths[], ignoredPaths[]}` (both required if present), `envVars [{key,value} or {key,generateValue}]`, `secretFiles [{name,content}]`, `environmentId`, `image {ownerId,imagePath,registryCredentialId}`. Then `serviceDetails` per type: `runtime` (`docker`, `node`, `python`, `ruby`, `go`, `rust`, `elixir`, `image`), `envSpecificDetails` = **native** `{buildCommand, startCommand}` (both required) **or docker** `{dockerfilePath (default ./Dockerfile), dockerContext, dockerCommand, registryCredentialId}`, `preDeployCommand`, `healthCheckPath` (web only), `plan`, `region`, `numInstances`, `disk {name, mountPath, sizeGB}`, `previews.generation` (`off`, `manual`, `automatic`), `maxShutdownDelaySeconds` (1–300, default 30), `ipAllowList`, `renderSubdomainPolicy`, `autoscaling`, `maintenanceMode`. Static sites take `buildCommand`, `publishPath` (default `public`), `headers`, `routes`. Cron jobs take `schedule` (required). [doc] |
| Update service | `PATCH /services/{serviceId}` | Same fields as create, partial update. This is also how you set `autoDeployTrigger: off` after a pinned deploy or rollback, and how you change `serviceDetails.schedule` for a cron job. [doc] |
| Restart / suspend / resume | `POST /services/{id}/restart`, `/suspend`, `/resume` | A restart is a new deploy of the same commit and config, without pending env changes. [doc] |
| **Trigger deploy** | `POST /services/{serviceId}/deploys` | `commitId` (SHA; **does not disable autodeploy**; not for cron jobs), `clearCache` (`clear` or `do_not_clear`), `imageUrl` (image services, same repo/name, only tag/digest may differ), `deployMode` (`build_and_deploy` default, or `deploy_only` = redeploy the last build without rebuilding), `buildId` (Build Sources). Returns `201` with the deploy, or `202 Queued` (meaning undocumented in the spec; the deploy-hook docs say 202 = another deploy in progress, this one runs after it). [doc] |
| Cancel deploy | `POST /services/{serviceId}/deploys/{deployId}/cancel` | Not for cron jobs. [doc] |
| **Rollback** | `POST /services/{serviceId}/rollback` | `{deployId}`. Creates a new deploy with `trigger: rollback`, reusing the target's build. **Via the API this does not disable autodeploy**, so the next push undoes the rollback unless you PATCH `autoDeployTrigger: off`. [doc] |
| **List deploys** | `GET /services/{serviceId}/deploys` | Filters `status[]`, `createdAfter/Before`, `updatedAfter/Before`, `finishedAfter/Before`, `cursor`, `limit`. [doc] |
| Retrieve deploy | `GET /services/{serviceId}/deploys/{deployId}` | [doc] |
| **Logs (query)** | `GET /logs` | `ownerId` (required), `resource[]` (service, job, Postgres… IDs) or `project`/`environment`, `startTime`/`endTime` (default the last hour), `direction` (`backward` default), `limit` 1–100, filters `instance[]`, `type[]` (`app`, `request`, `build`), `level[]`, `text[]`, `host[]`, `statusCode[]`, `method[]`, `path[]` (wildcards and RE2 regex). Response `{logs[{id,message,timestamp,labels[{name,value}]}], hasMore, nextStartTime, nextEndTime}`. [doc] |
| **Logs (live)** | `GET /logs/subscribe` | A WebSocket (101 upgrade) with the same filters. Pushes entries in the same shape. [doc] |
| Service events | `GET /services/{id}/events?type=…` | Typed timeline (see §8). Single event: `GET /events/{eventId}`. [doc] |
| **Env vars: replace all** | `PUT /services/{serviceId}/env-vars` | An array of `{key,value}` or `{key,generateValue:true}`. **Replaces the whole set**: unlisted keys are deleted. **Does not deploy**; call the deploy endpoint afterwards. [doc] |
| Env var: upsert one | `PUT /services/{serviceId}/env-vars/{envVarKey}` | `{value}` or `{generateValue}`. Also `GET` and `DELETE` on the same path. [doc] |
| Secret files | `PUT /services/{serviceId}/secret-files/{name}`, `PUT /services/{id}/secret-files` (replace all) | `{content}` [doc] |
| **Env group create** | `POST /env-groups` | `name`, `ownerId`, `envVars` (required), `secretFiles`, `serviceIds[]` (link at creation), `environmentId`. [doc] |
| Env group link/unlink | `POST` / `DELETE /env-groups/{envGroupId}/services/{serviceId}` | [doc] |
| Env group var upsert | `PUT /env-groups/{envGroupId}/env-vars/{envVarKey}` | Editing a group triggers a deploy of each linked service **that has autodeploy on** [doc]. |
| **Custom domain add** | `POST /services/{serviceId}/custom-domains` | `{name}`. Returns an **array** (the apex/www pair). Fields: `domainType`, `verificationStatus`, `redirectForName`, `publicSuffix`. `402` if the plan's domain quota is exhausted. [doc] |
| Custom domain verify | `POST /services/{serviceId}/custom-domains/{nameOrId}/verify` | Rechecks DNS. A certificate is issued after verification. [doc] |
| Custom domain list/get/delete | `GET` / `DELETE /services/{id}/custom-domains[/{nameOrId}]` | [doc] |
| **One-off job** | `POST /services/{serviceId}/jobs` | `startCommand` (required), `planId` (optional, e.g. `plan-srv-008`). Runs on a snapshot of the **latest successful build + env**. [doc] |
| Job list/get/cancel | `GET /services/{id}/jobs`, `GET /services/{id}/jobs/{jobId}`, `POST /services/{id}/jobs/{jobId}/cancel` | Job has `status`, `startedAt`, `finishedAt`. [doc] |
| **Cron schedule** | `PATCH /services/{id}` with `serviceDetails.schedule` | Schedules are UTC. [doc] |
| Cron run now / cancel | `POST /cron-jobs/{cronJobId}/runs` (also **cancels any active run**), `DELETE /cron-jobs/{cronJobId}/runs` | Run `status` ∈ `pending`, `successful`, `unsuccessful`, `canceled`. [doc] |
| **Disk add** | `POST /disks` | `name`, `sizeGB`, `mountPath`, `serviceId` (all required). **The service must be redeployed** for the disk to attach. [doc] |
| Disk update / delete | `PATCH` / `DELETE /disks/{diskId}` | Size can only grow. [doc] |
| Disk snapshots | `GET /disks/{diskId}/snapshots`, `POST /disks/{diskId}/snapshots/restore` | Restore body `{snapshotKey, instanceId}`. Full restore only. [doc] |
| **Postgres create** | `POST /postgres` | `name`, `plan`, `ownerId`, `version` (`11`–`18`) required. Also `region`, `databaseName`, `databaseUser` (random by default), `diskSizeGB`, `environmentId`, `enableHighAvailability`, `ipAllowList[{cidrBlock,description}]`, `readReplicas[{name}]`, `enableDiskAutoscaling`, `connectionPool` (`pgbouncer`, `none`), `datadogAPIKey`. [doc] |
| Postgres connection info | `GET /postgres/{postgresId}/connection-info` | `internalConnectionString`, `externalConnectionString`, `internal/externalConnectionPoolString`, `password`, `psqlCommand`. [doc] |
| Postgres ops | `POST /postgres/{id}/recovery` (PITR), `/export`, `/suspend`, `/resume`, `/restart`, `/failover`; users `GET/POST/DELETE …/users` | Exact sub-paths not checked one by one [unverified]. |
| Key Value create | `POST /key-value` | [doc] |
| **Blueprint validate** | `POST /blueprints/validate` (multipart: `ownerId`, `file`) | Returns `{valid, errors[{error, path e.g. services[0].plan, line, column}]}` or `{valid, plan{services[], databases[], keyValue[], envGroups[], workflows[], totalActions}}`. Creates nothing. [doc] |
| Blueprint list/get/update/disconnect | `GET /blueprints`, `GET` / `PATCH` / `DELETE /blueprints/{exs-…}` | PATCH takes `name`, `autoSync`, `branch` (early access; **changing it does not plan a sync**), `path`. [doc] |
| **Blueprint syncs** | `GET /blueprints/{id}/syncs` | Read-only history. **There is no public "sync now" endpoint**: syncs come from git pushes (autoSync) or the dashboard's *Manual sync* button. The CLI has `render ea blueprints create / plan / approve` (early access). [doc] [inferred: no sync endpoint exists in the API index] |
| **Preview settings** | `serviceDetails.previews.generation` on create/PATCH | Git PR previews are configured here or in the dashboard. [doc] |
| Image preview | `POST /services/{serviceId}/preview` | `imagePath` (required; only the tag/digest may differ from the base), `name`, `plan`. Returns `{service, deployId}`. **Not auto-deleted.** Image-backed services only. [doc] |
| Scaling | `POST /services/{id}/scale {numInstances}`, `PUT` / `DELETE /services/{id}/autoscaling {enabled,min,max,criteria{cpu{enabled,percentage},memory{…}}}` | [doc] |
| Projects / environments | `POST /projects`, `POST /environments`, `POST/DELETE /environments/{id}/resources` | [doc] (paths for add/remove resources [unverified]) |
| Webhooks | `POST /webhooks {ownerId, name, url, enabled, eventFilter[]}` | An empty `eventFilter` means all events. Payloads are signed with a secret [doc]; the signature scheme was not checked [unverified]. |
| Deploy hook (no API key) | `GET` or `POST https://api.render.com/deploy/srv-…?key=…[&ref=<sha>][&imgURL=…]` | `200` started, `202` queued behind a running deploy, `409` suspended, `401` no key, `404` bad key or unknown SHA. [doc] |

---

## 3. Build & detection

### 3.1 How Render decides runtime and commands

- **The user chooses the runtime.** The dashboard's "Language" field and the API's `runtime` are an explicit choice.
  Render's docs never say the language is auto-detected. For Docker they say to *"Set the Language field to Docker
  (even if your application uses a language listed in the dropdown)"*, so a Dockerfile in the repo does **not**
  switch the runtime by itself [doc]. Some third-party guides claim the dashboard suggests a language or
  commands from the repo [unverified; Render's docs don't confirm it].
- **Commands are required input.** For native runtimes, `buildCommand` and `startCommand` are both required in the API
  [doc]. Render documents no per-language defaults (its examples are `npm install` / `npm start`,
  `pip install -r requirements.txt` / `gunicorn your_application.wsgi`).
- **Native runtimes**: Node (or Bun), Python, Ruby, Go, Rust and Elixir, on Debian 12 with a large preinstalled toolchain
  (node/npm/pnpm/yarn/bun, gcc/make, postgresql-client 12–14, ffmpeg, imagemagick, libvips, pandoc…) [doc].
  **.NET, PHP and the JVM are not native**, and Render tells those users to use Docker [doc]. *Every DeployAt .NET app
  would be a Docker service on Render.*
- **Version pinning is file-driven and ordered.** For Node: `NODE_VERSION` env var, then `.node-version`, then `.nvmrc`,
  then `package.json engines.node` (it falls back to the first `package.json` in a subdirectory if the root has none).
  The default is pinned **by service creation date** (e.g. services created after 2026-10-21 get 24.22.1), so an
  existing service never silently jumps a major version [doc]. Render warns that an unbounded `>=20` resolves to the
  latest Node [doc]. Other languages have equivalent pages (`PYTHON_VERSION` etc.) [doc, not read in detail].
- **Docker**: built with BuildKit, all layers cached, parallel multi-stage builds, `.dockerignore` honoured.
  **Every service env var becomes a Docker build arg** automatically, and is also available at runtime. Render warns
  not to use secrets as build args, and to use secret files and BuildKit secrets instead [doc]. `dockerCommand` overrides
  `CMD`, and you wrap multiple commands in `/bin/sh -c` [doc]. The build command itself can't be customised [doc].
- **Ports**: web services should bind `0.0.0.0:$PORT` (default `10000`). Render "is usually able to detect a
  different bound port". If none is found, the deploy fails with **`Port scan timeout reached`** [doc]. Only one port
  is public. Port 10000 on the private network always reaches the primary HTTP server [doc].

### 3.2 Monorepos

- `rootDir` makes build, start, pre-deploy, publish path, `dockerfilePath` and `dockerContext` **all relative to it**
  [doc]. **Docker services can't read files outside `rootDir`.** Native services can read them, but changes there
  don't trigger deploys [doc].
- `buildFilter.paths` and `buildFilter.ignoredPaths` are globs (`*`, `**`, `?`, `[a-z]`), **relative to the repo root,
  not `rootDir`**, so a service can depend on `packages/shared/**` [doc].
- The trigger rule [doc]: a push redeploys a service only if a changed file is under its `rootDir` **and** passes the filter.
  If `paths` is non-empty, nothing outside it triggers. `ignoredPaths` beats `paths`.
- What filters do **not** gate [doc]: manual deploys, config changes (e.g. editing the start command), and Blueprint
  syncs. With autodeploy off, filters still decide which PRs get previews. A preview environment is created
  only if the PR touches at least one service's rootDir or filter paths.
- Skip phrases in the commit message: `[skip render]`, `[render skip]`, `[skip deploy]`, `[deploy skip]`, `[skip cd]`,
  `[cd skip]`. Skipped pushes appear as a `commit_ignored` event [doc].

### 3.3 Blueprint precedence and sync

- The file is `render.yaml` at the repo root by default, or a custom *Blueprint Path*. Render calls it the
  "single source of truth" [doc].
- **Create/update:** each push to the linked branch that *changes the Blueprint file* plans and applies a sync.
  Added resources are created, changed ones updated, and affected services are redeployed (`trigger: blueprint_sync`).
  `autoSync: false` means changes wait for *Manual sync* [doc].
- **Delete: never.** Removing a resource from the YAML **does not delete it**. The only exception is a
  `readReplicas` entry, which *is* deleted when removed. Deleting a managed resource by hand without removing it
  from the YAML makes **the next sync recreate it** [doc]. The documented order is: remove from YAML, sync, then delete.
- **Dashboard vs YAML: last writer wins, YAML at sync time.** Dashboard and CLI edits are allowed, but a conflicting
  value is **overwritten by the next sync** [doc]. Render gives no complete list of overwritten fields. Omitting
  `buildFilter` on sync **clears** existing filters [doc]. When adopting an existing resource you must write out
  *every* current setting, or the defaults will overwrite it [doc].
- **Env vars on sync:** existing values are kept unless the YAML sets them. `generateValue` only generates if the key
  doesn't exist. `sync: false` values are prompted **only at initial Blueprint creation**, never on later syncs,
  never in previews, and are not allowed in env groups [doc].
- **Adoption:** the CLI `--existing-resources` flag takes `create_new` (suffix new names, leave old ones alone) or `adopt` (take over
  same-named resources) [doc]. Render warns: *"Do not manage a resource with more than one Blueprint."*
- **Validation:** `POST /blueprints/validate` returns errors with `path`, `line` and `column`, or a plan of the
  resources it would create plus `totalActions` [doc]. The plan does **not** split out creates, updates and deletes [doc].
- There is **no variable interpolation** in Blueprints [doc]. Composition happens only through `fromDatabase`, `fromService` and `fromGroup`.

### 3.4 When a build or start command is wrong

- Any failing or timed-out command **fails the whole deploy, and the previous deploy keeps serving** [doc].
  Timeouts: build 120 min, pre-deploy 30 min, start 15 min [doc].
- Render's troubleshooting catalogue maps each error string to a fix [doc]. Examples: `Module Not Found` (casing; Linux
  is case-sensitive), ``The engine "node" is incompatible``, `requires Python >= 3.8`, `Build Minutes Exhausted`,
  `Port scan timeout reached`, a Dockerfile without `CMD`/`ENTRYPOINT` ("deploy appears to hang"),
  `HTTP health check failed (timed out after 5 seconds)`, `HTTP health check failed with status code <N>`, and exit codes
  0 (exited early: use cron or a worker), 2 (command syntax), 137 (SIGKILL/OOM/timeout), 139 (segfault).
- Failure causes are **structured** in the events API: `event.details.reason` has `buildFailed`, `earlyExit`,
  `nonZeroExit`, `oomKilled{memoryLimit}`, `evicted{evictionReason}`, `timedOutReason`/`timedOutSeconds`,
  `unhealthy` [doc]. The docs mention no automatic "AI fix" [doc].

---

## 4. Deploy lifecycle

### 4.1 Sequence (web service, one instance, no disk)

```mermaid
sequenceDiagram
    autonumber
    participant Dev as Developer
    participant GH as GitHub
    participant R as Render control plane
    participant B as Build pipeline
    participant P as Pre-deploy instance
    participant New as New instance
    participant Old as Old instance
    participant LB as Load balancer

    Dev->>GH: git push to linked branch
    GH->>R: webhook (push)
    R->>R: rootDir / buildFilter / skip phrase check
    alt no matching change or skip phrase
        R-->>R: event commit_ignored, stop
    end
    opt autoDeployTrigger = checksPass
        R->>GH: wait for check suites (success/neutral/skipped)
    end
    R->>R: Deploy created (queued if another deploy runs, wait or override policy)
    R->>B: build_in_progress: clone (with submodules), buildCommand or docker build
    B-->>R: artifact stored (build cache kept unless clearCache)
    alt build fails or 120 min timeout
        R-->>Dev: build_failed, Old keeps serving
    end
    opt preDeployCommand set
        R->>P: pre_deploy_in_progress: run on separate instance from the new artifact
        alt fails or 30 min timeout
            R-->>Dev: pre_deploy_failed, Old keeps serving
        end
    end
    R->>New: update_in_progress: start (startCommand / CMD), env injected incl PORT and RENDER_*
    R->>New: port scan, then health check (HTTP path 2xx/3xx in 5s, else TCP)
    alt not healthy within 15 min
        R-->>Dev: update_failed / canceled, Old keeps serving
    end
    R->>LB: route traffic to New
    Note over Old: keeps running about 60 s after the switch
    R->>Old: SIGTERM
    Note over Old: maxShutdownDelaySeconds (default 30, max 300)
    R->>Old: SIGKILL if still running
    R->>R: purge edge cache (if enabled), deploy live, previous deploy deactivated
    opt first successful deploy ever
        R->>New: initialDeployHook (once per service)
    end
```

With several instances, start, health check, switch and stop happen **one instance at a time**. If any new
instance fails, the deploy is cancelled and all instances revert [doc]. With a **disk**, the order is
stop old, then start new, so there are a few seconds of downtime [doc]. The step order and the 60 s and
SIGTERM/SIGKILL timings are [doc]. That `initialDeployHook` runs after the deploy goes live is [doc]
("after the first successful deploy"); its exact place relative to the traffic switch is [inferred].

### 4.2 Deploy status state machine

The enum is from the OpenAPI spec [doc]. Render does not publish the transitions; these are [inferred] from the
docs' description of the steps.

```mermaid
stateDiagram-v2
    [*] --> created
    created --> queued : another deploy in progress
    queued --> build_in_progress : previous deploy finished
    queued --> canceled : superseded (wait policy skips intermediates)
    created --> build_in_progress
    build_in_progress --> build_failed : build error / 120 min timeout
    build_in_progress --> canceled : user cancel or override policy
    build_in_progress --> pre_deploy_in_progress : preDeployCommand set
    build_in_progress --> update_in_progress : no preDeployCommand
    pre_deploy_in_progress --> pre_deploy_failed : non-zero exit / 30 min timeout
    pre_deploy_in_progress --> canceled
    pre_deploy_in_progress --> update_in_progress
    update_in_progress --> live : all new instances healthy, traffic switched
    update_in_progress --> update_failed : crash / port scan timeout / unhealthy 15 min
    update_in_progress --> canceled
    live --> deactivated : a newer deploy went live
    build_failed --> [*]
    pre_deploy_failed --> [*]
    update_failed --> [*]
    canceled --> [*]
    deactivated --> [*]
```

`trigger` values [doc]: `new_commit`, `manual`, `api`, `deploy_hook`, `blueprint_sync`, `rollback`, `service_updated`,
`service_resumed`, `deployed_by_render` (platform-initiated), `other`.

Other lifecycle rules [doc]:

- **Auto-deploy triggers**: `commit` (the default), `checksPass` (deploys only if all GitHub checks conclude `success`, `neutral`
  or `skipped`, and **no deploy at all if no checks are detected**), `off`.
- **Overlapping deploys**: one at a time per service. The *wait* policy (default since 2025-07-14) finishes the running
  deploy and then runs **only the newest** queued one. The *override* policy cancels the running deploy.
- **Pinning a commit** from the dashboard or a deploy hook disables autodeploy. From the **API or CLI it does not**,
  so the next push replaces the pin.
- Env var save modes: *Save only*, *Save and deploy* (reuses the build), *Save, rebuild and deploy*. The API's
  `deployMode: deploy_only` corresponds to the middle one.

---

## 5. Environments & previews

There are two separate features [doc]:

| | **Service previews (PR previews)** | **Preview environments** |
|---|---|---|
| Scope | One web service or static site. | Every resource in a Blueprint, datastores included. |
| Enable | Dashboard *Previews* page, or `serviceDetails.previews.generation` in the API. | `previews.generation: manual or automatic` at the **top level** of `render.yaml`. Needs the Pro plan or higher. |
| Manual trigger | `[render preview]` in the **PR title** (not the commit) or the `render-preview` label. | `[render preview]` in the PR title. |
| Skip (automatic mode) | `render-preview-skip` label or `[skip preview]`. | `[skip preview]` / `[preview skip]` (`[skip render]` also skips the merge deploy, so avoid it). |
| Config source | **Copies the base service's settings at creation, including env vars such as the production DB URL.** Later base changes are not applied. | Built from the YAML with preview overrides. |
| Data | Whatever the copied env points at, which can be the production database. | **New, empty** databases and disks (structure only, no data copy). |
| Lifecycle | Redeploys on every push to the PR. Deleted on merge or close. A manual delete is recreated by the next push. | Same, plus `previews.expireAfterDays` (idle days, reset on push; there is no expiry by default). |
| GitHub surface | Shown as a GitHub **deployment** on the PR (a comment on GitLab and Bitbucket). | Status updates on the PR. GitLab shows none. |
| Stacked PRs | GitHub only, and each preview includes the PRs below it. | Same. |

Preview overrides in `render.yaml` [doc]:

```yaml
previews:
  generation: automatic        # off | manual | automatic (top level = preview environments)
  expireAfterDays: 3           # delete idle previews
services:
  - type: web
    name: api
    runtime: docker
    rootDir: server
    previews:
      plan: starter            # cheaper compute in previews
      numInstances: 1
    initialDeployHook: ./seed.sh   # runs once per service, including once per preview, so it can seed the empty DB
    envVars:
      - key: PUBLIC_SITE_URL
        value: https://example.com
        previewValue: https://staging.example.com
databases:
  - name: db
    plan: basic-1gb
    previewPlan: free          # Postgres / Key Value use previewPlan
    previewDiskSizeGB: 1
```

Other preview rules [doc]:

- Don't set `branch:` on services that run in previews. If you do, every preview deploys that branch instead of the PR branch.
- `sync: false` secrets are **not** copied into previews. Share secrets through a dashboard-created env group referenced
  with `fromGroup`. A group managed by the *same* Blueprint is cloned per preview, without its `sync:false` values.
- The app can detect a preview through `IS_PULL_REQUEST=true`. Previews send `X-Robots-Tag: noindex`.
- Billing is per second at the production plan unless overridden. Workflows are skipped.
- Preview URLs are unique `onrender.com` subdomains. The naming pattern isn't documented (it is commonly
  `<service>-pr-<N>.onrender.com`) [unverified].
- Fork PRs aren't covered by the docs [unverified].

---

## 6. Wiring

Composition happens only through references. There is no string interpolation [doc].

```yaml
envVarGroups:
  - name: shared-settings
    envVars:
      - key: LOG_LEVEL
        value: info              # groups cannot use fromService / fromDatabase / sync:false
services:
  - type: web
    name: api
    runtime: docker
    healthCheckPath: /healthz
    envVars:
      - key: DATABASE_URL
        fromDatabase: { name: db, property: connectionString }   # also connectionPoolString, user, password, database
      - key: REDIS_URL
        fromService: { type: keyvalue, name: cache, property: connectionString }
      - key: SEARCH_HOSTPORT
        fromService: { type: pserv, name: search, property: hostport }  # host | port | hostport
      - key: WEB_ORIGIN
        fromService: { type: web, name: web, envVarKey: RENDER_EXTERNAL_URL }  # copy another service's env var
      - key: JWT_SECRET
        generateValue: true      # base64 256-bit, generated once if absent
      - key: STRIPE_KEY
        sync: false              # prompted at initial creation only
      - fromGroup: shared-settings
```

The variables Render injects [doc] are available at build time and runtime unless noted:

| Var | Value |
|---|---|
| `RENDER` | `true` |
| `RENDER_SERVICE_ID` / `RENDER_SERVICE_NAME` / `RENDER_SERVICE_TYPE` | `srv-…` / name / `web`, `pserv`, `cron`, `worker`, `static` |
| `RENDER_EXTERNAL_URL` / `RENDER_EXTERNAL_HOSTNAME` | The `onrender.com` URL or host (web and static only; empty otherwise) |
| `RENDER_INSTANCE_ID` | Per-instance ID |
| `RENDER_GIT_COMMIT` / `RENDER_GIT_BRANCH` / `RENDER_GIT_REPO_SLUG` | Deployed SHA / branch / `owner/repo` |
| `IS_PULL_REQUEST` | `"true"` in PR previews |
| `RENDER_DISCOVERY_SERVICE` | `<internal-host>-discovery`, a DNS name resolving to **all** instance IPs |
| `RENDER_CPU_COUNT` | e.g. `"0.5"` |
| `RENDER_WEB_CONCURRENCY` / `WEB_CONCURRENCY` | Recommended process count (runtime only; `WEB_CONCURRENCY` on services created after 2025-12-08) |
| `PORT` | Not injected by default. An optional override, and the platform default is 10000 |
| `CI` | Build time only |
| `NODE_ENV=production` etc. | Runtime only, per language |

Private network [doc]:

- The network covers the same workspace **and** the same region.
- Web services and private services *receive* traffic. Workers, cron jobs, workflows and free web services can only *send*.
  Static sites aren't on it.
- Internal hostnames are unique per service. The example `elasticsearch-2j3e` suggests the name plus a suffix, but the
  rule isn't documented, so copy the value from the Connect menu or let `fromService` resolve it.
- Postgres and Key Value each have an internal URL. Inside the network TLS is optional (use `sslmode=require` to
  enforce it). External connections always use TLS, and external access defaults to `0.0.0.0/0` until you set `ipAllowList`.
- Environments can block cross-environment private traffic (Pro and above). Toggling it doesn't redeploy, and existing
  connections persist until restart.

---

## 7. Release safety

**Health checks** [doc]:

- The default check is a TCP connect. `healthCheckPath` (web services only) switches to an HTTP GET: 2xx or 3xx within **5 s** is
  healthy, and anything else is not. Checks run every few seconds (no exact interval is given). The Host header is the
  verified custom domain, otherwise the onrender host.
- **During a deploy**, traffic moves only when **all** new instances pass *at the same time*. If that doesn't happen within
  **15 minutes**, the deploy is cancelled and the old instances keep serving.
- **At runtime**, after 15 s of consecutive failures the instance is taken out of load balancing. After 60 s it is
  **restarted**, and the owner is notified.
- Private services get TCP checks only. Workers get none. Removing a failing HTTP check falls back to TCP.
- Render's advice: keep the check cheap (e.g. a trivial DB query), and **exclude the health path from your rate limiter**.

**Zero-downtime rules** [doc]:

- This is the default for web services, private services and workers. New instances start and become healthy, traffic switches, the old
  instance gets SIGTERM after **60 s**, then SIGKILL after `maxShutdownDelaySeconds` (default 30, range 1–300; longer
  only via support).
- With **a persistent disk there is no zero-downtime deploy**: the old instance stops first. The shutdown delay can't be
  customised, and the service can't scale past one instance.
- Free services spin down after 15 min idle and take about 1 min to spin up (serving a loading page meanwhile).

**Rollback semantics** [doc]:

- A rollback is a **new deploy that reuses the target deploy's build artifact**, so there is no rebuild.
- These follow the *target* deploy: start command, health check path, Docker command, instance count and env vars.
- These stay as they are *now*: compute plan, custom domains, static redirects/headers, the native runtime version, and
  **disk contents** (restore a snapshot separately).
- Env groups: the target's set of *linked* groups is used, but with their *current* values. A deleted group is dropped.
- Image services reuse the tag or digest. A mutable tag may now point to a newer image, and a digest never does.
- Only deploys whose artifacts are still retained can be targets. The retention count depends on the plan [doc; the number isn't stated].
- A dashboard rollback **disables autodeploy**. An API rollback **does not**. Later normal deploys use the current
  config, not the rolled-back one.
- The docs don't say whether `preDeployCommand` re-runs on a rollback [unverified]. That matters for migrations, because a
  rollback does not reverse a schema migration.

---

## 8. Ops

- **Logs** [doc]: application, request (Pro+, public traffic only, includes `requestID` matching the `Rndr-Id`
  response header) and deploy/job logs. Retention is Hobby 7 d, Pro 14 d, Scale/Enterprise 30 d. Up to **6,000 lines per
  60 s per instance**, and lines beyond that are silently dropped. Search supports `*` wildcards, `/regex/` (RE2), and
  filters `level`, `instance`, `method`, `status_code`, `host`, `path`. Live tail is available. Log streams send logs to an
  external provider (protocol not checked) [unverified]. API: `GET /logs` and the `GET /logs/subscribe` WebSocket.
- **Events** [doc] form a typed timeline per service, queryable and delivered by webhook. The types are `build_started/ended`,
  `deploy_started/ended`, `pre_deploy_started/ended`, `initial_deploy_hook_started/ended`,
  `zero_downtime_redeploy_started/ended`, `commit_ignored`, `branch_deleted`, `server_failed`, `server_restarted`,
  `server_hardware_failure`, `server_available`, `image_pull_failed`, `artifact_fetch_failed`,
  `pipeline_minutes_exhausted`, `service_disk_usage_high/recovered`, `disk_*`, `instance_count_changed`,
  `autoscaling_*`, `plan_changed`, `service_suspended/resumed`, `suspender_added/removed`, `maintenance_*`,
  `cron_job_run_started/ended`, `job_run_ended` and `auto_deploy_enabled/disabled`. Failure events carry a structured
  `reason` (§3.4).
- **Metrics** [doc]: CPU and memory usage, limit and target, HTTP request count and latency (filterable by status, host and path),
  bandwidth (with a breakdown by source), disk usage and capacity, instance count, active connections and replica lag. All
  are available through the API, and a metrics stream can forward them to an external sink (its format was not checked) [unverified].
- **Scaling** [doc]: manual `numInstances` (up to 100 for plans of 8 CPU / 32 GB or less, up to 5 above that), or
  autoscaling (Pro+) with `min`/`max` and CPU and/or memory targets (1–90 %).
  `new = ceil(current × util/target)`, scaling up immediately and down after a few minutes of sustained low load. The larger of
  the CPU and memory results wins. Autoscaling overrides the manual count. A disk blocks scaling, and so does `scaling` in YAML.
- **Disks** [doc]: for paid web services, private services and workers. **Not for cron jobs, and not readable from build,
  pre-deploy, one-off jobs or other services.** The mount must be absolute and can't be `/`, `/etc`, `/home`, `/opt/render/project/src`
  and similar (a subdirectory of those is fine). Only files under the mount persist. Size can only grow, with no downtime. There are daily
  snapshots kept 7 days, with full restore only (Render warns not to restore a disk under a live MySQL or Mongo). Disks are
  encrypted at rest. Files move by `scp -s` over SSH or with magic-wormhole. Adding a disk by API needs a redeploy before it attaches.
- **Cron jobs** [doc]: a standard cron expression in **UTC**. At most one active run, and a run that comes due while one is active
  is **delayed, not dropped**. A manual *Trigger Run* **cancels** the active run. Runs are killed after 12 h. Billing is per second with a $1/month
  minimum. Env changes only apply after the next successful deploy. Docker crons pull the image before *each* run
  and use the image's CMD unless `dockerCommand` is set.
- **One-off jobs** [doc]: `POST /services/{id}/jobs {startCommand, planId?}` takes a snapshot of the latest successful build
  and env. It survives redeploys and suspension, is killed after 30 days, is billed per second, has no disk access, and is
  unavailable on Free. Job logs show on the service's *One-Off Jobs* page and in the log stream.
- **Custom domains** [doc]: web services and static sites only. Adding `www` also adds the apex (and vice versa) as a redirect.
  Remove **AAAA** records (Render is IPv4-only at the edge). Verify, then Render issues the certificate and renews it
  automatically, wildcards included. Wildcards need three CNAMEs: `*` points to the onrender host, `_acme-challenge` to
  `<sub>.verify.renderdns.com`, and `_cf-custom-hostname` to `<sub>.hostname.renderdns.com`, and the apex must point at Render as well.
  CAA records must allow `letsencrypt.org` and `pki.goog`. A 502 just after verification means routing is still
  propagating. Plan quotas are 2 (Hobby), 15 (Pro) and 25 (Scale), then $0.25/month each. `renderSubdomainPolicy: disabled` turns off
  the onrender host once a custom domain exists. The apex A-record IP is in per-provider guides, which weren't read
  [unverified]. It is commonly cited as `216.24.57.1`.

---

## 9. Lessons for DeployAt

DeployAt runs Docker on Coolify on Hetzner, behind Traefik with Let's Encrypt, for non-technical users. Render's main design
choice is a declarative, **reference-based** service spec (Blueprint), reconciled on every push. Its main weakness, from
DeployAt's point of view, is that it asks the user for the things DeployAt promises to work out itself: runtime, build
command and start command.

### 9.1 Blueprint as the model for DeployAt's internal app description

**What to take from it:**

- **Typed services with immutable `type`.** `web`, `pserv`, `worker`, `cron` and `static` cover almost every app. DeployAt's roles
  (`website`, `server`, `database`, `storage`) lack *worker* and *cron*, and both show up in real repos (a queue consumer,
  a nightly job). A worker is just "server with no domain and no HTTP health check". A cron is "server image plus
  schedule plus command".
- **References instead of copied strings.** `fromDatabase.connectionString`, `fromService.hostport` and
  `fromService.envVarKey: RENDER_EXTERNAL_URL` express *intent* ("the API's public URL"), and the platform resolves the
  value. DeployAt's recurring env-var problems (duplicates, CORS key-name guessing, cross-origin API URL injection) all come
  from storing **resolved strings** with no record of where they came from.
- **`generateValue`: generate once, keep if present.** This is idempotent by definition, and it is the right semantics for
  DeployAt-generated secrets (JWT keys, DB passwords).
- **`previewValue` / `previewPlan`.** Overrides sit next to the value, so one spec describes both production and preview.
- **A validator with a plan.** `POST /blueprints/validate` returns `path` + `line` + `column` errors or a list of resources it would create.
  DeployAt's readiness evaluators could emit the same shape: *what will be created, what will change*.

**What not to copy:**

- **"Remove from the spec does not delete".** Render chose orphaning over surprise deletes. That's defensible for a
  developer tool, but a non-technical user can't find and delete orphans, and they keep paying for them. DeployAt should
  reconcile in **both** directions and show deletions in the plan for explicit approval.
- **Last-writer-wins drift.** Dashboard edits are silently overwritten at the next sync [doc]. DeployAt should *detect*
  drift (it already has `EnvironmentDriftCheckJob`) and say what changed, not silently revert.
- **Creation-only operations.** `sync: false` values are prompted only at initial creation, `initialDeployHook` runs once, and
  a group managed by the same Blueprint is cloned per preview without its secrets. This is the "fix only reaches new resources"
  pattern that DeployAt's CLAUDE.md standing rule forbids.
- **The user writes the YAML.** For DeployAt the spec should be an **internal, generated artifact**, derived from the
  scan (`RepositoryLayoutResolver` and the detectors). It would be stored per project, shown to the user as plain language, and
  optionally exported as a file. The user never writes it.

A candidate shape. It maps almost one-to-one onto `DeployTargetConfig`/`ConfigJson` and would replace scattered
per-role fields with one typed document:

```yaml
# DeployAt AppSpec (sketch). Generated from the scan, reconciled on every deploy.
app: shop
services:
  - name: api            # DeployTarget
    role: server         # web|server|worker|cron|static|database|storage  (immutable)
    source: { repo: owner/shop, branch: main, rootDir: server, watchPaths: ["server/**", "shared/**"] }
    build: { kind: dockerfile, dockerfile: Dockerfile, context: . , generatedBy: deployat }   # or nixpacks/static
    run:  { port: 8080, healthPath: /healthz, preDeploy: "dotnet App.dll --migrate", shutdownSeconds: 30 }
    env:
      - { key: ConnectionStrings__Default, from: { database: db, property: connectionString } }
      - { key: Cors__AllowedOrigins,       from: { service: web, property: publicUrl } }
      - { key: Jwt__Key,                   generate: base64-256 }
      - { key: Stripe__Key,                secret: required }     # absence is reported, never silently empty
  - name: web
    role: website
    source: { rootDir: client }
    build: { kind: static, command: "npm ci && npm run build", output: dist/app/browser,
             buildEnv: [ { key: NG_APP_API_URL, from: { service: api, property: publicUrl } } ] }
  - name: db
    role: database
    engine: postgres:16
previews: { mode: manual, expireAfterDays: 3, database: fresh-empty, seed: none }
```

### 9.2 Concrete things to copy, and how each maps onto Coolify + Docker

1. **Resolve references on every deploy, not once.** Store `from:` references in the spec, and at deploy time
   resolve them against the *current* Coolify state (DB internal URL, app FQDN) before upserting env vars. *Coolify:*
   env vars are per application. DeployAt writes the resolved value and records the reference beside it, so drift
   is "the value no longer equals the resolved reference". This closes the CORS-guess and duplicate-variable gaps by
   construction. A resolved value that changes (new domain) triggers a redeploy of its consumers. Render does this for env-group edits [doc].

2. **Split variables into build-time and runtime, and redeploy at the right level.** Render passes *all* env vars as Docker
   build args and gives three save modes (save, deploy, rebuild-and-deploy) [doc]. DeployAt's `API_BASE_URL` is a
   build-time input that "requires a redeploy", which is precisely the *rebuild* case. *Coolify:* the per-variable
   "build variable" flag [Coolify]. DeployAt should set it from the spec (`buildEnv`), and choose rebuild vs restart
   automatically when a value changes, instead of telling the user.

3. **Make pre-deploy a first-class phase that blocks the switch.** Render runs `preDeployCommand` on a separate
   instance built from the **new** artifact, after the build and before traffic moves. A failure leaves the old version serving
   [doc]. This is the right home for EF migrations, and it is safer than migrating in the container entrypoint, which
   migrates while the old version still serves and crash-loops on failure. *Coolify:* it has pre- and post-deployment commands,
   but they run *inside existing containers* [Coolify], which is not the same guarantee. Options: (a) DeployAt runs a one-off
   container from the newly built image (same env, same network) through Coolify's API or a scheduled-task-style
   execution, and gates the deploy on its exit code. (b) Until that exists, generate an entrypoint `--migrate-then-exit`
   mode and invoke it as the pre-deploy step. Report this as its own status (`pre_deploy_failed`), distinct from
   build and runtime failures. It pairs with the "validate the migration chain before deploying" standing rule.

4. **Copy the deploy state machine and trigger enum into `DeploymentTarget`.** Use `queued`, `build_in_progress`,
   `pre_deploy_in_progress`, `update_in_progress`, `live`, `deactivated`, plus the three distinct failures
   (`build_failed`, `pre_deploy_failed`, `update_failed`) and `canceled`. Add a `trigger` (`new_commit`, `manual`, `rollback`,
   `config_change`, `spec_sync`, `platform`). The split already matches DeployAt's `DeploymentFailureAnalyzer` categories,
   and makes "the build passed but it never got healthy" a different sentence for the user than "your code didn't compile".

5. **Adopt Render's health-gating numbers as defaults, and generate the health endpoint.** HTTP 2xx/3xx within 5 s,
   all new instances healthy before the switch, a 15-minute window, then take a running instance out of rotation after 15 s
   of failures and restart it after 60 s. Fall back to TCP when no path is set [doc]. *Coolify:* configure the app
   health check (path, port, interval, retries, start period) through the API, so Traefik routes only to healthy
   containers and Coolify's rolling update has something to gate on [Coolify]. DeployAt already writes Dockerfiles,
   so it can also write the health endpoint (the CLAUDE.md "same edit in every app" rule). It should also exclude that
   path from generated rate limiters, a pitfall Render documents.

6. **Inject `PORT`, then detect and name a port mismatch.** Render defaults `PORT=10000`, scans for the bound port, and fails
   with a named error (`Port scan timeout reached`) [doc]. *Coolify:* set `ports_exposes` from the spec, inject
   `PORT` (and `ASPNETCORE_URLS=http://0.0.0.0:$PORT` for .NET) into the generated Dockerfile and env, and after start
   compare what is listening with `ports_exposes`. A mismatch is a specific, fixable diagnosis rather than a generic 502.

7. **Use rollback as "redeploy a previous image", tagged by commit, and pause autodeploy.** Render reuses the build
   artifact, restores the env as it was at that deploy, keeps the current plan and domains, never touches disks, and the dashboard flow
   disables autodeploy, though its own API flow forgets to [doc]. *Coolify:* it keeps previously built images per app and can
   redeploy an older one [Coolify]. DeployAt should persist, per `DeploymentTarget`, the image tag, commit SHA and
   **an env snapshot**, offer "go back to the version from Tuesday", and *always* pause auto-deploy as part of
   the same action, with a visible banner and a one-click resume. It should warn that a rollback doesn't undo DB migrations.

8. **Monorepos: emit `rootDir` and watch paths from the layout resolver.** Render's model is that `rootDir` scopes
   commands and the build context, while `buildFilter.paths` are **repo-relative** globs for dependencies outside rootDir,
   and `ignoredPaths` wins [doc]. *Coolify:* base directory plus Dockerfile location plus "watch paths" on GitHub App
   apps [Coolify]. DeployAt can compute watch paths automatically (the server's dir plus any referenced
   `shared/`/project references), so that pushing a client-only change doesn't redeploy the API, and vice versa. Remember
   Render's caveat: a Docker context can't see outside `rootDir`, so a .NET server referencing `../Shared` needs
   `context: .` with `dockerfile: server/Dockerfile`.

9. **Previews: copy preview *environments*, not service previews.** Render's service previews copy the base env,
   **including the production DB URL** [doc], which is a footgun DeployAt must never ship to non-technical users. Use the
   preview-environment model: a fresh empty database per PR, a seed hook, `previewValue` overrides, an idle
   expiry (`expireAfterDays`), a `noindex` header, `IS_PULL_REQUEST`, and teardown on close or merge. *Coolify:* preview deployments
   per PR on GitHub App sources, with a PR-templated domain [Coolify]. DeployAt would have to provision the per-PR database
   itself and wire it through the same `from:` references.

10. **Handle overlapping deploys with a "wait, run newest, skip intermediates" policy.** Render's default [doc]. DeployAt
    enqueues one Hangfire job per target, so two quick pushes can race on the same Coolify app. Coalesce
    per target: keep at most one running and one pending, and have the newest replace the pending one.

11. **Tell the user up front what a disk costs.** On Render a persistent disk means no zero-downtime, no scaling and no
    access from build or pre-deploy [doc]. The same is physically true for a Coolify volume bound to one container [inferred].
    When DeployAt detects local file writes (uploads in `wwwroot`) it should prefer object storage, which it already
    provisions, and say plainly why.

12. **Structured failure reasons.** Render's events carry `oomKilled{memoryLimit}`, `earlyExit`, `nonZeroExit`,
    `evicted`, `unhealthy` and `timedOutSeconds` [doc]. *Coolify/Docker:* `docker inspect` gives `State.OOMKilled`,
    `ExitCode` and the health log [Coolify/Docker]. Map these into `DeploymentFailureAnalyzer` categories, each with a
    plain-language fix (exit 0, meaning the server exited immediately and "this looks like a job, not a server"; exit 137 /
    OOM, meaning "needs more memory"; exit 139). Also copy Render's error-string catalogue (§3.4) as analyzer rules.

13. **Custom domain flow details.** Auto-pair apex and `www` with a redirect, tell the user to **remove AAAA records**
    (and check for them), check **CAA** allows Let's Encrypt, and show "routing is still propagating" for a 502 right after
    verification [doc]. *Coolify/Traefik:* both hostnames in the app FQDN list, plus a redirect middleware. DeployAt already
    proves DNS before writing an `https://` FQDN, and should add the AAAA and CAA checks to that proof.

14. **Expose the typed event timeline and the WebSocket log tail on the existing SignalR hub.** Render's
    `GET /logs` (label-filtered, `type=build|app|request`) plus `/logs/subscribe`, and per-service typed events
    (`deploy_started`, `pre_deploy_ended`, `server_restarted`, `commit_ignored`…) [doc], are the shape DeployAt's
    `DeploymentLog`/SignalR stream should converge on. `commit_ignored`, which explains why a push didn't deploy, is
    especially valuable to non-technical users.

15. **Pin runtime versions by creation date.** Render's per-service default Node version is fixed at creation [doc], so
    the platform's defaults moving forward never breaks an existing app. DeployAt's generated Dockerfiles should pin
    base images (e.g. `mcr.microsoft.com/dotnet/aspnet:8.0`, not `latest`), and regenerating them, which already happens on
    every deploy, must not bump a major version silently. Render's caveat about mutable tags in its build cache applies
    to Coolify's Docker cache too [inferred].

### 9.3 Where DeployAt should deliberately go further than Render

- **Detection instead of input.** Render requires the runtime, build command and start command. DeployAt's scan produces them,
  which is its main advantage over Render. Keep the `IsInconclusive` distinction: Render has no notion of "we couldn't tell".
- **Block on known crash-loops.** Render fails a deploy only *after* it fails. DeployAt's required-configuration check
  could use the spec's `secret: required` entries to refuse before building.
- **Delete what's removed, with consent.** See the Blueprint critique in §9.1.

---

## 10. Sources

Render docs:

- https://render.com/docs/blueprint-spec
- https://render.com/docs/infrastructure-as-code
- https://render.com/docs/deploys
- https://render.com/docs/health-checks
- https://render.com/docs/monorepo-support
- https://render.com/docs/native-runtimes
- https://render.com/docs/node-version
- https://render.com/docs/docker
- https://render.com/docs/web-services
- https://render.com/docs/background-workers
- https://render.com/docs/cronjobs
- https://render.com/docs/one-off-jobs
- https://render.com/docs/disks
- https://render.com/docs/rollbacks
- https://render.com/docs/preview-environments
- https://render.com/docs/service-previews
- https://render.com/docs/private-network
- https://render.com/docs/environment-variables
- https://render.com/docs/configure-environment-variables
- https://render.com/docs/custom-domains
- https://render.com/docs/projects
- https://render.com/docs/scaling
- https://render.com/docs/logging
- https://render.com/docs/postgresql-creating-connecting
- https://render.com/docs/deploy-hooks
- https://render.com/docs/github
- https://render.com/docs/troubleshooting-deploys
- https://render.com/docs/free

Render API reference (each page embeds the OpenAPI spec):

- https://api-docs.render.com/llms.txt (endpoint index)
- https://api-docs.render.com/reference/create-service
- https://api-docs.render.com/reference/update-service
- https://api-docs.render.com/reference/create-deploy
- https://api-docs.render.com/reference/list-deploys
- https://api-docs.render.com/reference/cancel-deploy
- https://api-docs.render.com/reference/rollback-deploy
- https://api-docs.render.com/reference/list-logs
- https://api-docs.render.com/reference/list-events
- https://api-docs.render.com/reference/update-env-vars-for-service
- https://api-docs.render.com/reference/update-env-var
- https://api-docs.render.com/reference/create-env-group
- https://api-docs.render.com/reference/link-service-to-env-group
- https://api-docs.render.com/reference/create-custom-domain
- https://api-docs.render.com/reference/refresh-custom-domain
- https://api-docs.render.com/reference/post-job
- https://api-docs.render.com/reference/cancel-job
- https://api-docs.render.com/reference/run-cron-job
- https://api-docs.render.com/reference/cancel-cron-job-run
- https://api-docs.render.com/reference/add-disk
- https://api-docs.render.com/reference/restore-snapshot
- https://api-docs.render.com/reference/create-postgres
- https://api-docs.render.com/reference/retrieve-postgres-connection-info
- https://api-docs.render.com/reference/validate-blueprint
- https://api-docs.render.com/reference/update-blueprint
- https://api-docs.render.com/reference/list-blueprint-syncs
- https://api-docs.render.com/reference/preview-service
- https://api-docs.render.com/reference/scale-service
- https://api-docs.render.com/reference/autoscale-service
- https://api-docs.render.com/reference/create-webhook
