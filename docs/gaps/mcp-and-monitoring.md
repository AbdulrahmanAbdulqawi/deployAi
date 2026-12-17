# MCP server and monitoring

The DeployAI MCP server (`mcp/deployai-mcp/`) lets an agent ask DeployAI how DeployAt and every app
on it are doing. It was rebuilt on 2026-12-17 (`docs/mcp/work-plan.md`, items 1–19): sign-in through
a browser with nothing pasted, monitoring tools for one account, and a status-only operator view
across every user. This doc records what that work left unverified and what it found along the way.

## The signed-in tools answered from a real account; the operator tools have not

Publishing DeployAt itself (2026-12-17) was watched through the MCP signed in as a real user:
`list_projects`, `list_credentials`, `get_deployment_plan`, `get_project`, `get_deployment`,
`get_deployment_logs`, `service_status`, `runtime_logs`, `coolify_inventory` and `trigger_deployment`
all answered from the live API. The `operator_*` tools were not run: the local API had no
`Platform__OperatorUserIds`.

The sign-in itself needed two workarounds, both still open:

- **The login link is never shown when the browser does not open.** `mcp_auth` opens it with the
  system handler and writes it only to the MCP's stderr, which no client shows; the first attempt timed
  out with nothing to click. The link had to be printed by a script that runs the same sign-in.
- **A finished sign-in is not picked up until the MCP restarts.** Tokens saved by another process are
  read only at startup, so the client had to reconnect the server before any signed-in tool worked.

The MCP also has no tool for a DNS connection's zones: whether a domain could be pointed had to be
asked of the API directly.

## An end-to-end test through the MCP stalled at three steps (closed and run live 2026-12-17)

Planning scenario tests driven entirely through the MCP showed it could read and deploy an app but
not make one, configure one or remove one: there was no tool for `POST /api/projects/from-plan`, for
writing a setting, or for `DELETE /api/projects/{id}`. Each stall meant finishing in the UI or in
Coolify by hand. The API already served all three; only the tools were missing. `create_project`,
`set_settings` and `delete_project` now exist (`src/tools/project-lifecycle.ts`), with
`create_coolify_app` (`POST /api/credentials/coolify/projects`) added once it turned out a new Coolify
project cannot be made without it — see the findings below.

Two choices in them are deliberate:

- **A secret never travels as a value.** `set_settings` refuses a literal for a secret-looking key or
  a URL with credentials in it, and `generate: true` makes a random value inside the MCP process, so
  it reaches the provider and DeployAI's encrypted store without passing through the conversation.
- **A delete names what it deletes.** `delete_project` takes `confirm_name` and compares it with the
  project before calling the API, so a stale or mistyped id removes nothing.

Still open: a setting cannot be removed (the API has no per-key delete), and the secret check guesses
from the key name.

### The live run, and what it found

Run on 2026-12-17 against the local API and the Homelab Coolify, on a throwaway app
(`deployat-test-go`, Coolify project `test`): `create_coolify_app` → `create_project` →
`set_settings` → `delete_project`. Every step did what it says. A plain setting and a generated secret
both reached the Coolify app (the secret stored as secret, its value never printed); a literal
`FOO_TOKEN` was refused with nothing written; a wrong `confirm_name` deleted nothing; the real delete
removed the Coolify application **and** its database and the DeployAI project, and left the shared
Coolify project `test` in place. Four findings:

- **On Coolify, "provider project" means an existing application.** `list_provider_projects` lists
  Coolify *applications*, and `from-plan`'s `providerProjectId` is an application uuid. The wizard
  makes a new application first and binds that; an agent following the API's naming would bind an app
  that already runs, and `delete_project` would later tear that app down. `create_coolify_app` exists
  for this, and both tool descriptions now say it — but the API's own naming still invites the mistake.
- **Creating a project provisions a real database whether or not it was asked for.**
  `CreateProjectAsync` calls `EnsureFromRepoAsync`, which provisions every database the repository is
  detected to need; `includePostgres: false` did not stop a Postgres being made on Coolify and wired
  into the server (and the server's config then reads `includePostgres: true`). That is the intended
  "DeployAI does it" behaviour, but the flag looks like an opt-out and is not one; nothing can create a
  project without its database.
- **The target config stores the Coolify project uuid under `railwayProjectId`.** A provider-named key
  holding another provider's value — the kind of name that gets read by the wrong branch.
- **`POSTGRES_URL` is listed as not secret.** The environment list's masking guess missed a connection
  string that carries the database password, while `DATABASE_URL` beside it was masked. The same app
  (Go) also received .NET-style `ConnectionStrings__Default` keys: the guessed key list, recorded under
  provisioning.

## `/api/health/db` is public and says too much

Found 2026-12-17 while building `deployai_status`. `HealthController`'s database check answers anyone,
with no session, and returns every applied migration's name, the pending ones, and a row count for
every table — `users`, `projects`, `provider_credentials`, `refresh_tokens`, `deployment_logs` and the
rest. On the live API that read: 1 user, 3 projects, 4 provider credentials, 21 refresh tokens.

That is a free inventory of DeployAt's size and schema for anyone who can reach the API. A health
check needs to say "the database answers and no migration is pending"; the names and counts belong
behind the operator gate (`/api/operator/*`). `deployai_status` reads only `status` and the pending
count, so narrowing the public answer costs the MCP nothing.

## Provider health checks nothing for Railway or Coolify

`GET /api/health/providers` reads Vercel's public status page and hard-codes the other two: Railway
is always `unknown` with no message, and Coolify always `self-hosted` ("check your instance
directly"). Neither is checked. `deployai_status` reports both as `could_not_check` rather than
passing them, so the MCP does not turn the absence into a green — but nothing tells an operator
whether DeployAt's own Coolify (platform mode, `Platform__CoolifyUrl`) is answering. That one is
DeployAt's to check: the startup write-check (plan 6.1) already proves the token can write; a cheap
read of `/api/v1/version` on each health call would say whether the instance is up now.

## Local port drift

`src/DeployAI.Api/Properties/launchSettings.json` and CLAUDE.md say the API listens on `:5000`; the
client's dev proxy (`client/proxy.conf.json`) targets `:5080`, which is where it actually runs. On the
machine this was found on, `:5000` belonged to an unrelated Docker container, so the MCP's first live
check got a 404 from the wrong program. `.mcp.json` defaults to `:5080`, and `deployai_status` now
says "another program may own this port" on a 404 — but the two files still disagree.
