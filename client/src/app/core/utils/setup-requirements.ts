import { DeploymentReadinessResult } from '../models/api.models';

/**
 * Whether this deployment shape needs files in the repository before it can be published.
 *
 * Both shapes do, and the API reports on both — but every check here read usesSplitOrigin alone, so
 * a compose app scored as having nothing to satisfy. Its missing docker-compose.coolify.yml was
 * fetched, evaluated, marked blocking and then never rendered, and the wizard let the deploy through
 * to build the client directory by itself.
 */
export function hasSetupRequirements(
  readiness: DeploymentReadinessResult | null | undefined
): readiness is DeploymentReadinessResult {
  return !!readiness && (readiness.usesSplitOrigin || !!readiness.usesSingleOriginCompose);
}
