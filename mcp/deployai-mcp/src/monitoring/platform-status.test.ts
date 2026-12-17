import { describe, expect, it } from 'vitest';
import { readPlatformStatus, StatusLevel, type Probe, type ProbeResult } from './platform-status.js';

const ok = (body: unknown): ProbeResult => ({ reached: true, httpStatus: 200, body });

function probeFrom(answers: Record<string, ProbeResult>): Probe & { asked: string[] } {
  const asked: string[] = [];
  const probe = (async (path: string) => {
    asked.push(path);
    return answers[path] ?? { reached: false, error: 'no answer' };
  }) as Probe & { asked: string[] };
  probe.asked = asked;
  return probe;
}

const healthyDb = ok({ status: 'ok', database: 'deployai', migrationsApplied: ['a', 'b'], pendingMigrations: [], tables: { users: 3 } });
const providers = ok({
  providers: [
    { name: 'vercel', status: 'operational', message: 'All Systems Operational' },
    { name: 'railway', status: 'unknown', message: null },
    { name: 'coolify', status: 'self-hosted', message: 'Coolify runs on your own server.' },
  ],
});

describe('readPlatformStatus', () => {
  it('is ok when the API and database are, and says which providers were never checked', async () => {
    const status = await readPlatformStatus(
      'http://localhost:5000',
      probeFrom({ '/api/health': ok({ status: 'ok' }), '/api/health/db': healthyDb, '/api/health/providers': providers })
    );

    expect(status.overall).toBe(StatusLevel.Ok);
    expect(status.database.status).toBe(StatusLevel.Ok);
    expect(status.providers.map((p) => [p.name, p.status])).toEqual([
      ['vercel', StatusLevel.Ok],
      ['railway', StatusLevel.CouldNotCheck],
      ['coolify', StatusLevel.CouldNotCheck],
    ]);
  });

  it('reports an API that does not answer as failed, and asks nothing else', async () => {
    const probe = probeFrom({ '/api/health': { reached: false, error: 'ECONNREFUSED' } });

    const status = await readPlatformStatus('http://localhost:5000', probe);

    expect(status.overall).toBe(StatusLevel.Failed);
    expect(status.api.message).toContain('ECONNREFUSED');
    expect(status.database.status).toBe(StatusLevel.CouldNotCheck);
    expect(probe.asked).toEqual(['/api/health']);
  });

  it('points at the URL when something other than DeployAI answers on it', async () => {
    const status = await readPlatformStatus(
      'http://localhost:5000',
      probeFrom({ '/api/health': { reached: true, httpStatus: 404, body: null } })
    );

    expect(status.overall).toBe(StatusLevel.Failed);
    expect(status.api.message).toContain('DEPLOYAI_API_URL');
  });

  it('fails on a database the API cannot reach', async () => {
    const status = await readPlatformStatus(
      'http://localhost:5000',
      probeFrom({
        '/api/health': ok({ status: 'ok' }),
        '/api/health/db': { reached: true, httpStatus: 503, body: { status: 'unavailable', message: 'Could not connect to the database.' } },
        '/api/health/providers': providers,
      })
    );

    expect(status.overall).toBe(StatusLevel.Failed);
    expect(status.database.message).toBe('Could not connect to the database.');
  });

  it('warns when migrations are pending on a running API', async () => {
    const status = await readPlatformStatus(
      'http://localhost:5000',
      probeFrom({
        '/api/health': ok({}),
        '/api/health/db': ok({ status: 'ok', pendingMigrations: ['20261217_AddThing'] }),
        '/api/health/providers': providers,
      })
    );

    expect(status.overall).toBe(StatusLevel.Warning);
    expect(status.database.message).toContain('20261217_AddThing');
  });

  it('lets a provider incident colour the overall answer', async () => {
    const status = await readPlatformStatus(
      'http://localhost:5000',
      probeFrom({
        '/api/health': ok({}),
        '/api/health/db': healthyDb,
        '/api/health/providers': ok({ providers: [{ name: 'vercel', status: 'incident', message: 'Major outage' }] }),
      })
    );

    expect(status.overall).toBe(StatusLevel.Failed);
  });
});
