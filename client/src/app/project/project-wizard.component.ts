import { Component, ElementRef, OnDestroy, OnInit, computed, effect, signal, viewChild } from '@angular/core';
import { NgTemplateOutlet } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { ActivatedRoute, Router } from '@angular/router';
import { catchError, forkJoin, from, map, Observable, of, switchMap, throwError } from 'rxjs';
import { ApiService } from '../core/services/api.service';
import {
  CredentialSummary,
  DatabaseRequirementProfile,
  DeploymentPlan,
  DeploymentPlanKind,
  EnvSchemaVar,
  DeploymentPlanPart,
  DeploymentReadinessResult,
  FrontendBuildProfile,
  ProjectDetail,
  ServerBuildProfile,
  GitHubBranch,
  GitHubRepo,
  ProviderProject,
  ProviderName,
  CoolifyInfrastructure,
  CoolifyInfrastructureResource,
  CoolifyBuildPack,
  CoolifyCreationDetection,
  ConfirmedProcess,
  RequestedDatastore,
  DeclaredProcessKind,
  DeploymentPlanAmbiguity,
  DeploymentPlanDeclaredDatastore,
  DeploymentPlanDeclaredProcess,
  DeploymentPlanSource,
  DetectionAnswer,
  PublishStatus,
  SetSpecOverrideRequest,
  SpecOverrideDeployValue,
  SpecOverrideField
} from '../core/models/api.models';
import { DetectionEvidenceComponent } from './detection-evidence/detection-evidence.component';
import { DetectionQuestionComponent, isDeployAloneQuestion } from './detection-question/detection-question.component';
import { RepoFolderPickerComponent } from '../shared/repo-folder-picker/repo-folder-picker.component';
import { DeployPlanComponent } from '../shared/deploy-plan/deploy-plan.component';
import { DeploymentSetupPanelComponent } from '../shared/deployment-setup-panel/deployment-setup-panel.component';
import { hasSetupRequirements } from '../core/utils/setup-requirements';
import { ButtonComponent } from '../shared/ui/button/button.component';
import { SectionComponent } from '../shared/ui/section/section.component';
import { uploadIdOf } from '../core/utils/uploaded-project';
import { IconComponent } from '../shared/ui/icon/icon.component';
import { AppLogoPickerComponent } from '../shared/app-logo-picker/app-logo-picker.component';
import { ProjectsStore } from '../core/stores/projects.store';
import { WizardDatastoresComponent } from './wizard-datastores/wizard-datastores.component';
import { LEGACY_PROVIDERS_ENABLED } from '../core/feature-flags';
import { dataOwnerPart, rendersOnServer } from '../core/utils/target-config';
import { ProjectUploadComponent } from '../shared/project-upload/project-upload.component';
import { ProjectUpload } from '../core/models/api.models';

interface EnvRow {
  key: string;
  value: string;
}

const PROVIDER_NAMES: [ProviderName, string][] = [
  [ProviderName.Vercel, 'Vercel'],
  [ProviderName.Railway, 'Railway'],
  [ProviderName.Coolify, 'Coolify']
];

/** Whether the GitHub list arrived: a list that failed to load must not read as an account with no projects. */
export enum ReposState {
  Loading = 'loading',
  Ready = 'ready',
  Failed = 'failed'
}

/** Which app "Create new / Use existing" is being asked about on the hosting step. */
export enum HostingSlot {
  Vercel = 'vercel',
  Railway = 'railway',
  Coolify = 'coolify',
  CoolifyWebsite = 'coolify-website',
  CoolifyServer = 'coolify-server'
}

/**
 * What the wizard keeps while the user is away connecting a provider. Leaving for Connections (or a
 * provider's own sign-in) and coming back used to land on an empty first step, or on the hosting step
 * with no project chosen and no way on.
 */
interface WizardDraft {
  repo: GitHubRepo;
  branch: string | null;
  projectName: string;
  logoKey: string | null;
}

const DraftKey = 'deployai_wizard_draft';

const SearchPauseMs = 250;

type DeploymentMode = 'website' | 'server' | 'both' | 'coolify' | 'coolify-fullstack';

/** Every field a spec override accepts; an ambiguity about any other field cannot be stored as one. */
const OverridableFields: ReadonlySet<string> = new Set<string>(Object.values(SpecOverrideField));

/**
 * Whether the wizard can ask an ambiguity and keep the answer. A solution choice is refused by the
 * API until .NET projects can be re-mapped, and a field outside `SpecOverrideFields` (the Angular
 * project name) has no override to store; asking either would collect an answer that goes nowhere.
 */
function isAskable(ambiguity: DeploymentPlanAmbiguity): boolean {
  return OverridableFields.has(ambiguity.field) && ambiguity.field !== SpecOverrideField.Solution;
}

function withoutKey<T>(record: Record<string, T>, key: string): Record<string, T> {
  if (!(key in record)) {
    return record;
  }
  const { [key]: _removed, ...rest } = record;
  return rest;
}

function answerKey(ambiguity: { field: string; unitPath: string }): string {
  return `${ambiguity.field}:${ambiguity.unitPath}`;
}

/** A declared process is named uniquely within its unit, which is how the API dedupes confirmations. */
function processKey(process: { unitPath: string; name: string }): string {
  return `${process.unitPath}\u0000${process.name}`;
}

function samePath(a: string | null | undefined, b: string | null | undefined): boolean {
  const normalize = (path: string | null | undefined) => (path ?? '').trim().replace(/^\/+|\/+$/g, '');
  return normalize(a) === normalize(b);
}

/**
 * The folder a `deploy` answer names. A candidate is a unit's folder, or — when two apps share one
 * folder — the manifest that tells them apart (`api/Api.csproj`); the part deploys from the folder.
 */
function folderOf(answer: string, candidates: string[]): string {
  const last = answer.split('/').pop() ?? '';
  if (candidates.includes(answer) && /\.[A-Za-z]+$/.test(last)) {
    return answer.split('/').slice(0, -1).join('/');
  }
  return answer;
}

function readDraft(saved: string): WizardDraft | null {
  try {
    const draft = JSON.parse(saved) as WizardDraft;
    return draft?.repo?.fullName ? draft : null;
  } catch {
    return null;
  }
}

function isAppPart(part: DeploymentPlanPart): boolean {
  return part.role === 'website' || part.role === 'server';
}

@Component({
  selector: 'app-project-wizard',
  standalone: true,
  imports: [FormsModule, NgTemplateOutlet, SectionComponent, RepoFolderPickerComponent, DeployPlanComponent, DeploymentSetupPanelComponent, ButtonComponent, IconComponent, AppLogoPickerComponent, DetectionEvidenceComponent, DetectionQuestionComponent, WizardDatastoresComponent, ProjectUploadComponent],
  templateUrl: './project-wizard.component.html',
  styleUrl: './project-wizard.component.scss'
})
export class ProjectWizardComponent implements OnInit, OnDestroy {
  readonly reposStates = ReposState;
  readonly slots = HostingSlot;
  readonly step = signal(1);
  readonly repos = signal<GitHubRepo[]>([]);
  readonly reposState = signal(ReposState.Loading);
  readonly reposProblem = signal('');
  readonly moreRepos = signal(false);
  readonly openingRepo = signal(false);
  /** Why the plan could not be asked for, or null. It is not a plan to fill in by hand: trying again usually works. */
  readonly planProblem = signal<string | null>(null);
  private readonly problemNote = viewChild<ElementRef<HTMLElement>>('problem');
  private reposRequest = 0;
  private searchTimer?: ReturnType<typeof setTimeout>;
  readonly branches = signal<GitHubBranch[]>([]);
  readonly credentials = signal<CredentialSummary[]>([]);
  readonly vercelProjects = signal<ProviderProject[]>([]);
  readonly railwayProjects = signal<ProviderProject[]>([]);
  readonly coolifyProjects = signal<ProviderProject[]>([]);
  readonly selectedCoolifyProjectId = signal<string | null>(null);
  readonly selectedCoolifyWebsiteProjectId = signal<string | null>(null);
  readonly selectedCoolifyServerProjectId = signal<string | null>(null);
  readonly selectedRepo = signal<GitHubRepo | null>(null);
  readonly selectedBranch = signal<string | null>(null);
  readonly selectedVercelProjectId = signal<string | null>(null);
  readonly selectedRailwayProjectId = signal<string | null>(null);
  readonly loadingCoolifyProjects = signal(false);
  /**
   * Plan item 4.23: a new app is created, in a new Coolify project of its own. The hosting step used to
   * open on "Use existing", a list of every live Coolify app -- the one choice that overwrites something
   * running. Existing apps and projects are behind "Change" (`coolifyChoicesOpen`).
   */
  readonly coolifyHostingMode = signal<'existing' | 'create'>('create');
  readonly coolifyWebsiteHostingMode = signal<'existing' | 'create'>('create');
  readonly coolifyServerHostingMode = signal<'existing' | 'create'>('create');
  /** Whether the user asked to pick an existing Coolify project or app instead of the default. */
  readonly coolifyChoicesOpen = signal(false);
  readonly creatingCoolifyProject = signal(false);
  readonly loadingCoolifyInfrastructure = signal(false);
  readonly coolifyInfrastructure = signal<CoolifyInfrastructure | null>(null);
  readonly loadingCoolifyEnvironments = signal(false);
  readonly coolifyEnvironments = signal<CoolifyInfrastructureResource[]>([]);
  readonly saving = signal(false);
  readonly error = signal<string | null>(null);
  readonly loadingCredentials = signal(true);
  readonly credentialsFailed = signal(false);
  readonly loadingVercelProjects = signal(false);
  readonly loadingRailwayProjects = signal(false);
  readonly connectingVercelOAuth = signal(false);
  readonly connectingRailwayOAuth = signal(false);
  readonly creatingVercelProject = signal(false);
  readonly creatingRailwayProject = signal(false);
  readonly vercelHostingMode = signal<'existing' | 'create'>('existing');
  readonly railwayHostingMode = signal<'existing' | 'create'>('existing');
  readonly websiteBuildProfile = signal<FrontendBuildProfile | null>(null);
  readonly detectingWebsiteProfile = signal(false);
  readonly serverBuildProfile = signal<ServerBuildProfile | null>(null);
  readonly detectingServerProfile = signal(false);
  readonly databaseRequirements = signal<DatabaseRequirementProfile | null>(null);
  readonly detectingDatabaseRequirements = signal(false);
  readonly deploymentPlan = signal<DeploymentPlan | null>(null);
  readonly deploymentReadiness = signal<DeploymentReadinessResult | null>(null);
  readonly loadingDeploymentReadiness = signal(false);
  readonly loadingDeploymentPlan = signal(false);
  readonly showManualOverride = signal(false);
  readonly activePlanParts = signal<DeploymentPlanPart[]>([]);
  /** The unit Coolify app creation built from, per role; set only when creation detected one. */
  private readonly coolifyDetectedUnitPaths = signal<Partial<Record<'website' | 'server', string>>>({});
  /**
   * The detected unit each part is bound to when the project is created: what Coolify creation built
   * from, else the unit the plan part was planned from, else null (unbound, bound on first deploy).
   * Sent on from-plan so a project is born bound — left unbound, its first deploy guessed from the
   * stored folders, and the guess could pick a different unit from the one the app was created from.
   */
  readonly detectedUnitPaths = computed<Record<'website' | 'server', string | null>>(() => {
    const detected = this.coolifyDetectedUnitPaths();
    const planned = (role: 'website' | 'server') =>
      this.activePlanParts().find(part => part.role === role)?.unitPath ?? null;
    return {
      website: detected.website ?? planned('website'),
      server: detected.server ?? planned('server')
    };
  });

  /**
   * The answers to detection's questions, keyed by field and unit. Applied to the plan's parts here so
   * the from-plan request carries them, and stored as spec overrides once the project exists so the
   * next detection keeps them instead of asking again.
   */
  readonly detectionAnswers = signal<Record<string, DetectionAnswer>>({});
  /**
   * Per deploy-alone question, the server detection read in the folder the user picked instead. The
   * answer is recorded only once this exists, so the part from-plan creates is the unit detection
   * found there — never a bare folder taken on trust.
   */
  private readonly elsewhereServers = signal<Record<string, ServerBuildProfile>>({});
  /** Per question, why the folder the user picked cannot be used; the question stays open. */
  readonly detectionProblems = signal<Record<string, string>>({});
  /** Questions whose picked folder is being scanned. */
  readonly detectionChecking = signal<Record<string, boolean>>({});
  /** Overrides that could not be saved after the project was created; shown, never blocking. */
  readonly specOverrideNotices = signal<string[]>([]);
  /** Set when a deploy started but an answer was not saved, so the notice is read before leaving. */
  readonly deployedWithNotices = signal<{ projectId: string; deploymentId: string } | null>(null);

  /** What detection said about the plan, or null for an unread one (which carries no evidence or questions). */
  readonly planDetection = computed(() => {
    const detection = this.deploymentPlan()?.detection;
    return detection?.source === DeploymentPlanSource.Detection ? detection : null;
  });

  /**
   * What detection said when it could not read the repository at all (plan item 1.43), or null. There
   * is no plan then, only reasons; the classifier used to answer instead, with a plan read a different
   * way from what the deploy then did.
   */
  readonly planUnread = computed(() => {
    const detection = this.deploymentPlan()?.detection;
    return detection?.source === DeploymentPlanSource.Unread ? detection : null;
  });

  /**
   * Whether the plan card can review a low-confidence detection plan whose only open points are
   * questions the card asks. Before, any ambiguity made the plan "low" and dropped the user into the
   * manual "what to deploy" screen with nothing saying what had been unclear. An inconclusive read, or
   * the pages-or-server question, keep today's paths. A server detection cannot read is reviewable
   * when the plan asks about it (plan item 1.43): deploy the website alone, or point at its folder.
   */
  readonly detectionReviewable = computed(() => {
    const plan = this.deploymentPlan();
    const detection = this.planDetection();
    return !!plan && !!detection &&
      plan.confidence === 'low' &&
      !plan.clarifyingQuestion &&
      !detection.inconclusive &&
      detection.ambiguities.length > 0 &&
      detection.ambiguities.every(isAskable) &&
      detection.unsupported
        .filter(item => item.role === 'server')
        .every(item => detection.ambiguities.some(a => isDeployAloneQuestion(a) && samePath(a.unitPath, item.unitPath))) &&
      plan.parts.some(isAppPart);
  });

  /** One question per ambiguity the card asks; none for an unread plan or one the card does not review. */
  readonly detectionQuestions = computed<DeploymentPlanAmbiguity[]>(() =>
    this.detectionReviewable() ? this.planDetection()!.ambiguities : []
  );

  readonly unansweredDetectionQuestions = computed(() => {
    const answers = this.detectionAnswers();
    return this.detectionQuestions().filter(question => !answers[answerKey(question)]);
  });

  /**
   * Workers and cron jobs the repository declares (plan item 3.26). Listed for the user to confirm,
   * never run on the declaration alone: a Procfile line left behind, or a nightly job written for
   * another environment, would otherwise start against production the moment the project exists.
   */
  readonly declaredProcesses = computed<DeploymentPlanDeclaredProcess[]>(() =>
    this.planDetection()?.declaredProcesses ?? []
  );

  /** Keys of the declared processes the user ticked; every row starts unticked. */
  private readonly selectedProcessKeys = signal<ReadonlySet<string>>(new Set());

  /**
   * Whether a chosen server part deploys on Coolify, the only provider that runs workers and cron
   * jobs so far. Reads the parts the user accepted, or the plan's own before acceptance.
   */
  readonly processesRunnable = computed(() => {
    const active = this.activePlanParts();
    const parts = active.length > 0 ? active : this.deploymentPlan()?.parts ?? [];
    return parts.some(part => part.role === 'server' && part.providerName === ProviderName.Coolify);
  });

  /**
   * What the create request carries: the ticked rows of the plan as it is now, so a tick left over
   * from another plan cannot confirm a process this one never listed, and a tick made while the
   * server was on Coolify does not survive moving it elsewhere.
   */
  readonly confirmedProcesses = computed<ConfirmedProcess[]>(() => {
    if (!this.processesRunnable()) {
      return [];
    }
    const selected = this.selectedProcessKeys();
    return this.declaredProcesses()
      .filter(process => process.schedulable && selected.has(processKey(process)))
      .map(process => ({ unitPath: process.unitPath, name: process.name, kind: process.kind }));
  });

  /** Databases the repository declares, from the plan as it is now. */
  readonly declaredDatastores = computed<DeploymentPlanDeclaredDatastore[]>(
    () => this.deploymentPlan()?.declaredDatastores ?? []
  );

  /** What the datastores picker last emitted; replaced, never merged, so a stale tick cannot linger. */
  private readonly selectedDatastores = signal<RequestedDatastore[]>([]);

  /**
   * MySQL, MariaDB and MongoDB are provisioned only on Coolify (plan 3.27), so the request carries
   * them only while a server part is on Coolify — the same rule as workers and cron jobs.
   */
  readonly requestedDatastores = computed<RequestedDatastore[]>(() =>
    this.processesRunnable() ? this.selectedDatastores() : []
  );

  onDatastoresChange(selection: RequestedDatastore[]): void {
    this.selectedDatastores.set(selection);
  }

  isProcessSelected(process: DeploymentPlanDeclaredProcess): boolean {
    return this.canSelectProcess(process) && this.selectedProcessKeys().has(processKey(process));
  }

  processKindLabel(process: DeploymentPlanDeclaredProcess): string {
    return process.kind === DeclaredProcessKind.Cron ? 'Scheduled job' : 'Background worker';
  }

  canSelectProcess(process: DeploymentPlanDeclaredProcess): boolean {
    return process.schedulable && this.processesRunnable();
  }

  toggleProcess(process: DeploymentPlanDeclaredProcess, selected: boolean): void {
    if (selected && !this.canSelectProcess(process)) {
      return;
    }
    this.selectedProcessKeys.update(keys => {
      const next = new Set(keys);
      if (selected) {
        next.add(processKey(process));
      } else {
        next.delete(processKey(process));
      }
      return next;
    });
  }

  /** The ref detection read: the picker browses it and overrides are fingerprinted against it. */
  readonly scannedRef = computed(() => this.planDetection()?.commitSha || this.selectedBranch() || '');

  /** Whether the user is saying what the project holds: they asked to, or the scan was too unsure to plan it. */
  readonly describesParts = computed(() => {
    const plan = this.deploymentPlan();
    return this.showManualOverride()
      || (!!plan && !this.planUnread() && plan.confidence !== 'high' && !plan.clarifyingQuestion && !this.detectionReviewable());
  });

  /**
   * The steps as the user meets them, which are not the numbers the code uses. Counting those said
   * "Step 1 of 3" and then "Step 3 of 3", because choosing a branch is skipped whenever there is a main one.
   */
  readonly stages = computed(() =>
    this.describesParts() || this.step() > 3
      ? ['Choose your project', 'Say what is in it', 'Choose where it runs', 'Check and add']
      : ['Choose your project', 'Check the plan', 'Publish']
  );

  /** Where the user is in `stages`, counted from 1. Picking a branch is part of choosing the project. */
  readonly place = computed(() => {
    const step = this.step();
    if (step <= 2) {
      return 1;
    }
    if (step > 3) {
      return step - 1;
    }
    return !this.describesParts() && (this.showEnvStep() || this.deployedWithNotices()) ? 3 : 2;
  });

  readonly stageLabel = computed(() => this.stages()[this.place() - 1]);

  introTitle(): string {
    switch (this.step()) {
      case 2:
        return 'Which branch should we publish?';
      case 3:
        if (this.deployedWithNotices()) {
          return 'Your app is on its way';
        }
        if (this.showEnvStep()) {
          return 'One last thing';
        }
        return this.describesParts() ? 'Tell us about your project' : 'Check the plan';
      case 4:
        return 'Choose where it runs';
      case 5:
        return 'Check and add';
      default:
        return 'Add an app';
    }
  }

  introSubtitle(): string {
    switch (this.step()) {
      case 2:
        return 'This is the copy of your code that people will see.';
      case 3:
        if (this.deployedWithNotices()) {
          return 'DeployAt is putting it online now.';
        }
        if (this.showEnvStep()) {
          return 'Give your app what it needs, and it goes online.';
        }
        return this.describesParts()
          ? 'You know it best. Say what it holds and where, and DeployAt does the rest.'
          : 'Nothing goes online until you say so.';
      case 4:
        return 'Your app needs a server to live on.';
      case 5:
        return 'Have a look before DeployAt adds it.';
      default:
        return 'Choose the project you want to put online.';
    }
  }

  search = '';
  projectName = '';
  readonly selectedLogoKey = signal<string | null>(null);
  newVercelProjectName = '';
  newRailwayProjectName = '';
  newCoolifyProjectName = '';
  newCoolifyWebsiteProjectName = '';
  newCoolifyServerProjectName = '';
  selectedCoolifyCredentialId = '';
  selectedCoolifyGithubAppId = '';
  selectedCoolifyProjectUuid = '';
  selectedCoolifyServerUuid = '';
  selectedCoolifyEnvironmentName = '';
  selectedVercelCredentialId = '';
  selectedRailwayCredentialId = '';
  deploymentMode: DeploymentMode | null = null;
  publishCoolify = false;
  publishWebsite = false;
  publishServer = false;
  websiteRootPath = '';
  serverRootPath = '';
  websiteFolderSelected = false;
  serverFolderSelected = false;
  envRows: EnvRow[] = [{ key: '', value: '' }];

  constructor(
    private readonly api: ApiService,
    private readonly router: Router,
    private readonly route: ActivatedRoute,
    private readonly projectsStore: ProjectsStore
  ) {
    // The message sits at the top and the button that caused it at the bottom, often out of sight.
    effect(() => this.problemNote()?.nativeElement.scrollIntoView?.({ block: 'nearest' }));
  }

  ngOnInit(): void {
    this.loadRepos();
    this.loadCredentials();

    this.resumeAfterConnecting();
  }

  ngOnDestroy(): void {
    clearTimeout(this.searchTimer);
  }

  /** Back from connecting a provider: the project chosen before leaving is chosen again, and its plan read again. */
  private resumeAfterConnecting(): void {
    const params = this.route.snapshot.queryParamMap;
    const returning = params.has('step') || params.get('vercel') === 'connected' || params.get('railway') === 'connected';
    const saved = sessionStorage.getItem(DraftKey);
    sessionStorage.removeItem(DraftKey);
    if (!returning || !saved) {
      return;
    }
    const draft = readDraft(saved);
    if (!draft) {
      return;
    }
    this.selectedRepo.set(draft.repo);
    this.projectName = draft.projectName;
    this.onProjectNameChange();
    this.selectedLogoKey.set(draft.logoKey);
    this.selectedBranch.set(draft.branch);
    if (draft.branch) {
      // Read again so "Change" has branches to offer; the plan does not wait for them.
      const [owner, name] = draft.repo.fullName.split('/');
      this.api.listBranches(owner, name).subscribe({
        next: response => this.branches.set(response.branches),
        error: () => this.branches.set([{ name: draft.branch! }])
      });
      this.enterPartsStep();
    }
  }

  private keepForReturn(): void {
    const repo = this.selectedRepo();
    if (!repo) {
      return;
    }
    const draft: WizardDraft = {
      repo, branch: this.selectedBranch(), projectName: this.projectName, logoKey: this.selectedLogoKey()
    };
    sessionStorage.setItem(DraftKey, JSON.stringify(draft));
  }

  /** Moves to a step, leaving behind a message that was about the one before. */
  goTo(step: number): void {
    this.error.set(null);
    this.step.set(step);
  }

  backFromParts(): void {
    this.showManualOverride.set(false);
    this.forgetShape();
    // Opened from the plan, the plan is what is behind it; with no plan to go back to, the project is.
    if (this.describesParts() || !this.deploymentPlan()) {
      this.goTo(1);
    }
  }

  isUpload(): boolean {
    return uploadIdOf(this.selectedRepo()?.fullName) !== null;
  }

  setHostingMode(slot: HostingSlot, mode: 'existing' | 'create'): void {
    switch (slot) {
      case HostingSlot.Vercel:
        return this.setVercelHostingMode(mode);
      case HostingSlot.Railway:
        return this.setRailwayHostingMode(mode);
      case HostingSlot.CoolifyWebsite:
        return this.setCoolifyWebsiteHostingMode(mode);
      case HostingSlot.CoolifyServer:
        return this.setCoolifyServerHostingMode(mode);
      default:
        return this.setCoolifyHostingMode(mode);
    }
  }

  /** Whether anything on the hosting step is about to be made in Coolify, and so needs a place to go. */
  createsCoolifyApp(): boolean {
    if (this.publishCoolify) {
      return this.coolifyHostingMode() === 'create';
    }
    return this.coolifyWebsiteHostingMode() === 'create'
      || (!this.isSingleOriginComposePlan() && this.coolifyServerHostingMode() === 'create');
  }

  repoOwner(): string | null {
    const repo = this.selectedRepo()?.fullName;
    return repo?.split('/')[0] ?? null;
  }

  repoName(): string | null {
    const repo = this.selectedRepo()?.fullName;
    return repo?.split('/')[1] ?? null;
  }

  loadCredentials(): void {
    this.loadingCredentials.set(true);
    this.api.getCredentials().subscribe({
      next: (response) => {
        this.credentials.set(response.credentials);
        this.loadingCredentials.set(false);
        const vercel = response.credentials.find(c => c.providerName === ProviderName.Vercel);
        if (vercel) {
          this.selectedVercelCredentialId = vercel.id;
          this.loadVercelProjects();
        }
        const railway = response.credentials.find(c => c.providerName === ProviderName.Railway);
        if (railway) {
          this.selectedRailwayCredentialId = railway.id;
          this.loadRailwayProjects();
        }
        const coolify = response.credentials.find(c => c.providerName === ProviderName.Coolify);
        if (coolify) {
          this.selectedCoolifyCredentialId = coolify.id;
          this.loadCoolifyProjects();
        }
      },
      error: (err) => {
        this.loadingCredentials.set(false);
        this.credentialsFailed.set(true);
        this.error.set(err?.error?.error?.message ?? "We couldn't load your connections. Reload the page to try again.");
      }
    });
  }

  connectWithVercel(): void {
    this.keepForReturn();
    this.connectingVercelOAuth.set(true);
    this.api.getVercelLoginUrl('/projects/new?step=4').subscribe({
      next: (response) => {
        window.location.href = response.url;
      },
      error: (err) => {
        this.connectingVercelOAuth.set(false);
        this.error.set(err?.error?.error?.message ?? "We couldn't open Vercel. Try again in a moment.");
      }
    });
  }

  connectWithRailway(): void {
    this.keepForReturn();
    this.connectingRailwayOAuth.set(true);
    this.api.getRailwayLoginUrl('/projects/new?step=4').subscribe({
      next: (response) => {
        window.location.href = response.url;
      },
      error: (err) => {
        this.connectingRailwayOAuth.set(false);
        this.error.set(err?.error?.error?.message ?? "We couldn't open Railway. Try again in a moment.");
      }
    });
  }

  goToConnections(): void {
    this.keepForReturn();
    void this.router.navigate(['/settings/connections'], {
      queryParams: { returnUrl: '/projects/new', step: 3 }
    });
  }

  /**
   * Site only, API only and site-and-API-separately are the Vercel/Railway paths. Hidden while DeployAt is
   * Coolify-only, unless the user already connected one of them or the plan itself chose that path.
   */
  offerLegacyModes(): boolean {
    return LEGACY_PROVIDERS_ENABLED
      || this.vercelCredentials().length > 0
      || this.railwayCredentials().length > 0
      || this.deploymentMode === 'website' || this.deploymentMode === 'server' || this.deploymentMode === 'both';
  }

  isCoolifyFullStack(): boolean {
    return this.deploymentMode === 'coolify-fullstack';
  }

  /** A private repo deployed to Coolify needs a GitHub App picked so Coolify can read the code. */
  requiresCoolifyGithubApp(): boolean {
    // DeployAt's servers build through DeployAt's own GitHub App (plan item 6.7): nothing to pick.
    if (!this.selectedRepo()?.private || this.usesPlatform()) {
      return false;
    }
    const kind = this.deploymentPlan()?.planKind;
    return kind === DeploymentPlanKind.CoolifyFullStack
      || kind === DeploymentPlanKind.CoolifyCompose
      || kind === DeploymentPlanKind.CoolifySingle;
  }

  /**
   * Reads the plan rather than assuming a shape. The hint used to promise "two Coolify
   * applications" unconditionally, which contradicted the single-origin compose plan the
   * analysis step now produces for exactly this stack.
   */
  coolifyFullStackHint(): string {
    if (this.isSingleOriginComposePlan()) {
      return 'Your website and your server run side by side and share one address.';
    }
    return 'Your website and your server each become their own app in Coolify. DeployAt connects them to each ' +
      'other, and adds a database if your server needs one.';
  }

  /**
   * The providers this app needs that are not connected. Read from the plan until a shape is chosen:
   * it used to be empty until the user accepted, so the first press of the button did nothing visible,
   * and on the settings step it did nothing at all.
   */
  missingConnections(): string[] {
    const connected = new Set(this.credentials().map(credential => credential.providerName));
    const needed = new Set<string>();
    if (this.deploymentMode === null) {
      if (this.loadingCredentials() || this.credentialsFailed()) {
        return [];
      }
      this.activePlanParts().filter(isAppPart).forEach(part => needed.add(part.providerName));
    } else {
      if (this.publishWebsite) {
        needed.add(ProviderName.Vercel);
      }
      if (this.publishServer) {
        needed.add(ProviderName.Railway);
      }
      if (this.publishCoolify || this.isCoolifyFullStack()) {
        needed.add(ProviderName.Coolify);
      }
    }
    return PROVIDER_NAMES.filter(([provider]) => needed.has(provider) && !connected.has(provider)).map(([, name]) => name);
  }

  vercelCredentials(): CredentialSummary[] {
    return this.credentials().filter(c => c.providerName === ProviderName.Vercel);
  }

  railwayCredentials(): CredentialSummary[] {
    return this.credentials().filter(c => c.providerName === ProviderName.Railway);
  }

  coolifyCredentials(): CredentialSummary[] {
    return this.credentials().filter(c => c.providerName === ProviderName.Coolify);
  }

  /** Waits for a pause in the typing, so a name is one question to GitHub rather than one per letter. */
  searchRepos(): void {
    clearTimeout(this.searchTimer);
    this.searchTimer = setTimeout(() => this.loadRepos(), SearchPauseMs);
  }

  loadRepos(): void {
    // Answers can arrive out of order; only the last question asked counts.
    const request = ++this.reposRequest;
    this.reposState.set(ReposState.Loading);
    this.api.listRepos(1, 30, this.search.trim() || undefined).subscribe({
      next: (response) => {
        if (request !== this.reposRequest) {
          return;
        }
        this.repos.set(response.repos);
        this.moreRepos.set(response.hasMore ?? false);
        this.reposState.set(ReposState.Ready);
      },
      error: (err) => {
        if (request !== this.reposRequest) {
          return;
        }
        this.reposProblem.set(err?.error?.error?.message ?? 'GitHub did not answer.');
        this.reposState.set(ReposState.Failed);
      }
    });
  }

  selectRepo(repo: GitHubRepo): void {
    this.selectedRepo.set(repo);
    const repoName = repo.fullName.split('/')[1] ?? repo.fullName;
    this.projectName = repoName;
    this.onProjectNameChange();
  }

  /** An uploaded project stands in for a repository from here on; it is not private, as no GitHub App reads it. */
  selectUpload(upload: ProjectUpload): void {
    this.selectedRepo.set({ fullName: upload.repositoryFullName, defaultBranch: upload.defaultBranch, private: false });
    this.projectName = upload.name;
    this.onProjectNameChange();
  }

  onProjectNameChange(): void {
    const base = this.sanitizeName(this.projectName);
    this.newVercelProjectName = base;
    this.newRailwayProjectName = `${base}-api`;
    this.newCoolifyProjectName = base;
    this.newCoolifyWebsiteProjectName = base;
    this.newCoolifyServerProjectName = `${base}-api`;
  }

  private sanitizeName(name: string): string {
    return name
      .trim()
      .toLowerCase()
      .replace(/[^a-z0-9._-]+/g, '-')
      .replace(/-+/g, '-')
      .replace(/^[-.]+|[-.]+$/g, '') || 'app';
  }

  nextFromRepo(): void {
    const repo = this.selectedRepo();
    if (!repo) return;
    const [owner, name] = repo.fullName.split('/');
    this.error.set(null);
    this.openingRepo.set(true);
    this.api.listBranches(owner, name).subscribe({
      next: (response) => {
        this.openingRepo.set(false);
        this.branches.set(response.branches);
        this.selectedBranch.set(response.branches.some(branch => branch.name === repo.defaultBranch) ? repo.defaultBranch : null);
        // Plan item 4.22: the default branch is what nearly everyone publishes, so the plan opens on
        // it and names it, with "Change" for another. A repository without a usable default still asks.
        if (repo.defaultBranch && response.branches.some(branch => branch.name === repo.defaultBranch)) {
          this.enterPartsStep();
        } else {
          this.step.set(2);
        }
      },
      error: (err) => {
        this.openingRepo.set(false);
        this.error.set(err?.error?.error?.message ?? "We couldn't open that project on GitHub. Try again in a moment.");
      }
    });
  }

  detectionAnswer(question: DeploymentPlanAmbiguity): string | null {
    return this.detectionAnswers()[answerKey(question)]?.value ?? null;
  }

  /** The parts the evidence list explains: the website and server the card shows, never a database. */
  evidenceParts(): DeploymentPlanPart[] {
    return this.activePlanParts().filter(isAppPart);
  }

  detectionProblem(question: DeploymentPlanAmbiguity): string | null {
    return this.detectionProblems()[answerKey(question)] ?? null;
  }

  detectionCheckingFolder(question: DeploymentPlanAmbiguity): boolean {
    return this.detectionChecking()[answerKey(question)] === true;
  }

  answerDetectionQuestion(question: DeploymentPlanAmbiguity, answer: DetectionAnswer): void {
    const key = answerKey(question);
    this.detectionProblems.update(current => withoutKey(current, key));
    if (isDeployAloneQuestion(question) && answer.value !== SpecOverrideDeployValue.False) {
      this.checkServerElsewhere(question, answer.value);
      return;
    }
    this.elsewhereServers.update(current => withoutKey(current, key));
    this.recordDetectionAnswer(question, answer);
  }

  /**
   * "Somewhere else…" on the question about a server detection cannot read: scan the picked folder
   * first. Review of plan item 1.43 — the folder used to be taken on trust: a bare server part with no
   * framework or commands went to from-plan, and deploy=true was stored on a folder that almost always
   * held nothing detection could deploy (the question only exists because it found no server), which
   * DetectionOverrides then raised as a question on every later detection. Only a server unit detection
   * actually found there answers the question.
   */
  private checkServerElsewhere(question: DeploymentPlanAmbiguity, folder: string): void {
    const key = answerKey(question);
    const owner = this.repoOwner();
    const name = this.repoName();
    // Unanswered while the folder is read, so Deploy stays disabled until there is a server to deploy.
    this.detectionAnswers.update(current => withoutKey(current, key));
    this.elsewhereServers.update(current => withoutKey(current, key));
    this.refreshPlanParts();
    if (!owner || !name) {
      return;
    }
    const where = folder === '' ? 'the main folder' : folder;
    this.detectionChecking.update(current => ({ ...current, [key]: true }));
    this.api.detectServerBuildProfile(owner, name, folder, this.scannedRef()).subscribe({
      next: profile => {
        this.detectionChecking.update(current => withoutKey(current, key));
        const unitPath = profile?.detection?.source === DeploymentPlanSource.Detection ? profile.unitPath ?? null : null;
        if (unitPath === null) {
          const reason = profile?.detection?.reason ?? 'it found no server there';
          this.detectionProblems.update(current => ({ ...current, [key]: `DeployAt can't run ${where} either: ${reason}` }));
          return;
        }
        this.elsewhereServers.update(current => ({ ...current, [key]: profile }));
        this.recordDetectionAnswer(question, { unitPath: question.unitPath, field: question.field, value: unitPath });
      },
      error: err => {
        this.detectionChecking.update(current => withoutKey(current, key));
        const reason = err?.error?.error?.message ?? 'the request failed';
        this.detectionProblems.update(current => ({ ...current, [key]: `We couldn't read ${where}: ${reason}` }));
      }
    });
  }

  private recordDetectionAnswer(question: DeploymentPlanAmbiguity, answer: DetectionAnswer): void {
    this.detectionAnswers.update(current => ({ ...current, [answerKey(question)]: answer }));
    this.refreshPlanParts();
  }

  private refreshPlanParts(): void {
    const plan = this.deploymentPlan();
    if (!plan) {
      return;
    }
    this.error.set(null);
    this.activePlanParts.set(this.partsWithAnswers(plan.parts));
    this.loadDeploymentReadiness();
  }

  /**
   * The plan's parts with every answer applied, so what the user chose is what from-plan creates —
   * storing the override alone would leave the first deploy on the folder detection guessed.
   */
  private partsWithAnswers(parts: DeploymentPlanPart[]): DeploymentPlanPart[] {
    const result = parts.map(part => ({ ...part }));
    const answers = this.detectionAnswers();
    for (const question of this.detectionQuestions()) {
      const answer = answers[answerKey(question)];
      if (!answer) {
        continue;
      }

      if (isDeployAloneQuestion(question)) {
        // "Deploy the website alone" changes nothing; a folder picked instead adds the server detection
        // read there (plan item 1.43) — with its own commands and framework, never a bare folder.
        const profile = this.elsewhereServers()[answerKey(question)];
        if (answer.value !== SpecOverrideDeployValue.False && profile && !result.some(part => part.role === 'server')) {
          const website = result.find(part => part.role === 'website');
          result.push({
            role: 'server',
            providerName: website?.providerName === ProviderName.Coolify ? ProviderName.Coolify : ProviderName.Railway,
            rootDirectory: profile.rootDirectory ?? answer.value,
            serviceDirectory: profile.serviceDirectory ?? profile.rootDirectory ?? answer.value,
            buildCommand: profile.buildCommand ?? undefined,
            installCommand: profile.installCommand ?? undefined,
            startCommand: profile.startCommand ?? undefined,
            framework: profile.framework ?? undefined,
            dockerfilePath: profile.dockerfilePath ?? undefined,
            unitPath: answer.value,
            evidence: profile.evidence ?? null
          });
        }
        continue;
      }

      if (question.field === SpecOverrideField.Deploy) {
        // A deploy question is asked at the repository root and names no part; the part it is about
        // is the one detection planned from one of the candidates (or the only app part there is).
        const appParts = result.filter(isAppPart);
        const target = appParts.find(part => part.unitPath != null && question.candidates.includes(part.unitPath))
          ?? (appParts.length === 1 ? appParts[0] : undefined);
        if (target) {
          this.moveToFolder(target, folderOf(answer.value, question.candidates));
        }
        continue;
      }

      const target = result.find(part => isAppPart(part) && samePath(part.unitPath, question.unitPath));
      if (!target) {
        continue;
      }
      switch (question.field) {
        case SpecOverrideField.Role:
          if (answer.value === 'website' || answer.value === 'server') {
            target.role = answer.value;
          }
          break;
        case SpecOverrideField.BuildContext:
          target.rootDirectory = answer.value;
          break;
        case SpecOverrideField.WorkingDirectory:
          if (target.role === 'server') {
            target.serviceDirectory = answer.value;
          } else {
            target.rootDirectory = answer.value;
          }
          break;
        case SpecOverrideField.OutputDirectory:
          target.outputDirectory = answer.value;
          break;
        case SpecOverrideField.DockerfilePath:
          target.dockerfilePath = answer.value;
          break;
        default:
          // Framework, port, commands: nothing on the plan part carries them in a form the answer
          // maps onto, so they take effect through the stored override at the first deploy.
          break;
      }
    }
    return result;
  }

  /** Re-points a part at another folder: the directories that named the old unit, and the binding. */
  private moveToFolder(part: DeploymentPlanPart, folder: string): void {
    const previous = part.unitPath ?? null;
    if (previous !== null && samePath(previous, folder)) {
      return;
    }
    let moved = false;
    if (previous !== null && samePath(part.rootDirectory, previous)) {
      part.rootDirectory = folder;
      moved = true;
    }
    if (previous !== null && part.serviceDirectory != null && samePath(part.serviceDirectory, previous)) {
      part.serviceDirectory = folder;
      moved = true;
    }
    if (!moved) {
      part.rootDirectory = folder;
      if (part.serviceDirectory != null) {
        part.serviceDirectory = folder;
      }
    }
    part.unitPath = folder;
    // The evidence was read for the folder detection guessed; it says nothing about the one chosen.
    part.evidence = null;
  }

  /** One override per answer, in the shape the API stores: a `deploy` answer is `deploy=true` on the folder. */
  private specOverrideRequests(): SetSpecOverrideRequest[] {
    const answers = this.detectionAnswers();
    const ref = this.scannedRef() || null;
    return this.detectionQuestions()
      .map(question => ({ question, answer: answers[answerKey(question)] }))
      .filter(item => !!item.answer)
      .map(({ question, answer }) =>
        isDeployAloneQuestion(question)
          ? answer.value === SpecOverrideDeployValue.False
            // Stored on the server's folder: detection treats deploy=false on an app it found but
            // cannot deploy as settled, so the next detection does not ask again.
            ? { unitPath: question.unitPath, field: SpecOverrideField.Deploy, value: SpecOverrideDeployValue.False, ref }
            // The answer is the unit detection found in the picked folder (checkServerElsewhere), so
            // deploy=true names a present, deployable unit and the next detection plans it.
            : { unitPath: answer.value, field: SpecOverrideField.Deploy, value: SpecOverrideDeployValue.True, ref }
          : question.field === SpecOverrideField.Deploy
          ? {
              unitPath: folderOf(answer.value, question.candidates),
              field: SpecOverrideField.Deploy,
              value: SpecOverrideDeployValue.True,
              ref
            }
          : { unitPath: question.unitPath, field: question.field as SpecOverrideField, value: answer.value, ref }
      );
  }

  /**
   * Stores each answer against the project just created. A failure is a notice, not an error: the
   * project exists and its parts already carry the answer, so failing the deploy over the override
   * would strand a created project for a choice that only matters to the next re-detection.
   */
  private saveDetectionAnswers(projectId: string): Observable<void> {
    const requests = this.specOverrideRequests();
    if (requests.length === 0) {
      return of(undefined);
    }
    return forkJoin(
      requests.map(request =>
        this.api.setSpecOverride(projectId, request).pipe(
          map((): string | null => null),
          catchError(err => {
            const reason = err?.error?.error?.message ?? 'the server did not accept it';
            const where = request.unitPath === '' ? 'the main folder' : request.unitPath;
            return of(`Your answer about ${where} was used this time but could not be saved, so DeployAt may ask again: ${reason}`);
          })
        )
      )
    ).pipe(
      map(notices => {
        this.specOverrideNotices.set(notices.filter((notice): notice is string => notice !== null));
      })
    );
  }

  /** A shape chosen on an earlier visit belongs to that visit: the plan says what it needs itself. */
  private forgetShape(): void {
    this.deploymentMode = null;
    this.publishWebsite = false;
    this.publishServer = false;
    this.publishCoolify = false;
  }

  goToStartedDeploy(): void {
    const started = this.deployedWithNotices();
    if (started) {
      void this.router.navigate(['/projects', started.projectId, 'deploy', started.deploymentId]);
    }
  }

  enterPartsStep(): void {
    this.step.set(3);
    this.showManualOverride.set(false);
    this.activePlanParts.set([]);
    this.deploymentPlan.set(null);
    this.forgetShape();
    this.selectedProcessKeys.set(new Set());
    this.selectedDatastores.set([]);
    this.loadDeploymentPlan();
  }

  loadDeploymentPlan(): void {
    const owner = this.repoOwner();
    const name = this.repoName();
    const branch = this.selectedBranch();
    if (!owner || !name || !branch) {
      return;
    }

    this.loadingDeploymentPlan.set(true);
    this.error.set(null);
    this.planProblem.set(null);
    this.showEnvStep.set(false);
    this.detectionAnswers.set({});
    this.elsewhereServers.set({});
    this.detectionProblems.set({});
    this.detectionChecking.set({});
    this.specOverrideNotices.set([]);
    this.deployedWithNotices.set(null);
    this.api.getDeploymentPlan(owner, name, branch).subscribe({
      next: (plan) => {
        this.deploymentPlan.set(plan);
        this.loadingDeploymentPlan.set(false);
        if (plan.confidence === 'high' || this.detectionReviewable()) {
          this.activePlanParts.set(plan.parts);
        }

        // A Coolify plan needs a destination project before it can be accepted. Loading it here
        // rather than only on the manual path is what lets the plan card offer the choice —
        // otherwise accepting fails with "pick which one" and there is nowhere to pick.
        if (plan.parts.some(part => part.providerName === ProviderName.Coolify)) {
          this.ensureCoolifyDestinations();
        }

        this.loadDeploymentReadiness();
      },
      error: (err) => {
        this.loadingDeploymentPlan.set(false);
        this.planProblem.set(err?.error?.error?.message ?? 'DeployAt did not get an answer from GitHub.');
      }
    });
  }

  loadDeploymentReadiness(): void {
    const owner = this.repoOwner();
    const name = this.repoName();
    const branch = this.selectedBranch();
    const parts = this.activePlanParts().length > 0
      ? this.activePlanParts()
      : this.deploymentPlan()?.parts ?? [];
    if (!owner || !name || !branch || parts.length === 0) {
      this.deploymentReadiness.set(null);
      return;
    }

    this.loadingDeploymentReadiness.set(true);
    this.api.scanDeploymentReadiness(owner, name, branch, parts).subscribe({
      next: (result) => {
        this.deploymentReadiness.set(result);
        this.loadingDeploymentReadiness.set(false);
      },
      error: () => {
        this.deploymentReadiness.set(null);
        this.loadingDeploymentReadiness.set(false);
      }
    });
  }

  acceptDeploymentPlan(): void {
    const parts = this.activePlanParts();
    if (parts.length === 0) {
      return;
    }

    if (this.needsCoolifyProjectName()) {
      this.error.set('Give the new Coolify project a name, or pick one you already have.');
      return;
    }

    if (this.unansweredDetectionQuestions().length > 0) {
      this.error.set('Answer the questions in the plan first, so DeployAt publishes the right folder.');
      return;
    }

    this.applyPlanParts(parts);

    // A compose app boots straight into its env, so the env is collected *before* the first
    // deploy — the ordering proven live: without it the API crash-loops and nginx answers 502.
    if (this.isSingleOriginComposePlan()) {
      this.loadEnvSchema();
      this.showEnvStep.set(true);
      return;
    }

    // Any other app with a server is asked too, when its scan finds settings: a Go server that would not
    // start without ADMIN_EMAIL and ADMIN_PASSWORD was deployed without being asked for either (2026-12-15).
    // A website that renders on a server is the app's server when it has no other (dataOwnerPart).
    // With nothing found it deploys at once, as before -- no extra step for an app that declares nothing.
    if (dataOwnerPart(parts)) {
      // "Could not look" is not "needs nothing": the step says the scan could not read the code, and the
      // user goes on from there (2026-12-15, the Next.js test app deployed unasked on an unread scan).
      this.loadEnvSchema(found => {
        if (found.length > 0 || this.envScanInconclusive()) {
          this.showEnvStep.set(true);
        } else {
          this.deployFromPlan();
        }
      });
      return;
    }

    this.deployFromPlan();
  }

  selectClarifyingOption(optionId: string): void {
    const question = this.deploymentPlan()?.clarifyingQuestion;
    const option = question?.options.find(item => item.id === optionId);
    if (!option) {
      return;
    }

    // The answer completes the plan. Only the parts used to change, so the card went on showing the same
    // question and choosing an answer looked like it did nothing.
    this.deploymentPlan.update(plan => plan && ({
      ...plan, parts: option.resolvesToParts, confidence: 'high', clarifyingQuestion: undefined
    }));
    this.activePlanParts.set(option.resolvesToParts);
    this.applyPlanParts(option.resolvesToParts);
    if (option.resolvesToParts.some(part => part.providerName === ProviderName.Coolify)) {
      this.ensureCoolifyDestinations();
    }
    this.loadDeploymentReadiness();
  }

  showManualConfiguration(): void {
    this.error.set(null);
    this.planProblem.set(null);
    this.showManualOverride.set(true);
    this.forgetShape();
    this.websiteRootPath = '';
    this.serverRootPath = '';
    this.websiteFolderSelected = false;
    this.serverFolderSelected = false;
    this.websiteBuildProfile.set(null);
    this.serverBuildProfile.set(null);
    this.databaseRequirements.set(null);
  }

  canAcceptPlan(): boolean {
    const readiness = this.deploymentReadiness();
    // Compose belongs here as much as split-origin: without its compose file Coolify has nothing to
    // build, so letting the plan be accepted only moves the failure into the build log.
    if (hasSetupRequirements(readiness) && !readiness.isReady) {
      return false;
    }

    return this.activePlanParts().length > 0 && this.unansweredDetectionQuestions().length === 0;
  }

  onSetupComplete(): void {
    this.loadDeploymentReadiness();
  }

  showDeploymentSetupPanel(readiness: DeploymentReadinessResult): boolean {
    return hasSetupRequirements(readiness);
  }

  /**
   * Whether the recommended path can write the files it is refusing the deploy over.
   *
   * The plan card is where a new app is stopped, and it used to send the user to Manual override —
   * a screen that changes which parts get deployed and writes nothing. For a shape DeployAI
   * scaffolds, the files it names are files it generates, so the offer belongs on the card that
   * named them.
   */
  canSetUpFilesFromPlan(): boolean {
    const readiness = this.deploymentReadiness();
    return !this.showManualOverride() &&
      hasSetupRequirements(readiness) &&
      !readiness!.isReady;
  }

  deployFromPlan(): void {
    const missing = this.missingConnections();
    if (missing.length > 0) {
      this.error.set(`Connect ${missing.join(' and ')} first. Go back to the plan and press Connect.`);
      return;
    }

    this.saving.set(true);
    this.error.set(null);
    this.specOverrideNotices.set([]);

    this.ensureProviderProjects().pipe(
      switchMap(() => this.createProjectFromPlanRequest()),
      // After create, not before: an override belongs to a project, and there is none until now.
      switchMap(project => this.saveDetectionAnswers(project.id).pipe(map(() => project))),
      // Env lands between create and the first deploy — the planner's proven ordering — so a
      // compose app boots configured instead of crash-looping on missing secrets.
      switchMap(project => this.pushEnvironmentIfCollected(project).pipe(map(() => project))),
      // Through Publish (plan item 4.21): files DeployAt writes itself are one approval here, not a
      // "not ready" error that sends the user to Fix setup and a pull request to merge.
      switchMap(project =>
        from(this.projectsStore.publishWithApproval(project.id)).pipe(
          map(result => ({ project, result }))
        )
      )
    ).subscribe({
      next: ({ project, result }) => {
        this.saving.set(false);
        this.projectsStore.refresh();
        if (result?.status !== PublishStatus.Started || !result.deploymentId) {
          // The project exists either way; declining or a file only the user can fix leaves it on its page.
          if (result?.message) {
            this.error.set(result.message);
          }
          void this.router.navigate(['/projects', project.id]);
          return;
        }

        const response = { deploymentId: result.deploymentId };
        if (this.specOverrideNotices().length > 0) {
          // The deploy is running either way; stopping here only makes sure the notice is read
          // rather than navigated past.
          this.deployedWithNotices.set({ projectId: project.id, deploymentId: response.deploymentId });
          return;
        }
        void this.router.navigate(['/projects', project.id, 'deploy', response.deploymentId]);
      },
      error: (err) => {
        this.saving.set(false);
        this.error.set(err?.error?.error?.message ?? err?.message ?? "We couldn't publish your app. Try again in a moment.");
      }
    });
  }

  private pushEnvironmentIfCollected(project: ProjectDetail): Observable<unknown> {
    const variables = this.envSchema()
      .map(schema => ({
        key: schema.name,
        value: (this.envValues[schema.name] ?? '').trim(),
        isSecret: schema.isSecret
      }))
      .filter(variable => variable.value.length > 0);

    if (variables.length === 0) {
      return of(undefined);
    }

    // A compose app is one app; anything else keeps server settings on its server, not its website --
    // unless the website is the app's server (dataOwnerPart).
    const serverTarget = this.isSingleOriginComposePlan()
      ? undefined
      : dataOwnerPart((project.targets ?? []).map(target => ({ target, ...this.targetIdentity(target.config) })))?.target;
    return this.api.setComposeEnvironment(project.id, variables, serverTarget?.id);
  }

  private targetIdentity(config: string | undefined): { role?: string; framework?: string; startCommand?: string } {
    try {
      const parsed = JSON.parse(config ?? '{}') as { role?: string; framework?: string; startCommand?: string };
      return { role: parsed.role?.toLowerCase(), framework: parsed.framework, startCommand: parsed.startCommand };
    } catch {
      return {};
    }
  }

  private ensureProviderProjects(): Observable<void> {
    const tasks: Observable<unknown>[] = [];

    if (this.publishWebsite && !this.selectedVercelProjectId()) {
      tasks.push(this.createVercelProjectRequest());
    }
    if (this.publishServer && !this.selectedRailwayProjectId()) {
      tasks.push(this.createRailwayProjectRequest());
    }
    if (this.publishCoolify && !this.selectedCoolifyProjectId()) {
      const loneWebsite = this.activePlanParts().every(part => part.role !== 'server')
        && this.activePlanParts().some(part => part.role === 'website');
      tasks.push(this.createCoolifyProjectRequest(loneWebsite ? 'website' : 'server', this.newCoolifyProjectName));
    }
    if (this.isCoolifyFullStack()) {
      if (this.isSingleOriginComposePlan()) {
        // One compose resource hosts both halves, so there is one application to create —
        // creating two would leave an orphan alongside it.
        if (!this.selectedCoolifyWebsiteProjectId()) {
          tasks.push(this.createCoolifyProjectRequest('website', this.newCoolifyWebsiteProjectName));
        }
      } else {
        if (!this.selectedCoolifyWebsiteProjectId()) {
          tasks.push(this.createCoolifyProjectRequest('website', this.newCoolifyWebsiteProjectName));
        }
        if (!this.selectedCoolifyServerProjectId()) {
          tasks.push(this.createCoolifyProjectRequest('server', this.newCoolifyServerProjectName));
        }
      }
    }

    if (tasks.length === 0) {
      return of(undefined);
    }

    return forkJoin(tasks).pipe(map(() => undefined));
  }

  private createProjectFromPlanRequest(): Observable<ProjectDetail> {
    const repo = this.selectedRepo();
    const branch = this.selectedBranch();
    if (!repo || !branch) {
      return throwError(() => new Error('Choose a project and a branch first.'));
    }

    // A compose plan deploys as one application, so only the website part becomes a target — but
    // the server half is still real, and the target has to carry it. Without this the project reads
    // back as a lone SPA: nothing knows a compose file is required, and the build gets rewritten to
    // a Dockerfile of the client alone.
    const composePart = this.isSingleOriginComposePlan()
      ? this.activePlanParts().find(part => part.role === 'server')
      : undefined;

    const parts = this.activePlanParts()
      .filter(part => part.role !== 'database')
      // The server half rides on the website target below; as a target of its own it deployed the
      // same compose app twice, whatever app had been picked for it.
      .filter(part => !(composePart && part.role === 'server'))
      .map(part => {
        const isWebsite = part.role === 'website';
        const isCoolify = part.providerName === ProviderName.Coolify;
        const credentialId = isCoolify
          ? this.selectedCoolifyCredentialId
          : (isWebsite ? this.selectedVercelCredentialId : this.selectedRailwayCredentialId);
        // Only a two-app plan keeps one Coolify app per half; a lone server or site lives in the one app
        // creation made. Reading the per-half slots for it stopped the FastAPI test app (2026-12-15) at
        // "Hosting setup is incomplete." with its Coolify app already created.
        const coolifyHalf = isWebsite ? this.selectedCoolifyWebsiteProjectId() : this.selectedCoolifyServerProjectId();
        const providerProjectId = isCoolify
          ? (this.isCoolifyFullStack() ? coolifyHalf : coolifyHalf || this.selectedCoolifyProjectId())
          : (isWebsite ? this.selectedVercelProjectId() : this.selectedRailwayProjectId());
        if (!credentialId || !providerProjectId) {
          return null;
        }
        const unitPath = part.role === 'website' || part.role === 'server'
          ? this.detectedUnitPaths()[part.role]
          : null;

        return {
          role: part.role,
          providerName: part.providerName,
          credentialId,
          providerProjectId,
          rootDirectory: part.rootDirectory,
          serviceDirectory: part.serviceDirectory,
          buildCommand: part.buildCommand,
          installCommand: part.installCommand,
          startCommand: part.startCommand,
          outputDirectory: part.outputDirectory,
          framework: part.framework,
          dockerfilePath: part.dockerfilePath,
          ...(unitPath !== null ? { detectionUnitPath: unitPath } : {}),
          ...(isWebsite && composePart
            ? {
                composeFileLocation: this.composeFileLocation,
                domainServiceName: 'web',
                // Sent here as well as on the create options: create cannot use it for a compose
                // app (Coolify rejects a domain before the first deploy), so the only way it
                // reaches the post-deploy assignment is by being stored on the target.
                customDomain: this.customDomain.trim() || undefined,
                // Two different directories: where the api's source lives (for config lookups) and
                // where its Docker build actually runs (the build context, where its Dockerfile has
                // to sit). They agree for a project that builds itself, and diverge for a
                // root-context multi-stage build that publishes a nested project — sending only one
                // value lost whichever question the other reader needed answered.
                composeServerDirectory: composePart.serviceDirectory ?? composePart.rootDirectory,
                composeServerRootDirectory: composePart.rootDirectory,
                composeServerFramework: composePart.framework
              }
            : {})
        };
      })
      .filter((part): part is NonNullable<typeof part> => part !== null);

    if (parts.length === 0) {
      return throwError(() => new Error('The place for this app is not ready yet. Go back and choose where it runs.'));
    }

    const dbProfile = this.databaseRequirements();
    const confirmedProcesses = this.confirmedProcesses();
    const requestedDatastores = this.requestedDatastores();
    return this.api.createProjectFromPlan({
      name: this.projectName,
      githubRepoFullName: repo.fullName,
      defaultBranch: branch,
      logoKey: this.selectedLogoKey(),
      includePostgres: dbProfile?.requiresPostgres,
      includeRedis: dbProfile?.requiresRedis,
      parts,
      ...(confirmedProcesses.length > 0 ? { confirmedProcesses } : {}),
      ...(requestedDatastores.length > 0 ? { requestedDatastores } : {})
    });
  }

  private createProjectWithTargets(): Observable<ProjectDetail> {
    const repo = this.selectedRepo();
    const branch = this.selectedBranch();
    if (!repo || !branch) {
      return throwError(() => new Error('Choose a project and a branch first.'));
    }

    const targets: { providerName: string; credentialId: string; providerProjectId: string; config?: string }[] = [];

    if (this.publishWebsite) {
      const vercelProjectId = this.selectedVercelProjectId();
      if (!vercelProjectId || !this.selectedVercelCredentialId) {
        return throwError(() => new Error('The place for this app on Vercel is not ready yet.'));
      }
      targets.push({
        providerName: ProviderName.Vercel,
        credentialId: this.selectedVercelCredentialId,
        providerProjectId: vercelProjectId,
        config: this.buildWebsiteTargetConfig()
      });
    }

    if (this.publishServer) {
      const railwayProjectId = this.selectedRailwayProjectId();
      if (!railwayProjectId || !this.selectedRailwayCredentialId) {
        return throwError(() => new Error('The place for this app on Railway is not ready yet.'));
      }
      targets.push({
        providerName: ProviderName.Railway,
        credentialId: this.selectedRailwayCredentialId,
        providerProjectId: railwayProjectId,
        config: this.buildServerTargetConfig()
      });
    }

    if (this.publishCoolify) {
      const coolifyProjectId = this.selectedCoolifyProjectId();
      if (!coolifyProjectId || !this.selectedCoolifyCredentialId) {
        return throwError(() => new Error('The place for this app in Coolify is not ready yet.'));
      }
      targets.push({
        providerName: ProviderName.Coolify,
        credentialId: this.selectedCoolifyCredentialId,
        providerProjectId: coolifyProjectId,
        config: this.buildCoolifyTargetConfig(
          'server',
          this.coolifyProjects().find(project => project.id === coolifyProjectId)?.gitBranch
        )
      });
    }

    if (this.isCoolifyFullStack()) {
      const websiteProjectId = this.selectedCoolifyWebsiteProjectId();
      const serverProjectId = this.selectedCoolifyServerProjectId();
      if (!websiteProjectId || !serverProjectId || !this.selectedCoolifyCredentialId) {
        return throwError(() => new Error('The place for this app in Coolify is not ready yet.'));
      }
      targets.push({
        providerName: ProviderName.Coolify,
        credentialId: this.selectedCoolifyCredentialId,
        providerProjectId: websiteProjectId,
        config: this.buildWebsiteTargetConfig()
      });
      targets.push({
        providerName: ProviderName.Coolify,
        credentialId: this.selectedCoolifyCredentialId,
        providerProjectId: serverProjectId,
        config: this.buildServerTargetConfig()
      });
    }

    const dbProfile = this.databaseRequirements();
    return this.api.createProject({
      name: this.projectName,
      githubRepoFullName: repo.fullName,
      defaultBranch: branch,
      logoKey: this.selectedLogoKey(),
      includePostgres: dbProfile?.requiresPostgres,
      includeRedis: dbProfile?.requiresRedis,
      targets
    });
  }

  private createVercelProjectRequest(): Observable<{ project: ProviderProject }> {
    const repo = this.selectedRepo();
    if (!repo || !this.selectedVercelCredentialId || !this.newVercelProjectName) {
      return throwError(() => new Error('Connect Vercel first, then try again.'));
    }

    return this.api.createVercelProject(
      this.selectedVercelCredentialId,
      this.newVercelProjectName,
      repo.fullName,
      this.websiteBuildProfile() ?? undefined
    ).pipe(
      map(response => {
        this.selectedVercelProjectId.set(response.project.id);
        return response;
      })
    );
  }

  private createRailwayProjectRequest(): Observable<{ project: ProviderProject }> {
    const repo = this.selectedRepo();
    if (!repo || !this.selectedRailwayCredentialId || !this.newRailwayProjectName) {
      return throwError(() => new Error('Connect Railway first, then try again.'));
    }

    return this.api.createRailwayProject(
      this.selectedRailwayCredentialId,
      this.newRailwayProjectName,
      repo.fullName,
      this.serverBuildProfile() ?? undefined
    ).pipe(
      map(response => {
        this.selectedRailwayProjectId.set(response.project.id);
        return response;
      })
    );
  }

  private createCoolifyProjectRequest(
    role: 'website' | 'server',
    projectName: string
  ): Observable<{ project: ProviderProject }> {
    const repo = this.selectedRepo();
    const branch = this.selectedBranch();
    if (!repo || !branch || !this.selectedCoolifyCredentialId || !projectName) {
      return throwError(() => new Error('Connect Coolify first, then try again.'));
    }
    // Every create path, not only the buttons that show the reason: the plan card's deploy creates too.
    const blocked = this.coolifyCreateBlockedReason();
    if (blocked) {
      return throwError(() => new Error(blocked));
    }

    return this.api.createCoolifyProject(
      this.selectedCoolifyCredentialId,
      projectName,
      repo.fullName,
      branch,
      this.buildCoolifyCreateOptions(repo.private, role)
    ).pipe(
      map(response => {
        this.recordCoolifyDetection(role, response.detection);
        if (role === 'website') {
          this.selectedCoolifyWebsiteProjectId.set(response.project.id);
        } else if (this.isCoolifyFullStack()) {
          this.selectedCoolifyServerProjectId.set(response.project.id);
        } else {
          this.selectedCoolifyProjectId.set(response.project.id);
        }
        return response;
      })
    );
  }

  /**
   * Keeps the unit creation built a role's app from. A creation that could not detect one clears any
   * earlier answer for the role, so the binding falls back to the plan rather than a stale app's unit.
   */
  private recordCoolifyDetection(role: 'website' | 'server', detection: CoolifyCreationDetection | undefined): void {
    const unitPath = detection?.unitPath;
    this.coolifyDetectedUnitPaths.update(current => {
      const next = { ...current };
      if (unitPath === null || unitPath === undefined) {
        delete next[role];
      } else {
        next[role] = unitPath;
      }
      return next;
    });
  }

  private applyPlanParts(parts: DeploymentPlanPart[]): void {
    const websitePart = parts.find(part => part.role === 'website');
    const serverPart = parts.find(part => part.role === 'server');
    const databaseParts = parts.filter(part => part.role === 'database');
    const isCoolifyFullStack = !!websitePart && !!serverPart &&
      websitePart.providerName === ProviderName.Coolify &&
      serverPart.providerName === ProviderName.Coolify;

    this.publishWebsite = false;
    this.publishServer = false;
    this.publishCoolify = false;

    if (isCoolifyFullStack) {
      this.deploymentMode = 'coolify-fullstack';
    } else if (websitePart && serverPart) {
      this.deploymentMode = 'both';
      this.publishWebsite = true;
      this.publishServer = true;
    } else if (websitePart) {
      // A lone website the plan puts on Coolify is one Coolify app, like a lone server. It was sent down
      // the Vercel path, so with no Vercel connection "Yes, deploy it" went nowhere (2026-12-15).
      if (websitePart.providerName === ProviderName.Coolify) {
        this.deploymentMode = 'coolify';
        this.publishCoolify = true;
      } else {
        this.deploymentMode = 'website';
        this.publishWebsite = true;
      }
    } else if (serverPart) {
      if (serverPart.providerName === ProviderName.Coolify) {
        this.deploymentMode = 'coolify';
        this.publishCoolify = true;
      } else {
        this.deploymentMode = 'server';
        this.publishServer = true;
      }
    }

    if (websitePart) {
      this.websiteRootPath = websitePart.rootDirectory ?? '';
      this.websiteFolderSelected = true;
      this.websiteBuildProfile.set({
        rootDirectory: websitePart.rootDirectory ?? '',
        buildCommand: websitePart.buildCommand ?? 'npm run build',
        installCommand: websitePart.installCommand ?? 'npm install',
        outputDirectory: websitePart.outputDirectory ?? 'dist',
        framework: websitePart.framework
      });
    }

    if (serverPart) {
      const serviceDirectory = serverPart.serviceDirectory ?? serverPart.rootDirectory ?? '';
      this.serverRootPath = serviceDirectory;
      this.serverFolderSelected = true;
      this.serverBuildProfile.set({
        rootDirectory: serverPart.rootDirectory ?? serviceDirectory,
        buildCommand: serverPart.buildCommand,
        installCommand: serverPart.installCommand,
        startCommand: serverPart.startCommand,
        framework: serverPart.framework,
        dockerfilePath: serverPart.dockerfilePath,
        serviceDirectory
      });
    }

    if (databaseParts.length > 0) {
      this.databaseRequirements.set({
        requiresPostgres: databaseParts.some(part => part.databaseEngine === 'postgres'),
        requiresRedis: databaseParts.some(part => part.databaseEngine === 'redis'),
        connectionStringKeys: []
      });
    } else if (serverPart) {
      this.detectDatabaseRequirements(this.serverRootPath);
    }
  }

  setDeploymentMode(mode: DeploymentMode): void {
    this.deploymentMode = mode;
    this.publishWebsite = mode === 'website' || mode === 'both';
    this.publishServer = mode === 'server' || mode === 'both';
    this.publishCoolify = mode === 'coolify';
    if (mode !== 'coolify-fullstack') {
      this.selectedCoolifyWebsiteProjectId.set(null);
      this.selectedCoolifyServerProjectId.set(null);
    }
    if (mode !== 'coolify') {
      this.selectedCoolifyProjectId.set(null);
    }
    if (!this.publishWebsite && !this.isCoolifyFullStack()) {
      this.websiteRootPath = '';
      this.websiteFolderSelected = false;
    }
    if (!this.publishServer && !this.isCoolifyFullStack()) {
      this.serverRootPath = '';
      this.serverFolderSelected = false;
    }
    this.suggestDefaultFolders();
  }

  canContinueFromPartsStep(): boolean {
    // Nothing of an unread repository was read, the folders offered here included: a deploy from it
    // would build whatever the guess named (plan item 1.43).
    if (this.planUnread()) {
      return false;
    }
    if (this.deploymentMode === null) {
      return false;
    }
    if (this.publishCoolify) {
      return true;
    }
    if (this.isCoolifyFullStack()) {
      return this.websiteFolderSelected && this.serverFolderSelected;
    }
    if (this.publishWebsite && !this.websiteFolderSelected) {
      return false;
    }
    if (this.publishServer && !this.serverFolderSelected) {
      return false;
    }
    return true;
  }

  partsStepBlockedHint(): string {
    if (this.planUnread()) {
      return 'DeployAt could not read this project, so it cannot publish it yet.';
    }
    if (this.deploymentMode === null) {
      return 'Pick what is in the project to continue.';
    }
    if (this.publishCoolify || this.isCoolifyFullStack()) {
      if (this.isCoolifyFullStack()) {
        if (!this.websiteFolderSelected) {
          return 'Choose the website folder to continue.';
        }
        if (!this.serverFolderSelected) {
          return 'Choose the server folder to continue.';
        }
      }
      return '';
    }
    if (this.publishWebsite && !this.websiteFolderSelected) {
      return 'Choose the website folder to continue.';
    }
    if (this.publishServer && !this.serverFolderSelected) {
      return 'Choose the server folder to continue.';
    }
    return '';
  }

  hostingStepBlockedHint(): string {
    if (this.isCoolifyFullStack()) {
      if (!this.selectedCoolifyWebsiteProjectId()) {
        return this.isSingleOriginComposePlan()
          ? 'Create the app for your website and server to continue.'
          : 'Create or pick the app for your website to continue.';
      }
      if (!this.isSingleOriginComposePlan() && !this.selectedCoolifyServerProjectId()) {
        return 'Create or pick the app for your server to continue.';
      }
      return 'Finish choosing where it runs to continue.';
    }
    if (this.publishWebsite && !this.selectedVercelProjectId()) {
      return 'Create or pick the Vercel app to continue.';
    }
    if (this.publishServer && !this.selectedRailwayProjectId()) {
      return 'Create or pick the Railway app to continue.';
    }
    if (this.publishCoolify && !this.selectedCoolifyProjectId()) {
      return 'Create or pick the app to continue.';
    }
    return 'Finish choosing where it runs to continue.';
  }

  canContinueFromHostingStep(): boolean {
    if (this.isCoolifyFullStack()) {
      // A compose plan is one application for both halves: asking for an API app too left the
      // same app as the only answer, and two targets deploying it (Applyat, 2026-12-10).
      return !!this.selectedCoolifyWebsiteProjectId() &&
        (this.isSingleOriginComposePlan() || !!this.selectedCoolifyServerProjectId()) &&
        !!this.selectedCoolifyCredentialId;
    }
    if (this.publishWebsite && !this.selectedVercelProjectId()) {
      return false;
    }
    if (this.publishServer && !this.selectedRailwayProjectId()) {
      return false;
    }
    if (this.publishCoolify && !this.selectedCoolifyProjectId()) {
      return false;
    }
    return this.publishWebsite || this.publishServer || this.publishCoolify || this.isCoolifyFullStack();
  }

  enterHostingStep(): void {
    this.step.set(4);
    if (this.publishWebsite && !this.isCoolifyFullStack() && this.vercelCredentials().length > 0) {
      this.loadVercelProjects();
    }
    if (this.publishServer && !this.isCoolifyFullStack() && this.railwayCredentials().length > 0) {
      this.loadRailwayProjects();
    }
    if ((this.publishCoolify || this.isCoolifyFullStack()) && this.coolifyCredentials().length > 0) {
      this.loadCoolifyProjects();
      if (this.publishCoolify && this.coolifyHostingMode() === 'create') {
        this.loadCoolifyInfrastructure();
      }
      if (this.isCoolifyFullStack() &&
          (this.coolifyWebsiteHostingMode() === 'create' || this.coolifyServerHostingMode() === 'create')) {
        this.loadCoolifyInfrastructure();
      }
    }
  }

  setCoolifyHostingMode(mode: 'existing' | 'create'): void {
    this.coolifyHostingMode.set(mode);
    this.selectedCoolifyProjectId.set(null);
    if (mode === 'existing') {
      this.loadCoolifyProjects();
    } else {
      this.loadCoolifyInfrastructure();
    }
  }

  setCoolifyWebsiteHostingMode(mode: 'existing' | 'create'): void {
    this.coolifyWebsiteHostingMode.set(mode);
    this.selectedCoolifyWebsiteProjectId.set(null);
    if (mode === 'existing') {
      this.loadCoolifyProjects();
    } else {
      this.loadCoolifyInfrastructure();
    }
  }

  setCoolifyServerHostingMode(mode: 'existing' | 'create'): void {
    this.coolifyServerHostingMode.set(mode);
    this.selectedCoolifyServerProjectId.set(null);
    if (mode === 'existing') {
      this.loadCoolifyProjects();
    } else {
      this.loadCoolifyInfrastructure();
    }
  }

  setVercelHostingMode(mode: 'existing' | 'create'): void {
    this.vercelHostingMode.set(mode);
    this.selectedVercelProjectId.set(null);
    if (mode === 'existing') {
      this.loadVercelProjects();
    }
  }

  setRailwayHostingMode(mode: 'existing' | 'create'): void {
    this.railwayHostingMode.set(mode);
    this.selectedRailwayProjectId.set(null);
    if (mode === 'existing') {
      this.loadRailwayProjects();
    }
  }

  onVercelCredentialChange(): void {
    this.selectedVercelProjectId.set(null);
    if (this.vercelHostingMode() === 'existing') {
      this.loadVercelProjects();
    }
  }

  onRailwayCredentialChange(): void {
    this.selectedRailwayProjectId.set(null);
    if (this.railwayHostingMode() === 'existing') {
      this.loadRailwayProjects();
    }
  }

  onCoolifyCredentialChange(): void {
    this.selectedCoolifyProjectId.set(null);
    this.selectedCoolifyWebsiteProjectId.set(null);
    this.selectedCoolifyServerProjectId.set(null);
    this.selectedCoolifyGithubAppId = '';
    if (this.publishCoolify && this.coolifyHostingMode() === 'existing') {
      this.loadCoolifyProjects();
    } else if (this.isCoolifyFullStack()) {
      if (this.coolifyWebsiteHostingMode() === 'existing' || this.coolifyServerHostingMode() === 'existing') {
        this.loadCoolifyProjects();
      }
      if (this.coolifyWebsiteHostingMode() === 'create' || this.coolifyServerHostingMode() === 'create') {
        this.loadCoolifyInfrastructure();
      }
    } else if (this.coolifyHostingMode() === 'existing') {
      this.loadCoolifyProjects();
    } else {
      this.loadCoolifyInfrastructure();
    }
  }

  detectedDatabaseSummary(): string {
    const profile = this.databaseRequirements();
    if (profile?.isInconclusive) {
      // "Could not look" is not "needs none" (plan item 1.43): the scan read no server here, so its
      // all-false answer says nothing about whether the app needs a database.
      const reason = profile.detection?.reason ?? 'it found no server it could read.';
      return `We couldn't check whether this app needs a database: ${reason}`;
    }
    if (!profile || (!profile.requiresPostgres && !profile.requiresRedis)) {
      return '';
    }

    const parts: string[] = [];
    if (profile.requiresPostgres) {
      parts.push('PostgreSQL');
    }
    if (profile.requiresRedis) {
      parts.push('Redis');
    }

    const host = this.isCoolifyFullStack() || this.publishCoolify ? 'Coolify' : 'Railway';
    return `DeployAt will create ${parts.join(' and ')} on ${host} automatically.`;
  }

  loadVercelProjects(): void {
    if (!this.selectedVercelCredentialId) return;
    this.loadingVercelProjects.set(true);
    this.selectedVercelProjectId.set(null);
    this.api.listProviderProjects(this.selectedVercelCredentialId).subscribe({
      next: (response) => {
        this.vercelProjects.set(response.projects);
        this.loadingVercelProjects.set(false);
      },
      error: (err) => {
        this.loadingVercelProjects.set(false);
        this.error.set(err?.error?.error?.message ?? "We couldn't load your Vercel apps.");
      }
    });
  }

  loadRailwayProjects(): void {
    if (!this.selectedRailwayCredentialId) return;
    this.loadingRailwayProjects.set(true);
    this.selectedRailwayProjectId.set(null);
    this.api.listProviderProjects(this.selectedRailwayCredentialId).subscribe({
      next: (response) => {
        this.railwayProjects.set(response.projects);
        this.loadingRailwayProjects.set(false);
      },
      error: (err) => {
        this.loadingRailwayProjects.set(false);
        this.error.set(err?.error?.error?.message ?? "We couldn't load your Railway apps.");
      }
    });
  }

  loadCoolifyProjects(): void {
    if (!this.selectedCoolifyCredentialId) return;
    this.loadingCoolifyProjects.set(true);
    this.api.listProviderProjects(this.selectedCoolifyCredentialId).subscribe({
      next: (response) => {
        this.coolifyProjects.set(response.projects);
        this.loadingCoolifyProjects.set(false);
      },
      error: (err) => {
        this.loadingCoolifyProjects.set(false);
        this.error.set(err?.error?.error?.message ?? "We couldn't load your Coolify apps.");
      }
    });
  }

  createVercelProject(): void {
    const repo = this.selectedRepo();
    if (!repo || !this.selectedVercelCredentialId || !this.newVercelProjectName) return;

    this.creatingVercelProject.set(true);
    this.error.set(null);
    this.api.createVercelProject(
      this.selectedVercelCredentialId,
      this.newVercelProjectName,
      repo.fullName,
      this.websiteBuildProfile() ?? undefined
    ).subscribe({
      next: (response) => {
        this.selectedVercelProjectId.set(response.project.id);
        this.vercelProjects.update(projects => [...projects, response.project]);
        this.creatingVercelProject.set(false);
      },
      error: (err) => {
        this.creatingVercelProject.set(false);
        this.error.set(err?.error?.error?.message ?? "We couldn't create that app on Vercel.");
      }
    });
  }

  createRailwayProject(): void {
    const repo = this.selectedRepo();
    if (!repo || !this.selectedRailwayCredentialId || !this.newRailwayProjectName) return;

    this.creatingRailwayProject.set(true);
    this.error.set(null);
    this.api.createRailwayProject(
      this.selectedRailwayCredentialId,
      this.newRailwayProjectName,
      repo.fullName,
      this.serverBuildProfile() ?? undefined
    ).subscribe({
      next: (response) => {
        this.selectedRailwayProjectId.set(response.project.id);
        this.railwayProjects.update(projects => [...projects, response.project]);
        this.railwayHostingMode.set('existing');
        this.creatingRailwayProject.set(false);
        this.error.set(null);
      },
      error: (err) => {
        this.creatingRailwayProject.set(false);
        this.error.set(err?.error?.error?.message ?? "We couldn't create that app on Railway.");
        this.loadRailwayProjects();
      }
    });
  }

  createCoolifyProject(): void {
    this.createCoolifyProjectForRole('server', this.newCoolifyProjectName, id => {
      this.selectedCoolifyProjectId.set(id);
    });
  }

  createCoolifyWebsiteProject(): void {
    this.createCoolifyProjectForRole('website', this.newCoolifyWebsiteProjectName, id => {
      this.selectedCoolifyWebsiteProjectId.set(id);
    });
  }

  createCoolifyServerProject(): void {
    this.createCoolifyProjectForRole('server', this.newCoolifyServerProjectName, id => {
      this.selectedCoolifyServerProjectId.set(id);
    });
  }

  private createCoolifyProjectForRole(
    role: 'website' | 'server',
    projectName: string,
    selectProject: (id: string) => void
  ): void {
    const repo = this.selectedRepo();
    const branch = this.selectedBranch();
    if (!repo || !branch || !this.selectedCoolifyCredentialId || !projectName) return;

    this.creatingCoolifyProject.set(true);
    this.error.set(null);
    this.api.createCoolifyProject(
      this.selectedCoolifyCredentialId,
      projectName,
      repo.fullName,
      branch,
      this.buildCoolifyCreateOptions(repo.private, role)
    ).subscribe({
      next: (response) => {
        this.recordCoolifyDetection(role, response.detection);
        selectProject(response.project.id);
        this.coolifyProjects.update(projects => [...projects, response.project]);
        if (role === 'website') {
          this.coolifyWebsiteHostingMode.set('existing');
        } else if (this.isCoolifyFullStack()) {
          this.coolifyServerHostingMode.set('existing');
        } else {
          this.coolifyHostingMode.set('existing');
        }
        this.creatingCoolifyProject.set(false);
        this.error.set(null);
      },
      error: (err) => {
        this.creatingCoolifyProject.set(false);
        this.error.set(err?.error?.error?.message ?? "We couldn't create that app in Coolify.");
        this.loadCoolifyProjects();
      }
    });
  }

  loadCoolifyInfrastructure(): void {
    if (!this.selectedCoolifyCredentialId) return;
    this.loadingCoolifyInfrastructure.set(true);
    this.api.listCoolifyInfrastructure(
      this.selectedCoolifyCredentialId,
      this.selectedRepo()?.fullName
    ).subscribe({
      next: (response) => {
        this.coolifyInfrastructure.set(response);
        if (!this.selectedCoolifyProjectUuid) {
          this.selectedCoolifyProjectUuid = ProjectWizardComponent.NewCoolifyProject;
          this.coolifyProjectToCreate = this.uniqueCoolifyProjectName(response.projects);
        }
        // The API's default (plan item 4.24): the only server, or the one chosen for an earlier app on
        // this connection; never servers[0], which put an app on whichever machine Coolify listed first.
        // With several and none remembered it stays empty, and the wizard asks before Create.
        if (!this.selectedCoolifyServerUuid) {
          this.selectedCoolifyServerUuid = response.defaultServerId
            ?? (response.servers.length === 1 ? response.servers[0].id : '');
        }
        // Remembered, else the only GitHub App whose installation can read this repository, else the only one.
        if (!this.selectedCoolifyGithubAppId) {
          this.selectedCoolifyGithubAppId = response.defaultGithubAppId
            ?? (response.githubApps.length === 1 ? response.githubApps[0].id : '');
        }
        this.loadingCoolifyInfrastructure.set(false);
        this.loadCoolifyEnvironments();
      },
      error: (err) => {
        this.loadingCoolifyInfrastructure.set(false);
        this.coolifyEnvironments.set([]);
        this.error.set(err?.error?.error?.message ?? "We couldn't load the servers in your Coolify.");
      }
    });
  }

  /**
   * The new project's name: the app's, with `-2`, `-3`… when Coolify already has one called that.
   *
   * Taking projects[0] once dropped an app into whichever project Coolify listed first, and taking
   * the one named after the repository put it beside whatever already lived there. A new app gets a
   * project of its own (plan item 4.23). The provider reuses a project by name -- that is how a
   * full-stack plan's two apps share one -- so a taken name would be the same guess again.
   */
  private uniqueCoolifyProjectName(projects: { name: string }[]): string {
    const base = this.sanitizeName(this.projectName || this.repoName() || 'app');
    const taken = new Set(projects.map(project => project.name.trim().toLowerCase()));
    let candidate = base;
    for (let suffix = 2; taken.has(candidate.toLowerCase()); suffix++) {
      candidate = `${base}-${suffix}`;
    }
    return candidate;
  }

  openCoolifyChoices(): void {
    this.coolifyChoicesOpen.set(true);
  }

  /** The Coolify connections the plan card offers as "Where it runs", DeployAt's own servers named as such. */
  planConnections(): { id: string; name: string }[] {
    return this.coolifyCredentials().map(c => ({
      id: c.id,
      name: c.isPlatform ? "DeployAt's servers" : `${c.label} (your Coolify)`
    }));
  }

  /**
   * Switches where the app runs from the plan card. Everything read from the old connection (its
   * projects, servers, GitHub Apps, environments) belonged to it, so all of it is cleared and read again.
   */
  onPlanConnectionChange(credentialId: string): void {
    if (!credentialId || credentialId === this.selectedCoolifyCredentialId) {
      return;
    }
    this.selectedCoolifyCredentialId = credentialId;
    this.selectedCoolifyProjectUuid = '';
    this.coolifyProjectToCreate = '';
    this.selectedCoolifyServerUuid = '';
    this.selectedCoolifyGithubAppId = '';
    this.coolifyInfrastructure.set(null);
    this.onCoolifyCredentialChange();
    this.loadCoolifyInfrastructure();
  }

  /**
   * The chosen Coolify connection is DeployAt's own servers (plan item 6.1): the server is fixed and
   * the Coolify project is named for the user by the API, so there is nothing to choose.
   */
  usesPlatform(): boolean {
    return this.coolifyCredentials().some(c => c.id === this.selectedCoolifyCredentialId && !!c.isPlatform);
  }

  /**
   * DeployAt's servers fetch code through DeployAt's one GitHub App (plan item 6.7). When the API says
   * that app cannot read the repository, the user is told to install it, with the link, before
   * anything is created: Coolify accepted such an app and its first build failed at clone, in a log
   * the user could not act on. When the API could not tell, the same link is offered without blocking.
   */
  platformGithubAppInstall(): { repository: string; url: string | null; blocking: boolean } | null {
    const repository = this.selectedRepo()?.fullName;
    const installed = this.coolifyInfrastructure()?.githubAppInstalled;
    if (!this.usesPlatform() || !repository || installed === true || installed === undefined) {
      return null;
    }
    return {
      repository,
      url: this.coolifyInfrastructure()?.githubAppInstallUrl ?? null,
      blocking: installed === false
    };
  }

  /** Where the app lands, in words, while the choice is closed; null until there is one to name. */
  coolifyProjectSummary(): string | null {
    if (this.usesPlatform()) {
      return "Runs on DeployAt's servers";
    }
    if (this.isNewCoolifyProject()) {
      return `New Coolify project: ${this.coolifyProjectToCreate.trim()}`;
    }
    if (!this.selectedCoolifyProjectUuid) {
      return null;
    }
    const chosen = this.coolifyInfrastructure()?.projects.find(project => project.id === this.selectedCoolifyProjectUuid);
    return `Coolify project: ${chosen?.name ?? this.selectedCoolifyProjectUuid}`;
  }

  /**
   * The compose file the plan deploys. Matches what the generated templates emit; the plain
   * docker-compose.yml is usually a repo's local dev stack, so it is not the default here.
   */
  readonly composeFileLocation = 'docker-compose.coolify.yml';

  /** Domain to attach to the web service. Blank means let the server autogenerate one. */
  customDomain = '';

  // ---- Env collection step (compose plans) -------------------------------------------------
  readonly showEnvStep = signal(false);
  readonly loadingEnvSchema = signal(false);
  readonly envSchema = signal<EnvSchemaVar[]>([]);
  /** True when the scan could not read the repository, as opposed to reading it and finding nothing. */
  readonly envScanInconclusive = signal(false);
  readonly envScanSearchedIn = signal<string[]>([]);
  /** Working values keyed by var name; prefilled from suggestions/defaults, user-editable. */
  envValues: Record<string, string> = {};

  requiredEnvVars(): EnvSchemaVar[] {
    return this.envSchema().filter(v => !v.hasDefault && !this.isFilledByCreatedDatabase(v));
  }

  /**
   * Database settings the deploy writes itself, from the database the plan creates. Asking for them
   * blocked the deploy on a connection string for a database that did not exist yet (Applyat on
   * DeployAt's servers, 2026-12-11); the deploy keys them from the scan's connection-string names.
   */
  databaseFilledEnvVars(): EnvSchemaVar[] {
    return this.envSchema().filter(v => !v.hasDefault && this.isFilledByCreatedDatabase(v));
  }

  private isFilledByCreatedDatabase(variable: EnvSchemaVar): boolean {
    const database = this.databaseRequirements();
    return variable.category === 'database'
      && !!database
      && (database.requiresPostgres || database.requiresRedis);
  }

  optionalEnvVars(): EnvSchemaVar[] {
    return this.envSchema().filter(v => v.hasDefault);
  }

  /** Whether the value still shown is the one DeployAt made up, not one the user typed. */
  madeUpForYou(variable: EnvSchemaVar): boolean {
    return variable.isSecret && !!variable.suggestedValue && this.envValues[variable.name] === variable.suggestedValue;
  }

  offersMadeUpSecrets(): boolean {
    return this.requiredEnvVars().some(variable => variable.isSecret && !variable.suggestedFrom);
  }

  missingRequiredEnv(): string[] {
    return this.requiredEnvVars()
      .filter(v => !(this.envValues[v.name] ?? '').trim())
      .map(v => v.name);
  }

  regenerateSecret(name: string): void {
    const upper = 'ABCDEFGHIJKLMNOPQRSTUVWXYZ';
    const lower = 'abcdefghijklmnopqrstuvwxyz';
    const digits = '0123456789';
    // Passwords need a symbol too — ASP.NET Identity's default policy rejects
    // alphanumeric-only values, and a generated password must boot the app.
    // Symbol set avoids $ # quotes and backslash so .env interpolation can't mangle it.
    const symbols = '!@^*-_+=?.';
    const isPassword = name.toUpperCase().includes('PASSWORD');
    const alphabet = upper + lower + digits + (isPassword ? symbols : '');
    const length = isPassword ? 20 : 48;
    const bytes = new Uint8Array(length + 4);
    crypto.getRandomValues(bytes);
    const chars = Array.from(bytes.slice(0, length), b => alphabet[b % alphabet.length]);
    if (isPassword) {
      // Guarantee one of each class at distinct positions.
      const classes = [upper, lower, digits, symbols];
      const used = new Set<number>();
      classes.forEach((set, c) => {
        let pos = bytes[length + c] % length;
        while (used.has(pos)) {
          pos = (pos + 1) % length;
        }
        used.add(pos);
        chars[pos] = set[bytes[length + c] % set.length];
      });
    }
    this.envValues[name] = chars.join('');
  }

  private loadEnvSchema(then?: (found: EnvSchemaVar[]) => void): void {
    const owner = this.repoOwner();
    const name = this.repoName();
    const branch = this.selectedBranch();
    if (!owner || !name || !branch) {
      return;
    }

    this.loadingEnvSchema.set(true);
    const serverPart = dataOwnerPart(this.activePlanParts());
    this.api.getEnvSchema(owner, name, branch, serverPart?.serviceDirectory ?? serverPart?.rootDirectory ?? undefined)
      .subscribe({
        next: (response) => {
          this.envSchema.set(response.vars);
          // An empty result means one of two things and the step must not treat them alike:
          // "this app declares no configuration" is safe to deploy on, "I could not read the
          // repository" is not.
          this.envScanInconclusive.set(response.inconclusive ?? false);
          this.envScanSearchedIn.set(response.searchedIn ?? []);
          for (const variable of response.vars) {
            if (this.envValues[variable.name]) {
              continue; // don't clobber what the user already typed
            }

            // Smart-fill order: the domain the user chose beats any server suggestion for
            // domain-category vars; otherwise suggestion, then declared default.
            if (variable.category === 'domain' && this.customDomain.trim()) {
              this.envValues[variable.name] = `https://${this.customDomain.trim().replace(/^https?:\/\//, '')}`;
            } else if (variable.suggestedValue) {
              this.envValues[variable.name] = variable.suggestedValue;
            } else if (variable.defaultValue) {
              this.envValues[variable.name] = variable.defaultValue;
            }
          }
          this.loadingEnvSchema.set(false);
          then?.(response.vars);
        },
        error: () => {
          // Detection failing must not block deploying, but it must not look like a clean scan
          // either — that is the difference between "nothing to fill" and "I could not look".
          this.envSchema.set([]);
          this.envScanInconclusive.set(true);
          this.envScanSearchedIn.set([]);
          this.loadingEnvSchema.set(false);
          then?.([]);
        }
      });
  }

  backToPlanFromEnv(): void {
    this.error.set(null);
    this.showEnvStep.set(false);
  }

  // Never blocks: a setting left empty is added later from Settings, and if the app stops for it the
  // deploy says "Needs settings" and names it.
  confirmEnvAndDeploy(): void {
    this.error.set(null);
    this.deployFromPlan();
  }

  isSingleOriginComposePlan(): boolean {
    return this.deploymentPlan()?.planKind === DeploymentPlanKind.CoolifyCompose;
  }

  /** Projects on the Coolify server — the choice of where an app lands. */
  /**
   * Sentinel for "create a Coolify project" in the project pickers. A Coolify project is the
   * folder an application lives in, not the application itself (that is `newCoolifyProjectName`,
   * a legacy name). Until now the first deploy into a new folder was a manual step in Coolify's
   * UI: the picker only ever listed existing ones and the provider refused to guess among several.
   */
  static readonly NewCoolifyProject = '__new__';
  /** Instance alias so templates can bind the sentinel. */
  readonly newCoolifyProjectId = ProjectWizardComponent.NewCoolifyProject;
  coolifyProjectToCreate = '';

  /**
   * True when "create a project" is chosen but no name has been given. Checked before any
   * provider call, so the user sees one sentence instead of a provider error after a round trip.
   */
  needsCoolifyProjectName(): boolean {
    return this.isNewCoolifyProject() && !this.coolifyProjectToCreate.trim();
  }

  isNewCoolifyProject(): boolean {
    return this.selectedCoolifyProjectUuid === ProjectWizardComponent.NewCoolifyProject;
  }

  coolifyDestinations(): { id: string; name: string }[] {
    const projects = this.coolifyInfrastructure()?.projects;
    if (!projects) {
      return [];
    }
    return [...projects, { id: ProjectWizardComponent.NewCoolifyProject, name: 'New Coolify project…' }];
  }

  /** The uuid to deploy into, or nothing when a project is being created by name instead. */
  private coolifyProjectUuidForCreate(): string | undefined {
    return this.isNewCoolifyProject() ? undefined : this.selectedCoolifyProjectUuid || undefined;
  }

  /**
   * Sent on every create of the wizard run, not only the first: the provider reuses a project by
   * name, so the website and the server of a full-stack plan land in the same new project.
   */
  private coolifyProjectNameForCreate(): string | undefined {
    return this.isNewCoolifyProject() ? this.coolifyProjectToCreate.trim() || undefined : undefined;
  }

  private ensureCoolifyDestinations(): void {
    const coolify = this.coolifyCredentials()[0];
    if (!coolify) {
      return;
    }

    if (!this.selectedCoolifyCredentialId) {
      this.selectedCoolifyCredentialId = coolify.id;
    }

    if (this.coolifyDestinations().length === 0) {
      this.loadCoolifyInfrastructure();
    }
  }

  onPlanDestinationChange(projectUuid: string): void {
    this.selectedCoolifyProjectUuid = projectUuid;
    this.onCoolifyProjectUuidChange();
  }

  onCoolifyProjectUuidChange(): void {
    this.selectedCoolifyEnvironmentName = '';
    this.loadCoolifyEnvironments();
  }

  loadCoolifyEnvironments(): void {
    // A project that does not exist yet has no environments to list; the provider creates
    // `production` in it on the first deploy.
    if (!this.selectedCoolifyCredentialId || !this.selectedCoolifyProjectUuid || this.isNewCoolifyProject()) {
      this.coolifyEnvironments.set([]);
      return;
    }

    this.loadingCoolifyEnvironments.set(true);
    this.api.listCoolifyProjectEnvironments(
      this.selectedCoolifyCredentialId,
      this.selectedCoolifyProjectUuid
    ).subscribe({
      next: (response) => {
        this.coolifyEnvironments.set(response.environments);
        if (!this.selectedCoolifyEnvironmentName && response.environments.length > 0) {
          // Prefer `production` over whichever environment Coolify lists first: the provider
          // makes the same choice when nothing is sent, and the two layers disagreeing meant a
          // project with a `staging` listed first deployed there by default.
          const production = response.environments.find(env => env.name.toLowerCase() === 'production');
          this.selectedCoolifyEnvironmentName = (production ?? response.environments[0]).name;
        }
        this.loadingCoolifyEnvironments.set(false);
      },
      error: () => {
        this.coolifyEnvironments.set([]);
        this.loadingCoolifyEnvironments.set(false);
      }
    });
  }

  coolifyCreateBlockedReason(): string | null {
    // With several projects and none named after the repo, nothing is picked on purpose; creating
    // anyway went wherever the select happened to display — a live app's project on Applyat's run.
    if ((this.coolifyInfrastructure()?.projects.length ?? 0) > 1 && !this.selectedCoolifyProjectUuid) {
      return 'Choose the Coolify project this app goes into.';
    }
    // Found 2026-12-10: with two servers the select showed blank, Create stayed enabled, and the API's
    // coolify_server_ambiguous refusal was the first the user heard of the question.
    if ((this.coolifyInfrastructure()?.servers.length ?? 0) > 1 && !this.selectedCoolifyServerUuid) {
      return 'Choose the server this app runs on.';
    }
    const install = this.platformGithubAppInstall();
    if (install?.blocking) {
      return `Install DeployAt's GitHub App on ${install.repository} first, so DeployAt can read your code.`;
    }
    const repo = this.selectedRepo();
    if (repo?.private && !this.selectedCoolifyGithubAppId && !this.usesPlatform()) {
      const apps = this.coolifyInfrastructure()?.githubApps ?? [];
      if (apps.length === 0) {
        return 'Your code is private, and your Coolify has no GitHub App to read it with. Add one in Coolify under Sources, then come back here.';
      }
      return 'Your code is private. Choose the GitHub App that is allowed to read it.';
    }
    return null;
  }

  private isServerRenderedFramework(framework?: string): boolean {
    return rendersOnServer(framework);
  }

  private buildCoolifyCreateOptions(isPrivateRepository: boolean, role: 'website' | 'server' = 'server') {
    const serverProfile = role === 'server' ? this.serverBuildProfile() : null;
    const websiteProfile = role === 'website' ? this.websiteBuildProfile() : null;
    const profile = serverProfile ?? websiteProfile ?? undefined;
    const dockerfilePath = serverProfile?.dockerfilePath;
    const outputDirectory = websiteProfile?.outputDirectory;

    // A single-origin plan is one compose resource, not one app per role. Sending the
    // per-role build settings here produced a Dockerfile app with a base directory instead,
    // which Coolify rejected outright.
    if (this.isSingleOriginComposePlan()) {
      return {
        isPrivateRepository,
        coolifyProjectUuid: this.coolifyProjectUuidForCreate(),
        coolifyProjectName: this.coolifyProjectNameForCreate(),
        coolifyServerUuid: this.selectedCoolifyServerUuid || undefined,
        coolifyEnvironmentName: this.selectedCoolifyEnvironmentName || undefined,
        coolifyGithubAppUuid: this.selectedCoolifyGithubAppId || undefined,
        buildPack: CoolifyBuildPack.DockerCompose,
        composeFileLocation: this.composeFileLocation,
        customDomain: this.customDomain.trim() || undefined,
        // The service that faces the browser; the api service stays on the internal network.
        domainServiceName: 'web',
        framework: profile?.framework
      };
    }

    return {
      isPrivateRepository,
      coolifyProjectUuid: this.coolifyProjectUuidForCreate(),
        coolifyProjectName: this.coolifyProjectNameForCreate(),
      coolifyServerUuid: this.selectedCoolifyServerUuid || undefined,
      coolifyEnvironmentName: this.selectedCoolifyEnvironmentName || undefined,
      coolifyGithubAppUuid: this.selectedCoolifyGithubAppId || undefined,
      // An SSR framework (Next, Nuxt, SvelteKit, Remix) has an output dir (.next, .output,
      // build) but ships a Node server, so it builds with Nixpacks — serving that output as
      // static files renders a blank page. Only a genuinely static bundle uses Static.
      buildPack: dockerfilePath || profile?.framework === 'docker'
        ? CoolifyBuildPack.Dockerfile
        : outputDirectory && !this.isServerRenderedFramework(profile?.framework)
          ? CoolifyBuildPack.Static
          : CoolifyBuildPack.Nixpacks,
      rootDirectory: profile?.rootDirectory,
      outputDirectory,
      buildCommand: profile?.buildCommand,
      installCommand: profile?.installCommand,
      startCommand: serverProfile?.startCommand,
      framework: profile?.framework,
      dockerfilePath,
      serviceDirectory: serverProfile?.serviceDirectory,
      // Without it the API infers the role, and a server with no service folder of its own was bound
      // to the repository's website unit.
      role
    };
  }

  selectedCoolifyProjectName(): string | null {
    const projectId = this.selectedCoolifyProjectId();
    if (!projectId) {
      return null;
    }

    return this.coolifyProjects().find(project => project.id === projectId)?.name ?? projectId;
  }

  selectedCoolifyWebsiteProjectName(): string | null {
    const projectId = this.selectedCoolifyWebsiteProjectId();
    if (!projectId) {
      return null;
    }

    return this.coolifyProjects().find(project => project.id === projectId)?.name ?? projectId;
  }

  selectedCoolifyServerProjectName(): string | null {
    const projectId = this.selectedCoolifyServerProjectId();
    if (!projectId) {
      return null;
    }

    return this.coolifyProjects().find(project => project.id === projectId)?.name ?? projectId;
  }

  private buildCoolifyTargetConfig(
    role: 'website' | 'server',
    gitBranch?: string,
    buildPack?: CoolifyBuildPack
  ): string {
    return JSON.stringify({
      role,
      coolifyGitBranch: gitBranch ?? undefined,
      coolifyBuildPack: buildPack ?? undefined
    });
  }

  addEnvRow(): void {
    this.envRows.push({ key: '', value: '' });
  }

  create(): void {
    const repo = this.selectedRepo();
    const branch = this.selectedBranch();
    if (!repo || !branch) return;

    const targets: { providerName: string; credentialId: string; providerProjectId: string; config?: string }[] = [];

    if (this.publishWebsite) {
      const vercelProjectId = this.selectedVercelProjectId();
      if (!vercelProjectId || !this.selectedVercelCredentialId) return;
      targets.push({
        providerName: ProviderName.Vercel,
        credentialId: this.selectedVercelCredentialId,
        providerProjectId: vercelProjectId,
        config: this.buildWebsiteTargetConfig()
      });
    }

    if (this.publishServer) {
      const railwayProjectId = this.selectedRailwayProjectId();
      if (!railwayProjectId || !this.selectedRailwayCredentialId) return;
      targets.push({
        providerName: ProviderName.Railway,
        credentialId: this.selectedRailwayCredentialId,
        providerProjectId: railwayProjectId,
        config: this.buildServerTargetConfig()
      });
    }

    if (this.publishCoolify) {
      const coolifyProjectId = this.selectedCoolifyProjectId();
      if (!coolifyProjectId || !this.selectedCoolifyCredentialId) return;
      targets.push({
        providerName: ProviderName.Coolify,
        credentialId: this.selectedCoolifyCredentialId,
        providerProjectId: coolifyProjectId,
        config: this.buildCoolifyTargetConfig(
          'server',
          this.coolifyProjects().find(project => project.id === coolifyProjectId)?.gitBranch
        )
      });
    }

    if (this.isCoolifyFullStack()) {
      const websiteProjectId = this.selectedCoolifyWebsiteProjectId();
      const serverProjectId = this.selectedCoolifyServerProjectId();
      if (!websiteProjectId || !serverProjectId || !this.selectedCoolifyCredentialId) return;
      targets.push({
        providerName: ProviderName.Coolify,
        credentialId: this.selectedCoolifyCredentialId,
        providerProjectId: websiteProjectId,
        config: this.buildWebsiteTargetConfig()
      });
      targets.push({
        providerName: ProviderName.Coolify,
        credentialId: this.selectedCoolifyCredentialId,
        providerProjectId: serverProjectId,
        config: this.buildServerTargetConfig()
      });
    }

    const dbProfile = this.databaseRequirements();
    this.saving.set(true);
    this.api.createProject({
      name: this.projectName,
      githubRepoFullName: repo.fullName,
      defaultBranch: branch,
      logoKey: this.selectedLogoKey(),
      includePostgres: dbProfile?.requiresPostgres,
      includeRedis: dbProfile?.requiresRedis,
      targets
    }).subscribe({
      next: (project) => {
        const envRows = this.envRows.filter(r => r.key && r.value);
        const vercelProjectId = this.selectedVercelProjectId();
        if (!this.publishWebsite || envRows.length === 0 || !vercelProjectId) {
          void this.router.navigate(['/projects', project.id]);
          return;
        }

        let completed = 0;
        for (const row of envRows) {
          this.api.upsertProjectEnvVar(this.selectedVercelCredentialId, vercelProjectId, {
            key: row.key,
            value: row.value,
            type: 'encrypted'
          }).subscribe({
            next: () => {
              completed++;
              if (completed === envRows.length) {
                void this.router.navigate(['/projects', project.id]);
              }
            },
            error: () => void this.router.navigate(['/projects', project.id])
          });
        }
      },
      error: (err) => {
        this.error.set(err?.error?.error?.message ?? "We couldn't add that app. Try again in a moment.");
        this.saving.set(false);
      }
    });
  }

  onWebsiteFolderSelected(path: string): void {
    this.websiteRootPath = path;
    this.websiteFolderSelected = true;
    this.detectWebsiteBuildProfile(path);
  }

  private detectWebsiteBuildProfile(path: string): void {
    const owner = this.repoOwner();
    const name = this.repoName();
    const branch = this.selectedBranch();
    if (!owner || !name || !branch) {
      return;
    }

    this.detectingWebsiteProfile.set(true);
    this.api.detectBuildProfile(owner, name, path, branch).subscribe({
      next: (profile) => {
        this.websiteBuildProfile.set(profile);
        this.detectingWebsiteProfile.set(false);
      },
      error: () => {
        this.websiteBuildProfile.set(null);
        this.detectingWebsiteProfile.set(false);
      }
    });
  }

  private buildWebsiteTargetConfig(): string {
    const profile = this.websiteBuildProfile();
    const config: Record<string, string> = {
      rootDirectory: profile?.rootDirectory ?? this.websiteRootPath,
      role: 'website'
    };

    if (profile?.outputDirectory) {
      config['outputDirectory'] = profile.outputDirectory;
    }
    if (profile?.buildCommand) {
      config['buildCommand'] = profile.buildCommand;
    }
    if (profile?.installCommand) {
      config['installCommand'] = profile.installCommand;
    }
    if (profile?.framework) {
      config['framework'] = profile.framework;
    }

    return JSON.stringify(config);
  }

  onServerFolderSelected(path: string): void {
    this.serverRootPath = path;
    this.serverFolderSelected = true;
    this.detectServerBuildProfile(path);
    this.detectDatabaseRequirements(path);
  }

  private detectDatabaseRequirements(path: string): void {
    const owner = this.repoOwner();
    const name = this.repoName();
    const branch = this.selectedBranch();
    if (!owner || !name || !branch) {
      return;
    }

    this.detectingDatabaseRequirements.set(true);
    this.api.detectDatabaseRequirements(owner, name, path, branch).subscribe({
      next: (profile) => {
        this.databaseRequirements.set(profile);
        this.detectingDatabaseRequirements.set(false);
      },
      error: () => {
        this.databaseRequirements.set(null);
        this.detectingDatabaseRequirements.set(false);
      }
    });
  }

  private detectServerBuildProfile(path: string): void {
    const owner = this.repoOwner();
    const name = this.repoName();
    const branch = this.selectedBranch();
    if (!owner || !name || !branch) {
      return;
    }

    this.detectingServerProfile.set(true);
    this.api.detectServerBuildProfile(owner, name, path, branch).subscribe({
      next: (profile) => {
        this.serverBuildProfile.set(profile);
        this.detectingServerProfile.set(false);
      },
      error: () => {
        this.serverBuildProfile.set(null);
        this.detectingServerProfile.set(false);
      }
    });
  }

  private buildServerTargetConfig(): string {
    const profile = this.serverBuildProfile();
    const serviceDirectory = profile?.serviceDirectory ?? this.serverRootPath;
    const config: Record<string, string | boolean> = {
      rootDirectory: profile?.rootDirectory ?? serviceDirectory,
      serviceDirectory,
      role: 'server'
    };

    if (profile?.buildCommand) {
      config['buildCommand'] = profile.buildCommand;
    }
    if (profile?.installCommand) {
      config['installCommand'] = profile.installCommand;
    }
    if (profile?.startCommand) {
      config['startCommand'] = profile.startCommand;
    }
    if (profile?.framework) {
      config['framework'] = profile.framework;
    }
    if (profile?.dockerfilePath) {
      config['dockerfilePath'] = profile.dockerfilePath;
    }

    return JSON.stringify(config);
  }

  private suggestDefaultFolders(): void {
    if (!this.publishWebsite && !this.publishServer && !this.isCoolifyFullStack()) {
      return;
    }

    const owner = this.repoOwner();
    const name = this.repoName();
    const branch = this.selectedBranch();
    if (!owner || !name || !branch) {
      return;
    }

    // What the scan already found is the best suggestion there is; the guesses below are for when it found none.
    const planned = (role: string) => this.deploymentPlan()?.parts.find(part => part.role === role);
    const website = planned('website');
    const server = planned('server');

    if ((this.publishWebsite || this.isCoolifyFullStack()) && website) {
      this.onWebsiteFolderSelected(website.rootDirectory ?? '');
    } else if (this.publishWebsite || this.isCoolifyFullStack()) {
      this.api.listRepoContents(owner, name, '', branch).subscribe({
        next: (response) => {
          const names = new Set(response.directories.map(d => d.name.toLowerCase()));
          if (names.has('client')) {
            this.onWebsiteFolderSelected('client');
          }
        },
        // Only a suggestion: without one the user picks the folder, and the picker reports its own trouble.
        error: () => undefined
      });
    }

    if ((this.publishServer || this.isCoolifyFullStack()) && server) {
      this.onServerFolderSelected(server.serviceDirectory ?? server.rootDirectory ?? '');
    } else if (this.publishServer || this.isCoolifyFullStack()) {
      this.api.detectServerBuildProfile(owner, name, '', branch).subscribe({
        next: (profile) => {
          if (profile.serviceDirectory || profile.rootDirectory) {
            this.onServerFolderSelected(profile.serviceDirectory ?? profile.rootDirectory);
          }
        },
        error: () => undefined
      });
    }
  }
}
