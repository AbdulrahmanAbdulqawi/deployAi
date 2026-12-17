export interface ApiErrorBody {
  error: {
    code: string;
    message: string;
  };
}

export enum DeploymentVerificationScope {
  Website = 'website',
  Server = 'server',
  Both = 'both',
}

export enum DeploymentFailureCategory {
  CodeBuild = 'code_build',
  Infrastructure = 'infrastructure',
  Unknown = 'unknown',
}

export enum VerificationCheckStatus {
  Passed = 'passed',
  Failed = 'failed',
  Warning = 'warning',
  Skipped = 'skipped',
  /** The check applies but could not run: nothing was learned. Never read as a pass. */
  Inconclusive = 'inconclusive',
}

/** Mirrors DeploymentPlanKindValues. */
export enum DeploymentPlanKind {
  Default = 'default',
  CoolifyFullStack = 'coolify-fullstack',
  CoolifyCompose = 'coolify-compose',
  CoolifySingle = 'coolify-single',
}

export interface GitHubRepo {
  fullName: string;
  defaultBranch: string;
  private: boolean;
}

export interface DeploymentPlanPart {
  role: string;
  providerName: string;
  rootDirectory?: string;
  serviceDirectory?: string;
  buildCommand?: string;
  installCommand?: string;
  startCommand?: string;
  outputDirectory?: string;
  framework?: string;
  dockerfilePath?: string;
  databaseEngine?: string;
  /** Set when one compose resource serves this part. */
  composeFileLocation?: string;
}

/** A plan part as the scan returns it: where detection found it, and why. */
export interface DetectedDeploymentPlanPart extends DeploymentPlanPart {
  unitPath?: string | null;
  evidence?: unknown;
}

/**
 * What the detection pipeline managed to read. `source: "unread"` or `inconclusive: true` means
 * the scan could not look — not that the repository needs nothing.
 */
export interface DeploymentPlanDetection {
  source: string;
  commitSha?: string | null;
  inconclusive: boolean;
  reasons: string[];
  ambiguities: { field: string; unitPath?: string | null; candidates: unknown; reason: string }[];
  unsupported: { unitPath: string; role: string }[];
  [key: string]: unknown;
}

export interface DeploymentPlan {
  planKind: DeploymentPlanKind;
  parts: DetectedDeploymentPlanPart[];
  confidence: 'high' | 'low';
  plainSummary: string;
  clarifyingQuestion?: {
    prompt: string;
    options: {
      id: string;
      label: string;
      description: string;
      resolvesToParts: DetectedDeploymentPlanPart[];
    }[];
  } | null;
  detection: DeploymentPlanDetection;
}

export interface ProjectSummary {
  id: string;
  name: string;
  logoKey?: string | null;
  githubRepoFullName: string;
  defaultBranch: string;
  targets: { providerName: string }[];
  latestDeployment?: {
    id: string;
    status: string;
    completedAt?: string;
    canRequestClaudeFix?: boolean;
    fixTargetId?: string;
  };
}

export interface ProjectTarget {
  id?: string;
  providerName: string;
  credentialId: string;
  providerProjectId: string;
  config?: string;
}

export interface ProjectDetail extends Omit<ProjectSummary, 'latestDeployment' | 'targets'> {
  targets: ProjectTarget[];
}

export interface DeploymentSummary {
  id: string;
  branch: string;
  gitCommitSha?: string;
  gitCommitMessage?: string;
  status: string;
  durationSeconds?: number;
  startedAt?: string;
  completedAt?: string;
  targets: {
    providerName: string;
    status: string;
    deployUrl?: string;
  }[];
}

export interface DeploymentFailureAnalysis {
  category: DeploymentFailureCategory;
  /** What happened (ReleaseFailureReasonValues); null for analyses stored before reasons existed. */
  reason?: string | null;
  summary: string;
  errorExcerpt?: string;
  referencedFiles: string[];
  errorCount?: number;
  canRequestClaudeFix: boolean;
}

export interface DeploymentDetail {
  id: string;
  projectId: string;
  branch: string;
  gitCommitSha?: string;
  gitCommitMessage?: string;
  status: string;
  triggeredBy?: string | null;
  startedAt?: string;
  completedAt?: string;
  durationSeconds?: number;
  targets: {
    id: string;
    deployTargetId: string;
    providerName: string;
    /** website, server, database or storage — dispatch on this, never on providerName. */
    role?: string | null;
    status: string;
    deployUrl?: string;
    startedAt?: string;
    completedAt?: string;
    stage?: string | null;
    failureReason?: string | null;
    isCurrent?: boolean;
    imageTag?: string | null;
    skipReason?: string | null;
    actionUrl?: string | null;
    removed?: boolean;
    failureAnalysis?: DeploymentFailureAnalysis | null;
  }[];
}

export interface DeploymentVerificationCheck {
  id: string;
  target: 'website' | 'server' | 'connection';
  label: string;
  status: VerificationCheckStatus;
  message: string;
  url?: string | null;
  suggestedAction?: string | null;
  canRequestClaudeFix: boolean;
  referencedFiles: string[];
}

export interface DeploymentVerificationResult {
  success: boolean;
  scope: DeploymentVerificationScope;
  completedAt: string;
  checks: DeploymentVerificationCheck[];
}

export interface DeploymentLogLine {
  providerName: string;
  sequence: number;
  line: string;
  loggedAt: string;
}

export interface TriggerDeploymentResponse {
  deploymentId: string;
  status: string;
  targets: { providerName: string; status: string }[];
}

export interface MissingDeploymentFile {
  path: string;
  reason: string;
  severity: 'blocking' | 'recommended' | 'warning';
}

export interface DeploymentReadinessResult {
  isReady: boolean;
  commitSha?: string;
  usesSplitOrigin: boolean;
  missingFiles: MissingDeploymentFile[];
  warnings: string[];
}

export interface DeploymentSetupResult {
  branchName: string;
  pullRequestNumber: number;
  pullRequestUrl: string;
  committedFiles: string[];
}

export interface DeploymentFixResult {
  branchName: string;
  pullRequestNumber: number;
  pullRequestUrl: string;
  committedFiles: string[];
  durationSeconds?: number;
}

export interface DeploymentSetupMergeResult {
  merged: boolean;
  envSync: 'completed' | 'pending' | 'skipped';
  envSyncReason?: string | null;
  railwayKeysApplied: string[];
  vercelKeysApplied: string[];
}

export type DeploymentFixStreamEvent =
  | { type: 'started'; startedAt: string }
  | { type: 'log'; message: string }
  | ({ type: 'complete' } & DeploymentFixResult & { durationSeconds?: number })
  | { type: 'error'; code: string; message: string };

export type DeploymentSetupStreamEvent =
  | { type: 'started'; startedAt: string }
  | { type: 'log'; message: string }
  | ({ type: 'complete' } & DeploymentSetupResult & { durationSeconds?: number })
  | { type: 'error'; code: string; message: string };

export interface CredentialSummary {
  id: string;
  providerName: string;
  label: string;
  isValid: boolean;
  lastValidatedAt?: string;
  /** Coolify only: the instance this connection points at. */
  instanceUrl?: string | null;
  /** True for the connection to DeployAt's own servers (platform mode). */
  isPlatform?: boolean;
}

/** One plan part bound to where it deploys: a connection (credential) and a provider project. */
export interface PlanPartTarget extends DeploymentPlanPart {
  credentialId: string;
  providerProjectId: string;
}

export interface CreateProjectFromPlanRequest {
  name: string;
  gitHubRepoFullName: string;
  defaultBranch: string;
  parts: PlanPartTarget[];
  includePostgres?: boolean;
  includeRedis?: boolean;
}

/** POST /api/credentials/coolify/projects: makes the app on Coolify; detection decides its build. */
export interface CreateCoolifyAppRequest {
  credentialId: string;
  name: string;
  githubRepoFullName: string;
  gitBranch: string;
  isPrivateRepository: boolean;
  role: 'website' | 'server';
  coolifyProjectUuid?: string;
  coolifyProjectName?: string;
  coolifyServerUuid?: string;
  coolifyEnvironmentName?: string;
  coolifyGithubAppUuid?: string;
  dockerfilePath?: string;
  composeFileLocation?: string;
}

export interface CreateCoolifyAppResult {
  project: ProviderProject;
  detection?: { unitPath?: string | null; reason?: string };
}

export interface EnvironmentVariableInput {
  key: string;
  value: string;
  isSecret: boolean;
}

export interface ProviderProject {
  id: string;
  name: string;
  url?: string;
}

export interface StreamAggregateResult<TComplete> {
  progress: string[];
  result: TComplete;
}

export interface RefreshTokenResponse {
  accessToken: string;
  refreshToken: string;
  expiresIn: number;
}

/** Mirrors DeployAI.Core.Providers.CoolifyInventory. Read-only; see the coolify_inventory tool. */
export interface CoolifyInventoryApplication {
  uuid: string;
  name: string;
  buildPack: string | null;
  status: string | null;
  gitRepository: string | null;
  gitBranch: string | null;
  domains: string[];
}

export interface CoolifyInventoryDatabase {
  uuid: string;
  name: string;
  engine: string | null;
  status: string | null;
}

export interface CoolifyInventoryEnvironment {
  uuid: string;
  name: string;
  applications: CoolifyInventoryApplication[];
  databases: CoolifyInventoryDatabase[];
}

export interface CoolifyInventoryProject {
  uuid: string;
  name: string;
  environments: CoolifyInventoryEnvironment[];
  /** True when Coolify refused to list this project's environments — not the same as none. */
  environmentsInconclusive: boolean;
}

export interface CoolifyInventory {
  projects: CoolifyInventoryProject[];
  /** Resources whose environment matched no listed project; reported rather than dropped. */
  unplacedApplications: CoolifyInventoryApplication[];
  unplacedDatabases: CoolifyInventoryDatabase[];
}

/** One observation of one check, from GET /api/fleet/projects/{id}/history. */
export interface CheckHistoryEntry {
  checkId: string;
  label: string;
  status: string;
  message?: string | null;
  observedAt: string;
}

/** GET /api/projects/{id}/health. hasHealthCheck false means never checked — not healthy. */
export interface ProjectHealthSummary {
  hasHealthCheck: boolean;
  lastCheckedAt?: string | null;
  status?: string;
  passedChecks?: number;
  totalChecks?: number;
  summary?: string | null;
  deploymentId?: string | null;
}

/** GET /api/projects/{id}/releases. restoreKind: instant, rebuild, unknown or unavailable (with restoreReason). */
export interface ProjectReleases {
  projectId: string;
  autoDeployPausedByRollback: boolean;
  autoDeployPausedAt?: string | null;
  services: {
    deployTargetId: string;
    role: string;
    providerName: string;
    releases: {
      deploymentId: string;
      deploymentTargetId: string;
      commitSha?: string | null;
      commitMessage?: string | null;
      createdAt: string;
      isCurrent: boolean;
      hasEnvSnapshot: boolean;
      restoreKind: string;
      restoreReason?: string | null;
    }[];
  }[];
}

export interface RollbackResult {
  deploymentId: string;
  deploymentTargetId: string;
  restoreKind?: string | null;
  message?: string | null;
}

/** GET /api/projects/{id}/publish/branch-check. "Could not compare" is an answer here, not an error. */
export interface BranchCheck {
  kind: string;
  warning?: string | null;
  aheadBy: number;
  behindBy: number;
}

export interface PublishResult {
  status: string;
  deploymentId?: string | null;
  filesToAdd: string[];
  filesToFix: MissingDeploymentFile[];
  message?: string | null;
  pullRequestUrl?: string | null;
  branchWarning?: string | null;
}

/** GET /api/projects/{id}/environment/missing. */
export interface MissingSettingsResponse {
  readable: boolean;
  reason?: string;
  message?: string;
  missing: {
    name: string;
    kind: 'variable' | 'section';
    evidence?: string | null;
    /** A freshly generated secret for keys that take one. Never shown by the MCP: see missing-settings.ts. */
    suggestedValue?: string | null;
  }[];
}
