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
