import { ComponentFixture, TestBed } from '@angular/core/testing';
import {
  DatastoreEngine,
  DeploymentPlanDeclaredDatastore,
  RequestedDatastore
} from '../../core/models/api.models';
import { WizardDatastoresComponent } from './wizard-datastores.component';

/**
 * MySQL, MariaDB and MongoDB are provisioned only on Coolify (plan 3.27), so the wizard offers them
 * only there (3.39). A declared one starts ticked: a compose file naming a `mysql:8` service is the
 * app saying it needs one. Declared Postgres and Redis are not sent from here — the existing
 * database-profile flow already sets them up, and sending them too would create a second Postgres.
 */
describe('WizardDatastoresComponent', () => {
  let fixture: ComponentFixture<WizardDatastoresComponent>;
  let emitted: RequestedDatastore[][];

  const mysql: DeploymentPlanDeclaredDatastore = {
    name: 'db',
    engine: DatastoreEngine.MySql,
    version: '8.0',
    sourcePath: 'docker-compose.yml'
  };
  const postgres: DeploymentPlanDeclaredDatastore = {
    name: 'pg',
    engine: DatastoreEngine.Postgres,
    version: '16',
    sourcePath: 'render.yaml'
  };

  const text = (): string => (fixture.nativeElement as HTMLElement).textContent ?? '';
  const checkboxes = (): HTMLInputElement[] =>
    Array.from(fixture.nativeElement.querySelectorAll('input[type="checkbox"]')) as HTMLInputElement[];
  const last = (): RequestedDatastore[] => emitted[emitted.length - 1];

  function create(declared: DeploymentPlanDeclaredDatastore[], coolify: boolean): void {
    fixture = TestBed.createComponent(WizardDatastoresComponent);
    emitted = [];
    fixture.componentInstance.selectionChange.subscribe(selection => emitted.push(selection));
    fixture.componentRef.setInput('declared', declared);
    fixture.componentRef.setInput('coolify', coolify);
    fixture.detectChanges();
  }

  beforeEach(async () => {
    await TestBed.configureTestingModule({ imports: [WizardDatastoresComponent] }).compileComponents();
  });

  it('ticks a declared MySQL by default and emits it with its engine, version and file', () => {
    create([mysql], true);

    expect(text()).toContain('MySQL 8.0 from docker-compose.yml');
    expect(checkboxes().length).toBe(1);
    expect(checkboxes()[0].checked).toBeTrue();
    expect(emitted.length).toBeGreaterThan(0);
    expect(last()).toEqual([
      { engine: DatastoreEngine.MySql, name: 'db', version: '8.0', declaredIn: 'docker-compose.yml' }
    ]);
  });

  it('drops a declared datastore the user unticks', () => {
    create([mysql], true);

    checkboxes()[0].click();
    fixture.detectChanges();

    expect(checkboxes()[0].checked).toBeFalse();
    expect(last()).toEqual([]);
  });

  it('shows a declared Postgres as set up automatically and never emits it', () => {
    create([postgres, mysql], true);

    expect(text()).toContain('set up automatically');
    expect(checkboxes().length).toBe(1);
    expect(last().map(d => d.engine)).toEqual([DatastoreEngine.MySql]);
  });

  it('offers nothing for MySQL, MariaDB or MongoDB when the server is not on Coolify', () => {
    create([mysql], false);

    expect(checkboxes().length).toBe(0);
    expect(fixture.nativeElement.querySelector('select')).toBeNull();
    expect(text()).not.toContain('MySQL');
    expect(emitted.every(selection => selection.length === 0)).toBeTrue();
  });

  it('adds a database with no version, saying Coolify picks it', () => {
    create([], true);

    const select = fixture.nativeElement.querySelector('select') as HTMLSelectElement;
    expect(select).toBeTruthy();
    const values = Array.from(select.options).map(o => o.value).filter(v => v);
    expect(values).toEqual([DatastoreEngine.MySql, DatastoreEngine.MariaDb, DatastoreEngine.MongoDb]);
    select.value = DatastoreEngine.MongoDb;
    select.dispatchEvent(new Event('change'));
    fixture.detectChanges();

    expect(last()).toEqual([{ engine: DatastoreEngine.MongoDb }]);
    expect(text()).toContain("Coolify's default version");
  });

  it('keeps the ticks and added databases when the server provider changes but the plan does not', () => {
    // Changing a server part's provider flips `coolify` with the same plan; the choices made
    // against that plan must survive the round trip rather than silently reset.
    create([mysql], true);
    checkboxes()[0].click();
    const select = fixture.nativeElement.querySelector('select') as HTMLSelectElement;
    select.value = DatastoreEngine.MongoDb;
    select.dispatchEvent(new Event('change'));
    fixture.detectChanges();

    fixture.componentRef.setInput('coolify', false);
    fixture.detectChanges();
    expect(last()).toEqual([]);

    fixture.componentRef.setInput('coolify', true);
    fixture.detectChanges();

    expect(checkboxes()[0].checked).toBeFalse();
    expect(last()).toEqual([{ engine: DatastoreEngine.MongoDb }]);
  });

  it('starts the choice over when a different plan arrives', () => {
    create([mysql], true);
    checkboxes()[0].click();
    fixture.detectChanges();

    fixture.componentRef.setInput('declared', [{ ...mysql, name: 'other' }]);
    fixture.detectChanges();

    expect(checkboxes()[0].checked).toBeTrue();
    expect(last()).toEqual([
      { engine: DatastoreEngine.MySql, name: 'other', version: '8.0', declaredIn: 'docker-compose.yml' }
    ]);
  });
});
