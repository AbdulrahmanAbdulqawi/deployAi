import { ProviderName } from '../models/api.models';

export interface TargetConfig {
  rootDirectory?: string;
  role?: string;
  outputDirectory?: string;
  buildCommand?: string;
  installCommand?: string;
  startCommand?: string;
  framework?: string;
  dockerfilePath?: string;
  serviceDirectory?: string;
  databaseEngine?: string;
  linkedServiceName?: string;
  railwayProjectId?: string;
  coolifyGitBranch?: string;
  coolifyBuildPack?: string;
  /** Set only when the whole app is one Docker Compose resource; its folders live in that file. */
  composeFileLocation?: string;
  /** A compose target's API half: where its source lives, where its build runs, and its framework. */
  composeServerDirectory?: string;
  composeServerRootDirectory?: string;
  composeServerFramework?: string;
  /**
   * The detected unit (its app root) this target is bound to. Deploys read detection for this unit;
   * the settings page sends it after a re-detect so the save binds the new unit instead of clearing it.
   */
  detectionUnitPath?: string;
  includePostgres?: boolean;
  includeRedis?: boolean;
}

export function parseTargetConfig(config?: string): TargetConfig {
  if (!config) {
    return {};
  }

  try {
    return JSON.parse(config) as TargetConfig;
  } catch {
    return {};
  }
}

export function databaseEngineLabel(engine?: string): string {
  if (engine === 'postgres') return 'PostgreSQL';
  if (engine === 'redis') return 'Redis';
  return engine ?? 'Database';
}

export function providerLabel(providerName: string): string {
  if (providerName === ProviderName.Vercel) return 'Vercel';
  if (providerName === ProviderName.Railway) return 'Railway';
  if (providerName === ProviderName.Coolify) return 'Coolify';
  return providerName;
}

export function roleLabelForProvider(providerName: string): string {
  if (providerName === ProviderName.Vercel) return 'Your site';
  if (providerName === ProviderName.Railway) return 'Your API';
  if (providerName === ProviderName.Coolify) return 'Your Coolify app';
  return providerName;
}

export function plainTargetSummary(targets: { providerName: string }[]): string {
  const parts: string[] = [];
  if (targets.some(t => t.providerName === ProviderName.Vercel)) {
    parts.push('Site');
  }
  if (targets.some(t => t.providerName === ProviderName.Railway)) {
    parts.push('API');
  }
  if (targets.some(t => t.providerName === ProviderName.Coolify)) {
    parts.push('Coolify');
  }
  const other = targets
    .filter(t =>
      t.providerName !== ProviderName.Vercel &&
      t.providerName !== ProviderName.Railway &&
      t.providerName !== ProviderName.Coolify)
    .map(t => t.providerName);
  return [...parts, ...other].join(' + ') || 'App';
}

export function serviceStatusLabel(status?: string): string {
  switch (status) {
    case 'running':
      return 'Running';
    case 'deploying':
      return 'Starting';
    case 'failed':
      return 'Needs attention';
    case 'not_deployed':
      return 'Not started';
    default:
      return 'Checking…';
  }
}

/**
 * Whether a website framework renders pages on a server rather than building files. The backend's
 * SsrFrontendFrameworks.RendersOnServer is the same list; Astro counts only with a start command.
 */
export function rendersOnServer(framework?: string | null, startCommand?: string | null): boolean {
  const name = framework?.trim().toLowerCase();
  if (name === 'next' || name === 'nextjs' || name === 'nuxt' || name === 'sveltekit' || name === 'remix') {
    return true;
  }
  return name === 'astro' && !!startCommand?.trim();
}

/**
 * The part that owns the app's data -- whose code is read for its settings and which receives them:
 * its server, or with none, a website that renders on a server (the backend's DatastoreOwner rule).
 * The Next.js test app's API routes needed SESSION_SECRET and its plan had no server (2026-12-15).
 */
export function dataOwnerPart<T extends { role?: string; framework?: string | null; startCommand?: string | null }>(
  parts: readonly T[]
): T | undefined {
  return parts.find(part => part.role === 'server')
    ?? parts.find(part => part.role === 'website' && rendersOnServer(part.framework, part.startCommand));
}
