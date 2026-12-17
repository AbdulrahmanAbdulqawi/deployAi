import { Injectable, computed, inject, signal } from '@angular/core';
import { ApiService } from '../services/api.service';
import { SignalRService } from '../services/signalr.service';
import { DeploymentDetail, DeploymentStatus } from '../models/api.models';
import { ActivityLine } from '../../shared/live-log-panel/live-log-panel.component';
import { ProjectsStore } from './projects.store';
import { computeDeploymentProgress } from '../utils/deployment-progress';
import { RESTORE_GO_BACK_MESSAGE, restoreGoesBackByRelease } from '../utils/go-back-warning';
import { ConfirmService } from '../../shared/ui/confirm/confirm.service';

@Injectable({ providedIn: 'root' })
export class DeploymentStore {
  private readonly api = inject(ApiService);
  private readonly signalR = inject(SignalRService);
  private readonly projectsStore = inject(ProjectsStore);
  private readonly confirm = inject(ConfirmService);

  readonly deployment = signal<DeploymentDetail | null>(null);
  readonly activity = signal<ActivityLine[]>([]);
  readonly loading = signal(false);
  readonly connectingLogs = signal(true);
  readonly error = signal<string | null>(null);
  readonly restoring = signal(false);

  readonly canRestore = computed(() => {
    const status = this.deployment()?.status;
    return status === 'failed' || status === 'partial';
  });

  // Plan item 4.30: a push with nothing to deploy (D-B) and a deployment waiting on the user's merge
  // (D-C) are finished too. Left out, their page sat on "In progress" with a spinner for good.
  readonly isComplete = computed(() => {
    const status = this.deployment()?.status;
    return status === DeploymentStatus.Success
      || status === DeploymentStatus.Failed
      || status === DeploymentStatus.Partial
      || status === DeploymentStatus.Skipped
      || status === DeploymentStatus.WaitingForYou
      || status === DeploymentStatus.NeedsSettings;
  });

  readonly overallStatus = computed(() => this.deployment()?.status ?? 'pending');

  readonly deployProgress = computed(() => computeDeploymentProgress(this.deployment()));

  private activeDeploymentId: string | null = null;
  private connected = false;

  async load(deploymentId: string): Promise<void> {
    if (this.activeDeploymentId === deploymentId && this.deployment()) {
      return;
    }

    await this.unload();

    this.activeDeploymentId = deploymentId;
    this.loading.set(true);
    this.connectingLogs.set(true);
    this.error.set(null);

    this.api.getDeployment(deploymentId).subscribe({
      next: (deployment) => {
        this.deployment.set(deployment);
        this.loading.set(false);
      },
      error: (err) => {
        this.error.set(err?.error?.error?.message ?? 'Could not load this publish.');
        this.loading.set(false);
      }
    });

    this.api.getDeploymentLogs(deploymentId).subscribe({
      next: (response) => {
        this.activity.set(response.logs);
        this.connectingLogs.set(false);
      },
      error: () => this.connectingLogs.set(false)
    });

    await this.signalR.connect({
      onLogLine: (id, providerName, sequence, line) => {
        if (id !== deploymentId) return;
        this.activity.update(lines => [...lines, { providerName, sequence, line }]);
        this.connectingLogs.set(false);
      },
      onStatusChanged: (id, providerName, status) => {
        if (id !== deploymentId) return;
        this.deployment.update(current => {
          if (!current) return current;
          return {
            ...current,
            targets: current.targets.map(t =>
              t.providerName === providerName ? { ...t, status } : t
            )
          };
        });
      },
      onCompleted: (id, finalStatus) => {
        if (id !== deploymentId) return;
        this.deployment.update(current => current ? { ...current, status: finalStatus } : current);
        const projectId = this.deployment()?.projectId;
        if (projectId) {
          this.projectsStore.updateProjectDeployment(projectId, deploymentId, finalStatus);
        }
        this.api.getDeployment(deploymentId).subscribe({
          next: (deployment) => this.deployment.set(deployment)
        });
      },
      onFailureAnalysisReady: (id, targetId, providerName, analysis) => {
        if (id !== deploymentId) return;
        this.deployment.update(current => {
          if (!current) return current;
          return {
            ...current,
            targets: current.targets.map(target =>
              target.id === targetId
                ? {
                    ...target,
                    failureAnalysis: {
                      category: analysis.category as 'code_build' | 'infrastructure' | 'unknown',
                      reason: analysis.reason ?? null,
                      summary: analysis.summary,
                      errorExcerpt: analysis.errorExcerpt,
                      referencedFiles: analysis.referencedFiles,
                      canRequestClaudeFix: analysis.canRequestClaudeFix
                    }
                  }
                : target
            )
          };
        });
      }
    });

    this.connected = true;
    await this.signalR.joinDeployment(deploymentId);
  }

  async unload(): Promise<void> {
    if (this.activeDeploymentId && this.connected) {
      await this.signalR.leaveDeployment(this.activeDeploymentId);
    }
    this.activeDeploymentId = null;
    this.deployment.set(null);
    this.activity.set([]);
    this.connectingLogs.set(true);
  }

  async restore(): Promise<void> {
    const deploymentId = this.activeDeploymentId;
    if (!deploymentId || this.restoring()) {
      return;
    }

    // Plan 4.39: on Coolify this is the release rollback, which undoes newer settings and holds pushes;
    // it says so with the same words as Activity before anything changes.
    if (restoreGoesBackByRelease(this.deployment()?.targets)) {
      const confirmed = await this.confirm.ask({
        title: 'Restore the previous version?',
        message: RESTORE_GO_BACK_MESSAGE,
        confirmLabel: 'Restore'
      });
      if (!confirmed || this.activeDeploymentId !== deploymentId) {
        return;
      }
    }

    this.restoring.set(true);
    this.error.set(null);
    this.api.restoreDeployment(deploymentId).subscribe({
      next: (response) => {
        this.restoring.set(false);
        this.deployment.update(current =>
          current ? { ...current, status: response.status } : current
        );
      },
      error: (err) => {
        this.restoring.set(false);
        this.error.set(err?.error?.error?.message ?? 'Could not restore the previous version.');
      }
    });
  }
}
