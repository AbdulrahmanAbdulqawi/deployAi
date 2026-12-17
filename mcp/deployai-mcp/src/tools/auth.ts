import { execFile } from 'node:child_process';
import { promisify } from 'node:util';
import type { McpServer } from '@modelcontextprotocol/sdk/server/mcp.js';
import { z } from 'zod';
import type { DeployAIApiClient } from '../api/client.js';
import { signInThroughLoopback } from '../auth/loopback-sign-in.js';
import { registerTool } from './register.js';

const execFileAsync = promisify(execFile);
const SIGN_IN_TIMEOUT_MS = 5 * 60 * 1000;

/**
 * Sign-in takes no tokens. It used to accept an access token, a refresh token, or a redirect URL
 * carrying both — every one of them a credential pasted through a chat, which the standing rule
 * forbids and which leaves the token in the conversation transcript. It now opens GitHub login in
 * the browser and receives the tokens on a one-time local port (see signInThroughLoopback).
 */
export function registerAuthTools(server: McpServer, client: DeployAIApiClient): void {
  registerTool(
    server,
    'mcp_auth',
    'Sign in to DeployAI. Opens GitHub login in the browser and waits (up to 5 minutes) for the ' +
      'user to finish; tokens arrive on a one-time local port and are stored locally. Never ask the ' +
      'user to paste a token or URL. Already signed in: returns at once unless force is true.',
    {
      force: z
        .boolean()
        .optional()
        .describe('Sign in again even if a working session is stored (e.g. to switch account).'),
    },
    async (args) => {
      if (args.force !== true && client.hasTokens()) {
        try {
          await client.listProjects();
          return { status: 'authenticated', message: 'Already signed in to DeployAI.' };
        } catch {
          // Stored session no longer works (refresh expired or revoked): fall through to sign in.
        }
      }

      let loginUrl = '';
      const tokens = await signInThroughLoopback({
        apiUrl: client.getApiUrl(),
        timeoutMs: SIGN_IN_TIMEOUT_MS,
        openBrowser,
        onLoginUrl: (url) => {
          loginUrl = url;
          // stderr is the MCP server's log; stdout belongs to the protocol.
          console.error(`DeployAI sign-in: if no browser opened, visit ${url}`);
        },
      });

      await client.setTokens(tokens.accessToken, tokens.refreshToken);
      await client.listProjects();

      return { status: 'authenticated', message: 'Signed in to DeployAI.', loginUrl };
    }
  );
}

/**
 * Opens a URL without a shell. The login URL carries an encoded loopback address; going through
 * `cmd /c start` would hand it to a shell that treats `&` and `^` as syntax.
 */
async function openBrowser(url: string): Promise<void> {
  const [command, args] =
    process.platform === 'win32'
      ? ['rundll32', ['url.dll,FileProtocolHandler', url]]
      : process.platform === 'darwin'
        ? ['open', [url]]
        : ['xdg-open', [url]];

  try {
    await execFileAsync(command, args);
  } catch {
    // Best effort: the URL is also logged, and the user can open it themselves.
  }
}
