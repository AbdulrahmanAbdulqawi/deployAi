import type { McpServer } from '@modelcontextprotocol/sdk/server/mcp.js';
import { z } from 'zod';
import type { DeployAIApiClient } from '../api/client.js';
import { registerTool } from './register.js';

/**
 * Releases and publishing. Every tool here that changes what is live says WRITES and asks for the
 * user's go-ahead in its description: an agent reading "the app is broken" should not roll back or
 * publish on its own initiative.
 */
export function registerReleaseTools(server: McpServer, client: DeployAIApiClient): void {
  registerTool(
    server,
    'list_releases',
    'The last live releases of each service of an app, newest first: commit, when, which is current, ' +
      'and how going back would work (restoreKind instant = from a kept image, rebuild, unknown, or ' +
      'unavailable with restoreReason). Also says whether automatic deploys are held by a rollback.',
    { project_id: z.string().describe('The project UUID.') },
    async (args) => client.listReleases(String(args.project_id))
  );

  registerTool(
    server,
    'rollback_release',
    'WRITES — changes what is live. Goes back to one release from list_releases and holds automatic ' +
      'deploys until resume_auto_deploy. Only after the user has said which release. Answers ' +
      'deploy_running (nothing changed) while a deploy of the app is running, and ' +
      'rollback_not_started when it was recorded but could not start (the live version stays).',
    {
      deployment_target_id: z
        .string()
        .describe('releases[].deploymentTargetId from list_releases — the release to go back to.'),
    },
    async (args) => client.rollbackRelease(String(args.deployment_target_id))
  );

  registerTool(
    server,
    'resume_auto_deploy',
    'WRITES. Lets pushes deploy again after a rollback held them. Confirm with the user first: the ' +
      'next push will replace the version the rollback restored.',
    { project_id: z.string().describe('The project UUID.') },
    async (args) => client.resumeAutoDeploy(String(args.project_id))
  );

  registerTool(
    server,
    'publish_branch_check',
    'Before publishing: what it would deploy, compared with the repo\'s default branch (or with the ' +
      'live version when it is the default branch), e.g. "5 ahead and 22 behind main". Deploys ' +
      'nothing. Show the warning to the user before publish.',
    { project_id: z.string().describe('The project UUID.') },
    async (args) => client.checkPublishBranch(String(args.project_id))
  );

  registerTool(
    server,
    'publish',
    'WRITES — deploys to the live app. Run publish_branch_check first and get the user\'s go-ahead. ' +
      'Either deploys, or answers which files DeployAI must add first (filesToAdd); sent again with ' +
      'approve_setup_files true, it adds them through a pull request on the user\'s repo, merges it ' +
      'and deploys. Only set approve_setup_files after the user agreed to those files.',
    {
      project_id: z.string().describe('The project UUID.'),
      approve_setup_files: z
        .boolean()
        .optional()
        .describe('The user agreed to the files publish listed. Default false.'),
    },
    async (args) => client.publish(String(args.project_id), args.approve_setup_files === true)
  );
}
