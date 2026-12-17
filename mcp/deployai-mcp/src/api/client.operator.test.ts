import { mkdtempSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { DeployAIApiClient } from './client.js';
import { viewOperatorFleet, type OperatorFleet } from '../monitoring/operator.js';

function client(): DeployAIApiClient {
  const dir = mkdtempSync(join(tmpdir(), 'deployai-mcp-operator-'));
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

describe('operator client calls', () => {
  beforeEach(() => vi.stubGlobal('fetch', vi.fn()));
  afterEach(() => vi.unstubAllGlobals());

  it('reads the fleet, failures since a time, and jobs from their routes', async () => {
    vi.mocked(fetch)
      .mockResolvedValueOnce(json({ lastSweepAt: null, projects: [] }))
      .mockResolvedValueOnce(json({ since: '2026-12-16T00:00:00Z', deployments: [] }))
      .mockResolvedValueOnce(json({ recurring: [], failedJobCount: 0, failedJobs: [], staleAfterHours: 3, stuckDeployments: [] }));

    const c = client();
    await c.getOperatorFleet();
    const failures = await c.getOperatorFailures('2026-12-16T00:00:00+00:00');
    const jobs = await c.getOperatorJobs();

    const urls = vi.mocked(fetch).mock.calls.map(([url]) => url);
    expect(urls).toEqual([
      'http://localhost:5080/api/operator/fleet',
      'http://localhost:5080/api/operator/deployments/failures?since=2026-12-16T00%3A00%3A00%2B00%3A00',
      'http://localhost:5080/api/operator/jobs',
    ]);
    expect(failures.since).toBe('2026-12-16T00:00:00Z');
    expect(jobs.staleAfterHours).toBe(3);
  });

  it('leaves since off when not given, so the API picks its default', async () => {
    vi.mocked(fetch).mockResolvedValueOnce(json({ since: 'x', deployments: [] }));

    await client().getOperatorFailures();

    expect(vi.mocked(fetch).mock.calls[0][0]).toBe('http://localhost:5080/api/operator/deployments/failures');
  });

  it('turns the 404 a non-operator gets into a plain "not an operator"', async () => {
    vi.mocked(fetch).mockResolvedValueOnce(new Response(null, { status: 404 }));

    await expect(client().getOperatorJobs()).rejects.toMatchObject({
      code: 'not_an_operator',
      message: expect.stringContaining('not an operator'),
    });
  });

  it('passes other errors through unchanged', async () => {
    vi.mocked(fetch).mockResolvedValueOnce(json({ error: { code: 'db_down', message: 'Database unavailable.' } }, 503));

    await expect(client().getOperatorFleet()).rejects.toMatchObject({ code: 'db_down', httpStatus: 503 });
  });
});

describe('viewOperatorFleet', () => {
  const owner = { userId: 'u', gitHubLogin: 'bob' };
  const app = (name: string, status: string, problems = 0) => ({
    projectId: name,
    name,
    owner,
    status,
    passed: 1,
    failed: problems,
    warning: 0,
    inconclusive: 0,
    skipped: 0,
    problems: Array.from({ length: problems }, () => ({
      checkId: 'runtime.exceptions',
      target: 'server',
      label: 'x',
      status: 'failed',
      message: 'm',
      since: 's',
    })),
  });
  const fleet: OperatorFleet = {
    lastSweepAt: null,
    projects: [app('down', 'down', 1), app('flaky', 'healthy', 1), app('fine', 'healthy'), app('new', 'unknown')],
  };

  it('keeps apps that need looking at and counts the healthy ones', () => {
    const view = viewOperatorFleet(fleet, true) as { totalApps: number; healthyAppsHidden: number; projects: { name: string }[] };

    expect(view.projects.map((p) => p.name)).toEqual(['down', 'flaky', 'new']);
    expect(view.totalApps).toBe(4);
    expect(view.healthyAppsHidden).toBe(1);
  });

  it('returns everything when asked', () => {
    expect(viewOperatorFleet(fleet, false)).toBe(fleet);
  });
});
