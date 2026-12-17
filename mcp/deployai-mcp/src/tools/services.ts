import type { McpServer } from '@modelcontextprotocol/sdk/server/mcp.js';
import { z } from 'zod';
import type { DeployAIApiClient } from '../api/client.js';
import { filterRuntimeLogs } from '../monitoring/runtime-logs.js';
import { registerTool } from './register.js';

const projectAndTarget = {
  project_id: z.string().describe('The project UUID.'),
  target_id: z
    .string()
    .describe('The service: a target id from get_project (targets[].id), not a deployment target id.'),
};

/** What one app's services are doing right now, asked of the provider. */
export function registerServiceTools(server: McpServer, client: DeployAIApiClient): void {
  registerTool(
    server,
    'project_health',
    'One app\'s health summary as last recorded (passed/total checks, summary, when). ' +
      'hasHealthCheck false means it has never been checked — not that it is healthy.',
    { project_id: z.string().describe('The project UUID.') },
    async (args) => client.getProjectHealth(String(args.project_id))
  );

  registerTool(
    server,
    'service_status',
    'Live status of one service of an app, asked of its provider now (running, exited, ' +
      'restarting…), with its URL and when it last deployed.',
    projectAndTarget,
    async (args) => client.getServiceStatus(String(args.project_id), String(args.target_id))
  );

  registerTool(
    server,
    'runtime_logs',
    'The running container\'s own output — what the app printed, not the build log. The place to ' +
      'look when an app builds and deploys but then crashes or returns 500s. Coolify only; Railway ' +
      'and Vercel answer unsupported_provider. Read from the deployed container, so it reflects what ' +
      'is running, not the local repo.',
    {
      ...projectAndTarget,
      lines: z.number().int().min(1).max(2000).optional().describe('Last N lines (default 200).'),
      problems_only: z
        .boolean()
        .optional()
        .describe('Keep only error/exception lines and the stack frames under them. Default false.'),
    },
    async (args) => {
      const { logs } = await client.getRuntimeLogs(
        String(args.project_id),
        String(args.target_id),
        Number(args.lines ?? 200)
      );
      return filterRuntimeLogs(logs ?? '', args.problems_only === true);
    }
  );
}
