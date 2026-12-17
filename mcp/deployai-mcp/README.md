# DeployAI MCP server

Lets an AI agent (Claude Code, Claude Desktop, Cursor, any MCP client) watch and operate DeployAI:
is DeployAI up, how is every app doing, why is this one failing, go back to the last good release,
publish. It is a thin adapter over the DeployAI API — every answer comes from DeployAI, which holds
the provider credentials; this server never sees one.

## Run it

Needs Node.js 18+ and a running DeployAI API.

```bash
cd mcp/deployai-mcp
npm install
npm run build
```

The repository's `.mcp.json` starts it for Claude Code. For another client:

```json
{
  "mcpServers": {
    "deployai": {
      "command": "node",
      "args": ["mcp/deployai-mcp/dist/index.js"],
      "env": { "DEPLOYAI_API_URL": "http://localhost:5000" }
    }
  }
}
```

`DEPLOYAI_API_URL` is wherever the API listens. If `deployai_status` says something answered 404
there, another program owns that port — point the URL at the API instead.

## Sign in

Ask the agent to call `mcp_auth`. It opens GitHub login in your browser and waits; when you finish,
DeployAI hands the session to the MCP server on a one-time local port. Nothing is copied or pasted.
The session is kept in `~/.deployai/mcp-tokens.json` and refreshed automatically; `mcp_auth` with
`force: true` signs in again.

## Tools

Tools marked ✎ change something real (a live app, a repository) and say so in their description; an
agent should call them only after you agree.

| Area | Tools |
|---|---|
| DeployAI itself | `deployai_status`, `health_check` |
| Every app | `fleet_health`, `check_history`, `verify_project_now`, `sweep_now` |
| One app | `list_projects`, `get_project`, `project_health`, `service_status`, `runtime_logs`, `missing_settings` |
| Deployments | `list_deployments`, `get_deployment`, `get_deployment_logs`, `verify_deployment`, `trigger_deployment` ✎ |
| Releases | `list_releases`, `publish_branch_check`, `rollback_release` ✎, `resume_auto_deploy` ✎, `publish` ✎ |
| Repositories | `list_github_repos`, `get_deployment_plan`, `scan_deployment_readiness`, `generate_deployment_setup` ✎, `merge_deployment_setup` ✎ |
| Fixes | `generate_deployment_fix` ✎, `generate_verification_fix` ✎, `merge_deployment_fix` ✎ |
| Connections | `list_credentials`, `list_provider_projects`, `coolify_inventory`, `coolify_infrastructure` |
| Operator (every user, status only) | `operator_fleet`, `operator_failures`, `operator_jobs` |
| Sign-in | `mcp_auth` |

What the agent is told about using them — workflows and rules — is [INSTRUCTIONS.md](INSTRUCTIONS.md).

## Develop

```bash
npm run dev    # rebuild on change
npm test       # vitest: every client call is asserted against the route it sends
npm start      # run the stdio server
```

Architecture and the tool → endpoint map: [docs/mcp/README.md](../../docs/mcp/README.md).
