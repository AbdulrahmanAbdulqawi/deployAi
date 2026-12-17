import { randomBytes } from 'node:crypto';
import type { McpServer } from '@modelcontextprotocol/sdk/server/mcp.js';
import { z } from 'zod';
import type { DeployAIApiClient } from '../api/client.js';
import type { EnvironmentVariableInput, PlanPartTarget } from '../api/types.js';
import { DeployAIApiError } from '../errors.js';
import { registerTool } from './register.js';
import { deploymentPlanPartSchema } from './schemas.js';

/**
 * Creating, configuring and deleting a project — the three steps the MCP could not take, so any
 * end-to-end test through it stalled and someone finished the job by hand in the UI or Coolify.
 */

// A key whose value is a credential. Guessed from the name, so it errs wide: refusing a harmless
// literal costs one `generate: true`, accepting a real secret puts it in a transcript for good.
const SECRET_KEY = /SECRET|TOKEN|PASSW|API_?KEY|PRIVATE|CREDENTIAL|ACCESS_?KEY|CONNECTION_?STRING|ConnectionStrings|DATABASE_URL|_DSN$|_URI$/i;
// Credentials carried in a URL (postgres://user:pw@host) are a secret under any key name.
const URL_WITH_CREDENTIALS = /^[a-z][a-z0-9+.-]*:\/\/[^/\s:@]+:[^/\s@]+@/i;

export interface SettingInput {
  key: string;
  value?: string;
  generate?: boolean;
}

/**
 * Turns the tool's settings into what the API takes. A secret is generated here, in the MCP process,
 * so its value reaches the provider and DeployAI's encrypted store and never the conversation; a
 * secret supplied as a literal is refused, because the only way it got here is by being typed into chat.
 */
export function prepareSettings(settings: SettingInput[]): {
  variables: EnvironmentVariableInput[];
  generated: string[];
} {
  if (settings.length === 0) {
    throw new DeployAIApiError('no_settings', 'No settings were given; nothing was written.');
  }

  const variables: EnvironmentVariableInput[] = [];
  const generated: string[] = [];
  for (const setting of settings) {
    const key = setting.key.trim();
    if (setting.generate) {
      variables.push({ key, value: randomBytes(32).toString('base64url'), isSecret: true });
      generated.push(key);
      continue;
    }
    if (setting.value === undefined || setting.value === '') {
      throw new DeployAIApiError(
        'value_required',
        `${key} has no value. Give one, or generate: true for a secret DeployAI should create.`
      );
    }
    if (SECRET_KEY.test(key) || URL_WITH_CREDENTIALS.test(setting.value)) {
      throw new DeployAIApiError(
        'secret_value_refused',
        `${key} looks like a secret, and a secret typed into a conversation has leaked. Use generate: true ` +
          'for a value DeployAI can make up, or have the user set it in DeployAI\'s Settings page. Nothing was written.'
      );
    }
    variables.push({ key, value: setting.value, isSecret: false });
  }
  return { variables, generated };
}

/** The delete names the project it expects, so a wrong or stale id removes nothing. */
export function requireConfirmedName(actualName: string, confirmedName: string): void {
  if (actualName.trim() !== confirmedName.trim()) {
    throw new DeployAIApiError(
      'name_mismatch',
      `That project is called "${actualName}", not "${confirmedName}". Nothing was deleted.`
    );
  }
}

const planPartTargetSchema = deploymentPlanPartSchema.extend({
  credentialId: z.string().describe('The connection it deploys through: an id from list_credentials.'),
  providerProjectId: z
    .string()
    .describe('The provider project it goes into: an id from list_provider_projects for that connection.'),
});

export function registerProjectLifecycleTools(server: McpServer, client: DeployAIApiClient): void {
  registerTool(
    server,
    'create_coolify_app',
    'WRITES to the user\'s Coolify: makes a new, undeployed application for one part of an app — ' +
      'what the wizard does before creating the project. Its project.id is the providerProjectId ' +
      'create_project needs for a new app. Detection decides the build. Give coolify_project_uuid ' +
      '(from coolify_infrastructure) or coolify_project_name (created or reused by name). Confirm ' +
      'with the user first.',
    {
      credential_id: z.string().describe('A Coolify connection id from list_credentials.'),
      name: z.string().describe('The application\'s name on Coolify.'),
      repo_full_name: z.string().describe('owner/repo on GitHub.'),
      branch: z.string().describe('The branch it builds from.'),
      role: z.enum(['website', 'server']).describe('Which part of the app this is.'),
      is_private_repository: z.boolean().optional().describe('Default false.'),
      coolify_project_uuid: z.string().optional(),
      coolify_project_name: z.string().optional(),
      coolify_server_uuid: z.string().optional(),
      coolify_environment_name: z.string().optional(),
      coolify_github_app_uuid: z.string().optional().describe('Needed for a private repository.'),
      dockerfile_path: z.string().optional().describe('The user\'s own Dockerfile; skips detection.'),
      compose_file_location: z.string().optional().describe('Makes it one compose application.'),
    },
    async (args) => {
      const optional = (key: string) => (args[key] === undefined ? undefined : String(args[key]));
      return client.createCoolifyApp({
        credentialId: String(args.credential_id),
        name: String(args.name),
        githubRepoFullName: String(args.repo_full_name),
        gitBranch: String(args.branch),
        isPrivateRepository: args.is_private_repository === true,
        role: args.role as 'website' | 'server',
        coolifyProjectUuid: optional('coolify_project_uuid'),
        coolifyProjectName: optional('coolify_project_name'),
        coolifyServerUuid: optional('coolify_server_uuid'),
        coolifyEnvironmentName: optional('coolify_environment_name'),
        coolifyGithubAppUuid: optional('coolify_github_app_uuid'),
        dockerfilePath: optional('dockerfile_path'),
        composeFileLocation: optional('compose_file_location'),
      });
    }
  );

  registerTool(
    server,
    'create_project',
    'WRITES: creates a DeployAI project from a deployment plan — the step the wizard\'s "Create" ' +
      'takes. Deploys nothing; publish does that. Pass parts from get_deployment_plan, each with ' +
      'the credentialId and providerProjectId it deploys to. On Coolify that id is an APPLICATION: ' +
      'make a new one with create_coolify_app — binding an existing app from list_provider_projects ' +
      'means delete_project will later tear that app down. A database part is dropped, but creation ' +
      'itself provisions every database the repository is detected to need (a real Coolify database, ' +
      'wired into the server): include_postgres / include_redis can add one, never prevent one. ' +
      'Confirm the name, repo and destinations with the user first.',
    {
      name: z.string().describe('The app\'s name in DeployAI.'),
      repo_full_name: z.string().describe('owner/repo on GitHub.'),
      default_branch: z.string().describe('The branch it deploys from.'),
      parts: z.array(planPartTargetSchema).describe('Plan parts, each bound to a connection and provider project.'),
      include_postgres: z.boolean().optional().describe('Provision a Postgres beside the app. Default false.'),
      include_redis: z.boolean().optional().describe('Provision a Redis beside the app. Default false.'),
    },
    async (args) =>
      client.createProjectFromPlan({
        name: String(args.name),
        gitHubRepoFullName: String(args.repo_full_name),
        defaultBranch: String(args.default_branch),
        parts: args.parts as PlanPartTarget[],
        includePostgres: args.include_postgres === true,
        includeRedis: args.include_redis === true,
      })
  );

  registerTool(
    server,
    'set_settings',
    'WRITES to a live service: sets environment variables on one service of an app and in ' +
      'DeployAI\'s encrypted store, in one batch (all or nothing on Coolify). Takes effect on the next ' +
      'deploy. A secret is never passed as a value: set generate: true and the MCP makes one that ' +
      'never enters the conversation; a literal value for a secret-looking key is refused. Never ask ' +
      'the user to type a secret here — point them at Settings. Confirm with the user first.',
    {
      project_id: z.string().describe('The project UUID.'),
      target_id: z.string().describe('The service: targets[].id from get_project.'),
      settings: z
        .array(
          z.object({
            key: z.string(),
            value: z.string().optional().describe('A non-secret value.'),
            generate: z.boolean().optional().describe('Generate a random secret here instead of a value.'),
          })
        )
        .describe('Settings to write. Existing keys are overwritten; others are left alone.'),
    },
    async (args) => {
      const { variables, generated } = prepareSettings(args.settings as SettingInput[]);
      const result = await client.setEnvironmentVariables(
        String(args.project_id),
        String(args.target_id),
        variables
      );
      return { ...result, generated };
    }
  );

  registerTool(
    server,
    'delete_project',
    'WRITES, cannot be undone: deletes an app and tears down what DeployAI made for it on the ' +
      'provider — its applications, databases (with their data) and webhooks. Only after the user ' +
      'has said yes to deleting this app by name. confirm_name must match the project\'s name. ' +
      'Without force, anything that could not be removed answers teardown_incomplete and the ' +
      'project is kept; force forgets it anyway and leaves those resources running unwatched.',
    {
      project_id: z.string().describe('The project UUID.'),
      confirm_name: z.string().describe('The project\'s name, as the user confirmed it.'),
      force: z.boolean().optional().describe('Forget the project even if teardown was incomplete. Default false.'),
    },
    async (args) => {
      const projectId = String(args.project_id);
      const project = await client.getProject(projectId);
      requireConfirmedName(project.name, String(args.confirm_name));
      await client.deleteProject(projectId, args.force === true);
      return { deleted: project.name };
    }
  );
}
