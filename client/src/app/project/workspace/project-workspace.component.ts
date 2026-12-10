import { Component, DestroyRef, OnInit, inject, signal } from '@angular/core';
import { ActivatedRoute, Router, RouterOutlet } from '@angular/router';
import { takeUntilDestroyed } from '@angular/core/rxjs-interop';
import { ProjectWorkspaceContext } from './project-workspace-context.service';
import { ApiService } from '../../core/services/api.service';
import { ProjectDetail } from '../../core/models/api.models';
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
  imports: [RouterOutlet, StatusBadgeComponent, ButtonComponent, IconComponent, TabBarComponent],
  providers: [ProjectWorkspaceContext],
  templateUrl: './project-workspace.component.html',
  styleUrl: './project-workspace.component.scss'
})
export class ProjectWorkspaceComponent implements OnInit {
  readonly tabs = TABS;
  readonly resuming = signal(false);
  private readonly destroyRef = inject(DestroyRef);
  private readonly api = inject(ApiService);
  private readonly toast = inject(ToastService);

  constructor(
    readonly context: ProjectWorkspaceContext,
    private readonly route: ActivatedRoute,
    private readonly router: Router
  ) {}

  ngOnInit(): void {
    this.route.paramMap.pipe(takeUntilDestroyed(this.destroyRef)).subscribe((params) => {
      const id = params.get('id');
      if (id) {
        this.context.load(id);
      }
    });
  }

  goToProjects(): void {
    void this.router.navigate(['/dashboard']);
  }

  publish(): void {
    this.context.publish();
  }

  /** The sentence of the auto-deploy-held banner (plan 4.8); the date is left out when the API sent none. */
  autoDeployHeldMessage(project: ProjectDetail): string {
    const since = project.autoDeployPausedAt
      ? ` on ${new Date(project.autoDeployPausedAt).toLocaleDateString()}`
      : '';
    return `Automatic deploys are held because you went back to an earlier version${since}.`;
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
            this.toast.success('Automatic deploys are back on.');
          },
          error: () => {
            this.resuming.set(false);
            this.toast.error('Automatic deploys were resumed, but this page could not refresh. Reload to see it.');
          }
        });
      },
      error: (err) => {
        this.resuming.set(false);
        this.toast.error(err?.error?.error?.message ?? 'Could not resume automatic deploys.');
      }
    });
  }
}
