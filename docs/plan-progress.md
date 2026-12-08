# Plan progress — docs/14-hosting-platform-design.md

The implementation loop reads this file to choose its next step, and updates it after every
phase workflow. One line per work item. Status values: `todo` · `in-progress` · `done` ·
`blocked-live` (code and boundary tests landed; needs a real Coolify/Hetzner check) ·
`blocked-decision` (needs the owner) · `skipped` (with reason).

Baselines at start (2026-12-08, `61cc43a`): backend 1366 tests green, frontend 140 green.

Owner decisions assumed until told otherwise:
- Repo-provided `render.yaml` / `railway.json` / `deployat.json` / `Procfile` are read as explicit
  evidence, never written (doc 14, open question 5).
- Phase 6 builds both tenancy tiers as mechanism; which users get which tier is left configurable
  (open question 6).
- Phase 7 (own the build) is not started by the loop; it is a decision after Phase 4.

## Phase 0 — Stop the bleeding

| Item | Status | Commit | Notes |
|---|---|---|---|
| 0.1 Never overwrite a user's Dockerfile | todo | | |
| 0.2 Settings panel merges, folder pick per target | done | squash of `wip/p0-0.2` | Unmodelled keys (`coolifyGitBranch`, `coolifyBuildPack`) still dropped on any `ToJson` round-trip; Coolify targets have no folder picker yet |
| 0.3 Pin and reset the commit on Coolify | blocked-live | squash of `wip/p0-0.3` | PATCH `{git_branch, git_commit_sha}` before `/deploy`, `{git_commit_sha: "HEAD"}` in a finally; restore pins the old SHA and `CommitPinReleaseJob` releases it. The deployment adopts the commit of a Dockerfile DeployAt writes mid-deploy (its `GitCommitMessage` still names the trigger commit; one SHA per deployment, not per target). Not done: serialising overlapping deployments per app. Live check: Coolify accepts `git_commit_sha` (incl. `HEAD`) for nixpacks/dockerfile/compose apps and builds the pinned SHA; releasing after a terminal status does not change the build |
| 0.4 Health checks on for non-compose Coolify apps | blocked-live | squash of `wip/p0-0.4` | Config sync sends `health_check_enabled` every non-compose deploy: on (GET, http, host 127.0.0.1, start 60 s, interval 10 s, timeout 5 s, 18 retries) only for an image DeployAt generated and the target builds from — .NET on `/api/v1/health` when the entry project's `Controllers/HealthController.cs` routes it anonymously at the pinned commit and Program.cs/AllowedHosts would not refuse it, SSR/static on `/` — otherwise off with one deploy-log line naming which absence (none, unreachable, could not read, step failed, could not confirm, not DeployAt's image). Generated .NET runtime image installs curl (alpine stages use busybox wget). Update commits to a generated Dockerfile now list the changed instructions. `DeploymentFailureAnalyzer` reports Coolify's health rollback as "never became healthy, previous version still serving". Not done: compose, user Dockerfiles, Nixpacks/static build pack and Node servers stay ungated; framework defaults (`MapHealthChecks`), route-prefix conventions and env-var `AllowedHosts` are not read; project status after a health rollback is not revisited. Live check: Coolify accepts every field (esp. `health_check_host`); the check passes with curl on .NET and busybox wget on alpine; a container that exits or 500s keeps the old one serving; `false` turns off a previously-on check; 4-minute window suffices for a cold .NET start with migrations |
| 0.5 Env read honours `is_preview` | blocked-live | squash of `wip/p0-0.5` | `ListEnvVarsAsync` returns production rows only; reconcile groups by (key, `is_preview`) so it no longer deletes twins (or, when the twin was listed first, the production row); upsert returns the row in the scope it wrote. Live check: count a real app's env rows per key split by `is_preview`; whether deleting a production row removes its twin; Coolify's row order; any key the old reconciler left only as a preview row. Promotion can leave a stale second preview twin (preview scope only) |
| 0.6 SSR base directory no longer reverted | blocked-live | squash of `wip/p0-0.6` | New `buildContextDirectory` field (DD-3) records where DeployAt's Dockerfile build runs; the config sync sends it as `base_directory` only for a dockerfile build pack. SSR provisioner persists it via `DeployTargetConfigStore`; the .NET server step records its generated Dockerfile (D9) unless the scan found the user's own. Also fixed: `DetachDeployTargetChanges` restored job-start values, so no in-memory provisioner write ever reached the sync (Railway's own `DetachAllDeployTargetChanges` still has that bug). A settings change to root, service dir or `dockerfilePath` drops the build context. Not done: `FixBuildPlanResolver` combines `/Dockerfile` as an absolute path (now also for .NET servers); sync still sends build/install/start commands with a Dockerfile build. Live check: monorepo Next.js at `apps/web` under `apps` builds; existing .NET servers on nixpacks switch to the dockerfile build pack on their next deploy |
| 0.7 `railway.toml` settings moved to Railway's API | blocked-live | squash of `wip/p0-0.7` | `dockerfilePath` + `restartPolicyType: ON_FAILURE` sent via `serviceInstanceUpdate` every deploy; no `builder` sent (committed schema has no DOCKERFILE). Live check: a service explicitly set to RAILPACK/NIXPACKS builds from the Dockerfile. Restart policy overwrites a user-chosen one each deploy; a user's own `railway.toml` is now silently un-repairable by the fix flow |
| 0.8 Stale docs and comments corrected | done | squash of `wip/p0-0.8` | Coolify-project gap closed (7b23dff) and the `IProviderDataServiceInspection` claim corrected; migration count 14; runtime-logs limits restated per Coolify version (DeployAI never sends `service_name` nor reads the version); rollback comment/message say DeployAI, not Coolify, lacks it. Unconfirmed: which Coolify version made `/logs` read stopped containers. Still stale: CLAUDE.md's test-count line |

## Phase 1 — One snapshot, one detection result
todo — decomposed by the loop when Phase 0 is done.

## Phase 2 — Build ladder and safe cutover
todo

## Phase 3 — AppSpec, service kinds, references
todo

## Phase 4 — Releases and rollback
todo

## Phase 5 — Environments and previews
todo

## Phase 6 — Platform mode on the Hetzner fleet
todo

## Phase 7 — Own the build
not started by the loop (owner decision after Phase 4)

## Live verification backlog
Items whose code is in but which need a real Coolify / Hetzner run to confirm.

## Log
