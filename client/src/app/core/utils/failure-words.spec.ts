import { DeploymentFailureAnalysis, ReleaseFailureReason } from '../models/api.models';
import { failureWords, leavesOldVersionUp } from './failure-words';

describe('failure words', () => {
  const analysis = (reason: ReleaseFailureReason | null): DeploymentFailureAnalysis => ({
    category: 'unknown', reason, summary: 'The server said this.', referencedFiles: [], canRequestClaudeFix: false
  });

  it('says a failure in plain words', () => {
    expect(failureWords(analysis(ReleaseFailureReason.CrashLoop))).toBe('The new version crashed every time it started.');
  });

  it('keeps the server’s sentence for a reason it has no words for, or none', () => {
    expect(failureWords(analysis(ReleaseFailureReason.ProviderError))).toBe('The server said this.');
    expect(failureWords(analysis(null))).toBe('The server said this.');
  });

  it('says it does not know rather than nothing', () => {
    expect(failureWords(null)).toContain('We do not know why yet.');
  });

  it('claims the old version is still up only where the new one never replaced it', () => {
    expect(leavesOldVersionUp(analysis(ReleaseFailureReason.CodeBuild))).toBeTrue();
    expect(leavesOldVersionUp(analysis(ReleaseFailureReason.CrashLoop))).toBeFalse();
    expect(leavesOldVersionUp(analysis(null))).toBeFalse();
    expect(leavesOldVersionUp(null)).toBeFalse();
  });
});
