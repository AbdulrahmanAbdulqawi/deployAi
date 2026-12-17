/**
 * The operator's cross-user view (GET /api/operator/*). Status only by construction: the API sends an
 * owner's id and GitHub login, check and failure classifications, and job states — never another
 * user's logs, settings or secrets — so nothing here needs stripping.
 */

export interface OperatorOwner {
  userId: string;
  gitHubLogin: string;
}

export interface OperatorProblemCheck {
  checkId: string;
  target: string;
  label: string;
  status: string;
  message: string;
  since: string;
}

export interface OperatorFleetProject {
  projectId: string;
  name: string;
  owner: OperatorOwner;
  status: string;
  lastCheckedAt?: string | null;
  summary?: string | null;
  passed: number;
  failed: number;
  warning: number;
  inconclusive: number;
  skipped: number;
  problems: OperatorProblemCheck[];
}

export interface OperatorFleet {
  lastSweepAt: string | null;
  projects: OperatorFleetProject[];
}

export interface OperatorFailedTarget {
  deploymentTargetId: string;
  providerName: string;
  role?: string | null;
  stage?: string | null;
  failureReason?: string | null;
  category?: string | null;
  reason?: string | null;
  summary?: string | null;
  errorCount?: number | null;
}

export interface OperatorFailures {
  since: string;
  deployments: {
    deploymentId: string;
    projectId: string;
    projectName: string;
    owner: OperatorOwner;
    status: string;
    branch: string;
    commit?: string | null;
    triggeredBy: string;
    createdAt: string;
    completedAt?: string | null;
    targets: OperatorFailedTarget[];
  }[];
}

export interface OperatorJobs {
  recurring: {
    id: string;
    registered: boolean;
    cron?: string | null;
    lastRunAt?: string | null;
    lastState?: string | null;
    nextRunAt?: string | null;
    error?: string | null;
  }[];
  failedJobCount: number;
  failedJobs: { jobId: string; job?: string | null; exceptionType?: string | null; message?: string | null; failedAt?: string | null }[];
  staleAfterHours: number;
  stuckDeployments: {
    deploymentId: string;
    projectId: string;
    projectName: string;
    owner: OperatorOwner;
    status: string;
    startedAt: string;
  }[];
}

/** Healthy apps collapse to a count, so a fleet of hundreds reads as its problems. */
export function viewOperatorFleet(fleet: OperatorFleet, onlyProblems: boolean) {
  if (!onlyProblems) {
    return fleet;
  }

  const needsLooking = fleet.projects.filter((p) => p.status !== 'healthy' || p.problems.length > 0);
  return {
    lastSweepAt: fleet.lastSweepAt,
    totalApps: fleet.projects.length,
    healthyAppsHidden: fleet.projects.length - needsLooking.length,
    projects: needsLooking,
  };
}
