import { Component, computed, inject } from '@angular/core';
import { EnvironmentKind, ProjectEnvironment } from '../../../../core/models/api.models';
import { SectionComponent } from '../../../../shared/ui/section/section.component';
import { ProjectWorkspaceContext } from '../../project-workspace-context.service';

const KIND_LABELS: Record<EnvironmentKind, string> = {
  [EnvironmentKind.Production]: 'Production',
  [EnvironmentKind.Staging]: 'Staging',
  [EnvironmentKind.Preview]: 'Preview'
};

/**
 * A project's environments, read-only (plan 5.1): which one the app runs in, and the Coolify environment
 * it maps to (doc 14 DD-11). A pull request's preview (plan 5.8) is listed with its number, its address
 * and when it goes away, or why it was not built. A project the API lists none for gets one on its next
 * deploy, and the panel says so rather than showing an empty list.
 */
@Component({
  selector: 'app-project-environments-panel',
  standalone: true,
  imports: [SectionComponent],
  templateUrl: './project-environments-panel.component.html',
  styleUrl: './project-environments-panel.component.scss'
})
export class ProjectEnvironmentsPanelComponent {
  private readonly context = inject(ProjectWorkspaceContext, { optional: true });

  /** Null until the project loads, so "none yet" is never said about a project not read. */
  readonly environments = computed<ProjectEnvironment[] | null>(() => {
    const project = this.context?.project();
    return project ? project.environments ?? [] : null;
  });

  label(environment: ProjectEnvironment): string {
    if (this.isPreview(environment) && environment.pullRequestNumber != null) {
      return `Preview of pull request ${environment.pullRequestNumber}`;
    }
    return KIND_LABELS[environment.kind] ?? environment.name;
  }

  isPreview(environment: ProjectEnvironment): boolean {
    return environment.kind === EnvironmentKind.Preview;
  }

  /** Plan 5.8: when a preview goes away -- 7 days after its last push, or once its pull request closed. */
  expiry(environment: ProjectEnvironment): string | null {
    if (!environment.expiresAt) return null;
    const date = new Date(environment.expiresAt);
    if (Number.isNaN(date.getTime())) return null;
    return `until ${date.toLocaleDateString(undefined, { year: 'numeric', month: 'short', day: 'numeric' })}`;
  }

  coolify(environment: ProjectEnvironment): string {
    return environment.coolifyEnvironmentName
      ? `The one your visitors use. Your host calls it “${environment.coolifyEnvironmentName}”.`
      : 'The one your visitors use. Your host has not told us its name yet.';
  }
}
