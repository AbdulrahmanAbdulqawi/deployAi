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
| 0.1 Never overwrite a user's Dockerfile | blocked-live | `8cda7e0` | Generated Dockerfiles carry `GeneratedDockerfile.Marker`; each deploy classifies the file (absent / marked / old unmarked DeployAt output / user's) and regenerates only DeployAt's, building from a user's file unchanged with a deploy-log notice. The `EXPOSE` port push and earlier-stage `EXPOSE` were closed in 1.15 and 1.12. Not done: template and Claude-generated Dockerfiles carry no marker (now treated as the user's). Live check: a hand-written Dockerfile gets no commit and is built; a legacy generated one gets exactly one "mark it as generated" commit |
| 0.2 Settings panel merges, folder pick per target | done | `5c582e8` | Unmodelled keys (`coolifyGitBranch`, `coolifyBuildPack`) were dropped on any `ToJson` round-trip until 1.6; Coolify targets have no folder picker yet |
| 0.3 Pin and reset the commit on Coolify | blocked-live | `5767098` | PATCH `{git_branch, git_commit_sha}` before `/deploy`, `{git_commit_sha: "HEAD"}` in a finally; restore pins the old SHA and `CommitPinReleaseJob` releases it. The deployment adopts the commit of a Dockerfile DeployAt writes mid-deploy (its `GitCommitMessage` still names the trigger commit; one SHA per deployment, not per target). Not done: serialising overlapping deployments per app. Live check: Coolify accepts `git_commit_sha` (incl. `HEAD`) for nixpacks/dockerfile/compose apps and builds the pinned SHA; releasing after a terminal status does not change the build |
| 0.4 Health checks on for non-compose Coolify apps | blocked-live | `f5e5ff6` | Config sync sends `health_check_enabled` every non-compose deploy: on (GET, http, host 127.0.0.1, start 60 s, interval 10 s, timeout 5 s, 18 retries) only for an image DeployAt generated and the target builds from — .NET on `/api/v1/health` when the entry project's `Controllers/HealthController.cs` routes it anonymously at the pinned commit and Program.cs/AllowedHosts would not refuse it, SSR/static on `/` — otherwise off with one deploy-log line naming which absence (none, unreachable, could not read, step failed, could not confirm, not DeployAt's image). Generated .NET runtime image installs curl (alpine stages use busybox wget). Update commits to a generated Dockerfile now list the changed instructions. `DeploymentFailureAnalyzer` reports Coolify's health rollback as "never became healthy, previous version still serving". Not done: compose, user Dockerfiles, Nixpacks/static build pack and Node servers stay ungated; framework defaults (`MapHealthChecks`), route-prefix conventions and env-var `AllowedHosts` are not read; project status after a health rollback is not revisited. Live check: Coolify accepts every field (esp. `health_check_host`); the check passes with curl on .NET and busybox wget on alpine; a container that exits or 500s keeps the old one serving; `false` turns off a previously-on check; 4-minute window suffices for a cold .NET start with migrations |
| 0.5 Env read honours `is_preview` | blocked-live | `41e4ccc` | `ListEnvVarsAsync` returns production rows only; reconcile groups by (key, `is_preview`) so it no longer deletes twins (or, when the twin was listed first, the production row); upsert returns the row in the scope it wrote. Live check: count a real app's env rows per key split by `is_preview`; whether deleting a production row removes its twin; Coolify's row order; any key the old reconciler left only as a preview row. Promotion can leave a stale second preview twin (preview scope only) |
| 0.6 SSR base directory no longer reverted | blocked-live | `e48cbfa` | New `buildContextDirectory` field (DD-3) records where DeployAt's Dockerfile build runs; the config sync sends it as `base_directory` only for a dockerfile build pack. SSR provisioner persists it via `DeployTargetConfigStore`; the .NET server step records its generated Dockerfile (D9) unless the scan found the user's own. Also fixed: `DetachDeployTargetChanges` restored job-start values, so no in-memory provisioner write ever reached the sync (Railway's own `DetachAllDeployTargetChanges` had the same bug until 1.6). A settings change to root, service dir or `dockerfilePath` drops the build context. `FixBuildPlanResolver`'s absolute `/Dockerfile` combine fixed in 1.6. The sync's build/install/start/publish fields for a Dockerfile build were dropped in 1.18. Live check: monorepo Next.js at `apps/web` under `apps` builds; existing .NET servers on nixpacks switch to the dockerfile build pack on their next deploy |
| 0.7 `railway.toml` settings moved to Railway's API | blocked-live | `9346a6a` | `dockerfilePath` + `restartPolicyType: ON_FAILURE` sent via `serviceInstanceUpdate` every deploy; no `builder` sent (committed schema has no DOCKERFILE). Live check: a service explicitly set to RAILPACK/NIXPACKS builds from the Dockerfile. Restart policy overwrites a user-chosen one each deploy; a user's own `railway.toml` is now silently un-repairable by the fix flow |
| 0.8 Stale docs and comments corrected | done | `da7c39a` | Coolify-project gap closed (7b23dff) and the `IProviderDataServiceInspection` claim corrected; migration count 14; runtime-logs limits restated per Coolify version (DeployAI never sends `service_name` nor reads the version); rollback comment/message say DeployAI, not Coolify, lacks it. Unconfirmed: which Coolify version made `/logs` read stopped containers. Still stale: CLAUDE.md's test-count line |

## Phase 1 — One snapshot, one detection result
in-progress — items 1.1–1.18 landed 2026-12-08. Detection is complete for Node and .NET (contracts, snapshot and cache, workspace map, detectors, explicit Dockerfile/compose evidence, `DetectionPipeline`, overrides, `DetectionService` with a persisted per-target unit binding). Two deploy-time consumers moved onto it (1.16 .NET server Dockerfile, 1.17 SSR/static website build), both at the pinned SHA; every other answer in D1–D20 is still live.

Remaining for a later run: Phase 1 work left after 1.10–1.18, roughly in this order:

**Explicit-config tier, part 2:**
- Procfile `web:`/`worker:`/`release:` (release is recorded as a pre-deploy command).
- `render.yaml`, `railway.json`/`railway.toml`, `deployat.json`, read as read-only tier-5 evidence by extending the ExplicitConfigResult contract from 1.12.
- The pipeline applies them, and contradictions with detected evidence raise ambiguities (§6.1 step 11c).
- Fixtures 15, 31, 35.

**Overrides that need re-mapping:**
- `Solution` (re-run DotnetWorkspaceMapper with the chosen solution).
- `angularProject` (needs its SpecOverrideFields entry).

**Detectors for other ecosystems:**
- Python, Go and Rust detectors.
- `go.work`, uv and Cargo workspace mappers.
- Fixture 10 (ClientApp nested inside a web csproj).

**SpecOverride service and wizard:**
- The service plus PUT/DELETE endpoints, field by field, with the fingerprint at set time.
- The 'repository changed since you chose this' notice.
- Wizard evidence display ('because angular.json') and ambiguity questions with a folder picker, plus a Coolify folder picker.
- Fold `MergeUpdate`'s `buildContextDirectory`/`detectionUnitPath` clearing into per-field overrides.

**Coolify config sync:**
- ~~Build the sync request from the bound unit's `Builder` / `BuildContext` / `DockerfilePath` directly~~ — 1.22.
- ~~Wire `coolifyBuildPack` into the sync or retire it in favour of `Builder`~~ — 1.22 retired it at the sync.
- Follow-ups to 1.22: a Nixpacks unit build moves base_directory to the unit's WorkingDirectory but keeps the target's own commands (make it all-or-nothing); a stored port beats a user Dockerfile's `EXPOSE`; a declined unit build reaches only the server log, not the deploy log; `FullyReadBuildContextConfidence` (0.9) is defined twice, in `CoolifyUnitBuild` and `DeploymentOrchestrator` — define it once beside `BuildContextResolver`.
- `CoolifyManagementController` creation from the unit.

**Remaining consumers to move:**
- RepositoryClassifier and the deployment-plan, build-profile, server-build-profile, database-requirements and env-schema endpoints; Website/ServerBuildProfileDiscovery.
- RequiredConfigurationCheck, ObjectStorageAutoProvisioner, RailwayDatabaseProvisioningService, DockerBuildEnvironmentResolver/Railway docker.
- RepositoryGraphScanner, SingleOriginGraphBuilder, FixBuildCommandResolver.
- Then delete D1–D20.
- Add the architecture test that fails if code outside the pipeline asks IGitHubService a layout question.

**Follow-ups to 1.16 and 1.17:**
- Delete or retire an orphaned generated Dockerfile when the build context moves.
- Generate workspace-context SSR images for pnpm/Turbo members.

**Remaining Phase 1 deliverables:**
- The full fixture corpus: the 38 shapes plus layouts A–F.
- Static preflight: COPY sources, entry project and build context exist in the snapshot.
- Snapshot retention: prune by LastUsedAt.
- Tarball escalation, with a size cap, for source-wide scans.

**Open minor review items:**
- `Lookup` answers Unreadable for the root of a truncated subtree.
- The ref-not-found message may blame the ref when access was lost.
- The truncation fallback has no request cap, and a fully recovered fallback still reads as truncated.
- The Nx plugin-config lookup ignores truncation.
- The `OutputDirectory` slug switch is not data-driven.
- Literal-BOM comparisons in `GitHubService.cs:370` and `DatabaseRequirementDetector.cs:332`.
- `CommitSha` length 40 is too short for SHA-256 repositories.

**Live checks carried:**
- 1.2 (real OAuth GraphQL batch and rate-limit shapes).
- 1.15–1.18 Coolify checks, as stated in each spec.

**Phase 0 leftovers still open** (kept from the previous run's list):
- An app created with Coolify's `is_static=true` and later moved to a Dockerfile keeps the flag, so Coolify wraps the image in nginx over `publish_directory` and routes port 80 (coolify-api.md §7.16, found in 1.18). The sync should send `is_static: false` for a Dockerfile build.
- A server whose Dockerfile path the scan recorded (root build context, `api/Dockerfile`) still runs the legacy .NET provisioner against `<rootDirectory>/Dockerfile` when detection is not used: with no file there it commits a generated root Dockerfile that Coolify never builds, and re-pins the deploy to that commit (1.15 review). The port is read from the scan's file since 1.15.
- Two deployments of one app are still not serialised and can race on its commit pin.

Review findings carried forward (minor, open): `Lookup` answers Unreadable instead of Directory for the root of a truncated subtree; the ref-not-found message may blame the ref when access was lost; the per-directory truncation fallback has no request cap; a fully recovered fallback still reads as truncated everywhere; the Nx plugin-config lookup ignores truncation; the `OutputDirectory` slug switch is not data-driven; `GitHubService.cs:370` and `DatabaseRequirementDetector.cs:332` still compare against an invisible literal BOM. From 1.10 (`DetectionOverrides`): deploy=false on one candidate of a multi-candidate deploy question drops the whole question instead of narrowing it; deploy=false on a unit that is present but no longer deployable does not silence that unit's other overrides, so the user is asked about a unit they chose not to deploy; an out-of-range port's Inconclusive reason embeds the raw `ArgumentOutOfRangeException` message (parameter name, newline); a role override closes only role questions keyed on that unit, not a shared competing-role question naming it as a candidate (research §6.1 step 11(a)); role and deploy overrides carry no evidence, so 'your repository changed since you chose this' can never be reported for them. From 1.12 (explicit-config readers): compose port ranges (`3000-3002:3000-3002`) and long-syntax `- target:` ports are dropped without a note, reading as "declares no ports"; an absolute compose `build:` context reads as "does not exist" rather than "outside the repository"; `Presence` checks tree existence, so a listed-but-TooLarge COPY source counts as present (untested), and a snapshot `Truncated` with no `TreeTruncated` entry would add no unseen-region reason (cannot happen with today's snapshot service); only a file named exactly `Dockerfile` is read, not BuildKit's lowercase `dockerfile`. From 1.13 (`DetectionPipeline`): a Python or other undetectable app beside a detected website raises no reason or question, so 'found a server DeployAt cannot handle' reads as 'there is no server' (an inconclusive reason would make the whole result inconclusive, and an ambiguity could not be dismissed by deploy=false on a non-deployable unit; needs a decision); a user Dockerfile with no readable EXPOSE makes the whole result inconclusive though the port falls back to the detector's (spec merges every ExplicitConfig reason; port-only gaps may belong as ambiguities); a compose plan cannot survive a user's opt-in of a member detection did not cover, because the result keeps only ComposePath, not its services; one unreproduced 2-failure full-suite run during review (13 later runs green). From 1.11 (`DotnetUnitDetector`): a working directory that fails to normalise falls back to the repository root instead of Inconclusive; a listed-but-unread HealthController gives a HealthPath reason saying the listing could not show it; the StartCommand assembly path is unquoted. From 1.14 (`DetectionService`): `CryptographicException` and an HttpClient-timeout `TaskCanceledException` escape as exceptions instead of a FailureReason; a binding made by fallback rule (c) or (d) is stored and then outranks a later exact root match; two compatible units in one folder resolve to the first silently; changing `composeServerDirectory` does not clear `detectionUnitPath`; the ambiguity message says 'Choose which one it deploys.' with no picker; `RepositorySnapshotCacheTests` leaves derived factories undisposed (the teardown flake fixed for 1.14's own tests could recur). From 1.15: an unreadable pinned SHA on the website path is reported only in the server log. From 1.16: `EnsureDockerfileForUnitAsync` reports a decline through an optional callback, so Moq setups must include `It.IsAny<Action<string>?>()`; `FullyReadBuildContextConfidence` (0.9) is hand-synced with `BuildContextResolver`. From 1.17: the unit's `npm ci` replaces the generator's `npm ci || npm install` fallback (a test pins the new value); every website deploy now pays a full repository read for detection; the reason detection was not used reaches only the server log; detection's `cra` slug is not in the inline-env framework list (pre-existing); non-npm package managers are not used in the image. From 1.18: explicit nixpacks no longer wins while a Dockerfile build is recorded; a user returns to Nixpacks only by changing the Dockerfile path, which no test covers together with an explicit pack. Closed by 1.12: `ResolveExposedPort` now inherits EXPOSE through `FROM <earlier stage>` (the Visual Studio template's `FROM base AS final` reads 8080). Closed by 1.10: the `AccessToken` printed by `RepositorySnapshotRequest.ToString()`, the unescaped separator in `EvidenceFingerprint`, `OverrideApplication.Apply` throwing on a stored value that no longer parses, and the detection cache key ignoring overrides (only the override-free result can be stored).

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
| 1.10 DetectionOverrides and the pipeline version contract | done | `6915636` | Closes the 1.1 review findings (token masked in `ToString`, length-prefixed `EvidenceFingerprint`, unparseable stored value → Inconclusive); pure `DetectionOverrides.Apply`; `IDetectionPipeline.Version` and `Detect(s, o) == Apply(Detect(s, []), o)`; the store refuses to cache an override-shaped result |
| 1.11 .NET unit detector | done | `87a0170` | `DotnetUnitDetector`: role, framework, runtime, publish/start commands (relative to the working directory, D7), port and health path from `CsprojFacts`, each with evidence; an unread csproj is Inconclusive, never a library. Adds `RepositoryPath.RelativeTo` |
| 1.12 Explicit-config tier, part 1 | done | `8acc3a2` | `ExplicitConfig.Read`, `DockerfileEvidenceReader` (build context judged by COPY sources in the snapshot, D8/D12), `ComposeEvidenceReader` (contexts resolved against the compose file, D13); `ResolveExposedPort` inherits `EXPOSE` through `FROM <stage>`. Procfile and render/railway/deployat files are part 2 |
| 1.13 DetectionPipeline | done | `577f794` | Workspace map + Node/.NET detectors + explicit config + build context → `DeployableUnit`s, plan shape (`DetectionPlan.Choose`, chosen again after overrides), ambiguities and inconclusiveness. Dev-container, examples-style and orphan Dockerfiles stay out of the plan unless opted in. Version 1 |
| 1.14 DetectionService and per-target unit binding | done | `98221c5` | Detection at a ref for a project with its overrides; the raw result is cached via `SaveDetectionAsync`, overrides applied after; memoised per (project, ref) per scope; `detectionUnitPath` bound by role (never provider) and written only when it changes; `MergeUpdate` clears it when the app moves. Also fixed an undisposed test host that made the suite flaky |
| 1.15 Website reads at the pinned SHA; user Dockerfile `EXPOSE` routed | blocked-live | `93d9e44` | SSR/static build reads package.json/lockfile at the deployment's SHA; every Coolify server deploy reads the scan's Dockerfile at the built commit and routes to its `EXPOSE`, with a deploy-log line for no-EXPOSE / not-in-commit / could-not-read. Live check in the backlog |
| 1.16 .NET server Dockerfile from the bound unit | blocked-live | `58c4a69` | First consumer: detection at the pinned SHA; a .NET unit with a Detected/UserSet context gets its Dockerfile from the snapshot csproj, placed beside the project when `<buildRoot>/Dockerfile` belongs to another app; declines are logged and fall back to the configured folders. Orphaned generated Dockerfile on a context move is not deleted |
| 1.17 SSR/static website build from the bound unit | blocked-live | `d242cf4` | Second consumer: app directory, framework, output and commands come from a Website unit at the pinned SHA; config values win; workspace members still build from their own directory with a deploy-log notice; otherwise the legacy path runs unchanged |
| 1.18 Coolify sync: no Nixpacks fields for a Dockerfile build; safe build-pack precedence | blocked-live | `28ba851` | A dockerfile build pack omits build/install/start/publish; precedence is compose → recorded DeployAt Dockerfile build → explicit pack → Dockerfile path → static → nixpacks (create form unchanged). Coolify source confirms stale commands are ignored; found `is_static` leftover (coolify-api.md §7.16) |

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
| 1.15 | A Coolify .NET server whose scan-recorded Dockerfile is `api/Dockerfile` with `EXPOSE 5000`: after one deploy `ports_exposes` is 5000, the app serves, the deploy log says "Routing traffic to port 5000 …", and a separate root Dockerfile does not change it. A website pinned to an older SHA builds from that SHA's package.json. GitHub's contents API returns a file at a full commit SHA |
| 1.16 | A repo with a root frontend Dockerfile and a .NET API referencing `../../shared/Lib`: Coolify gets `base_directory` `/` and `dockerfile_location` `/src/Api/Dockerfile`, the generated file is committed at `src/Api/Dockerfile`, the root Dockerfile is untouched and the log explains the placement; Coolify builds a `dockerfile_location` below base_directory. A Mirqab-shaped app gets no commit and keeps building |
| 1.17 | Monorepo Next.js at `apps/web` under a website target at `apps`: `base_directory` `/apps/web`, `dockerfile_location` `/Dockerfile`, the pinned SHA builds, the bundle carries the real `NEXT_PUBLIC_API_URL`, and ConfigJson keeps `detectionUnitPath` `apps/web` and `buildContextDirectory` `/apps/web` |
| 1.18 | An app that held Nixpacks commands builds from its Dockerfile unaffected after one sync; an app created on the static build pack and moved to a Dockerfile — confirm the `is_static` nginx wrap on port 80 (§7.16) and that sending `is_static: false` clears it |
| 1.22 | A Coolify app whose user Dockerfile at `apps/api/Dockerfile` COPYs `packages/shared` builds after one sync with `base_directory` `/` and `dockerfile_location` `/apps/api/Dockerfile`, and the deploy log says "Coolify builds apps/api/Dockerfile from the repository root, because …"; an app created static and moved to a Dockerfile serves on its EXPOSE port after the sync sends `is_static: false` |

## Log
- 2026-12-08 (`f5e5ff6`): Phase 0 complete — 0.2 and 0.8 done; 0.1, 0.3–0.7 blocked-live with boundary tests in. Final run on the integrated branch: backend 1488/1488 (baseline 1366), Railway GraphQL build 0 errors, frontend 147/147 (baseline 140). Docs: D10 and doc 13 §3.3 #1 marked fixed; CLAUDE.md test count corrected; two newly open gaps recorded (user Dockerfile `EXPOSE` port not pushed on deploy; Railway's detach still restores job-start values).
- 2026-12-08 (`b6db571`): Phase 1 items 1.1–1.9 landed — 1.1, 1.5, 1.6, 1.8, 1.9 done; 1.2, 1.3, 1.4, 1.7 blocked-live (real GitHub / PostgreSQL checks, none need Coolify or Hetzner). Final run on the integrated branch: backend 1951/1951 (Phase 0 end 1488), Railway GraphQL build 0 errors, frontend 147/147. Detection building blocks only; no consumer moved yet. GitHub rate limits now answer HTTP 429. Docs: CLAUDE.md test and migration counts, and the migration-chain gap narrowed to deployed apps (DeployAI's own chain is guarded in CI since 1.3).
- 2026-12-08 (`28ba851`): Phase 1 items 1.10–1.18 landed — 1.10–1.14 done; 1.15–1.18 blocked-live (Coolify checks). Final run on the integrated branch: backend 2203/2203 (1.9 end 1951), Railway GraphQL build 0 errors, frontend 147/147. Detection pipeline, overrides and `DetectionService` complete for Node and .NET; first two deploy-time consumers (.NET server Dockerfile, SSR/static website build) moved onto the bound unit at the pinned SHA; Coolify sync stops sending Nixpacks fields for Dockerfile builds. Docs: CLAUDE.md test count; user-Dockerfile `EXPOSE` gap closed (1.12, 1.15); `is_static` gap opened; build-context gap narrowed.
