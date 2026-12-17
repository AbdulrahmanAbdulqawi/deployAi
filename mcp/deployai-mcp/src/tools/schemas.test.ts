import { describe, expect, it } from 'vitest';
import { deploymentPlanPartsSchema } from './schemas.js';

describe('deploymentPlanPartsSchema', () => {
  it('accepts a part copied straight from get_deployment_plan, compose location included', () => {
    const parts = deploymentPlanPartsSchema.parse([
      {
        role: 'server',
        providerName: 'coolify',
        composeFileLocation: 'docker-compose.yml',
        unitPath: 'api',
        evidence: [{ file: 'api/api.csproj' }],
      },
    ]);

    expect(parts[0].composeFileLocation).toBe('docker-compose.yml');
    expect((parts[0] as Record<string, unknown>).unitPath).toBe('api');
  });

  it('refuses a part with no role', () => {
    expect(() => deploymentPlanPartsSchema.parse([{ providerName: 'coolify' }])).toThrow();
  });
});
