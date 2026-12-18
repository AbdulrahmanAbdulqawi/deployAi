# Verification and configuration checks

**Status:** the required-configuration check and `RuntimeExceptionCheck` are real, working
capabilities — but every one of them is advisory. Nothing here yet stops a deploy from
proceeding into a known-bad state; each only makes the bad state visible in the log.

## The wizard showed nothing for an inconclusive env scan — closed

`env-schema` finds config wherever the app actually lives, flags `inconclusive` for both "read no
sources" and "could not list the repository", and returns `projectDirectory` / `searchedIn` so a
wrong answer is recognisable.

**The wizard now uses all of it** (`e9b5708`, "Stop the wizard telling you an unreadable app needs
no settings"). An inconclusive scan renders its own branch — *"We couldn't read this app's
configuration. That's not the same as it needing none"* — followed by the `Looked in:` list, while
a scan that genuinely read the repository and found nothing keeps the reassurance *"No settings
detected — your app should run as-is."* The two answers no longer share a rendering, which was the
last piece of the `Jwt configuration missing` crash-loop.

**What this entry got wrong, and why it is worth recording.** The paragraph above said "the wizard
ignores all of it" for seven weeks after the wizard stopped ignoring it. The fix landed on
2026-07-30; the gap it closed was still being advertised as open on 2026-09-21, alongside the
sentence "it is now a UI change rather than a detection problem" — an instruction to go build
something that already existed. Nothing detects a gaps entry that has outlived its gap, which is
the same shape as the stale-README problem in `process.md`: documentation whose accuracy nothing
depends on drifts until someone is misled by it.

**Now covered.** The doc's other complaint — that the screen had never been exercised — was true,
and `client/src/app/project/project-wizard.component.spec.ts` closes it: four specs pinning the two
empty answers apart, including the scan's error path. They were written against working code, so
they were verified by mutation rather than by being seen red first — disabling the branch makes the
screen tell an unreadable repository that it "should run as-is" again, and two of the four fail on
exactly that string.

## The required-configuration check warns; it does not stop a deploy

`RequiredConfigurationCheck` compares what the deployed ref declares it needs against what the
target actually has, and names the difference in the deploy log before the app starts. It also
names whole sections that only `appsettings.Development.json` declares and the app has nothing
from — added after finding that on one app, `Jwt`, `Tickets` and `Bootstrap` appear *only* in
that file, so the check built for a `Jwt configuration missing` crash-loop was blind to `Jwt` on
the very repository that crash-looped.

It is deliberately advisory: "required" means a key the app declares with no value of its own,
which is a strong signal and not proof, since a value can arrive from somewhere DeployAI cannot
see. Two things remain — it reads only the server target (a website with required config is
unchecked), and nobody has to act on the warning, so a deploy can still proceed into a known
crash-loop.

## Nothing reports a setting the app has that no code reads

The mirror of the check above. One app carried `Jwt__Key` and `Jwt__Secret` on its API;
`JwtOptions` binds only `Issuer`, `Audience`, `SigningKey` and `AccessTokenMinutes`, so both are
dead weight that reads as configured. The obvious rule — "flag any key the repository never
declares" — was tried and discarded: on this app it produces zero true positives and flags
DeployAI's own `ConnectionStrings__Default` conventions, and noise is what teaches people to skip
the line that matters. A sound version needs to read the options classes, not the settings files.

## Project status is never revalidated against the provider

A project whose Coolify applications have been deleted still shows as deployed and healthy, with
links to domains that return 404. The status and URLs come from the last deployment record and
are never rechecked, so the dashboard can advertise a dead app indefinitely.

## No divergence warning — closed in code (plan 5.2, 2026-12-11)

Since plan 5.2 (`e403388`) every deploy compares the branch with the repository's default branch through GitHub's compare API, and on the default branch with the commit that is live; Publish asks "Publish anyway?" with the ahead/behind sentence and the deploy log opens with it. A comparison that fails says so with the reason. Unverified against real GitHub. The original narrative follows.

DeployAI deploys whatever ref it is pointed at without reporting how that ref relates to the
user's other branches. See the standing rule "Detect divergence before deploying" in `CLAUDE.md`
— this is that rule, unimplemented.

## No migration-chain validation

Nothing checks for colliding or misordered migrations before a deploy. See the standing rule
"Validate the migration chain before deploying, not during" in `CLAUDE.md` — same relationship.

**It has already happened here, on a developer machine** (2026-09-22). The Postgres on the
default port held a DeployAI database last migrated on 2026-07-09, with eight migrations pending
and a `projects.AutoDeployEnabled` column that `20260723212702_AddCredentialKind` then tries to
add again: `42701: column "AutoDeployEnabled" of relation "projects" already exists`. A
branch-local migration created that column before `main` folded it into a different one, so the
committed chain applies to that database and to no other.

Two things follow, both inside this gap. `Program.cs` calls `Migrate()` at startup with no
pre-check, so the API dies mid-chain — after `AddCredentialKind` has already altered a table —
leaving the database in a state no migration describes. And nothing tells the developer that the
database they are pointed at belongs to a different lineage; the only symptom is a Npgsql
exception in a stack trace. A chain validated before the first `ALTER` would have said so in one
line and changed nothing.

Not repaired: it holds real local data, and reconciling it is a schema decision, not a cleanup.

**Partly closed for DeployAI's own chain** (plan item 1.3, `2857259`). `src/DeployAI.Tests/Data/MigrationChainTests.cs`
fails CI when migration ids are malformed, duplicated or out of order, when a `Migration` class is
not discovered, when two migrations create the same table, when the committed snapshot differs from
the model, or when the newest migration's target model is not the snapshot. It reads the committed
chain only: it does not look at a database, so the diverged developer database above still fails at
`Migrate()`, and no app DeployAI deploys has its chain checked before a deploy. Known limit: the
duplicate-table check ignores drops and renames.

**Narrowed for deployed apps' EF Core and Prisma chains** (plan 2.9, `76c82e1`). `MigrationChainCheck`
reads the repository tree before the build and the deploy log gets a `Migration check:` line for two
EF migrations with one id or one name, a migration without its `.Designer.cs`, two model snapshots
in one folder, two Prisma migrations with one timestamp, or one without `migration.sql`; a region the
listing could not see is a could-not-check line, never a clean chain. Advisory only — whether it
should block is an owner decision — and reached only on Coolify non-compose targets. Not checked:
order against what the target database already applied (needs Phase 4 release records), two
migrations creating the same table (needs file contents), and a database from another lineage.

## Verification is shallow for everything except storage

A deployment probing `/health` successfully can still have a fully broken API surface. See
`DeploymentVerificationService.cs` / `DeploymentEndpointProbes.cs`. Object storage is the
exception and the template: it does a signed write-read-delete and a real browser preflight on
every deploy, and reports whether it passed, failed, or could not run. Databases, the API's
routes and CORS deserve the same treatment.

**The app's own output is now read on every deploy** (`RuntimeExceptionCheck`), which closes the
general case rather than one route: an application that is failing says so, in its own words,
whatever language it is written in. It found a confirmed instance on a second app — the endpoint
its landing page calls on every visit, 500ing on every request for the life of the deployment
while `/health` returned 200 and both targets went green. Route probing could not have: the
app's OpenAPI document sits behind the same fallback auth policy as everything else (`401`), so
there is nothing to enumerate from outside.

**It is scanned before the build as well as after, and the "before" is the half that matters
most:** the outgoing container has served real traffic, so its log holds the failures only real
usage produces. A route that 500s for every visitor logs nothing until a visitor arrives, so an
after-only check catches crashes at startup and misses everything request-shaped. See
`docs/gaps/runtime-diagnostics.md` for the limits of this same check against a compose app with
more than one container.

**What remains**: nothing acts on the finding — a deploy proceeds, and an app that logged a
thousand errors an hour deploys as quietly as one that logged none.

**And an app can be reported healthy while every deploy it has attempted for weeks has failed.**
Observed 2026-09-22 on `yemeni-breeze`: Coolify shows the application *Running*, the fleet sweep
agrees, and the site serves. Its deployment list tells a different story — 22 deployments, the
most recent successful one predating 2026-07-31, and every attempt since then failed, including
two on the same commit DeployAI tried today. The container that is running is an artifact built
before the repository stopped compiling; `main` has been unbuildable for about seven weeks.

Nothing DeployAI checks is wrong, and that is the problem: *is it serving* and *can what is in
the repository still be built and deployed* are different questions, and only the first is ever
asked. An app in this state looks healthier than one mid-deploy. The signal already exists — the
provider returns the deployment history, and the last-successful-deploy commit can be compared
with the branch head — so this is a check that does not exist rather than data that is missing.
It is the same argument as the divergence warning below, arrived at from the other end: there,
what is deployed is behind what you have; here, what is deployed is the only thing that *can* be
deployed, and nobody has said so.

## Platform isolation is asserted, unverified live (plan 6.8, 2026-12-11)

On DeployAt's shared Coolify every tenant's app sits on Coolify's default `coolify` network until
per-user destinations (6.2) exist, and even then the separation rests on Docker's bridge isolation:
the research found no Coolify firewall rules (docs/research/coolify-api.md §5, open question 3). No
API answers "are these two apart", so the sweep now asks with a connection attempt.

`PlatformIsolationCheck` picks a running database or app of another user from
`platform_applications`, and runs a short-lived scheduled task in this user's app that tries a TCP
connection to it — plus the same attempt at `coolify-proxy`, which every destination network
contains, as a positive control. Connected is `failed`; not resolved or not reached is `passed` only
when the control connected; everything that kept the attempt from meaning something is
`inconclusive` with the reason, scrubbed of the other resource's name. The finding goes to
`Platform__OperatorEmail` and never to the user, with the detail carried in a field nothing persists.
Each app is probed in one fixed hour per day.

What is not known until a live run:
- whether `POST …/scheduled-tasks/{uuid}/execute` exists on the operator's Coolify (4.3+), whether an
  execution's `message` carries the command's stdout, and what status words a finished run reports;
- whether Coolify's `use_shell` wrapping leaves the command intact (it is written with no single quotes
  for that reason);
- whether an application answers on its bare uuid (Coolify may name it `uuid-<timestamp>`; databases do
  answer on the uuid per `StartPostgresql`), and whether `coolify-proxy` resolves from a per-user network.

Known limits: the attempt is by name, so two networks that DNS keeps apart but IP does not would
pass; a canary that resolves but refuses counts as passed; the probe writes and deletes a task in the
user's own app. A task left by a failed delete is removed by the next probe, and on a server app also
by the next deploy's cron sync (it owns the `deployat-` prefix) — which would then log "Removed cron
job 'isolation-probe'" to the user, a wording nobody has tailored for this case.

Since the review of 6.8 (2026-12-11) the source and the canary must be on the same Coolify server: the
source's recorded `DeployTarget.CoolifyServerUuid`, and the canary's `destination.server.uuid` from
Coolify (unverified nesting; absent means not used). A resource recorded as another server's deploy
target is never read. No same-server canary — every app on a dedicated server (6.5), or Coolify not
naming the canary's server — is `skipped` with the reason, not a pass. A source with no recorded server
is `inconclusive`. A throw in the contributor is recorded as `contributor.isolation`, which is now
operator-only like `platform.isolation`. A project with no platform app keeps its `skipped` row, the
convention `runtime.exceptions` follows.

**Trust model — a recorded product question, not built.** The probe runs inside the tenant's own
container. A hostile tenant can read the canary's name from the task command (another tenant's
resource uuid) and can print the marker line to forge a pass. The check catches accidental breakage of
the separation, not a tenant lying about it. The proper fix is an operator-owned canary container on
each tenant's network, probed from somewhere no tenant controls; whether to build that is open.

## What the Next.js test app run found (2026-12-15)

A server-rendered Next.js app with no separate server (Prisma, Redis, S3 uploads, a build-time and a
secret setting), deployed to DeployAt's own Coolify and taken through four scenarios: push v2,
broken build and roll back, change a setting and republish, crash at runtime. All four behaved.
Fixed along the way, each with a test seen red first: the website owns the app's databases,
settings and migrations when there is no server; a deploy Coolify rolled back for an unhealthy
container is no longer called live; a rollback for a missing setting says "Needs settings";
Prisma migrations run in the generated Dockerfile's start command; `NEXT_RUNTIME` is no longer
asked of the user; Next.js's `⨯ Error:` lines (and Node's bare `Error:`) are caught as runtime
failures; and the live-URL checks no longer look up a Coolify website on Vercel. That last one sent
the Coolify token to Vercel's API on every check of any non-Vercel website with a credential.

Still open from the same run:

- **Two answers to "what settings does this app need".** Settings asks for `S3_ACCESS_KEY`,
  `S3_SECRET_KEY`, `S3_BUCKET`, `S3_ENDPOINT` and `SESSION_SECRET`; the hourly required-settings
  check instead fails on `S3_REGION`, which the code reads with a fallback (`|| "eu-central"`), and
  stays silent about the others. The settings scan and the required-configuration check read the
  code separately and disagree.
- **The Settings list has no Generate button for a secret.** The wizard has one; a user asked where
  to get a `SESSION_SECRET` from.
- **A requeued deploy job never finishes.** After the API was killed mid-deploy, Hangfire requeued the
  job, `WaitForRunGateAsync` could not claim the gate the dead run still held, and the job "succeeded"
  in 0.1 s leaving the deployment `in_progress`. It blocked every deploy of that app until the
  three-hour stale window, and was cleared here by hand in the database. The gate needs a heartbeat.
- **A false success moved the current-release pointer.** Before the rolled-back-container fix, a
  deploy Coolify never made live was recorded as the current release (58d7e4b); the pointer was not
  corrected afterwards.
- **"SPA shell" is the label for a server-rendered site's homepage check** — it passes, but the name
  describes a different kind of app.
- **A website workspace member gets no migration.** The release command reaches a website unit's
  generated Dockerfile only when the site is its own package, not a member of a workspace.

## What publishing DeployAt itself found (2026-12-17)

DeployAt's own repository (Angular client, .NET API built from `src/`, Postgres) taken through its own
wizard onto a Coolify server as one compose app, with the MCP server used to watch it. Fixed along the
way, each with a test seen red first: a root `railway.toml` naming `src/Dockerfile` asked which of three
apps it was for, though detection already built the API from that Dockerfile (`f4a27ce`, pipeline 20);
and the wizard prefilled `Anthropic__ApiKey` and three OAuth client secrets with random strings, which
only the issuing service can supply (`d6bdc4f`).

Still open from the same run:

- **The first deploy of a new compose app is called live while nothing routes to it.** The deploy
  finished `success`, stage `live`, and "logged no errors of its own"; every path on its address
  answered Coolify's proxy 503, the same page an unknown hostname gets. The web service had its domain
  in Coolify, but the containers were labelled before it was assigned — the two-deploy lag in
  [compose-deployments.md](compose-deployments.md). A second, unchanged deploy made `/` and
  `/api/health` answer 200. A first compose deploy should deploy again itself, and no deploy should be
  `live` until its own address has answered.
- **The first deploy's log opens with a warning nobody can act on**: "Cannot make sure the environment
  'production' exists, because no project is known for this app yet".
- **The MCP's own folder is detected as a deployable server.** `mcp/deployai-mcp` is a stdio tool run on
  a developer's machine; the plan for this repository lists it as a Nixpacks server.
- **GitHub's default for a new OAuth app is expiring user tokens, and DeployAt cannot refresh one.** An
  OAuth app registered with GitHub's defaults would stop every background deploy eight hours after each
  sign-in. The app here was registered with expiry off; nothing in DeployAt says so or checks it.
- **Watching it needed the API directly in two places.** The MCP has no tool for a DNS connection's
  zones, and `mcp_auth`'s sign-in link goes only to the MCP's stderr when the browser does not open —
  the link had to be printed by a script. A finished sign-in is also not picked up until the MCP is
  reconnected (see [mcp-and-monitoring.md](mcp-and-monitoring.md)).

## Nothing requires a change to arrive with tests

CI runs the suite but does not fail a PR that adds behaviour without covering it, so the testing
rule in `CLAUDE.md`'s Standing Rules rests on discipline alone.

## Closed: the fleet sweep (2026-08-17)

Verification used to be computed and thrown away. The hourly `ProjectHealthMonitorJob` ran the eight
URL checks, reduced them to a pass count on `Project.HealthJson`, and discarded the detail — so the
only question anyone actually asks, *"was this working yesterday?"*, had no answer anywhere.

Three tables now hold it: `project_verification_runs` (one per project per sweep),
`project_verification_check_results` (the history, indexed by project + check + time), and
`project_check_states` (the current picture and the notification ledger). `Project.HealthJson`
survives as a derived cache so the project list and health banner still render without a join.

**Two bugs were found in the old sweep and were watched failing before being fixed.** It looped with
no try/catch, so one unreachable provider abandoned every project ordered after it; and it returned
silently for any project without a `success` deployment, so the projects most likely to be broken
were the ones it never looked at. Neither recurring job had a single test, which is why both
survived. `EnvironmentDriftCheckJob` had the identical shape and moved onto the same isolated,
scope-per-project runner — fixing one and leaving the other is the mistake this repository's own
rules warn about.

**What the sweep asks now**, beyond the URL probes: whether the provider still has the application
(`provider.application_exists`), whether the connection still works (`provider.connection`), what the
app itself is logging (`runtime.exceptions`, promoted from a deploy-log line into a verdict), whether
the settings the deployed code declares are still set (`config.required`) and still hold the values
the last deploy saw (`config.drift`), and whether every `Active` domain still resolves and serves a
valid certificate (`domain.certificate`, `domain.dns`).

The configuration checks cost no GitHub calls. `RequiredConfigurationCheck` already worked out which
settings the code declares with no value of its own, and now records that in
`target_config_manifests` — including, deliberately, when the scan was inconclusive, so a blind read
cannot harden into a confident "nothing is required". The sweep compares the manifest against one
provider listing. Values are stored only as per-target HMAC fingerprints: drift needs "changed", not
"changed to what", and a monitoring table is no place for anyone's secrets.

**A fifth status carries the whole thing.** `VerificationCheckStatus.Inconclusive` is the absence rule
made into a type, and `CheckLedgerTransitions` is what keeps it honest: an inconclusive observation
never moves `LastConclusiveStatus`, never moves `StatusChangedAt`, and never touches the notification
ledger. Without that, a network blip mid-outage sends "recovered" when nothing recovered, and
announces the same outage twice when it clears.

### What the first live run found

Run against the real fleet on 2026-08-17, three projects, no seeded data:

- **`yemeni-breeze` — Failed: "The application this app deploys to no longer exists on Coolify."**
  This is the gap itself, caught on the first sweep by an application that had genuinely been deleted
  while the dashboard went on reporting the project as deployed. No deliberate breakage was needed.
- **`Mirqab` — Failed: "exists on coolify but is not running (exited:unhealthy)."** A container Coolify
  had given up restarting. Present and dead is a different answer from absent, and both are failures.
- **Both then reported `runtime.exceptions` as inconclusive**, naming *"Application not found"* and
  *"Application is not running"* — not the clean-log pass that an empty finding list would otherwise
  have produced. That distinction is the entire point of the type.
- **`yemenConnect` rolled up Healthy with an inconclusive named in its summary** — *"5 of 6 checks
  passed; 1 could not be checked"* — rather than the inconclusive silently counting as a pass.
- **The ledger held**: `provider.application_exists` notified once and stayed silent across the next
  two sweeps while still failing; every inconclusive row kept an empty `LastConclusiveStatus` and an
  empty `LastNotifiedStatus`; and checks blind for three consecutive runs raised nothing, because they
  had never concluded anything to go blind from.
- **Two bugs the live run exposed.** The connection check asked the *deployment* provider factory about
  a Hetzner object-storage credential — storage and DNS are deliberately not deployment providers — and
  reported the resulting nothing as "could not reach hetzner-storage", a permanent inconclusive row no
  action would ever clear. Fixed, with a test. And an unauthorized Vercel token made
  `DeploymentVerificationService` throw, collapsing all eight live-URL checks on two projects into one
  coarse `contributor.live_urls` inconclusive; the isolation worked, but the granularity is now its own
  recorded gap.

**What remains**: the sweep records, surfaces and notifies, but still never blocks a deploy — chosen
deliberately, since a false positive would lock a user out of the one action that might fix things.

- **Emails reach almost nobody** (found 2026-12-18). Publish and health emails go to `User.Email`, filled from
  `GET /user` at sign-in. GitHub returns an address there only when the person made one public on their profile, and the
  sign-in asks for the `repo` scope alone, so for most people it is null and both notification services return without
  a word. Separately, `docker-compose.coolify.yml` passes no `Email__*` settings, so production would send none anyway.
  Settings > Notifications now says which of the two it is. The fix is to ask for `user:email` at sign-in and read the
  primary verified address from `GET /user/emails`, which makes everyone approve DeployAt on GitHub once more, so it
  waits for the owner's decision.
