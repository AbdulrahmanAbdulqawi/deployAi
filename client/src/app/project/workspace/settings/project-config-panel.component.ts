import { Component, OnInit, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { Observable } from 'rxjs';
import { ActivatedRoute } from '@angular/router';
import { ApiService } from '../../../core/services/api.service';
import {
  CoolifyBuildPack,
  DeploymentPartRole,
  DeploymentPlanSource,
  GitHubBranch,
  FrontendBuildProfile,
  ServerBuildProfile,
  ProjectDetail,
  ProjectTarget,
  ProviderName,
  ScanDetection
} from '../../../core/models/api.models';
import { parseTargetConfig, providerLabel } from '../../../core/utils/target-config';
import { isCoolifyProvider } from '../../../core/utils/provider-branding';
import { RepoFolderPickerComponent } from '../../../shared/repo-folder-picker/repo-folder-picker.component';
import { ButtonComponent } from '../../../shared/ui/button/button.component';
import { IconComponent } from '../../../shared/ui/icon/icon.component';
import { DetectionEvidenceComponent, EvidenceSubject } from '../../detection-evidence/detection-evidence.component';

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

@Component({
  selector: 'app-project-config-panel',
  standalone: true,
  imports: [FormsModule, RepoFolderPickerComponent, ButtonComponent, IconComponent, DetectionEvidenceComponent],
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

  private static readonly FrontendDirectoryNames = ['client', 'web', 'frontend', 'app'];

  name = '';
  defaultBranch = '';
  autoDeployEnabled = false;
  private projectId = '';
  private loadedConfigs = new Map<string, TargetConfig>();

  constructor(
    private readonly api: ApiService,
    private readonly route: ActivatedRoute
  ) {}

  ngOnInit(): void {
    this.projectId = this.route.snapshot.paramMap.get('id') ?? '';
    this.pageLoading.set(true);
    this.loadError.set(null);

    this.api.getProject(this.projectId).subscribe({
      next: (project) => {
        this.project.set(project);
        this.name = project.name;
        this.defaultBranch = project.defaultBranch;
        this.autoDeployEnabled = project.autoDeployEnabled ?? false;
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
        this.pageLoading.set(false);
      },
      error: (err) => {
        this.loadError.set(err?.error?.error?.message ?? 'Could not load that app.');
        this.pageLoading.set(false);
      }
    });
  }

  /** Stable identity for a target: its id, or provider+role where there is no id. */
  targetKey(target: TargetIdentity): string {
    return target.id ?? `${target.providerName}|${target.role ?? ''}`;
  }

  repoOwner(): string | null {
    return this.project()?.githubRepoFullName.split('/')[0] ?? null;
  }

  repoName(): string | null {
    return this.project()?.githubRepoFullName.split('/')[1] ?? null;
  }

  targetLabel(target: TargetConfig): string {
    if (target.role === 'website') return 'Website folder';
    if (target.role === 'server') return 'Server folder';
    return 'Folder';
  }

  targetSectionTitle(target: TargetConfig): string {
    if (target.providerName === ProviderName.Vercel) return 'Website';
    if (target.providerName === ProviderName.Railway) return 'API';
    if (target.providerName === ProviderName.Coolify) return 'Coolify app';
    return this.targetLabel(target);
  }

  targetSectionSubtitle(target: TargetConfig): string {
    if (target.providerName === ProviderName.Vercel) return 'Vercel Deployment';
    if (target.providerName === ProviderName.Railway) return 'Railway Infrastructure';
    if (target.providerName === ProviderName.Coolify) return 'Self-hosted on Coolify';
    return providerLabel(target.providerName);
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
      return `Coolify rebuilds from "${coolifyBranch}". This app publishes from "${this.defaultBranch}".`;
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
          this.message.set('No server folder found in this repo.');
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
            ? `Detected server folder: ${folder}${profile.framework ? ` (${profile.framework})` : ''}.`
            : 'Build settings updated.'
        );
        this.isError.set(false);
      },
      error: (err) => {
        this.message.set(err?.error?.error?.message ?? 'Could not detect server folder.');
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
          this.message.set('Build settings updated.');
          this.isError.set(false);
        }
      },
      error: (err) => {
        this.message.set(err?.error?.error?.message ?? 'Could not detect build settings.');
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
        this.saving.set(false);
        this.message.set('Changes saved.');
        this.isError.set(false);
      },
      error: (err) => {
        this.message.set(err?.error?.error?.message ?? 'Could not save those changes.');
        this.isError.set(true);
        this.saving.set(false);
      }
    });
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
