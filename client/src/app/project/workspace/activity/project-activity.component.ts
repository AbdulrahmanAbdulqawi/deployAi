import { Component, OnInit, inject, signal } from '@angular/core';
import { ActivatedRoute, Router } from '@angular/router';
import { ApiService } from '../../../core/services/api.service';
import { DeploymentStatus, DeploymentSummary } from '../../../core/models/api.models';
import { EmptyStateComponent } from '../../../shared/empty-state/empty-state.component';
import { StatusBadgeComponent } from '../../../shared/status-badge/status-badge.component';
import { ButtonComponent } from '../../../shared/ui/button/button.component';
import { IconComponent } from '../../../shared/ui/icon/icon.component';
import { SectionComponent } from '../../../shared/ui/section/section.component';
import { changeTitle } from '../../../core/utils/change-title';
import { partName } from '../../../core/utils/part-name';
import { publishWord, timeAgo } from '../../../core/utils/publish-state';
import { formatDurationSeconds } from '../../../core/utils/duration';
import { ProjectWorkspaceContext } from '../project-workspace-context.service';
import { ReleaseHistoryComponent } from './release-history/release-history.component';

@Component({
  selector: 'app-project-activity',
  standalone: true,
  imports: [EmptyStateComponent, StatusBadgeComponent, ButtonComponent, IconComponent, SectionComponent, ReleaseHistoryComponent],
  templateUrl: './project-activity.component.html',
  styleUrl: './project-activity.component.scss'
})
export class ProjectActivityComponent implements OnInit {
  readonly deployments = signal<DeploymentSummary[]>([]);
  readonly searchQuery = signal('');
  readonly loading = signal(true);
  /** The list could not be read, which is not the same as having no publishes. */
  readonly loadFailed = signal(false);
  /** The list comes a page at a time; it used to stop at the first page without saying so. */
  readonly hasOlder = signal(false);
  readonly loadingOlder = signal(false);
  readonly olderFailed = signal(false);
  private page = 1;

  projectId = '';

  /** Present inside the workspace; refreshed after a rollback so its auto-deploy-held banner appears. */
  private readonly workspace = inject(ProjectWorkspaceContext, { optional: true });

  constructor(
    private readonly route: ActivatedRoute,
    private readonly router: Router,
    private readonly api: ApiService
  ) {}

  ngOnInit(): void {
    this.projectId = this.route.snapshot.paramMap.get('id') ?? '';
    this.loadDeployments();
  }

  /** Going back is a publish of its own, and holds automatic ones: refresh the app and go and watch it. */
  onRolledBack(deploymentId: string): void {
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
    this.open(deploymentId);
  }

  loadDeployments(): void {
    this.api.listDeployments(this.projectId).subscribe({
      next: (response) => {
        this.page = 1;
        this.deployments.set(response.deployments);
        this.hasOlder.set(response.hasMore);
        this.loadFailed.set(false);
        this.loading.set(false);
      },
      error: () => {
        this.loadFailed.set(true);
        this.loading.set(false);
      }
    });
  }

  loadOlder(): void {
    if (this.loadingOlder()) {
      return;
    }
    this.loadingOlder.set(true);
    this.olderFailed.set(false);
    this.api.listDeployments(this.projectId, this.page + 1).subscribe({
      next: (response) => {
        this.page += 1;
        // A publish started meanwhile pushes one from the last page onto this one.
        const known = new Set(this.deployments().map(d => d.id));
        this.deployments.update(list => [...list, ...response.deployments.filter(d => !known.has(d.id))]);
        this.hasOlder.set(response.hasMore);
        this.loadingOlder.set(false);
      },
      error: () => {
        this.olderFailed.set(true);
        this.loadingOlder.set(false);
      }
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
   * "3 of the last 4 went live", over publishes that ended one way or the other. A push with nothing to
   * publish is history, not a try: it lowered the rate, as did one still running.
   */
  record(): string | null {
    const ended = this.deployments().filter(item =>
      [DeploymentStatus.Success, DeploymentStatus.Failed, DeploymentStatus.Partial].includes(item.status as DeploymentStatus));
    if (ended.length < 2) {
      return null;
    }
    const live = ended.filter(item => item.status === DeploymentStatus.Success).length;
    return live === ended.length ? `The last ${live} all went live.` : `${live} of the last ${ended.length} went live.`;
  }

  title(item: DeploymentSummary): string {
    return changeTitle(item.gitCommitMessage) ?? `Published from ${item.branch}`;
  }

  /** A push whose watch paths skipped every service (D-B): a light entry, not a deploy. */
  isNothingToDeploy(item: DeploymentSummary): boolean {
    return item.status === DeploymentStatus.Skipped;
  }

  /** The services of this run that wait on the user (D-C), such as a worker's stage pull request. */
  waitingTargets(item: DeploymentSummary): DeploymentSummary['targets'] {
    return item.targets.filter(t => t.status === DeploymentStatus.WaitingForYou);
  }

  targetLabel(target: DeploymentSummary['targets'][number]): string {
    return partName(target.role, target.providerName);
  }

  onSearch(event: Event): void {
    const value = (event.target as HTMLInputElement).value;
    this.searchQuery.set(value);
  }

  open(deploymentId: string): void {
    void this.router.navigate(['/projects', this.projectId, 'deploy', deploymentId]);
  }

  formatWhen(value?: string): string {
    if (!value) {
      return 'Just now';
    }
    return new Date(value).toLocaleString();
  }

  relativeTime(value?: string): string {
    return timeAgo(value) ?? 'just now';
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

  statusLabel(status: string): string {
    return publishWord(status) ?? 'Not known';
  }
}
