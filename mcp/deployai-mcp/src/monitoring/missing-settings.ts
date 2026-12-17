import type { MissingSettingsResponse } from '../api/types.js';

export interface MissingSettingsView {
  /** false: the app's output could not be read, so this says nothing about what is missing. */
  readable: boolean;
  reason?: string;
  message?: string;
  missing: {
    name: string;
    kind: 'variable' | 'section';
    evidence?: string | null;
    /** DeployAI can generate a value for this key in its Settings page. */
    canGenerateValue: boolean;
  }[];
}

/**
 * Drops suggestedValue. The API offers a freshly generated secret (a JWT signing key, a session
 * secret) for the web page to fill in; passed through an MCP tool it would land in a chat transcript,
 * which is exactly where a secret must never go. The agent learns that one can be generated, and the
 * user sets it in DeployAI, never by pasting it.
 */
export function viewMissingSettings(response: MissingSettingsResponse): MissingSettingsView {
  return {
    readable: response.readable,
    ...(response.reason ? { reason: response.reason } : {}),
    ...(response.message ? { message: response.message } : {}),
    missing: (response.missing ?? []).map((m) => ({
      name: m.name,
      kind: m.kind,
      evidence: m.evidence ?? null,
      canGenerateValue: Boolean(m.suggestedValue),
    })),
  };
}
