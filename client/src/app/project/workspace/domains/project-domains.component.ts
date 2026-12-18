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

  readonly target = computed(() => {
    const targets = this.context.project()?.targets ?? [];
    const id = pickDomainTargetId(targets);
    return targets.find((target) => !!id && target.id === id) ?? null;
  });
}
