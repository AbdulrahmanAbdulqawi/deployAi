import { Component, OnInit, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { ActivatedRoute } from '@angular/router';
import { ApiService } from '../../../core/services/api.service';
import { GitHubBranch, FrontendBuildProfile, ServerBuildProfile, ProjectDetail, ProjectTarget, ProviderName } from '../../../core/models/api.models';
import { parseTargetConfig, providerLabel } from '../../../core/utils/target-config';
import { isCoolifyProvider } from '../../../core/utils/provider-branding';
import { RepoFolderPickerComponent } from '../../../shared/repo-folder-picker/repo-folder-picker.component';
import { ButtonComponent } from '../../../shared/ui/button/button.component';
import { IconComponent } from '../../../shared/ui/icon/icon.component';

type TargetConfig = ReturnType<typeof parseTargetConfig> & ProjectTarget;

/** Which target an action applies to: its id, or provider+role where there is no id. */
type TargetIdentity = Pick<TargetConfig, 'id' | 'providerName' | 'role'>;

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
  'dockerfilePath'
] as const;

@Component({
  selector: 'app-project-config-panel',
  standalone: true,
  imports: [FormsModule, RepoFolderPickerComponent, ButtonComponent, IconComponent],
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
  readonly detectingProvider = signal<string | null>(null);
  readonly autoDetectingServer = signal(false);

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

    if (target.providerName === ProviderName.Vercel || target.providerName === ProviderName.Railway) {
      this.detectBuildProfile(path, target, false);
    }
  }

  redetectBuildSettings(target: TargetConfig): void {
    if (target.providerName !== ProviderName.Vercel && target.providerName !== ProviderName.Railway) {
      return;
    }

    this.detectBuildProfile(target.rootDirectory ?? '', target, true);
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

  private detectBuildProfile(path: string, target: TargetIdentity, showSuccessMessage: boolean): void {
    const owner = this.repoOwner();
    const repo = this.repoName();
    if (!owner || !repo || !this.defaultBranch) {
      return;
    }

    const providerName = target.providerName;
    const key = this.targetKey(target);
    this.detectingProvider.set(providerName);
    if (providerName === 'railway') {
      this.api.detectServerBuildProfile(owner, repo, path, this.defaultBranch).subscribe({
        next: (profile) => {
          this.editableTargets.update(targets =>
            targets.map(t =>
              this.targetKey(t) === key ? this.applyServerProfile(t, profile) : t
            )
          );
          if (showSuccessMessage) {
            this.message.set('Build settings updated.');
            this.isError.set(false);
          }
        },
        error: (err) => {
          this.message.set(err?.error?.error?.message ?? 'Could not detect build settings.');
          this.isError.set(true);
        },
        complete: () => {
          this.detectingProvider.set(null);
        }
      });
      return;
    }

    this.api.detectBuildProfile(owner, repo, path, this.defaultBranch).subscribe({
      next: (profile) => {
        this.editableTargets.update(targets =>
          targets.map(t =>
            this.targetKey(t) === key ? this.applyFrontendProfile(t, profile) : t
          )
        );
        if (showSuccessMessage) {
          this.message.set('Build settings updated.');
          this.isError.set(false);
        }
      },
      error: (err) => {
        this.message.set(err?.error?.error?.message ?? 'Could not detect build settings.');
        this.isError.set(true);
      },
      complete: () => {
        this.detectingProvider.set(null);
      }
    });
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
