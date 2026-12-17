# DeployAI MCP — extend, clean, and monitor (work plan)

Driven by a self-paced `/loop`. Each iteration: take the first unchecked item, do it fully
(code + tests, seen red first for bug fixes), tick it here with the commit hash, commit, stop.
When every box is ticked, the loop ends.

Decisions already made (2026-12-17, with Abdulrahman):
- Operator monitoring of **all users' apps**, built in two stages: per-account first, operator second.
- The operator view exposes **status only** (check states, deploy outcomes, failure classes, health
  summaries) — never another user's runtime logs or env values.
- Operator gate is `Platform__OperatorUserIds` (`PlatformOptions.IsOperator`); anyone else gets 404,
  exactly as `PlatformOperatorController` does.
- Sign-in must not require pasting a token or a token-bearing URL (CLAUDE.md standing rule).

Ground rules for every iteration:
- The working tree may hold other people's uncommitted edits. **Stage only the files this item
  touched** (`git add <paths>`), never `git add -A`; never revert, stash or reformat files you did not change.
- No push, no PR, no branch switch. Commit on the current branch.
- Backend: `dotnet build src/DeployAI.slnx` and the relevant `dotnet test --filter` must pass.
  MCP: `cd mcp/deployai-mcp && npm run build && npm test` must pass.
- Follow CLAUDE.md conventions (enums over strings, comments carry the incident, tests ship with behaviour).
- If an item is blocked (needs a decision, a credential, or a running provider), write why under it,
  mark it `[~]`, and move on; report blocked items at the end.

## Stage 1 — per-account, works for any signed-in user

- [x] 1. Install and build: `npm install`, `npm run build`, `npm test` in `mcp/deployai-mcp`; fix
      anything that no longer compiles against the current SDK. Add `dist/` and `node_modules/` to
      `.gitignore` if not ignored. — done: builds clean on the current SDK, 13/13 tests pass; `dist/` and `node_modules/` were already ignored. Ticked in the commit that adds this plan.
- [x] 2. Clean up: one shared `deploymentPlanPartSchema` (currently duplicated in `github.ts` and
      `setup.ts`); check every `types.ts` shape against the current API responses and fix drift;
      rewrite tool descriptions that still say "Vercel frontend + Railway backend" or "auto-classify".
      — done in `b6b47d2`. Left out on purpose: `deployAnyway` on trigger, which overrides a stop the
      user must choose (D-I); not something an agent should set.
- [x] 3. Loopback sign-in (backend): `AuthController` accepts an optional loopback return address on
      `github/login` (only `http://127.0.0.1:<port>/…` or `http://localhost:<port>/…`, carried in the
      OAuth state, never trusted from the callback) and redirects tokens there instead of the SPA.
      Unit + integration tests, including one proving a non-loopback address is refused.
      — done in `7ffcea8`; `GET /api/auth/github/login?loopback=…`. Tests seen red first (8/10).
      Note for later iterations: a DeployAI.Api someone else started locks `bin/`; build tests with
      `--artifacts-path src/DeployAI.Tests/bin/isolated` (inside the repo, or the architecture tests
      cannot find the source).
- [x] 4. Loopback sign-in (MCP): `mcp_auth` starts a one-shot listener on a random localhost port,
      opens the login URL, receives the tokens, stores them, closes. Remove the `access_token`,
      `refresh_token` and `callback_url` parameters. Tests for the listener.
      — done in `f8fbbb6`. `DEPLOYAI_ACCESS_TOKEN`/`_REFRESH_TOKEN` env vars still read (a store,
      not a paste); item 11 should stop documenting them as the way in. Not yet tried against a
      running API in a real browser — item 18.
- [x] 5. Platform status tool `deployai_status`: `/api/health`, `/api/health/db`,
      `/api/health/providers` in one answer, each part saying ok / failed / could-not-check.
      — done in `c42b680`; run live against the local API (on :5080 here, not :5000): overall ok.
      Found on the way, for item 19: `/api/health/db` is unauthenticated and returns migration names
      and row counts for every table — more than an uptime monitor needs; and provider health checks
      nothing for Railway or Coolify (hard-coded "unknown" / "self-hosted").
- [x] 6. Fleet tools: `fleet_health` (failing first; failed vs inconclusive kept apart),
      `check_history`, `verify_project_now`, `sweep_now`.
      — done in `685312f`. Boundary-tested only; live run needs sign-in (item 18).
- [x] 7. Service tools: `service_status`, `runtime_logs` (`/api/projects/{id}/services/{targetId}/…`),
      `project_health`.
      — done in `2b98ba4`; `runtime_logs` has a `problems_only` filter. Boundary-tested; live in item 18.
- [x] 8. Release tools: `list_releases`, `rollback_release`, `publish_branch_check`, `publish`
      (writes clearly labelled as writes in their descriptions).
      — done in `3f0b050`, plus `resume_auto_deploy` (a rollback holds pushes). Boundary-tested; item 18
      must not call the writes against real apps.
- [x] 9. Config tools: `missing_settings` (`/environment/missing`), `coolify_infrastructure`.
      — done in `5391a51`; `missing_settings` strips the API's generated `suggestedValue` secret.
- [x] 10. Client tests (vitest) for every new client method: request built, response parsed.
      — done in `4c4602b`: every client method, old and new, now has a boundary test (63 tests).
- [x] 11. Rewrite `INSTRUCTIONS.md` and `README.md` for the current product (Coolify, compose,
      platform mode, releases, fleet), monitoring workflows first. Update `docs/mcp/README.md`
      and `docs/mcp/mcp.json.example`.
      — done in `a47c0e2`.
- [x] 12. Add a project `.mcp.json` launching `node mcp/deployai-mcp/dist/index.js` with
      `DEPLOYAI_API_URL=http://localhost:5000` and no secrets.
      — done in `769db15`, defaulting to :5080 (the dev proxy's target, where the API runs); overridable
      by `DEPLOYAI_API_URL`. Run over stdio: 35 tools, `deployai_status` ok. For item 19: the
      :5000 in launchSettings.json and CLAUDE.md disagrees with the proxy's :5080.

## Stage 2 — operator view across all users (status only)

- [x] 13. `GET /api/operator/fleet`: every user's projects with owner (id + GitHub login only),
      project health status, per-check counts and failing checks; sorted failing first. 404 for
      non-operators. Integration tests: operator sees two users' projects; non-operator gets 404.
      — done in `9fb47d7` (`OperatorController`); failing, warning and inconclusive checks are listed with
      `since`; 3 integration tests, red first; full suite 5541 passed.
- [x] 14. `GET /api/operator/deployments/failures?since=`: recent failed/partial deployments across
      all users with failure classification, no log lines. Same gating and tests.
      — done in `957e283`; default window 7 days, cap 200; error excerpt and referenced files withheld.
- [x] 15. `GET /api/operator/jobs`: Hangfire state (failed jobs, last run of
      `ProjectHealthMonitorJob` and `EnvironmentDriftCheckJob`, stuck `in_progress` deployments older
      than the stale window). Same gating and tests.
      — done in `dfcaa0b`; every recurring job Program.cs registers is named even when missing.
- [x] 16. MCP tools `operator_fleet`, `operator_failures`, `operator_jobs`, each answering
      "not an operator" plainly on 404. Client tests.
      — done in `9771bf0`; 38 tools; operator tools added to both READMEs.
- [x] 17. Instructions: an "operator morning check" workflow in `INSTRUCTIONS.md`.
      — done in `4c45ffa`.

## Finish

- [~] 18. End to end against the local API (`docker compose up -d`, `dotnet run`): every read tool
      called once; record what each returned or why it could not run. Do not trigger deploys,
      rollbacks or merges against real apps.
      — run 2026-12-17 over stdio against http://localhost:5080 (API process started 16:30):
        - `initialize`: instructions sent (incl. the operator morning check); 38 tools listed, the 9
          that change things labelled WRITES.
        - `deployai_status`: ok — API ok, database ok (33 migrations, none pending), Vercel ok,
          Railway and Coolify could_not_check (no status source; finding for item 19).
        - `health_check`: ok.
        - Sign-in, first leg: `/api/auth/github/login?loopback=http://127.0.0.1:…` → 302 to GitHub
          carrying only client id and state; a non-loopback address → 400.
        - The 13 signed-in read tools (list_projects, get_project, fleet_health, check_history,
          project_health, list_deployments, list_releases, publish_branch_check, list_github_repos,
          list_credentials, operator_fleet, operator_failures, operator_jobs): each answered
          `not_authenticated` with "Call mcp_auth … Never paste a token" — the no-session path works.
      **Blocked** for their real answers, on two things only a person can do:
        1. Sign in once: call `mcp_auth` (Claude Code, this repo's `.mcp.json`) and finish the GitHub
           login in the browser. Nothing is pasted; the session lands in ~/.deployai/mcp-tokens.json.
        2. Restart the local API: the running process predates `OperatorController` (9fb47d7) and
           answers 404 on /api/operator/*, which the tools would report as "not an operator". Its
           user's id must also be in `Platform__OperatorUserIds` for the operator tools.
      Then call each read tool once more and replace this block with what they returned.
- [x] 19. Update CLAUDE.md (paths table mentions `mcp/`; known gap for anything left unverified)
      and remove this plan's unchecked items or mark the plan done.
      — done in `f9ccdc9`; gaps in `docs/gaps/mcp-and-monitoring.md`.

## Status: done (2026-12-17)

Every item is ticked except 18, which is blocked on a person: sign in once through `mcp_auth`, and
restart the local API so it serves `/api/operator/*`. Then rerun the read tools and record their
answers under item 18. The findings this work turned up are CLAUDE.md known gaps under
"MCP server & monitoring".
