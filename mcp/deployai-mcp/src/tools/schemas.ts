import { z } from 'zod';

/**
 * One part of a deployment plan, as get_deployment_plan returns it and the readiness and setup
 * endpoints accept it. Kept in one place: it was copied into two tool files and had already
 * missed composeFileLocation in both.
 */
export const deploymentPlanPartSchema = z
  .object({
    role: z.string().describe('website, server, database or storage.'),
    providerName: z.string().describe('coolify, railway or vercel.'),
    rootDirectory: z.string().optional(),
    serviceDirectory: z.string().optional(),
    buildCommand: z.string().optional(),
    installCommand: z.string().optional(),
    startCommand: z.string().optional(),
    outputDirectory: z.string().optional(),
    framework: z.string().optional(),
    dockerfilePath: z.string().optional(),
    databaseEngine: z.string().optional(),
    composeFileLocation: z
      .string()
      .optional()
      .describe('Set when one compose resource serves this part.'),
  })
  // Parts copied straight from get_deployment_plan carry unitPath and evidence; the API ignores them.
  .passthrough();

export const deploymentPlanPartsSchema = z
  .array(deploymentPlanPartSchema)
  .describe('The parts array from get_deployment_plan, passed through unchanged.');
