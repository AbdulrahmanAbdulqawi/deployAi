import { Component, OnInit, inject, signal } from '@angular/core';
import { ActivatedRoute, Router } from '@angular/router';
import { ApiService } from '../../../core/services/api.service';
import { DeploymentStatus, DeploymentSummary, RestoreTargetStatus } from '../../../core/models/api.models';
import { RESTORE_GO_BACK_MESSAGE, restoreGoesBackByRelease } from '../../../core/utils/go-back-warning';
import { ConfirmService } from '../../../shared/ui/confirm/confirm.service';
import { EmptyStateComponent } from '../../../shared/empty-state/empty-state.component';
import { StatusBadgeComponent } from '../../../shared/status-badge/status-badge.component';
import { ButtonComponent } from '../../../shared/ui/button/button.component';
import { IconComponent, IconName, IconStatusClass } from '../../../shared/ui/icon/icon.component';
import { ToastService } from '../../../shared/ui/toast/toast.service';
import { roleLabelForProvider } from '../../../core/utils/target-config';
import { formatDurationSeconds } from '../../../core/utils/duration';
import { ProjectWorkspaceContext } from '../project-workspace-context.service';
import { ReleaseHistoryComponent } from './release-history/release-history.component';

@Component({
  selector: 'app-project-activity',
  standalone: true,
  imports: [EmptyStateComponent, StatusBadgeComponent, ButtonComponent, IconComponent, ReleaseHistoryComponent],
  templateUrl: './project-activity.component.html',
  styleUrl: './project-activity.component.scss'
})
export class ProjectActivityComponent implements OnInit {
  readonly deployments = signal<DeploymentSummary[]>([]);
  readonly searchQuery = signal('');
  readonly loading = signal(true);
  readonly restoringDeploymentId = signal<string | null>(null);

  projectId = '';

  /** Present inside the workspace; refreshed after a rollback so its auto-deploy-held banner appears. */
  private readonly workspace = inject(ProjectWorkspaceContext, { optional: true });
  private readonly confirm = inject(ConfirmService);

  constructor(
    private readonly route: ActivatedRoute,
    private readonly router: Router,
    private readonly api: ApiService,
    private readonly toast: ToastService
  ) {}

  ngOnInit(): void {
    this.projectId = this.route.snapshot.paramMap.get('id') ?? '';
    this.loadDeployments();
  }

  /** A rollback starts a deploy and holds automatic ones: show both. */
  onRolledBack(): void {
    this.loadDeployments();
    const workspace = this.workspace;
    if (workspace && this.projectId) {
      this.api.getProject(this.projectId).subscribe({
        next: (project) => {
          // The user may have moved to another app while this was in flight.
          if (workspace.projectId() === project.id) {
            workspace.project.set(project);
          }
        },
        error: () => undefined
      });
    }
  }

  private loadDeployments(): void {
    this.api.listDeployments(this.projectId).subscribe({
      next: (response) => {
        this.deployments.set(response.deployments);
        this.loading.set(false);
      },
      error: () => this.loading.set(false)
    });
  }

  filteredDeployments(): DeploymentSummary[] {
    const query = this.searchQuery().trim().toLowerCase();
    const items = this.deployments();
    if (!query) {
      return items;
    }
    return items.filter(item =>
      item.branch.toLowerCase().includes(query) ||
      (item.gitCommitMessage?.toLowerCase().includes(query) ?? false) ||
      (item.gitCommitSha?.toLowerCase().includes(query) ?? false)
    );
  }

  groupedDeployments(): { key: string; label: string; items: DeploymentSummary[] }[] {
    const groups = new Map<string, DeploymentSummary[]>();
    for (const item of this.filteredDeployments()) {
      const raw = item.completedAt || item.startedAt;
      const date = raw ? new Date(raw) : new Date();
      const key = `${date.getFullYear()}-${date.getMonth()}-${date.getDate()}`;
      const bucket = groups.get(key);
      if (bucket) {
        bucket.push(item);
      } else {
        groups.set(key, [item]);
      }
    }
    return [...groups.entries()].map(([key, items]) => ({
      key,
      label: this.dayLabel(items[0].completedAt || items[0].startedAt),
      items
    }));
  }

  /**
   * Deploys that published something. A push with nothing to deploy (D-B) is history, not a deploy: it
   * counted towards the total and against the success rate, so every docs commit lowered it.
   */
  deployCount(): number {
    return this.published().length;
  }

  successRate(): number {
    const items = this.published();
    if (items.length === 0) {
      return 0;
    }
    const succeeded = items.filter(item => item.status === DeploymentStatus.Success).length;
    return Math.round((succeeded / items.length) * 100);
  }

  /** A push whose watch paths skipped every service (D-B): a light entry, not a deploy. */
  isNothingToDeploy(item: DeploymentSummary): boolean {
    return item.status === DeploymentStatus.Skipped;
  }

  /** The services of this run that wait on the user (D-C), such as a worker's stage pull request. */
  waitingTargets(item: DeploymentSummary): DeploymentSummary['targets'] {
    return item.targets.filter(t => t.status === DeploymentStatus.WaitingForYou);
  }

  /** Keyed off role; two services on one Coolify instance share a provider name. */
  targetLabel(target: DeploymentSummary['targets'][number]): string {
    switch (target.role?.toLowerCase()) {
      case 'website':
        return 'Your site';
      case 'server':
        return 'Your API';
      case 'worker':
        return 'Your worker';
      default:
        return roleLabelForProvider(target.providerName);
    }
  }

  private published(): DeploymentSummary[] {
    return this.deployments().filter(item => !this.isNothingToDeploy(item));
  }

  lastDeployRelative(): string {
    const items = this.deployments();
    if (items.length === 0) {
      return '—';
    }
    return this.relativeTime(items[0].completedAt || items[0].startedAt);
  }

  onSearch(event: Event): void {
    const value = (event.target as HTMLInputElement).value;
    this.searchQuery.set(value);
  }

  open(deploymentId: string): void {
    void this.router.navigate(['/projects', this.projectId, 'deploy', deploymentId]);
  }

  canRestore(item: DeploymentSummary): boolean {
    return item.status === 'failed' || item.status === 'partial';
  }

  isRestoring(deploymentId: string): boolean {
    return this.restoringDeploymentId() === deploymentId;
  }

  async restoreDeployment(item: DeploymentSummary, event: Event): Promise<void> {
    event.stopPropagation();
    if (this.restoringDeploymentId()) {
      return;
    }

    // Plan 4.39: on Coolify this is the release rollback, which undoes newer settings and holds pushes.
    const goesBack = restoreGoesBackByRelease(item.targets);
    if (goesBack) {
      const confirmed = await this.confirm.ask({
        title: 'Restore the previous version?',
        message: RESTORE_GO_BACK_MESSAGE,
        confirmLabel: 'Restore'
      });
      if (!confirmed) {
        return;
      }
    }

    this.restoringDeploymentId.set(item.id);
    this.api.restoreDeployment(item.id).subscribe({
      next: (response) => {
        this.restoringDeploymentId.set(null);
        this.deployments.update(deployments =>
          deployments.map(deployment =>
            deployment.id === item.id
              ? { ...deployment, status: response.status }
              : deployment
          )
        );
        const wentBack = response.targets?.some(t => t.status === RestoreTargetStatus.GoingBack) ?? false;
        this.toast.success(wentBack ? 'Going back to the previous version.' : 'Previous version restored.');
        if (wentBack) {
          // The rollback wrote a deployment and held pushes: show both, as "Go back to this version" does.
          this.onRolledBack();
        }
      },
      error: (err) => {
        this.restoringDeploymentId.set(null);
        this.toast.error(err?.error?.error?.message ?? 'Could not restore the previous version.');
      }
    });
  }

  providerLabel(providerName: string): string {
    return roleLabelForProvider(providerName);
  }

  formatWhen(value?: string): string {
    if (!value) {
      return 'Just now';
    }
    return new Date(value).toLocaleString();
  }

  relativeTime(value?: string): string {
    if (!value) {
      return 'just now';
    }
    const then = new Date(value).getTime();
    const seconds = Math.round((Date.now() - then) / 1000);
    if (seconds < 45) {
      return 'just now';
    }
    const minutes = Math.round(seconds / 60);
    if (minutes < 60) {
      return `${minutes}m ago`;
    }
    const hours = Math.round(minutes / 60);
    if (hours < 24) {
      return `${hours}h ago`;
    }
    const days = Math.round(hours / 24);
    if (days < 7) {
      return `${days}d ago`;
    }
    const weeks = Math.round(days / 7);
    if (weeks < 5) {
      return `${weeks}w ago`;
    }
    return new Date(value).toLocaleDateString(undefined, { month: 'short', day: 'numeric', year: 'numeric' });
  }

  formatDuration(seconds?: number): string | null {
    if (seconds === undefined || seconds === null) {
      return null;
    }
    return formatDurationSeconds(seconds);
  }

  private dayLabel(value?: string): string {
    const date = value ? new Date(value) : new Date();
    const today = new Date();
    const yesterday = new Date();
    yesterday.setDate(today.getDate() - 1);
    const sameDay = (a: Date, b: Date): boolean =>
      a.getFullYear() === b.getFullYear() && a.getMonth() === b.getMonth() && a.getDate() === b.getDate();
    if (sameDay(date, today)) {
      return 'Today';
    }
    if (sameDay(date, yesterday)) {
      return 'Yesterday';
    }
    return date.toLocaleDateString(undefined, { weekday: 'short', month: 'short', day: 'numeric', year: 'numeric' });
  }

  statusIcon(status: string): IconName {
    switch (status) {
      case 'success':
        return 'check';
      case 'failed':
        return 'x';
      case 'in_progress':
        return 'refresh';
      case DeploymentStatus.WaitingForYou:
      case DeploymentStatus.NeedsSettings:
        return 'clock';
      default:
        return 'info';
    }
  }

  statusIconClass(status: string): IconStatusClass {
    switch (status) {
      case 'success':
        return 'success';
      case 'failed':
        return 'danger';
      case 'in_progress':
        return 'accent';
      case DeploymentStatus.WaitingForYou:
      case DeploymentStatus.NeedsSettings:
        return 'warning';
      default:
        return 'muted';
    }
  }

  statusLabel(status: string): string {
    switch (status) {
      case 'success':
        return 'Success';
      case 'failed':
        return 'Failed';
      case 'in_progress':
        return 'In Progress';
      case 'partial':
        return 'Partial';
      case 'cancelled':
        return 'Cancelled';
      // Plan item 4.30: both fell through to "Pending", a run that never starts.
      case DeploymentStatus.Skipped:
        return 'Nothing to deploy';
      case DeploymentStatus.WaitingForYou:
        return 'Waiting for you';
      case DeploymentStatus.NeedsSettings:
        return 'Needs settings';
      default:
        return 'Pending';
    }
  }
}
