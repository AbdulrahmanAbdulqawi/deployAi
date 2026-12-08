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

## Phase 0 — Stop the bleeding — complete (2026-12-08; every item done or blocked-live)

| Item | Status | Commit | Notes |
|---|---|---|---|
| 0.1 Never overwrite a user's Dockerfile | blocked-live | `8cda7e0` | Generated Dockerfiles carry `GeneratedDockerfile.Marker`; each deploy classifies the file (absent / marked / old unmarked DeployAt output / user's) and regenerates only DeployAt's, building from a user's file unchanged with a deploy-log notice. Not done: the server deploy path does not push a user Dockerfile's `EXPOSE` port; `ResolveExposedPort` ignores an `EXPOSE` in an earlier stage; template and Claude-generated Dockerfiles carry no marker (now treated as the user's). Live check: a hand-written Dockerfile gets no commit and is built; a legacy generated one gets exactly one "mark it as generated" commit |
| 0.2 Settings panel merges, folder pick per target | done | `5c582e8` | Unmodelled keys (`coolifyGitBranch`, `coolifyBuildPack`) were dropped on any `ToJson` round-trip until 1.6; Coolify targets have no folder picker yet |
| 0.3 Pin and reset the commit on Coolify | blocked-live | `5767098` | PATCH `{git_branch, git_commit_sha}` before `/deploy`, `{git_commit_sha: "HEAD"}` in a finally; restore pins the old SHA and `CommitPinReleaseJob` releases it. The deployment adopts the commit of a Dockerfile DeployAt writes mid-deploy (its `GitCommitMessage` still names the trigger commit; one SHA per deployment, not per target). Not done: serialising overlapping deployments per app. Live check: Coolify accepts `git_commit_sha` (incl. `HEAD`) for nixpacks/dockerfile/compose apps and builds the pinned SHA; releasing after a terminal status does not change the build |
| 0.4 Health checks on for non-compose Coolify apps | blocked-live | `f5e5ff6` | Config sync sends `health_check_enabled` every non-compose deploy: on (GET, http, host 127.0.0.1, start 60 s, interval 10 s, timeout 5 s, 18 retries) only for an image DeployAt generated and the target builds from — .NET on `/api/v1/health` when the entry project's `Controllers/HealthController.cs` routes it anonymously at the pinned commit and Program.cs/AllowedHosts would not refuse it, SSR/static on `/` — otherwise off with one deploy-log line naming which absence (none, unreachable, could not read, step failed, could not confirm, not DeployAt's image). Generated .NET runtime image installs curl (alpine stages use busybox wget). Update commits to a generated Dockerfile now list the changed instructions. `DeploymentFailureAnalyzer` reports Coolify's health rollback as "never became healthy, previous version still serving". Not done: compose, user Dockerfiles, Nixpacks/static build pack and Node servers stay ungated; framework defaults (`MapHealthChecks`), route-prefix conventions and env-var `AllowedHosts` are not read; project status after a health rollback is not revisited. Live check: Coolify accepts every field (esp. `health_check_host`); the check passes with curl on .NET and busybox wget on alpine; a container that exits or 500s keeps the old one serving; `false` turns off a previously-on check; 4-minute window suffices for a cold .NET start with migrations |
| 0.5 Env read honours `is_preview` | blocked-live | `41e4ccc` | `ListEnvVarsAsync` returns production rows only; reconcile groups by (key, `is_preview`) so it no longer deletes twins (or, when the twin was listed first, the production row); upsert returns the row in the scope it wrote. Live check: count a real app's env rows per key split by `is_preview`; whether deleting a production row removes its twin; Coolify's row order; any key the old reconciler left only as a preview row. Promotion can leave a stale second preview twin (preview scope only) |
| 0.6 SSR base directory no longer reverted | blocked-live | `e48cbfa` | New `buildContextDirectory` field (DD-3) records where DeployAt's Dockerfile build runs; the config sync sends it as `base_directory` only for a dockerfile build pack. SSR provisioner persists it via `DeployTargetConfigStore`; the .NET server step records its generated Dockerfile (D9) unless the scan found the user's own. Also fixed: `DetachDeployTargetChanges` restored job-start values, so no in-memory provisioner write ever reached the sync (Railway's own `DetachAllDeployTargetChanges` had the same bug until 1.6). A settings change to root, service dir or `dockerfilePath` drops the build context. `FixBuildPlanResolver`'s absolute `/Dockerfile` combine fixed in 1.6. Not done: sync still sends build/install/start commands with a Dockerfile build. Live check: monorepo Next.js at `apps/web` under `apps` builds; existing .NET servers on nixpacks switch to the dockerfile build pack on their next deploy |
| 0.7 `railway.toml` settings moved to Railway's API | blocked-live | `9346a6a` | `dockerfilePath` + `restartPolicyType: ON_FAILURE` sent via `serviceInstanceUpdate` every deploy; no `builder` sent (committed schema has no DOCKERFILE). Live check: a service explicitly set to RAILPACK/NIXPACKS builds from the Dockerfile. Restart policy overwrites a user-chosen one each deploy; a user's own `railway.toml` is now silently un-repairable by the fix flow |
| 0.8 Stale docs and comments corrected | done | `da7c39a` | Coolify-project gap closed (7b23dff) and the `IProviderDataServiceInspection` claim corrected; migration count 14; runtime-logs limits restated per Coolify version (DeployAI never sends `service_name` nor reads the version); rollback comment/message say DeployAI, not Coolify, lacks it. Unconfirmed: which Coolify version made `/logs` read stopped containers. Still stale: CLAUDE.md's test-count line |

## Phase 1 — One snapshot, one detection result
in-progress — decomposed by the loop.

| Item | Status | Commit | Notes |
|---|---|---|---|
| 1.6 Phase 0 leftovers in the persisted config | done | (this commit) | `DeployTargetConfig` keeps unmodelled keys via `[JsonExtensionData]` through Parse/ToJson, `RecordDockerfileBuild` and `MergeUpdate` (an update may overwrite or clear a stored one; a new unknown key is still ignored). `FixBuildPlanResolver.FindDockerfile` tries build context, root, then repository root, strips a leading `/`, refuses paths leaving the checkout. Railway's detach keeps what it wrote. Follow-ups: a case-variant duplicate of a modelled key in legacy JSON stays in the bag; the lexical containment check follows symlinks; a csproj named by a build-context Dockerfile is resolved against the service/root directory, not the build context |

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

| Item | What to check on a real provider |
|---|---|
| 0.1 | Coolify app with a hand-written Dockerfile: no commit lands, the build uses it, the log says "Using your Dockerfile at …". Redeploy an app with an old unmarked DeployAt Dockerfile: exactly one "… and mark it as generated by DeployAt" commit, none on the next deploy. A server whose own Dockerfile listens on a port other than the app's setting |
| 0.3 | `PATCH applications/{uuid}` accepts `{git_branch, git_commit_sha}` (and `HEAD`) for nixpacks, dockerfile and compose apps; the build and image tag use the pinned SHA; a non-creation branch builds; the app reads `HEAD` after the job; restore rebuilds the old SHA and `CommitPinReleaseJob` resets it; `force=true` still builds the pinned SHA |
| 0.4 | Coolify accepts every health field (esp. `health_check_host=127.0.0.1`); check passes with curl on .NET and busybox wget on alpine; a container that exits or 500s keeps the old one serving and the deploy shows the rollback summary; `health_check_enabled=false` turns a check off; 60 s + 18×10 s covers a cold .NET start with migrations; redeploy of an existing .NET server yields one "Update Dockerfile" commit listing the curl change |
| 0.5 | Count a real app's env rows per key split by `is_preview` (one twin each closes the duplicate-variables gap); whether deleting a production row deletes its twin; Coolify's row order; keys the old reconciler left only as a preview row |
| 0.6 | Monorepo Next.js at `apps/web` under a target at `apps` shows `base_directory=/apps/web`, `build_pack=dockerfile` and builds; a .NET server that was on nixpacks switches to the dockerfile build pack (port 8080) on its next deploy; an already-deployed SSR site keeps its switch through the sync |
| 0.7 | Railway service shows `dockerfilePath` and restart policy On Failure after a deploy and builds with the Dockerfile, including one explicitly set to RAILPACK/NIXPACKS; `serviceInstanceUpdate` accepts both fields alongside `rootDirectory` |
| 0.8 | On our own Coolify: whether `/logs` returns a stopped container's output, and whether `service_name` selects a compose service (and from which version) |

## Log
- 2026-12-08 (`f5e5ff6`): Phase 0 complete — 0.2 and 0.8 done; 0.1, 0.3–0.7 blocked-live with boundary tests in. Final run on the integrated branch: backend 1488/1488 (baseline 1366), Railway GraphQL build 0 errors, frontend 147/147 (baseline 140). Docs: D10 and doc 13 §3.3 #1 marked fixed; CLAUDE.md test count corrected; two newly open gaps recorded (user Dockerfile `EXPOSE` port not pushed on deploy; Railway's detach still restores job-start values).
