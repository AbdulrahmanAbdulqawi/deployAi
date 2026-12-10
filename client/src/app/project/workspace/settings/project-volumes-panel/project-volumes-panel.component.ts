import { Component, OnInit, computed, inject, signal } from '@angular/core';
import { HttpErrorResponse } from '@angular/common/http';
import { ActivatedRoute } from '@angular/router';
import { ApiService } from '../../../../core/services/api.service';
import { AppService, ProjectVolume, ProjectVolumeOrigin, ServiceKind } from '../../../../core/models/api.models';
import { ButtonComponent } from '../../../../shared/ui/button/button.component';
import { ConfirmService } from '../../../../shared/ui/confirm/confirm.service';
import { ProjectWorkspaceContext } from '../../project-workspace-context.service';

/** The services a volume may go on, matching the API's rule: a long-running server or worker. */
const VOLUME_KINDS: readonly ServiceKind[] = [ServiceKind.Web, ServiceKind.Private, ServiceKind.Worker];

export interface VolumeGroup {
  serviceId: string;
  serviceName: string;
  volumes: ProjectVolume[];
}

/**
 * A project's persistent volumes (plan 3.45 over 3.42's API). A row says only what is true: a declared
 * volume waits for the user's OK, an agreed one is created on the next deploy, and a removed one keeps
 * its files until the removal is approved in Removals (doc 14 DD-7). There is deliberately no host-path
 * field: DeployAt only makes provider-managed volumes, and a host path is how one app reads another's disk.
 */
@Component({
  selector: 'app-project-volumes-panel',
  standalone: true,
  imports: [ButtonComponent],
  templateUrl: './project-volumes-panel.component.html',
  styleUrl: './project-volumes-panel.component.scss'
})
export class ProjectVolumesPanelComponent implements OnInit {
  private readonly api = inject(ApiService);
  private readonly route = inject(ActivatedRoute);
  private readonly confirmService = inject(ConfirmService);
  private readonly context = inject(ProjectWorkspaceContext, { optional: true });

  readonly volumes = signal<ProjectVolume[]>([]);
  readonly warning = signal<string>('');
  readonly loading = signal(false);
  readonly loaded = signal(false);
  readonly loadError = signal<string | null>(null);
  readonly notice = signal<string | null>(null);
  readonly info = signal<string | null>(null);
  readonly acting = signal<Record<string, boolean>>({});

  /** Servers and workers only; null until the services answer, so "none" and "could not look" differ. */
  readonly services = signal<AppService[] | null>(null);
  readonly servicesError = signal<string | null>(null);

  readonly formOpen = signal(false);
  readonly adding = signal(false);
  readonly newServiceId = signal('');
  readonly newName = signal('');
  readonly newMountPath = signal('');

  readonly groups = computed<VolumeGroup[]>(() => {
    const groups: VolumeGroup[] = [];
    for (const volume of this.volumes()) {
      const key = volume.serviceId ?? '';
      let group = groups.find(g => g.serviceId === key);
      if (!group) {
        group = { serviceId: key, serviceName: volume.serviceName || 'Unknown service', volumes: [] };
        groups.push(group);
      }
      group.volumes.push(volume);
    }
    return groups;
  });

  /** The warning is part of choosing a volume, so it shows whenever one exists or is being added. */
  readonly showWarning = computed(() => (this.volumes().length > 0 || this.formOpen()) && !!this.warning());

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
    this.api.getProjectVolumes(this.projectId).subscribe({
      next: response => {
        this.volumes.set(response.volumes ?? []);
        this.warning.set(response.warning ?? '');
        this.loading.set(false);
        this.loaded.set(true);
      },
      error: err => {
        this.loading.set(false);
        // "Could not look" must not read as "this app has no volumes": keep the panel, with a retry.
        const detail = this.messageOf(err);
        this.loadError.set(`Couldn't load this app's volumes${detail ? `: ${detail}` : '.'}`);
      }
    });
    this.loadServices();
  }

  private loadServices(): void {
    this.servicesError.set(null);
    this.api.listAppServices(this.projectId).subscribe({
      next: response => {
        const eligible = (response.services ?? []).filter(s => VOLUME_KINDS.includes(s.kind));
        this.services.set(eligible);
        if (!eligible.some(s => s.id === this.newServiceId())) {
          this.newServiceId.set(eligible[0]?.id ?? '');
        }
      },
      error: err => {
        this.services.set(null);
        const detail = this.messageOf(err);
        this.servicesError.set(`Couldn't load this app's services${detail ? `: ${detail}` : '.'}`);
      }
    });
  }

  origin(volume: ProjectVolume): string {
    if (volume.origin === ProjectVolumeOrigin.Declared) {
      return volume.declaredIn ? `from ${volume.declaredIn}` : 'from your repository';
    }
    return 'added by you';
  }

  state(volume: ProjectVolume): string {
    if (volume.removed) {
      return 'removal pending your approval in Removals';
    }
    if (volume.created) {
      return 'created';
    }
    return volume.confirmed ? 'created on next deploy' : 'waiting for your OK';
  }

  canConfirm(volume: ProjectVolume): boolean {
    return !volume.confirmed && !volume.removed;
  }

  isActing(volume: ProjectVolume): boolean {
    return !!this.acting()[volume.id];
  }

  confirm(volume: ProjectVolume): void {
    if (this.isActing(volume)) {
      return;
    }
    this.clearMessages();
    this.setActing(volume.id, true);
    this.api.confirmProjectVolume(this.projectId, volume.id).subscribe({
      next: updated => {
        this.setActing(volume.id, false);
        this.replace(updated);
      },
      error: err => this.failed(volume, err, "Couldn't confirm this volume. Try again.")
    });
  }

  async remove(volume: ProjectVolume): Promise<void> {
    if (this.isActing(volume)) {
      return;
    }
    const ok = await this.confirmService.ask({
      title: `Remove the volume ${volume.name}?`,
      message: volume.created
        ? `${volume.serviceName || 'The service'} stops using ${volume.mountPath}. Its files are deleted only after ` +
          'you approve the removal in Removals; until then they are kept.'
        : 'Nothing has been created for this volume yet, so there are no files to delete. Files are deleted ' +
          'only after you approve a removal in Removals.',
      confirmLabel: 'Remove volume',
      destructive: true
    });
    if (!ok) {
      return;
    }
    this.clearMessages();
    this.setActing(volume.id, true);
    this.api.removeProjectVolume(this.projectId, volume.id).subscribe({
      next: response => {
        this.setActing(volume.id, false);
        if (response.deleted || !response.volume) {
          this.volumes.update(rows => rows.filter(r => r.id !== volume.id));
        } else {
          this.replace(response.volume);
        }
        this.info.set(response.message || null);
      },
      error: err => this.failed(volume, err, "Couldn't remove this volume. Try again.")
    });
  }

  toggleForm(): void {
    this.formOpen.update(open => !open);
    this.notice.set(null);
  }

  add(): void {
    if (this.adding()) {
      return;
    }
    this.clearMessages();
    this.adding.set(true);
    this.api
      .addProjectVolume(this.projectId, {
        serviceId: this.newServiceId(),
        name: this.newName().trim(),
        mountPath: this.newMountPath().trim()
      })
      .subscribe({
        next: volume => {
          this.adding.set(false);
          this.newName.set('');
          this.newMountPath.set('');
          this.volumes.update(rows => [...rows.filter(r => r.id !== volume.id), volume]);
        },
        error: err => {
          this.adding.set(false);
          // The API's own words: it knows why a path is refused or taken, and says which service has it.
          this.notice.set(this.messageOf(err) ?? "Couldn't add this volume. Try again.");
        }
      });
  }

  private failed(volume: ProjectVolume, err: unknown, fallback: string): void {
    this.setActing(volume.id, false);
    this.notice.set(this.messageOf(err) ?? fallback);
    // 409: the row moved on since this page loaded; read it again rather than leave a dead button.
    if (err instanceof HttpErrorResponse && err.status === 409) {
      this.load();
    }
  }

  private replace(updated: ProjectVolume): void {
    this.volumes.update(rows => rows.map(r => (r.id === updated.id ? updated : r)));
  }

  private clearMessages(): void {
    this.notice.set(null);
    this.info.set(null);
  }

  private setActing(id: string, value: boolean): void {
    this.acting.update(state => ({ ...state, [id]: value }));
  }

  /** A 409 carries `{ error: { code, message } }`, as do DeployAt's 400s; some older answers carry `{ message }`. */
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
