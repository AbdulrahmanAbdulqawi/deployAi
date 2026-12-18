# DeployAI MCP

Architecture and tool reference for the DeployAI Model Context Protocol server in
`mcp/deployai-mcp/`. How to run it is in that folder's README; what agents are told is its
`INSTRUCTIONS.md`.

```mermaid
flowchart LR
  Client[MCP client] -->|stdio| MCP[deployai-mcp]
  MCP -->|REST + NDJSON, user's session| API[DeployAI.Api]
  API --> Coolify & Railway & Vercel
  API --> Fleet[Hourly sweep: ProjectCheckState]
```

## Design rules

1. **Thin adapter.** Every tool is an API call (plus, at most, shaping its answer for reading). No
   deployment logic lives here; anything an MCP tool would have to work out belongs in the API, where
   the web app gets it too.
2. **No provider access of its own.** The server holds only the user's DeployAI session. Provider
   tokens stay in DeployAI's store; Coolify, Railway and Vercel are reached only through the API.
3. **Nothing pasted, in either direction.** Sign-in is a loopback redirect (below), so no token
   passes through a chat. The reverse holds too: `missing_settings` drops the generated secret the API
   offers the Settings page, because a tool result lands in the transcript.
4. **Absence says which absence.** "Could not check" is reported as itself — `inconclusive` on a
   check, `could_not_check` in `deployai_status`, `readable: false` on `missing_settings` — never as a
   pass.
5. **Writes are labelled.** A tool that changes a live app or a repository says WRITES in its
   description and asks for the user's go-ahead.
6. **Poll, don't push.** MCP clients poll `get_deployment`; SignalR is for the web app.

## Sign-in

```mermaid
sequenceDiagram
  participant MCP as deployai-mcp
  participant B as Browser
  participant API as DeployAI.Api
  participant GH as GitHub
  MCP->>MCP: listen on 127.0.0.1:<random>/deployai/<nonce>
  MCP->>B: open /api/auth/github/login?loopback=http://127.0.0.1:<port>/deployai/<nonce>
  B->>API: login (loopback checked: http, loopback host, port, no query)
  API->>GH: authorize (loopback kept in the OAuth state)
  GH->>API: /api/auth/github/callback?code&state
  API->>B: redirect to the loopback with accessToken & refreshToken
  B->>MCP: GET /deployai/<nonce>?accessToken…
  MCP->>MCP: store in ~/.deployai/mcp-tokens.json, close the port
```

`AuthController.GitHubLogin` refuses anything that is not a bare loopback address
(`LoopbackRedirect`), and the address travels only in the state DeployAI issued, so a forged callback
cannot name its own destination. The nonce means a local process that guesses the port gets a 404.
`DEPLOYAI_ACCESS_TOKEN` / `DEPLOYAI_REFRESH_TOKEN` are still read if set (for unattended use), but are
no longer how a person signs in.

## Tool → endpoint map

| Tool | Endpoint |
|---|---|
| `deployai_status` | `GET /api/health`, `/api/health/db`, `/api/health/providers` (no sign-in) |
| `health_check` | `GET /api/health` |
| `mcp_auth` | loopback sign-in above |
| `fleet_health` | `GET /api/fleet/health` |
| `check_history` | `GET /api/fleet/projects/{id}/history?checkId&limit` |
| `verify_project_now` | `POST /api/fleet/projects/{id}/verify` |
| `sweep_now` | `POST /api/fleet/sweep` |
| `list_projects` / `get_project` | `GET /api/projects`, `/api/projects/{id}` |
| `project_health` | `GET /api/projects/{id}/health` |
| `service_status` | `GET /api/projects/{id}/services/{targetId}/status` |
| `runtime_logs` | `GET /api/projects/{id}/services/{targetId}/runtime-logs?lines` |
| `missing_settings` | `GET /api/projects/{id}/environment/missing?targetId&lines` |
| `create_coolify_app` | `POST /api/credentials/coolify/projects` (a new, undeployed Coolify application) |
| `create_project` | `POST /api/projects/from-plan` (deploys nothing; provisions the databases the repo needs) |
| `set_settings` | `POST /api/projects/{id}/environment/compose?targetId` — secrets only as `generate: true`, made in the MCP process |
| `delete_project` | `GET /api/projects/{id}` (name check), then `DELETE /api/projects/{id}?force` |
| `list_deployments` | `GET /api/projects/{id}/deployments?page` |
| `get_deployment` / `get_deployment_logs` | `GET /api/deployments/{id}`, `/api/deployments/{id}/logs?target` |
| `verify_deployment` | `POST /api/deployments/{id}/verify?scope` |
| `trigger_deployment` | `POST /api/projects/{id}/deployments` |
| `list_releases` | `GET /api/projects/{id}/releases` |
| `rollback_release` | `POST /api/releases/{deploymentTargetId}/rollback` |
| `resume_auto_deploy` | `POST /api/projects/{id}/auto-deploy/resume` |
| `publish_branch_check` / `publish` | `GET /api/projects/{id}/publish/branch-check`, `POST /api/projects/{id}/publish` |
| `list_github_repos` | `GET /api/github/repos` |
| `get_deployment_plan` | `GET /api/github/repos/{o}/{r}/deployment-plan?ref` |
| `scan_deployment_readiness` | `POST /api/github/repos/{o}/{r}/deployment-readiness` |
| `generate_deployment_setup` / `merge_deployment_setup` | `POST …/deployment-setup` (NDJSON), `…/deployment-setup/merge` |
| `generate_deployment_fix` / `generate_verification_fix` | `POST /api/deployments/{id}/targets/{t}/fix`, `…/verification-fix` (NDJSON) |
| `merge_deployment_fix` | `POST /api/github/repos/{o}/{r}/deployment-fix/merge` |
| `list_credentials` / `list_provider_projects` | `GET /api/credentials`, `/api/credentials/{id}/projects` |
| `coolify_inventory` / `coolify_infrastructure` | `GET /api/credentials/{id}/coolify/inventory`, `…/coolify/infrastructure` |
| `operator_fleet` | `GET /api/operator/fleet` (operators only) |
| `operator_failures` | `GET /api/operator/deployments/failures?since` (operators only) |
| `operator_jobs` | `GET /api/operator/jobs` (operators only) |

The operator routes answer 404 to anyone not in `Platform__OperatorUserIds`, so the client turns that
404 into `not_an_operator` with a plain sentence. They are status only: owner id and GitHub login,
check and failure classifications, job states; never another user's logs, settings, email or the
build output of a failed deploy.

`src/api/client.routes.test.ts` and its siblings assert each of these routes, methods and bodies.

## Streaming

Setup and fix tools read NDJSON (`started`, `log`, `complete`, `error`) and return
`{ progress, result }`; an `error` event becomes the tool's error. Timeout 45 minutes.

## Errors

API errors come back as the tool result with `isError: true` and the API's own code:

```json
{ "code": "deploy_running", "message": "A deploy of this app is running." }
```

## Not yet

- A setting cannot be removed: the API has no delete for one variable, so a "missing setting"
  scenario can only be staged on a fresh project, never by unsetting a key on a live one.
- `set_settings` decides "this is a secret" from the key name and from credentials in a URL. A
  secret under a harmless name (`MY_VALUE`) is still accepted as a literal.

- Railway and a user's own Coolify have no status source in `/api/health/providers`; they report
  `could_not_check`.
