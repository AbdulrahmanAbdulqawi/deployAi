import { Component, computed, effect, inject, signal, untracked } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { ApiService } from '../../../core/services/api.service';
import {
  DatabaseRequirementProfile,
  DataServiceInfo,
  DeploymentPartRole,
  ProjectServiceStatus,
  ProjectServiceView,
  ProviderName
} from '../../../core/models/api.models';
import { databaseEngineLabel, providerLabel } from '../../../core/utils/target-config';
import { partName } from '../../../core/utils/part-name';
import { ButtonComponent } from '../../../shared/ui/button/button.component';
import { SectionComponent } from '../../../shared/ui/section/section.component';
import { DropdownMenuComponent, DropdownMenuItem } from '../../../shared/ui/dropdown/dropdown-menu.component';
import { StatusBadgeComponent } from '../../../shared/status-badge/status-badge.component';
import { ConfirmService } from '../../../shared/ui/confirm/confirm.service';
import { ToastService } from '../../../shared/ui/toast/toast.service';
import { LoadState, ProjectWorkspaceContext } from '../project-workspace-context.service';

enum DatabaseAction {
  Railway = 'railway',
  Restart = 'restart',
  Delete = 'delete'
}

/** The app's parts as the host reports them, and its PostgreSQL and Redis. Its settings have a panel of their own. */
@Component({
  selector: 'app-project-services-panel',
  standalone: true,
  imports: [FormsModule, ButtonComponent, SectionComponent, DropdownMenuComponent, StatusBadgeComponent],
  templateUrl: './project-services-panel.component.html',
  styleUrl: './project-services-panel.component.scss'
})
export class ProjectServicesPanelComponent {
  private readonly api = inject(ApiService);
  private readonly toast = inject(ToastService);
  private readonly confirm = inject(ConfirmService);
  readonly context = inject(ProjectWorkspaceContext);

  readonly LoadState = LoadState;
  readonly partName = partName;
  readonly providerLabel = providerLabel;
  readonly databaseEngineLabel = databaseEngineLabel;

  readonly statuses = signal<Record<string, ProjectServiceStatus | null>>({});
  readonly checking = signal<Record<string, boolean>>({});
  readonly acting = signal<Record<string, boolean>>({});

  readonly details = signal<Record<string, DataServiceInfo | null>>({});
  readonly loadingDetails = signal<Record<string, boolean>>({});
  readonly openDetails = signal<Record<string, boolean>>({});

  readonly needs = signal<DatabaseRequirementProfile | null>(null);
  readonly readingNeeds = signal(false);
  readonly needsFailed = signal(false);
  readonly adding = signal(false);
  /** Ticked only for what the code was seen to need; both used to start ticked, so one press made two. */
  wantsPostgres = false;
  wantsRedis = false;

  readonly databases = computed(() => this.context.services()?.dataServices ?? []);
  readonly hasPostgres = computed(() => this.databases().some((db) => db.databaseEngine === 'postgres'));
  readonly hasRedis = computed(() => this.databases().some((db) => db.databaseEngine === 'redis'));

  private get projectId(): string {
    return this.context.projectId() ?? '';
  }

  constructor() {
    effect(
      () => {
        const services = this.context.services();
        untracked(() => {
          for (const service of [...(services?.applicationServices ?? []), ...(services?.dataServices ?? [])]) {
            this.check(service);
          }
          for (const database of services?.dataServices ?? []) {
            this.loadDetails(database);
          }
        });
      },
      { allowSignalWrites: true }
    );
    effect(
      () => {
        const ready = this.context.project() && this.context.services()?.hasManagedServer;
        untracked(() => {
          if (ready && !this.needs() && !this.needsFailed()) {
            this.readNeeds();
          }
        });
      },
      { allowSignalWrites: true }
    );
  }

  status(service: ProjectServiceView): string {
    return this.statuses()[service.id]?.status || 'unknown';
  }

  liveUrl(service: ProjectServiceView): string | null {
    return this.statuses()[service.id]?.deployUrl ?? null;
  }

  private check(service: ProjectServiceView): void {
    if (!service.canManage) {
      return;
    }
    this.checking.update((state) => ({ ...state, [service.id]: true }));
    const answered = (status: ProjectServiceStatus | null) => {
      this.statuses.update((state) => ({ ...state, [service.id]: status }));
      this.checking.update((state) => ({ ...state, [service.id]: false }));
    };
    this.api.getProjectServiceStatus(this.projectId, service.id).subscribe({ next: answered, error: () => answered(null) });
  }

  async restart(service: ProjectServiceView): Promise<void> {
    const isDatabase = !!service.databaseEngine;
    const name = isDatabase ? databaseEngineLabel(service.databaseEngine) : partName(service.role, service.providerName);
    const branch = this.context.project()?.defaultBranch;
    // Coolify builds the part again from the branch, so "restart" can also put newer code online.
    const newerCode =
      !isDatabase && service.providerName === ProviderName.Coolify
        ? ` If there is newer code on ${branch ?? 'your branch'}, it goes online too.`
        : '';
    const sure = await this.confirm.ask({
      title: `Restart ${isDatabase ? name : `your ${name.toLowerCase()}`}?`,
      message: isDatabase
        ? 'Your app cannot reach it until it is back. What is stored in it stays.'
        : `It stops and starts again, which can take a few minutes.${newerCode}`,
      confirmLabel: 'Restart it',
      cancelLabel: 'Leave it'
    });
    if (!sure) {
      return;
    }

    this.setActing(service, true);
    this.api.redeployProjectService(this.projectId, service.id).subscribe({
      next: () => {
        this.setActing(service, false);
        this.toast.success('Restarting. It can take a few minutes.');
        this.check(service);
      },
      error: (err) => {
        this.setActing(service, false);
        this.toast.error(err?.error?.error?.message ?? 'We could not restart it. Try again in a moment.');
      }
    });
  }

  databaseMenu(service: ProjectServiceView): DropdownMenuItem[] {
    const acting = this.acting()[service.id] ?? false;
    const railwayUrl = this.details()[service.id]?.railwayUrl;
    return [
      ...(railwayUrl
        ? [{ id: DatabaseAction.Railway, label: 'Open in Railway', icon: 'external' as const, href: railwayUrl }]
        : []),
      { id: DatabaseAction.Restart, label: 'Restart', icon: 'refresh', disabled: acting, loading: acting },
      { id: DatabaseAction.Delete, label: 'Delete', icon: 'trash', destructive: true, disabled: acting }
    ];
  }

  onDatabaseMenu(service: ProjectServiceView, action: string): void {
    if (action === DatabaseAction.Restart) {
      void this.restart(service);
    } else if (action === DatabaseAction.Delete) {
      void this.deleteDatabase(service);
    }
  }

  async deleteDatabase(service: ProjectServiceView): Promise<void> {
    const name = databaseEngineLabel(service.databaseEngine);
    const sure = await this.confirm.ask({
      title: `Delete ${name}?`,
      message:
        `Everything stored in it is deleted from ${providerLabel(service.providerName)}, and nobody can get it back. ` +
        'Parts of your app that use it stop working.',
      confirmLabel: 'Delete it all',
      cancelLabel: 'Keep it',
      destructive: true
    });
    if (!sure) {
      return;
    }

    this.setActing(service, true);
    this.api.removeProjectService(this.projectId, service.id).subscribe({
      next: (services) => {
        this.setActing(service, false);
        this.context.services.set(services);
        this.toast.success(`${name} deleted.`);
      },
      error: (err) => {
        this.setActing(service, false);
        this.toast.error(err?.error?.error?.message ?? 'We could not delete it. Try again in a moment.');
      }
    });
  }

  toggleDetails(service: ProjectServiceView): void {
    const open = !this.openDetails()[service.id];
    this.openDetails.update((state) => ({ ...state, [service.id]: open }));
    if (open && !this.details()[service.id] && !this.loadingDetails()[service.id]) {
      this.loadDetails(service);
    }
  }

  loadDetails(service: ProjectServiceView): void {
    this.loadingDetails.update((state) => ({ ...state, [service.id]: true }));
    // Said in the row itself when it fails: this runs as the page opens, before anyone asked for it.
    const answered = (info: DataServiceInfo | null) => {
      this.details.update((state) => ({ ...state, [service.id]: info }));
      this.loadingDetails.update((state) => ({ ...state, [service.id]: false }));
    };
    this.api.getDataServiceInfo(this.projectId, service.id).subscribe({ next: answered, error: () => answered(null) });
  }

  readNeeds(): void {
    const [owner, repo] = (this.context.project()?.githubRepoFullName ?? '').split('/');
    if (!owner || !repo) {
      return;
    }
    // The part that owns the data, whatever host it is on. Only a Railway server was asked about, so for an
    // app on Coolify the question was put to the top folder instead of the server's.
    const parts = this.context.services()?.applicationServices ?? [];
    const owns = parts.find((part) => part.ownsData) ?? parts.find((part) => part.role === DeploymentPartRole.Server);

    this.needsFailed.set(false);
    this.readingNeeds.set(true);
    this.api
      .detectDatabaseRequirements(
        owner,
        repo,
        owns?.serviceDirectory ?? owns?.rootDirectory ?? '',
        this.context.project()!.defaultBranch
      )
      .subscribe({
        next: (needs) => {
          this.needs.set(needs);
          this.wantsPostgres = needs.requiresPostgres;
          this.wantsRedis = needs.requiresRedis;
          this.readingNeeds.set(false);
        },
        error: () => {
          this.needsFailed.set(true);
          this.readingNeeds.set(false);
        }
      });
  }

  /** The code uses a database and the app has it, so the box left to tick is not something it lacks. */
  hasAllItNeeds(): boolean {
    const needs = this.needs();
    return (
      !!needs &&
      (needs.requiresPostgres || needs.requiresRedis) &&
      (!needs.requiresPostgres || this.hasPostgres()) &&
      (!needs.requiresRedis || this.hasRedis())
    );
  }

  canAdd(): boolean {
    return (this.wantsPostgres && !this.hasPostgres()) || (this.wantsRedis && !this.hasRedis());
  }

  addDatabases(): void {
    if (!this.canAdd() || this.adding()) {
      return;
    }
    this.adding.set(true);
    this.api
      .provisionRailwayDatabases(this.projectId, {
        postgres: this.wantsPostgres && !this.hasPostgres(),
        redis: this.wantsRedis && !this.hasRedis()
      })
      .subscribe({
        next: () => {
          this.adding.set(false);
          this.toast.success('Added. Your app starts using it the next time you publish.');
          this.context.loadServices();
        },
        error: (err) => {
          this.adding.set(false);
          this.toast.error(err?.error?.error?.message ?? 'We could not add it. Try again in a moment.');
        }
      });
  }

  private setActing(service: ProjectServiceView, value: boolean): void {
    this.acting.update((state) => ({ ...state, [service.id]: value }));
  }
}
