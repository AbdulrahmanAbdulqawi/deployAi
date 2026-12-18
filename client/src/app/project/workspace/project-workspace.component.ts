import { Component, DestroyRef, OnInit, computed, effect, inject, signal } from '@angular/core';
import { Title } from '@angular/platform-browser';
import { ActivatedRoute, Router, RouterLink, RouterOutlet } from '@angular/router';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { LoadState, ProjectWorkspaceContext } from './project-workspace-context.service';
import { ApiService } from '../../core/services/api.service';
import { ProjectDetail } from '../../core/models/api.models';
import { lastPublishLabel, longDate, publishLabel, publishStory } from '../../core/utils/publish-state';
import { DeploymentStatus } from '../../core/models/api.models';
import { NoticeComponent } from '../../shared/ui/notice/notice.component';
import { ToastService } from '../../shared/ui/toast/toast.service';
import { StatusBadgeComponent } from '../../shared/status-badge/status-badge.component';
import { ButtonComponent } from '../../shared/ui/button/button.component';
import { IconComponent } from '../../shared/ui/icon/icon.component';
import { TabBarComponent, TabBarItem } from '../../shared/ui/tab-bar/tab-bar.component';

const TABS: TabBarItem[] = [
  { label: 'Overview', path: 'overview' },
  { label: 'Activity', path: 'activity' },
  { label: 'Domains', path: 'domains' },
  { label: 'Troubleshoot', path: 'troubleshoot' },
  { label: 'Settings', path: 'settings' }
];

@Component({
  selector: 'app-project-workspace',
  standalone: true,
  imports: [RouterLink, RouterOutlet, NoticeComponent, StatusBadgeComponent, ButtonComponent, IconComponent, TabBarComponent],
  providers: [ProjectWorkspaceContext],
  templateUrl: './project-workspace.component.html',
  styleUrl: './project-workspace.component.scss'
})
export class ProjectWorkspaceComponent implements OnInit {
  readonly tabs = TABS;
  readonly LoadState = LoadState;
  readonly resuming = signal(false);
  private readonly destroyRef = inject(DestroyRef);
  private readonly api = inject(ApiService);
  private readonly toast = inject(ToastService);

  constructor(
    readonly context: ProjectWorkspaceContext,
    private readonly route: ActivatedRoute,
    private readonly router: Router,
    title: Title
  ) {
    effect(() => title.setTitle(`${this.context.project()?.name ?? 'Your app'} · DeployAt`));
  }

  ngOnInit(): void {
    this.route.paramMap.pipe(takeUntilDestroyed(this.destroyRef)).subscribe((params) => {
      const id = params.get('id');
      if (id) {
        this.context.load(id);
      }
    });
  }

  readonly status = computed(() =>
    this.context.publishing() ? DeploymentStatus.InProgress : (this.context.latestDeployment()?.status ?? 'idle')
  );

  /** What happened last, and what that means for people using the app. */
  readonly story = computed(() => {
    const latest = this.context.latestDeployment();
    const story = publishStory(this.context.publishing() ? DeploymentStatus.InProgress : latest?.status, latest?.completedAt);
    return latest?.status === DeploymentStatus.Failed && !this.context.publishing() && this.context.published()
      ? `${story} The version before it was not replaced.`
      : story;
  });

  readonly publishLabel = computed(() => publishLabel(this.context.publishState()));
  /** Null as well while Publish is being started: there is no new publish to look at yet. */
  readonly lastPublishLabel = computed(() =>
    this.context.latestDeployment() && !this.context.publishing() ? lastPublishLabel(this.context.publishState()) : null
  );

  openLastPublish(): void {
    const latest = this.context.latestDeployment();
    if (latest) {
      void this.router.navigate(['/projects', this.context.projectId(), 'deploy', latest.id]);
    }
  }

  publish(): void {
    this.context.publish();
  }

  /** The sentence of the auto-deploy-held banner (plan 4.8); the date is left out when the API sent none. */
  autoDeployHeldMessage(project: ProjectDetail): string {
    const since = project.autoDeployPausedAt ? ` on ${longDate(project.autoDeployPausedAt)}` : '';
    return `New changes are not published by themselves, because you went back to an earlier version${since}.`;
  }

  /**
   * Ends the hold a rollback put on pushes, then re-reads only the project: a full context reload
   * would blank the workspace (and the open tab) just to clear one banner.
   */
  resumeAutoDeploy(): void {
    const projectId = this.context.projectId();
    if (!projectId || this.resuming()) {
      return;
    }
    this.resuming.set(true);
    this.api.resumeAutoDeploy(projectId).subscribe({
      next: () => {
        this.api.getProject(projectId).subscribe({
          next: (project) => {
            if (this.context.projectId() === project.id) {
              this.context.project.set(project);
            }
            this.resuming.set(false);
            this.toast.success('New changes are published by themselves again.');
          },
          error: () => {
            this.resuming.set(false);
            this.toast.error('That worked, but this page could not refresh. Reload it to see the change.');
          }
        });
      },
      error: (err) => {
        this.resuming.set(false);
        this.toast.error(err?.error?.error?.message ?? 'That did not work. Try again in a moment.');
      }
    });
  }
}
