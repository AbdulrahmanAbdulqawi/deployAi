import type { McpServer } from '@modelcontextprotocol/sdk/server/mcp.js';
import { z } from 'zod';
import type { DeployAIApiClient } from '../api/client.js';
import type { DeploymentPlanPart } from '../api/types.js';
import { registerTool } from './register.js';
import { deploymentPlanPartsSchema } from './schemas.js';

export function registerSetupTools(server: McpServer, client: DeployAIApiClient): void {
  registerTool(
    server,
    'generate_deployment_setup',
    'WRITES to the user\'s repo: generates the missing deployment files and opens a pull request ' +
      '(Claude when the server has an Anthropic key, built-in templates otherwise). Does not merge. ' +
      'Can take several minutes on a large repo.',
    {
      owner: z.string().describe('GitHub repository owner.'),
      repo: z.string().describe('GitHub repository name.'),
      git_ref: z.string().describe('Git branch or commit ref.'),
      parts: deploymentPlanPartsSchema,
      project_id: z.string().optional().describe('Optional linked DeployAI project UUID.'),
      force_regenerate: z.boolean().optional().describe('Force regeneration even if files exist.'),
    },
    async (args) =>
      client.generateDeploymentSetup(
        String(args.owner),
        String(args.repo),
        String(args.git_ref),
        args.parts as DeploymentPlanPart[],
        {
          projectId: args.project_id ? String(args.project_id) : undefined,
          forceRegenerate: args.force_regenerate === true,
        }
      )
  );

  registerTool(
    server,
    'merge_deployment_setup',
    'WRITES: merges a deployment setup pull request into the user\'s repo and syncs environment URLs. ' +
      'Confirm with the user first.',
    {
      owner: z.string().describe('GitHub repository owner.'),
      repo: z.string().describe('GitHub repository name.'),
      pull_request_number: z.number().int().describe('Pull request number to merge.'),
      project_id: z.string().optional().describe('Optional linked DeployAI project UUID.'),
    },
    async (args) =>
      client.mergeDeploymentSetup(
        String(args.owner),
        String(args.repo),
        Number(args.pull_request_number),
        args.project_id ? String(args.project_id) : undefined
      )
  );
}
