import type { McpServer } from '@modelcontextprotocol/sdk/server/mcp.js';
import type { DeployAIApiClient } from '../api/client.js';
import { readPlatformStatus } from '../monitoring/platform-status.js';
import { registerTool } from './register.js';

export function registerHealthTools(server: McpServer, client: DeployAIApiClient): void {
  registerTool(
    server,
    'deployai_status',
    'Is DeployAI itself working? One answer covering the API, its database (connection and ' +
      'pending migrations) and each hosting provider. Every part is ok, warning, failed or ' +
      'could_not_check — could_not_check means nothing was learned, never a pass. Needs no sign-in.',
    {},
    async () => readPlatformStatus(client.getApiUrl(), (path) => client.probe(path))
  );

  registerTool(
    server,
    'health_check',
    'Bare liveness: does the DeployAI API answer at all? Prefer deployai_status. Needs no sign-in.',
    {},
    async () => client.health()
  );
}
