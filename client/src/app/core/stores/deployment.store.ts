import { Injectable, OnDestroy, computed, inject, signal } from '@angular/core';
import { firstValueFrom } from 'rxjs';
import { ApiService } from '../services/api.service';
import { SignalRService } from '../services/signalr.service';
import { DeploymentDetail, DeploymentStatus, RestoreTargetStatus } from '../models/api.models';
import { ActivityLine } from '../../shared/live-log-panel/live-log-panel.component';
import { ProjectsStore } from './projects.store';
import { RESTORE_GO_BACK_MESSAGE, restoreGoesBackByRelease } from '../utils/go-back-warning';
import { ConfirmService } from '../../shared/ui/confirm/confirm.service';

/** How often the page asks for itself while a publish runs, on top of the live updates. */
const ASK_EVERY_MS = 5000;

/** What going back did, in words for the user. */
export interface RestoreOutcome {
  worked: boolean;
  message: string;
}

type Target = DeploymentDetail['targets'][number];

@Injectable({ providedIn: 'root' })
export class DeploymentStore implements OnDestroy {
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
  // (D-C) are finished too, and so is one that was stopped. Left out, their page sat on "In progress" with a
  // spinner for good.
  readonly isComplete = computed(() => {
    const status = this.deployment()?.status;
    return status === DeploymentStatus.Success
      || status === DeploymentStatus.Failed
      || status === DeploymentStatus.Partial
      || status === DeploymentStatus.Cancelled
      || status === DeploymentStatus.Skipped
      || status === DeploymentStatus.WaitingForYou
      || status === DeploymentStatus.NeedsSettings;
  });

  readonly overallStatus = computed(() => this.deployment()?.status ?? 'pending');

  private activeDeploymentId: string | null = null;
  private connected = false;
  private asking?: ReturnType<typeof setInterval>;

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
        if (this.activeDeploymentId !== deploymentId) return;
        this.deployment.set(deployment);
        this.loading.set(false);
        this.askWhileRunning(deploymentId);
      },
      error: (err) => {
        if (this.activeDeploymentId !== deploymentId) return;
        this.error.set(err?.error?.error?.message ?? 'Something went wrong on our side while opening it.');
        this.loading.set(false);
      }
    });

    this.loadLog(deploymentId);

    try {
      await this.signalR.connect({
        onLogLine: (id, providerName, sequence, line, targetId) => {
          if (id !== this.activeDeploymentId) return;
          this.addLines([{ targetId, providerName, sequence, line }]);
          this.connectingLogs.set(false);
        },
        onStatusChanged: (id, providerName, status, targetId) => {
          if (id !== this.activeDeploymentId) return;
          // By id where the API gives one: a website and a server on one Coolify share the provider name.
          this.updateTargets(t => (targetId ? t.id === targetId : t.providerName === providerName), t => ({ ...t, status }));
        },
        onCompleted: (id, finalStatus) => {
          if (id !== this.activeDeploymentId) return;
          this.deployment.update(current => current ? { ...current, status: finalStatus } : current);
          this.finished(id, finalStatus);
          this.askOnce(id);
        },
        onFailureAnalysisReady: (id, targetId, _providerName, analysis) => {
          if (id !== this.activeDeploymentId) return;
          this.updateTargets(t => t.id === targetId, t => ({
            ...t,
            failureAnalysis: {
              category: analysis.category as 'code_build' | 'infrastructure' | 'unknown',
              reason: analysis.reason ?? null,
              summary: analysis.summary,
              errorExcerpt: analysis.errorExcerpt,
              referencedFiles: analysis.referencedFiles,
              canRequestClaudeFix: analysis.canRequestClaudeFix
            }
          }));
        }
      });

      if (this.activeDeploymentId !== deploymentId) return;
      this.connected = true;
      await this.signalR.joinDeployment(deploymentId);
    } catch {
      // No live updates on this network. The page keeps asking instead, so it still moves and still ends.
      this.connected = false;
    }
  }

  async unload(): Promise<void> {
    const leaving = this.activeDeploymentId;
    this.stopAsking();
    this.activeDeploymentId = null;
    this.deployment.set(null);
    this.activity.set([]);
    this.connectingLogs.set(true);
    if (leaving && this.connected) {
      this.connected = false;
      try {
        await this.signalR.leaveDeployment(leaving);
      } catch {
        // Leaving is a courtesy to the server; a dropped connection has already left.
      }
    }
  }

  ngOnDestroy(): void {
    this.stopAsking();
  }

  /** Puts back the last version that worked. Null when the user changed their mind. */
  async restore(): Promise<RestoreOutcome | null> {
    const deploymentId = this.activeDeploymentId;
    if (!deploymentId || this.restoring()) {
      return null;
    }

    // Plan 4.39: on Coolify this is the release rollback, which undoes newer settings and holds pushes;
    // it says so with the same words as Activity before anything changes.
    if (restoreGoesBackByRelease(this.deployment()?.targets)) {
      const confirmed = await this.confirm.ask({
        title: 'Go back to the version before this one?',
        message: RESTORE_GO_BACK_MESSAGE,
        confirmLabel: 'Go back'
      });
      if (!confirmed || this.activeDeploymentId !== deploymentId) {
        return null;
      }
    }

    this.restoring.set(true);
    try {
      const response = await firstValueFrom(this.api.restoreDeployment(deploymentId));
      if (this.activeDeploymentId === deploymentId) {
        this.deployment.update(current => (current ? { ...current, status: response.status } : current));
      }
      const notDone = response.targets.filter(t =>
        t.status === RestoreTargetStatus.Skipped || t.status === RestoreTargetStatus.Failed);
      if (response.targets.length > 0 && notDone.length === response.targets.length) {
        return { worked: false, message: notDone.find(t => t.message)?.message ?? 'We could not go back to the version before this one.' };
      }
      return { worked: true, message: 'Going back to the last version that worked.' };
    } catch (err) {
      // Kept off the page's own error: that one means "this publish could not be opened", and a refused
      // restore used to take the whole page away.
      const message = (err as { error?: { error?: { message?: string } } })?.error?.error?.message;
      return { worked: false, message: message ?? 'We could not go back to the version before this one. Try again.' };
    } finally {
      this.restoring.set(false);
    }
  }

  private updateTargets(matches: (target: Target) => boolean, change: (target: Target) => Target): void {
    this.deployment.update(current =>
      current ? { ...current, targets: current.targets.map(t => (matches(t) ? change(t) : t)) } : current);
  }

  private loadLog(deploymentId: string): void {
    this.api.getDeploymentLogs(deploymentId).subscribe({
      next: (response) => {
        if (this.activeDeploymentId !== deploymentId) return;
        this.addLines(response.logs);
        this.connectingLogs.set(false);
      },
      error: () => this.connectingLogs.set(false)
    });
  }

  /** Adds only lines not already there: the same line can arrive live and again with the whole log. */
  private addLines(lines: ActivityLine[]): void {
    const key = (l: ActivityLine) => `${l.targetId ?? l.providerName}:${l.sequence}:${l.line}`;
    const known = new Set(this.activity().map(key));
    const fresh = lines.filter(l => !known.has(key(l)));
    if (fresh.length > 0) {
      this.activity.update(current => [...current, ...fresh].sort((a, b) => a.sequence - b.sequence));
    }
  }

  // Live updates can be missed (a dropped connection, a network that blocks them, one sent before the page
  // joined), and a page that only listens then waits for an ending it will never hear.
  private askWhileRunning(deploymentId: string): void {
    this.stopAsking();
    if (this.isComplete()) {
      return;
    }
    this.asking = setInterval(() => this.askOnce(deploymentId), ASK_EVERY_MS);
  }

  private askOnce(deploymentId: string): void {
    this.api.getDeployment(deploymentId).subscribe({
      next: (deployment) => {
        if (this.activeDeploymentId !== deploymentId) return;
        this.deployment.set(deployment);
        if (this.isComplete()) {
          this.finished(deploymentId, deployment.status);
          this.loadLog(deploymentId);
        } else if (!this.connected) {
          this.loadLog(deploymentId);
        }
      },
      // Asked again in a few seconds; one missed answer is not worth a message.
      error: () => undefined
    });
  }

  private finished(deploymentId: string, status: string): void {
    this.stopAsking();
    const projectId = this.deployment()?.projectId;
    if (projectId) {
      this.projectsStore.updateProjectDeployment(projectId, deploymentId, status);
    }
  }

  private stopAsking(): void {
    clearInterval(this.asking);
    this.asking = undefined;
  }
}
