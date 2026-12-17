import type { McpServer } from '@modelcontextprotocol/sdk/server/mcp.js';
import { z } from 'zod';
import type { DeployAIApiClient } from '../api/client.js';
import { viewMissingSettings } from '../monitoring/missing-settings.js';
import { registerTool } from './register.js';

export function registerConfigTools(server: McpServer, client: DeployAIApiClient): void {
  registerTool(
    server,
    'missing_settings',
    'Settings a running app asked for in its own startup output and does not have (e.g. a ' +
      'connection string or signing key it failed on). readable false means the output could not be ' +
      'read — say so, never "nothing missing". Values are never returned: canGenerateValue means ' +
      'DeployAI can generate one in its Settings page. Never ask the user to paste a secret.',
    {
      project_id: z.string().describe('The project UUID.'),
      target_id: z.string().describe('The service: a target id from get_project (targets[].id).'),
      lines: z.number().int().min(1).max(2000).optional().describe('Output lines to read (default 200).'),
    },
    async (args) =>
      viewMissingSettings(
        await client.getMissingSettings(String(args.project_id), String(args.target_id), Number(args.lines ?? 200))
      )
  );

  registerTool(
    server,
    'coolify_infrastructure',
    'The servers, projects and GitHub Apps a Coolify connection can see, and which server and ' +
      'GitHub App a new app would get by default. Read-only. For a platform connection (DeployAt\'s ' +
      'own servers) only the user\'s server is shown.',
    { credential_id: z.string().describe('The Coolify connection id (see list_credentials).') },
    async (args) => client.getCoolifyInfrastructure(String(args.credential_id))
  );
}
