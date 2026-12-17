# 13 — Hosting parity: deploy any kind of app on our own Coolify + Hetzner

**Status:** plan, 2026-12-08. Nothing here is implemented yet unless a line says so.

> **Superseded in part.** Part 4 (the plan) is replaced by
> [`14-hosting-platform-design.md`](14-hosting-platform-design.md), built on the deeper studies in
> [`research/`](research/). Parts 1–3 remain the short overview; the statements below marked
> *Corrected* were wrong in the first version.

**Goal:** a user connects GitHub, points at *any* repository — static site, SPA, SSR app, API in
any mainstream language, workers, cron jobs, a monorepo of several apps, with or without a
database — and DeployAt publishes it on **our own Coolify running on Hetzner**, with the
safety and convenience people expect from Vercel, Railway and Render: previews, rollback,
health-gated releases, logs, domains, TLS.

This doc has four parts:

1. how the established platforms actually do hosting, reduced to the model they share;
2. what Coolify already gives us for each piece of that model;
3. where DeployAt stands today, read from the code, not from `README.md`;
4. a phased plan to close the difference, with a concrete definition of "any app".

---

## Part 1 — How the platforms do it

Vercel, Railway, Render, Heroku and Fly look different, but underneath they converge on the same
nine ideas. Those nine ideas are the parity target, not any one vendor's feature list.

### 1.1 Build → release → run, and every deploy is immutable

Each push produces a **build artifact** (a container image, or Vercel's `.vercel/output` per the
[Build Output API](https://vercel.com/docs/build-output-api)). A **release** is that artifact
plus a snapshot of configuration. The running service always points at exactly one release.

- **Vercel:** every deployment is immutable and gets its own URL. "Production" is an alias that
  points at one of them, so rollback is an instant re-alias.
- **Railway and Render:** each deploy is an image. Rollback redeploys a previous image
  ([Railway: roll back a bad deploy](https://docs.railway.com/guides/roll-back-bad-deploy)).
- **Heroku:** the twelve-factor model this all comes from — slug + config = numbered release.

The consequence is that "deploy commit X" and "go back to what was running yesterday" are both
cheap, exact operations, because the platform knows which commit and which config every release had.

### 1.2 A builder ladder, not one build method

Every platform tries the same sequence and stops at the first that applies:

1. **The repo's own Dockerfile** — the user knows best.
2. **A platform config file in the repo** — `vercel.json`, `railway.json`/`railpack.json`,
   `render.yaml`, `fly.toml`, `Procfile`.
3. **Zero-config detection.**
   - Vercel applies framework presets (install, build and output settings per framework).
   - Railway uses [Railpack](https://docs.railway.com/reference/railpack), the successor to
     Nixpacks. It has providers for Node, Python, Go, PHP, Java, Ruby, Deno, Rust, Elixir,
     static sites and shell scripts.
   - Heroku and Render use buildpacks or native runtimes.
   - Detection keys off manifests *and lockfiles*: `pnpm-lock.yaml` means pnpm, `bun.lock`
     means Bun.
4. **Ask or fail clearly.**

Detection is per directory, so a monorepo can hold several apps. It is also overridable: Railway
lets `railpack.json` force a provider, because detection does go wrong. One reported case had a
root `Cargo.toml` turn a Next.js app into "Rust"
([Railway forum](https://station.railway.com/questions/railpack-detects-wrong-language-921c0325)).

### 1.3 A small, fixed vocabulary of service kinds

Render's [Blueprint spec](https://render.com/docs/blueprint-spec) states it most cleanly, and
the others match it closely:

| Kind | Public URL | Listens on a port | Example |
|---|---|---|---|
| Static site | yes | no (served by the platform) | marketing site, built SPA |
| Web service | yes | yes | API, SSR app |
| Private service | no | yes, internal only | internal API, gRPC backend |
| Background worker | no | no | queue consumer |
| Cron job | no | no | nightly report |
| Datastore / add-on | internal | yes | Postgres, Redis, MySQL, Mongo |

A project holds any number of these, and several can come from the same repository: Railway
gives each service its own root directory and watch paths.

### 1.4 Wiring by reference, over a private network

- **Services reach each other by internal hostname**, never through the public internet. Railway
  uses `api.railway.internal`; Render and Fly have private networks.
- **Configuration is wired by reference** — Railway writes `${{Postgres.DATABASE_URL}}`, Render
  `fromDatabase:` / `fromService:`. When the database moves, every consumer follows.
- **Build-time and run-time variables are different things**, and the platform knows which is
  which. This matters for SPAs and SSR apps that bake public variables into the bundle.
- **The platform injects `PORT`**, and the app is expected to listen on it.

### 1.5 Environments and previews

There is one production environment plus ephemeral environments per branch or pull request.

- Vercel previews every push and posts the URL on the PR.
- Railway PR environments clone the *whole* project, databases included, and delete it when the PR
  closes.
- Render has preview environments described from the same Blueprint.

Variables can differ per environment.

### 1.6 Releases are gated and reversible

- **Health check before traffic moves:** the new instance must answer its health path, otherwise
  the old one keeps serving.
- **Pre-deploy / release command:** a one-off run of the new image before it takes traffic, for
  database migrations. Examples are Heroku's release phase and the pre-deploy command on Railway
  and Render.
- **One-click rollback** to any earlier release, not just the previous one.

### 1.7 Domains with no ceremony

- Every service gets a platform subdomain (`*.vercel.app`, `*.up.railway.app`, `*.onrender.com`)
  with TLS from the first deploy.
- A custom domain is "add a record, we do the certificate".

### 1.8 Runtime operations

- Build logs and runtime logs, from every instance, including the crash that stopped it.
- Restart policy, resource limits, replicas, persistent volumes, and CPU/memory metrics.

### 1.9 The whole app described in one place

`render.yaml`, `railway.json`, `vercel.json` and `fly.toml` each describe the app, and the
platform reconciles reality towards that description. The platform also keeps its own copy of
that model; the file is only an optional way in.

### What we deliberately do *not* copy

- **Serverless / edge functions and scale-to-zero** (Vercel Fluid compute, Fly auto-stop). We run
  long-lived containers on servers we pay for by the month. Scale-to-zero buys us nothing and
  costs cold starts.
- **Multi-region and a global edge network.** One region (Hetzner) is the product for now.
  Cloudflare in front of static assets is a later, separable option.
- **Horizontal autoscaling across servers.** Coolify on one server is single-node. Vertical
  limits and a fixed replica count on one host are the honest ceiling until Phase 6.

---

## Part 2 — What Coolify already gives us

The good news: Coolify v4 already has a primitive for almost every idea in Part 1, and most are in
its API. Our gaps are mostly *things we don't call*, not things that don't exist.

| Idea | Coolify primitive | API | DeployAt uses it? |
|---|---|---|---|
| 1.1 Deploy exact commit | application `git_commit_sha` + `git_branch` | PATCH `applications/{uuid}` | **Yes** (plan 0.3 in doc 14): PATCHed before every deploy, commit reset to `HEAD` after (`CoolifyProvider.CommitPinning.cs`). Before that, `git_branch` was set only at create |
| 1.1 Rollback | Retained images per commit; rollback redeploys an older image ([docs](https://coolify.io/docs/applications/deployments/rollbacks)) | UI; via API by redeploying a pinned SHA | **No.** `RollbackDeploymentAsync` throws; its comment and message now say DeployAI doesn't use Coolify's rollback yet (Phase 4), not that Coolify can't |
| 1.2 Zero-config builds | `build_pack`: `railpack` (beta, needs buildx), `nixpacks`, `static`, `dockerfile`, `dockercompose` ([docs](https://coolify.io/docs/applications/build-packs/railpack)) | create / PATCH | nixpacks, static, dockerfile and compose; the `railpack` enum value exists but nothing picks it |
| 1.3 Web / private / worker | An application with or without a domain and port | create / PATCH | web only, plus workers inside compose |
| 1.3 Cron | Scheduled tasks per application or service | `applications/{uuid}/scheduled-tasks` (CRUD, execute, executions) | **No** |
| 1.3 Datastores | Postgres, Redis, MySQL, MariaDB, MongoDB, KeyDB, Dragonfly, ClickHouse | `databases/{engine}` | Postgres and Redis only |
| 1.4 Private network | Resources on the same destination network resolve each other by container name | — | Implicitly; the database URL is the internal one |
| 1.5 Previews | Native PR preview deployments, per application, via the GitHub App source ([docs](https://coolify.io/docs/applications/deployments/preview-deployments)) | flags on application | **No** |
| 1.5 Environments | Project → environments | `projects/{uuid}/environments` | Created, but one per app; not persisted on `DeployTarget` |
| 1.6 Health-gated rollout | Health-check fields; rolling update when a health check exists and the app isn't compose ([docs](https://coolify.io/docs/applications/deployments/rolling-updates)) | PATCH application | **No.** No health-check field is ever sent |
| 1.6 Release command | *Corrected:* none suitable. `pre_deployment_command` runs in the **old** container before the build; `post_deployment_command` runs after the swap and its failure is only logged | PATCH application | **No** — migrations belong in the new image's entrypoint |
| 1.7 Domains + TLS | Traefik with HTTP-01 Let's Encrypt; `fqdn` / `docker_compose_domains` | PATCH | **Yes** — DNS-gated `https://` assignment, managed DNS, purchase |
| 1.8 Runtime logs | `applications/{uuid}/logs` | GET | Yes, one container only |
| 1.8 Volumes | Persistent and file storages, with backup schedules | `applications/{uuid}/storages` | **No** (compose named volumes only) |
| 1.8 Limits | `limits_memory`, `limits_cpus`, … | PATCH application | **No** |
| Capacity | Servers, private keys, build servers | `servers`, `security/keys` | Lists servers only; cannot add one |

Two caveats that shape the plan:

- **Rolling updates do not apply to compose applications**, and Coolify says even rolling updates
  do not *guarantee* zero downtime. A compose app always has a restart gap, so the plan prefers one
  Coolify application per service over one compose file.
- **Railpack is beta in Coolify** and needs the Docker buildx plugin on the build server. It earns
  its place behind a spike and a fallback, not as an unconditional switch.

Field names marked above should be confirmed against our instance's own OpenAPI document
(`/api/v1/openapi` or the docs) before each phase starts — Coolify's API has moved between
minor versions.

---

## Part 3 — Where DeployAt stands today

### 3.1 Strengths to keep

DeployAt is ahead of the platforms in a few places, and the plan must not trade these away:

- **Repository understanding.** `RepositoryLayoutResolver`, the detectors, inconclusive-vs-empty
  scans, and required-configuration checks go further than any of them.
- **Generated, idempotent deployment files** delivered as a PR, plus the Claude fix flow for
  `code_build` failures.
- **The domain pipeline:** DNS proven before an `https://` FQDN is written, managed DNS,
  approval-based DNS access, domain purchase, certificate re-checks.
- **The hourly verification sweep.** It checks real usage, not just a `/health` 200.

### 3.2 The "any app" matrix

This is the definition of done. Each row is a kind of app the platform must take with no manual
step. Status is from the code as of `689b25a`.

| # | App kind | Example | Today |
|---|---|---|---|
| 1 | Plain static HTML | `index.html`, no `package.json` | **Partial.** Classified as a website, but the profile still says `npm run build` / `dist` (`WebsiteBuildProfileDiscovery.cs:169`), so Coolify picks Nixpacks, not `static` |
| 2 | SPA | Vite (React/Vue/Svelte), Angular | **Works** (static, or a generated Dockerfile when env is baked in) |
| 3 | SSR Node | Next, Nuxt, SvelteKit, Astro SSR, Remix | **Mostly works** (generated Dockerfile). Always `npm install`: pnpm, yarn and Bun lockfiles are ignored |
| 4 | Node API | Express, Fastify, Nest | **Works** (Nixpacks, `npm start`) |
| 5 | .NET API | ASP.NET Core + EF | **Best supported** (owned Dockerfile, EF migrations bundle) |
| 6 | Python API | FastAPI, Flask, Django | **Partial.** The start command is guessed (`uvicorn main:app`, …); Django has no start command; no migrations |
| 7 | Go, Rust | `net/http`, Axum | **Partial** (Nixpacks; port guessed as 8080) |
| 8 | PHP, Ruby, Java, Elixir, Deno, Bun | Laravel, Rails, Spring, Phoenix | **PHP detected** (doc 14 plan 2.8): Laravel, Symfony and plain PHP deploy as one Nixpacks server on port 80, a Laravel Vite `package.json` is its asset build, and `php artisan migrate --force` is the release when migrations are committed; unverified against a live Coolify. **Ruby detected** (doc 14 plan 2.11): Rails (`rails`/`railties` plus `config/application.rb` or `bin/rails`) and Rack apps (`sinatra`/`roda`/`hanami`/`rack` plus `config.ru`) deploy as one Nixpacks server on port 3000 / 9292, Rails starts with `bundle exec rails server -b 0.0.0.0`, precompiles assets when `app/assets` or `app/javascript` exist, and runs `bundle exec rails db:migrate` as the release when `db/migrate` holds migrations; a gem is a library; unverified against a live Coolify. **Java detected** (doc 14 plan 2.13): a single-module Spring Boot app on Maven (`spring-boot-starter-parent`, `spring-boot-maven-plugin` or a Spring Boot dependency) or Gradle (the `org.springframework.boot` plugin) deploys as one Nixpacks server on port 8080, built with `./mvnw -DskipTests package` / `./gradlew build -x test` (or `mvn` / `gradle` without a wrapper) and started from the jar; no web starter makes it a worker, the actuator gives a Defaulted `/actuator/health`, and Flyway/Liquibase means no separate release (Spring runs them at startup); a plain Gradle `application` asks its role. **Multi-module JVM builds detected** (doc 14 plan 2.27): a Maven aggregator (`<packaging>pom</packaging>` with `<modules>`, nested aggregators followed) or a `settings.gradle(.kts)` with `include` is a JVM workspace whose root is every module's build context and working directory. A Spring Boot web module is a Nixpacks server with a Detected builder, built from the root with `./mvnw -pl <module> -am -DskipTests package` / `./gradlew :a:b:bootJar -x test` (or `mvn` / `gradle`), and started from its jar by literal name: `<module>/target/<artifactId>-<version>.jar` (version from the module or its `<parent>`; `finalName` honoured) or `<module>/build/libs/<name>-<version>.jar` (a literal `version =` in the module or in the root's `allprojects`/`subprojects`). A `${revision}` version, no literal Gradle version, an archive-name override, or a jar name Coolify would refuse leaves the start Inconclusive with the reason, never a glob. A Maven module without `spring-boot-maven-plugin` (its own or the root's) is a library; Boot applied from a Gradle root's `allprojects`/`subprojects` counts like Maven's root plugin, and a module that has Boot only from the root and no web starter stays undecided (it may be a shared library); a web starter reached through a sibling module (Maven dependency or Gradle `project(':x')`) makes the module a server, and an unread sibling leaves it undecided; a plain Gradle `application` subproject stays undecided; a listed module that is missing, unseen, or outside the root's directory leaves every module undecided with the reason. The aggregator is tooling. A version in `gradle.properties` and `projectDir` remapping are not read. Unverified against a live Coolify: whether Nixpacks' Java provider honours the sent build and start at a multi-module root. Spring Boot does not read `PORT`, and Coolify refuses a `-Dserver.port=$PORT` start, so routing relies on 8080 and Nixpacks' own start; unverified against a live Coolify. **Elixir detected** (doc 14 plan 2.20): a `mix.exs` depending on `phoenix` deploys as one Nixpacks server (`MIX_ENV=prod`) started by `mix phx.server` on port 4000 (Defaulted; 2.6 sets `PORT`), builds `mix assets.deploy` when `mix.exs` aliases it, and runs `mix ecto.migrate` as the release when `ecto_sql` is a dependency and `priv/repo/migrations` holds a migration; the required-configuration check names a missing `SECRET_KEY_BASE`, and DeployAI's suggested value is 64 characters. A Plug app (`plug_cowboy`/`bandit`) starts with `mix run --no-halt` and asks its port; `package:` is a Hex library; anything else is a worker. **Umbrella projects are open**: the root is tooling and each app stays undecided with the reason, never deployed. Unverified against a live Coolify. **Deno detected** (doc 14 plan 2.23): a `deno.json` or `deno.jsonc` (comments and trailing commas allowed; `deno.json` wins when both exist) with `tasks.start` deploys as one Nixpacks server started by `deno task start` and routed to port 8000 (Defaulted: `Deno.serve` and Fresh listen there and `Deno.serve` ignores `PORT`, so Coolify routes 8000 when no port is stored); it is `fresh` when `imports` maps `$fresh/` or `@fresh/core`, and runs `deno task build` first when `tasks.build` exists (Fresh 2). With no start task a `main.ts`/`mod.ts`/`server.ts` at the root is Nixpacks' `deno run -A` fallback (named, not sent); `exports` with no entry is a JSR library; anything else stays undecided with why. A `package.json` beside a Deno config is withheld, never deployed as Node, because Nixpacks builds that directory with Deno; DeployAt does not yet ask which runtime is meant. Unverified against a live Coolify **Bun detected** (doc 14 plan 2.25): an Elysia or Hono runtime dependency deploys as one Nixpacks server on port 3000 (Defaulted; `Bun.serve` reads `PORT`, else 3000), and a package with a Bun lockfile, a `module` (or `main`) naming a committed file and no start script is a plain Bun server. A start script wins (`bun run start`); with none, `bun run <module>` is settled only when `bun.lock` or `bun.lockb` is committed, otherwise the start is Inconclusive because Nixpacks would install with npm and have no `bun`. A Hono app with `wrangler.toml`/`wrangler.json(c)` or a `wrangler` / `@cloudflare/workers-types` dependency is a Cloudflare Worker and is not deployed, with that reason. Unverified against a live Coolify, including whether Nixpacks recognises the text `bun.lock` (Bun 1.2+) as it does `bun.lockb` |
| 9 | Bring-your-own Dockerfile | any | **Works.** A Dockerfile without DeployAt's marker is built as-is and never rewritten (doc 14 plan 0.1, §3.3); its `EXPOSE` port is routed on every Coolify deploy (plan 1.15) |
| 10 | Full-stack, split origin | SPA + API, two domains | **Works** for Angular + .NET; other pairs only partly |
| 11 | Compose, multi-service | repo's own `docker-compose.yml` | **Works**; *generated* compose covers Angular + .NET only |
| 12 | Monorepo with N apps | `apps/*`, pnpm/turbo/nx workspaces | **No.** At most 1 website + 1 server; wiring takes the first of each (`SplitOriginDetection.cs:69-74`) |
| 13 | Background worker | queue consumer | **Compose only**; no standalone worker target |
| 14 | Cron job | nightly script | **No** |
| 15 | App + Postgres / Redis | most apps | **Works** on Coolify and Railway; Railway app services never get `DATABASE_URL` |
| 16 | App + MySQL / MariaDB / Mongo | Laravel, WordPress-like, Mongoose | **No** (compose image names only) |
| 17 | Migrations on deploy, any stack | Prisma, Django, Rails, Laravel, Alembic | **.NET only** |
| 18 | App needing a disk | SQLite, uploads directory | **No** (compose named volumes only) |
| 19 | Preview per pull request | — | **No.** The webhook handles `push` only |
| 20 | Deploy or roll back an exact commit | — | **Deploy and restore pin the commit on Coolify** (doc 14 plan 0.3; unverified live); works on Railway |
| 21 | Prebuilt image | `ghcr.io/org/app:tag` | **No** (`applications/dockerimage` never called) |

### 3.3 Confirmed defects found while writing this plan

These are bugs, not missing features. They sit underneath several rows above, so they come
first in the plan.

1. **A user's own Dockerfile is overwritten.** *Fixed by doc 14 plan 0.1 (`8cda7e0`): generated
   Dockerfiles carry `GeneratedDockerfile.Marker`, and a file without it (and not the old
   generators' output) is classified as the user's, built from, and never written. Kept below as
   the record of the defect.*
   - `DeploymentOrchestrator` calls `ServerDockerfileProvisioner.EnsureDockerfileAsync` on every
     Coolify deploy of a server whose directory holds an entry `.csproj`.
   - The provisioner upserts `{buildRoot}/Dockerfile` whenever the content differs
     (`ServerDockerfileProvisioner.cs:129-154`). It never checks who wrote it.
   - A team's hand-tuned Dockerfile becomes an "Update Dockerfile… (generated by DeployAt)" commit
     on their deploy branch.
   - The website path (`SsrWebsiteBuildProvisioner`) has the same shape.
2. **Coolify always builds branch HEAD of the branch chosen at creation.** *Fixed by doc 14 plan 0.3:
   deploys and restores now pin `git_branch` + `git_commit_sha` and reset the commit afterwards.
   Overlapping deployments of one app are serialised per app by doc 14 plan 2.2's run gate; a
   restore does not pass the gate yet.*
   - `TriggerDeploymentAsync` sends `{uuid, force}` and ignores the branch and commit.
   - `git_branch` is never patched after creation.
   - Consequences:
     - "Deploy this branch" does not change what Coolify builds.
     - `DeploymentRestoreService` "restores" by redeploying a branch, which is HEAD, not the old
       commit.
     - A `Deployment.GitCommitSha` on a Coolify target is a record of intent, not of what ran.
3. **Stale statements in code and docs.**
   - The comment on `CoolifyProvider.RollbackDeploymentAsync` says Coolify cannot roll back.
   - The gap "DeployAI can't create a Coolify project" is stale: `CreateCoolifyProjectAsync` POSTs
     to `projects`.
   - CLAUDE.md says 9 migrations; there are 14.

---

## Part 4 — The plan

### 4.0 Shape of the end state

Two changes in how DeployAt thinks, which every phase below serves.

**A. An app model of our own.** Today the plan is "a website and/or a server, plus databases".
Replace it with a provider-neutral **App Spec**, persisted per project:

```
App
  services[]   name, kind (static|web|private|worker|cron), source (repo + rootDir | image),
               build (dockerfile|railpack|static|owned-dockerfile|compose), port, healthPath,
               startCommand, releaseCommand, schedule (cron), volumes[], limits
  datastores[] engine (postgres|redis|mysql|mariadb|mongodb), version
  storage[]    buckets
  env          per environment; values may be references: ${{db.DATABASE_URL}}, ${{api.INTERNAL_URL}}
  environments production + previews
```

- **Derived:** the scan *produces* an App Spec.
- **Confirmed:** "Change how this deploys" *edits* it.
- **Optional input:** a `deployat.json` in the repo can *override* it, the way `railway.json` does.
  DeployAt reads such a file if present and never writes one; writes into a user's repo stay
  limited to what a deploy needs.
- **Reconciled:** a Coolify reconciler turns the spec into Coolify resources on every deploy, not
  only at creation. That is the "a fix has to reach existing resources" rule applied to the whole
  app.

It fits the existing layering:

- `Core` gets the App Spec types and a new `IProviderAppReconciler`-style interface.
- `Providers/Coolify` gets a new partial per concern: `.ScheduledTasks.cs`, `.Storages.cs`,
  `.Releases.cs`.
- Dispatch stays on **role/kind**, never on provider name.

**B. A release record we trust.** Each `DeploymentTarget` records:

- the exact commit SHA built (pinned, not inferred);
- a fingerprint of the env it ran with (`TargetConfigManifest` already fingerprints values);
- the build pack;
- Coolify's deployment uuid.

"Roll back" means "redeploy release N exactly". With a pinned SHA and no `force`, Coolify reuses
the image it already holds for that commit, so a rollback is fast as well as exact.

### Phase 0 — Make what exists correct (≈1 week)

Small, high-value fixes that everything later depends on. Each fix comes with a test shown failing
first.

| # | Change | Where | Test |
|---|---|---|---|
| 0.1 | **Never overwrite a Dockerfile DeployAt did not write.** Generated files carry a marker header; regenerate only if the file is absent or carries the marker. Otherwise respect it and log "using your Dockerfile". Applies to the server and website provisioners alike. | `ServerDockerfileProvisioner`, `SsrWebsiteBuildProvisioner`, `GeneratedDeploymentFilePathRules` | Provisioner given a user Dockerfile → no upsert |
| 0.2 | **Pin branch and commit on Coolify.** Before every deploy, PATCH `git_branch` and `git_commit_sha` (resolved SHA), then deploy. Record the SHA actually sent. | `CoolifyProvider.TriggerDeploymentAsync`, orchestrator's commit-SHA block (currently Railway/Vercel only) | MockHttp asserts the PATCH body precedes `deploy` |
| 0.3 | **Real rollback on Coolify** = redeploy a recorded release's SHA (no `force`). Offer it after *any* deploy, not only failed ones. Fix the stale comment. | `CoolifyProvider.ServiceOperations`, `DeploymentRestoreService` | Restore of release N sends N's SHA |
| 0.4 | **Persist Coolify project / environment / server uuids** on `DeployTarget`, instead of re-deriving them by scanning every project. | `DeployTargetConfig`, `Management.cs`, `Database.cs` | — |
| 0.5 | **Static HTML without `package.json`** gets `build_pack=static`, no build command. | `WebsiteBuildProfileDiscovery` | Profile for `index.html`-only repo |
| 0.6 | Correct the stale gap lines (Coolify project creation, migration count). | `CLAUDE.md`, `docs/gaps/database-provisioning.md` | — |

**Done when:** matrix rows 1, 9 and 20 pass on the staging Coolify (§4.7).

### Phase 1 — A universal build ladder (≈2–3 weeks)

The aim is any mainstream language as a single web service, with no Dockerfile in the repo. The
ladder, in order:

1. Repo's own **compose file** → `dockercompose` (unchanged).
2. Repo's own **Dockerfile** → `dockerfile`, never touched (0.1).
3. **Owned Dockerfile** where DeployAt needs control it can't get otherwise:
   - .NET: Railpack's provider list has no .NET, and the EF migrations bundle lives here.
   - Frontends that bake env into the bundle — until the spike below says Railpack can do it.
4. **Railpack** for everything Railpack recognises, honouring a repo's `railpack.json`.
5. **Static** for a site with nothing to build.
6. **Ask one plain question, or hand to the Claude fix flow** — never a silent guess.

Work items:

- **Spike first (2–3 days)** — two questions:
  - Does Coolify's Railpack build pack on our servers build the corpus (Node, Python, Go, PHP,
    Ruby, Java)?
  - Does it pass build-time variables (`RAILPACK_…`, "available at build time") to Vite/Next well
    enough to retire `SsrFrontendDockerfile` for them?
  - Install buildx on the build server as part of server setup (Phase 5), not by hand.
  - If Railpack fails the spike, fall back to Nixpacks for these stacks and revisit when it leaves
    beta.
- **Detection breadth**, as provider-style detectors mirroring Railpack's model, each a small class:
  - Package manager by lockfile: npm, pnpm, yarn, Bun.
  - PHP / Laravel (`composer.json`, `artisan`).
  - Ruby / Rails (`Gemfile`, `config.ru`).
  - Java / Spring (`pom.xml`, `build.gradle`).
  - Elixir / Phoenix (`mix.exs`).
  - Deno (`deno.json`).
  - Django: `manage.py` → gunicorn `<project>.wsgi`.
  - `Procfile` `web:` as the start command, for any language. Procfile is the most common
    "how to run me" file in the wild.
- **`PORT` contract.**
  - Set `PORT` in the app's env to the port Coolify exposes, as every platform does.
  - Prefer the port the app *declares* (Dockerfile `EXPOSE`, framework default, Procfile) over the
    per-language guess in `CoolifyApiSupport`.
  - Verification already catches a wrong port as a 502. Make that failure say "the app is not
    listening on `$PORT`".
- **Health path per framework.** Set Coolify's health-check fields when we know a path: the
  generated `HealthController`, `/api/health` conventions, or `/` for static and SSR. This turns on
  Coolify's rolling update for every non-compose app.

**Done when:** matrix rows 1–9 all pass on staging with no Dockerfile in any repo except row 9.

### Phase 2 — Any shape: N services, workers, cron, more datastores, migrations, disks (≈4 weeks)

The aim is matrix rows 10–18: the App Spec (4.0 A) replaces "one website + one server".

- **Monorepo discovery.**
  - Enumerate apps from `package.json` workspaces, `pnpm-workspace.yaml`, turbo/nx config, and
    `apps/*`, `services/*`, `packages/*` that are runnable.
  - Each becomes a service with its own root directory.
  - `RepositoryLayoutResolver` grows from "where is *the* app" to "where are the apps". This also
    closes the open "which sibling is the server" item in `docs/12-repository-scanning.md`.
- **Service kinds on Coolify.** One Coolify application per service, all in one Coolify project and
  environment (shared private network), and no compose unless the repo brings one.
  - `web`: as today.
  - `private`: no domain, port exposed internally only.
  - `worker`: no domain, no port, health check off.
    - Detected from `Procfile` `worker:`.
    - Also from Celery / Sidekiq / BullMQ / Hangfire-server-only entry points.
    - Also from a compose service with a command and no port (logic exists in `ComposeGraphBuilder`).
  - `cron`: Coolify **scheduled task** on the owning service's container.
    - Detected from `vercel.json` `crons`, Railway `cronSchedule`, Procfile `clock:`, and Render
      `type: cron` if a `render.yaml` is present.
    - DeployAt offers, the user confirms. A cron's schedule is never guessed silently.
- **Reference variables and private URLs.**
  - Env values in the project store may reference another service: `${{api.INTERNAL_URL}}` →
    `http://<coolify-container-name>:<port>`, and `${{db.DATABASE_URL}}`.
  - Resolved by DeployAt at every deploy, so moving or recreating a service re-wires its consumers.
  - This generalises today's hard-coded database keys and the guessed CORS key list.
- **Release command = migrations for every stack.**
  - *Corrected:* Coolify's pre-deployment command runs in the old container, so it cannot be this step.
    Run migrations in the new image's entrypoint, under a lock, before the health check passes
    (doc 14, DD-10).
  - Detected per ecosystem:
    - `prisma migrate deploy`
    - `python manage.py migrate`
    - `bin/rails db:migrate`
    - `php artisan migrate --force`
    - `alembic upgrade head`
    - `npx knex migrate:latest`
    - EF keeps its bundle.
  - Closes "Only .NET apps get their schema/migrations applied automatically".
  - Pairs with the standing rule to **validate the migration chain before deploying**: for EF and
    Prisma, check for duplicate creates and out-of-order timestamps before the release command can
    fail halfway.
- **More datastores.**
  - MySQL, MariaDB and MongoDB through `databases/{engine}`.
  - Detection from drivers: `mysql2`, `pymysql`, `pdo_mysql`, `mongoose`, `pymongo`, `Pomelo.*`,
    `MongoDB.Driver`.
  - Wiring under each ecosystem's conventional names (`DATABASE_URL`, `MYSQL_URL`, `MONGODB_URI`,
    `ConnectionStrings__…`).
  - Fix Railway's missing `DATABASE_URL` while there.
- **Volumes.**
  - A Coolify persistent storage for a service that needs a disk: SQLite files, a configured upload
    directory, `STORAGE_PATH`-style keys.
  - Prefer object storage when the app supports S3; a volume pins the app to one server, and the
    user should be told so in plain words.
- **Generated compose stays for the single-origin case it already serves.** Pick one of the two
  compose generators and delete the other (an open gap).

**Done when:** matrix rows 10–18 pass on staging. The reference corpus gains a 3-app monorepo
(web + API + worker + cron + Postgres + Redis).

### Phase 3 — Environments and previews (≈3 weeks)

The aim is matrix row 19, plus staging environments.

- **Data model.**
  - An `Environment` entity under `Project`: `production`, `staging`, `pr-<n>`.
  - Each carries a branch, its own env-var overrides, and one Coolify environment.
  - `DeployTarget` gains an environment.
  - Production behaves exactly as today.
- **PR previews, Railway-style rather than Coolify-native.**
  - Coolify's native previews clone a *single application* and share its database. That is wrong
    for a multi-service app, and dangerous: a preview running migrations against production data.
  - DeployAt-managed previews work like this:
    - On `pull_request` opened/synchronize, reconcile the App Spec into a `pr-<n>` Coolify
      environment.
    - Give it fresh datastores, optionally seeded.
    - Use URLs on the platform subdomain: `pr-<n>-<app>.<platform-domain>`.
    - Tear everything down on close or merge.
  - TTL and a per-user cap keep capacity bounded.
  - Webhook: add `pull_request` handling beside `push` in `GitHubWebhookHandler`.
- **Tell the user where it is.**
  - A GitHub deployment status or check on the PR carrying the preview URL, which is what Vercel
    does.
  - A comment only if the user opts in. Commits and comments in their repo are product surface.
- **Divergence warning before deploy** (standing rule):
  - Compare the deployed ref with the default branch.
  - Say "5 ahead, 22 behind" in plain words before a non-default branch goes to production.

**Done when:** opening a PR on a corpus repo yields a working, isolated preview URL within one
deploy time, and closing it leaves no Coolify resources behind (asserted by the sweep).

### Phase 4 — Release safety and operations (≈2–3 weeks)

The aim is the Part 1 §1.6 and §1.8 experience.

- **Health-gated releases.**
  - With health paths set (Phase 1), Coolify keeps the old container when the new one fails its
    check.
  - DeployAt reads that outcome and reports "your new version failed its health check; the
    previous version is still live". It must not call that a successful deploy, nor a site outage.
- **Automatic rollback** when a release passes the health check but `RuntimeExceptionCheck` or
  verification fails hard within N minutes. Opt-in per project, as an exact-SHA redeploy (0.3).
- **Runtime logs that work** — this closes both open runtime-diagnostics gaps.
  - Read a stopped container's last output.
  - Read every service's logs, not one container's.
  - If Coolify's API cannot, run a small DeployAt log-reader on each server: Docker API, read-only,
    installed by Phase 5's server bootstrap.
- **Resource limits per service** (`limits_memory`, `limits_cpus`), with sane defaults by kind.
  These are prerequisites for sharing servers among users.
- **Replicas on one host** for stateless web services, only where Coolify supports it for that
  build pack. Multi-host scaling is out of scope (Part 1, "not copied").
- **Metrics.** CPU/memory per service, from Coolify's metrics if exposed, otherwise from the same
  server agent. Shown as plain "using 70% of its memory" and folded into the hourly sweep.

**Done when:** a deliberately broken release on staging leaves the old version serving, the user
sees why, and one click returns to any of the last N releases.

### Phase 5 — Platform mode on our own Hetzner fleet (≈4 weeks; can start in parallel with Phase 2)

"Our publication is our own Coolify and server in Hetzner" means users should never bring a
Coolify token at all. That is redesign Pillar 3 (`docs/10-redesign-intelligent-entry-point.md`).
Today a Coolify instance is a credential the user types in; this phase makes ours the default.

- **Operator-owned Coolify as the default target.**
  - Its credentials come from a secret store, not from a user.
  - Closes the operator-credentials gaps: store, validity check that proves *writes*,
    `ValidateOnStart`, rotation.
- **Tenant isolation.** This is the item that decides whether outsiders can safely share a server.
  - One Coolify project per DeployAt project.
  - **Spike:** Coolify attaches resources to a destination network, and by default many resources
    share one. Confirm whether per-project destinations (separate Docker networks) can be created
    and assigned via the API.
  - Until that is proven, a tenant's database is reachable by name from another tenant's container
    on the same server, so the platform is not safe for unrelated users.
  - Resource limits (Phase 4) and per-user quotas follow.
- **Capacity through the Hetzner Cloud API.**
  - Create a server with cloud-init: Docker, buildx, DeployAt's agent.
  - Register it in Coolify (private key + `servers` + validate).
  - Mark build servers separately so builds don't starve running apps.
  - A placement policy picks the least-loaded server per new project.
  - No human SSHs anywhere — the core rule.
- **Domains per server.**
  - The platform subdomain gets per-app DNS records written through the managed-DNS code we
    already have, instead of one wildcard pinned to one server.
  - Closes "The platform wildcard subdomain serves one server".
- **Private repositories.**
  - One DeployAt GitHub App, registered once in the operator Coolify as its source.
  - That one-time registration is the only operator step, written down in
    `docs/coolify-smoke-test.md`. If Coolify's API can create sources, it gets automated too.
  - Users install DeployAt's GitHub App; nothing is set up per user in Coolify.
- **Bring-your-own Coolify stays as an advanced option.** The provider abstraction already supports
  it; it just stops being the default path.

**Done when:** a new user with only a GitHub account deploys corpus repos onto a server DeployAt
created itself. Another user's containers cannot reach theirs, which the sweep asserts with an
actual connection attempt.

### Phase 6 — Optional: own the build (decide after Phase 4)

Vercel and Railway build on their own builders, then ship an image. We could too:

1. A DeployAt build server runs Railpack, Docker or BuildKit.
2. It pushes to a private registry.
3. Coolify deploys it as `applications/dockerimage` (also matrix row 21).

What that buys:

- true immutable artifacts and instant rollback by tag;
- a shared build cache;
- builds that never commit generated files into user repos — the generated Dockerfile becomes
  build-time-only;
- previews that don't build on production servers.

What it costs: a registry, image garbage collection, and a second build path to operate.

Worth it if Phases 1–4 show builds starving app servers, or users objecting to generated files in
their repos. Not before.

### 4.7 How we know it works: the reference corpus

The matrix in §3.2 only means something if it is exercised. Build a **reference corpus**:

- one tiny public repo per matrix row, owned by the DeployAt GitHub org;
- deployed by a nightly job onto a staging Coolify on its own Hetzner box;
- checked with the `verify-deploy` skill's standard — a real request per app, not `/health`.

The nightly result *is* the "any app" status: a row is supported when its repo is green. Provider
code keeps its boundary tests (request built, response parsed) in CI. The corpus is the
integration layer CI cannot reach, and it is exactly the "verification must exercise real usage"
rule made permanent.

### 4.8 Sequencing at a glance

```
Phase 0  correctness ────▶ Phase 1  build ladder ────▶ Phase 2  app model ────▶ Phase 3  previews ──▶ Phase 4  safety/ops
                                    └──────────────── Phase 5  platform mode (parallel; isolation spike first) ───────────┘
                                                                                                     Phase 6  own build (decide later)
```

If the platform is opened to users outside the team before Phase 5 lands, its **tenant-isolation
spike and resource limits move to the front of the queue**, ahead of everything except Phase 0.

---

## Sources

- Vercel — [Build Output API](https://vercel.com/docs/build-output-api),
  [builds](https://vercel.com/docs/fundamentals/builds)
- Railway — [Railpack](https://docs.railway.com/reference/railpack),
  [languages & frameworks](https://docs.railway.com/languages-frameworks),
  [rollback](https://docs.railway.com/guides/roll-back-bad-deploy),
  [Railpack mis-detection thread](https://station.railway.com/questions/railpack-detects-wrong-language-921c0325)
- Render — [Blueprint spec](https://render.com/docs/blueprint-spec),
  [service types](https://render.com/docs/service-types),
  [private services](https://render.com/docs/private-services)
- Coolify — [Railpack build pack](https://coolify.io/docs/applications/build-packs/railpack),
  [preview deployments](https://coolify.io/docs/applications/deployments/preview-deployments),
  [rollbacks](https://coolify.io/docs/applications/deployments/rollbacks),
  [rolling updates](https://coolify.io/docs/applications/deployments/rolling-updates),
  [health checks](https://coolify.io/docs/applications/configuration/health-checks),
  [scheduled tasks API](https://coolify.io/docs/api/endpoints/scheduled-tasks/create-scheduled-task-by-application-uuid),
  [storages API](https://coolify.io/docs/api/endpoints/applications/list-storages-by-application-uuid)
