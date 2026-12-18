import { DeploymentStatus, ProviderName } from '../models/api.models';

/**
 * The warning every way back to an earlier version gives (plan 4.8, 4.39). "Go back to this version" and,
 * on Coolify, "Restore" run the same release rollback: migrations stay applied, new pushes are held, and the
 * settings the earlier version ran with are written back. One wording, so the two buttons cannot drift.
 */
export const GO_BACK_CAVEATS =
  'Changes a newer version made to your database are not undone.\nNew changes are not published by themselves until you turn that back on.';

/** Said when the version being gone back to recorded the settings it ran with; they replace newer ones. */
export const GO_BACK_SETTINGS_UNDONE = 'Settings you changed since then go back too.';

/** The confirmation for Restore when it goes back through the release rollback. */
export const RESTORE_GO_BACK_MESSAGE =
  `The parts that failed go back to the version that was live before this publish.\n${GO_BACK_SETTINGS_UNDONE}\n${GO_BACK_CAVEATS}`;

/**
 * Whether restoring this deployment goes back through the release rollback: some failed target is on
 * Coolify. Railway and Vercel keep their own restore, which needs no such warning.
 */
export function restoreGoesBackByRelease(targets: readonly { providerName: string; status: string }[] | undefined): boolean {
  return (targets ?? []).some(t => t.providerName === ProviderName.Coolify && t.status === DeploymentStatus.Failed);
}
