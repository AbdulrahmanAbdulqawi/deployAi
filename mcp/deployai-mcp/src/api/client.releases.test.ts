import { mkdtempSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { DeployAIApiClient } from './client.js';

function client(): DeployAIApiClient {
  const dir = mkdtempSync(join(tmpdir(), 'deployai-mcp-releases-'));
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

describe('release and publish client calls', () => {
  beforeEach(() => vi.stubGlobal('fetch', vi.fn()));
  afterEach(() => vi.unstubAllGlobals());

  it('builds each request against the routes the API serves', async () => {
    vi.mocked(fetch)
      .mockResolvedValueOnce(json({ projectId: 'p1', autoDeployPausedByRollback: false, services: [] }))
      .mockResolvedValueOnce(json({ deploymentId: 'd2', deploymentTargetId: 'dt1', restoreKind: 'instant' }))
      .mockResolvedValueOnce(json({ autoDeployPausedByRollback: false }))
      .mockResolvedValueOnce(json({ kind: 'diverged', warning: '5 ahead and 22 behind main', aheadBy: 5, behindBy: 22 }))
      .mockResolvedValueOnce(json({ status: 'needsSetupFiles', filesToAdd: ['Dockerfile'], filesToFix: [] }));

    const c = client();
    await c.listReleases('p1');
    await c.rollbackRelease('dt1');
    await c.resumeAutoDeploy('p1');
    expect((await c.checkPublishBranch('p1')).behindBy).toBe(22);
    expect((await c.publish('p1', false)).filesToAdd).toEqual(['Dockerfile']);

    const calls = vi.mocked(fetch).mock.calls.map(([url, init]) => [url, init?.method ?? 'GET', init?.body ?? null]);
    expect(calls).toEqual([
      ['http://localhost:5080/api/projects/p1/releases', 'GET', null],
      ['http://localhost:5080/api/releases/dt1/rollback', 'POST', '{}'],
      ['http://localhost:5080/api/projects/p1/auto-deploy/resume', 'POST', '{}'],
      ['http://localhost:5080/api/projects/p1/publish/branch-check', 'GET', null],
      ['http://localhost:5080/api/projects/p1/publish', 'POST', '{"approveSetupFiles":false}'],
    ]);
  });

  it('reports a rollback refused while a deploy runs as deploy_running', async () => {
    vi.mocked(fetch).mockResolvedValueOnce(
      json({ error: { code: 'deploy_running', message: 'A deploy of this app is running.' } }, 409)
    );

    await expect(client().rollbackRelease('dt1')).rejects.toMatchObject({ code: 'deploy_running' });
  });

  it('keeps rollback_not_started distinct: recorded, but the live version stayed', async () => {
    vi.mocked(fetch).mockResolvedValueOnce(
      json({ error: { code: 'rollback_not_started', message: 'Coolify refused.' }, deploymentId: 'd3' }, 502)
    );

    await expect(client().rollbackRelease('dt1')).rejects.toMatchObject({ code: 'rollback_not_started' });
  });
});
