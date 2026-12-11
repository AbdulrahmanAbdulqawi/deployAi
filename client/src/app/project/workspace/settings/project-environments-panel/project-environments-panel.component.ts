import { Component, computed, inject } from '@angular/core';
import { EnvironmentKind, ProjectEnvironment } from '../../../../core/models/api.models';
import { ProjectWorkspaceContext } from '../../project-workspace-context.service';

const KIND_LABELS: Record<EnvironmentKind, string> = {
  [EnvironmentKind.Production]: 'Production',
  [EnvironmentKind.Staging]: 'Staging',
  [EnvironmentKind.Preview]: 'Preview'
};

/**
 * A project's environments, read-only (plan 5.1): which one the app runs in, and the Coolify environment
 * it maps to (doc 14 DD-11). Production only until previews arrive. A project the API lists none for
 * gets one on its next deploy, and the panel says so rather than showing an empty list.
 */
@Component({
  selector: 'app-project-environments-panel',
  standalone: true,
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
    return KIND_LABELS[environment.kind] ?? environment.name;
  }

  coolify(environment: ProjectEnvironment): string {
    return environment.coolifyEnvironmentName
      ? `Coolify environment “${environment.coolifyEnvironmentName}”`
      : 'Coolify environment not recorded yet; the next deploy records it';
  }
}
