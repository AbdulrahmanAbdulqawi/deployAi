import { Component, OnInit, inject, signal } from '@angular/core';
import { HttpErrorResponse } from '@angular/common/http';
import { ActivatedRoute } from '@angular/router';
import { ApiService } from '../../../../core/services/api.service';
import {
  DatastoreEngine,
  ProjectDatastore,
  ProjectDatastoreOrigin
} from '../../../../core/models/api.models';
import { ButtonComponent } from '../../../../shared/ui/button/button.component';
import { SectionComponent } from '../../../../shared/ui/section/section.component';
import { ProjectWorkspaceContext } from '../../project-workspace-context.service';
import {
  COOLIFY_ONLY_ENGINES,
  datastoreEngineLabel
} from '../../../wizard-datastores/wizard-datastores.component';

/**
 * A project's databases after it exists (plan 3.39): the ones its repository declares and any the
 * user added. Asking for one records the request — it is created on the next deploy — so a row
 * never claims "running" until the provider has it. Where nothing can be provisioned (no server
 * on Coolify) the API's reason is shown instead of buttons that could only fail.
 */
@Component({
  selector: 'app-project-datastores-panel',
  standalone: true,
  imports: [ButtonComponent, SectionComponent],
  templateUrl: './project-datastores-panel.component.html',
  styleUrl: './project-datastores-panel.component.scss'
})
export class ProjectDatastoresPanelComponent implements OnInit {
  private readonly api = inject(ApiService);
  private readonly route = inject(ActivatedRoute);
  private readonly context = inject(ProjectWorkspaceContext, { optional: true });

  readonly engines = COOLIFY_ONLY_ENGINES;
  readonly engineLabel = datastoreEngineLabel;

  readonly datastores = signal<ProjectDatastore[]>([]);
  readonly canProvision = signal(false);
  readonly reason = signal<string | null>(null);
  readonly loading = signal(false);
  readonly loaded = signal(false);
  readonly loadError = signal<string | null>(null);
  readonly notice = signal<string | null>(null);
  /** What the last Create said DeployAt did, line by line. */
  readonly lines = signal<string[]>([]);
  readonly acting = signal<Record<string, boolean>>({});
  readonly adding = signal(false);

  readonly newEngine = signal<DatastoreEngine>(DatastoreEngine.MySql);
  readonly newVersion = signal('');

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
    this.api.getProjectDatastores(this.projectId).subscribe({
      next: response => {
        this.datastores.set(response.datastores ?? []);
        this.canProvision.set(!!response.canProvision);
        this.reason.set(response.reason ?? null);
        this.loading.set(false);
        this.loaded.set(true);
      },
      error: err => {
        this.loading.set(false);
        // "Could not look" must not read as "this app has no databases": keep the panel, with a retry.
        const detail = this.messageOf(err);
        this.loadError.set(`We could not load these databases${detail ? `: ${detail}` : '.'}`);
      }
    });
  }

  origin(datastore: ProjectDatastore): string {
    if (datastore.origin === ProjectDatastoreOrigin.Declared) {
      return datastore.declaredIn ? `your code asks for it in ${datastore.declaredIn}` : 'your code asks for it';
    }
    return 'added by you';
  }

  version(datastore: ProjectDatastore): string {
    return datastore.version ? `Version ${datastore.version}` : "Your server's usual version";
  }

  isActing(datastore: ProjectDatastore): boolean {
    return !!this.acting()[datastore.id];
  }

  create(datastore: ProjectDatastore): void {
    if (this.isActing(datastore)) {
      return;
    }
    this.notice.set(null);
    this.lines.set([]);
    this.setActing(datastore.id, true);
    this.api.requestProjectDatastore(this.projectId, datastore.id).subscribe({
      next: response => {
        this.setActing(datastore.id, false);
        this.lines.set(response.lines ?? []);
        if (response.datastore) {
          this.datastores.update(rows => rows.map(r => (r.id === response.datastore.id ? response.datastore : r)));
        }
      },
      error: err => {
        this.setActing(datastore.id, false);
        this.notice.set(this.messageOf(err) ?? 'We could not ask for this database. Try again in a moment.');
        // 409: the row moved on since this page loaded; read it again rather than leave a dead button.
        if (err instanceof HttpErrorResponse && err.status === 409) {
          this.load();
        }
      }
    });
  }

  setEngine(value: string): void {
    if (COOLIFY_ONLY_ENGINES.includes(value as DatastoreEngine)) {
      this.newEngine.set(value as DatastoreEngine);
    }
  }

  add(): void {
    if (this.adding()) {
      return;
    }
    this.notice.set(null);
    this.lines.set([]);
    this.adding.set(true);
    const version = this.newVersion().trim();
    this.api
      .addProjectDatastore(this.projectId, { engine: this.newEngine(), ...(version ? { version } : {}) })
      .subscribe({
        next: datastore => {
          this.adding.set(false);
          this.newVersion.set('');
          this.datastores.update(rows => [...rows.filter(r => r.id !== datastore.id), datastore]);
        },
        error: err => {
          this.adding.set(false);
          this.notice.set(this.messageOf(err) ?? 'We could not add this database. Try again in a moment.');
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
