import { describe, expect, it } from 'vitest';
import { prepareSettings, requireConfirmedName } from './project-lifecycle.js';

function codeOf(act: () => unknown): string | undefined {
  try {
    act();
  } catch (error) {
    return (error as { code?: string }).code;
  }
  return undefined;
}

describe('prepareSettings', () => {
  it('sends a plain setting as given', () => {
    const { variables, generated } = prepareSettings([{ key: ' FEATURE_X ', value: 'on' }]);
    expect(variables).toEqual([{ key: 'FEATURE_X', value: 'on', isSecret: false }]);
    expect(generated).toEqual([]);
  });

  it('generates a secret inside the MCP so its value never passes through the conversation', () => {
    const { variables, generated } = prepareSettings([{ key: 'SESSION_SECRET', generate: true }]);
    expect(variables).toHaveLength(1);
    expect(variables[0].isSecret).toBe(true);
    expect(variables[0].value).toMatch(/^[A-Za-z0-9_-]{43}$/);
    expect(generated).toEqual(['SESSION_SECRET']);
    expect(prepareSettings([{ key: 'SESSION_SECRET', generate: true }]).variables[0].value).not.toBe(
      variables[0].value
    );
  });

  it.each(['SESSION_SECRET', 'GITHUB_TOKEN', 'DB_PASSWORD', 'STRIPE_API_KEY', 'S3_ACCESS_KEY_ID', 'DATABASE_URL', 'ConnectionStrings__Default'])(
    'refuses a literal value for %s: a secret typed into chat is a secret leaked',
    (key) => {
      expect(codeOf(() => prepareSettings([{ key, value: 'hunter2' }]))).toBe('secret_value_refused');
    }
  );

  it('refuses a value that carries credentials in a URL, whatever the key', () => {
    expect(codeOf(() => prepareSettings([{ key: 'UPSTREAM', value: 'https://user:pw@example.com' }]))).toBe(
      'secret_value_refused'
    );
  });

  it('refuses a setting with neither a value nor generate', () => {
    expect(codeOf(() => prepareSettings([{ key: 'FEATURE_X' }]))).toBe('value_required');
  });

  it('refuses an empty list rather than reporting success for nothing', () => {
    expect(codeOf(() => prepareSettings([]))).toBe('no_settings');
  });
});

describe('requireConfirmedName', () => {
  it('passes when the name typed matches the project', () => {
    expect(() => requireConfirmedName('test-notes', ' test-notes ')).not.toThrow();
  });

  it('refuses a mismatch, so a wrong project id deletes nothing', () => {
    expect(codeOf(() => requireConfirmedName('Mirqab', 'test-notes'))).toBe('name_mismatch');
  });
});
