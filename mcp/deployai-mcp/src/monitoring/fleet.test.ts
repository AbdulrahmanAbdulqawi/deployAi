import { describe, expect, it } from 'vitest';
import { viewFleetHealth, type FleetCheck, type FleetProject } from './fleet.js';

const check = (checkId: string, status: string): FleetCheck => ({
  checkId,
  label: checkId,
  target: 'server',
  status,
  consecutiveFailures: status === 'failed' ? 2 : 0,
  consecutiveInconclusive: status === 'inconclusive' ? 1 : 0,
});

function project(name: string, checks: FleetCheck[]): FleetProject {
  const count = (s: string) => checks.filter((c) => c.status === s).length;
  return {
    projectId: `${name}-id`,
    name,
    status: 'unknown',
    passed: count('passed'),
    failed: count('failed'),
    warning: count('warning'),
    inconclusive: count('inconclusive'),
    skipped: count('skipped'),
    checks,
  };
}

describe('viewFleetHealth', () => {
  const fleet = {
    lastSweepAt: '2026-12-17T15:00:00Z',
    projects: [
      project('alpha-healthy', [check('app.exists', 'passed')]),
      project('bravo-blind', [check('runtime.exceptions', 'inconclusive'), check('app.exists', 'passed')]),
      project('charlie-broken', [check('app.exists', 'passed'), check('live_urls', 'failed'), check('tls', 'warning')]),
      project('delta-warning', [check('tls', 'warning')]),
    ],
  };

  it('puts failing projects first, then warnings, then could-not-check, then healthy', () => {
    const view = viewFleetHealth(fleet, false);

    expect(view.projects.map((p) => p.name)).toEqual([
      'charlie-broken',
      'delta-warning',
      'bravo-blind',
      'alpha-healthy',
    ]);
    expect(view.totals).toEqual({ projects: 4, failing: 1, warning: 1, inconclusive: 1, healthy: 1 });
  });

  it('keeps failed and inconclusive apart and lists the failing check first', () => {
    const charlie = viewFleetHealth(fleet, false).projects[0];

    expect(charlie.checks.map((c) => c.status)).toEqual(['failed', 'warning', 'passed']);
    expect(charlie.failed).toBe(1);
    expect(charlie.inconclusive).toBe(0);
  });

  it('with onlyProblems hides passing checks but says how many it hid', () => {
    const view = viewFleetHealth(fleet, true);
    const charlie = view.projects[0];
    const alpha = view.projects[3];

    expect(charlie.checks.map((c) => c.checkId)).toEqual(['live_urls', 'tls']);
    expect(charlie.hiddenPassingChecks).toBe(1);
    expect(alpha.checks).toEqual([]);
    expect(alpha.passed).toBe(1);
  });
});
