import { DeploymentStatus, ProviderName } from '../models/api.models';

/**
 * The warning every way back to an earlier version gives (plan 4.8, 4.39). "Go back to this version" and,
 * on Coolify, "Restore" run the same release rollback: migrations stay applied, new pushes are held, and the
 * settings the earlier version ran with are written back. One wording, so the two buttons cannot drift.
 */
export const GO_BACK_CAVEATS = 'Database migrations are not undone. New pushes will be held until you resume.';

/** Said when the version being gone back to recorded the settings it ran with; they replace newer ones. */
export const GO_BACK_SETTINGS_UNDONE = 'Setting changes made since then are undone.';

/** The confirmation for Restore when it goes back through the release rollback. */
export const RESTORE_GO_BACK_MESSAGE =
  `Your Coolify services go back to the version that was live before this update. ${GO_BACK_SETTINGS_UNDONE} ${GO_BACK_CAVEATS}`;

/**
 * Whether restoring this deployment goes back through the release rollback: some failed target is on
 * Coolify. Railway and Vercel keep their own restore, which needs no such warning.
 */
export function restoreGoesBackByRelease(targets: readonly { providerName: string; status: string }[] | undefined): boolean {
  return (targets ?? []).some(t => t.providerName === ProviderName.Coolify && t.status === DeploymentStatus.Failed);
}
