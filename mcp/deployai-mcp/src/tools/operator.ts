import type { McpServer } from '@modelcontextprotocol/sdk/server/mcp.js';
import { z } from 'zod';
import type { DeployAIApiClient } from '../api/client.js';
import { viewOperatorFleet } from '../monitoring/operator.js';
import { registerTool } from './register.js';

/**
 * DeployAt's operator looking across every user. Status only: owners are named by GitHub login, and
 * no tool here can read another user's logs or settings. A non-operator gets a plain "not an
 * operator" error from each of them.
 */
export function registerOperatorTools(server: McpServer, client: DeployAIApiClient): void {
  registerTool(
    server,
    'operator_fleet',
    'OPERATOR ONLY. Every user\'s apps and how their checks stood at the last sweep, down first, ' +
      'with the owner\'s GitHub login and each failing, warning or could-not-check check and since ' +
      'when. Status only — no logs or settings. Answers "not an operator" for other accounts.',
    {
      only_problems: z
        .boolean()
        .optional()
        .describe('List only apps that are not healthy or have a non-passing check; healthy ones become a count. Default true.'),
    },
    async (args) => viewOperatorFleet(await client.getOperatorFleet(), args.only_problems !== false)
  );

  registerTool(
    server,
    'operator_failures',
    'OPERATOR ONLY. Every user\'s failed or partial deploys, newest first (at most 200), with the ' +
      'owner, commit, and per failing service its stage and DeployAI\'s classification of why. Never ' +
      'includes build output.',
    {
      since: z
        .string()
        .optional()
        .describe('ISO 8601 time to look back to, e.g. 2026-12-16T00:00:00Z. Default: the last 7 days.'),
    },
    async (args) => client.getOperatorFailures(args.since ? String(args.since) : undefined)
  );

  registerTool(
    server,
    'operator_jobs',
    'OPERATOR ONLY. Whether DeployAt\'s background work runs: each recurring job (the hourly health ' +
      'sweep, the six-hourly drift check, …) with last and next run — "registered: false" means it is ' +
      'not scheduled at all — the most recent failed jobs, and deploys stuck in progress past the ' +
      'stale window (they block their app until cleared).',
    {},
    async () => client.getOperatorJobs()
  );
}
