# DeployAI — working guidance

DeployAI is a non-technical deployment platform: connect GitHub once, link a provider, and
publish website + server in one flow. `docs/00-README.md` indexes the planning docs;
`docs/gaps/README.md` indexes what is known to be missing.

The rules in the second half of this file are not style preferences — they are the product
promise, and they decide what a change *should be*, not just how it should look. Read them
before proposing one.

## Where things are

| Path | What lives there |
|---|---|
| `src/DeployAI.Api` | Controllers, the bulk of the behaviour (`Services/`, ~18k lines), the SignalR hub, Hangfire jobs, and the deployment file templates |
| `src/DeployAI.Core` | Contracts and domain types only — provider interfaces, the deployment graph, plan and target config. No I/O, no provider SDKs |
| `src/DeployAI.Infrastructure` | GitHub reading and repository scanning, framework adapters (Dockerfile generation), OAuth, JWT, AES encryption, typed options |
| `src/DeployAI.Providers` | Provider implementations: Coolify, Railway, Vercel, and Hetzner object storage |
| `src/DeployAI.Providers.Railway.GraphQL` | Strawberry Shake typed Railway client, generated at build time from committed `Operations/**/*.graphql` + `schema.graphql` |
| `src/DeployAI.Data` | EF Core entities, `DeployAIDbContext`, migrations |
| `src/DeployAI.Tests` | xUnit — about 200 test files, 4649 tests, 4646 executed (2026-12-10) |
| `client/` | Angular 18 SPA |
| `mcp/deployai-mcp/` | The DeployAI MCP server (TypeScript, stdio): monitoring and operating DeployAI from an agent, thin over the API; started by the root `.mcp.json`. `docs/mcp/README.md` maps every tool to its endpoint |
| `docs/` | Planning docs (`00-README.md` is the index), `gaps/` narratives, the Coolify smoke test, the split-origin playbook |
| `.claude/skills/` | `diagnose-coolify-deploy`, `verify-deploy`, `curate-project-knowledge` — invoke these rather than re-deriving what they encode |
| `.cursor/rules/` | Four always-on conventions, summarised under "Code conventions" below |

Two structural details that surprise people:

- **`DeployAI.Providers.Railway.GraphQL` is not in `src/DeployAI.slnx`.** CI builds it as its own
  step, and that build *is* the check that every committed GraphQL operation still matches
  `schema.graphql`. Building or testing the solution will not catch a broken operation — see
  `docs/railway-graphql-schema.md`.
- **`src/Program.cs` and `src/Controllers/HealthController.cs` are orphans.** Namespace
  `DeployAI.Generated`, sitting under no project directory, compiled by nothing. They are
  template output that got committed; editing them has no effect on anything.

### Layering

`Api → Infrastructure + Providers → Core`, with `Data` referenced by `Api` and `Infrastructure`.
Core holds no I/O: a provider SDK, an `HttpClient`, or a `DbContext` appearing there is the
mistake to catch in review. Provider-specific behaviour lives behind an interface in
`Core/Providers` and is implemented in `Providers/` — per `docs/00-README.md`'s first guiding
principle, adding a provider should be one class plus a registration and nothing else.

### Vocabulary that keeps tripping people up

| Term | Meaning |
|---|---|
| `DeployTarget` | **Persistent.** One configured destination of a project (this app's server, on this Coolify instance). Carries `ConfigJson`. |
| `DeploymentTarget` | **Per-run.** One target's participation in one deployment. Carries status, logs, failure analysis. |
| `DeployTargetConfig` | The parsed `ConfigJson`: role, root/build/output directories, Dockerfile path, compose fields, and the `IsDatabaseTarget` / `IsStorageTarget` / `IsDeployableTarget` predicates. |
| Role | `website`, `server`, `database`, `storage` (`DeploymentPartRoles`). **Dispatch keys off role, never provider name** — two parts can share one Coolify instance and still be different things, and matching on provider collapses them into one. |
| Plan kind | `default`, `coolify-fullstack` (two apps, two domains, wired cross-origin), `coolify-compose` (one compose resource, single origin), `coolify-single` (`DeploymentPlanKind`). |
| Split vs single origin | Split origin needs cross-origin API URL injection and CORS wiring; `DeploymentPlanKindValues.IsSingleOrigin` is what says those checks must *not* run for a compose app. |

Storage is a role, not a deploy target: it is provisioned like a database and wired in as env
vars, so it must never appear in provider pickers or progress bars.

## How a deploy actually flows

1. **Scan** — `GET /api/github/repos/{owner}/{repo}/deployment-plan`. The detection pipeline
   (`IDetectionService` over one repository snapshot, `docs/14-hosting-platform-design.md` Phase 1)
   establishes where in the repo each app lives, its role and its build; nothing else may answer that
   (`LayoutAnswerArchitectureTests`). `EnvVarDetector`, `DatabaseRequirementDetector` and
   `ObjectStorageNeedDetector` read what it needs from the files of the unit detection found. Every scan reports what it managed to
   read — `IsInconclusive` exists so "found nothing" and "could not look" stay distinguishable.
2. **Readiness and setup** — `DeploymentReadinessService` scores the repo against the chosen
   shape (`SplitOriginReadinessEvaluator` or `SingleOriginComposeReadinessEvaluator`).
   `DeploymentSetupService` generates the missing deployment files and opens a PR on the user's
   repo. `DeploymentFileGeneratorSelector` picks between `TemplateDeploymentFileGenerator`
   (files under `src/DeployAI.Api/DeploymentTemplates/`, catalogued in `catalog.json`) and
   `HybridDeploymentFileGenerator` (Claude, via `AnthropicMessageClient`), falling back to
   templates when no Anthropic key is configured rather than failing the flow.
3. **Project creation** — `POST /api/projects/from-plan` writes a `Project` and its
   `DeployTarget`s.
4. **Trigger** — `POST /api/projects/{id}/deployments` → `DeploymentOrchestrator.TriggerAsync`
   creates the `Deployment` plus one `DeploymentTarget` per deployable target, and enqueues one
   Hangfire job per target (`DeploymentJobRunner.RunAsync`).
5. **Pre-provider work, per target** — website targets get frontend env wiring and, where the
   framework inlines env at build time, a generated Dockerfile (Nixpacks builds see none of the
   app's environment). Server targets get their Dockerfile **regenerated on every deploy**, a
   required-configuration check, and object-storage auto-provisioning. All of this is
   *advisory*: each step is wrapped so a failure logs and continues rather than failing a deploy
   that would otherwise succeed — but every outcome that matters is written to the deploy log
   the user reads.
6. **Deploy** — `IProviderFactory.GetProvider(name)` → `TriggerDeploymentAsync`, then
   `GetStatusAsync` polling and `StreamLogsAsync`, each line persisted as a `DeploymentLog` and
   broadcast over SignalR (`/hubs/deployments`, JWT accepted via `access_token` query param).
7. **Finalize** — status aggregated across targets (`partial` when only some succeed),
   `RuntimeExceptionCheck` reads the running container for unhandled exceptions,
   `DeploymentVerificationService` exercises the deployed thing, and `DeploymentFailureAnalyzer`
   classifies any failure. A `code_build` classification is what makes the Claude fix flow
   available — `docs/deploy-failure-fix.md`.

Two recurring Hangfire jobs run alongside this, registered in `Program.cs`:
`EnvironmentDriftCheckJob` every six hours and `ProjectHealthMonitorJob` hourly.

## Development workflows

### Backend

```bash
dotnet build src/DeployAI.slnx
dotnet test  src/DeployAI.Tests/DeployAI.Tests.csproj
dotnet test  src/DeployAI.Tests/DeployAI.Tests.csproj --filter "FullyQualifiedName~RequiredConfigurationCheckTests"

# Separate step — validates every committed GraphQL operation against schema.graphql.
# Not part of the solution, so the commands above will not catch a broken operation.
dotnet build src/DeployAI.Providers.Railway.GraphQL/DeployAI.Providers.Railway.GraphQL.csproj
```

Run it locally:

```bash
docker compose up -d          # PostgreSQL 16 on :5432
cd src/DeployAI.Api && dotnet run   # :5000, Swagger in Development
```

The API creates the database if it is absent and applies EF migrations at startup — both are
skipped in the `Testing` environment, which also swaps Hangfire to memory storage. Add a
migration with:

```bash
dotnet ef migrations add <Name> --project src/DeployAI.Data --startup-project src/DeployAI.Api
```

Migrations are few and long-lived (22 as of writing). `MigrationChainTests` fails CI on a
duplicated table, an out-of-order id, or a model change no migration captures. Before adding one,
check the standing rule on validating the chain — a migration that duplicates a table or lands out of order applies to
no database at all.

### Frontend

```bash
cd client
npm install
npm start                                                     # :4200, proxies /api + /hubs → :5000
npm test -- --browsers=ChromeHeadless --watch=false
npm test -- --include="**/your-file.spec.ts" --browsers=ChromeHeadless --watch=false
npm run build
npm run e2e                                                   # Playwright, client/e2e/
```

OAuth callbacks must hit the same origin as the SPA, so develop against `:4200` and let the
proxy forward — not against `:5000` directly.

In production the SPA and API are split-origin. `client/scripts/write-api-env.mjs` bakes
`NG_APP_API_URL` into `client/src/app/core/api-base.ts` at build time, and `apiBaseInterceptor`
prefixes `/api` and `/hubs` requests with it; `client/vercel.json` rewrites are the fallback.
`API_BASE_URL` is a **build-time** input — changing the variable requires a redeploy.

### CI

`.github/workflows/build.yml` runs on every push and PR to `main`/`master`: backend restore →
GraphQL schema validation → build → test, and frontend `npm ci` → unit tests → build. Both jobs
must be green. Per the standing rule below, a red build is fixed or deleted, never left running.

### Configuration and secrets

Settings come from `appsettings.json` with a gitignored `appsettings.Development.json` override,
or from environment variables using the `Section__Key` convention (`ConnectionStrings__Default`,
`GitHub__ClientSecret`, `Anthropic__ApiKey`). `README.md` lists the full set. Never ask a human
to paste a credential — that is a standing rule, not a preference.

## Code conventions

**Enums over strings** for any fixed value set — status, role, provider, category. Shared enums
live in `DeployAI.Core`; API-only sets can be `internal`. In TypeScript use string enums whose
values match the JSON, not union types. String *constants* alongside an enum
(`ProviderNameValues`, `DeploymentPlanKindValues`) are the established pattern for values that
are persisted or sent over the wire — extend those rather than introducing a bare literal.

**Tests ship with behaviour.** xUnit + Moq + `RichardSzalay.MockHttp`, mirroring the area under
test (`Services/`, `Providers/`, `GitHub/`, `Integration/`). Most names are underscore-separated
(`Apply_RefusesAmbiguousGraphs`, `StorageKeys_FollowTheConsumersConvention`); some newer ones
are full sentences describing the behaviour. Match the file you are in. Provider tests assert at
the boundary — request built, response parsed, against recorded or faked payloads — because CI
cannot call a real provider. Angular specs sit next to their source as `*.spec.ts`.

**Angular components are three files** — `.ts`, `.html`, `.scss` — never inline `template:` or
`styles:`. Components are standalone, routes are lazy-loaded, state lives in signal-based stores
under `core/stores/`. Use design tokens from `client/src/styles/_tokens.scss` rather than
hardcoded colours or `[data-theme='dark']` branches; no shadows or `backdrop-filter` on cards
and panels (overlays excepted).

**Providers are partial classes split by concern** — `CoolifyProvider.Management.cs`,
`.Database.cs`, `.ServiceOperations.cs`. A new capability is usually a new interface in
`Core/Providers` plus a new partial, not a wider `IDeploymentProvider`.

**Comments carry the incident, not the mechanics.** The distinctive habit in this codebase is
that a non-obvious guard explains which real failure produced it — see the Dockerfile
regeneration block in `DeploymentOrchestrator.RunAsync`, or the class summary on
`RequiredConfigurationCheckTests`. Public contracts in `Core` carry XML doc comments. When you
fix something subtle, write down what it cost.

**Files DeployAI writes into a user's repository are product surface.** Generated files must be
idempotent — regenerating with no change must produce no commit — and commit messages must name
what actually changed. `GeneratedDeploymentFileValidator` and `GeneratedDeploymentFilePathRules`
exist to enforce this; extend them rather than trusting a caller to be careful.

**Do not trust `README.md` on scope.** It describes only Vercel and Railway and never mentions
Coolify or Hetzner object storage, which are now central; `docs/00-README.md` still says
"Planning phase". Read the code, and treat the drift as recorded under Known gaps below.

## Core rule: if we do it by hand, DeployAI should do it

**Anything a human has to do in the Coolify UI, or over SSH on a Hetzner box, is a gap in
DeployAI — not a chore to repeat.** The product promise is that a non-technical user never
touches a terminal or a provider dashboard. Every manual step we perform ourselves is a step
that user would also have to perform, and cannot.

When a task requires going into Coolify or onto a Hetzner host, treat it as two pieces of work:

1. **Unblock** — do the manual thing if something is broken right now.
2. **Close the gap** — file or implement the DeployAI capability that would have made step 1
   unnecessary. Do not let step 1 happen twice without step 2.

If closing the gap is out of scope for the current change, say so explicitly and record it
rather than silently absorbing the manual step.

## Core rule, second half: if we fix it in one app, DeployAI should fix it for every app

The rule above is about steps taken in a provider's UI. This one is about edits made in a
deployed app's own repository, and it is the more expensive of the two, because the cost is
paid again per app rather than per incident.

**When a change is needed in an app DeployAI deploys, ask whether the next app would need the
same edit. If it would, the change belongs in DeployAI.** Fixing it in one repository and
moving on means the second app rediscovers the bug, the third rediscovers it again, and the
knowledge lives in whichever repository happened to hit it first — where no other app can
reach it.

Apply the same two steps: **unblock** the app that is broken now, then **close the gap** so no
app needs that edit again. What "close the gap" means depends on which of two kinds it is:

- **The same edit in every app → DeployAI writes it.** A Dockerfile, a storage adapter, an
  EF-migration step at container start, a health endpoint, the four Hetzner S3 quirks
  (`ForcePathStyle`, `WHEN_REQUIRED` checksums, SigV4, buffering non-seekable streams). None of
  this is any app's business logic; it is platform code that happens to live in the app's
  repository, and DeployAI already commits generated files, so it can own it.
- **The app's own logic → DeployAI detects the class.** It cannot write the fix and must not
  try. But a failure that reached production once will reach it again in another app, and
  DeployAI can nearly always catch the *shape*: an unhandled exception in the runtime log after
  a deploy, a configuration key the code declares and the target lacks, a bucket whose
  round-trip fails. Detection is the reflected change.

The test that keeps this honest: **could this fix have been written without knowing which app
it was for?** If yes, writing it in one app was the wrong place.

Worked example, both halves in one incident. Getting a single image upload working took four
fixes: SigV4 signing, unsigned-payload rejection, missing bucket CORS, and provisioning that
only ran at bucket creation. Three were platform code hand-written into one app's repository —
identical in every .NET app on Hetzner, and the reason the storage generator is a recorded gap
below. One, an EF query that could not translate, was that app's own logic — unfixable by
DeployAI, but it logged an unhandled exception on every request, which DeployAI can read.

## Rules are about DeployAI, never about a deployed app

Every rule here states what **DeployAI** does for **any** app it deploys. Rules are generic by
construction.

If a rule can only be written as "remember to do X in repo Y," it is not a rule — it is a
missing capability, and it belongs in the section below as a gap to close. A platform whose
correctness depends on the discipline of the person using it has not delivered its promise.
Our users are non-technical; they will not remember, and should not have to.

The same test applies to us. Guidance that reads *"be careful to…"* is a design smell. Ask what
DeployAI could detect, refuse, or repair automatically instead.

## Standing rules

**Detect divergence before deploying.** DeployAI knows the deployed ref and can read the
repository. When the branch being deployed has diverged from the user's other branches, say so
before deploying, in plain terms ("the branch you're deploying is 5 ahead and 22 behind your
local `main`"). Silent deploys of a stale ref let parallel lineages drift until the same feature
gets built twice — which is unmergeable rework, not a merge conflict.

**Validate the migration chain before deploying, not during.** Where an app uses migrations,
check that the chain actually applies: no two migrations creating the same table, no ordering
that puts a newer migration before an older one. A failed merge is recoverable; a migration
chain that applies to no database at all is a schema reconciliation project.

**Diagnose from the deployed artifact, never from the local repo.** Local code is not what is
running — usually not even the same commit. Establish, in order: which commit is deployed, what
routes it actually serves (an OpenAPI or route listing beats guessing), and what the container
logs say. Read source last, and only from the deployed ref. Probing invented paths produces
confident wrong answers. The `diagnose-coolify-deploy` skill encodes the order that works.

**Verification must exercise real usage.** A `/health` 200 proves a process is listening, not
that the app works. Treat a deployment as verified only when something a user would actually do
has been exercised. The `verify-deploy` skill is this rule as a checklist.

**New behaviour ships with tests — unit and integration.** Unit tests for logic that can be
exercised in isolation; integration tests for anything that crosses a boundary (HTTP endpoint,
database, provider API). Neither substitutes for the other: unit tests catch wrong logic,
integration tests catch wrong wiring, and most incidents here have been wiring.

For a bug fix, the test must be **shown to fail against the unfixed code** before the fix is
committed. Run it, watch it fail, then fix. A test written after the fix and never seen red
proves only that it agrees with the current implementation — it is decorative, and it will not
catch the regression it was written for.

Provider work cannot call real provider APIs in CI. Test at the boundary instead: assert the
request built and the response parsed, against recorded or faked payloads. "It can't be tested
because it talks to Coolify" means the seam is in the wrong place.

This rule is weaker than the others because it depends on discipline rather than enforcement —
by the standard above, that makes it a design smell. CI (`.github/workflows/build.yml`) runs the
suite on every PR to `main`, but nothing yet requires a change to arrive with tests. Closing
that is the real fix; until then, the rule is a promise we keep by hand.

**A red build that everyone ignores is worse than no build.** CI was failing on every run for
weeks — one stale Angular spec asserting a rendering the component had deliberately replaced —
so "the build is red" carried no information and nobody looked. Six merges went into an
already-failing pipeline before anyone checked. When CI breaks, fix it or delete the check;
leaving it red trains the team to stop reading the one signal that runs on every change.

**A fix has to reach the resources that already exist.** An operation that runs only when a
resource is created never runs again — so a fix lands on things made after it, and the person who
reported the bug still has it. Prefer re-running the operation on every deploy, idempotently, over
running it once at creation; "already set up" is not a reason to skip, it is the case that needs
checking. Observed five times in a single day: the server Dockerfile generated when an application
was created and never regenerated; duplicate env-var repair wired only to the database-linking
path; `ProvisionAsync` requiring a storage link nothing ever created; a bucket's CORS rule applied
only at bucket creation; and storage re-provisioning skipped whenever a link already existed. Two
of those were introduced and found the same day, which is the point — the shape is easy to write
and hard to see, so it wants a check that fails rather than a comment that informs. A sixth arrived
with the buy-a-domain flow: the DNS record write ran only in the `Pending` state, so a zone that was
not listable in that one instant — the normal case moments after buying the domain — was never
written at all, and the domain waited out its deadline for a record DeployAI owed it.

**An absence must say which absence it is.** "Found nothing" and "could not look" are different
answers, and code that returns the same value for both turns a blind scan into a confident
negative. Every scan reports what it managed to read: `EnvScanResult.IsInconclusive`,
`RepositoryLayout.IsInconclusive`, and the storage verification's could-not-check line all exist
for this. A deploy may proceed on the first; it must never proceed silently on the second.

**Writes into a user's repository are a product surface.** Commits DeployAI authors live in
someone's history permanently. Messages must say specifically what changed, and generated files
must be idempotent — regenerating should produce no commit when nothing changed. Prefer opening
a PR over pushing directly to a default branch: a silent push to `main` is itself a cause of the
divergence described above.

**Never require a credential to be typed or pasted.** Every secret DeployAI needs should come
from a store it reads — an ignored local file, environment variables, or the provider's OAuth
flow. If a debugging session requires a human to paste a token, that is a gap. Prefer HTTPS
endpoints; treat any secret that has transited a chat or a plaintext channel as compromised and
rotate it.

## Known gaps

Recorded so they get closed rather than re-done by hand. One line each — full narrative for
each lives in `docs/gaps/` (see `docs/gaps/README.md` for the index), following the same shape
as `docs/12-repository-scanning.md`. When you close or open a gap, update both: the one-liner
here, and the doc it links to. The `curate-project-knowledge` skill is this loop as a checklist.

### Provisioning & environment variables — [docs/gaps/provisioning-and-env-vars.md](docs/gaps/provisioning-and-env-vars.md)
- ~~Duplicate env-var repair only runs on the database-linking path~~ — closed in `511db92`
  (`DeploymentOrchestrator` reconciles every target on every deploy); this line outlived the fix by
  seven weeks, the same way the env-scan bullet did.
- ~~Env-var upserts still loop one key at a time in two callers instead of batching~~ — closed (plan 3.4,
  tests `facb02d`); one `UpsertEnvVarsAsync` per service, unverified against a live Coolify or Railway.
  Object-storage provisioning and the compose env endpoint batch too (3.48); one conditional per-key
  port-routing loop remains in `DeploymentOrchestrator`.
- A brand-new app is born with duplicate variables — 14 on one created 2026-09-22. Probably
  Coolify's `is_preview` twins (14 keys, each with its twin), which env reads and the every-deploy
  repair now honour instead of deleting; a second writer is ruled out only once a live app is checked.
- ~~The managed environment store was project-wide~~ — closed; a secret on a website-only project still has nowhere else to go.
- CORS wiring is a guessed key-name list with nothing checking whether the guess was right — on Railway,
  Vercel, and where a server's configuration could not be read. A Coolify service the app model knows
  now gets the key it reads, from references, in one batch per deploy (plan 3.9), and a Coolify compose
  app gets its settings from references read out of the compose file at the repository root (plan 3.47);
  both unverified live.
- Secrets DeployAI generates exist only in DeployAI's own database, with no export path.

### Compose deployments — [docs/gaps/compose-deployments.md](docs/gaps/compose-deployments.md)
- Coolify's proxy labels freeze a stale port. DeployAI never writes them wholesale; since 2026-12-15 it
  corrects only the port in saved labels before every non-compose deploy, and creates an inlining site on
  the generated Dockerfile's port. Verified live on the notes test app (2026-12-15); a corrected release is
  never skipped as unchanged.
- A compose deploy could silently collapse to just its frontend — closed for the silence, open for the manual "set up deployment files" step.
- Two unfinished implementations of compose generation exist side by side; neither is chosen.
- A compose app on DeployAt's own servers runs without the 1 CPU / 1 GB limits (plan 6.3): Coolify reads compose limits from the compose file, so DeployAt sends none and the deploy log says so.
- ~~Connection-string keys declared only in a compose environment block were invisible to detection~~ — closed (`e6e181e`).
- ~~A compose app never received a domain, so its Traefik route never existed~~ — closed (`5967a81`).

### Runtime diagnostics — [docs/gaps/runtime-diagnostics.md](docs/gaps/runtime-diagnostics.md)
- `runtime-logs` can't read a stopped container's crash on older Coolify instances (current source reads one; the version it changed in is unconfirmed, assumed v4.4); on any version, a container removed after failing its deploy health check survives only in that deploy's log, which `runtime-logs` never consults. Since plan 4.37 the first two minutes of runtime output are saved with each Coolify release and `RuntimeExceptionCheck` reads them, and the "Container logs:" block, when the live read fails; after a health-check rollback the live read succeeds on the old container, so that case is still missed.
- A compose app's non-primary service is invisible to `runtime-logs` — Coolify v4.4+ accepts `service_name` to pick one, but DeployAI never sends it, so it still reads only the first container.

### Verification & required config — [docs/gaps/verification-and-config-checks.md](docs/gaps/verification-and-config-checks.md)
- ~~The wizard shows nothing different for an inconclusive env scan vs. a genuinely empty one~~ —
  closed in `e9b5708`, and the one-liner here stayed wrong for seven weeks after it. The branch is
  now covered by `project-wizard.component.spec.ts`, verified by disabling it and watching the
  screen go back to telling an unreadable repository it needs no settings.
- The required-configuration check warns but never blocks a deploy into a known crash-loop.
- Nothing flags a setting the app has that no code actually reads.
- ~~Project status is never revalidated against the provider~~ — closed; `IProviderApplicationExistence`
  asks every sweep, and the first live run found a real deleted app (`yemeni-breeze`) that the dashboard
  had been reporting as deployed.
- ~~No divergence warning before a deploy~~ — closed in code (plan 5.2, unverified against real GitHub): the deploy is compared with the default branch (and the live commit) and the user is asked before publishing. No migration-chain validation against the database before a deploy. The migration case is
  no longer hypothetical: a developer database here already collides with the committed chain, and
  `Program.cs` calls `Migrate()` with no pre-check, so it fails partway through. DeployAI's own
  committed chain is now guarded in CI (`MigrationChainTests`), and since plan 2.9 a deployed app's
  EF Core or Prisma chain is checked from the repository tree before the build (duplicate ids, names
  or timestamps, a missing designer file or `migration.sql`; advisory except duplicate EF migration ids or class names, which stop the deploy before it builds with a "Deploy anyway" override (4.33); Coolify non-compose only).
  Order against what the database already applied, duplicate tables, and a database from another
  lineage are not checked.
- The first deploy of a new compose app is called `live` while its address answers the proxy's 503: the
  containers are labelled before the domain exists, and a second deploy is what routes (DeployAt itself,
  2026-12-17). Nothing deploys again or checks the address before saying live.
- An app whose every deploy has failed for weeks still reports healthy — it is serving a container
  built before the repo stopped compiling (`yemeni-breeze`, observed 2026-09-22). "Is it serving"
  and "can what is in the repo still be deployed" are different questions; only the first is asked.
- ~~Verification is shallow for everything except object storage~~ — mostly closed; the hourly sweep now
  also asks whether the app exists and is running, what it is logging, whether its connections work,
  whether its required settings are still set, and whether its domains still resolve and serve a valid
  certificate. Every answer is recorded per check with history, and a check that changes its mind emails
  once. Deploys are still never blocked, by choice.
- The URL probes still report could-not-reach as `failed` — `ProbeCheckStatus` has no inconclusive, so a
  TLS failure and a broken app are the same answer to them. Everything above it now distinguishes the two.
- `runtime.exceptions` is Coolify-only: Railway and Vercel expose no container output, so those targets
  report skipped rather than a silent pass.
- `platform.isolation` (plan 6.8) makes a real connection attempt from a platform app's container at another
  user's running resource, once a day per app, and tells only the operator (`Platform__OperatorEmail`). Per-user
  networks (6.2) are now in, so it should pass; none of its Coolify calls is verified live — the
  on-demand `execute`, execution output, or that a container answers on its bare uuid. Source and canary
  must share a server (else skipped). It runs inside the tenant's own container, so a hostile tenant can
  read the canary's name or forge a pass; an operator-owned canary per tenant network is an open product question.
- One provider error costs a whole family of checks. `DeploymentVerificationService` throws rather than
  degrading, so an unauthorized Vercel token collapsed all eight live-URL checks on two projects into a
  single `contributor.live_urls` inconclusive row. Isolated and recorded, but far coarser than it needs
  to be.
- Settings and the hourly required-settings check disagree on what an app needs (the Next.js test app,
  2026-12-15): Settings asks for five `S3_*`/`SESSION_SECRET` keys, the check fails only on `S3_REGION`,
  which the code reads with a fallback. Settings' list also has no Generate button for a secret.
- A deploy job Hangfire requeues after an API restart "succeeds" without running, leaving the deployment
  `in_progress` and blocking that app's deploys for the three-hour stale window; the run gate has no heartbeat.
- Emails reach almost nobody: sign-in asks GitHub for `repo` only, so a user's address is known only when it is
  public on their profile, and `docker-compose.coolify.yml` passes no `Email__*`. Notifications says so (2026-12-18).
- Nothing requires a change to arrive with tests; CI runs the suite but doesn't gate on coverage.

### Database provisioning — [docs/gaps/database-provisioning.md](docs/gaps/database-provisioning.md)
- ~~DeployAI can't create a Coolify project~~ — closed in `7b23dff`; `CreateCoolifyProjectAsync` POSTs `projects`, and the wizard names a new one. This line outlived the fix.
- Outside .NET, migrations run automatically only where release command detection settled — Prisma,
  Django, Alembic, Laravel's artisan, Rails — and only on a Coolify Nixpacks app (plans 2.4, 2.5, 2.8,
  2.11) or a Railway server, where it goes out as the service's `preDeployCommand` every deploy (2.12);
  neither is verified live. On Coolify the wrapper keys off the build pack the config sync resolves, so a
  Defaulted-Nixpacks unit is wrapped (2.19, assumed default, owner may overturn). Compose apps and
  Dockerfile-built non-.NET apps on Coolify still meet an empty database.
- Coolify can create MySQL, MariaDB and MongoDB (plan 3.27, `EnsureDatastoreAsync`) and render.yaml datastores are read (3.29), but no wizard or settings path calls the provisioner yet, so a user cannot get one without it being wired (plan item e).
- A provisioned Coolify database is reachable from outside only after a human turns on Coolify's public access; `data-info` now answers for it (`6a67d38`), but DeployAI never turns that on.

### Persistent volumes (Coolify) — plans 3.40-3.45, [docs/14-hosting-platform-design.md](docs/14-hosting-platform-design.md)
- Volumes an app declares (compose named volumes on built services, render.yaml `disk`) are detected, recorded
  as rows (migration 21), shown in Settings and ensured on every Coolify deploy as `persistent` storages, never
  `fs_path`; removals go through consent and never delete data; a plain warning says a volume blocks
  zero-downtime and object storage is preferred. All unverified live (storages response shape, whether a
  storage made before `/deploy` is mounted). Open: Coolify volume backups, per-environment preview volumes
  (Phase 5), a volume created with no stored id then removed before the next deploy can orphan, and whether a
  declared volume needs the user's confirmation or is created automatically (product question).

### Platform mode (DeployAt's own servers) — plans 6.1-6.8, [docs/platform-operator-setup.md](docs/platform-operator-setup.md)
- A user with no Coolify of their own publishes to DeployAt's: one platform connection per user, no stored
  token, ownership recorded for every app and datastore DeployAt makes there, a Docker network per user,
  1 CPU / 1 GB per container, builds not handed other users' addresses, `<app>.deployat.com` per app, one
  DeployAt GitHub App as source, a daily isolation probe, and operator-switched dedicated servers. All of it
  unverified against a live Coolify. Open: a GitHub App source builds only its one installation's
  repositories; compose apps get no limits; apps made before 6.2/6.7 keep their old network or source
  (flagged in the deploy log, not moved); builds still run with `--network host` (Phase 7); the isolation
  probe runs inside the tenant's own container (an operator canary is the proper fix); a dedicated server
  cannot be switched off and a deleted user orphans one.

### Watch paths — plan 3.46
- A push deploys only the services whose files changed (plus what they reference) and records each skipped one
  with a reason; any push that cannot say what changed deploys everything and says why. More than 20 commits
  deploys everything (no compare-API fallback yet). Unverified live.

### Object storage — [docs/gaps/object-storage.md](docs/gaps/object-storage.md)
- The file-storage layer is still hand-written per app, though it is platform code.
- DeployAt's own servers have no object storage: a platform app that stores files has its `S3_*`
  settings asked of the user (Next.js test app, 2026-12-15).
- An app is handed account-wide storage credentials far wider than it needs.

### Uploaded projects — [docs/gaps/uploaded-projects.md](docs/gaps/uploaded-projects.md)
- A project can be uploaded as a zip or a folder instead of connected from GitHub: it is kept in DeployAt's own bucket
  (`Uploads__*`) as git objects, read everywhere as the repository `_uploads/<id>` through `UploadAwareGitHubService`,
  and fetched by Coolify from `/api/git/<secret>/<id>.git`. Run locally against Postgres and real `git`; unverified
  against a live Coolify or a real bucket. Open: Coolify only (no Vercel or Railway), the fetch address never rotates,
  no PR previews or push deploys, and deleting a user leaves the files in the bucket.

### Domains & certificates — [docs/gaps/domains-and-certificates.md](docs/gaps/domains-and-certificates.md)
- app.deployat.com serves Traefik's self-signed default certificate (found 2026-12-17); nothing flagged it,
  because the sweep checks certificates only for `Active` domain records and this domain is not one.
- ~~A user-typed domain was discarded, and every app came up on plain-HTTP sslip.io~~ — closed; an
  `https://` FQDN is now written only after DNS is proven to reach the server.
- ~~Buying a domain is not implemented~~ — closed; a domain can be bought end to end, verified
  through the UI against Porkbun's sandbox. `DomainSource.Registrar` is still set nowhere, so a
  domain DeployAI sold is indistinguishable from one the user brought.
- ~~A stored DNS connection holding no zones renders blank~~ — closed; Settings shows the reason the
  zones endpoint was already returning, and says so when it could not check.
- ~~Two DNS connections both default to the label `Default`, so the settings page offers two
  identical `Remove Default` buttons~~ — closed; they go by the company's name, and an unnamed one never shows `Default`.
- ~~The DNS approval flow has no UI~~ — closed; approval is the offered path wherever a provider
  declares `supportsApproval`, with the key form behind "enter keys instead". Round trip completed
  against the live provider: requested, approved, retrieved, validated and stored, nothing pasted.
- ~~Nothing re-checks a domain once it is live~~ — closed; the sweep re-inspects every `Active` domain's
  certificate and DNS record, warning while a certificate is inside its last 14 days.
- ~~The platform wildcard subdomain serves one server; a second needs per-app records~~ — closed for
  DeployAt's own servers (plan 6.6): each platform app gets `<slug>[-api]-<suffix>.deployat.com`, an A record
  written through the operator DNS account (`Platform__DnsProvider`, `Platform__DnsCredentials__*`) at the
  target's own server on every deploy, https only after the DNS proof, released on teardown and by the hourly
  sweep. Unverified live; which provider hosts deployat.com is an open product question. A user's own Coolify
  still has only the wildcard (`App__PlatformDomain`).
- Unverified live: whether a per-user network made through Coolify's API (plan 6.2) has Coolify's proxy
  attached. If not, every platform app deploys green and answers 502/404 through its domain; DeployAI would
  have to attach it on every deploy.
- A TLS handshake failure still reports as "redeploy the server", which cannot fix a missing cert.
- ~~Nothing configures enum-as-string~~ — closed; a global `JsonStringEnumConverter` is configured once in
  `Program.cs` and guarded by a test that asserts the converter is present rather than any one enum's
  output, so a new enum inherits it without anyone remembering an attribute.

### Operator credentials — [docs/gaps/operator-credentials.md](docs/gaps/operator-credentials.md)
- DeployAI's own provider secrets live in plaintext in a gitignored file, with no store, no validity check and no rotation path — the "nothing pasted" rule is delivered for users' credentials and not for ours.
- An OAuth *client secret* can never be re-acquired by running the OAuth flow; only a secret store fixes it, not a re-auth.
- Nothing checks at boot that `GitHub__ClientSecret` belongs to `GitHub__ClientId`. The first production
  sign-in (2026-12-17) answered a bare 500; GitHub's refusal is now reported to the user, the MCP and the
  log (`GitHubOAuthException`), but the likely wrong secret itself is unconfirmed and still set by hand.
- Options bind with no `ValidateOnStart`, so a blank or revoked secret fails at first use inside a feature rather than at boot. Closed for the platform settings only (plan 6.1): a partial `Platform__*` set fails boot naming the key.
- A read-only provider token validates green and says CONNECTED — validation only authenticates,
  it never proves the writes the credential exists to perform. Cost one failed deploy on 2026-09-22. Closed for
  the platform Coolify token only (plan 6.1 creates and deletes a project at startup); the platform DNS credential
  (6.6) is checked for presence, not writes.
- DeployAt's GitHub App (platform source, plan 6.7) is registered in Coolify by hand and its uuid
  copied into `Platform__GithubAppUuid` ([platform-operator-setup.md](docs/platform-operator-setup.md));
  and Coolify builds through one installation per source, so a user installing the app on their own
  account is not yet enough — per-installation sources via `POST /github-apps` are not built. Apps made
  on the platform before 6.7 keep their old source (Coolify's PATCH has no source field); each deploy
  log names it, nothing moves it.

### Hosting parity — [docs/14-hosting-platform-design.md](docs/14-hosting-platform-design.md) (plan), [docs/13-hosting-parity-plan.md](docs/13-hosting-parity-plan.md) (overview)
- ~~The server Dockerfile provisioner overwrites a user's own Dockerfile on every Coolify deploy~~ —
  closed (plan 0.1); every generated Dockerfile starts with `GeneratedDockerfile.Marker`, and an
  unmarked one that is not the old generators' output is kept, built from, and named in the deploy log.
- ~~A server built from the user's own Dockerfile never had its `EXPOSE` port pushed to Coolify on
  deploy, and the port reader ignored an `EXPOSE` inherited from an earlier stage~~ — closed (plan
  1.12, 1.15); every Coolify server deploy reads the scan's Dockerfile at the pinned commit and routes
  to its `EXPOSE`, inherited through `FROM <stage>`. Unverified against a live Coolify.
- ~~An app created on Coolify's static build pack keeps `is_static=true` after moving to a Dockerfile,
  so Coolify wraps the image in nginx over `publish_directory` on port 80~~ — closed (plan 1.22); the
  sync sends `is_static: false` whenever it resolves the dockerfile build pack. Unverified against a
  live Coolify, including whether its PATCH accepts the field (`docs/research/coolify-api.md` §7.16).
- A user Dockerfile built from the unit (plan 1.22) keeps a port the target already stored over the
  Dockerfile's `EXPOSE`, so a wizard-default port can route a server that listens elsewhere to a 502
  (since plan 2.6 the deploy names that mismatch when the started app logs its own port);
  and a declined unit build (context not settled) is logged only to the server log, not the deploy log.
- ~~Coolify always built HEAD of the branch chosen at creation~~ — closed (plan 0.3); every Coolify
  deploy PATCHes `git_branch` + `git_commit_sha` just before `/deploy` and resets the commit to `HEAD`
  in a `finally`, and a restore pins the old deployment's SHA (`CommitPinReleaseJob` releases it).
  Overlapping deployments of one app are now serialised by a run gate (plan 2.2), and a restore
  skips while a deploy of the app is running (2.18), but it checks rather than claims, so a deploy
  claimed or still queued in that window can race on the pin; and
  restoring a deployment recorded before this change pins the commit the scan read, which may
  predate the Dockerfile Coolify actually built then. Unverified against a live Coolify.
- ~~"Change how this deploys" replaced a target's stored config wholesale, and a folder pick set the
  root of every target on the same provider~~ — closed; the save is merged through
  `DeployTargetConfig.MergeUpdate` (null or `""` clears a field, role never changes), the page sends
  only changed fields with the target's id, and a folder pick moves one target.
- ~~Where an app lives and what its build context still had two or three independent answers each,
  re-derived at deploy time~~ — closed (plan 1.16, 1.17, 1.22, 1.25–1.29, 1.31, 1.32, 1.34, 1.35,
  1.39, 1.41, 1.43, 1.45; `docs/research/deployat-current-detection.md` §3). Every scan and deploy
  consumer reads the one detection result at the pinned commit; with no bound unit a deploy builds on
  the target's current settings and the readers report could-not-check with the reason, and an
  unreadable repository's plan is `detection.source = "unread"`. 1.45 deleted the classifier, both
  build-profile discoveries and their rankers, the project locator, the layout resolver's
  `ResolveAsync`, the compose signals reader and the Dockerfile/csproj analysers;
  `LayoutAnswerArchitectureTests` fails CI if one comes back or a new GitHub directory listing appears
  outside its named allowlist. The Coolify Dockerfile build context is persisted
  (`buildContextDirectory`) and the config sync sends it (D9, D11). Railway's
  `DetachAllDeployTargetChanges` no longer restores job-start values (plan item 1.6), and keys
  `DeployTargetConfig` does not model (`coolifyGitBranch`, `coolifyBuildPack`) now survive every
  round-trip writer.
- Releases and rollback (plan 4.1-4.9, unverified live): every Coolify deploy records a release (stage, settings and env hashes, env snapshot, image tag, failure reason) and moves the target's current-release pointer only on success; a service can go back to a retained release from Activity (rollback depth is about the last 2 images Coolify keeps), and a push arriving during a running deploy now replaces the older pending one instead of being dropped. A crash loop or early exit after a Coolify deploy now fails the release with that reason (4.35, from `restart_count`/`restart_limit_reached`, confirmed by a second read), and a newer pipeline deploy cancels an older queued one on 4.7+ (4.32); both unverified live. A deploy identical to the live release (commit, settings and env hashes) is skipped (4.36), Restore goes through the release rollback (4.39), and a rollback reports to GitHub (4.38); all unverified live. Open: manual UI deploys are not coalesced, a manual Publish cannot force a recorded rebuild (Restart in Settings rebuilds without a release), and exit codes and OOM kills are not reported by Coolify at all (only `docker inspect` over SSH has them).
- PR previews (plans 5.4-5.8, unverified live, opt-in per project, D-O): a pull request gets a Coolify environment `pr-<n>` with copies of the apps at `pr-<n>-<app>.<server-ip>.sslip.io`, production's non-secret settings with references answered against the preview's hosts, and no production secrets; it is torn down when the PR closes or after 7 idle days, and counted gone only when Coolify lists nothing left. Each preview gets its own empty database of the engines production uses (5.5), never production's data; a preview whose Coolify project was deleted is marked removed after three runs in a row (D-P). Open: object storage is not created for previews, and a preview Redis is named by app and PR number only, so two projects sharing both on one Coolify could share it.
- Coolify health checks are now set every deploy for non-compose apps on a Dockerfile DeployAt
  generated (.NET with the generated `/api/v1/health`, SSR/static sites on `/`), on a Nixpacks app
  whose repository declares a health path or whose user set one (curl added to `NIXPACKS_APT_PKGS`
  every deploy), and on a user's own Dockerfile only for a path the user set (plan 2.7, unverified
  against a live Coolify). A user's own Dockerfile with no user-set path is gated by its own
  `HEALTHCHECK` when its final stage declares one — Coolify's check is sent off so Coolify waits on
  Docker's — and the deploy log says which of declared, `HEALTHCHECK NONE`, none, or unreadable it
  found (plan 2.17, unverified against a live Coolify). Still off — and the deploy log says why — for
  compose, Coolify's static build pack, and any other app with no declared or user-set path.
- A generated Dockerfile left behind when its build context moves is now deleted in the commit that
  moves it (plan 2.15), but only where the old place was recorded; a move made before 2.15 left an
  orphan nothing will find. Unverified against real GitHub.
- Coolify creates a preview twin of every env var. Reads now return production rows only and the
  duplicate repair groups by key and `is_preview`, so twins are no longer deleted (the old repair
  could delete the production row); confirming twins are the whole duplicate cause needs a live app.
- ~~The split-origin template writes `railway.toml`, which Railway stops reading on 2027-01-01~~ —
  closed; the Dockerfile path and restart policy go on the service instance through
  `serviceInstanceUpdate` on every deploy, and the path rules refuse `railway.toml`/`railway.json`.
- A worker on a Dockerfile build is now deployed from its own Dockerfile stage (plans 3.31-3.35: stages written into the generated server Dockerfile, a PR for a user's own Dockerfile, `dockerfile_target_build` on Coolify 4.6+), and MySQL, MariaDB and MongoDB are requested from the wizard or Settings and ensured every deploy (3.36-3.39); all unverified on a live Coolify. Open: the create path writes no worker stages until the next deploy, a worker waiting on its stage PR is now "waiting for you" with the PR link and no longer makes the deployment `partial` (4.30), and crons get no stage (Coolify runs them in the owning app's container).
- No standalone workers, cron jobs, MySQL/Mongo, or migrations for
  non-.NET stacks outside Coolify Nixpacks builds and Railway servers (plans 2.5, 2.12); Elixir (Phoenix, since 2.20), Deno (since 2.23) and Bun servers (since 2.25) are detected, all unverified live (Python, Go and Rust are, since plan
  1.37/1.40; PHP — Laravel, Symfony, plain — since 2.8; Ruby — Rails and Rack — since 2.11; Java — single-module
  Spring Boot on Maven or Gradle — since 2.13, all three unverified on a live Coolify Nixpacks build; and an
  undetectable server is now a `deploy` question, 1.43). A multi-module Maven or Gradle Spring Boot module is now built from the
  root (plan 2.27, `-pl … -am` / `:x:bootJar`, unverified live); a module outside the aggregator's directory stays undecided. Spring
  Boot reads `SERVER_PORT`, not `PORT`, and Coolify refuses the `-Dserver.port=$PORT` start, so a Spring server
  routes to 8080 and relies on Nixpacks' own start. Every detector
  defaults its Nixpacks builder, and `CoolifyUnitBuild.From` acts only on a Detected or user-set builder, so a
  detected release command (Rails, Laravel, Prisma, Django) does not yet reach 2.5's wrapper on Coolify.
  Doc 13's §3.2 matrix tracks each.

### MCP server & monitoring — [docs/gaps/mcp-and-monitoring.md](docs/gaps/mcp-and-monitoring.md)
- The MCP's signed-in tools answered from a real account (2026-12-17, publishing DeployAt); the operator tools
  have not. `mcp_auth` never shows its login link when the browser fails to open, a finished sign-in needs an
  MCP restart, and there is no DNS-zones tool.
- ~~The MCP could not create, configure or delete a project, so a test through it stalled~~ — closed and run
  live 2026-12-17 (`create_coolify_app`, `create_project`, `set_settings`, `delete_project`). A setting still
  cannot be removed (no per-key delete in the API), and `set_settings` takes secrets only as values it generates.
- On Coolify a "provider project" is an existing *application*: `list_provider_projects` lists apps and
  `from-plan` binds one, so binding a running app hands it to the new project's teardown. The tools say so; the API's naming does not.
- Creating a project provisions every database the repo is detected to need; `includePostgres: false` is not an
  opt-out (a real Postgres was made on Coolify in the live run). The server's config stores the Coolify project
  uuid under `railwayProjectId`, and the environment list shows `POSTGRES_URL` unmasked.
- `/api/health/db` answers anyone, with every migration name and a row count for every table (users,
  provider credentials, refresh tokens…); the names and counts belong behind the operator gate.
- `/api/health/providers` checks only Vercel: Railway is hard-coded `unknown`, Coolify `self-hosted`, so
  nothing says whether DeployAt's own Coolify is answering.
- `launchSettings.json` and this file say the API runs on `:5000`; the client proxy and `.mcp.json` use `:5080`.

### Process — [docs/gaps/process.md](docs/gaps/process.md)
- ~~Generated commit messages were generic~~ — closed; the real cause was silently-failing no-op detection.
- `README.md` and `docs/00-README.md` describe a Vercel+Railway product still in "planning phase"; nothing keeps them honest as the code moves.
- Regenerating setup opens a new PR and leaves every earlier setup PR open beside it; nothing in DeployAt closes them.

### Repository scanning — [docs/12-repository-scanning.md](docs/12-repository-scanning.md)
- "Which app is this deploy file for?" cannot be answered: it is asked as a `startCommand` of a folder that is no app, so a picked folder is refused and the question comes back. A root Railway file whose Dockerfile path settles the app — from the root, from the one folder Railway's service root must be, or as the Dockerfile that already builds one app — no longer asks it, nor a root render.yaml whose start command changes into one app.
- ~~Ranking which sibling directory is the server was a separate answer from the shared resolver~~ —
  closed in plan 1.45: the ranking and the resolver are both deleted, detection answers every role,
  and `LayoutAnswerArchitectureTests` holds it at zero — see the doc's "What did not move".
