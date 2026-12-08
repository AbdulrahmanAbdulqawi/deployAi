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
in-progress — items 1.1–1.9 landed 2026-12-08 (detection building blocks: contracts, snapshot, cache, workspace map, Node and .NET detection). Nothing in the deploy path consumes them yet; every existing answer (D1–D20) is still live.

Remaining for a later run: Phase 1 after these nine items (next run, roughly in this order):
- DetectionPipeline (IDetectionPipeline in Infrastructure): composes WorkspaceMap + NodeFrameworkDetector + .NET facts + BuildContextResolver into DeployableUnits. It assigns roles, picks the plan shape (single / fullstack / compose), raises ambiguities only per research §6.1 step 11 and sets IsInconclusive from the snapshot. It applies SpecOverrides through OverrideApplication, defines PipelineVersion, and persists the DetectionResult on repository_snapshots through IRepositorySnapshotStore.SaveDetectionAsync. DeployTargets also need a persisted reference to their unit (e.g. a detectionUnitPath config key) so deploy-time readers can find their DeployableUnit.
- Remaining detectors and mappers:
  - Explicit-config tier: user Dockerfile and compose, read as evidence. Port DockerfileBuildAnalyzer and judge context by whether the COPY sources exist in the snapshot, which fixes D8/D12. Compose contexts resolved relative to the compose file fix D13.
  - Procfile web/worker/release, and render.yaml / railway.json / deployat.json read as read-only evidence (open question 5 is assumed yes).
  - Python (FastAPI/Django/Flask, gunicorn module), Go (cmd/*), Rust.
  - go.work, uv and Cargo workspace mappers.
  - Fixture 10: ClientApp nested inside a web csproj.
- SpecOverride service plus endpoints (PUT/DELETE an override field by field, with the evidence fingerprint at set time) and the 'your repository changed since you chose this' notice. On the wizard side: show the evidence ('because angular.json'), ask only on ambiguity with a folder picker, and add a folder picker for Coolify targets. Then revisit MergeUpdate dropping buildContextDirectory on a root/serviceDirectory/dockerfilePath change, which becomes a per-field override.
- Move every consumer onto the DetectionResult and delete the independent answers D1–D20:
  - RepositoryClassifier and the deployment-plan, build-profile, server-build-profile, database-requirements and env-schema endpoints; Website/ServerBuildProfileDiscovery.
  - At deploy time: ServerDockerfileProvisioner, SsrWebsiteBuildProvisioner, RequiredConfigurationCheck, ObjectStorageAutoProvisioner, RailwayDatabaseProvisioningService, DockerBuildEnvironmentResolver/Railway docker, the Coolify config sync, CoolifyManagementController creation.
  - RepositoryGraphScanner, SingleOriginGraphBuilder, FixBuildCommandResolver.
  - Every deploy-time read uses the deployment's pinned SHA (DD-1).
  - Add an architecture test that fails if code outside the pipeline calls IGitHubService to answer a layout question.
- The full fixture corpus: all 38 shapes in detection-and-root-resolution.md §6.4 plus layouts A–F of deployat-current-detection.md §3, as frozen SnapshotFixture trees with expected DetectionResults.
- Static preflight: COPY sources, entry project and build context exist in the snapshot.
- Snapshot retention: the sweep prunes repository_snapshots by LastUsedAt.
- Tarball escalation for source-wide scans (env-var usage) with a size cap.
- Phase 0 leftovers not folded in here:
  - On the server deploy path, a user Dockerfile's EXPOSE port is not recorded when the scan set DockerfilePath (DeploymentOrchestrator.RecordServerDockerfileBuildAsync returns early).
  - GeneratedDockerfile.ResolveExposedPort does not inherit an EXPOSE through `FROM <earlier stage>`. The Visual Studio template's `FROM base AS final` reads as no port.
  - The config sync still sends build/install/start commands with a Dockerfile build pack.
  - The wizard's coolifyBuildPack is stored but never sent (the sync passes CoolifyBuildPack: null).
- Live checks belonging to this run:
  - Item 1.2: a GraphQL batch read with a real user OAuth token on a private repo, and the real rate-limit headers.
  - Nothing in these items needs Coolify or Hetzner.

Review findings carried forward (minor, open): `RepositorySnapshotRequest` prints its `AccessToken` in the record's `ToString()`; `EvidenceFingerprint` joins path and fact with an unescaped `\n`, so two different evidence sets can hash alike — both to fix before overrides are stored. Also: `Lookup` answers Unreadable instead of Directory for the root of a truncated subtree; `OverrideApplication.Apply` can throw `FormatException` on a stored value that no longer parses; the detection cache key ignores overrides; the ref-not-found message may blame the ref when access was lost; the per-directory truncation fallback has no request cap; a fully recovered fallback still reads as truncated everywhere; the Nx plugin-config lookup ignores truncation; the `OutputDirectory` slug switch is not data-driven; `GitHubService.cs:370` and `DatabaseRequirementDetector.cs:332` still compare against an invisible literal BOM.

| Item | Status | Commit | Notes |
|---|---|---|---|
| 1.1 Core detection contracts | done | `eec204a` | `DeployAI.Core.Detection`: `RepositoryPath` (D17 path contract), `PathIndex`, `RepositorySnapshot.Lookup` (Unreadable, never Absent, under a truncated subtree or submodule), `DetectedValue<T>` factories that refuse evidence-less Detected and reason-less Inconclusive, `EvidenceFingerprint`, `OverrideApplication` (DD-5), `DetectionResult` records, `SpecOverride`, `DetectionJson`; `SnapshotFixture` test builder. Pure types, nothing wired |
| 1.2 GitHub tree + batched manifest reads + rate limits | blocked-live | `3e269bf` | `GitHubTreeReader`: recursive tree, GraphQL batch of ≤40 `$eN` expressions at a SHA with REST fallback; an unresolvable repository throws (`github_repository_not_found` / `github_access_denied`) instead of reading every path Missing. Behaviour change: `github_rate_limited` now answers HTTP 429 (was 400), `github_unavailable` 503, repository/tree not found 404. Live check: batch, throttled 403 and GraphQL RATE_LIMITED shapes, null-repository NOT_FOUND/FORBIDDEN shapes, BOM preserved |
| 1.3 `repository_snapshots` + `spec_overrides` + migration-chain guard | blocked-live | `2857259` | Migration `20261208184038_AddRepositorySnapshotsAndSpecOverrides` (15 migrations now); repo name lowercased by a value converter; overrides cascade with the project. `MigrationChainTests` guard DeployAI's own chain in CI (ids ordered and unique, every migration discovered, no table created twice, snapshot equals model, newest migration equals snapshot). Known limits: duplicate-table check ignores drops/renames; `CommitSha` length 40 is too short for SHA-256 repositories. Live check: apply the migration to a real PostgreSQL |
| 1.4 `RepositorySnapshotService` | blocked-live | `a495734` | Pins the ref to a SHA, one recursive tree, `ManifestSelector` (name list, no lockfiles, vendored dirs skipped, 256 KB cap, 300-file budget ranking examples/tests/docs last), one batched read; every gap recorded as an `UnreadablePath`; truncated listing falls back to per-top-level-directory listings with node_modules/.git recorded TreeTruncated. `github_ref_not_found` → 404. A pnpm+Turbo monorepo costs 3 requests on MockHttp. Live check: truncation fallback and request count on a real monorepo |
| 1.5 Workspace map and units | done | `d46d7e1` | `WorkspaceMap` + `NodeWorkspaceMapper` (npm/yarn/pnpm/bun workspaces, Lerna, Rush, Nx/Turbo recorded as orchestrators) and `WorkspaceGlob` (`*`, `?`, `**`, `!`); single-manifest fallback units for every ecosystem. Root is Tooling only when the workspace has members and does not list the root (D4 both ways); manager precedence packageManager → lockfile → .yarnrc.yml → Defaulted npm; an uncovered package borrows an enclosing lockfile at ≤0.5 confidence |
| 1.6 Phase 0 leftovers in the persisted config | done | `a125150` | `DeployTargetConfig` keeps unmodelled keys via `[JsonExtensionData]` through Parse/ToJson, `RecordDockerfileBuild` and `MergeUpdate` (an update may overwrite or clear a stored one; a new unknown key is still ignored). `FixBuildPlanResolver.FindDockerfile` tries build context, root, then repository root, strips a leading `/`, refuses paths leaving the checkout. Railway's detach keeps what it wrote. Follow-ups: a case-variant duplicate of a modelled key in legacy JSON stays in the bag; the lexical containment check follows symlinks; a csproj named by a build-context Dockerfile is resolved against the service/root directory, not the build context |
| 1.7 Snapshot cache by (repo, sha) | blocked-live | `dd766ee` | `EfRepositorySnapshotStore` + `CachingRepositorySnapshotSource` (replaces `IRepositorySnapshotSource` in DI). Only fully read snapshots are cached; a malformed row is a logged miss; detection results keyed by pipeline version. A full-SHA hit lists the commit root with the caller's own token first (1 request, not 0) so a cached private snapshot is never served to a token that cannot see the repo; a failed insert is a lost race only if the row then exists. Live check: Postgres unique violation arrives as `DbUpdateException`; non-recursive tree by SHA answers 404 to a token without access |
| 1.8 Data-driven Node framework detector | done | `01cb4f8` | `NodeFrameworkDetector` over `NodeFrameworkRecords` (Dependency/File/NoFile/Script/NoScript rules, supersedes, fallback only when nothing else matched) with `AngularWorkspaceReader` (application projects only) and `ViteConfigReader` (computed or unlistable outDir → Inconclusive). Every value names its evidence file. D5, D17, D18 behaviours pinned by tests (Express + vitest-only vite config asks which role). Nx members get `nx build` only with a declared or plugin-inferred build target. Not consumed yet |
| 1.9 .NET solution reader and build context | done | `b6db571` | `DotnetSolutionReader` (.sln with header/Project check, .slnx with nested folders), `DotnetWorkspaceMapper` (project kinds Web/Worker/BlazorWasm/Console/Library/Test, nested solutions absorbed, overlapping ones one ambiguity, dangling and case-only references named), `CsprojFacts`, `BuildContextResolver` (reference closure by project file, widened to the highest restore file; confidence 0.5 when the listing could not see a restore-file directory above). Fixes D6/D7 in the new code; not consumed yet |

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
Items whose code is in but which need a real Coolify / Hetzner run (or, from Phase 1, real GitHub or PostgreSQL) to confirm.

| Item | What to check on a real provider |
|---|---|
| 0.1 | Coolify app with a hand-written Dockerfile: no commit lands, the build uses it, the log says "Using your Dockerfile at …". Redeploy an app with an old unmarked DeployAt Dockerfile: exactly one "… and mark it as generated by DeployAt" commit, none on the next deploy. A server whose own Dockerfile listens on a port other than the app's setting |
| 0.3 | `PATCH applications/{uuid}` accepts `{git_branch, git_commit_sha}` (and `HEAD`) for nixpacks, dockerfile and compose apps; the build and image tag use the pinned SHA; a non-creation branch builds; the app reads `HEAD` after the job; restore rebuilds the old SHA and `CommitPinReleaseJob` resets it; `force=true` still builds the pinned SHA |
| 0.4 | Coolify accepts every health field (esp. `health_check_host=127.0.0.1`); check passes with curl on .NET and busybox wget on alpine; a container that exits or 500s keeps the old one serving and the deploy shows the rollback summary; `health_check_enabled=false` turns a check off; 60 s + 18×10 s covers a cold .NET start with migrations; redeploy of an existing .NET server yields one "Update Dockerfile" commit listing the curl change |
| 0.5 | Count a real app's env rows per key split by `is_preview` (one twin each closes the duplicate-variables gap); whether deleting a production row deletes its twin; Coolify's row order; keys the old reconciler left only as a preview row |
| 0.6 | Monorepo Next.js at `apps/web` under a target at `apps` shows `base_directory=/apps/web`, `build_pack=dockerfile` and builds; a .NET server that was on nixpacks switches to the dockerfile build pack (port 8080) on its next deploy; an already-deployed SSR site keeps its switch through the sync |
| 0.7 | Railway service shows `dockerfilePath` and restart policy On Failure after a deploy and builds with the Dockerfile, including one explicitly set to RAILPACK/NIXPACKS; `serviceInstanceUpdate` accepts both fields alongside `rootDirectory` |
| 0.8 | On our own Coolify: whether `/logs` returns a stopped container's output, and whether `service_name` selects a compose service (and from which version) |
| 1.2 | With a real user OAuth token on a private repo: one GraphQL POST at a pinned SHA returns text for 40 `$eN String!` expressions; a nonexistent path or unknown SHA is `object: null` with no error; `Blob.text` keeps a leading BOM; a throttled token's 403 carries `x-ratelimit-remaining: 0` or `retry-after` and GraphQL's limit arrives as HTTP 200 with `errors[].type` RATE_LIMITED; a repo the token cannot see is HTTP 200 with `data.repository` null and NOT_FOUND on path `["repository"]`; a SAML/SSO-restricted repo gives FORBIDDEN on that path |
| 1.3 | Start the API against `docker compose` PostgreSQL (or `dotnet ef database update` on a scratch DB) and confirm `20261208184038_AddRepositorySnapshotsAndSpecOverrides` applies |
| 1.4 | Snapshot a real pnpm+Turbo monorepo and compare `RequestsSpent` (expect 3, GraphQL accepting a 25-expression batch); on a repo large enough to truncate, `git/trees/{sha}` without `recursive` lists only the top level and a top-level tree SHA with `recursive=1` lists that subtree |
| 1.6 | Optional: after a deploy that records a Dockerfile build on a wizard-created Coolify target, `coolifyGitBranch` is still in the stored ConfigJson and the branch-mismatch warning shows |
| 1.7 | A PostgreSQL unique-index violation on `repository_snapshots` surfaces as `DbUpdateException` and the re-query finds the other scan's row; `GET git/trees/{commitSha}` (non-recursive) answers 200 to a token that can read the repo and 404 to one that cannot |

## Log
- 2026-12-08 (`f5e5ff6`): Phase 0 complete — 0.2 and 0.8 done; 0.1, 0.3–0.7 blocked-live with boundary tests in. Final run on the integrated branch: backend 1488/1488 (baseline 1366), Railway GraphQL build 0 errors, frontend 147/147 (baseline 140). Docs: D10 and doc 13 §3.3 #1 marked fixed; CLAUDE.md test count corrected; two newly open gaps recorded (user Dockerfile `EXPOSE` port not pushed on deploy; Railway's detach still restores job-start values).
- 2026-12-08 (`b6db571`): Phase 1 items 1.1–1.9 landed — 1.1, 1.5, 1.6, 1.8, 1.9 done; 1.2, 1.3, 1.4, 1.7 blocked-live (real GitHub / PostgreSQL checks, none need Coolify or Hetzner). Final run on the integrated branch: backend 1951/1951 (Phase 0 end 1488), Railway GraphQL build 0 errors, frontend 147/147. Detection building blocks only; no consumer moved yet. GitHub rate limits now answer HTTP 429. Docs: CLAUDE.md test and migration counts, and the migration-chain gap narrowed to deployed apps (DeployAI's own chain is guarded in CI since 1.3).
