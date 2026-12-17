import { describe, expect, it } from 'vitest';
import { viewMissingSettings } from './missing-settings.js';

describe('viewMissingSettings', () => {
  it('never passes a generated secret through, only that one can be generated', () => {
    const view = viewMissingSettings({
      readable: true,
      missing: [
        { name: 'Jwt__SigningKey', kind: 'variable', evidence: "Missing configuration 'Jwt:SigningKey'", suggestedValue: 'c2VjcmV0LXZhbHVl' },
        { name: 'ConnectionStrings__Default', kind: 'variable', evidence: null, suggestedValue: null },
      ],
    });

    expect(JSON.stringify(view)).not.toContain('c2VjcmV0LXZhbHVl');
    expect(view.missing.map((m) => [m.name, m.canGenerateValue])).toEqual([
      ['Jwt__SigningKey', true],
      ['ConnectionStrings__Default', false],
    ]);
  });

  it('keeps "could not read the app" apart from "nothing missing"', () => {
    const view = viewMissingSettings({ readable: false, reason: 'unsupported_provider', missing: [] });

    expect(view).toEqual({ readable: false, reason: 'unsupported_provider', missing: [] });
  });
});
