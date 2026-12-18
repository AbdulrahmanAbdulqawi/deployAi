import { DeploymentPartRole, ProjectTarget } from '../models/api.models';
import { parseTargetConfig } from './target-config';

/**
 * The browser-facing part is where a domain belongs. A compose app deploys as one website-role
 * target; a split-origin plan has the site and the API as separate targets and only the site gets
 * the domain here. The role lives inside the target's config blob rather than on the target.
 */
export function pickDomainTargetId(targets: ProjectTarget[]): string | null {
  const withRole = (role: DeploymentPartRole) => targets.find((target) => parseTargetConfig(target.config).role === role);
  // Nobody can open a database or a file store, and the first part of an app without a website can be one.
  const openable = targets.find((target) => {
    const role = parseTargetConfig(target.config).role;
    return role !== DeploymentPartRole.Database && role !== DeploymentPartRole.Storage;
  });

  return (withRole(DeploymentPartRole.Website) ?? withRole(DeploymentPartRole.Server) ?? openable)?.id ?? null;
}

/** Addresses that come with the hosting, as opposed to a name the user bought. */
const FREE_ADDRESS_ENDINGS = ['deployat.com', 'sslip.io', 'nip.io', 'vercel.app', 'railway.app'];

export function isFreeAddress(url: string): boolean {
  try {
    const host = new URL(url.includes('://') ? url : `https://${url}`).hostname;
    return FREE_ADDRESS_ENDINGS.some((ending) => host === ending || host.endsWith(`.${ending}`));
  } catch {
    return false;
  }
}
