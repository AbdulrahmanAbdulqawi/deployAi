import type { DeployAIConfig } from '../config.js';
import { DeployAIApiError } from '../errors.js';
import { TokenStore } from '../auth/token-store.js';
import { consumeNdjsonStream } from './stream.js';
import type { ProbeResult } from '../monitoring/platform-status.js';
import type { FleetHealth } from '../monitoring/fleet.js';
import type { OperatorFailures, OperatorFleet, OperatorJobs } from '../monitoring/operator.js';
import type {
  ApiErrorBody,
  MissingSettingsResponse,
  BranchCheck,
  ProjectReleases,
  PublishResult,
  RollbackResult,
  ProjectHealthSummary,
  CheckHistoryEntry,
  CoolifyInventory,
  CredentialSummary,
  CreateProjectFromPlanRequest,
  CreateCoolifyAppRequest,
  CreateCoolifyAppResult,
  EnvironmentVariableInput,
  DeploymentDetail,
  DeploymentFixResult,
  DeploymentFixStreamEvent,
  DeploymentLogLine,
  DeploymentPlan,
  DeploymentPlanPart,
  DeploymentReadinessResult,
  DeploymentSetupMergeResult,
  DeploymentSetupResult,
  DeploymentSetupStreamEvent,
  DeploymentSummary,
  DeploymentVerificationResult,
  DeploymentVerificationScope,
  GitHubRepo,
  ProjectDetail,
  ProjectSummary,
  ProviderProject,
  RefreshTokenResponse,
  StreamAggregateResult,
  TriggerDeploymentResponse,
} from './types.js';

export class DeployAIApiClient {
  private accessToken: string | null;
  private refreshToken: string | null;
  private readonly tokenStore: TokenStore;

  constructor(private readonly config: DeployAIConfig) {
    this.accessToken = config.accessToken;
    this.refreshToken = config.refreshToken;
    this.tokenStore = new TokenStore(config.tokenStorePath);
  }

  async initialize(): Promise<void> {
    const stored = await this.tokenStore.load();
    if (stored?.accessToken && stored.refreshToken) {
      this.accessToken = stored.accessToken;
      this.refreshToken = stored.refreshToken;
    }
  }

  async setTokens(accessToken: string, refreshToken: string): Promise<void> {
    this.accessToken = accessToken;
    this.refreshToken = refreshToken;
    await this.tokenStore.save(accessToken, refreshToken);
  }

  hasTokens(): boolean {
    return Boolean(this.accessToken && this.refreshToken);
  }

  getApiUrl(): string {
    return this.config.apiUrl;
  }

  async health(): Promise<{ status: string; service: string }> {
    return this.request('/api/health', { auth: false });
  }

  /**
   * An unauthenticated GET that never throws on an HTTP status: /api/health/db answers 503 with a
   * body worth reading, and the caller needs "answered 503" apart from "did not answer".
   */
  async probe(path: string): Promise<ProbeResult> {
    let response: Response;
    try {
      response = await fetch(`${this.config.apiUrl}${path}`, { signal: AbortSignal.timeout(15_000) });
    } catch (error) {
      const cause = (error as { cause?: { code?: string } }).cause?.code;
      return { reached: false, error: cause ?? (error instanceof Error ? error.message : String(error)) };
    }

    let body: unknown = null;
    try {
      body = await response.json();
    } catch {
      // Not JSON: the status alone is the answer.
    }
    return { reached: true, httpStatus: response.status, body };
  }

  async listProjects(): Promise<{ projects: ProjectSummary[] }> {
    return this.request('/api/projects');
  }

  async getProject(id: string): Promise<ProjectDetail> {
    return this.request(`/api/projects/${id}`);
  }

  /** Makes a new application on Coolify — the step before create_project, whose id it binds to. */
  async createCoolifyApp(request: CreateCoolifyAppRequest): Promise<CreateCoolifyAppResult> {
    return this.request('/api/credentials/coolify/projects', { method: 'POST', body: request });
  }

  /** POST /api/projects/from-plan: records the project and its services; deploys nothing. */
  async createProjectFromPlan(request: CreateProjectFromPlanRequest): Promise<ProjectDetail> {
    return this.request('/api/projects/from-plan', { method: 'POST', body: request });
  }

  /**
   * Writes settings onto one service and DeployAI's own store in one batch. The route says
   * "compose" for history; it serves every Coolify, Railway and Vercel service. Answers key names only.
   */
  async setEnvironmentVariables(
    projectId: string,
    targetId: string,
    variables: EnvironmentVariableInput[]
  ): Promise<{ applied: string[] }> {
    return this.request(
      `/api/projects/${projectId}/environment/compose?targetId=${encodeURIComponent(targetId)}`,
      { method: 'POST', body: { variables } }
    );
  }

  /**
   * Tears the project down on its providers, then forgets it. Without force, a resource that could
   * not be removed answers teardown_incomplete and DeployAI keeps the project.
   */
  async deleteProject(projectId: string, force: boolean): Promise<void> {
    return this.request(`/api/projects/${projectId}?force=${force}`, { method: 'DELETE' });
  }

  async listDeployments(
    projectId: string,
    page = 1
  ): Promise<{ deployments: DeploymentSummary[]; page: number; hasMore: boolean }> {
    return this.request(`/api/projects/${projectId}/deployments?page=${page}`);
  }

  async getDeployment(id: string): Promise<DeploymentDetail> {
    return this.request(`/api/deployments/${id}`);
  }

  async triggerDeployment(
    projectId: string,
    branch?: string
  ): Promise<TriggerDeploymentResponse> {
    return this.request(`/api/projects/${projectId}/deployments`, {
      method: 'POST',
      body: branch ? { branch } : {},
    });
  }

  async getDeploymentLogs(
    id: string,
    target?: string
  ): Promise<{ logs: DeploymentLogLine[] }> {
    const query = target ? `?target=${encodeURIComponent(target)}` : '';
    return this.request(`/api/deployments/${id}/logs${query}`);
  }

  async verifyDeployment(
    id: string,
    scope: DeploymentVerificationScope
  ): Promise<DeploymentVerificationResult> {
    return this.request(`/api/deployments/${id}/verify?scope=${scope}`, {
      method: 'POST',
      body: {},
    });
  }

  async listGitHubRepos(
    page = 1,
    perPage = 30,
    search?: string
  ): Promise<{ repos: GitHubRepo[]; page: number; hasMore: boolean }> {
    const params = new URLSearchParams({
      page: String(page),
      perPage: String(perPage),
    });
    if (search) {
      params.set('search', search);
    }
    return this.request(`/api/github/repos?${params}`);
  }

  async getDeploymentPlan(
    owner: string,
    repo: string,
    gitRef: string
  ): Promise<DeploymentPlan> {
    return this.request(
      `/api/github/repos/${owner}/${repo}/deployment-plan?ref=${encodeURIComponent(gitRef)}`
    );
  }

  async scanDeploymentReadiness(
    owner: string,
    repo: string,
    ref: string,
    parts: DeploymentPlanPart[]
  ): Promise<DeploymentReadinessResult> {
    return this.request(`/api/github/repos/${owner}/${repo}/deployment-readiness`, {
      method: 'POST',
      body: { ref, parts },
    });
  }

  async generateDeploymentSetup(
    owner: string,
    repo: string,
    gitRef: string,
    parts: DeploymentPlanPart[],
    options?: {
      projectId?: string;
      forceRegenerate?: boolean;
    }
  ): Promise<StreamAggregateResult<DeploymentSetupStreamEvent & { type: 'complete' }>> {
    return this.streamRequest(`/api/github/repos/${owner}/${repo}/deployment-setup`, {
      gitRef,
      parts,
      projectId: options?.projectId ?? null,
      forceRegenerate: options?.forceRegenerate ?? false,
    });
  }

  async mergeDeploymentSetup(
    owner: string,
    repo: string,
    pullRequestNumber: number,
    projectId?: string
  ): Promise<DeploymentSetupMergeResult> {
    return this.request(`/api/github/repos/${owner}/${repo}/deployment-setup/merge`, {
      method: 'POST',
      body: { pullRequestNumber, projectId: projectId ?? null },
    });
  }

  async generateDeploymentFix(
    deploymentId: string,
    targetId: string
  ): Promise<StreamAggregateResult<DeploymentFixStreamEvent & { type: 'complete' }>> {
    return this.streamRequest(
      `/api/deployments/${deploymentId}/targets/${targetId}/fix`,
      {}
    );
  }

  async generateVerificationFix(
    deploymentId: string,
    checkId: string,
    targetId?: string
  ): Promise<StreamAggregateResult<DeploymentFixStreamEvent & { type: 'complete' }>> {
    return this.streamRequest(`/api/deployments/${deploymentId}/verification-fix`, {
      checkId,
      targetId: targetId ?? null,
    });
  }

  async mergeDeploymentFix(
    owner: string,
    repo: string,
    pullRequestNumber: number
  ): Promise<{ merged: boolean }> {
    return this.request(`/api/github/repos/${owner}/${repo}/deployment-fix/merge`, {
      method: 'POST',
      body: { pullRequestNumber },
    });
  }

  /** Every project the caller owns with the recorded state of each check. Reads, never probes. */
  async getFleetHealth(): Promise<FleetHealth> {
    return this.request('/api/fleet/health');
  }

  async getCheckHistory(
    projectId: string,
    checkId?: string,
    limit = 50
  ): Promise<{ projectId: string; checkId: string | null; history: CheckHistoryEntry[] }> {
    const params = new URLSearchParams({ limit: String(limit) });
    if (checkId) {
      params.set('checkId', checkId);
    }
    return this.request(`/api/fleet/projects/${projectId}/history?${params}`);
  }

  /** Re-checks one project now and returns the outcome. */
  async verifyProjectNow(projectId: string): Promise<{ runId: string; status: string; summary?: string | null }> {
    return this.request(`/api/fleet/projects/${projectId}/verify`, { method: 'POST', body: {} });
  }

  /** Queues a re-check of every project the caller owns; returns the Hangfire job id. */
  /** Every user's apps, failing first, status only. Operators only. */
  async getOperatorFleet(): Promise<OperatorFleet> {
    return this.operatorRequest('/api/operator/fleet');
  }

  /** Every user's failed or partial deploys since `since` (ISO time; API default: 7 days). Operators only. */
  async getOperatorFailures(since?: string): Promise<OperatorFailures> {
    const query = since ? `?since=${encodeURIComponent(since)}` : '';
    return this.operatorRequest(`/api/operator/deployments/failures${query}`);
  }

  /** Recurring and failed background jobs, and deploys stuck past the stale window. Operators only. */
  async getOperatorJobs(): Promise<OperatorJobs> {
    return this.operatorRequest('/api/operator/jobs');
  }

  /**
   * The operator routes answer 404 to anyone not listed in Platform__OperatorUserIds, so they cannot be
   * told apart from a missing route. Said plainly here, because "Request failed with status 404" reads
   * as a broken server rather than as "this account is not an operator".
   */
  private async operatorRequest<T>(path: string): Promise<T> {
    try {
      return await this.request<T>(path);
    } catch (error) {
      if (error instanceof DeployAIApiError && error.httpStatus === 404) {
        throw new DeployAIApiError(
          'not_an_operator',
          'This DeployAI account is not an operator, so the cross-user view is not available to it. ' +
            'Operators are the user ids in the API setting Platform__OperatorUserIds. (An API older ' +
            'than the operator endpoints answers the same way.)',
          404
        );
      }
      throw error;
    }
  }

  async sweepNow(): Promise<{ jobId: string; scope: string }> {
    return this.request('/api/fleet/sweep', { method: 'POST', body: {} });
  }

  /** Live status of one service, asked of its provider. targetId is a project target's id (get_project). */
  async getServiceStatus(
    projectId: string,
    targetId: string
  ): Promise<{ status: string; deployUrl?: string | null; lastDeployedAt?: string | null }> {
    return this.request(`/api/projects/${projectId}/services/${targetId}/status`);
  }

  /** The running container's own output (Coolify only), last `lines` lines. */
  async getRuntimeLogs(projectId: string, targetId: string, lines = 200): Promise<{ logs: string }> {
    return this.request(`/api/projects/${projectId}/services/${targetId}/runtime-logs?lines=${lines}`);
  }

  /** The project's health summary as last recorded. */
  async getProjectHealth(projectId: string): Promise<ProjectHealthSummary> {
    return this.request(`/api/projects/${projectId}/health`);
  }

  /** The last live releases of each service, newest first, and how going back to each would work. */
  async listReleases(projectId: string): Promise<ProjectReleases> {
    return this.request(`/api/projects/${projectId}/releases`);
  }

  /** Goes back to one release (a deploymentTargetId from listReleases); holds automatic deploys after. */
  async rollbackRelease(deploymentTargetId: string): Promise<RollbackResult> {
    return this.request(`/api/releases/${deploymentTargetId}/rollback`, { method: 'POST', body: {} });
  }

  /** Lets pushes deploy again after a rollback held them. */
  async resumeAutoDeploy(projectId: string): Promise<{ autoDeployPausedByRollback: boolean }> {
    return this.request(`/api/projects/${projectId}/auto-deploy/resume`, { method: 'POST', body: {} });
  }

  /** What publishing now would deploy, compared with the default branch or the live version. Deploys nothing. */
  async checkPublishBranch(projectId: string): Promise<BranchCheck> {
    return this.request(`/api/projects/${projectId}/publish/branch-check`);
  }

  /** Publish in one step: deploys, or says which files must be added first (approveSetupFiles adds them). */
  async publish(projectId: string, approveSetupFiles: boolean): Promise<PublishResult> {
    return this.request(`/api/projects/${projectId}/publish`, {
      method: 'POST',
      body: { approveSetupFiles },
    });
  }

  /**
   * Settings the running app asked for in its own startup output and does not have. Keys already set
   * are filtered out by the API. readable false means the output could not be read — not "nothing missing".
   */
  async getMissingSettings(projectId: string, targetId: string, lines = 200): Promise<MissingSettingsResponse> {
    const params = new URLSearchParams({ targetId, lines: String(lines) });
    return this.request(`/api/projects/${projectId}/environment/missing?${params}`);
  }

  /** Projects, servers and GitHub Apps on one Coolify connection. */
  async getCoolifyInfrastructure(credentialId: string): Promise<Record<string, unknown>> {
    return this.request(`/api/credentials/${credentialId}/coolify/infrastructure`);
  }

  async listCredentials(): Promise<{ credentials: CredentialSummary[] }> {
    return this.request('/api/credentials');
  }

  /**
   * Everything a Coolify instance runs, read-only. Goes through DeployAI rather than Coolify's
   * API directly, so the token never leaves DeployAI's store and no MCP client needs one.
   */
  async getCoolifyInventory(credentialId: string): Promise<CoolifyInventory> {
    return this.request(`/api/credentials/${credentialId}/coolify/inventory`);
  }

  async listProviderProjects(
    credentialId: string
  ): Promise<{ projects: ProviderProject[] }> {
    return this.request(`/api/credentials/${credentialId}/projects`);
  }

  private async streamRequest<TComplete>(
    path: string,
    body: unknown
  ): Promise<StreamAggregateResult<TComplete & { type: 'complete' }>> {
    const controller = new AbortController();
    const timeoutId = setTimeout(() => controller.abort(), this.config.streamTimeoutMs);

    try {
      const response = await this.fetchWithAuth(path, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify(body),
        signal: controller.signal,
      });

      const contentType = response.headers.get('content-type') ?? '';
      if (!response.ok && contentType.includes('application/json')) {
        await this.throwApiError(response);
      }

      if (!response.body) {
        throw new DeployAIApiError('no_response_body', 'No response body from stream endpoint.');
      }

      return consumeNdjsonStream<TComplete & { type: 'complete' }>(response.body);
    } catch (error) {
      if (error instanceof Error && error.name === 'AbortError') {
        throw new DeployAIApiError(
          'claude_request_timeout',
          'AI operation timed out. Large repositories can take several minutes — try again.'
        );
      }
      throw error;
    } finally {
      clearTimeout(timeoutId);
    }
  }

  private async request<T>(
    path: string,
    options: {
      method?: string;
      body?: unknown;
      auth?: boolean;
    } = {}
  ): Promise<T> {
    const response = await this.fetchWithAuth(path, {
      method: options.method ?? 'GET',
      headers: options.body !== undefined ? { 'Content-Type': 'application/json' } : undefined,
      body: options.body !== undefined ? JSON.stringify(options.body) : undefined,
      auth: options.auth,
    });

    if (!response.ok) {
      await this.throwApiError(response);
    }

    if (response.status === 204) {
      return undefined as T;
    }

    return (await response.json()) as T;
  }

  private async fetchWithAuth(
    path: string,
    init: RequestInit & { auth?: boolean } = {}
  ): Promise<Response> {
    const useAuth = init.auth !== false;
    const headers = new Headers(init.headers);

    if (useAuth) {
      if (!this.accessToken) {
        throw new DeployAIApiError(
          'not_authenticated',
          'Not signed in. Call mcp_auth: it opens GitHub login in the browser. Never paste a token.'
        );
      }
      headers.set('Authorization', `Bearer ${this.accessToken}`);
    }

    const url = `${this.config.apiUrl}${path}`;
    let response = await fetch(url, { ...init, headers });

    if (useAuth && response.status === 401 && this.refreshToken) {
      const refreshed = await this.refreshAccessToken();
      if (refreshed) {
        headers.set('Authorization', `Bearer ${this.accessToken}`);
        response = await fetch(url, { ...init, headers });
      }
    }

    return response;
  }

  private async refreshAccessToken(): Promise<boolean> {
    if (!this.refreshToken) {
      return false;
    }

    const response = await fetch(`${this.config.apiUrl}/api/auth/refresh`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ refreshToken: this.refreshToken }),
    });

    if (!response.ok) {
      return false;
    }

    const data = (await response.json()) as RefreshTokenResponse;
    await this.setTokens(data.accessToken, data.refreshToken);
    return true;
  }

  private async throwApiError(response: Response): Promise<never> {
    try {
      const body = (await response.json()) as ApiErrorBody;
      if (body.error?.code && body.error?.message) {
        throw new DeployAIApiError(body.error.code, body.error.message, response.status);
      }
    } catch (error) {
      if (error instanceof DeployAIApiError) {
        throw error;
      }
    }

    throw new DeployAIApiError(
      'api_error',
      `Request failed with status ${response.status}.`,
      response.status
    );
  }
}
