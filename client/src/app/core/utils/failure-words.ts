import { DeploymentFailureAnalysis, ReleaseFailureReason } from '../models/api.models';

const WORDS: Partial<Record<ReleaseFailureReason, string>> = {
  [ReleaseFailureReason.CodeBuild]: 'Something in the code stopped it from being built. It usually takes a small change to the code.',
  [ReleaseFailureReason.ImageBuild]: 'DeployAt could not pack the app up to run it.',
  [ReleaseFailureReason.MigrationFailed]: 'Its database could not be changed to match the new version, so the new version did not start.',
  [ReleaseFailureReason.NeverHealthy]: 'The new version started but never answered, so it was taken down again.',
  [ReleaseFailureReason.PortMismatch]: 'The app was listening on a different port from the one visitors are sent to, so nobody could reach it.',
  [ReleaseFailureReason.OomKilled]: 'It needed more memory than it is allowed, so it was shut down.',
  [ReleaseFailureReason.EarlyExit]: 'The new version stopped by itself right after it started.',
  [ReleaseFailureReason.CrashLoop]: 'The new version crashed every time it started.',
  [ReleaseFailureReason.Inconclusive]: 'We could not tell why. The steps below are the best place to look.'
};

/** Why a part did not go online, in one or two sentences. The server's own message is the fallback, never lost. */
export function failureWords(analysis: DeploymentFailureAnalysis | null | undefined): string {
  if (!analysis) {
    return 'We do not know why yet. The steps below show how far it got.';
  }
  return (analysis.reason && WORDS[analysis.reason]) || analysis.summary;
}

/** The failures that stop before the new version replaces anything, so whatever was online stays online. */
const LEAVES_OLD_VERSION_UP = new Set<ReleaseFailureReason>([
  ReleaseFailureReason.CodeBuild,
  ReleaseFailureReason.ImageBuild,
  ReleaseFailureReason.NeverHealthy,
  ReleaseFailureReason.PreflightBlocked
]);

export function leavesOldVersionUp(analysis: DeploymentFailureAnalysis | null | undefined): boolean {
  return !!analysis?.reason && LEAVES_OLD_VERSION_UP.has(analysis.reason);
}
