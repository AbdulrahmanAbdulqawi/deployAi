import { hasSetupRequirements } from './setup-requirements';

describe('hasSetupRequirements', () => {
  const readiness = (usesSplitOrigin: boolean, usesSingleOriginCompose?: boolean) => ({
    isReady: false,
    usesSplitOrigin,
    usesSingleOriginCompose,
    missingFiles: [],
    warnings: []
  });

  it('needs files for an app in two parts, wherever they run', () => {
    expect(hasSetupRequirements(readiness(true))).toBeTrue();
  });

  // Every check read usesSplitOrigin alone, so a compose app's missing compose file was never shown.
  it('needs files for a compose app', () => {
    expect(hasSetupRequirements(readiness(false, true))).toBeTrue();
  });

  it('needs none for an app in one part, or before anybody looked', () => {
    expect(hasSetupRequirements(readiness(false))).toBeFalse();
    expect(hasSetupRequirements(null)).toBeFalse();
  });
});
