# Provisioning and environment variables

**Status:** partially closed; the preview-twin misread is fixed in code and awaits live confirmation.

## Duplicate repair only ran on the database-linking path — closed

The write race is fixed — `CoolifyProvider.UpsertEnvVarAsync` goes through Coolify's
`PATCH /envs/bulk`, which resolves by key server-side, instead of the old non-atomic
list-then-create. Repair exists too: `ReconcileDuplicateEnvVarsAsync` deletes every record after
the first for a key, which is the only safe rule because Coolify's bulk handler resolves with
`->where('key', $key)->first()` and so writes to the first record and leaves later ones stale.

It was at first wired only into `LinkDatabaseVariablesAsync`, so an application that never got a
database link was never repaired. `511db92` ("Repair duplicate env-var records on every deploy,
not just when linking a database", 2026-07-30) moved the call into `DeploymentOrchestrator.RunAsync`,
where it runs for every target before every deploy. The observation that motivated it — one app
with 32 records for 16 keys, two `DATABASE_URL`s pointing at *different* Postgres instances, one of
which no longer existed — stands as the reason the rule is "keep the first".

This entry advertised the gap as open for seven weeks after that commit (found 2026-09-21 while
inventorying the Coolify instance). Second time in a day a gaps entry had outlived its gap; see
`verification-and-config-checks.md` for the first, and the same note about nothing detecting it.

## Callers upserted one key at a time — closed (plan 3.4)

`IProviderManagement.UpsertEnvVarsAsync` is now the seam's batched write, and both looping callers
use it: one request per service per deploy instead of one per key.

- **Coolify** sends exactly one `PATCH applications/{uuid}/envs/bulk` with every entry, each
  stating `is_preview` (false unless the request targets preview), `is_literal`, `is_multiline`,
  `is_shown_once` and, for build-time, `is_buildtime`. A key repeated in one batch is refused with
  an `ArgumentException` before any request — Coolify resolves bulk entries by key, so two entries
  for one key leave the winner to server iteration order. Results are matched per request within
  the `is_preview` scope written, as the single-key upsert does.
- **Railway** sends one `variableCollectionUpsert` (`replace: false`, `skipDeploys: true`).
  Strawberry Shake ignores `.graphqlrc.json`'s `scalars` map and generated `EnvironmentVariables`
  as a plain string, which would have gone out as a JSON *string*; `RailwayEnvironmentVariablesSerializer`
  formats it as the object Railway expects.
- **Vercel** has no collection write; the interface default loops the single-key upsert.

Callers: `CoolifyProvider.LinkDatabaseVariablesAsync` reads every database, then writes every link
(plus `DATABASE_URL`'s `POSTGRES_URL` twin, last one wins on a repeated key, as the loop did) in one
batch before the duplicate repair. `FrontendEnvironmentWiringService` makes one batch per service
for the Coolify API base (after deleting stale runtime-only records), the Coolify and Railway server
assignments and the Vercel API keys. Tests: `CoolifyEnvBatchTests`, `RailwayEnvBatchTests`,
`FrontendEnvironmentWiringBatchTests`, `CoolifyProviderDatabaseTests`.

Because every database is read before the one write, a read that *throws* on a later link now
writes no link at all, where the loop had already written the earlier ones (a non-2xx read is
still skipped per link). Pinned by `LinkDatabaseVariablesAsync_ReadThatThrowsOnALaterLink_WritesNothing`.

**Still looping one key at a time** (outside 3.4's two callers): `ObjectStorageProvisioningService`
(storage env wiring), `ProjectEnvironmentController` (managed environment save), and two loops in
`DeploymentOrchestrator`. Each should move to `UpsertEnvVarsAsync`.

**Not verified live:** Coolify's bulk endpoint with ~20 keys in one call, and Railway accepting
the collection upsert with `skipDeploys` (and the object-shaped `variables`).

## A brand-new application is born with duplicate variables

The repair described above works. What it also does is hide the thing that makes it necessary.

On 2026-09-22 a compose application was created from scratch by the wizard — project created,
application created, environment values collected, first deploy triggered — and the very first
line of its deploy log read:

> Removed 14 duplicate environment variable record(s) on this app. Duplicates make the value an
> app reads differ from the one shown.

Fourteen duplicates on an application that had existed for under a minute and had never been
deployed. Every variable had been written twice. `PATCH /envs/bulk` resolves by key, so two
sequential writes of the same set cannot produce this; either two writers race, or one of them
is not going through the bulk path. The wizard's env step and the pre-deploy wiring
(`FrontendEnvironmentWiringService`) both write the same keys, and the per-key looping recorded
above is the window that makes interleaving possible.

Nobody noticed for as long as this has been happening because the reconciler cleans it up and
reports a tidy number. A repair that runs on every deploy is exactly the thing that lets a
duplicate-producing write path stay invisible — the log line reads like maintenance rather than
like a defect report.

**The reflected fix is one write path, not a better repair:** find the second writer, batch both
callers through `UpsertEnvVarsAsync`, and treat a non-zero reconcile count on a
*newly created* application as an error rather than a statistic.

**Probable cause found since: Coolify's preview twins, which DeployAI read as duplicates.** See
the next section. If that is the whole explanation, there was no second writer — the reconciler
was deleting rows that were never duplicates. Until a live app confirms it, the second-writer
theory above stays open.

## Coolify's preview twins were read as duplicates — fixed in code, live confirmation pending

Coolify creates an `is_preview=true` copy of every production variable on an application, with
the same key and value (`EnvironmentVariable::created`, `app/Models/EnvironmentVariable.php:152`;
`docs/research/coolify-api.md` §2.4 and §7.7). `GET /applications/{uuid}/envs` returns both rows.
DeployAI wrote `is_preview` correctly but read it nowhere, so on the read side:

- `ReconcileDuplicateEnvVarsAsync` grouped by key alone, counted every twin as a duplicate and
  deleted it — on every deploy, since the reconciler runs on every deploy. When the twin came back
  ahead of its production row it kept the twin and **deleted the production variable**. Which
  order Coolify returns is not something DeployAI controls, so which of the two it destroyed was
  never decided by DeployAI either.
- `ListEnvVarsAsync` returned both rows, so every key appeared twice; a caller picking the first
  match by name (the environment screen's delete, the build-time promotion in
  `FrontendEnvironmentWiringService`) could read or delete the preview row and leave the production
  one in place. A key present only as a preview row also counted as "set" for the
  required-configuration check.
- `UpsertEnvVarAsync` returned the uuid of the first row in Coolify's response with that key,
  which could be the twin.

Now: `ListEnvVarsAsync` returns production rows only (the `IProviderManagement` contract says so);
reconciliation groups by `(key, is_preview)`, so a twin is never deleted for existing and a real
duplicate is still removed within its own scope, matching Coolify's bulk upsert, which scopes its
lookup to `is_preview`; the upsert returns the row in the scope it wrote. Covered against
recorded-shape payloads in `CoolifyEnvPreviewTwinTests` and, through the environment endpoint,
`EnvironmentDeleteKeepsPreviewTwinTests` — all seven seen failing on the old read path first.

**Still unconfirmed against a live app.** The 2026-09-22 log line reported 14 records removed. Under
the old key-only grouping that means 14 rows beyond one per key — 14 keys with twins, if twins are
the only cause, not 7 as first guessed. To confirm: list a real application's envs and count, per
key, production rows and `is_preview` rows. One of each everywhere confirms the twins and closes
the "born with duplicates" entry above; more than one production row for a key means a second
writer also exists. Also still unchecked live: whether deleting a production row through the API
removes its twin, and whether the old reconciler already destroyed production rows on any app
(look for a key that exists only as a preview row).

## The managed environment store was project-wide — closed

`ProjectEnvironmentStore` now keys by target as well as name, so a website and a server that
both carry `API_URL` no longer share one record — saving on one used to overwrite the other's
value and deleting from one erased both. The old flat blob still reads: those entries land in
a bucket belonging to no app, are still exported, and move to a real target the first time one
is saved or deleted there, so an existing project converges without a migration that would
have to guess.

**What remains** is upstream of the store: a project whose only deployable target is a website
has nowhere else for a server secret to go, which is how four `MIRQAB_*` secrets ended up on a
frontend and were then baked into its image as build args by Coolify's Nixpacks builder. The
store no longer confuses them; nothing yet warns that a secret is on the wrong kind of app.

## Coolify settings come from references — plan 3.9 (unverified live)

On every Coolify deploy of a website or server the app model has given a service (and that is not a
compose app), `ServiceEnvironmentWriter` builds the app's spec from what each service was seen to read
(`AppSpecBuilder`, 3.7: the env scan read through the bound unit at the pinned commit, exactly as
`RequiredConfigurationCheck` reads it), reads what Coolify has now for every application and database
(`IProviderAppReconciler.ReadLiveStateAsync`, 3.8, one read per Coolify connection), resolves the
references (3.6) and writes **only the deploying service**: build-time keys whose existing record is
runtime-only are deleted first, then one `UpsertEnvVarsAsync` (3.4) with every resolved key, production
scope. The built bindings are stored on `Service.EnvBindingsJson`; Coolify placement uuids are stored on
the target when they change. The deploy log names each key and where it came from ("NEXT_PUBLIC_API_URL
<- api's public address (build-time); ConnectionStrings__Default <- postgres (secret, value hidden)"),
every key left out with its reason — "has not been created yet" and "could not look" worded apart — the
builder's notes ("no CORS setting found"), and the first 12 characters of the settings hash.

When it writes, the two guessed writes it replaces are skipped for that target: the provisioning link's
six connection keys (`EnsureFromRepoAsync(linkVariables: false)`; the database is still ensured and
recorded) and the wiring's CORS/URL list and API base (`skipCoolifyEnvWrites`). A connection string now
reaches `ConnectionStrings__*` in Npgsql's keyword form. If the write fails — Coolify unreachable, the
user's stored settings unreadable — the deploy log says "Could not set settings from references
(<reason>); used the previous wiring" and both legacy writes run as before.

**Still open:** a key DeployAt bound before and no longer binds is left on the app and listed (deleting
needs consent). The post-website-deploy re-sync (`WireServerTargetAfterWebsiteDeployAsync`) now skips the
guessed server list on a paired server the writer owns; a server whose own reference write failed this
deploy got the legacy list before its build, but is not re-written after the website's. An app with any
part off Coolify (a Vercel website beside a Coolify server) keeps the previous wiring whole. Compose apps,
Railway and Vercel keep the previous wiring. Not verified against a live Coolify: one bulk call per
service, the server's detected CORS key holding the site's origins, the website bundle carrying the API
URL, and a .NET app connecting with the keyword connection string.

## CORS wiring is a guess, and nothing checks whether the guess was right

Narrowed by plan 3.9 (above): on Coolify, a service the app model knows gets the CORS key it was seen to
read. What follows still holds for Railway and Vercel, for Coolify compose apps and targets with no
service yet, and for the fallback when a server's configuration could not be read (the builder then binds
the usual names, and says so).

`ResolveServerCorsEnvKeys` writes a fixed list of key names per framework. It now includes
ASP.NET's own `Cors__Origins__0` / `Cors__AllowedOrigins__0` alongside DeployAI's `App__*`
convention, but it is still a list of names hoped to match. An app reading any other key gets
its origins written nowhere it looks, keeps whatever hardcoded fallback its source has, and
nothing reports it: the API logs nothing (the browser never sends the request), both deploy
targets go green, `/health` passes, and the only symptom is the frontend's own "cannot reach
the server" message.

One `OPTIONS` from the website origin to the API, checking for `Access-Control-Allow-Origin`,
would settle it in a single request at the end of a deploy — that is the fix; the key list is a
stopgap. Better still: read the key out of the repository (`GetSection("...")` in `Program.cs`)
rather than guessing names at all, which reading through the unit detection bound
(`BoundUnitLayoutSource`, `docs/12-repository-scanning.md`) now makes possible.

Observed again 2026-12-15 on a Node API (the notes test app): DeployAt said it "could not read the
server's configuration" for an Express app that reads `process.env.CORS_ORIGINS` in `src/index.js`, and
set `CORS_ORIGIN`, `CORS_ALLOWED_ORIGINS` and `ALLOWED_ORIGINS` — none of them the name the app reads. It
worked only because that app allows every origin when its own key is unset. The env scan does not read
`process.env.X` usage in JavaScript sources.

**The pattern to copy already exists**: `ObjectStorageVerifier` sends exactly that preflight
against the bucket and reports the result on every deploy. Doing the same from the website
origin to the API is the same shape of work.

## Secrets DeployAI generates exist only in DeployAI

`Jwt__SigningKey`, `Tickets__SigningKey` and the storage keys are written to the provider as
secrets, which Coolify will not return, and stored encrypted in DeployAI's own database. If
that database is lost or reset — which happened once already — the values are unrecoverable,
every issued token and ticket signature breaks, and there is no export path. Generating secrets
on a user's behalf implies keeping them recoverable.

## The Railway live-state reader omits custom domains

`RailwayProvider.ReadLiveStateAsync` (plan 3.19) builds an app's `Domains` from
`RAILWAY_PUBLIC_DOMAIN` and the `ServiceInstanceDomains` operation, which selects only
`serviceDomains`. A custom domain a user attached on Railway is therefore absent from the live
state while the app still reads as Found. Closing it means adding `customDomains` to the committed
operation (and rebuilding `DeployAI.Providers.Railway.GraphQL` against `schema.graphql`). Separately,
Railway's "service not found" error shape is assumed, not observed: a mismatch degrades to
`CouldNotRead`, never to a false `NotFound`; confirm against a live Railway project.

## An approved application removal is lost if the save after the delete fails

`AppReconcileService` (plan 3.23) sends `DeleteApplication` only for an orphan whose
`RemovalProposal` is approved, then records the row applied and removes the orphan's `DeployTarget`
and `Service` in a later save. If Coolify deletes the application but that save fails, the next
deploy plans no `DeleteApplication` because the application now reads `NotFound`; the empty sync
withdraws the approval, and the dead target is kept and redeployed. The user approved a removal that
happened and then watches it reappear in the project. Closing it means treating an approved row
whose application is `NotFound` as applied (clean up the target and service) instead of
withdrawing it. Unverified against a live Coolify.
