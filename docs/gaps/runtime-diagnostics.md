# Runtime diagnostics

**Status:** two limits on the same capability (`runtime-logs`), both narrowed by Coolify v4.4 and
both still open. As first recorded, both were the Coolify API's own shape. On a v4.4+ instance most
of what remains is DeployAI's: it does not use what the API now offers.

**Corrected 2026-12-08** against `docs/research/coolify-api.md` (Coolify v4.7.10 source, with the
OpenAPI spec diffed across every v4 tag). The sections below said Coolify could not read a stopped
container and could not choose a compose service. Both were true of the instance they were observed
on and are not true of Coolify v4.4 or later.

What DeployAI sends today: `CoolifyProvider.GetRuntimeLogsAsync`
(`CoolifyProvider.ServiceOperations.cs`) calls `GET applications/{uuid}/logs?lines=N` and nothing
else: no `service_name`, no `show_timestamps`. It does not read the instance version, so it cannot
tell which of the behaviours below it is getting. `RuntimeExceptionCheck` and the `runtime-logs`
endpoints all go through that one call.

## Runtime logs are unavailable exactly when they are needed

**As observed:** `runtime-logs` returned "Application is not running" for a stopped container, so
the capability added for "an app that builds fine but crash-loops" could not read the crash. It took
a `lifecycle/start` first, and a container that has hit Coolify's restart limit stays stopped until
something starts it. For a *running* container it works well: it is what diagnosed a
`/public/stats` 500, returning the full EF translation error and the SQL around it in one call.

**Per Coolify version:**

- **Older instances (as observed):** a stopped container's output cannot be read through the API.
- **Current Coolify (v4.7.10 source):** the endpoint lists containers with `docker ps -a`, so a
  stopped or exited container *is* read, crash-looped ones included. It still answers 400
  "Application is not running" when no container exists at all. The research dates `service_name`
  to v4.4 from the spec diff but gives no version for `docker ps -a`; that it arrived with v4.4 too
  is an assumption, unconfirmed against Coolify's tag history.
- **Every version:** a container that fails Coolify's health check during a deploy is stopped **and
  removed**. The old container keeps serving and the deploy is marked failed. The new container's
  last 100 lines go into that deployment's own log (`GET deployments/{uuid}`, the `logs` field) and
  nowhere `/logs` can read afterwards.

**What DeployAI still does not do:** it streams that deployment log into the deploy log the user
reads, so the lines are not lost. But `runtime-logs` and `RuntimeExceptionCheck` never fall back to
it. After a health-check rollback they read whatever container is left, normally the *old*,
healthy one, and can report a clean log for a release that never started. This case needs a Coolify health check or a Dockerfile
`HEALTHCHECK`. Coolify's own check is off by default; since plan item 0.4 DeployAI turns it on, every
deploy, for non-compose apps built from a Dockerfile DeployAI generated (.NET servers whose repository
has the generated `/api/v1/health`, and SSR/static sites on `/`). So this case is now live for those
apps, not only for images that carry their own `HEALTHCHECK`. `DeploymentFailureAnalyzer` reads
Coolify's "New container is not healthy" line and says the old version is still serving; the runtime
readers above still do not fall back to the deployment log.

## A compose app's non-primary service is invisible to `runtime-logs`

For a Docker Compose application with several services, `GetRuntimeLogsAsync` returns exactly one
container's output: whichever Coolify's own container-status query lists first.

**As first recorded** this was a hard limit of the API. Coolify's controller
(`ApplicationsController::logs_by_uuid` in `coollabsio/coolify`) did
`$container = $containers->first();` and accepted no parameter to choose another. That reading was
correct for the version it was checked against.

**Per Coolify version:**

- **Before v4.4:** as above. No parameter selects a service.
- **v4.4 and later:** the endpoint accepts `service_name`, which selects that compose service's
  container, stopped ones included.

**What DeployAI still does not do:** it never sends `service_name`, so on every version it still
reads only the first container. Found diagnosing Mirqab's `api`/`web` compose pair: `runtime-logs`
consistently returned nginx's (`web`'s) entrypoint log, never the .NET `api` container's, including
at points where `api` was the one crash-looping. `RuntimeExceptionCheck` runs this same call before
and after every deploy to catch startup crashes, and inherits the same blind spot for any compose
app whose non-primary service is failing: it can report "this app logged no errors of its own while
starting" while having read only the healthy container.

**What would close it:** read the instance version (`GET version`). On v4.4+, ask for each
compose service by `service_name` (`ComposeFileReader` already reads the names at scan time) and attribute
the output per service. On older instances, say that only one container was read instead of implying
the app was checked. The services endpoint's `sub_service_name` parameter is the equivalent for
apps deployed as a Coolify service, which DeployAI does not create.

**Fallback for a human, any version:** Coolify's own web UI lets you pick a specific container
from a dropdown on the Logs and Terminal tabs. Both depend on a websocket/broadcasting channel that
may not be reachable from a sandboxed browser session ("Cannot connect to real-time service"). When
that channel is down, a Livewire component's *current* server-rendered state is still readable from
its `wire:snapshot` DOM attribute. That snapshot carries no streaming log content, so it can confirm
configuration (e.g. `parsedServiceDomains.web.domain`) but never substitutes for the log stream. See
the `diagnose-coolify-deploy` skill for the concrete steps.

## Update 2026-12-10 — crash loop and early exit at deploy time (plan 4.35)

Coolify v4.7.10's application payload carries `restart_count`, `last_restart_at` and
`last_restart_type` (since v4.0.0-beta.443) and `restart_limit_reached` (since v4.4), and resets
them when the app is fully exited. After a deploy Coolify calls finished, DeployAt now reads them:
three crash restarts since the deploy started, or the restart limit reached, fails the release
as a crash loop; `exited` fails it as an early exit; both are confirmed by a second reading 30 s
later. The status mapping also stopped reading `restarting:unknown` / `degraded:unhealthy` as
running. Still open: Coolify exposes no exit code and no OOMKilled on any version (only
`docker inspect` over SSH has them), the hourly monitor does not use this reading, and a compose
app with a finished one-shot service may now read failed permanently. Unverified live.

## Update 2026-12-10 — a release keeps its first runtime output (plan 4.37)

After a Coolify deploy whose container the provider called started (including one plan 4.35 then
fails as a crash loop or early exit), `DeploymentJobRunner` saves the release's status and then
enqueues `RuntimeLogCaptureJob`. It reads `GET applications/{uuid}/logs` three times across two
minutes (`Deployments:RuntimeLogCapture`: `Window`, `Reads`, `LinesPerRead`, `MaxLines`), keeps
only what follows the lines it already captured, stops at 500 lines and says so, and writes each
line into that release's deploy log prefixed `[runtime] `. A failed read (every read, or the last)
writes one `[runtime] could not read the app's logs: <reason>` line; output read but empty says so
too. A failed build or health check is not captured: `/logs` would read the old container, and
Coolify has already put the new one's last lines in the deploy log under `Container logs:`.

`RuntimeExceptionCheck` now falls back to the deploy log when the live container cannot be read
(the read throws or returns nothing): it reads the newest of the app's last three releases that
kept any output — `[runtime]` lines and Coolify's `Container logs:` block — and reports a failure
found there as a finding. Finding none stays inconclusive with the live read's reason. This closes
"never consulted the deploy log" for the exception check only.

Still open: the `runtime-logs` endpoints do not fall back to the deploy log; after a health-check
rollback the live read usually *succeeds* against the old, healthy container, so the fallback does
not trigger in exactly that case (the check would need to know the latest release never went live
and prefer its log); a compose app's capture is only the first container's (section above); the
captured lines are persisted but not broadcast over SignalR, so an open page sees them on reload;
and the end of the `Container logs:` block is found heuristically (the next Coolify line, at most
100 lines). Unverified against a live Coolify.
