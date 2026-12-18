import { Component, computed, inject, signal } from '@angular/core';
import { Router } from '@angular/router';
import { ApiService } from '../../../../core/services/api.service';
import { uploadIdOf } from '../../../../core/utils/uploaded-project';
import { providerLabel } from '../../../../core/utils/target-config';
import { ButtonComponent } from '../../../../shared/ui/button/button.component';
import { ConfirmService } from '../../../../shared/ui/confirm/confirm.service';
import { SectionComponent } from '../../../../shared/ui/section/section.component';
import { ProjectWorkspaceContext } from '../../project-workspace-context.service';

/**
 * Deleting an app. The server deletes its parts, its databases and their stored files on the host, yet this
 * said it "unlinks its connected services" -- so somebody could lose every order they ever took believing
 * the database would stay.
 */
@Component({
  selector: 'app-project-delete-panel',
  standalone: true,
  imports: [ButtonComponent, SectionComponent],
  templateUrl: './project-delete-panel.component.html',
  styleUrl: './project-delete-panel.component.scss'
})
export class ProjectDeletePanelComponent {
  private readonly api = inject(ApiService);
  private readonly router = inject(Router);
  private readonly confirm = inject(ConfirmService);
  private readonly context = inject(ProjectWorkspaceContext);

  readonly deleting = signal(false);
  /** Beside the button: what is left standing after a half-finished delete is too much for a toast. */
  readonly problem = signal<string | null>(null);

  /** What stays behind, so nobody has to wonder about their code. */
  readonly codeStays = computed(() =>
    uploadIdOf(this.context.project()?.githubRepoFullName) !== null
      ? 'Keep your own copy of the code, because ours is deleted too.'
      : 'Your code on GitHub stays.'
  );

  async remove(): Promise<void> {
    const project = this.context.project();
    if (!project || this.deleting()) {
      return;
    }
    const hosts = [...new Set(project.targets.map((target) => providerLabel(target.providerName)))];
    const where = hosts.length > 0 ? ` from ${hosts.join(' and ')}` : '';
    const sure = await this.confirm.ask({
      title: `Delete ${project.name}?`,
      message:
        `This takes your app offline and deletes it${where}, with its databases and everything stored in them. ` +
        `Nobody can get that back. ${this.codeStays()}`,
      confirmLabel: 'Delete everything',
      cancelLabel: 'Keep my app',
      destructive: true
    });
    if (!sure) {
      return;
    }

    this.problem.set(null);
    this.deleting.set(true);
    this.api.deleteProject(project.id).subscribe({
      next: () => void this.router.navigate(['/dashboard']),
      error: (err) => {
        this.problem.set(err?.error?.error?.message ?? 'We could not delete this app. Try again in a moment.');
        this.deleting.set(false);
      }
    });
  }
}
