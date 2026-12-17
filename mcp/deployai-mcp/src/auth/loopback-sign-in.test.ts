import { describe, expect, it } from 'vitest';
import { signInThroughLoopback } from './loopback-sign-in.js';

/** Plays DeployAI's API and the browser: reads the loopback from the login URL and calls it. */
function apiThatRedirectsTo(build: (loopback: string) => string) {
  return async (loginUrl: string) => {
    const loopback = new URL(loginUrl).searchParams.get('loopback')!;
    const response = await fetch(build(loopback));
    await response.text();
  };
}

describe('signInThroughLoopback', () => {
  it('asks the API for a loopback login and returns the tokens sent back to it', async () => {
    let seenLoginUrl = '';

    const tokens = await signInThroughLoopback({
      apiUrl: 'http://localhost:5000',
      timeoutMs: 5000,
      openBrowser: async (loginUrl) => {
        seenLoginUrl = loginUrl;
        await apiThatRedirectsTo((loopback) => `${loopback}?accessToken=a1&refreshToken=r1&expiresIn=900`)(loginUrl);
      },
    });

    expect(tokens).toEqual({ accessToken: 'a1', refreshToken: 'r1' });
    expect(seenLoginUrl).toMatch(
      /^http:\/\/localhost:5000\/api\/auth\/github\/login\?loopback=http%3A%2F%2F127\.0\.0\.1%3A\d+%2Fdeployai%2F[0-9a-f]{32}$/
    );
  });

  it('ignores a request on any other path and keeps waiting for the real one', async () => {
    const tokens = await signInThroughLoopback({
      apiUrl: 'http://localhost:5000',
      timeoutMs: 5000,
      openBrowser: async (loginUrl) => {
        const loopback = new URL(new URL(loginUrl).searchParams.get('loopback')!);
        const guessed = await fetch(`${loopback.origin}/deployai/guessed?accessToken=evil&refreshToken=evil`);
        expect(guessed.status).toBe(404);
        await guessed.text();
        await apiThatRedirectsTo((l) => `${l}?accessToken=real&refreshToken=real2`)(loginUrl);
      },
    });

    expect(tokens).toEqual({ accessToken: 'real', refreshToken: 'real2' });
  });

  it('ends at once with GitHub\'s reason when the API sends the refusal back, instead of waiting out the timeout', async () => {
    const started = Date.now();
    await expect(
      signInThroughLoopback({
        apiUrl: 'http://localhost:5000',
        timeoutMs: 5000,
        openBrowser: apiThatRedirectsTo((l) => `${l}?error=github_incorrect_client_credentials`),
      })
    ).rejects.toMatchObject({ code: 'github_incorrect_client_credentials' });
    expect(Date.now() - started).toBeLessThan(4000);
  });

  it('gives up with a plain error when sign-in is never finished, and frees the port', async () => {
    let loopback = '';

    await expect(
      signInThroughLoopback({
        apiUrl: 'http://localhost:5000',
        timeoutMs: 50,
        openBrowser: async (loginUrl) => {
          loopback = new URL(loginUrl).searchParams.get('loopback')!;
        },
      })
    ).rejects.toMatchObject({ code: 'sign_in_timed_out' });

    await expect(fetch(`${loopback}?accessToken=a&refreshToken=b`)).rejects.toThrow();
  });
});
