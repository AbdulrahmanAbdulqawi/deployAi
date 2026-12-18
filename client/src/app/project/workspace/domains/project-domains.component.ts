import { Component, computed, inject } from '@angular/core';
import { ProjectWorkspaceContext } from '../project-workspace-context.service';
import { DomainPanelComponent } from '../../domains/domain-panel.component';
import { SectionComponent } from '../../../shared/ui/section/section.component';
import { pickDomainTargetId } from '../../../core/utils/domain-target';

@Component({
  selector: 'app-project-domains',
  standalone: true,
  imports: [DomainPanelComponent, SectionComponent],
  templateUrl: './project-domains.component.html'
})
export class ProjectDomainsComponent {
  readonly context = inject(ProjectWorkspaceContext);

  readonly deployTargetId = computed(() => {
    const project = this.context.project();
    return project ? pickDomainTargetId(project.targets ?? []) : null;
  });
}
