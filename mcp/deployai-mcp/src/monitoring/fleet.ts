/** Mirrors GET /api/fleet/health (FleetController.Health). */
export interface FleetCheck {
  checkId: string;
  label: string;
  target: string;
  status: string;
  message?: string | null;
  url?: string | null;
  suggestedAction?: string | null;
  lastConclusiveStatus?: string | null;
  lastConclusiveAt?: string | null;
  statusChangedAt?: string | null;
  lastObservedAt?: string | null;
  consecutiveFailures: number;
  consecutiveInconclusive: number;
  deployTargetId?: string | null;
}

export interface FleetProject {
  projectId: string;
  name: string;
  logoKey?: string | null;
  status: string;
  lastCheckedAt?: string | null;
  summary?: string | null;
  passed: number;
  failed: number;
  warning: number;
  inconclusive: number;
  skipped: number;
  checks: FleetCheck[];
}

export interface FleetHealth {
  lastSweepAt?: string | null;
  projects: FleetProject[];
}

export interface FleetHealthView {
  lastSweepAt: string | null;
  totals: { projects: number; failing: number; warning: number; inconclusive: number; healthy: number };
  projects: (Omit<FleetProject, 'checks'> & { checks: FleetCheck[]; hiddenPassingChecks: number })[];
}

/**
 * Orders the fleet the way a person reads it in the morning: projects with failing checks first,
 * then warnings, then ones that could not be checked, then healthy ones. Failed and inconclusive stay
 * separate counts throughout — "the app is broken" and "we could not look" need different responses.
 *
 * With onlyProblems, passing and skipped checks are dropped from each project's list (their counts
 * remain) so a large fleet's answer stays about what needs attention.
 */
export function viewFleetHealth(fleet: FleetHealth, onlyProblems: boolean): FleetHealthView {
  const rank = (p: FleetProject) =>
    p.failed > 0 ? 0 : p.warning > 0 ? 1 : p.inconclusive > 0 ? 2 : 3;

  const problemRank: Record<string, number> = { failed: 0, warning: 1, inconclusive: 2 };

  const projects = [...fleet.projects]
    .sort((a, b) => rank(a) - rank(b) || a.name.localeCompare(b.name))
    .map((p) => {
      const checks = [...p.checks].sort(
        (a, b) => (problemRank[a.status] ?? 9) - (problemRank[b.status] ?? 9)
      );
      const shown = onlyProblems ? checks.filter((c) => c.status in problemRank) : checks;
      return { ...p, checks: shown, hiddenPassingChecks: checks.length - shown.length };
    });

  return {
    lastSweepAt: fleet.lastSweepAt ?? null,
    totals: {
      projects: projects.length,
      failing: projects.filter((p) => p.failed > 0).length,
      warning: projects.filter((p) => p.failed === 0 && p.warning > 0).length,
      inconclusive: projects.filter((p) => p.failed === 0 && p.warning === 0 && p.inconclusive > 0).length,
      healthy: projects.filter((p) => rank(p) === 3).length,
    },
    projects,
  };
}
