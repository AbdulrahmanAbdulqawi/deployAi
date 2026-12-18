import { ComponentFixture, TestBed } from '@angular/core/testing';
import { HttpErrorResponse } from '@angular/common/http';
import { ActivatedRoute } from '@angular/router';
import { of, throwError } from 'rxjs';
import { ApiService } from '../../../../core/services/api.service';
import {
  DatastoreEngine,
  ProjectDatastore,
  ProjectDatastoreOrigin,
  ProjectDatastoresResponse
} from '../../../../core/models/api.models';
import { ProjectDatastoresPanelComponent } from './project-datastores-panel.component';

/**
 * The databases of a project after it exists (plan 3.39): the declared ones the wizard did not
 * create, and any the user adds. Asking for one records the request; it is created on the next
 * deploy, so the row says that rather than pretending it is running.
 */
describe('ProjectDatastoresPanelComponent', () => {
  let fixture: ComponentFixture<ProjectDatastoresPanelComponent>;
  let api: jasmine.SpyObj<ApiService>;

  const running: ProjectDatastore = {
    id: 'ds-1',
    name: 'db',
    engine: DatastoreEngine.MySql,
    version: '8.0',
    origin: ProjectDatastoreOrigin.Declared,
    declaredIn: 'docker-compose.yml',
    requested: true,
    provisioned: true,
    deployTargetId: 't-1'
  };
  const pending: ProjectDatastore = {
    id: 'ds-2',
    name: 'cache-db',
    engine: DatastoreEngine.MongoDb,
    version: null,
    origin: ProjectDatastoreOrigin.User,
    requested: true,
    provisioned: false
  };
  const offered: ProjectDatastore = {
    id: 'ds-3',
    name: 'reports',
    engine: DatastoreEngine.MariaDb,
    version: '11',
    origin: ProjectDatastoreOrigin.Declared,
    declaredIn: 'render.yaml',
    requested: false,
    provisioned: false
  };

  const text = (): string => (fixture.nativeElement as HTMLElement).textContent ?? '';
  const row = (id: string): HTMLElement | null =>
    fixture.nativeElement.querySelector(`[data-datastore-id="${id}"]`) as HTMLElement | null;
  const buttons = (scope: HTMLElement | null = fixture.nativeElement): HTMLButtonElement[] =>
    Array.from(scope?.querySelectorAll('button') ?? []) as HTMLButtonElement[];
  const button = (scope: HTMLElement | null, label: string): HTMLButtonElement | undefined =>
    buttons(scope).find(b => b.textContent?.trim().includes(label));

  function create(response: ProjectDatastoresResponse): void {
    api.getProjectDatastores.and.returnValue(of(response) as any);
    fixture = TestBed.createComponent(ProjectDatastoresPanelComponent);
    fixture.detectChanges();
  }

  beforeEach(async () => {
    api = jasmine.createSpyObj('ApiService', [
      'getProjectDatastores',
      'addProjectDatastore',
      'requestProjectDatastore'
    ]);
    await TestBed.configureTestingModule({
      imports: [ProjectDatastoresPanelComponent],
      providers: [
        { provide: ApiService, useValue: api },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'proj-1' } } } }
      ]
    }).compileComponents();
  });

  it('shows why nothing can be provisioned, and offers no buttons', () => {
    create({ canProvision: false, reason: 'Databases run only beside a server on Coolify.', datastores: [running] });

    expect(api.getProjectDatastores).toHaveBeenCalledWith('proj-1');
    expect(text()).toContain('Databases run only beside a server on Coolify.');
    expect(buttons().length).toBe(0);
    expect(fixture.nativeElement.querySelector('select')).toBeNull();
  });

  it('lists each datastore with its origin and what state it is in', () => {
    create({ canProvision: true, datastores: [running, pending, offered] });

    expect(row('ds-1')!.textContent).toContain('MySQL');
    expect(row('ds-1')!.textContent).toContain('8.0');
    expect(row('ds-1')!.textContent).toContain('your code asks for it in docker-compose.yml');
    expect(row('ds-1')!.textContent).toContain('Running');
    expect(button(row('ds-1'), 'Make it')).toBeUndefined();

    expect(row('ds-2')!.textContent).toContain('added by you');
    expect(row('ds-2')!.textContent).toContain('Made the next time you publish');
    expect(button(row('ds-2'), 'Make it')).toBeUndefined();

    expect(button(row('ds-3'), 'Make it')).toBeTruthy();
  });

  it('asks for a datastore on Create and shows what DeployAt did', () => {
    create({ canProvision: true, datastores: [offered] });
    api.requestProjectDatastore.and.returnValue(
      of({
        datastore: { ...offered, requested: true },
        lines: ['MariaDB reports will be created on your next deploy.']
      }) as any
    );

    button(row('ds-3'), 'Make it')!.click();
    fixture.detectChanges();

    expect(api.requestProjectDatastore).toHaveBeenCalledWith('proj-1', 'ds-3');
    expect(text()).toContain('MariaDB reports will be created on your next deploy.');
    expect(row('ds-3')!.textContent).toContain('Made the next time you publish');
    expect(button(row('ds-3'), 'Make it')).toBeUndefined();
  });

  it('posts the chosen engine and version when adding a database', () => {
    create({ canProvision: true, datastores: [] });
    api.addProjectDatastore.and.returnValue(
      of({ ...offered, id: 'ds-9', origin: ProjectDatastoreOrigin.User, requested: true }) as any
    );

    const select = fixture.nativeElement.querySelector('select') as HTMLSelectElement;
    const values = Array.from(select.options).map(o => o.value).filter(v => v);
    expect(values).toEqual([DatastoreEngine.MySql, DatastoreEngine.MariaDb, DatastoreEngine.MongoDb]);
    select.value = DatastoreEngine.MariaDb;
    select.dispatchEvent(new Event('change'));
    const version = fixture.nativeElement.querySelector('input[name="datastoreVersion"]') as HTMLInputElement;
    version.value = '11';
    version.dispatchEvent(new Event('input'));
    fixture.detectChanges();

    button(fixture.nativeElement, 'Add database')!.click();
    fixture.detectChanges();

    expect(api.addProjectDatastore).toHaveBeenCalledWith('proj-1', {
      engine: DatastoreEngine.MariaDb,
      version: '11'
    });
    expect(row('ds-9')).not.toBeNull();
  });

  it("shows the API's message when adding is refused with a 409", () => {
    create({ canProvision: true, datastores: [] });
    api.addProjectDatastore.and.returnValue(
      throwError(
        () =>
          new HttpErrorResponse({
            status: 409,
            error: { error: 'conflict', message: 'This project already has a MySQL named db.' }
          })
      )
    );

    button(fixture.nativeElement, 'Add database')!.click();
    fixture.detectChanges();

    expect(text()).toContain('This project already has a MySQL named db.');
  });

  it('says it could not load the list, rather than showing an empty one', () => {
    api.getProjectDatastores.and.returnValue(
      throwError(() => new HttpErrorResponse({ status: 502, error: { error: { message: 'Coolify did not answer.' } } }))
    );
    fixture = TestBed.createComponent(ProjectDatastoresPanelComponent);
    fixture.detectChanges();

    expect(text()).toContain('We could not load these databases');
    expect(text()).toContain('Coolify did not answer.');
    expect(button(fixture.nativeElement, 'Try again')).toBeTruthy();
  });
});
