import { signal } from '@angular/core';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { of, throwError } from 'rxjs';
import { ApiService } from '../../../core/services/api.service';
import { ProjectDetail, ProjectServicesResponse } from '../../../core/models/api.models';
import { ConfirmService } from '../../../shared/ui/confirm/confirm.service';
import { ToastService } from '../../../shared/ui/toast/toast.service';
import { LoadState, ProjectWorkspaceContext } from '../project-workspace-context.service';
import { ProjectServicesPanelComponent } from './project-services-panel.component';

describe('ProjectServicesPanelComponent', () => {
  let fixture: ComponentFixture<ProjectServicesPanelComponent>;
  let component: ProjectServicesPanelComponent;
  let api: jasmine.SpyObj<ApiService>;
  let confirm: jasmine.SpyObj<ConfirmService>;
  let toast: jasmine.SpyObj<ToastService>;
  let loadServices: jasmine.Spy;
  const services = signal<ProjectServicesResponse | null>(null);
  const servicesState = signal(LoadState.Ready);

  const server = {
    id: 't-server', providerName: 'coolify', credentialId: 'c', providerProjectId: 'app-1', role: 'server',
    displayName: 'api', linkedConnectionKeys: [], canManage: true, serviceDirectory: 'backend/api', ownsData: true
  };
  const postgres = {
    id: 't-db', providerName: 'coolify', credentialId: 'c', providerProjectId: 'db-1', databaseEngine: 'postgres',
    displayName: 'db', linkedConnectionKeys: ['DATABASE_URL'], canManage: true
  };
  const answer = (databases: unknown[] = []) =>
    ({ applicationServices: [server], dataServices: databases, hasManagedServer: true }) as unknown as ProjectServicesResponse;
  const needs = (postgresNeeded: boolean) =>
    ({ requiresPostgres: postgresNeeded, requiresRedis: false, connectionStringKeys: [] });

  const root = () => fixture.nativeElement as HTMLElement;
  const text = () => (root().textContent ?? '').replace(/\s+/g, ' ');
  const press = async (label: string) => {
    Array.from(root().querySelectorAll('button')).find((b) => b.textContent?.trim() === label)!.click();
    await fixture.whenStable();
    fixture.detectChanges();
  };

  function open(): void {
    fixture = TestBed.createComponent(ProjectServicesPanelComponent);
    component = fixture.componentInstance;
    fixture.detectChanges();
    fixture.detectChanges();
  }

  beforeEach(async () => {
    services.set(answer());
    servicesState.set(LoadState.Ready);
    api = jasmine.createSpyObj('ApiService', [
      'getProjectServiceStatus', 'redeployProjectService', 'removeProjectService', 'getDataServiceInfo',
      'detectDatabaseRequirements', 'provisionRailwayDatabases'
    ]);
    api.getProjectServiceStatus.and.returnValue(of({ status: 'running', deployUrl: 'https://api.flowers.test' }) as never);
    api.redeployProjectService.and.returnValue(of({}) as never);
    api.getDataServiceInfo.and.returnValue(of({ metadata: { databaseName: 'flowers' }, inspection: { connected: true, tables: [] } }) as never);
    api.detectDatabaseRequirements.and.returnValue(of(needs(true)) as never);
    api.provisionRailwayDatabases.and.returnValue(of({}) as never);
    confirm = jasmine.createSpyObj('ConfirmService', ['ask']);
    confirm.ask.and.resolveTo(true);
    toast = jasmine.createSpyObj('ToastService', ['success', 'error']);
    loadServices = jasmine.createSpy('loadServices');

    await TestBed.configureTestingModule({
      imports: [ProjectServicesPanelComponent],
      providers: [
        { provide: ApiService, useValue: api },
        { provide: ConfirmService, useValue: confirm },
        { provide: ToastService, useValue: toast },
        {
          provide: ProjectWorkspaceContext,
          useValue: {
            projectId: signal('p1'),
            project: signal({ id: 'p1', githubRepoFullName: 'acme/flowers', defaultBranch: 'main', targets: [] } as unknown as ProjectDetail),
            services,
            servicesState,
            loadServices
          }
        }
      ]
    }).compileComponents();
  });

  it('says the parts could not be loaded, and can load them again', async () => {
    services.set(null);
    servicesState.set(LoadState.Failed);
    open();

    expect(text()).toContain("We could not load this app's parts and databases");
    await press('Try again');
    expect(loadServices).toHaveBeenCalled();
  });

  // On Coolify "restart" builds from the branch again, so it can publish code nobody meant to publish.
  it('asks before a restart, and says newer code may go online with it', async () => {
    confirm.ask.and.resolveTo(false);
    open();
    await press('Restart');

    expect(confirm.ask.calls.mostRecent().args[0].message).toContain('newer code on main');
    expect(api.redeployProjectService).not.toHaveBeenCalled();
  });

  it('asks about the folder of the part that owns the data, whatever host it is on', () => {
    open();
    expect(api.detectDatabaseRequirements).toHaveBeenCalledWith('acme', 'flowers', 'backend/api', 'main');
  });

  it('ticks only what the code needs, and adds only that', async () => {
    open();
    expect(text()).toContain('Your code uses PostgreSQL.');
    expect(component.wantsRedis).toBeFalse();

    await press('Add to my app');
    expect(api.provisionRailwayDatabases).toHaveBeenCalledWith('p1', { postgres: true, redis: false });
    expect(loadServices).toHaveBeenCalled();
  });

  it('says the app has what its code uses, rather than naming a database it already has', () => {
    services.set(answer([postgres]));
    open();

    expect(text()).toContain('Your app already has what your code uses.');
    expect(component.canAdd()).toBeFalse();
  });

  // Both boxes used to be ticked here and nothing was said: one press made two databases nobody asked for.
  it('says it could not read the code, ticks nothing and cannot be pressed', () => {
    api.detectDatabaseRequirements.and.returnValue(throwError(() => ({ status: 500 })));
    open();

    expect(text()).toContain('We could not read your code to see which database it needs');
    expect(component.canAdd()).toBeFalse();
  });

  it('never says nothing is needed when no server could be read', () => {
    api.detectDatabaseRequirements.and.returnValue(
      of({ ...needs(false), isInconclusive: true, detection: { source: 'unread', reason: 'two apps at the top folder' } }) as never
    );
    open();

    expect(text()).toContain('We could not tell which databases this app needs: two apps at the top folder');
    expect(text()).not.toContain('found nothing that needs one');
  });

  it("says in the row that a database's details could not be read, without a message nobody asked for", async () => {
    services.set(answer([postgres]));
    api.getDataServiceInfo.and.returnValue(throwError(() => ({ error: { error: { message: 'No.' } } })));
    open();

    expect(toast.error).not.toHaveBeenCalled();
    await press('See what is inside');
    expect(text()).toContain("We could not read this database's details");
  });

  it('says everything stored in a database goes with it before deleting it', async () => {
    services.set(answer([postgres]));
    confirm.ask.and.resolveTo(false);
    open();
    component.onDatabaseMenu(component.databases()[0], 'delete');
    await fixture.whenStable();

    expect(confirm.ask.calls.mostRecent().args[0].message).toContain('Everything stored in it is deleted from Coolify');
    expect(api.removeProjectService).not.toHaveBeenCalled();
  });
});
