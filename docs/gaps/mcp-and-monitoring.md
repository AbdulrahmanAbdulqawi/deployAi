# MCP server and monitoring

The DeployAI MCP server (`mcp/deployai-mcp/`) lets an agent ask DeployAI how DeployAt and every app
on it are doing. It was rebuilt on 2026-12-17 (`docs/mcp/work-plan.md`, items 1–19): sign-in through
a browser with nothing pasted, monitoring tools for one account, and a status-only operator view
across every user. This doc records what that work left unverified and what it found along the way.

## Unverified: the signed-in tools against a live API

Every tool is tested at the HTTP boundary (vitest, the route, method and body it sends), the operator
endpoints have integration tests through the real host, and an end-to-end run over stdio against the
local API (work-plan item 18) confirmed the tools that need no session, the first leg of the sign-in
redirect, and that every signed-in tool says "not signed in" plainly.

Not confirmed: what any signed-in tool returns from a real account. Two steps only a person can do:

1. Sign in once through `mcp_auth` (finish the GitHub login in the browser).
2. Restart the local API so it serves `/api/operator/*` (the process running during item 18 predated
   them), with the operator's user id in `Platform__OperatorUserIds`.

The loopback leg of the sign-in — GitHub calling back, DeployAI redirecting to `127.0.0.1` — is covered
by `GitHubLoopbackSignInTests` with GitHub faked, never by a real login.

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
