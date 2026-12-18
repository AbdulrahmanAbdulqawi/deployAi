import { Component, OnInit, computed, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { Router } from '@angular/router';
import { ProjectSummary } from '../core/models/api.models';
import { ProjectsStore } from '../core/stores/projects.store';
import { PublishState, publishState } from '../core/utils/publish-state';
import { ProjectCardComponent } from '../shared/project-card/project-card.component';
import { EmptyStateComponent } from '../shared/empty-state/empty-state.component';
import { ButtonComponent } from '../shared/ui/button/button.component';
import { InputComponent } from '../shared/ui/input/input.component';

@Component({
  selector: 'app-dashboard',
  standalone: true,
  imports: [ProjectCardComponent, EmptyStateComponent, ButtonComponent, InputComponent, FormsModule],
  templateUrl: './dashboard.component.html',
  styleUrl: './dashboard.component.scss'
})
export class DashboardComponent implements OnInit {
  readonly search = signal('');

  readonly filteredProjects = computed(() => {
    const query = this.search().trim().toLowerCase();
    // Apps that want something from the person come first; the rest keep their order.
    const projects = [...this.store.projects()].sort((a, b) => Number(needsYou(b)) - Number(needsYou(a)));
    if (!query) {
      return projects;
    }
    return projects.filter((project) => project.name.toLowerCase().includes(query));
  });

  /** How things stand, from each app's last publish. Whether an app still answers is the Health page's question. */
  readonly summary = computed(() => {
    const projects = this.store.projects();
    if (!projects.length) {
      return null;
    }
    const count = (...states: PublishState[]) => projects.filter(p => states.includes(publishState(p.latestDeployment?.status))).length;
    const live = count(PublishState.Live);
    const parts = [
      live ? `${live} live` : '',
      phrase(count(PublishState.Working), 'being published', 'being published'),
      phrase(count(PublishState.Failed, PublishState.NeedsYou), 'needs a look', 'need a look'),
      phrase(count(PublishState.New), 'not published yet', 'not published yet')
    ].filter(Boolean);
    if (live === projects.length && live > 1) {
      return `All ${live} are live.`;
    }
    return parts.length ? `${parts.join(', ')}.` : null;
  });

  readonly noSearchMatches = computed(
    () => this.search().trim().length > 0 && this.filteredProjects().length === 0
  );

  constructor(
    readonly store: ProjectsStore,
    private readonly router: Router
  ) {}

  ngOnInit(): void {
    this.store.load();
  }

  createProject(): void {
    void this.router.navigate(['/projects/new']);
  }

  publish(projectId: string): void {
    this.store.triggerDeploy(projectId);
  }

  openProject(projectId: string): void {
    void this.router.navigate(['/projects', projectId]);
  }

  openDeployment(projectId: string): void {
    const project = this.store.projects().find((item) => item.id === projectId);
    const deploymentId = project?.latestDeployment?.id;
    if (!deploymentId) {
      return;
    }

    void this.router.navigate(['/projects', projectId, 'deploy', deploymentId]);
  }

  retry(): void {
    this.store.load();
  }
}

function needsYou(project: ProjectSummary): boolean {
  return [PublishState.Failed, PublishState.NeedsYou].includes(publishState(project.latestDeployment?.status));
}

function phrase(count: number, one: string, many: string): string {
  return count ? `${count} ${count === 1 ? one : many}` : '';
}
