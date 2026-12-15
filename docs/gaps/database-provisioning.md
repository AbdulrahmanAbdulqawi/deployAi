# Database provisioning

**Status:** one closed, two open.

## ~~DeployAI cannot create a Coolify project, only deploy into an existing one~~ — closed

Closed in `7b23dff` (2026-09-21); this section and CLAUDE.md's one-liner kept saying otherwise
for eleven weeks afterwards.
`CoolifyProvider.ResolveProjectUuidAsync` (`CoolifyProvider.Management.cs`) now creates one through
`CreateCoolifyProjectAsync`, which `POST`s Coolify's `projects` endpoint (`name`; see
`docs/research/coolify-api.md` §2.9), in two cases: when the wizard names a new project
(`newCoolifyProjectName` in `project-wizard.component.ts`), and when the instance has no project at
all. A named project is reused case-insensitively before one is created, because Coolify's
`POST /projects` is not idempotent and a retried wizard step must not leave two projects with the
same name. Several existing projects and no choice still refuses with `coolify_project_ambiguous`
rather than guessing. Covered by `CoolifyProviderManagementTests`
(`CreateProjectAsync_CreatesNamedCoolifyProject_WhenSeveralAlreadyExist`,
`…_ReusesTheCoolifyProjectThatAlreadyHasThatName`, `…_StillRefusesToGuess_WhenSeveralExistAndNothingWasChosen`).

The first deploy into a fresh Coolify instance is therefore no longer a manual step in Coolify's UI.

## Only .NET apps get their schema created

The generated .NET Dockerfile now bundles EF migrations and applies them before the app starts.
Nothing equivalent exists for the other runtimes DeployAI deploys — a Node or Python service
provisioned a database still meets an empty one, and the failure looks like a healthy app
returning 500s.

**Narrowed by plans 2.4, 2.5 and 2.8 (2026-12-09).** Detection now infers a release command for
Prisma (committed migrations), Django (a migrations package), Alembic (`alembic.ini`) and Laravel
(`php artisan migrate --force`), and a Nixpacks build on Coolify runs it in the new container before
the app starts, printing `ReleaseLogMarkers.MigrationFailed` and exiting when it fails. Still open:
compose apps, a user's own Dockerfile on Coolify, and any app whose release command detection could
not settle. None of it has run against a live Coolify yet.

**Narrowed by plan 2.12 (2026-12-09).** A Railway server whose bound unit has a settled release
command (detected or user-set) now sends it on every deploy as the service instance's
`preDeployCommand` through `serviceInstanceUpdate`, and records it as `managedPreDeployCommand` on the
target. When detection looked and found none, DeployAt clears only a command it recorded itself; a
value the user set in Railway's dashboard is never touched, and a detection that could not look
sends nothing and says so in the deploy log. Unverified against a live Railway: that it accepts the
field beside the others, that `[]` clears it, and that a failing command stops the deploy while the
previous version keeps serving. Open from review: the record is saved before Railway accepts the
update, so a trigger that fails in between leaves a record a later clear could act on; and unlike the
Coolify path there is no check that the start command already runs the migration, so such an app
runs it twice.

**Unblocked by plan 2.19 (2026-12-09; assumed default, owner may overturn).** Plan 2.11 found the
Coolify half above never ran: every detector reports Nixpacks as Defaulted, and
`CoolifyUnitBuild.From` acts only on a Detected or user-set builder, so no Prisma, Django, Alembic,
Laravel or Rails release reached 2.5's wrapper. The wrapper now keys off the build pack the config
sync resolves for this deploy (`CoolifySyncBuildPack.Resolve`, the same answer the provider sends),
not off detection's confidence in the builder: when that pack is `nixpacks` and the bound unit has a
settled release command, the start command is wrapped and the deploy log says so — or says why not
(no start command known, already run by the start, quoting Coolify refuses). Nothing else the sync
sends changes. Still open: the health gate and 2.7's `NIXPACKS_APT_PKGS` curl step still key on a
unit build's pack, so a Defaulted-Nixpacks app is not health-gated; compose apps and a user's own
Dockerfile on Coolify still get no release step; and none of it has run against a live Coolify.

**2.5's stale-wrapper clause closed by plan 2.22 (2026-12-09).** Coolify keeps whatever
`start_command` it was last sent, and the sync omits the field when it has no start, so an app 2.5
once wrapped whose start later disappeared (the user cleared it, or detection lost it) ran the old
wrapped command — old start and old migration included — on every deploy after. Now every Coolify
non-compose deploy whose sync resolves to Nixpacks and sends no start reads the application's
`start_command` (`IProviderApplicationStartCommand`); when it has the exact shape
`ReleaseCommandWrapper.Wrap` produces (`ReleaseCommandWrapper.IsWrapper`), the sync sends
`"start_command": null` and the deploy log says DeployAt removed its migration step. A command of any
other shape is the user's and is never touched; a read that fails changes nothing and the deploy log
says DeployAt could not check. Stateless and idempotent: the next deploy reads null and does nothing,
and a deploy that sends a start never reads. Unverified against a live Coolify: that its PATCH accepts
`start_command: null` and that Nixpacks then falls back to its own start.

## A provisioned Coolify database is reachable from outside only if a human makes it public

**Narrowed in `6a67d38`, ten minutes after the gap was first recorded in `957669c`** — and the
record was never updated, so for four months this section said `IProviderDataServiceInspection` was
implemented by `RailwayProvider` only, so `data-info` answered `unsupported_provider` for every
Coolify database. That is no longer true: `CoolifyProvider.DataServiceInspection.cs` implements it
and `ProviderFactory` registers it, covered by `CoolifyDataServiceInspectionTests`. A Coolify
database now reports its engine, name and internal host and port.

What is still open is the reach. The connection string DeployAI writes onto the app is Coolify's
`internal_db_url`, a Docker-network hostname reachable only from inside that network. Connection
details are returned only when the database has Coolify's public access turned on, which publishes
a port on the instance's host — and nothing in DeployAI turns it on. That is deliberate (exposing a
database to the internet is not a decision a deploy step should make on someone's behalf), but it
means the tables panel and any migration check still have nothing to connect to unless a human
flips the switch in Coolify's UI, which is the manual step the core rule says must not become
routine.

Originally found while trying to remove three throwaway accounts a test had created; the only
routes to them were SSH onto the Hetzner host or an endpoint in the app itself. A provisioned
database nobody can inspect is also why "did the migrations apply" still has no answer for the
provider DeployAI defaults to. Closing it needs a reach that does not publish the database to the
internet — for example a short-lived, DeployAI-initiated tunnel or a query run inside the network —
which is a design decision, not yet made.

## Deleting an app removes the empty Coolify project it lived in (DeployAt's servers only) — closed 2026-12-15

Deleting the notes test app would have removed its two apps and its database and left their Coolify
project behind, empty, for someone to delete in Coolify's UI. Since 4c8d5c0 the delete removes the
project too when it is on DeployAt's own servers and holds nothing, asking again for a few seconds while
Coolify finishes its queued deletes. Verified live: deleting deployat-test-notes left no project, app or
database on Coolify, and every other app kept running. Still open: on a Coolify the user brought, DeployAt
cannot tell a project it made from one the user picked, so a project it made there is left behind; that
needs DeployAt to record which projects it created.
