import { mkdtempSync, readFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { DeployAIApiClient } from './client.js';
import { DeploymentVerificationScope } from './types.js';

/**
 * Every client call, asserted at the boundary: the route, method and body it sends. These are the
 * routes DeployAI's controllers serve today; a call that drifts from them fails here, not in front
 * of a user. Calls with richer behaviour (refresh, errors, filters) have their own files.
 */

function newClient(tokenStorePath?: string): DeployAIApiClient {
  const dir = mkdtempSync(join(tmpdir(), 'deployai-mcp-routes-'));
  return new DeployAIApiClient({
    apiUrl: 'http://localhost:5080',
    accessToken: 'access',
    refreshToken: 'refresh',
    tokenStorePath: tokenStorePath ?? join(dir, 'tokens.json'),
    streamTimeoutMs: 5000,
  });
}

const json = (body: unknown, status = 200) =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });

const ndjson = (...events: unknown[]) =>
  new Response(events.map((e) => JSON.stringify(e)).join('\n') + '\n', {
    status: 200,
    headers: { 'Content-Type': 'application/x-ndjson' },
  });

const part = { role: 'server', providerName: 'coolify', rootDirectory: 'api' };

type Case = [name: string, call: (c: DeployAIApiClient) => Promise<unknown>, method: string, url: string, body?: unknown];

const cases: Case[] = [
  ['getProject', (c) => c.getProject('p1'), 'GET', '/api/projects/p1'],
  ['listDeployments', (c) => c.listDeployments('p1', 2), 'GET', '/api/projects/p1/deployments?page=2'],
  ['getDeployment', (c) => c.getDeployment('d1'), 'GET', '/api/deployments/d1'],
  ['triggerDeployment', (c) => c.triggerDeployment('p1', 'main'), 'POST', '/api/projects/p1/deployments', { branch: 'main' }],
  ['triggerDeployment (default branch)', (c) => c.triggerDeployment('p1'), 'POST', '/api/projects/p1/deployments', {}],
  ['getDeploymentLogs', (c) => c.getDeploymentLogs('d1', 't 1'), 'GET', '/api/deployments/d1/logs?target=t%201'],
  [
    'verifyDeployment',
    (c) => c.verifyDeployment('d1', DeploymentVerificationScope.Both),
    'POST',
    '/api/deployments/d1/verify?scope=both',
    {},
  ],
  ['listGitHubRepos', (c) => c.listGitHubRepos(1, 30, 'notes'), 'GET', '/api/github/repos?page=1&perPage=30&search=notes'],
  [
    'getDeploymentPlan',
    (c) => c.getDeploymentPlan('acme', 'notes', 'feature/x'),
    'GET',
    '/api/github/repos/acme/notes/deployment-plan?ref=feature%2Fx',
  ],
  [
    'scanDeploymentReadiness',
    (c) => c.scanDeploymentReadiness('acme', 'notes', 'main', [part]),
    'POST',
    '/api/github/repos/acme/notes/deployment-readiness',
    { ref: 'main', parts: [part] },
  ],
  [
    'mergeDeploymentSetup',
    (c) => c.mergeDeploymentSetup('acme', 'notes', 7, 'p1'),
    'POST',
    '/api/github/repos/acme/notes/deployment-setup/merge',
    { pullRequestNumber: 7, projectId: 'p1' },
  ],
  [
    'mergeDeploymentFix',
    (c) => c.mergeDeploymentFix('acme', 'notes', 8),
    'POST',
    '/api/github/repos/acme/notes/deployment-fix/merge',
    { pullRequestNumber: 8 },
  ],
  ['listCredentials', (c) => c.listCredentials(), 'GET', '/api/credentials'],
  ['listProviderProjects', (c) => c.listProviderProjects('cred1'), 'GET', '/api/credentials/cred1/projects'],
];

describe('client routes', () => {
  beforeEach(() => vi.stubGlobal('fetch', vi.fn()));
  afterEach(() => vi.unstubAllGlobals());

  it.each(cases)('%s', async (_name, call, method, url, body) => {
    vi.mocked(fetch).mockResolvedValueOnce(json({}));

    await call(newClient());

    const [sentUrl, init] = vi.mocked(fetch).mock.calls[0];
    expect(sentUrl).toBe(`http://localhost:5080${url}`);
    expect(init?.method ?? 'GET').toBe(method);
    expect(init?.body === undefined ? undefined : JSON.parse(String(init.body))).toEqual(body);
    expect(new Headers(init?.headers).get('Authorization')).toBe('Bearer access');
  });

  it('asks /api/health without a session', async () => {
    vi.mocked(fetch).mockResolvedValueOnce(json({ status: 'ok', service: 'DeployAI' }));

    const c = new DeployAIApiClient({
      apiUrl: 'http://localhost:5080',
      accessToken: null,
      refreshToken: null,
      tokenStorePath: join(mkdtempSync(join(tmpdir(), 'deployai-mcp-routes-')), 't.json'),
      streamTimeoutMs: 5000,
    });

    expect(await c.health()).toEqual({ status: 'ok', service: 'DeployAI' });
    expect(new Headers(vi.mocked(fetch).mock.calls[0][1]?.headers).get('Authorization')).toBeNull();
  });
});

describe('streamed calls', () => {
  beforeEach(() => vi.stubGlobal('fetch', vi.fn()));
  afterEach(() => vi.unstubAllGlobals());

  it('posts setup generation and returns its progress and result', async () => {
    vi.mocked(fetch).mockResolvedValueOnce(
      ndjson(
        { type: 'started', startedAt: '2026-12-17T15:00:00Z' },
        { type: 'log', message: 'Reading the repository' },
        { type: 'complete', branchName: 'deployai/setup', pullRequestNumber: 9, pullRequestUrl: 'u', committedFiles: ['Dockerfile'] }
      )
    );

    const result = await newClient().generateDeploymentSetup('acme', 'notes', 'main', [part], { projectId: 'p1' });

    expect(result.progress).toEqual(['Reading the repository']);
    expect(result.result.pullRequestNumber).toBe(9);
    const [url, init] = vi.mocked(fetch).mock.calls[0];
    expect(url).toBe('http://localhost:5080/api/github/repos/acme/notes/deployment-setup');
    expect(JSON.parse(String(init?.body))).toEqual({ gitRef: 'main', parts: [part], projectId: 'p1', forceRegenerate: false });
  });

  it('posts a build fix and a verification fix to their routes', async () => {
    const done = { type: 'complete', branchName: 'b', pullRequestNumber: 1, pullRequestUrl: 'u', committedFiles: [] };
    vi.mocked(fetch).mockResolvedValueOnce(ndjson(done)).mockResolvedValueOnce(ndjson(done));

    const c = newClient();
    await c.generateDeploymentFix('d1', 't1');
    await c.generateVerificationFix('d1', 'connection.cors');

    const calls = vi.mocked(fetch).mock.calls;
    expect(calls[0][0]).toBe('http://localhost:5080/api/deployments/d1/targets/t1/fix');
    expect(calls[1][0]).toBe('http://localhost:5080/api/deployments/d1/verification-fix');
    expect(JSON.parse(String(calls[1][1]?.body))).toEqual({ checkId: 'connection.cors', targetId: null });
  });

  it('turns an error event into that error', async () => {
    vi.mocked(fetch).mockResolvedValueOnce(ndjson({ type: 'error', code: 'fix_failed', message: 'No change could be made.' }));

    await expect(newClient().generateDeploymentFix('d1', 't1')).rejects.toMatchObject({ code: 'fix_failed' });
  });
});

describe('probe and token storage', () => {
  beforeEach(() => vi.stubGlobal('fetch', vi.fn()));
  afterEach(() => vi.unstubAllGlobals());

  it('reports a 503 as reached, with its body', async () => {
    vi.mocked(fetch).mockResolvedValueOnce(json({ status: 'unavailable' }, 503));

    expect(await newClient().probe('/api/health/db')).toEqual({
      reached: true,
      httpStatus: 503,
      body: { status: 'unavailable' },
    });
  });

  it('reports a refused connection as not reached, naming the cause', async () => {
    vi.mocked(fetch).mockRejectedValueOnce(Object.assign(new TypeError('fetch failed'), { cause: { code: 'ECONNREFUSED' } }));

    expect(await newClient().probe('/api/health')).toEqual({ reached: false, error: 'ECONNREFUSED' });
  });

  it('stores tokens it is given and uses them from then on', async () => {
    const store = join(mkdtempSync(join(tmpdir(), 'deployai-mcp-routes-')), 'tokens.json');
    const c = newClient(store);
    vi.mocked(fetch).mockResolvedValueOnce(json({ projects: [] }));

    await c.setTokens('new-access', 'new-refresh');
    await c.listProjects();

    expect(JSON.parse(readFileSync(store, 'utf-8'))).toMatchObject({ accessToken: 'new-access', refreshToken: 'new-refresh' });
    expect(new Headers(vi.mocked(fetch).mock.calls[0][1]?.headers).get('Authorization')).toBe('Bearer new-access');
  });
});
