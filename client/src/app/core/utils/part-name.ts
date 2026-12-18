import { DeploymentPartRole, ProviderName } from '../models/api.models';

const ROLE_NAMES: Record<string, string> = {
  [DeploymentPartRole.Website]: 'Website',
  [DeploymentPartRole.Server]: 'Server',
  [DeploymentPartRole.Storage]: 'File storage',
  [DeploymentPartRole.Database]: 'Database',
  worker: 'Background work'
};

/**
 * What one part of an app is called, from its role. The provider only answers for parts saved before
 * roles were recorded: a website and a server on one Coolify were both "Your Coolify app".
 */
export function partName(role: string | null | undefined, providerName: string, otherwise = 'App'): string {
  const byRole = ROLE_NAMES[role?.toLowerCase() ?? ''];
  if (byRole) {
    return byRole;
  }
  if (providerName === ProviderName.Vercel) {
    return 'Website';
  }
  return providerName === ProviderName.Railway ? 'Server' : otherwise;
}
