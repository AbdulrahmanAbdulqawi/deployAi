import { randomBytes } from 'node:crypto';
import { createServer, type Server } from 'node:http';
import type { AddressInfo } from 'node:net';
import { DeployAIApiError } from '../errors.js';
import { parseTokensFromCallbackUrl } from './token-store.js';

export interface SignedInTokens {
  accessToken: string;
  refreshToken: string;
}

export interface LoopbackSignInOptions {
  /** DeployAI API base URL, e.g. http://localhost:5000. */
  apiUrl: string;
  /** Opens the login page in the user's browser. Injected so tests can play the browser. */
  openBrowser: (url: string) => Promise<void>;
  /** How long to wait for the user to finish signing in. */
  timeoutMs: number;
  /** Called with the login URL once the listener is ready, so it can be shown if no browser opens. */
  onLoginUrl?: (url: string) => void;
}

const SIGNED_IN_PAGE =
  '<!doctype html><meta charset="utf-8"><title>DeployAI</title>' +
  '<body style="font-family:system-ui;padding:3rem">Signed in to DeployAI. You can close this tab.</body>';

const NOT_SIGNED_IN_PAGE =
  '<!doctype html><meta charset="utf-8"><title>DeployAI</title>' +
  '<body style="font-family:system-ui;padding:3rem">Sign-in did not go through. You can close this tab.</body>';

/**
 * Signs in with nothing pasted: listens once on a random port of 127.0.0.1, sends the browser to
 * DeployAI's GitHub login naming that port, and takes the tokens from the one redirect that comes
 * back (RFC 8252 loopback redirect).
 *
 * The path carries a random nonce. Any other local process could guess the port, but not the
 * nonce, so a request on any other path is answered 404 and ignored rather than ending the wait.
 */
export async function signInThroughLoopback(options: LoopbackSignInOptions): Promise<SignedInTokens> {
  const nonce = randomBytes(16).toString('hex');
  const callbackPath = `/deployai/${nonce}`;

  let resolveTokens!: (tokens: SignedInTokens) => void;
  let rejectSignIn!: (error: Error) => void;
  const received = new Promise<SignedInTokens>((resolve, reject) => {
    resolveTokens = resolve;
    rejectSignIn = reject;
  });

  const server = createServer((request, response) => {
    const url = new URL(request.url ?? '/', 'http://127.0.0.1');
    const tokens =
      request.method === 'GET' && url.pathname === callbackPath
        ? parseTokensFromCallbackUrl(url.toString())
        : null;

    // The API sends a refusal back here too (github_incorrect_client_credentials, invalid_state…):
    // ending now with its reason beats waiting out the whole timeout to say only "timed out".
    const refusal =
      request.method === 'GET' && url.pathname === callbackPath ? url.searchParams.get('error') : null;
    if (refusal) {
      response.writeHead(200, { 'Content-Type': 'text/html; charset=utf-8' }).end(NOT_SIGNED_IN_PAGE);
      rejectSignIn(
        new DeployAIApiError(
          refusal,
          `Sign-in was refused (${refusal}). If it names DeployAI's own credentials, it is DeployAI's ` +
            'configuration to fix, not the user\'s; otherwise call mcp_auth again.'
        )
      );
      return;
    }

    if (!tokens) {
      response.writeHead(404, { 'Content-Type': 'text/plain' }).end('Not found');
      return;
    }

    response.writeHead(200, { 'Content-Type': 'text/html; charset=utf-8' }).end(SIGNED_IN_PAGE);
    resolveTokens(tokens);
  });

  await listen(server);

  try {
    const { port } = server.address() as AddressInfo;
    const loopback = `http://127.0.0.1:${port}${callbackPath}`;
    const loginUrl = `${options.apiUrl}/api/auth/github/login?loopback=${encodeURIComponent(loopback)}`;

    options.onLoginUrl?.(loginUrl);
    await options.openBrowser(loginUrl);

    let timer: NodeJS.Timeout | undefined;
    const timedOut = new Promise<never>((_, reject) => {
      timer = setTimeout(
        () =>
          reject(
            new DeployAIApiError(
              'sign_in_timed_out',
              'Sign-in was not finished in the browser in time. Call mcp_auth again to retry.'
            )
          ),
        options.timeoutMs
      );
    });

    try {
      return await Promise.race([received, timedOut]);
    } finally {
      clearTimeout(timer);
    }
  } finally {
    server.closeAllConnections();
    server.close();
  }
}

function listen(server: Server): Promise<void> {
  return new Promise((resolve, reject) => {
    server.once('error', reject);
    server.listen(0, '127.0.0.1', () => resolve());
  });
}
