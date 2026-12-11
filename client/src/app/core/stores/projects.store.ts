import { Injectable, computed, inject, signal } from '@angular/core';
import { ApiService } from '../services/api.service';
import { BranchCheck, BranchDivergenceKind, PublishResult, PublishStatus, ProjectSummary } from '../models/api.models';
import { ToastService } from '../../shared/ui/toast/toast.service';
import { ConfirmService } from '../../shared/ui/confirm/confirm.service';
import { Router } from '@angular/router';
import { firstValueFrom } from 'rxjs';

const CACHE_KEY = 'deployai_projects_cache';

@Injectable({ providedIn: 'root' })
export class ProjectsStore {
  private readonly api = inject(ApiService);
  private readonly toast = inject(ToastService);
  private readonly router = inject(Router);
  private readonly confirm = inject(ConfirmService);

  readonly projects = signal<ProjectSummary[]>(this.readCache());
  readonly loading = signal(false);
  readonly error = signal<string | null>(null);
  readonly deployingProjectId = signal<string | null>(null);

  readonly isEmpty = computed(() => !this.loading() && this.projects().length === 0);
  readonly hasProjects = computed(() => this.projects().length > 0);

  load(options?: { background?: boolean }): void {
    const background = options?.background ?? false;
    if (!background) {
      this.loading.set(this.projects().length === 0);
    }
    this.error.set(null);

    this.api.getProjects().subscribe({
      next: (response) => {
        this.projects.set(response.projects);
        this.writeCache(response.projects);
        this.loading.set(false);
      },
      error: (err) => {
        this.error.set(err?.error?.error?.message ?? 'Something went wrong loading your apps.');
        this.loading.set(false);
      }
    });
  }

  refresh(): void {
    this.load({ background: true });
  }

  updateProjectDeployment(projectId: string, deploymentId: string, status: string): void {
    this.projects.update(list =>
      list.map(project =>
        project.id === projectId
          ? {
              ...project,
              latestDeployment: {
                id: deploymentId,
                status,
                completedAt: status === 'success' || status === 'failed' ? new Date().toISOString() : undefined
              }
            }
          : project
      )
    );
    this.writeCache(this.projects());
  }

  /**
   * Publish in one step (plan item 4.21). When DeployAt has files to add first, the user is asked once,
   * with the files named; DeployAt then opens its setup pull request, merges it and deploys. Only what
   * DeployAt cannot write itself stops here, as a plain message.
   */
  async triggerDeploy(projectId: string): Promise<void> {
    this.deployingProjectId.set(projectId);
    this.markPublishing(projectId);

    try {
      const result = await this.publishWithApproval(projectId);
      this.deployingProjectId.set(null);
      if (result === null) {
        this.refresh();
        return;
      }

      if (result.status === PublishStatus.Started && result.deploymentId) {
        this.updateProjectDeployment(projectId, result.deploymentId, 'pending');
        void this.router.navigate(['/projects', projectId, 'deploy', result.deploymentId]);
        return;
      }

      this.toast.error(result.message ?? 'Publishing did not start. Try again.');
      this.refresh();
    } catch (err) {
      this.deployingProjectId.set(null);
      const error = err as { error?: { error?: { message?: string } } };
      this.toast.error(error?.error?.error?.message ?? 'Publishing did not start. Try again.');
      this.refresh();
    }
  }

  /**
   * Publishes, asking the user's one approval when DeployAt has files to add. Null when the user declined.
   * Shared by Publish and the wizard's first deploy so both ask the same single question.
   */
  async publishWithApproval(projectId: string): Promise<PublishResult | null> {
    if (!(await this.confirmBranch(projectId))) {
      return null;
    }

    const result = await firstValueFrom(this.api.publish(projectId, false));
    if (result.status !== PublishStatus.NeedsApproval) {
      return result;
    }

    const approved = await this.confirm.ask({
      title: 'DeployAt will add a few files',
      message:
        'To publish, DeployAt adds these files to your repository in a pull request and merges it for you: '
        + result.filesToAdd.join(', ') + '.',
      confirmLabel: 'Add files and publish'
    });
    return approved ? firstValueFrom(this.api.publish(projectId, true)) : null;
  }

  /**
   * Plan item 5.2, standing rule "detect divergence before deploying": before anything is deployed, the user
   * reads how far the branch is from the default branch (or that it is behind what is live, or that DeployAt
   * could not compare) and chooses to go ahead. A warning, never a block. If the check itself cannot be asked,
   * publishing goes on: the deploy log still opens with the comparison.
   */
  private async confirmBranch(projectId: string): Promise<boolean> {
    let check: BranchCheck;
    try {
      check = await firstValueFrom(this.api.checkPublishBranch(projectId));
    } catch {
      return true;
    }

    if (!check?.warning) {
      return true;
    }

    return this.confirm.ask({
      title: check.kind === BranchDivergenceKind.CouldNotCompare
        ? 'DeployAt could not check this branch'
        : check.kind === BranchDivergenceKind.BehindLive
          ? 'This would publish an older version'
          : 'This is not your default branch',
      message: check.warning,
      confirmLabel: 'Publish anyway'
    });
  }

  private markPublishing(projectId: string): void {
    this.projects.update(list =>
      list.map(project =>
        project.id === projectId
          ? {
              ...project,
              latestDeployment: {
                id: project.latestDeployment?.id ?? 'pending',
                status: 'in_progress'
              }
            }
          : project
      )
    );
  }

  private readCache(): ProjectSummary[] {
    try {
      const raw = sessionStorage.getItem(CACHE_KEY);
      return raw ? (JSON.parse(raw) as ProjectSummary[]) : [];
    } catch {
      return [];
    }
  }

  private writeCache(projects: ProjectSummary[]): void {
    sessionStorage.setItem(CACHE_KEY, JSON.stringify(projects));
  }
}
