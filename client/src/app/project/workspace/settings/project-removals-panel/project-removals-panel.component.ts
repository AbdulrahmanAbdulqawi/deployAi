import { Component, OnInit, computed, inject, signal } from '@angular/core';
import { DatePipe } from '@angular/common';
import { HttpErrorResponse } from '@angular/common/http';
import { ActivatedRoute } from '@angular/router';
import { Observable } from 'rxjs';
import { ApiService } from '../../../../core/services/api.service';
import { RemovalKind, RemovalProposal, RemovalStatus } from '../../../../core/models/api.models';
import { ButtonComponent } from '../../../../shared/ui/button/button.component';
import { SectionComponent } from '../../../../shared/ui/section/section.component';
import { ConfirmService } from '../../../../shared/ui/confirm/confirm.service';
import { ProjectWorkspaceContext } from '../../project-workspace-context.service';

/**
 * What DeployAt proposes to delete from this app, and the user's answer to each (plan 3.21 / 3.25,
 * doc 14 DD-7). DeployAt never deletes something it made without consent: approving here records
 * the consent, and the removal itself happens on the next deploy. Only the key or service name is
 * ever shown, never a value.
 */
@Component({
  selector: 'app-project-removals-panel',
  standalone: true,
  imports: [DatePipe, ButtonComponent, SectionComponent],
  templateUrl: './project-removals-panel.component.html',
  styleUrl: './project-removals-panel.component.scss'
})
export class ProjectRemovalsPanelComponent implements OnInit {
  private readonly api = inject(ApiService);
  private readonly route = inject(ActivatedRoute);
  private readonly confirmService = inject(ConfirmService);
  private readonly context = inject(ProjectWorkspaceContext, { optional: true });

  readonly RemovalStatus = RemovalStatus;

  readonly removals = signal<RemovalProposal[]>([]);
  readonly loading = signal(false);
  readonly loadError = signal<string | null>(null);
  /** The last decision's failure, kept across the reload a 409 triggers so the user sees why. */
  readonly notice = signal<string | null>(null);
  readonly acting = signal<Record<string, boolean>>({});

  readonly waiting = computed(() => this.removals().filter(r => r.status === RemovalStatus.Proposed));
  readonly approved = computed(() => this.removals().filter(r => r.status === RemovalStatus.Approved));
  readonly recent = computed(() =>
    this.removals().filter(r => r.status !== RemovalStatus.Proposed && r.status !== RemovalStatus.Approved)
  );

  /** Nothing proposed and nothing to say: the panel takes no room in Settings. */
  readonly hidden = computed(
    () => !this.loading() && !this.loadError() && !this.notice() && this.removals().length === 0
  );

  projectId = '';

  ngOnInit(): void {
    this.projectId = this.route.snapshot.paramMap.get('id') ?? this.context?.projectId() ?? '';
    this.load();
  }

  load(): void {
    if (!this.projectId) {
      return;
    }
    this.loading.set(true);
    this.loadError.set(null);
    this.api.listRemovals(this.projectId).subscribe({
      next: response => {
        this.removals.set(response.removals ?? []);
        this.loading.set(false);
      },
      error: err => {
        this.loading.set(false);
        // "Could not look" must not read as "nothing to remove": the panel stays, with a retry.
        const detail = this.messageOf(err);
        this.loadError.set(`We could not load what is waiting for you here${detail ? `: ${detail}` : '.'}`);
      }
    });
  }

  kindLabel(removal: RemovalProposal): string {
    switch (removal.kind) {
      case RemovalKind.Application:
        return 'Part';
      case RemovalKind.EnvKey:
        return 'Setting';
      case RemovalKind.Volume:
        return 'Kept files';
      default:
        return removal.kind;
    }
  }

  statusLabel(removal: RemovalProposal): string {
    switch (removal.status) {
      case RemovalStatus.Dismissed:
        return 'You kept it';
      case RemovalStatus.Withdrawn:
        return 'Still in use';
      case RemovalStatus.Applied:
        return 'Deleted';
      case RemovalStatus.Failed:
        return 'We could not delete it';
      default:
        return removal.status;
    }
  }

  /** When the row last changed: applied, else decided, else last proposed. */
  when(removal: RemovalProposal): string {
    return removal.appliedAt ?? removal.decidedAt ?? removal.lastProposedAt;
  }

  isActing(removal: RemovalProposal): boolean {
    return !!this.acting()[removal.id];
  }

  async approve(removal: RemovalProposal): Promise<void> {
    if (this.isActing(removal)) {
      return;
    }
    const what =
      removal.kind === RemovalKind.EnvKey
        ? `the setting ${removal.subject}`
        : removal.kind === RemovalKind.Volume
          ? // A volume holds the app's files, not configuration: say plainly that they go with it.
            `the folder ${removal.subject} and every file in it`
          : `the part ${removal.subject}`;
    const ok = await this.confirmService.ask({
      title: `Delete ${removal.subject}?`,
      message:
        `We delete ${what} the next time you publish. Nobody can get it back after that. ` +
        'Until then nothing changes.',
      confirmLabel: 'Delete it',
      cancelLabel: 'Keep it',
      destructive: true
    });
    if (!ok) {
      return;
    }
    this.decide(removal, this.api.approveRemoval(this.projectId, removal.id));
  }

  dismiss(removal: RemovalProposal): void {
    if (this.isActing(removal)) {
      return;
    }
    this.decide(removal, this.api.dismissRemoval(this.projectId, removal.id));
  }

  private decide(removal: RemovalProposal, request: Observable<RemovalProposal>): void {
    this.notice.set(null);
    this.setActing(removal.id, true);
    request.subscribe({
      next: updated => {
        this.setActing(removal.id, false);
        this.removals.update(rows => rows.map(r => (r.id === updated.id ? updated : r)));
      },
      error: err => {
        this.setActing(removal.id, false);
        this.notice.set(this.messageOf(err) ?? 'We could not save your answer. Try again in a moment.');
        // 409: the removal moved on since this page loaded (withdrawn, applied, already decided).
        // The list on screen is stale, so read it again rather than leave a button that cannot work.
        if (err instanceof HttpErrorResponse && err.status === 409) {
          this.load();
        }
      }
    });
  }

  private setActing(id: string, value: boolean): void {
    this.acting.update(state => ({ ...state, [id]: value }));
  }

  /** A 409 carries `{ error, message }`; DeployAt's other errors carry `{ error: { message } }`. */
  private messageOf(err: unknown): string | null {
    const body = (err as HttpErrorResponse | undefined)?.error;
    if (body && typeof body === 'object') {
      if (typeof body.message === 'string' && body.message) {
        return body.message;
      }
      if (typeof body.error?.message === 'string' && body.error.message) {
        return body.error.message;
      }
    }
    return null;
  }
}
