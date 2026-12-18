import { Component, OnInit, computed, inject, signal } from '@angular/core';
import { DatePipe } from '@angular/common';
import { Subscription } from 'rxjs';
import { ActivatedRoute } from '@angular/router';
import { ApiService } from '../../../../core/services/api.service';
import {
  AppService,
  AppServiceOrigin,
  CronRun,
  CronRunsResult,
  CronRunsState,
  ServiceKind
} from '../../../../core/models/api.models';
import { parseTargetConfig } from '../../../../core/utils/target-config';
import { cronInWords } from '../../../../core/utils/cron-words';
import { ButtonComponent } from '../../../../shared/ui/button/button.component';
import { SectionComponent } from '../../../../shared/ui/section/section.component';
import { ConfirmService } from '../../../../shared/ui/confirm/confirm.service';
import { ToastService } from '../../../../shared/ui/toast/toast.service';
import { ProjectWorkspaceContext } from '../../project-workspace-context.service';

/**
 * The app's services as DeployAt models them (plan 3.17): every server and website, and the workers
 * and cron jobs the repository declares. A Procfile line is not consent to start a process on
 * someone's server, so a declared service runs only once confirmed here.
 */
@Component({
  selector: 'app-project-app-services-panel',
  standalone: true,
  imports: [DatePipe, ButtonComponent, SectionComponent],
  templateUrl: './project-app-services-panel.component.html',
  styleUrl: './project-app-services-panel.component.scss'
})
export class ProjectAppServicesPanelComponent implements OnInit {
  private readonly api = inject(ApiService);
  private readonly route = inject(ActivatedRoute);
  private readonly confirmService = inject(ConfirmService);
  private readonly toast = inject(ToastService);
  private readonly context = inject(ProjectWorkspaceContext, { optional: true });

  readonly ServiceKind = ServiceKind;
  readonly CronRunsState = CronRunsState;
  readonly cronInWords = cronInWords;

  readonly services = signal<AppService[]>([]);
  readonly loading = signal(false);
  readonly loadError = signal<string | null>(null);
  readonly acting = signal<Record<string, boolean>>({});
  readonly runsOpen = signal<Record<string, boolean>>({});
  readonly runs = signal<Record<string, CronRunsResult>>({});
  readonly runsLoading = signal<Record<string, boolean>>({});
  readonly runsError = signal<Record<string, string>>({});
  /** One in-flight runs request per service: a newer ask supersedes it, so a slow older answer cannot overwrite the newer one. */
  private readonly runsRequests = new Map<string, Subscription>();

  /** Each deploy target's role and whether it is a compose resource, by target id. */
  private readonly targetShapes = computed(() => {
    const shapes: Record<string, { role?: string; compose: boolean }> = {};
    for (const target of this.context?.project()?.targets ?? []) {
      if (!target.id) {
        continue;
      }
      const config = parseTargetConfig(target.config);
      shapes[target.id] = { role: config.role?.toLowerCase(), compose: !!config.composeFileLocation };
    }
    return shapes;
  });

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
    this.api.listAppServices(this.projectId).subscribe({
      next: response => {
        this.services.set(response.services ?? []);
        this.loading.set(false);
      },
      error: err => {
        this.loading.set(false);
        this.loadError.set(err?.error?.error?.message ?? 'Try again in a moment.');
      }
    });
  }

  isDeclared(service: AppService): boolean {
    return service.origin === AppServiceOrigin.Declared;
  }

  isWebsite(service: AppService): boolean {
    if (service.kind === ServiceKind.Static) {
      return true;
    }
    const shape = service.instanceTargetId ? this.targetShapes()[service.instanceTargetId] : undefined;
    return shape?.role === 'website';
  }

  kindLabel(service: AppService): string {
    switch (service.kind) {
      case ServiceKind.Static:
        return 'Website';
      case ServiceKind.Web:
        return this.isWebsite(service) ? 'Website' : 'Server';
      case ServiceKind.Private:
        return 'Server without a public address';
      case ServiceKind.Worker:
        return 'Works in the background';
      case ServiceKind.Cron:
        return 'Runs on a timer';
      default:
        return service.kind;
    }
  }

  /**
   * Only a non-compose server can be made private; the API refuses every other kind. A `private`
   * service is a server by construction. A `web` one is a server only when its target says so: an
   * SSR website is `web` too, and offering it a switch the API then refuses is worse than none.
   */
  canSetReachability(service: AppService): boolean {
    if (service.origin !== AppServiceOrigin.Target) {
      return false;
    }
    if (service.kind === ServiceKind.Private) {
      return true;
    }
    if (service.kind !== ServiceKind.Web || !service.instanceTargetId) {
      return false;
    }
    const shape = this.targetShapes()[service.instanceTargetId];
    return shape?.role === 'server' && !shape.compose;
  }

  confirmLabel(service: AppService): string {
    return service.kind === ServiceKind.Cron ? 'Run it on its timer' : 'Run it';
  }

  isActing(service: AppService): boolean {
    return this.acting()[service.id] ?? false;
  }

  confirm(service: AppService): void {
    this.setActing(service.id, true);
    this.api.confirmAppService(this.projectId, service.id).subscribe({
      next: updated => {
        this.replace(updated);
        this.setActing(service.id, false);
      },
      error: err => {
        this.setActing(service.id, false);
        this.toast.error(err?.error?.error?.message ?? `We could not start ${service.name}. Try again in a moment.`);
      }
    });
  }

  async unconfirm(service: AppService): Promise<void> {
    const ok = await this.confirmService.ask({
      title: `Stop ${service.name}?`,
      message:
        `${service.name} does not run until you turn it back on here. Nothing is deleted: ` +
        'it keeps its settings.',
      confirmLabel: 'Stop it',
      cancelLabel: 'Keep it running',
      destructive: true
    });
    if (!ok) {
      return;
    }
    this.setActing(service.id, true);
    this.api.unconfirmAppService(this.projectId, service.id).subscribe({
      next: response => {
        this.replace(response.service);
        this.setActing(service.id, false);
        if (response.message) {
          this.toast.success(response.message);
        }
      },
      error: err => {
        this.setActing(service.id, false);
        this.toast.error(err?.error?.error?.message ?? `We could not stop ${service.name}. Try again in a moment.`);
      }
    });
  }

  setReachable(service: AppService, input: HTMLInputElement): void {
    const kind = input.checked ? ServiceKind.Web : ServiceKind.Private;
    if (kind === service.kind) {
      return;
    }
    this.setActing(service.id, true);
    this.api.setAppServiceKind(this.projectId, service.id, kind).subscribe({
      next: updated => {
        this.replace(updated);
        this.setActing(service.id, false);
      },
      error: err => {
        this.setActing(service.id, false);
        // The [checked] binding did not change, so Angular will not put the switch back by itself.
        input.checked = service.kind === ServiceKind.Web;
        this.toast.error(err?.error?.error?.message ?? `We could not change who can reach ${service.name}.`);
      }
    });
  }

  isRunsOpen(service: AppService): boolean {
    return this.runsOpen()[service.id] ?? false;
  }

  toggleRuns(service: AppService): void {
    const open = !this.isRunsOpen(service);
    this.runsOpen.update(state => ({ ...state, [service.id]: open }));
    if (open) {
      this.loadRuns(service);
    }
  }

  loadRuns(service: AppService): void {
    this.runsRequests.get(service.id)?.unsubscribe();
    this.runsLoading.update(state => ({ ...state, [service.id]: true }));
    this.runsError.update(state => {
      const { [service.id]: _, ...rest } = state;
      return rest;
    });
    const request = this.api.getCronRuns(this.projectId, service.id).subscribe({
      next: result => {
        this.runs.update(state => ({ ...state, [service.id]: result }));
        this.runsLoading.update(state => ({ ...state, [service.id]: false }));
      },
      error: err => {
        this.runsLoading.update(state => ({ ...state, [service.id]: false }));
        this.runsError.update(state => ({
          ...state,
          [service.id]: err?.error?.error?.message ?? 'nothing answered.'
        }));
      }
    });
    this.runsRequests.set(service.id, request);
  }

  runsFor(service: AppService): CronRunsResult | undefined {
    return this.runs()[service.id];
  }

  /** The host's own word when it is one we have no plainer one for. */
  runWord(run: CronRun): string {
    switch (run.status.toLowerCase()) {
      case 'success':
        return 'Worked';
      case 'failed':
        return 'Failed';
      case 'running':
        return 'Running now';
      default:
        return run.status;
    }
  }

  duration(run: CronRun): string | null {
    if (!run.startedAt || !run.finishedAt) {
      return null;
    }
    const seconds = Math.round((Date.parse(run.finishedAt) - Date.parse(run.startedAt)) / 1000);
    if (!Number.isFinite(seconds) || seconds < 0) {
      return null;
    }
    if (seconds < 60) {
      return `${seconds}s`;
    }
    const minutes = Math.floor(seconds / 60);
    if (minutes < 60) {
      return `${minutes}m ${seconds % 60}s`;
    }
    return `${Math.floor(minutes / 60)}h ${minutes % 60}m`;
  }

  private replace(updated: AppService): void {
    this.services.update(list => list.map(s => (s.id === updated.id ? updated : s)));
  }

  private setActing(id: string, value: boolean): void {
    this.acting.update(state => ({ ...state, [id]: value }));
  }
}
