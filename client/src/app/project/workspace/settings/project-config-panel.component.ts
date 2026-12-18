import { Component, OnInit, inject, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { Observable, catchError, forkJoin, map, of } from 'rxjs';
import { ActivatedRoute } from '@angular/router';
import { ApiService } from '../../../core/services/api.service';
import {
  CoolifyBuildPack,
  DeploymentPartRole,
  DeploymentPlanKind,
  DeploymentPlanSource,
  ProjectShapeChange,
  GitHubBranch,
  FrontendBuildProfile,
  ServerBuildProfile,
  ProjectDetail,
  ProjectTarget,
  ProviderName,
  ScanDetection,
  SpecOverrideField,
  SpecOverrideItem
} from '../../../core/models/api.models';
import { parseTargetConfig, providerLabel } from '../../../core/utils/target-config';
import { isCoolifyProvider } from '../../../core/utils/provider-branding';
import { RepoFolderPickerComponent } from '../../../shared/repo-folder-picker/repo-folder-picker.component';
import { ButtonComponent } from '../../../shared/ui/button/button.component';
import { ConfirmService } from '../../../shared/ui/confirm/confirm.service';
import { SectionComponent } from '../../../shared/ui/section/section.component';
import { DetectionEvidenceComponent, EvidenceSubject } from '../../detection-evidence/detection-evidence.component';
import { partName } from '../../../core/utils/part-name';
import { uploadIdOf } from '../../../core/utils/uploaded-project';
import { ProjectWorkspaceContext } from '../project-workspace-context.service';

type TargetConfig = ReturnType<typeof parseTargetConfig> & ProjectTarget;

/** Which target an action applies to: its id, or provider+role where there is no id. */
type TargetIdentity = Pick<TargetConfig, 'id' | 'providerName' | 'role'>;

/** What the last detection of one target's folder said: why it chose, or why it could not. */
interface DetectionNote {
  /** The detected values with the files they were read from; null when detection did not answer. */
  subject: EvidenceSubject | null;
  /** Why detection found no unit in this folder (an `unread` answer); null when it found one. */
  unreadReason: string | null;
}

/**
 * The fields this page can change. Only these are ever sent, and only when they differ from
 * what was loaded: the server merges the update into the stored config, so anything sent is a
 * change and anything left out is kept.
 */
const EditableConfigKeys = [
  'rootDirectory',
  'serviceDirectory',
  'outputDirectory',
  'buildCommand',
  'installCommand',
  'startCommand',
  'framework',
  'dockerfilePath',
  // The unit a re-detect bound. Without it here a folder change re-pointed every directory but left
  // the target bound to the old unit, and the next deploy built what detection found there instead.
  'detectionUnitPath'
] as const;

/**
 * The release settings this page sets as overrides of the target's detected unit (plan item 2.16).
 * Each is one field of one unit, stored apart from the target's config: a UserSet health path is
 * what lets a Nixpacks or user-Dockerfile release wait for the app (plan item 2.7), and it had an
 * API but no screen, so nobody could set it.
 */
type ReleaseOverrideField = SpecOverrideField.ReleaseCommand | SpecOverrideField.HealthPath;

/** One release field to store or remove, and the request that does it. */
interface OverrideChange {
  key: string;
  unitPath: string;
  field: ReleaseOverrideField;
  /** The value stored; empty when the field is removed. */
  value: string;
  request: Observable<unknown>;
}

/** One field's save outcome: null when it was stored, or what the server said instead. */
interface OverrideSaveFailure {
  key: string;
  message: string;
  inline: boolean;
}

@Component({
  selector: 'app-project-config-panel',
  standalone: true,
  imports: [FormsModule, RepoFolderPickerComponent, ButtonComponent, SectionComponent, DetectionEvidenceComponent],
  templateUrl: './project-config-panel.component.html',
  styleUrl: './project-config-panel.component.scss'
})
export class ProjectConfigPanelComponent implements OnInit {
  readonly project = signal<ProjectDetail | null>(null);
  readonly branches = signal<GitHubBranch[]>([]);
  readonly editableTargets = signal<TargetConfig[]>([]);
  readonly pageLoading = signal(true);
  readonly loadError = signal<string | null>(null);
  readonly saving = signal(false);
  readonly message = signal<string | null>(null);
  readonly isError = signal(false);
  /** The target (by {@link targetKey}) whose folder is being detected. */
  readonly detectingTarget = signal<string | null>(null);
  readonly autoDetectingServer = signal(false);
  /** Per target (by {@link targetKey}), what its last detection said. */
  readonly detectionNotes = signal<Record<string, DetectionNote>>({});
  /** Every override the project has stored, read against its default branch. */
  readonly specOverrides = signal<SpecOverrideItem[]>([]);
  /** Per {@link overrideKey}, why the server refused what was typed there. */
  readonly overrideErrors = signal<Record<string, string>>({});
  /**
   * True when the stored overrides could not be read. The fields then start empty, which would
   * otherwise read exactly like an app with no release command or health path, while one may be
   * stored and gating every release (plan item 2.7).
   */
  readonly overridesUnreadable = signal(false);
  /** Per {@link overrideKey}, what the field holds now; bound to its input. */
  overrideDrafts: Record<string, string> = {};
  /**
   * Per {@link overrideKey}, the unit and value the field was filled with. A Re-detect can bind the
   * target to another unit before Save; compared against that unit's stored values, the untouched
   * fields read as edits, and Save deleted choices the user never saw or copied one unit's values
   * onto another. A field is an edit only when it differs from what it was filled with.
   */
  private overrideBaselines: Record<string, { unitPath: string | null; value: string }> = {};

  readonly SpecOverrideField = SpecOverrideField;
  readonly DeploymentPlanKind = DeploymentPlanKind;
  private readonly confirmService = inject(ConfirmService);
  private readonly context = inject(ProjectWorkspaceContext, { optional: true });
  /** The parts (by {@link targetKey}) whose folders are open to choose from. */
  private readonly openFolders = signal<Record<string, boolean>>({});

  /** True while a switch between one app and two apps is being made. */
  readonly shapeChanging = signal(false);
  /** What the last switch changed and what it left for the user; null before one. */
  readonly shapeResult = signal<ProjectShapeChange | null>(null);
  /** Why the last switch was refused; null when it was not. */
  readonly shapeError = signal<string | null>(null);

  private static readonly FrontendDirectoryNames = ['client', 'web', 'frontend', 'app'];

  name = '';
  defaultBranch = '';
  autoDeployEnabled = false;
  /** Plan 5.3: hold a push until its GitHub checks pass. Only pushes wait; a deploy from here never does. */
  waitForChecksBeforeDeploy = false;
  /** Plan 5.4: every pull request gets a preview of its own. Off unless the user turns it on (D-O). */
  previewsEnabled = false;
  private projectId = '';
  private loadedConfigs = new Map<string, TargetConfig>();

  constructor(
    private readonly api: ApiService,
    private readonly route: ActivatedRoute
  ) {}

  ngOnInit(): void {
    this.projectId = this.route.snapshot.paramMap.get('id') ?? '';
    this.load();
  }

  load(): void {
    this.pageLoading.set(true);
    this.loadError.set(null);
    this.loadProject();
  }

  /**
   * Whether the site and the API run as one Coolify compose app or as two Coolify apps, read from the
   * one place the shape is stored (the compose marker on the targets, plan item 4.18); null for any
   * other project, which has no switch (plan item 4.17).
   */
  currentShape(): DeploymentPlanKind | null {
    const parts = this.editableTargets().filter(target =>
      isCoolifyProvider(target.providerName) &&
      (target.role === DeploymentPartRole.Website || target.role === DeploymentPartRole.Server));
    if (parts.length === 1 && parts[0].role === DeploymentPartRole.Website && !!parts[0].composeFileLocation) {
      return DeploymentPlanKind.CoolifyCompose;
    }

    const plain = parts.filter(target => !target.composeFileLocation);
    if (parts.length === 2 && plain.length === 2 &&
        plain.some(target => target.role === DeploymentPartRole.Website) &&
        plain.some(target => target.role === DeploymentPartRole.Server)) {
      return DeploymentPlanKind.CoolifyFullStack;
    }

    return null;
  }

  /**
   * Switches between one compose app and two apps (plan item 4.17, D-M: this page is the only place the
   * shape detection picked can be changed). The server creates the API's application when going to two
   * apps and deletes nothing; what it changed and what is left are shown, and the targets are read again.
   */
  async changeShape(): Promise<void> {
    const current = this.currentShape();
    if (!current || this.shapeChanging()) {
      return;
    }

    const toTwoApps = current === DeploymentPlanKind.CoolifyCompose;
    const next = toTwoApps ? DeploymentPlanKind.CoolifyFullStack : DeploymentPlanKind.CoolifyCompose;
    // The switch creates a Coolify application, or proposes removing one, and then reads the app again,
    // which replaces whatever is typed on this page; both are said before anything is sent.
    // The API's app is named after the site's Coolify app; the page knows only the app's own name,
    // which is what the wizard names the Coolify app after.
    const question = toTwoApps
      ? `We create a second app on your host, ${this.project()?.name ?? 'your app'}-api, for your server. ` +
        'Your website keeps its address and your server gets a new one.'
      : 'Your server runs inside your website\'s app again, at your website\'s address. We ask before deleting the separate server app.';
    const ok = await this.confirmService.ask({
      title: toTwoApps ? 'Run as two apps?' : 'Run as one app?',
      message: this.hasUnsavedChanges()
        ? `${question} Your unsaved changes on this page are lost if you go on, so save them first to keep them.`
        : question,
      confirmLabel: toTwoApps ? 'Run as two apps' : 'Run as one app'
    });
    if (!ok) {
      return;
    }

    this.shapeChanging.set(true);
    this.shapeError.set(null);
    this.shapeResult.set(null);
    this.api.changeProjectShape(this.projectId, next).subscribe({
      next: (result) => {
        this.shapeChanging.set(false);
        this.shapeResult.set(result);
        this.loadProject();
      },
      error: (err) => {
        this.shapeChanging.set(false);
        this.shapeError.set(err?.error?.error?.message ?? 'We could not change how this app runs.');
      }
    });
  }

  /** True when something typed on this page differs from what was loaded or last saved. */
  hasUnsavedChanges(): boolean {
    const project = this.project();
    if (!project) {
      return false;
    }

    if (this.name !== project.name ||
        this.defaultBranch !== project.defaultBranch ||
        this.autoDeployEnabled !== (project.autoDeployEnabled ?? false) ||
        this.waitForChecksBeforeDeploy !== (project.waitForChecksBeforeDeploy ?? false) ||
        this.previewsEnabled !== (project.previewsEnabled ?? false)) {
      return true;
    }

    return this.partsChanged();
  }

  /** True when a folder or a command differs from what is stored; those reach the app when it is published. */
  partsChanged(): boolean {
    // buildTargetConfig sends only what differs from what was loaded, plus the role.
    if (this.editableTargets().some(target =>
      Object.keys(JSON.parse(this.buildTargetConfig(target))).some(key => key !== 'role'))) {
      return true;
    }

    return Object.keys(this.overrideDrafts).some(key =>
      (this.overrideDrafts[key] ?? '').trim() !== (this.overrideBaselines[key]?.value ?? ''));
  }

  /** Puts back what is stored, for someone who changed something by accident. */
  undo(): void {
    this.message.set(null);
    this.overrideErrors.set({});
    this.detectionNotes.set({});
    this.openFolders.set({});
    this.loadProject();
  }

  isFolderOpen(target: TargetIdentity & Pick<TargetConfig, 'rootDirectory' | 'serviceDirectory'>): boolean {
    // Without a folder the part cannot be published, so the choice is already open.
    return this.openFolders()[this.targetKey(target)] ?? !this.hasTargetPath(target as TargetConfig);
  }

  toggleFolder(target: TargetConfig): void {
    const open = !this.isFolderOpen(target);
    this.openFolders.update(state => ({ ...state, [this.targetKey(target)]: open }));
  }

  folderName(target: TargetConfig): string {
    const path = this.targetFolderPath(target);
    if (path === null) {
      return 'not chosen';
    }
    return path === '' || path === '.' || path === '/' ? 'the top folder' : path;
  }

  hasOverrideProblem(target: TargetConfig): boolean {
    return this.releaseOverrideFields(target).some(field => this.overrideKey(target, field) in this.overrideErrors());
  }

  private loadProject(): void {
    this.api.getProject(this.projectId).subscribe({
      next: (project) => {
        this.project.set(project);
        this.name = project.name;
        this.defaultBranch = project.defaultBranch;
        this.autoDeployEnabled = project.autoDeployEnabled ?? false;
        this.waitForChecksBeforeDeploy = project.waitForChecksBeforeDeploy ?? false;
        this.previewsEnabled = project.previewsEnabled ?? false;
        const targets: TargetConfig[] = project.targets
          .filter(target => parseTargetConfig(target.config).role !== 'database')
          .map(target => ({
            ...target,
            ...parseTargetConfig(target.config)
          }));
        this.loadedConfigs = new Map(targets.map(target => [this.targetKey(target), target]));
        this.editableTargets.set(targets);
        for (const target of targets) {
          if (target.providerName === 'vercel' && target.rootDirectory && !target.outputDirectory) {
            this.detectBuildProfile(target.rootDirectory, target, false);
          }
          if (target.providerName === 'railway' && (target.serviceDirectory ?? target.rootDirectory)) {
            this.detectBuildProfile(target.serviceDirectory ?? target.rootDirectory ?? '', target, false);
          }
        }
        this.loadBranches(project.githubRepoFullName);
        this.loadSpecOverrides();
        this.pageLoading.set(false);
      },
      error: (err) => {
        this.loadError.set(err?.error?.error?.message ?? 'Try again in a moment.');
        this.pageLoading.set(false);
      }
    });
  }

  /** Stable identity for a target: its id, or provider+role where there is no id. */
  targetKey(target: TargetIdentity): string {
    return target.id ?? `${target.providerName}|${target.role ?? ''}`;
  }

  isUpload(): boolean {
    return uploadIdOf(this.project()?.githubRepoFullName) !== null;
  }

  repoOwner(): string | null {
    return this.project()?.githubRepoFullName.split('/')[0] ?? null;
  }

  repoName(): string | null {
    return this.project()?.githubRepoFullName.split('/')[1] ?? null;
  }

  /** By role: a website and a server on one Coolify were both called "Coolify app". */
  targetSectionTitle(target: TargetConfig): string {
    return this.isComposeTarget(target) ? 'Website and server' : partName(target.role, target.providerName);
  }

  targetSectionSubtitle(target: TargetConfig): string {
    return `on ${providerLabel(target.providerName)}`;
  }

  hasTargetPath(target: TargetConfig): boolean {
    if (isCoolifyProvider(target.providerName)) {
      return true;
    }

    const path = target.serviceDirectory ?? target.rootDirectory;
    return path !== undefined && path !== null;
  }

  coolifyBranchMismatch(target: TargetConfig): string | null {
    if (!isCoolifyProvider(target.providerName)) {
      return null;
    }

    const coolifyBranch = target.coolifyGitBranch;
    if (coolifyBranch && this.defaultBranch && coolifyBranch !== this.defaultBranch) {
      // Since plan 0.3 every deploy sends Coolify the branch and commit, so a different branch stored
      // there is stale until the next publish, not what gets built.
      return `Coolify still points at the branch "${coolifyBranch}". Your next publish moves it to "${this.defaultBranch}". There is nothing you need to do.`;
    }

    return null;
  }

  targetFolderPath(target: TargetConfig): string | null {
    const path = target.serviceDirectory ?? target.rootDirectory;
    return path !== undefined && path !== null ? path : null;
  }

  buildSummaryRows(): {
    component: string;
    framework?: string;
    buildCommand?: string;
    startCommand?: string;
  }[] {
    return this.editableTargets()
      .filter(target =>
        target.providerName === ProviderName.Vercel ||
        target.providerName === ProviderName.Railway ||
        target.providerName === ProviderName.Coolify)
      .map(target => ({
        component: this.targetSectionTitle(target),
        framework: target.framework,
        buildCommand: target.buildCommand,
        startCommand: target.startCommand
      }))
      .filter(row => row.framework || row.buildCommand || row.startCommand);
  }

  providerLabel = providerLabel;

  hasRailwayTarget(): boolean {
    return this.editableTargets().some(target => target.providerName === 'railway');
  }

  /**
   * Points one target at a new folder. A coolify-fullstack app has a website and a server on the
   * same provider; matching on provider name moved both, and setting serviceDirectory along with
   * the root collapsed a root-context build (root '.', source 'server/Api') into one folder. So
   * only the chosen target changes, and its service directory follows only if it was the root.
   */
  onFolderSelected(target: TargetIdentity, path: string): void {
    const key = this.targetKey(target);
    this.editableTargets.update(targets =>
      targets.map(t => {
        if (this.targetKey(t) !== key) {
          return t;
        }
        const serviceFollowsRoot = t.serviceDirectory !== undefined && t.serviceDirectory === t.rootDirectory;
        return {
          ...t,
          rootDirectory: path,
          serviceDirectory: serviceFollowsRoot ? path : t.serviceDirectory
        };
      })
    );

    this.detectBuildProfile(path, target, false);
  }

  /**
   * Asks detection again about the target's folder. A server is asked where it lives (its service
   * directory), which names its unit exactly; asked at a shared build root it may find several.
   */
  redetectBuildSettings(target: TargetConfig): void {
    const path = target.role === DeploymentPartRole.Server
      ? target.serviceDirectory ?? target.rootDirectory
      : target.rootDirectory;
    this.detectBuildProfile(path ?? '', target, true);
  }

  /**
   * A compose app is one Coolify resource whose services each name their own folder in the compose
   * file; a folder chosen here would describe none of them, so the page shows a note instead.
   */
  isComposeTarget(target: TargetConfig): boolean {
    return !!target.composeFileLocation || target.coolifyBuildPack === CoolifyBuildPack.DockerCompose;
  }

  /** Re-detect is keyed off role; a target saved before roles were recorded cannot be asked. */
  canRedetect(target: TargetIdentity): boolean {
    return target.role === DeploymentPartRole.Website || target.role === DeploymentPartRole.Server;
  }

  isDetecting(target: TargetIdentity): boolean {
    return this.detectingTarget() === this.targetKey(target);
  }

  detectionNote(target: TargetIdentity): DetectionNote | null {
    return this.detectionNotes()[this.targetKey(target)] ?? null;
  }

  autoDetectServerFolder(): void {
    const owner = this.repoOwner();
    const repo = this.repoName();
    if (!owner || !repo || !this.defaultBranch) {
      return;
    }

    this.autoDetectingServer.set(true);
    this.api.detectServerBuildProfile(owner, repo, '', this.defaultBranch).subscribe({
      next: (profile) => {
        const folder = profile.serviceDirectory ?? profile.rootDirectory;
        if (!folder && !profile.framework) {
          this.message.set('We found no server in your code.');
          this.isError.set(true);
          return;
        }

        this.editableTargets.update(targets =>
          targets.map(t =>
            t.providerName === 'railway' ? this.applyServerProfile(t, profile) : t
          )
        );
        this.message.set(
          folder
            ? `We found your server in ${folder}${profile.framework ? ` (${profile.framework})` : ''}.`
            : 'We read the folder again.'
        );
        this.isError.set(false);
      },
      error: (err) => {
        this.message.set(err?.error?.error?.message ?? 'We could not look for your server. Try again in a moment.');
        this.isError.set(true);
      },
      complete: () => {
        this.autoDetectingServer.set(false);
      }
    });
  }

  isMisconfiguredRailwayTarget(target: TargetConfig): boolean {
    if (target.providerName !== 'railway') {
      return false;
    }

    const folder = (target.serviceDirectory ?? target.rootDirectory ?? '').toLowerCase();
    const folderName = folder.split('/').pop() ?? folder;
    const isFrontendFolder = ProjectConfigPanelComponent.FrontendDirectoryNames.includes(folderName);

    if (target.framework === 'node' && isFrontendFolder) {
      return true;
    }

    return target.framework === 'node' &&
      target.buildCommand === 'npm run build' &&
      !target.startCommand;
  }

  /**
   * Detects one target's folder through the endpoint for its role. This chose by provider name —
   * Railway meant server, anything else website — so a Coolify server was asked as a website, and
   * a Coolify target was never asked at all (plan item 1.38). Role is what says which it is: two
   * parts can share one Coolify instance and still be different things.
   */
  private detectBuildProfile(path: string, target: TargetIdentity, showSuccessMessage: boolean): void {
    const owner = this.repoOwner();
    const repo = this.repoName();
    if (!owner || !repo || !this.defaultBranch || !this.canRedetect(target)) {
      return;
    }

    const key = this.targetKey(target);
    const role = target.role;
    const request: Observable<FrontendBuildProfile | ServerBuildProfile> = role === DeploymentPartRole.Server
      ? this.api.detectServerBuildProfile(owner, repo, path, this.defaultBranch)
      : this.api.detectBuildProfile(owner, repo, path, this.defaultBranch);

    this.detectingTarget.set(key);
    request.subscribe({
      next: (profile: FrontendBuildProfile | ServerBuildProfile) => {
        this.editableTargets.update(targets =>
          targets.map(t => {
            if (this.targetKey(t) !== key) {
              return t;
            }
            // An unread answer names no unit and carries no values (plan item 1.43): applying its
            // nulls would blank the folder and commands the target already deploys with.
            if (profile.detection?.source === DeploymentPlanSource.Unread) {
              return t;
            }
            const applied = role === DeploymentPartRole.Server
              ? this.applyServerProfile(t, profile as ServerBuildProfile)
              : this.applyFrontendProfile(t, profile as FrontendBuildProfile);
            return this.bindDetectedUnit(applied, profile.detection);
          })
        );
        this.detectionNotes.update(notes => ({ ...notes, [key]: this.noteFor(role, profile) }));
        if (showSuccessMessage && profile.detection?.source !== DeploymentPlanSource.Unread) {
          this.message.set('We read the folder again.');
          this.isError.set(false);
        }
      },
      error: (err) => {
        this.message.set(err?.error?.error?.message ?? 'We could not read that folder. Try again in a moment.');
        this.isError.set(true);
        this.detectingTarget.set(null);
      },
      complete: () => {
        this.detectingTarget.set(null);
      }
    });
  }

  /**
   * Binds the unit detection answered with. An unread answer leaves the binding as it was: it names
   * no unit, and a re-detect that could not read the repository should not unbind a good one.
   */
  private bindDetectedUnit(target: TargetConfig, detection: ScanDetection | undefined): TargetConfig {
    if (detection?.source !== DeploymentPlanSource.Detection || !detection.unitPath) {
      return target;
    }
    return { ...target, detectionUnitPath: detection.unitPath };
  }

  private noteFor(role: string | undefined, profile: FrontendBuildProfile | ServerBuildProfile): DetectionNote {
    if (profile.detection?.source === DeploymentPlanSource.Unread) {
      return { subject: null, unreadReason: profile.detection.reason ?? 'no reason was given.' };
    }
    return {
      subject: {
        role,
        framework: profile.framework,
        rootDirectory: profile.rootDirectory,
        outputDirectory: 'outputDirectory' in profile ? profile.outputDirectory : null,
        evidence: profile.evidence
      },
      unreadReason: null
    };
  }

  private applyFrontendProfile(
    target: TargetConfig,
    profile: FrontendBuildProfile
  ): TargetConfig {
    return {
      ...target,
      rootDirectory: profile.rootDirectory,
      outputDirectory: profile.outputDirectory,
      buildCommand: profile.buildCommand,
      installCommand: profile.installCommand,
      framework: profile.framework
    };
  }

  private applyServerProfile(
    target: TargetConfig,
    profile: ServerBuildProfile
  ): TargetConfig {
    return {
      ...target,
      rootDirectory: profile.rootDirectory,
      buildCommand: profile.buildCommand ?? undefined,
      installCommand: profile.installCommand ?? undefined,
      startCommand: profile.startCommand ?? undefined,
      framework: profile.framework ?? undefined,
      dockerfilePath: profile.dockerfilePath ?? undefined,
      serviceDirectory: profile.serviceDirectory ?? profile.rootDirectory
    };
  }

  save(): void {
    const project = this.project();
    if (!project) return;

    this.saving.set(true);
    this.message.set(null);

    const savedTargets = this.editableTargets();
    this.api.updateProject(this.projectId, {
      name: this.name,
      defaultBranch: this.defaultBranch,
      autoDeployEnabled: this.autoDeployEnabled,
      waitForChecksBeforeDeploy: this.waitForChecksBeforeDeploy,
      previewsEnabled: this.previewsEnabled,
      targets: savedTargets.map(target => ({
        id: target.id,
        providerName: target.providerName,
        credentialId: target.credentialId,
        providerProjectId: target.providerProjectId,
        config: this.buildTargetConfig(target)
      }))
    }).subscribe({
      next: () => {
        this.loadedConfigs = new Map(savedTargets.map(target => [this.targetKey(target), target]));
        // What was typed is what is stored now. Without this the page kept saying it was unsaved, and the
        // name at the top of the page stayed the old one until it was reloaded.
        const saved = {
          name: this.name,
          defaultBranch: this.defaultBranch,
          autoDeployEnabled: this.autoDeployEnabled,
          waitForChecksBeforeDeploy: this.waitForChecksBeforeDeploy,
          previewsEnabled: this.previewsEnabled
        };
        this.project.update(current => (current ? { ...current, ...saved } : current));
        this.context?.project.update(current => (current ? { ...current, ...saved } : current));
        this.saveOverrides();
      },
      error: (err) => {
        this.message.set(err?.error?.error?.message ?? 'We could not save those changes. Try again in a moment.');
        this.isError.set(true);
        this.saving.set(false);
      }
    });
  }

  /**
   * The unit the stored config binds this target to, or null when it is bound to none. An empty
   * string is the repository root, a real unit, so only a missing value counts as unbound.
   */
  boundUnitPath(target: TargetIdentity): string | null {
    const unitPath = this.loadedConfigs.get(this.targetKey(target))?.detectionUnitPath;
    return typeof unitPath === 'string' ? unitPath : null;
  }

  /** Which release settings a target offers: a website has no release step, only a health check. */
  releaseOverrideFields(target: TargetConfig): ReleaseOverrideField[] {
    if (target.role === DeploymentPartRole.Server) {
      return [SpecOverrideField.ReleaseCommand, SpecOverrideField.HealthPath];
    }
    if (target.role === DeploymentPartRole.Website) {
      return [SpecOverrideField.HealthPath];
    }
    return [];
  }

  overrideKey(target: TargetIdentity, field: ReleaseOverrideField): string {
    return `${this.targetKey(target)}|${field}`;
  }

  overrideLabel(field: ReleaseOverrideField): string {
    return field === SpecOverrideField.ReleaseCommand ? 'Run this before each new version' : 'Page that says it is ready';
  }

  overrideHelp(field: ReleaseOverrideField): string {
    return field === SpecOverrideField.ReleaseCommand
      ? 'A command, often one that updates the database. If it fails, the new version does not start.'
      : 'An address inside your app that answers with 200 when it is ready. Visitors reach the new version only after it answers.';
  }

  overridePlaceholder(field: ReleaseOverrideField): string {
    return field === SpecOverrideField.ReleaseCommand ? 'npx prisma migrate deploy' : '/healthz';
  }

  /** The stored override for this target's unit and field, if there is one. */
  storedOverride(target: TargetIdentity, field: ReleaseOverrideField): SpecOverrideItem | null {
    const unitPath = this.boundUnitPath(target);
    if (unitPath === null) {
      return null;
    }
    return this.specOverrides().find(o => o.unitPath === unitPath && o.field === field) ?? null;
  }

  private loadSpecOverrides(): void {
    this.api.listSpecOverrides(this.projectId).subscribe({
      next: (list) => {
        this.specOverrides.set(list.overrides ?? []);
        this.overridesUnreadable.set(false);
        this.resetOverrideDrafts();
      },
      // Without the list the fields start empty, and an empty field the user leaves alone sends
      // nothing, so a stored choice is never cleared by a failed read; the page says it could not
      // read them rather than letting empty fields pass for "none set". After a save, the list
      // already holds what was just stored (see recordSaved), so the fields keep those values.
      error: () => {
        this.overridesUnreadable.set(true);
        this.resetOverrideDrafts();
      }
    });
  }

  /** Puts what a save just stored or removed into the list, so the page holds it even if the re-read fails. */
  private recordSaved(saved: { unitPath: string; field: ReleaseOverrideField; value: string }[]): void {
    if (saved.length === 0) {
      return;
    }
    this.specOverrides.update(list => {
      let next = list;
      for (const change of saved) {
        const existing = next.find(o => o.unitPath === change.unitPath && o.field === change.field);
        next = next.filter(o => o !== existing);
        if (change.value) {
          next = [...next, {
            unitPath: change.unitPath,
            field: change.field,
            value: change.value,
            setBy: existing?.setBy ?? '',
            setAt: new Date().toISOString(),
            repositoryChangedSinceChosen: false,
            status: existing?.status ?? null,
            evidence: [],
            stillApplies: null,
            notAppliedReason: null,
            detectionUnavailableReason: null
          }];
        }
      }
      return next;
    });
  }

  /** Puts each field back to what is stored, except one the server just refused: that keeps what was typed. */
  private resetOverrideDrafts(): void {
    const errors = this.overrideErrors();
    const drafts: Record<string, string> = {};
    const baselines: Record<string, { unitPath: string | null; value: string }> = {};
    for (const target of this.editableTargets()) {
      for (const field of this.releaseOverrideFields(target)) {
        const key = this.overrideKey(target, field);
        const stored = this.storedOverride(target, field)?.value ?? '';
        drafts[key] = key in errors ? this.overrideDrafts[key] ?? '' : stored;
        baselines[key] = { unitPath: this.boundUnitPath(target), value: stored };
      }
    }
    this.overrideDrafts = drafts;
    this.overrideBaselines = baselines;
  }

  /**
   * One request per release field the user changed, and none for the rest (the rule plan item 0.2
   * set for the folder settings): a new value is stored, an emptied one is removed so the field goes
   * back to what DeployAt detects.
   */
  private overrideChanges(): OverrideChange[] {
    const changes: OverrideChange[] = [];
    const sent = new Set<string>();
    for (const target of this.editableTargets()) {
      const unitPath = this.boundUnitPath(target);
      if (unitPath === null) {
        continue;
      }
      for (const field of this.releaseOverrideFields(target)) {
        const key = this.overrideKey(target, field);
        const value = (this.overrideDrafts[key] ?? '').trim();
        const baseline = this.overrideBaselines[key];
        const rebound = !baseline || baseline.unitPath !== unitPath;
        // A field the user left as it was filled is no edit, whichever unit it was filled for.
        if (value === (baseline?.value ?? '')) {
          continue;
        }
        // Emptied after a re-detect bound another unit: what was emptied was the old unit's value,
        // which says nothing about the new unit's choice, so that choice is left alone.
        if (rebound && !value) {
          continue;
        }
        const before = this.storedOverride(target, field)?.value ?? '';
        // Two targets bound to one unit share its overrides; the first one's field speaks for both.
        if (value === before || sent.has(`${unitPath}|${field}`)) {
          continue;
        }
        sent.add(`${unitPath}|${field}`);
        changes.push({
          key,
          unitPath,
          field,
          value,
          request: value
            ? this.api.setSpecOverride(this.projectId, { unitPath, field, value })
            : this.api.deleteSpecOverride(this.projectId, unitPath, field)
        });
      }
    }
    return changes;
  }

  /** Sends the release-field changes, then says how the whole save went. */
  private saveOverrides(): void {
    const changes = this.overrideChanges();
    if (changes.length === 0) {
      this.finishSave([]);
      // A re-detect may have bound another unit: the fields now show that unit's stored choices.
      this.resetOverrideDrafts();
      return;
    }

    forkJoin(changes.map(change => change.request.pipe(
      map((): OverrideSaveFailure | null => null),
      catchError(err => of<OverrideSaveFailure>({
        key: change.key,
        message: err?.error?.error?.message ?? 'We could not save this setting.',
        inline: err?.error?.error?.code === 'invalid_override'
      }))
    ))).subscribe(outcomes => {
      const failures = outcomes.filter((o): o is OverrideSaveFailure => o !== null);
      this.recordSaved(changes.filter((_, i) => outcomes[i] === null));
      this.finishSave(failures);
      this.loadSpecOverrides();
    });
  }

  private finishSave(failures: OverrideSaveFailure[]): void {
    this.overrideErrors.set(Object.fromEntries(failures.filter(f => f.inline).map(f => [f.key, f.message])));
    this.saving.set(false);
    if (failures.length === 0) {
      this.message.set('Changes saved.');
      this.isError.set(false);
      return;
    }
    const general = failures.find(f => !f.inline);
    this.message.set(general?.message ?? 'Some of it was not saved. See the message under each one.');
    this.isError.set(true);
  }

  private loadBranches(repoFullName: string): void {
    const [owner, repo] = repoFullName.split('/');
    if (!owner || !repo) return;

    this.api.listBranches(owner, repo).subscribe({
      next: (response) => this.branches.set(response.branches),
      error: () => this.branches.set([{ name: this.defaultBranch }])
    });
  }

  /**
   * The update sent for one target: its role (so a target without an id can still be matched)
   * plus each editable field that differs from what was loaded, with null for one now empty.
   * This used to be a config rebuilt from the fields above, which the server stored wholesale,
   * erasing the compose file, custom domain and exposed port of every app saved from here.
   */
  private buildTargetConfig(target: TargetConfig): string {
    const loaded = this.loadedConfigs.get(this.targetKey(target));
    const update: Record<string, string | null> = {};
    if (target.role) {
      update['role'] = target.role;
    }

    for (const key of EditableConfigKeys) {
      const current = target[key] || undefined;
      const before = loaded?.[key] || undefined;
      if (current !== before) {
        update[key] = current ?? null;
      }
    }

    return JSON.stringify(update);
  }
}
