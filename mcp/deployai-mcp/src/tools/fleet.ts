import type { McpServer } from '@modelcontextprotocol/sdk/server/mcp.js';
import { z } from 'zod';
import type { DeployAIApiClient } from '../api/client.js';
import { viewFleetHealth } from '../monitoring/fleet.js';
import { registerTool } from './register.js';

/**
 * The signed-in user's apps, as the hourly sweep last found them. fleet_health and check_history
 * read recorded state and cost no provider calls; verify_project_now and sweep_now re-check live.
 */
export function registerFleetTools(server: McpServer, client: DeployAIApiClient): void {
  registerTool(
    server,
    'fleet_health',
    'Every app of the signed-in user and how its checks stood at the last sweep (hourly): failing ' +
      'apps first, then warnings, then apps that could not be checked, then healthy ones. "failed" ' +
      'means the app misbehaved; "inconclusive" means the check could not run — report them ' +
      'differently. Reads recorded state only; use verify_project_now for a fresh answer.',
    {
      only_problems: z
        .boolean()
        .optional()
        .describe('Hide passing and skipped checks (counts stay). Default true.'),
    },
    async (args) => viewFleetHealth(await client.getFleetHealth(), args.only_problems !== false)
  );

  registerTool(
    server,
    'check_history',
    'How one app\'s checks behaved over time, newest first — to tell a check that broke this ' +
      'morning from one failing for a week, or a flapping one.',
    {
      project_id: z.string().describe('The project UUID (from fleet_health or list_projects).'),
      check_id: z.string().optional().describe('One check, e.g. runtime.exceptions. Omit for all.'),
      limit: z.number().int().min(1).max(500).optional().describe('Entries to return (default 50).'),
    },
    async (args) =>
      client.getCheckHistory(
        String(args.project_id),
        args.check_id ? String(args.check_id) : undefined,
        Number(args.limit ?? 50)
      )
  );

  registerTool(
    server,
    'verify_project_now',
    'Re-check one app now (makes live calls to its URLs and provider) and return the outcome. ' +
      'Use after a fix instead of waiting for the hourly sweep.',
    {
      project_id: z.string().describe('The project UUID.'),
    },
    async (args) => client.verifyProjectNow(String(args.project_id))
  );

  registerTool(
    server,
    'sweep_now',
    'Queue a re-check of every app the signed-in user owns. Runs in the background and returns at ' +
      'once; read fleet_health a few minutes later.',
    {},
    async () => client.sweepNow()
  );
}
