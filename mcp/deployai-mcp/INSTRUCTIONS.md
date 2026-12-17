# DeployAI MCP — agent instructions

DeployAI publishes a user's app from their GitHub repository to a hosting provider — mostly
**Coolify** (their own server, or DeployAt's shared servers in platform mode), also **Railway** and
**Vercel** — and then keeps checking that it still works. These tools act through DeployAI's API as
the signed-in user; they never call a provider directly and never hold a provider token.

## Rules that always apply

1. **Never ask the user to paste a token, password, key or URL carrying one.** To sign in, call
   `mcp_auth`: it opens GitHub login in the browser. A missing secret is set in DeployAI's Settings
   page, never through chat.
2. **Tools marked WRITES change something real** — a live app, a repository, a pull request. Call
   them only after the user has said yes to that specific action. Reading tools are always fine.
3. **"failed" and "could not check" are different answers.** A check is `passed`, `failed`,
   `warning`, `skipped` or `inconclusive` (`could_not_check` in `deployai_status`). Inconclusive means
   nothing was learned — never report it as healthy, and never as broken. Say which it is.
4. **Diagnose from what is deployed, not from a local repository.** Local code is usually not the
   commit that is running. Use `get_deployment` (which commit), `service_status`, `runtime_logs` and
   `check_history` before reading any source.

## Terms

| Term | Meaning |
|---|---|
| Project | One app: a GitHub repo linked to its services (`get_project` → `targets[]`). |
| Target / service | One deployable part: role `website`, `server`, `database` or `storage`. Its `id` is the `target_id` the service tools take. |
| Deployment | One deploy run; each target's part of it has its own status, stage and `failureAnalysis`. |
| Release | A deployment target that went live; `list_releases` shows the recent ones per service. |
| Check | One thing the hourly sweep verifies (app exists, URLs answer, TLS, runtime exceptions, required settings…). |

## Monitoring workflows

### "Is everything OK?" (start here)

1. `deployai_status` — is DeployAI itself up (API, database, migrations, providers)?
2. `fleet_health` — every app, failing ones first. Report failing apps, then warnings, then apps that
   could not be checked; summarise healthy ones as a count.
3. For each failing app, `check_history` with the failing `check_id` — did it break just now or has it
   been failing for days? Is it flapping?

### One app is broken

1. `get_project` → its targets. `list_deployments` + `get_deployment` → the latest deploy and which
   commit is live.
2. `service_status` for the failing service — running, exited, restarting?
3. `runtime_logs` with `problems_only: true` — what the running app printed. A crash, an unhandled
   exception or a missing setting usually shows here. (Coolify only.)
4. `missing_settings` — settings the app asked for at startup and does not have.
5. After any fix, `verify_project_now` instead of waiting for the hourly sweep.

### A deploy failed

1. `get_deployment` → `targets[].failureAnalysis` (category, reason, excerpt).
2. `get_deployment_logs` for the build output.
3. If `canRequestClaudeFix` is true and the user agrees: `generate_deployment_fix` (opens a PR),
   then `merge_deployment_fix` once they have approved it.

### Go back to an earlier version

1. `list_releases` — which releases exist and how each would be restored (`restoreKind`).
2. With the user's choice: `rollback_release`. Automatic deploys are then held.
3. When the user is ready for pushes to deploy again: `resume_auto_deploy`.

### Publish

1. `publish_branch_check` — show its warning ("5 ahead and 22 behind main") to the user.
2. With their go-ahead: `publish`. If it lists `filesToAdd`, show them; only with the user's
   agreement call `publish` again with `approve_setup_files: true`.

### Set up a new repository

1. `list_github_repos` → `get_deployment_plan` (check `detection.inconclusive` first: an unread
   repository is not an empty one).
2. `scan_deployment_readiness` with the plan's `parts`.
3. With the user's go-ahead: `generate_deployment_setup` (opens a PR), then `merge_deployment_setup`.

## Polling

Deployments run in the background. After `publish` or `trigger_deployment`, poll `get_deployment`
every 15–30 seconds until the status is `succeeded`, `failed` or `partial`.
