export interface ApiError {
  error: {
    code: string;
    message: string;
  };
}

export interface ProviderInfo {
  name: string;
  displayName: string;
  apiStyle: string;
}

export enum ProviderName {
  Vercel = 'vercel',
  Railway = 'railway',
  Coolify = 'coolify',
}

export interface CredentialSummary {
  id: string;
  providerName: string;
  label: string;
  isValid: boolean;
  lastValidatedAt?: string;
  instanceUrl?: string;
  /**
   * DeployAt's own servers rather than a Coolify the user connected (plan item 6.1). Listed after the
   * user's own connections, so it is the default only for a user with none. Carries no instance URL.
   */
  isPlatform?: boolean;
}

export interface GitHubRepo {
  fullName: string;
  defaultBranch: string;
  private: boolean;
}

/** What an upload did. `repositoryFullName` stands in for a GitHub repository everywhere else. */
export interface ProjectUpload {
  id: string;
  name: string;
  repositoryFullName: string;
  defaultBranch: string;
  commitSha: string;
  /** False when the files were exactly the ones the app already had. */
  changed: boolean;
  fileCount: number;
  secretFiles: string[];
  skippedCount: number;
  replacedChanges: string[];
}

/** A change DeployAt proposed to an uploaded project's files, waiting for its owner. */
export interface UploadChange {
  number: number;
  title: string;
}

export interface UploadDetail {
  id: string;
  name: string;
  updatedAt: string;
  openChanges: UploadChange[];
}

export interface GitHubBranch {
  name: string;
}

/** A deploy target's role (`DeploymentPartRoles` on the API). Behaviour keys off role, never provider. */
export enum DeploymentPartRole {
  Website = 'website',
  Server = 'server',
  Database = 'database',
  Storage = 'storage',
}

/**
 * Which answer a scan endpoint gave: from detection (`source` 'detection', with the unit it read),
 * or none (`source` 'unread', every value null, with why detection found no unit there).
 */
export interface ScanDetection {
  source: DeploymentPlanSource;
  unitPath: string | null;
  reason: string | null;
}

export interface FrontendBuildProfile {
  rootDirectory: string;
  buildCommand: string;
  installCommand: string;
  outputDirectory: string;
  framework?: string;
  /** Per field, the files the value was read from. Null when detection found no unit. */
  evidence?: Record<string, string[]> | null;
  /** The detected unit's app root; the same as `detection.unitPath`. */
  unitPath?: string | null;
  detection?: ScanDetection;
}

export interface ServerBuildProfile {
  rootDirectory: string;
  buildCommand?: string;
  installCommand?: string;
  startCommand?: string;
  framework?: string;
  dockerfilePath?: string;
  serviceDirectory?: string;
  /** Per field, the files the value was read from. Null when detection found no unit. */
  evidence?: Record<string, string[]> | null;
  /** The detected unit's app root; the same as `detection.unitPath`. */
  unitPath?: string | null;
  detection?: ScanDetection;
}

export interface DatabaseRequirementProfile {
  requiresPostgres: boolean;
  requiresRedis: boolean;
  connectionStringKeys: string[];
  postgresDatabaseName?: string;
  /** No server was read, so "no database" here means "could not look", not "needs none". */
  isInconclusive?: boolean;
  detection?: ScanDetection;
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
  /** Set when the app is one compose resource: the shape the server reads, never inferred from frameworks. */
  composeFileLocation?: string;
  /**
   * The detected unit this part deploys (its app root) — the key a target stores as
   * `detectionUnitPath`. Null for a database part.
   */
  unitPath?: string | null;
  /** Per field (`framework`, `buildContext`, `outputDirectory`, `port`, `startCommand`), the files the value was read from. */
  evidence?: Record<string, string[]> | null;
}

/**
 * Where a deployment plan or scan answer came from (`PlanDetectionSource` in the API). Values match
 * the API's JSON. `Unread`: detection could not read the repository, so there is no plan, only reasons.
 */
export enum DeploymentPlanSource {
  Detection = 'detection',
  Unread = 'unread',
}

/** A field detection could not decide alone, with the candidates. */
export interface DeploymentPlanAmbiguity {
  field: string;
  unitPath: string;
  candidates: string[];
  reason: string;
}

/**
 * The fields a spec override can target. Mirrors `SpecOverrideFields` in
 * `DeployAI.Core/Detection/SpecOverride.cs`; the values are persisted there, so never rename one here.
 */
export enum SpecOverrideField {
  Framework = 'framework',
  BuildContext = 'buildContext',
  WorkingDirectory = 'workingDirectory',
  InstallCommand = 'installCommand',
  BuildCommand = 'buildCommand',
  OutputDirectory = 'outputDirectory',
  DockerfilePath = 'dockerfilePath',
  StartCommand = 'startCommand',
  Port = 'port',
  HealthPath = 'healthPath',
  ReleaseCommand = 'releaseCommand',
  Role = 'role',
  Solution = 'solution',
  Deploy = 'deploy',
}

/** The `deploy` override values (`SpecOverrideFields.DeployTrue` / `DeployFalse`). */
export enum SpecOverrideDeployValue {
  True = 'true',
  False = 'false',
}

/** The body of `PUT /api/projects/{id}/spec-overrides`: one field of one unit. */
export interface SetSpecOverrideRequest {
  unitPath: string;
  field: SpecOverrideField;
  value: string;
  /** The ref the evidence is fingerprinted at; the project's default branch when omitted. */
  ref?: string | null;
}

/**
 * How a detected value came to be (`DetectionStatus` in `DeployAI.Core/Detection/DetectionEnums.cs`).
 * Values match the API's JSON.
 */
export enum DetectionStatus {
  Detected = 'Detected',
  Defaulted = 'Defaulted',
  Inconclusive = 'Inconclusive',
  UserSet = 'UserSet',
  NotApplicable = 'NotApplicable',
}

/** One file fact a detected value rests on (`Evidence` in `DeployAI.Core/Detection/Evidence.cs`). */
export interface DetectionEvidenceFact {
  path: string;
  fact: string;
  detector: string;
  tier: number;
}

/**
 * One stored choice, read against detection at a ref: `SpecOverrideItem` in
 * `DeployAI.Api/Services/Detection/SpecOverrideService.cs`. The read-back fields are null when
 * detection could not answer, and `detectionUnavailableReason` then says why.
 */
export interface SpecOverrideItem {
  unitPath: string;
  field: SpecOverrideField;
  value: string;
  setBy: string;
  setAt: string;
  repositoryChangedSinceChosen: boolean | null;
  status: DetectionStatus | null;
  evidence: DetectionEvidenceFact[];
  stillApplies: boolean | null;
  notAppliedReason: string | null;
  detectionUnavailableReason: string | null;
  /** What else a save changed (a role made website clears a private kind, D-F); only a PUT sets it. */
  notice?: string | null;
}

/** The body of `GET /api/projects/{id}/spec-overrides`. */
export interface SpecOverrideList {
  overrides: SpecOverrideItem[];
}

/** One answer to a detection ambiguity, as the wizard's question emits it. */
export interface DetectionAnswer {
  unitPath: string;
  field: string;
  value: string;
}

/** A deployable detection found that the plan cannot deploy yet (a worker or a job). */
export interface DeploymentPlanUnsupported {
  unitPath: string;
  role: string;
}

/** What a process declared beside an app is: a long-running worker or a scheduled job. Matches `ServiceKindValues`. */
export enum DeclaredProcessKind {
  Worker = 'worker',
  Cron = 'cron',
}

/**
 * A worker or cron job the repository declares (a Procfile line, a compose service, a cron file).
 * Listed so the user can confirm it; a declaration alone is not consent to run it (plan item 3.26).
 */
export interface DeploymentPlanDeclaredProcess {
  unitPath: string;
  name: string;
  kind: DeclaredProcessKind;
  command: string;
  schedule?: string | null;
  /** The file that declares it, relative to the repository root. */
  declaredIn: string;
  /** False for a job declared with no schedule: it cannot run as a cron job until one is added. */
  schedulable: boolean;
}

/** One declared process the user chose to run, as sent with the create-from-plan request. */
export interface ConfirmedProcess {
  unitPath: string;
  name: string;
  kind: DeclaredProcessKind;
}

/** A datastore engine DeployAt can provision. Matches the API's `DatastoreEngine` values (plan 3.27). */
export enum DatastoreEngine {
  Postgres = 'postgres',
  Redis = 'redis',
  MySql = 'mysql',
  MariaDb = 'mariadb',
  MongoDb = 'mongodb',
}

/** A database the repository declares (a compose image, a render.yaml `databases` entry; plan 3.30). */
export interface DeploymentPlanDeclaredDatastore {
  name: string;
  engine: DatastoreEngine;
  version?: string | null;
  /** The file that declares it, relative to the repository root. */
  sourcePath: string;
}

/**
 * One datastore the user asked for in the wizard, sent with create-from-plan. `declaredIn` is set
 * when it comes from a declaration; an added one carries no version, so Coolify's default is used.
 */
export interface RequestedDatastore {
  engine: DatastoreEngine;
  name?: string | null;
  version?: string | null;
  declaredIn?: string | null;
}

/** Where a project's datastore came from: the repository declared it, or the user added it. */
export enum ProjectDatastoreOrigin {
  Declared = 'declared',
  Target = 'target',
  User = 'user',
}

/** One datastore of a project, as Settings lists it (plan 3.37). */
export interface ProjectDatastore {
  id: string;
  name: string;
  engine: DatastoreEngine;
  version?: string | null;
  origin: ProjectDatastoreOrigin;
  declaredIn?: string | null;
  /** The user asked for it; it is created on the next deploy. */
  requested: boolean;
  /** It exists on the provider. */
  provisioned: boolean;
  deployTargetId?: string | null;
}

/** `canProvision` is false, with the reason, where the project has nowhere to put a datastore. */
export interface ProjectDatastoresResponse {
  canProvision: boolean;
  reason?: string | null;
  datastores: ProjectDatastore[];
}

/** What asking for a datastore returned: the row as it now stands, and what DeployAt did, in words. */
export interface RequestProjectDatastoreResponse {
  datastore: ProjectDatastore;
  lines: string[];
}

/** What detection said about the repository the plan was made from. */
export interface DeploymentPlanDetection {
  source: DeploymentPlanSource;
  commitSha?: string | null;
  inconclusive: boolean;
  reasons: string[];
  ambiguities: DeploymentPlanAmbiguity[];
  unsupported: DeploymentPlanUnsupported[];
  /** Absent from APIs older than plan item 3.26. */
  declaredProcesses?: DeploymentPlanDeclaredProcess[];
}

/**
 * What Coolify app creation decided from detection (`CoolifyManagementController.CreationDetection`).
 * `unitPath` is null with a `reason` when creation fell back to the wizard's request.
 */
export interface CoolifyCreationDetection {
  unitPath?: string | null;
  /** The detected builder (a `Builder` enum name, serialised as a string). */
  builder?: string | null;
  reason?: string | null;
}

export interface ClarifyingQuestionOption {
  id: string;
  label: string;
  description: string;
  resolvesToParts: DeploymentPlanPart[];
}

export interface ClarifyingQuestion {
  prompt: string;
  options: ClarifyingQuestionOption[];
}

export interface DeploymentPlan {
  parts: DeploymentPlanPart[];
  confidence: 'high' | 'low';
  plainSummary: string;
  planKind?: DeploymentPlanKind;
  clarifyingQuestion?: ClarifyingQuestion;
  detection?: DeploymentPlanDetection;
  /** Databases the repository declares; absent on a plan made before plan 3.37. */
  declaredDatastores?: DeploymentPlanDeclaredDatastore[];
}

/** Where a domain came from, which decides who is responsible for its DNS. */
export enum DomainSource {
  UserProvided = 'UserProvided',
  PlatformSubdomain = 'PlatformSubdomain',
  ManagedZone = 'ManagedZone',
  Registrar = 'Registrar',
}

/**
 * How far a domain has got towards serving HTTPS. The two `Unverifiable` states are deliberately
 * not failures: they mean nothing could be checked, which is ours to retry rather than the user's
 * to fix, and rendering them as errors would tell someone their DNS is broken on no evidence.
 */
export enum DomainStatus {
  Pending = 'Pending',
  DnsPending = 'DnsPending',
  DnsVerified = 'DnsVerified',
  Assigned = 'Assigned',
  CertificatePending = 'CertificatePending',
  Active = 'Active',
  DnsFailed = 'DnsFailed',
  DnsUnverifiable = 'DnsUnverifiable',
  CertificateFailed = 'CertificateFailed',
  CertificateUnverifiable = 'CertificateUnverifiable',
  Conflicted = 'Conflicted',
  Retired = 'Retired',
}

/** The record to create when DeployAI cannot write it. Always an A record. */
export interface DnsRecordInstruction {
  type: string;
  name: string;
  value: string;
  hint: string;
}

export interface ProjectDomain {
  id: string;
  deployTargetId: string;
  hostname: string;
  displayHostname: string;
  source: DomainSource;
  status: DomainStatus;
  isPrimary: boolean;
  statusMessage: string;
  expectedAddress: string | null;
  instruction: DnsRecordInstruction | null;
  certificateIssuer: string | null;
  certificateNotAfter: string | null;
  lastCheckedAt: string | null;
}

/**
 * Whether records written into a zone would actually take effect. `NotAuthoritative` is the one
 * that looks healthiest and is not — a partial or secondary zone reports itself active while
 * Cloudflare is not the authority for the names in it.
 */
export enum DnsZoneUsability {
  Unknown = 'Unknown',
  Ready = 'Ready',
  NotDelegated = 'NotDelegated',
  NotAuthoritative = 'NotAuthoritative',
  ReadOnly = 'ReadOnly',
}

export interface DnsZone {
  id: string;
  name: string;
  /** Null when unknown, which is the honest answer before anything has tried to write. */
  canWrite: boolean | null;
  usability: DnsZoneUsability;
  /** Always populated: what is wrong and what to do about it, for someone who has never set up DNS. */
  usabilityMessage: string;
  accountName: string | null;
}

/**
 * One input a DNS provider needs to be connected. Described by the server rather than hardcoded,
 * because providers disagree about shape — one bearer token, or a key and a secret.
 */
export interface DnsCredentialField {
  key: string;
  label: string;
  /** Mask it, and drop it from memory once stored. */
  secret: boolean;
  placeholder: string | null;
}

export interface DnsProviderInfo {
  name: string;
  displayName: string;
  fields: DnsCredentialField[];
  /**
   * Whether this provider can hand over credentials through an approval flow. Declared by the
   * server rather than known here, so registering a flow never means remembering to edit the UI.
   */
  supportsApproval: boolean;
}

/** Where an approval request has got to. Sent as a string — the enum carries a converter. */
export enum DnsAuthorizationState {
  Pending = 'Pending',
  Approved = 'Approved',
  Denied = 'Denied',
  Expired = 'Expired',
  Unreachable = 'Unreachable',
}

export interface DnsAuthorizationStart {
  requestToken: string;
  approvalUrl: string;
  expiresAt: string;
}

export interface DnsAuthorizationPoll {
  state: DnsAuthorizationState;
  message: string;
  connection: DnsConnectionDetail | null;
}

export enum DomainAvailability {
  Unknown = 'Unknown',
  Available = 'Available',
  Taken = 'Taken',
  Unsupported = 'Unsupported',
}

/**
 * A priced search result. `quoteId` is what a purchase is made against — never an amount, so
 * nothing can ask to be charged a figure that was not displayed.
 */
export interface DomainSearchResult {
  hostname: string;
  availability: DomainAvailability;
  message: string;
  quoteId: string | null;
  firstYearCents: number | null;
  /** What it costs every year after. The figure people are surprised by. */
  renewalCents: number | null;
  isFirstYearPromotional: boolean;
  isPremium: boolean;
  /** Priced against a sandbox account, where no money is real. */
  isSandbox: boolean;
  quoteExpiresAt: string | null;
}

export interface DomainPurchaseResult {
  succeeded: boolean;
  hostname: string;
  message: string;
  chargedCents: number | null;
  orderId: string | null;
  domainId: string | null;
}

export interface DnsConnectionSummary {
  id: string;
  providerName: string;
  displayName: string;
  label: string;
  isValid: boolean;
  lastValidatedAt: string | null;
  /** Null means no expiry is known — not that it never expires. */
  expiresAt: string | null;
}

export interface DnsConnectionDetail {
  connection: DnsConnectionSummary;
  zones: DnsZone[];
}

export interface DnsDisconnectImpact {
  dependentCount: number;
  keepWorking: string[];
  willBeReleased: string[];
  summary: string;
}

export interface DomainOptions {
  suggestedSubdomain: string | null;
  zones: DnsZone[];
}

export enum DeploymentPlanKind {
  Default = 'default',
  CoolifyFullStack = 'coolify-fullstack',
  /** One Docker Compose resource serving the whole app from a single origin. */
  CoolifyCompose = 'coolify-compose',
  CoolifySingle = 'coolify-single',
}

export interface GitHubContentDirectory {
  name: string;
  path: string;
}

export interface ProviderProject {
  id: string;
  name: string;
  url?: string;
  gitBranch?: string;
}

export interface CoolifyInfrastructureResource {
  id: string;
  name: string;
}

export interface CoolifyInfrastructure {
  projects: CoolifyInfrastructureResource[];
  servers: CoolifyInfrastructureResource[];
  githubApps: CoolifyInfrastructureResource[];
  /** The server a new app takes without asking: the only one, or the one chosen last time (4.24). */
  defaultServerId?: string | null;
  /** The GitHub App taken without asking: remembered, the only one that reads the repository, or the only one. */
  defaultGithubAppId?: string | null;
  /**
   * DeployAt's servers only (plan item 6.7): whether DeployAt's GitHub App can read the repository.
   * null means it could not be told, which is said but does not block.
   */
  githubAppInstalled?: boolean | null;
  /** DeployAt's servers only: where the user installs DeployAt's GitHub App on their repositories. */
  githubAppInstallUrl?: string | null;
}

export enum CoolifyBuildPack {
  Nixpacks = 'nixpacks',
  Static = 'static',
  Dockerfile = 'dockerfile',
  DockerCompose = 'dockercompose',
  Railpack = 'railpack',
}

export interface ProviderEnvVar {
  id: string;
  key: string;
  value?: string;
  type: string;
  targets: string[];
  valueHidden: boolean;
}

export interface ProjectTarget {
  id?: string;
  providerName: string;
  credentialId: string;
  providerProjectId: string;
  config?: string;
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

export interface ProjectDetail extends Omit<ProjectSummary, 'latestDeployment' | 'targets'> {
  targets: ProjectTarget[];
  autoDeployEnabled?: boolean;
  /** Set when the user went back to an earlier release (plan 4.7): pushes are held until they resume. */
  autoDeployPausedByRollback?: boolean;
  /** When the hold began; null when not held. */
  autoDeployPausedAt?: string | null;
  /** Plan 5.3: a push deploys only once GitHub's checks for its commit have passed. Off unless the user turned it on. */
  waitForChecksBeforeDeploy?: boolean;
  /** Plan 5.4: every pull request gets a preview of its own. Off unless the user turned it on. */
  previewsEnabled?: boolean;
  health?: ProjectHealthState | null;
  environmentSync?: EnvironmentSyncState | null;
  /** The project's environments (plan 5.1), read-only; production today. Absent from an older API. */
  environments?: ProjectEnvironment[];
}

export enum EnvironmentKind {
  Production = 'production',
  Staging = 'staging',
  Preview = 'preview'
}

/** One environment of a project and the Coolify environment it maps to (doc 14 DD-11). */
export interface ProjectEnvironment {
  id: string;
  name: string;
  kind: EnvironmentKind;
  state: string;
  /** The Coolify environment's name; null for a project with no Coolify target. */
  coolifyEnvironmentName: string | null;
  /** Null until the project's Coolify apps have recorded one uuid they agree on. */
  coolifyEnvironmentUuid: string | null;
  pullRequestNumber: number | null;
  headBranch: string | null;
  headSha: string | null;
  expiresAt: string | null;
  /** A preview's address (plan 5.8); null until its first deploy assigns one, and for every other kind. */
  previewUrl?: string | null;
  /** Why a preview is not built, in plain words (a pull request from a fork); null otherwise. */
  stateReason?: string | null;
  createdAt: string;
  updatedAt: string;
}

export enum ProjectHealthStatus {
  Healthy = 'healthy',
  Degraded = 'degraded',
  Down = 'down',
  /** Never checked — the absence of a run, not the result of one. */
  Unknown = 'unknown',
  /** Checked, and nothing was learned: every check that applied could not be run. */
  Inconclusive = 'inconclusive'
}

export interface ProjectHealthState {
  lastCheckedAt: string;
  status: ProjectHealthStatus;
  passedChecks: number;
  totalChecks: number;
  summary?: string;
  deploymentId?: string;
}

/** Where one check on one project stands, and how it got there. */
export interface FleetCheckState {
  checkId: string;
  label: string;
  target: 'website' | 'server' | 'connection' | 'provider' | 'runtime' | 'domain' | 'configuration' | 'project';
  status: VerificationCheckStatus;
  message: string;
  url?: string | null;
  suggestedAction?: string | null;
  /** The last answer that was actually about the app — never inconclusive, never skipped. */
  lastConclusiveStatus?: VerificationCheckStatus | null;
  lastConclusiveAt?: string | null;
  /** Moves only on a conclusive change, so "unchanged for weeks" means what it says. */
  statusChangedAt: string;
  lastObservedAt: string;
  consecutiveFailures: number;
  consecutiveInconclusive: number;
  deployTargetId?: string | null;
}

export interface FleetProjectHealth {
  projectId: string;
  name: string;
  logoKey?: string | null;
  status: ProjectHealthStatus;
  lastCheckedAt?: string | null;
  summary?: string | null;
  passed: number;
  failed: number;
  warning: number;
  inconclusive: number;
  skipped: number;
  checks: FleetCheckState[];
}

export interface FleetHealthResponse {
  lastSweepAt?: string | null;
  projects: FleetProjectHealth[];
}

export interface FleetCheckHistoryEntry {
  checkId: string;
  label: string;
  status: VerificationCheckStatus;
  message: string;
  observedAt: string;
}

export interface NotificationPreferencesResponse {
  emailOnSuccess: boolean;
  emailOnFailure: boolean;
  emailOnComplete: boolean;
}

export interface EnvironmentSyncState {
  lastSyncedAt: string;
  source: string;
  success: boolean;
  driftDetected: boolean;
  resolvedWebsiteUrl?: string;
  resolvedApiUrl?: string;
  verificationMessages: string[];
  driftDetails: string[];
}

export interface EnvironmentSyncResult {
  success: boolean;
  skipped: boolean;
  skipReason?: string | null;
  driftDetected: boolean;
  resolvedWebsiteUrl?: string | null;
  resolvedApiUrl?: string | null;
  railwayKeysApplied: string[];
  vercelKeysApplied: string[];
  verificationMessages: string[];
  driftDetails: string[];
  source: string;
  completedAt: string;
}

export interface ProjectServiceView {
  id: string;
  providerName: string;
  credentialId: string;
  providerProjectId: string;
  role?: string;
  databaseEngine?: string;
  displayName: string;
  railwayProjectId?: string;
  linkedConnectionKeys: string[];
  canManage: boolean;
  serviceDirectory?: string;
  rootDirectory?: string;
  /** The application that owns the app's databases, storage and settings: its server, or a website that renders on a server. */
  ownsData?: boolean;
}

export interface ProjectServicesResponse {
  applicationServices: ProjectServiceView[];
  dataServices: ProjectServiceView[];
  /** True when a server target runs on a provider that can provision managed databases (Railway or Coolify). */
  hasManagedServer: boolean;
  includePostgres: boolean;
  includeRedis: boolean;
}

export interface ProjectServiceStatus {
  status: string;
  deployUrl?: string;
  lastDeployedAt?: string;
}

export interface DataServiceTableInfo {
  name: string;
  rowCount: number;
}

export interface DataServiceInfo {
  engine: string;
  metadata: {
    databaseName?: string;
    host?: string;
    port?: number;
    volumeMountPath?: string;
    railwayServiceId?: string;
    railwayProjectId?: string;
    railwayEnvironmentId?: string;
  };
  linkedConnectionKeys: string[];
  connectionSummary?: string;
  railwayUrl?: string;
  inspection?: {
    connected: boolean;
    message?: string;
    tables: DataServiceTableInfo[];
    migrationsApplied: string[];
  };
}

export interface DeploymentSummary {
  id: string;
  branch: string;
  gitCommitSha?: string;
  gitCommitMessage?: string;
  status: string;
  triggeredBy?: string;
  durationSeconds?: number;
  startedAt?: string;
  completedAt?: string;
  targets: {
    providerName: string;
    /** 'website' | 'server' | 'database' | 'storage'. Absent on targets saved before roles were recorded. */
    role?: string | null;
    status: string;
    deployUrl?: string;
    /** The release's stage (plan 4.4); absent on targets recorded before the release ledger. */
    stage?: ServiceReleaseStage | null;
    /** Why the release did not end up serving; null when it did. */
    failureReason?: ReleaseFailureReason | null;
    /** Whether this target's release is the one its service is serving now. */
    isCurrent?: boolean;
    /** Why this target was skipped in the release; null when it was not. */
    skipReason?: string | null;
    /** A link the user must act on before this target can go further (D-C); null when nothing is asked. */
    actionUrl?: string | null;
    /** Whether the app this run deployed has since been removed (D-G); its history is kept. */
    removed?: boolean;
  }[];
}

/** A service release's stage. Values match the API's `ServiceReleaseStageValues` (plan 4.1). */
export enum ServiceReleaseStage {
  Queued = 'queued',
  Skipped = 'skipped',
  Superseded = 'superseded',
  Preparing = 'preparing',
  Building = 'building',
  HealthChecking = 'health_checking',
  Live = 'live',
  Failed = 'failed',
  Replaced = 'replaced',
  RolledBack = 'rolled_back'
}

/**
 * How going back to a release would happen. `Instant`: the provider still holds its image.
 * `Rebuild`: it is rebuilt from its commit. `Unknown`: DeployAt could not check which (kept apart
 * from `Rebuild` so "could not look" is never shown as an answer). `Unavailable`: it cannot be restored.
 */
export enum ReleaseRestoreKind {
  Instant = 'instant',
  Rebuild = 'rebuild',
  Unknown = 'unknown',
  Unavailable = 'unavailable'
}

/** One release of one service, as `GET /api/projects/{id}/releases` lists it (plan 4.7). */
export interface ReleaseSummary {
  /** The `DeploymentTarget` id; what a rollback is requested for. */
  deploymentTargetId: string;
  deploymentId: string;
  commitSha?: string | null;
  commitMessage?: string | null;
  createdAt: string;
  completedAt?: string | null;
  stage?: ServiceReleaseStage | null;
  failureReason?: ReleaseFailureReason | null;
  isCurrent: boolean;
  /** Whether the release recorded the settings it ran with; going back writes them back when it did. */
  hasEnvSnapshot?: boolean;
  restoreKind: ReleaseRestoreKind;
  /** Why it cannot be gone back to, or why it has to be built again; null when neither. */
  restoreReason?: string | null;
}

/** One target's outcome of `POST /api/deployments/{id}/restore` (`RestoreTargetStatusValues`). */
export enum RestoreTargetStatus {
  Restored = 'restored',
  Redeployed = 'redeployed',
  Skipped = 'skipped',
  Failed = 'failed',
  /** A Coolify target going back through the release rollback (plan 4.39); pushes are now held. */
  GoingBack = 'going_back'
}

/** One service's recent releases, newest first. */
export interface ServiceReleases {
  deployTargetId: string;
  role?: DeploymentPartRole | null;
  providerName?: string;
  releases: ReleaseSummary[];
}

export interface RollbackResponse {
  deploymentId: string;
  /** Null when the API could not tell how the return happens. */
  restoreKind?: ReleaseRestoreKind | null;
  status?: string;
  message?: string | null;
}

/**
 * A deployment's (or one of its targets') status. Values match the API's `DeploymentStatuses`.
 * `Skipped` (plan item 3.46): a push changed nothing that target builds from, so it was not rebuilt.
 */
export enum DeploymentStatus {
  Pending = 'pending',
  InProgress = 'in_progress',
  Success = 'success',
  Failed = 'failed',
  Partial = 'partial',
  Cancelled = 'cancelled',
  Skipped = 'skipped',
  /** The target waits on the user, such as merging a pull request (D-C); not a failure. */
  WaitingForYou = 'waiting_for_you',
  /** Built and started, then stopped for settings the app itself named; not a failure. */
  NeedsSettings = 'needs_settings'
}

/**
 * Why a release did not end up serving (doc 14 section 2.4). Values match the API's snake_case
 * strings (`ReleaseFailureReasonValues`). `EarlyExit` and `CrashLoop` are not produced yet.
 */
export enum ReleaseFailureReason {
  CodeBuild = 'code_build',
  ImageBuild = 'image_build',
  MigrationFailed = 'migration_failed',
  NeverHealthy = 'never_healthy',
  PortMismatch = 'port_mismatch',
  OomKilled = 'oom_killed',
  EarlyExit = 'early_exit',
  CrashLoop = 'crash_loop',
  ProviderError = 'provider_error',
  Inconclusive = 'inconclusive',
  /** DeployAt stopped the release before building because it was certain to fail (D-I). */
  PreflightBlocked = 'preflight_blocked',
}

export interface DeploymentFailureAnalysis {
  category: 'code_build' | 'infrastructure' | 'unknown';
  /** Null for an analysis stored before reasons existed. */
  reason?: ReleaseFailureReason | null;
  summary: string;
  errorExcerpt?: string;
  referencedFiles: string[];
  errorCount?: number;
  canRequestClaudeFix: boolean;
}

export interface UseBranchDeployResult {
  branch: string;
  deploymentId?: string | null;
  message?: string | null;
}

export interface DeploymentFixResult {
  branchName: string;
  pullRequestNumber: number;
  pullRequestUrl: string;
  committedFiles: string[];
  durationSeconds?: number;
}

/**
 * A setup pull request that is open and waiting. Carries no committed file list — it is recovered
 * from GitHub rather than from the run that created it, and the files are in the pull request.
 */
export interface PendingDeploymentSetup {
  branchName: string;
  pullRequestNumber: number;
  pullRequestUrl: string;
}

export interface DeploymentDetail {
  id: string;
  projectId: string;
  branch: string;
  gitCommitSha?: string;
  gitCommitMessage?: string;
  status: string;
  triggeredBy?: string;
  startedAt?: string;
  completedAt?: string;
  durationSeconds?: number;
  targets: {
    id: string;
    deployTargetId: string;
    providerName: string;
    /** 'website' | 'server' | 'database' | 'storage'. Absent on targets saved before roles were recorded. */
    role?: string | null;
    status: string;
    deployUrl?: string;
    startedAt?: string;
    completedAt?: string;
    failureAnalysis?: DeploymentFailureAnalysis | null;
    /** Why this target was not rebuilt in this run (plan 3.46); null when it was. */
    skipReason?: string | null;
    /** A link the user must act on before this target can go further (D-C); null when nothing is asked. */
    actionUrl?: string | null;
    /** How far the release has come; absent on targets recorded before the release ledger. */
    stage?: ServiceReleaseStage | null;
  }[];
}

export type DeploymentVerificationScope = 'website' | 'server' | 'both';
/**
 * `skipped` means the check does not apply here; `inconclusive` means it applies and could not be
 * run. They must render differently — showing "couldn't reach Coolify" in the same red as a real
 * failure is what makes a monitor untrustworthy in both directions.
 */
export type VerificationCheckStatus = 'passed' | 'failed' | 'warning' | 'skipped' | 'inconclusive';
export type VerificationSuggestedAction =
  | 'reconnect'
  | 'redeploy_website'
  | 'redeploy_server'
  | 'fix_output_directory';

export interface DeploymentVerificationCheck {
  id: string;
  target: 'website' | 'server' | 'connection';
  label: string;
  status: VerificationCheckStatus;
  message: string;
  url?: string | null;
  suggestedAction?: VerificationSuggestedAction | null;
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
  /** Which target's run wrote it. Two services on one Coolify share the provider name. */
  targetId?: string;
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

/** What pressing Publish led to (plan item 4.21); values match the API. */
export enum PublishStatus {
  Started = 'Started',
  NeedsApproval = 'NeedsApproval',
  Blocked = 'Blocked'
}

export interface PublishResult {
  status: PublishStatus;
  deploymentId: string | null;
  /** The files DeployAt adds through its own setup pull request, which it merges. */
  filesToAdd: string[];
  /** What stops the deploy that DeployAt cannot write itself. */
  filesToFix: MissingDeploymentFile[];
  message?: string | null;
  pullRequestUrl?: string | null;
  /** What the branch comparison said (plan item 5.2); also the first line of the deploy log. */
  branchWarning?: string | null;
}

/** Which answer the branch comparison before a deploy gave (plan item 5.2). */
export enum BranchDivergenceKind {
  None = 'None',
  Diverged = 'Diverged',
  BehindLive = 'BehindLive',
  CouldNotCompare = 'CouldNotCompare'
}

/** The branch comparison asked before Publish; `warning` is null only when there is nothing to say. */
export interface BranchCheck {
  kind: BranchDivergenceKind;
  warning: string | null;
  aheadBy: number;
  behindBy: number;
}

export interface DeploymentReadinessResult {
  isReady: boolean;
  commitSha?: string;
  usesSplitOrigin: boolean;
  /**
   * One Coolify application hosting every service from one compose file. Distinct from
   * usesSplitOrigin, and the API has always returned it — the UI just never read it, so every
   * readiness gate here silently treated a compose app as having no requirements at all.
   */
  usesSingleOriginCompose?: boolean;
  websiteProviderName?: string;
  serverProviderName?: string;
  missingFiles: MissingDeploymentFile[];
  warnings: string[];
}

export interface DeploymentSetupResult {
  branchName: string;
  pullRequestNumber: number;
  pullRequestUrl: string;
  committedFiles: string[];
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

export interface DeploymentSetupMergeResult {
  merged: boolean;
  envSync: 'completed' | 'pending' | 'skipped';
  envSyncReason?: string | null;
  railwayKeysApplied: string[];
  vercelKeysApplied: string[];
}

export interface StorageConnectionSummary {
  id: string;
  providerName: string;
  label: string;
  isValid: boolean;
  lastValidatedAt?: string | null;
  endpoint?: string | null;
  region?: string | null;
}

export interface StorageProviderInfo {
  name: string;
  displayName: string;
}

export interface StorageBucket {
  name: string;
  createdAt?: string | null;
}

/** An environment variable DeployAI manages for an app — viewable and editable after deploy. */
export interface EnvVariable {
  key: string;
  value: string;
  isSecret: boolean;
  /** Which app has it. Null when DeployAI stores it but no app reported it back. */
  targetId: string | null;
  targetRole: string | null;
  /** Whether DeployAI itself set it, as opposed to reading it off the provider. */
  managed: boolean;
}

/** A deploy target whose variables could not be read — reported so a short list isn't mistaken for a complete one. */
export interface UnreadableEnvTarget {
  targetId: string;
  targetRole: string;
  reason: string;
}

/**
 * Configuration an application reported missing in its own startup output.
 *
 * `kind` matters: .NET's "Jwt configuration missing" names the section, not which of
 * `Jwt__Key`/`Jwt__Issuer` is absent, so a `section` gives a prefix to complete rather than a key
 * to write. Filling it in blindly would set a variable no app reads.
 */
export interface MissingConfigurationItem {
  name: string;
  kind: 'section' | 'variable';
  evidence: string;
  suggestedValue: string;
}

/** One env var the repo was detected to need, with an optional server-suggested value. */
/**
 * A credential saved once on the account. `value` comes back only for things that are not secret —
 * the private key is write-only once stored, so the form shows "saved" rather than the key.
 */
export interface AccountSecret {
  name: string;
  isSet: boolean;
  isSecret: boolean;
  value?: string | null;
}

export interface EnvSchemaVar {
  name: string;
  isSecret: boolean;
  hasDefault: boolean;
  defaultValue?: string | null;
  category: 'generic' | 'domain' | 'storage' | 'database' | 'adminemail';
  sources: string[];
  suggestedValue?: string | null;
  /**
   * Where a prefilled value came from, when it came from a connection the user linked rather than
   * a random generator ("your Coolify connection"). Absent for generated secrets.
   */
  suggestedFrom?: string | null;
  /** What accepting the suggestion grants the app, when it grants more than the app needs. */
  suggestionExposure?: string | null;
}

/** What a service of the app is, as `GET /api/projects/{id}/app-services` sends it. */
export enum ServiceKind {
  Static = 'static',
  Web = 'web',
  Private = 'private',
  Worker = 'worker',
  Cron = 'cron'
}

/** Where a service came from: an app you deploy, or a line in your repository such as a Procfile. */
export enum AppServiceOrigin {
  Target = 'target',
  Declared = 'declared'
}

/**
 * The answer to "what are this cron job's recent runs". `not_scheduled` and `could_not_read` are
 * different answers from an empty list on `found`: a server DeployAt could not ask has not
 * "never run".
 */
export enum CronRunsState {
  Found = 'found',
  NotScheduled = 'not_scheduled',
  CouldNotRead = 'could_not_read'
}

export interface AppService {
  id: string;
  name: string;
  kind: ServiceKind;
  kindSetBy: 'detected' | 'user';
  origin: AppServiceOrigin;
  processName?: string | null;
  startCommand?: string | null;
  cronSchedule?: string | null;
  unitPath?: string | null;
  confirmed: boolean;
  instanceTargetId?: string | null;
  /** Why DeployAt changed a kind the user set (D-F); null when nothing did. */
  kindNotice?: string | null;
}

export interface CronRun {
  startedAt?: string | null;
  finishedAt?: string | null;
  status: string;
  message?: string | null;
}

export interface CronRunsResult {
  state: CronRunsState;
  reason?: string | null;
  runs: CronRun[];
}

/** What a proposed removal would delete (plan 3.21): an application DeployAt made, or a setting it bound. */
export enum RemovalKind {
  Application = 'application',
  EnvKey = 'env-key',
  Volume = 'volume'
}

/** Where a proposed removal stands. Only `approved` is ever applied, and only on a deploy. */
export enum RemovalStatus {
  Proposed = 'proposed',
  Approved = 'approved',
  Dismissed = 'dismissed',
  Withdrawn = 'withdrawn',
  Applied = 'applied',
  Failed = 'failed'
}

/** One thing DeployAt proposes to delete. `subject` is a key or service name, never a value. */
export interface RemovalProposal {
  id: string;
  kind: RemovalKind;
  status: RemovalStatus;
  deployTargetId?: string | null;
  serviceId?: string | null;
  subject: string;
  reason: string;
  proposedAt: string;
  lastProposedAt: string;
  decidedAt?: string | null;
  appliedAt?: string | null;
  outcome?: string | null;
}

/**
 * What switching a site and its API between one compose app and two apps did (plan item 4.17):
 * the shape now, what DeployAt changed, and what is left for the user and where.
 */
export interface ProjectShapeChange {
  planKind: DeploymentPlanKind;
  changed: boolean;
  changes: string[];
  stillNeedsYou: string[];
}

/** Where a volume came from: a declaration in the repository, or the user adding it (plan 3.42). */
export enum ProjectVolumeOrigin {
  Declared = 'declared',
  User = 'user'
}

/**
 * One persistent volume of a project's service (plan 3.42). There is deliberately no host path:
 * DeployAt only makes provider-managed volumes.
 */
export interface ProjectVolume {
  id: string;
  serviceId?: string | null;
  serviceName?: string | null;
  name: string;
  mountPath: string;
  origin: ProjectVolumeOrigin;
  declaredIn?: string | null;
  /** The user agreed to it (always true for one they added); only confirmed rows are created. */
  confirmed: boolean;
  /** Marked for removal; its files stay until the removal is approved in Removals. */
  removed: boolean;
  /** The provider has it. */
  created: boolean;
}

export interface ProjectVolumesResponse {
  volumes: ProjectVolume[];
  /** What a volume costs (no zero-downtime deploys, one machine), shown whenever volumes are in view. */
  warning: string;
}

export interface RemoveProjectVolumeResponse {
  /** True when nothing had been created, so the row is simply gone. */
  deleted: boolean;
  volume: ProjectVolume | null;
  message: string;
}
