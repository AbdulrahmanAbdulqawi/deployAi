import type { McpServer } from '@modelcontextprotocol/sdk/server/mcp.js';
import { z } from 'zod';
import type { DeployAIApiClient } from '../api/client.js';
import type { DeploymentPlanPart } from '../api/types.js';
import { registerTool } from './register.js';
import { deploymentPlanPartsSchema } from './schemas.js';

export function registerGitHubTools(server: McpServer, client: DeployAIApiClient): void {
  registerTool(
    server,
    'list_github_repos',
    'List GitHub repositories available to the authenticated user.',
    {
      page: z.number().int().min(1).optional().describe('Page number (default 1).'),
      per_page: z.number().int().min(1).max(100).optional().describe('Results per page (default 30).'),
      search: z.string().optional().describe('Optional search filter.'),
    },
    async (args) =>
      client.listGitHubRepos(
        Number(args.page ?? 1),
        Number(args.per_page ?? 30),
        args.search ? String(args.search) : undefined
      )
  );

  registerTool(
    server,
    'get_deployment_plan',
    'Scan a GitHub repo at a ref and return its deployment plan: planKind (default, coolify-fullstack, ' +
      'coolify-compose, coolify-single), one part per website/server/database with where it lives ' +
      '(unitPath) and why (evidence), and a detection block. detection.inconclusive or ' +
      'detection.source "unread" means the scan could not read the repo — not that it needs nothing.',
    {
      owner: z.string().describe('GitHub repository owner.'),
      repo: z.string().describe('GitHub repository name.'),
      git_ref: z.string().describe('Git branch or commit ref to analyze.'),
    },
    async (args) =>
      client.getDeploymentPlan(String(args.owner), String(args.repo), String(args.git_ref))
  );

  registerTool(
    server,
    'scan_deployment_readiness',
    'Check a repo against its plan for deployment files it still lacks (generated Dockerfile, env wiring, ' +
      'split-origin API URL injection where the plan is split origin). Read-only.',
    {
      owner: z.string().describe('GitHub repository owner.'),
      repo: z.string().describe('GitHub repository name.'),
      git_ref: z.string().describe('Git branch or commit ref to scan.'),
      parts: deploymentPlanPartsSchema,
    },
    async (args) =>
      client.scanDeploymentReadiness(
        String(args.owner),
        String(args.repo),
        String(args.git_ref),
        args.parts as DeploymentPlanPart[]
      )
  );
}
