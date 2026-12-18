import { Injectable } from '@angular/core';
import { HttpClient } from '@angular/common/http';
import { timeout, Observable } from 'rxjs';
import {
  AccountSecret,
  AppService,
  ConfirmedProcess,
  DatastoreEngine,
  ProjectDatastore,
  ProjectUpload,
  UploadDetail,
  ProjectDatastoresResponse,
  RequestProjectDatastoreResponse,
  RequestedDatastore,
  CronRunsResult,
  RemovalProposal,
  ProjectShapeChange,
  DeploymentPlanKind,
  ServiceKind,
  CoolifyCreationDetection,
  CredentialSummary,
  DatabaseRequirementProfile,
  DeploymentDetail,
  DeploymentLogLine,
  DeploymentVerificationResult,
  DeploymentVerificationScope,
  FleetCheckHistoryEntry,
  FleetHealthResponse,
  DeploymentPlan,
  DeploymentPlanPart,
  DeploymentReadinessResult,
  DeploymentFixResult,
  DeploymentFixStreamEvent,
  DeploymentSetupResult,
  DeploymentSetupStreamEvent,
  DeploymentSetupMergeResult,
  DeploymentSummary,
  PendingDeploymentSetup,
  GitHubBranch,
  GitHubContentDirectory,
  FrontendBuildProfile,
  ServerBuildProfile,
  GitHubRepo,
  EnvironmentSyncResult,
  EnvironmentSyncState,
  ProjectDetail,
  RollbackResponse,
  ServiceReleases,
  ProjectDomain,
  DomainOptions,
  DnsConnectionSummary,
  DnsAuthorizationPoll,
  DnsAuthorizationStart,
  DnsConnectionDetail,
  DnsDisconnectImpact,
  DnsProviderInfo,
  DnsZone,
  DomainSearchResult,
  DomainPurchaseResult,
  NotificationPreferencesResponse,
  ProjectServicesResponse,
  ProjectVolume,
  ProjectVolumesResponse,
  RemoveProjectVolumeResponse,
  ProjectServiceStatus,
  DataServiceInfo,
  ProjectSummary,
  ProviderInfo,
  ProviderProject,
  ProviderEnvVar,
  CoolifyInfrastructure,
  CoolifyInfrastructureResource,
  CoolifyBuildPack,
  TriggerDeploymentResponse,
  UseBranchDeployResult,
  StorageConnectionSummary,
  StorageBucket,
  EnvSchemaVar,
  EnvVariable,
  UnreadableEnvTarget,
  MissingConfigurationItem,
  SetSpecOverrideRequest,
  SpecOverrideField,
  SpecOverrideList,
  PublishResult,
  BranchCheck,
  RestoreTargetStatus
} from '../models/api.models';

@Injectable({ providedIn: 'root' })
export class ApiService {
  private static readonly claudeAgentTimeoutMs = 45 * 60 * 1000;
  constructor(private readonly http: HttpClient) {}

  health() {
    return this.http.get<{ status: string; service: string }>('/api/health');
  }

  getProviders() {
    return this.http.get<{ providers: ProviderInfo[] }>('/api/providers');
  }

  getCredentials() {
    return this.http.get<{ credentials: CredentialSummary[] }>('/api/credentials');
  }

  addCredential(providerName: string, token: string, label?: string, instanceUrl?: string) {
    return this.http.post<CredentialSummary>('/api/credentials', { providerName, token, label, instanceUrl });
  }

  deleteCredential(id: string) {
    return this.http.delete(`/api/credentials/${id}`);
  }

  listProviderProjects(credentialId: string) {
    return this.http.get<{ projects: ProviderProject[] }>(`/api/credentials/${credentialId}/projects`);
  }

  listRepos(page = 1, perPage = 30, search?: string) {
    const params: Record<string, string | number> = { page, perPage };
    if (search) {
      params['search'] = search;
    }
    return this.http.get<{ repos: GitHubRepo[]; page: number; hasMore: boolean }>('/api/github/repos', { params });
  }

  /** Whether a project can be uploaded instead of connected from GitHub, and the largest zip taken. */
  getUploadAvailability() {
    return this.http.get<{ available: boolean; maxArchiveBytes: number }>('/api/uploads/availability');
  }

  uploadProject(zip: Blob, name: string) {
    return this.http.post<ProjectUpload>('/api/uploads', zip, { params: { name }, headers: { 'Content-Type': 'application/zip' } });
  }

  uploadProjectVersion(uploadId: string, zip: Blob) {
    return this.http.post<ProjectUpload>(`/api/uploads/${uploadId}/versions`, zip, { headers: { 'Content-Type': 'application/zip' } });
  }

  getUpload(uploadId: string) {
    return this.http.get<UploadDetail>(`/api/uploads/${uploadId}`);
  }

  acceptUploadChange(uploadId: string, number: number) {
    return this.http.post<void>(`/api/uploads/${uploadId}/changes/${number}/accept`, null);
  }

  listBranches(owner: string, repo: string) {
    return this.http.get<{ branches: GitHubBranch[] }>(`/api/github/repos/${owner}/${repo}/branches`);
  }

  listRepoContents(owner: string, repo: string, path: string, gitRef: string) {
    const params: Record<string, string> = { ref: gitRef };
    if (path) {
      params['path'] = path;
    }
    return this.http.get<{ path: string; directories: GitHubContentDirectory[] }>(
      `/api/github/repos/${owner}/${repo}/contents`,
      { params }
    );
  }

  detectBuildProfile(owner: string, repo: string, path: string, gitRef: string) {
    const params: Record<string, string> = { ref: gitRef };
    if (path) {
      params['path'] = path;
    }
    return this.http.get<FrontendBuildProfile>(
      `/api/github/repos/${owner}/${repo}/build-profile`,
      { params }
    );
  }

  detectServerBuildProfile(owner: string, repo: string, path: string, gitRef: string) {
    const params: Record<string, string> = { ref: gitRef };
    if (path) {
      params['path'] = path;
    }
    return this.http.get<ServerBuildProfile>(
      `/api/github/repos/${owner}/${repo}/server-build-profile`,
      { params }
    );
  }

  detectDatabaseRequirements(owner: string, repo: string, path: string, gitRef: string) {
    const params: Record<string, string> = { ref: gitRef };
    if (path) {
      params['path'] = path;
    }
    return this.http.get<DatabaseRequirementProfile>(
      `/api/github/repos/${owner}/${repo}/database-requirements`,
      { params }
    );
  }

  getDeploymentPlan(owner: string, repo: string, gitRef: string) {
    return this.http.get<DeploymentPlan>(
      `/api/github/repos/${owner}/${repo}/deployment-plan`,
      { params: { ref: gitRef } }
    );
  }

  scanDeploymentReadiness(owner: string, repo: string, ref: string, parts: DeploymentPlanPart[]) {
    return this.http.post<DeploymentReadinessResult>(
      `/api/github/repos/${owner}/${repo}/deployment-readiness`,
      { ref, parts }
    );
  }

  generateDeploymentSetup(
    owner: string,
    repo: string,
    ref: string,
    parts: DeploymentPlanPart[],
    projectId?: string,
    forceRegenerate = false
  ): Observable<DeploymentSetupStreamEvent> {
    return new Observable<DeploymentSetupStreamEvent>((subscriber) => {
      const abortController = new AbortController();
      const timeoutId = window.setTimeout(() => abortController.abort(), ApiService.claudeAgentTimeoutMs);

      const run = async (): Promise<void> => {
        try {
          const token = localStorage.getItem('deployai_access_token');
          const response = await fetch(`/api/github/repos/${owner}/${repo}/deployment-setup`, {
            method: 'POST',
            headers: {
              'Content-Type': 'application/json',
              ...(token ? { Authorization: `Bearer ${token}` } : {})
            },
            body: JSON.stringify({
              gitRef: ref,
              parts,
              projectId: projectId ?? null,
              forceRegenerate
            }),
            signal: abortController.signal
          });

          const contentType = response.headers.get('content-type') ?? '';
          if (!response.ok && contentType.includes('application/json')) {
            const body = (await response.json()) as { error?: { code?: string; message?: string } };
            subscriber.next({
              type: 'error',
              code: body.error?.code ?? 'setup_generation_failed',
              message: body.error?.message ?? 'Could not generate deployment files.'
            });
            subscriber.complete();
            return;
          }

          if (!response.body) {
            subscriber.error(new Error('No response body from setup stream.'));
            return;
          }

          const reader = response.body.getReader();
          const decoder = new TextDecoder();
          let buffer = '';

          while (true) {
            const { done, value } = await reader.read();
            if (done) {
              break;
            }

            buffer += decoder.decode(value, { stream: true });
            const lines = buffer.split('\n');
            buffer = lines.pop() ?? '';

            for (const line of lines) {
              const trimmed = line.trim();
              if (!trimmed) {
                continue;
              }

              const event = JSON.parse(trimmed) as DeploymentSetupStreamEvent;
              subscriber.next(event);

              if (event.type === 'complete' || event.type === 'error') {
                subscriber.complete();
                return;
              }
            }
          }

          subscriber.complete();
        } catch (error) {
          if (abortController.signal.aborted) {
            subscriber.next({
              type: 'error',
              code: 'claude_request_timeout',
              message:
                'Setup generation timed out. Try again — large repositories can take several minutes.'
            });
            subscriber.complete();
            return;
          }

          subscriber.error(error);
        } finally {
          window.clearTimeout(timeoutId);
        }
      };

      void run();

      return () => {
        window.clearTimeout(timeoutId);
        abortController.abort();
      };
    });
  }

  /**
   * The setup pull request this repository already has open, so the merge can be offered again
   * after a reload rather than stranding the change somewhere only GitHub can finish.
   */
  findPendingDeploymentSetup(owner: string, repo: string, ref: string) {
    return this.http.get<{ pending: PendingDeploymentSetup | null }>(
      `/api/github/repos/${owner}/${repo}/deployment-setup/pending`,
      { params: { ref } }
    );
  }

  mergeDeploymentSetup(owner: string, repo: string, pullRequestNumber: number, projectId?: string) {
    return this.http.post<DeploymentSetupMergeResult>(
      `/api/github/repos/${owner}/${repo}/deployment-setup/merge`,
      { pullRequestNumber, projectId: projectId ?? null }
    );
  }

  useDeploymentSetupBranch(projectId: string, branch: string) {
    return this.http.post<{ branch: string }>(
      `/api/projects/${projectId}/deployment-setup/use-branch`,
      { branch }
    );
  }

  useBranchAndDeploy(projectId: string, branch: string, deploy = true) {
    return this.http.post<UseBranchDeployResult>(
      `/api/projects/${projectId}/use-branch-and-deploy`,
      { branch, deploy }
    );
  }

  getProjectDeploymentReadiness(projectId: string, ref?: string) {
    const params = ref ? { ref } : undefined;
    return this.http.get<DeploymentReadinessResult>(
      `/api/projects/${projectId}/deployment-readiness`,
      { params }
    );
  }

  getProjects() {
    return this.http.get<{ projects: ProjectSummary[] }>('/api/projects');
  }

  getProject(id: string) {
    return this.http.get<ProjectDetail>(`/api/projects/${id}`);
  }

  createProject(payload: {
    name: string;
    githubRepoFullName: string;
    defaultBranch: string;
    logoKey?: string | null;
    includePostgres?: boolean;
    includeRedis?: boolean;
    targets: { providerName: string; credentialId: string; providerProjectId: string; config?: string }[];
  }) {
    return this.http.post<ProjectDetail>('/api/projects', payload);
  }

  /** Credentials saved once on the account, reused by every app that asks for them. */
  getAccountSecrets() {
    return this.http.get<{ secrets: AccountSecret[] }>('/api/account/secrets');
  }

  /** Omit a field to leave it unchanged; send an empty string to clear it. */
  saveAccountSecrets(payload: { gitHubAppId?: string; gitHubAppPrivateKey?: string }) {
    return this.http.put<{ secrets: AccountSecret[] }>('/api/account/secrets', payload);
  }

  createProjectFromPlan(payload: {
    name: string;
    githubRepoFullName: string;
    defaultBranch: string;
    logoKey?: string | null;
    includePostgres?: boolean;
    includeRedis?: boolean;
    parts: {
      role: string;
      providerName: string;
      credentialId: string;
      providerProjectId: string;
      rootDirectory?: string | null;
      serviceDirectory?: string | null;
      buildCommand?: string | null;
      installCommand?: string | null;
      startCommand?: string | null;
      outputDirectory?: string | null;
      framework?: string | null;
      dockerfilePath?: string | null;
      /**
       * Set on the website part of a single-origin compose plan, whose server half never becomes a
       * target of its own — the one application hosts both, so the target has to carry both.
       */
      composeFileLocation?: string | null;
      domainServiceName?: string | null;
      /**
       * The domain the user asked for. Persisted with the target rather than only sent at create,
       * because a compose app cannot be given a domain until its first deploy has happened.
       */
      customDomain?: string | null;
      composeServerDirectory?: string | null;
      /** Where the api's Docker build actually runs from, when that differs from its own source directory. */
      composeServerRootDirectory?: string | null;
      composeServerFramework?: string | null;
      /**
       * The detected unit this part was planned from; stored as the target's binding so the first
       * deploy does not have to guess one. Omitted when the wizard knows none.
       */
      detectionUnitPath?: string | null;
    }[];
    /** Declared workers and cron jobs the user confirmed; omitted when none were chosen. */
    confirmedProcesses?: ConfirmedProcess[];
    /** MySQL, MariaDB and MongoDB the user chose for a Coolify server; omitted when none were. */
    requestedDatastores?: RequestedDatastore[];
  }) {
    return this.http.post<ProjectDetail>('/api/projects/from-plan', payload);
  }

  getProjectDatastores(projectId: string) {
    return this.http.get<ProjectDatastoresResponse>(`/api/projects/${projectId}/datastores`);
  }

  /** Adds a datastore the repository does not declare; with no version, Coolify's default is used. */
  addProjectDatastore(
    projectId: string,
    payload: { engine: DatastoreEngine; version?: string | null; name?: string | null }
  ) {
    return this.http.post<ProjectDatastore>(`/api/projects/${projectId}/datastores`, payload);
  }

  /** Asks for a listed datastore to be created; the returned lines say what DeployAt did. */
  requestProjectDatastore(projectId: string, datastoreId: string) {
    return this.http.post<RequestProjectDatastoreResponse>(
      `/api/projects/${projectId}/datastores/${datastoreId}/request`,
      {}
    );
  }

  updateProject(
    id: string,
    payload: {
      name?: string;
      defaultBranch?: string;
      logoKey?: string | null;
      autoDeployEnabled?: boolean;
      waitForChecksBeforeDeploy?: boolean;
      previewsEnabled?: boolean;
      /**
       * For an existing target (sent with its `id`), `config` is a partial update merged into the
       * stored config: keys left out are kept, a key sent as null or '' is cleared, role is ignored.
       */
      targets?: { id?: string; providerName: string; credentialId: string; providerProjectId: string; config?: string }[];
    }
  ) {
    return this.http.put<ProjectDetail>(`/api/projects/${id}`, payload);
  }

  getNotificationPreferences() {
    return this.http.get<NotificationPreferencesResponse>('/api/notifications/preferences');
  }

  updateNotificationPreferences(payload: { emailOnSuccess: boolean; emailOnFailure: boolean }) {
    return this.http.put<NotificationPreferencesResponse>('/api/notifications/preferences', payload);
  }

  deleteProject(id: string) {
    return this.http.delete(`/api/projects/${id}`);
  }

  /** The DNS providers that can be connected, each describing the inputs it needs. */
  listDnsProviders() {
    return this.http.get<{ providers: DnsProviderInfo[] }>('/api/dns/providers');
  }

  listDnsConnections() {
    return this.http.get<{ connections: DnsConnectionSummary[] }>('/api/dns/connections');
  }

  /** Validates the credentials against the provider and only stores them if they work. */
  createDnsConnection(payload: {
    fields: Record<string, string>;
    providerName?: string;
    label?: string;
  }) {
    return this.http.post<DnsConnectionDetail>('/api/dns/connections', payload);
  }

  /**
   * Asks the provider for access and returns the link the account holder has to approve.
   *
   * The verifier that makes the later poll safe stays on the server and is deliberately absent
   * from this response — holding it here would put it in the browser, which is the one place it
   * must never be.
   */
  beginDnsAuthorization(payload: { providerName: string; label?: string }) {
    return this.http.post<DnsAuthorizationStart>('/api/dns/authorizations', payload);
  }

  /**
   * Asks whether the approval has happened yet.
   *
   * The connection is stored by the server on the first successful poll, because the secret is
   * returned exactly once — so an `Approved` response has already been persisted and there is
   * nothing for the caller to save.
   */
  pollDnsAuthorization(requestToken: string, payload: { providerName: string; label?: string }) {
    return this.http.post<DnsAuthorizationPoll>(
      `/api/dns/authorizations/${requestToken}/poll`,
      payload
    );
  }

  /** Re-read from the provider every time — a zone waiting on its registrar becomes usable later. */
  listDnsZones(connectionId: string) {
    return this.http.get<{ zones: DnsZone[]; connection: DnsConnectionSummary; message: string }>(
      `/api/dns/connections/${connectionId}/zones`
    );
  }

  /** What disconnecting would do, in plain words, before anything is done. */
  getDnsDisconnectImpact(connectionId: string) {
    return this.http.get<DnsDisconnectImpact>(`/api/dns/connections/${connectionId}/impact`);
  }

  deleteDnsConnection(connectionId: string) {
    return this.http.delete(`/api/dns/connections/${connectionId}`);
  }

  /**
   * Prices a domain and records the quote. Spends nothing, but the registrar allows only one check
   * every ten seconds — so this is called on a deliberate search, never on a keystroke.
   */
  searchDomains(projectId: string, payload: { name: string; deployTargetId?: string }) {
    return this.http.post<{ results: DomainSearchResult[] }>(
      `/api/projects/${projectId}/domains/search`,
      payload
    );
  }

  /** Spends real money. Takes the quote id, so the price is the server's word rather than ours. */
  purchaseDomain(projectId: string, payload: { quoteId: string; agreeToTerms: boolean }) {
    return this.http.post<DomainPurchaseResult>(
      `/api/projects/${projectId}/domains/purchase`,
      payload
    );
  }

  getDomains(projectId: string) {
    return this.http.get<ProjectDomain[]>(`/api/projects/${projectId}/domains`);
  }

  /**
   * Names the project could use without the user configuring anything: one under DeployAI's own
   * zone, plus any zones their connected DNS accounts can write to.
   */
  getDomainOptions(projectId: string) {
    return this.http.get<DomainOptions>(`/api/projects/${projectId}/domains/options`);
  }

  attachDomain(projectId: string, payload: { deployTargetId: string; domain: string }) {
    return this.http.post<ProjectDomain>(`/api/projects/${projectId}/domains`, payload);
  }

  /** Starts the checks over. The button a domain needs after ending up unverifiable. */
  recheckDomain(projectId: string, domainId: string) {
    return this.http.post<ProjectDomain>(
      `/api/projects/${projectId}/domains/${domainId}/recheck`,
      {}
    );
  }

  removeDomain(projectId: string, domainId: string) {
    return this.http.delete(`/api/projects/${projectId}/domains/${domainId}`);
  }

  provisionRailwayDatabases(projectId: string, payload: { postgres: boolean; redis: boolean }) {
    return this.http.post<ProjectDetail>(`/api/projects/${projectId}/railway-databases`, payload);
  }

  autoProvisionRailwayDatabases(projectId: string) {
    return this.http.post<ProjectDetail>(`/api/projects/${projectId}/railway-databases/auto`, {});
  }

  getProjectServices(projectId: string) {
    return this.http.get<ProjectServicesResponse>(`/api/projects/${projectId}/services`);
  }

  getProjectServiceStatus(projectId: string, targetId: string) {
    return this.http.get<ProjectServiceStatus>(`/api/projects/${projectId}/services/${targetId}/status`);
  }

  redeployProjectService(projectId: string, targetId: string) {
    return this.http.post<{ message: string }>(`/api/projects/${projectId}/services/${targetId}/redeploy`, {});
  }

  redeployDeployTarget(projectId: string, deployTargetId: string, branch?: string) {
    return this.http.post<TriggerDeploymentResponse>(
      `/api/projects/${projectId}/deployments/targets/${deployTargetId}`,
      { branch }
    );
  }

  syncEnvironmentUrls(projectId: string, redeployRailway = true) {
    return this.http.post<EnvironmentSyncResult>(
      `/api/projects/${projectId}/environment/sync`,
      {},
      { params: { redeployRailway: String(redeployRailway) } }
    );
  }

  getEnvironmentSyncStatus(projectId: string) {
    return this.http.get<{ synced: boolean } & Partial<EnvironmentSyncState>>(
      `/api/projects/${projectId}/environment/sync`
    );
  }

  removeProjectService(projectId: string, targetId: string) {
    return this.http.delete<ProjectServicesResponse>(`/api/projects/${projectId}/services/${targetId}`);
  }

  getDataServiceInfo(projectId: string, targetId: string) {
    return this.http.get<DataServiceInfo>(`/api/projects/${projectId}/services/${targetId}/data-info`);
  }

  /**
   * Pins one field of one detected unit against re-detection (doc 14 DD-5). One row per call: there is
   * deliberately no endpoint that saves a unit's whole spec.
   */
  setSpecOverride(projectId: string, request: SetSpecOverrideRequest) {
    return this.http.put<unknown>(`/api/projects/${projectId}/spec-overrides`, request);
  }

  /** Every stored choice of the project, read against detection at `ref` (its default branch when omitted). */
  listSpecOverrides(projectId: string, ref?: string) {
    return this.http.get<SpecOverrideList>(`/api/projects/${projectId}/spec-overrides`,
      ref ? { params: { ref } } : {});
  }

  /** Removes one choice, so the field goes back to what detection finds. */
  deleteSpecOverride(projectId: string, unitPath: string, field: SpecOverrideField) {
    return this.http.delete<void>(`/api/projects/${projectId}/spec-overrides`, { params: { unitPath, field } });
  }

  /** What the branch comparison says before Publish (plan item 5.2); read-only, deploys nothing. */
  checkPublishBranch(projectId: string) {
    return this.http.get<BranchCheck>(`/api/projects/${projectId}/publish/branch-check`);
  }

  /** Publish in one step (plan item 4.21): deploys, or names the files DeployAt adds after one approval. */
  publish(projectId: string, approveSetupFiles: boolean) {
    return this.http.post<PublishResult>(`/api/projects/${projectId}/publish`, { approveSetupFiles });
  }

  /**
   * Starts a deploy of every target. `deployAnyway` is the user's choice to build past a finding
   * DeployAt stopped the last deploy on as certain to fail (owner decision D-I).
   */
  triggerDeployment(projectId: string, branch?: string, deployAnyway = false) {
    return this.http.post<TriggerDeploymentResponse>(
      `/api/projects/${projectId}/deployments`,
      deployAnyway ? { branch, deployAnyway } : { branch }
    );
  }

  listDeployments(projectId: string, page = 1) {
    return this.http.get<{ deployments: DeploymentSummary[]; page: number; hasMore: boolean }>(
      `/api/projects/${projectId}/deployments`,
      { params: { page } }
    );
  }

  getDeployment(id: string) {
    return this.http.get<DeploymentDetail>(`/api/deployments/${id}`);
  }

  verifyDeployment(id: string, scope: DeploymentVerificationScope) {
    return this.http.post<DeploymentVerificationResult>(`/api/deployments/${id}/verify`, {}, { params: { scope } });
  }

  /** Every project's current check state, read from what the last sweep recorded — no live probing. */
  getFleetHealth() {
    return this.http.get<FleetHealthResponse>('/api/fleet/health');
  }

  /** Re-checks everything now, rather than waiting for the next scheduled sweep. */
  runFleetSweep() {
    return this.http.post<{ jobId: string; scope: string }>('/api/fleet/sweep', {});
  }

  verifyProjectNow(projectId: string) {
    return this.http.post<{ runId: string; status: string; summary: string }>(
      `/api/fleet/projects/${projectId}/verify`,
      {}
    );
  }

  getProjectCheckHistory(projectId: string, checkId?: string) {
    const params = checkId ? { checkId } : undefined;
    return this.http.get<{ history: FleetCheckHistoryEntry[] }>(
      `/api/fleet/projects/${projectId}/history`,
      { params }
    );
  }

  getDeploymentLogs(id: string, target?: string) {
    const params = target ? { target } : undefined;
    return this.http.get<{ logs: DeploymentLogLine[] }>(`/api/deployments/${id}/logs`, { params });
  }

  restoreDeployment(id: string) {
    return this.http.post<{
      deploymentId: string;
      status: string;
      targets: { providerName: string; status: RestoreTargetStatus; message?: string | null }[];
    }>(`/api/deployments/${id}/restore`, {});
  }

  /** Each service's recent releases (plan 4.7). */
  getReleases(projectId: string) {
    return this.http.get<{ services: ServiceReleases[] }>(`/api/projects/${projectId}/releases`);
  }

  /** Goes back to one service's earlier release; the API holds auto-deploy until resumed. */
  rollbackRelease(deploymentTargetId: string) {
    return this.http.post<RollbackResponse>(`/api/releases/${deploymentTargetId}/rollback`, {});
  }

  /** Ends the hold a rollback put on automatic deploys. */
  resumeAutoDeploy(projectId: string) {
    return this.http.post<void>(`/api/projects/${projectId}/auto-deploy/resume`, {});
  }

  generateDeploymentFix(deploymentId: string, targetId: string): Observable<DeploymentFixStreamEvent> {
    return this.streamDeploymentFix(`/api/deployments/${deploymentId}/targets/${targetId}/fix`, {});
  }

  generateVerificationFix(
    deploymentId: string,
    checkId: string,
    targetId?: string
  ): Observable<DeploymentFixStreamEvent> {
    return this.streamDeploymentFix(`/api/deployments/${deploymentId}/verification-fix`, {
      checkId,
      targetId: targetId ?? null
    });
  }

  private streamDeploymentFix(url: string, body: unknown): Observable<DeploymentFixStreamEvent> {
    return new Observable<DeploymentFixStreamEvent>((subscriber) => {
      const abortController = new AbortController();
      const timeoutId = window.setTimeout(() => abortController.abort(), ApiService.claudeAgentTimeoutMs);

      const run = async (): Promise<void> => {
        try {
          const token = localStorage.getItem('deployai_access_token');
          const response = await fetch(url, {
            method: 'POST',
            headers: {
              'Content-Type': 'application/json',
              ...(token ? { Authorization: `Bearer ${token}` } : {})
            },
            body: JSON.stringify(body),
            signal: abortController.signal
          });

          const contentType = response.headers.get('content-type') ?? '';
          if (!response.ok && contentType.includes('application/json')) {
            const parsed = (await response.json()) as { error?: { code?: string; message?: string } };
            subscriber.next({
              type: 'error',
              code: parsed.error?.code ?? 'fix_generation_failed',
              message: parsed.error?.message ?? 'Could not generate a fix with Claude.'
            });
            subscriber.complete();
            return;
          }

          if (!response.body) {
            subscriber.error(new Error('No response body from fix stream.'));
            return;
          }

          const reader = response.body.getReader();
          const decoder = new TextDecoder();
          let buffer = '';

          while (true) {
            const { done, value } = await reader.read();
            if (done) {
              break;
            }

            buffer += decoder.decode(value, { stream: true });
            const lines = buffer.split('\n');
            buffer = lines.pop() ?? '';

            for (const line of lines) {
              const trimmed = line.trim();
              if (!trimmed) {
                continue;
              }

              const event = JSON.parse(trimmed) as DeploymentFixStreamEvent;
              subscriber.next(event);

              if (event.type === 'complete' || event.type === 'error') {
                subscriber.complete();
                return;
              }
            }
          }

          subscriber.complete();
        } catch (err) {
          if ((err as Error).name === 'AbortError') {
            subscriber.next({
              type: 'error',
              code: 'claude_request_timeout',
              message: 'Fix generation timed out. Try again — large repositories can take several minutes.'
            });
            subscriber.complete();
            return;
          }

          subscriber.error(err);
        } finally {
          window.clearTimeout(timeoutId);
        }
      };

      void run();
      return () => {
        window.clearTimeout(timeoutId);
        abortController.abort();
      };
    });
  }

  mergeDeploymentFix(owner: string, repo: string, pullRequestNumber: number) {
    return this.http.post<{ merged: boolean }>(
      `/api/github/repos/${owner}/${repo}/deployment-fix/merge`,
      { pullRequestNumber }
    );
  }

  getProviderHealth() {
    return this.http.get<{ providers: { name: string; status: string; message?: string | null }[] }>(
      '/api/health/providers'
    );
  }

  getVercelLoginUrl(returnUrl?: string) {
    const params = returnUrl ? { returnUrl } : undefined;
    return this.http.get<{ url: string }>('/api/auth/vercel/login-url', { params });
  }

  getRailwayLoginUrl(returnUrl?: string) {
    const params = returnUrl ? { returnUrl } : undefined;
    return this.http.get<{ url: string }>('/api/auth/railway/login-url', { params });
  }

  createVercelProject(
    credentialId: string,
    name: string,
    githubRepoFullName: string,
    profile?: FrontendBuildProfile
  ) {
    return this.http.post<{ project: ProviderProject }>('/api/credentials/vercel/projects', {
      credentialId,
      name,
      githubRepoFullName,
      rootDirectory: profile?.rootDirectory,
      outputDirectory: profile?.outputDirectory,
      buildCommand: profile?.buildCommand,
      installCommand: profile?.installCommand,
      framework: profile?.framework
    });
  }

  createRailwayProject(
    credentialId: string,
    name: string,
    githubRepoFullName: string,
    profile?: ServerBuildProfile
  ) {
    return this.http.post<{ project: ProviderProject }>('/api/credentials/railway/projects', {
      credentialId,
      name,
      githubRepoFullName,
      rootDirectory: profile?.rootDirectory,
      buildCommand: profile?.buildCommand,
      installCommand: profile?.installCommand,
      framework: profile?.framework,
      dockerfilePath: profile?.dockerfilePath,
      serviceDirectory: profile?.serviceDirectory,
      startCommand: profile?.startCommand
    });
  }

  /** `repository` (owner/name) lets the API pick the only GitHub App that can read it (plan item 4.24). */
  listCoolifyInfrastructure(credentialId: string, repository?: string) {
    return this.http.get<CoolifyInfrastructure>(`/api/credentials/${credentialId}/coolify/infrastructure`, {
      params: repository ? { repository } : {}
    });
  }

  listCoolifyProjectEnvironments(credentialId: string, projectUuid: string) {
    return this.http.get<{ environments: CoolifyInfrastructureResource[] }>(
      `/api/credentials/${credentialId}/coolify/projects/${projectUuid}/environments`
    );
  }

  createCoolifyProject(
    credentialId: string,
    name: string,
    githubRepoFullName: string,
    gitBranch: string,
    options?: {
      isPrivateRepository?: boolean;
      coolifyProjectUuid?: string;
      /** Creates (or reuses, by name) a Coolify project instead of picking an existing uuid. */
      coolifyProjectName?: string;
      coolifyServerUuid?: string;
      coolifyEnvironmentName?: string;
      coolifyGithubAppUuid?: string;
      buildPack?: CoolifyBuildPack;
      rootDirectory?: string;
      outputDirectory?: string;
      buildCommand?: string;
      installCommand?: string;
      startCommand?: string;
      framework?: string;
      dockerfilePath?: string;
      serviceDirectory?: string;
      /** Which part this app is; the server binds detection to the server, not the only website. */
      role?: 'website' | 'server';
      /** Path to the compose file; its presence is what selects the compose build pack. */
      composeFileLocation?: string;
      customDomain?: string;
      /** Compose service the domain attaches to — the rest stay internal. */
      domainServiceName?: string;
    }
  ) {
    return this.http.post<{ project: ProviderProject; detection?: CoolifyCreationDetection }>('/api/credentials/coolify/projects', {
      credentialId,
      name,
      githubRepoFullName,
      gitBranch,
      isPrivateRepository: options?.isPrivateRepository ?? false,
      coolifyProjectUuid: options?.coolifyProjectUuid,
      coolifyProjectName: options?.coolifyProjectName,
      coolifyServerUuid: options?.coolifyServerUuid,
      coolifyEnvironmentName: options?.coolifyEnvironmentName,
      coolifyGithubAppUuid: options?.coolifyGithubAppUuid,
      buildPack: options?.buildPack,
      rootDirectory: options?.rootDirectory,
      outputDirectory: options?.outputDirectory,
      buildCommand: options?.buildCommand,
      installCommand: options?.installCommand,
      startCommand: options?.startCommand,
      framework: options?.framework,
      dockerfilePath: options?.dockerfilePath,
      serviceDirectory: options?.serviceDirectory,
      role: options?.role,
      composeFileLocation: options?.composeFileLocation,
      customDomain: options?.customDomain,
      domainServiceName: options?.domainServiceName
    });
  }

  listProjectEnvVars(credentialId: string, projectId: string) {
    return this.http.get<{ envVars: ProviderEnvVar[] }>(
      `/api/credentials/${credentialId}/projects/${encodeURIComponent(projectId)}/env`
    );
  }

  upsertProjectEnvVar(
    credentialId: string,
    projectId: string,
    payload: { key: string; value: string; type?: string; targets?: string[] }
  ) {
    return this.http.post<{ envVar: ProviderEnvVar }>(
      `/api/credentials/${credentialId}/projects/${encodeURIComponent(projectId)}/env`,
      payload
    );
  }

  deleteProjectEnvVar(credentialId: string, projectId: string, envVarId: string) {
    return this.http.delete(
      `/api/credentials/${credentialId}/projects/${encodeURIComponent(projectId)}/env/${envVarId}`
    );
  }

  // Object storage lives under /api/storage rather than /api/credentials: a bucket is not a
  // deploy target, and the two are kept apart so storage can never reach a deploy-target picker.
  listStorageConnections() {
    return this.http.get<{ connections: StorageConnectionSummary[] }>('/api/storage/connections');
  }

  createStorageConnection(payload: {
    providerName?: string;
    endpoint: string;
    region?: string;
    accessKey: string;
    secretKey: string;
    label?: string;
  }) {
    return this.http.post<StorageConnectionSummary>('/api/storage/connections', payload);
  }

  deleteStorageConnection(id: string) {
    return this.http.delete(`/api/storage/connections/${id}`);
  }

  listStorageBuckets(id: string) {
    return this.http.get<{ buckets: StorageBucket[] }>(`/api/storage/connections/${id}/buckets`);
  }

  /** Detected env vars for a repo, with server-side suggestions (generated secrets, storage keys). */
  getEnvSchema(owner: string, repo: string, gitRef: string, serverPath?: string) {
    const params: Record<string, string> = { ref: gitRef };
    if (serverPath) {
      params['serverPath'] = serverPath;
    }
    // The coverage fields are as important as the variables. Typing this as `{ vars }` alone
    // discarded them at the boundary, so an unreadable repository and a genuinely config-free one
    // looked identical to the wizard — which is how an app deployed with nothing set and
    // crash-looped on missing Jwt settings.
    return this.http.get<{
      vars: EnvSchemaVar[];
      scanned: string[];
      notFound: string[];
      inconclusive: boolean;
      projectDirectory: string;
      searchedIn: string[];
    }>(
      `/api/github/repos/${owner}/${repo}/env-schema`,
      { params }
    );
  }

  /**
   * Persists env vars (encrypted) and pushes them onto the project's Coolify app.
   *
   * `targetId` decides which app receives them. Omitting it makes the server pick, and its pick is
   * the website — so a split deploy sends server-side configuration to the frontend container,
   * where nothing reads it and nothing reports that it went astray.
   */
  setComposeEnvironment(
    projectId: string,
    variables: { key: string; value: string; isSecret: boolean }[],
    targetId?: string
  ) {
    return this.http.post<{ applied: string[] }>(
      `/api/projects/${projectId}/environment/compose${targetId ? `?targetId=${targetId}` : ''}`,
      { variables }
    );
  }

  /** The env vars DeployAI manages for this app — for viewing and editing after deploy. */
  getEnvironment(projectId: string) {
    return this.http.get<{ variables: EnvVariable[]; unreadable: UnreadableEnvTarget[] }>(
      `/api/projects/${projectId}/environment`
    );
  }

  /**
   * Configuration a target's container said it was missing, read from its own startup output.
   *
   * `readable: false` means the logs could not be read at all — a stopped container is the usual
   * cause, and it is exactly the state this is for — so it must not be shown as "nothing missing".
   */
  getMissingConfiguration(projectId: string, targetId: string) {
    return this.http.get<{
      missing: MissingConfigurationItem[];
      readable: boolean;
      reason?: string;
      message?: string;
    }>(`/api/projects/${projectId}/environment/missing`, { params: { targetId } });
  }

  /** Removes a single env var from the live app and DeployAI's store. */
  /**
   * Downloads the project's settings as a .env file — the only recovery path for secrets DeployAI
   * generated, since the provider stores them write-only and will not return them.
   */
  exportEnvironment(projectId: string) {
    return this.http.get(`/api/projects/${projectId}/environment/export`, { responseType: 'blob' });
  }

  /** Asks DeployAI to invent a value, so a secret is never typed by hand. */
  generateEnvValue(projectId: string, key: string) {
    return this.http.get<{ value: string }>(
      `/api/projects/${projectId}/environment/generated-value?key=${encodeURIComponent(key)}`
    );
  }

  /** `targetId` names the app to remove it from; without it the API removes from the website. */
  deleteEnvironmentVariable(projectId: string, key: string, targetId?: string) {
    return this.http.delete<{ deleted: string }>(
      `/api/projects/${projectId}/environment/${encodeURIComponent(key)}${targetId ? `?targetId=${targetId}` : ''}`
    );
  }

  /**
   * Copies a storage connection out of an app that already has one. Hetzner only issues S3
   * credentials through their Console, so this is as close to automatic as the connection gets.
   */
  importStorageConnection(payload: { credentialId: string; providerProjectId: string; label?: string }) {
    return this.http.post<{ connection: StorageConnectionSummary; bucket: string }>(
      '/api/storage/connections/import',
      payload
    );
  }

  createStorageBucket(id: string, name: string) {
    return this.http.post<{ bucket: StorageBucket }>(
      `/api/storage/connections/${id}/buckets`,
      { name }
    );
  }

  /** The app's services: servers, websites, and the workers and cron jobs its repository declares. */
  listAppServices(projectId: string) {
    return this.http.get<{ services: AppService[] }>(`/api/projects/${projectId}/app-services`);
  }

  /** Confirms a service, so DeployAt runs it from the next deploy. */
  confirmAppService(projectId: string, serviceId: string) {
    return this.http.post<AppService>(`/api/projects/${projectId}/app-services/${serviceId}/confirm`, {});
  }

  /** Stops DeployAt running a declared service. Nothing is deleted. */
  unconfirmAppService(projectId: string, serviceId: string) {
    return this.http.post<{ service: AppService; message: string }>(
      `/api/projects/${projectId}/app-services/${serviceId}/unconfirm`,
      {}
    );
  }

  /** Makes a server public (`web`) or private (`private`). */
  setAppServiceKind(projectId: string, serviceId: string, kind: ServiceKind.Web | ServiceKind.Private) {
    return this.http.put<AppService>(`/api/projects/${projectId}/app-services/${serviceId}/kind`, { kind });
  }

  /** The project's persistent volumes, with the warning a volume always carries (plan 3.42). */
  getProjectVolumes(projectId: string) {
    return this.http.get<ProjectVolumesResponse>(`/api/projects/${projectId}/volumes`);
  }

  /** Adds a volume to a server or worker; asking for it is the consent, so it is created on the next deploy. */
  addProjectVolume(projectId: string, payload: { serviceId: string; name: string; mountPath: string }) {
    return this.http.post<ProjectVolume>(`/api/projects/${projectId}/volumes`, payload);
  }

  /** Agrees to a volume the repository declares, so the next deploy creates it. */
  confirmProjectVolume(projectId: string, volumeId: string) {
    return this.http.post<ProjectVolume>(`/api/projects/${projectId}/volumes/${volumeId}/confirm`, {});
  }

  /** Removes a volume. Its files are deleted only after the removal is approved in Removals. */
  removeProjectVolume(projectId: string, volumeId: string) {
    return this.http.delete<RemoveProjectVolumeResponse>(`/api/projects/${projectId}/volumes/${volumeId}`);
  }

  /** A cron job's recent runs, newest first. */
  getCronRuns(projectId: string, serviceId: string) {
    return this.http.get<CronRunsResult>(`/api/projects/${projectId}/app-services/${serviceId}/runs`);
  }

  /** What DeployAt proposes to delete, open and recently decided, newest first. */
  listRemovals(projectId: string) {
    return this.http.get<{ removals: RemovalProposal[] }>(`/api/projects/${projectId}/removals`);
  }

  /** Approves a removal; it is applied on the next deploy, not now. 409 when it can no longer be decided. */
  approveRemoval(projectId: string, id: string) {
    return this.http.post<RemovalProposal>(`/api/projects/${projectId}/removals/${id}/approve`, {});
  }

  /** Dismisses a removal; DeployAt does not ask about it again. 409 when it can no longer be decided. */
  dismissRemoval(projectId: string, id: string) {
    return this.http.post<RemovalProposal>(`/api/projects/${projectId}/removals/${id}/dismiss`, {});
  }

  /**
   * Runs the site and the API as one compose app or as two apps (plan item 4.17). Switching to two
   * apps creates the API's Coolify application; no application is ever deleted here, only proposed
   * for removal in Removals.
   */
  changeProjectShape(projectId: string, planKind: DeploymentPlanKind) {
    return this.http.post<ProjectShapeChange>(`/api/projects/${projectId}/shape`, { planKind });
  }
}
