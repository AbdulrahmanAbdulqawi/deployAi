import { mkdtempSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { DeployAIApiClient } from './client.js';

function client(): DeployAIApiClient {
  const dir = mkdtempSync(join(tmpdir(), 'deployai-mcp-fleet-'));
  return new DeployAIApiClient({
    apiUrl: 'http://localhost:5080',
    accessToken: 'access',
    refreshToken: 'refresh',
    tokenStorePath: join(dir, 'tokens.json'),
    streamTimeoutMs: 5000,
  });
}

const json = (body: unknown, status = 200) =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });

describe('fleet client calls', () => {
  beforeEach(() => vi.stubGlobal('fetch', vi.fn()));
  afterEach(() => vi.unstubAllGlobals());

  it('reads fleet health with the session token', async () => {
    vi.mocked(fetch).mockResolvedValueOnce(json({ lastSweepAt: null, projects: [] }));

    const result = await client().getFleetHealth();

    expect(result.projects).toEqual([]);
    const [url, init] = vi.mocked(fetch).mock.calls[0];
    expect(url).toBe('http://localhost:5080/api/fleet/health');
    expect(new Headers(init?.headers).get('Authorization')).toBe('Bearer access');
  });

  it('asks for one check\'s history with a limit', async () => {
    vi.mocked(fetch).mockResolvedValueOnce(json({ projectId: 'p1', checkId: 'tls', history: [] }));

    await client().getCheckHistory('p1', 'runtime.exceptions', 20);

    expect(vi.mocked(fetch).mock.calls[0][0]).toBe(
      'http://localhost:5080/api/fleet/projects/p1/history?limit=20&checkId=runtime.exceptions'
    );
  });

  it('verifies one project and queues a sweep with POSTs', async () => {
    vi.mocked(fetch)
      .mockResolvedValueOnce(json({ runId: 'r1', status: 'passed', summary: 'ok' }))
      .mockResolvedValueOnce(json({ jobId: '42', scope: 'user' }, 202));

    const c = client();
    expect((await c.verifyProjectNow('p1')).status).toBe('passed');
    expect((await c.sweepNow()).jobId).toBe('42');

    const calls = vi.mocked(fetch).mock.calls;
    expect([calls[0][0], calls[0][1]?.method]).toEqual(['http://localhost:5080/api/fleet/projects/p1/verify', 'POST']);
    expect([calls[1][0], calls[1][1]?.method]).toEqual(['http://localhost:5080/api/fleet/sweep', 'POST']);
  });

  it('passes the API\'s own error through, e.g. a project that is not the caller\'s', async () => {
    vi.mocked(fetch).mockResolvedValueOnce(
      json({ error: { code: 'project_not_found', message: 'That project could not be found.' } }, 404)
    );

    await expect(client().verifyProjectNow('other')).rejects.toMatchObject({ code: 'project_not_found' });
  });

  it('asks a service for its status and its runtime output by project target id', async () => {
    vi.mocked(fetch)
      .mockResolvedValueOnce(json({ status: 'running:healthy', deployUrl: 'https://app.example', lastDeployedAt: null }))
      .mockResolvedValueOnce(json({ logs: 'line 1\nline 2' }))
      .mockResolvedValueOnce(json({ hasHealthCheck: false }));

    const c = client();
    expect((await c.getServiceStatus('p1', 't1')).status).toBe('running:healthy');
    expect((await c.getRuntimeLogs('p1', 't1', 50)).logs).toBe('line 1\nline 2');
    expect((await c.getProjectHealth('p1')).hasHealthCheck).toBe(false);

    expect(vi.mocked(fetch).mock.calls.map((call) => call[0])).toEqual([
      'http://localhost:5080/api/projects/p1/services/t1/status',
      'http://localhost:5080/api/projects/p1/services/t1/runtime-logs?lines=50',
      'http://localhost:5080/api/projects/p1/health',
    ]);
  });

  it('passes unsupported_provider through for a provider with no container output', async () => {
    vi.mocked(fetch).mockResolvedValueOnce(
      json({ error: { code: 'unsupported_provider', message: 'Runtime logs are not available for this provider.' } }, 400)
    );

    await expect(client().getRuntimeLogs('p1', 'vercel-target')).rejects.toMatchObject({ code: 'unsupported_provider' });
  });

  it('asks for missing settings of one service, and for a Coolify connection\'s infrastructure', async () => {
    vi.mocked(fetch)
      .mockResolvedValueOnce(json({ readable: true, missing: [] }))
      .mockResolvedValueOnce(json({ projects: [], servers: [], githubApps: [] }));

    const c = client();
    await c.getMissingSettings('p1', 't1', 300);
    await c.getCoolifyInfrastructure('cred1');

    expect(vi.mocked(fetch).mock.calls.map((call) => call[0])).toEqual([
      'http://localhost:5080/api/projects/p1/environment/missing?targetId=t1&lines=300',
      'http://localhost:5080/api/credentials/cred1/coolify/infrastructure',
    ]);
  });
});
