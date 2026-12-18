import { mkdtempSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { DeployAIApiClient } from './client.js';

function client(): DeployAIApiClient {
  const dir = mkdtempSync(join(tmpdir(), 'deployai-mcp-lifecycle-'));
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

describe('project lifecycle client calls', () => {
  beforeEach(() => vi.stubGlobal('fetch', vi.fn()));
  afterEach(() => vi.unstubAllGlobals());

  it('builds create, set-settings and delete against the routes the API serves', async () => {
    vi.mocked(fetch)
      .mockResolvedValueOnce(json({ id: 'p1', name: 'test-notes', targets: [] }, 201))
      .mockResolvedValueOnce(json({ applied: ['FEATURE_X'] }))
      .mockResolvedValueOnce(new Response(null, { status: 204 }))
      .mockResolvedValueOnce(new Response(null, { status: 204 }));

    const c = client();
    const part = { role: 'server', providerName: 'coolify', credentialId: 'c1', providerProjectId: 'pp1' };
    expect(
      (
        await c.createProjectFromPlan({
          name: 'test-notes',
          gitHubRepoFullName: 'me/notes',
          defaultBranch: 'main',
          parts: [part],
          includePostgres: true,
          includeRedis: false,
        })
      ).id
    ).toBe('p1');
    expect(
      await c.setEnvironmentVariables('p1', 't1', [{ key: 'FEATURE_X', value: 'on', isSecret: false }])
    ).toEqual({ applied: ['FEATURE_X'] });
    await c.deleteProject('p1', false);
    await c.deleteProject('p1', true);

    const calls = vi.mocked(fetch).mock.calls.map(([url, init]) => [url, init?.method ?? 'GET', init?.body ?? null]);
    expect(calls).toEqual([
      [
        'http://localhost:5080/api/projects/from-plan',
        'POST',
        JSON.stringify({
          name: 'test-notes',
          gitHubRepoFullName: 'me/notes',
          defaultBranch: 'main',
          parts: [part],
          includePostgres: true,
          includeRedis: false,
        }),
      ],
      [
        'http://localhost:5080/api/projects/p1/environment/compose?targetId=t1',
        'POST',
        '{"variables":[{"key":"FEATURE_X","value":"on","isSecret":false}]}',
      ],
      ['http://localhost:5080/api/projects/p1?force=false', 'DELETE', null],
      ['http://localhost:5080/api/projects/p1?force=true', 'DELETE', null],
    ]);
  });

  it('creates the Coolify app the project will bind to, as the wizard does before from-plan', async () => {
    vi.mocked(fetch).mockResolvedValueOnce(
      json({ project: { id: 'app-uuid', name: 'mcp-test' }, detection: { unitPath: 'api' } })
    );

    const created = await client().createCoolifyApp({
      credentialId: 'c1',
      name: 'mcp-test',
      githubRepoFullName: 'me/notes',
      gitBranch: 'main',
      isPrivateRepository: false,
      role: 'server',
      coolifyProjectName: 'deployat-mcp-tests',
    });

    expect(created.project.id).toBe('app-uuid');
    const [url, init] = vi.mocked(fetch).mock.calls[0];
    expect([url, init?.method]).toEqual(['http://localhost:5080/api/credentials/coolify/projects', 'POST']);
    expect(JSON.parse(String(init?.body))).toEqual({
      credentialId: 'c1',
      name: 'mcp-test',
      githubRepoFullName: 'me/notes',
      gitBranch: 'main',
      isPrivateRepository: false,
      role: 'server',
      coolifyProjectName: 'deployat-mcp-tests',
    });
  });

  it('keeps a refused teardown distinct: resources still running, nothing forgotten', async () => {
    vi.mocked(fetch).mockResolvedValueOnce(
      json({ error: { code: 'teardown_incomplete', message: 'The database could not be removed.' } }, 409)
    );

    await expect(client().deleteProject('p1', false)).rejects.toMatchObject({ code: 'teardown_incomplete' });
  });
});
