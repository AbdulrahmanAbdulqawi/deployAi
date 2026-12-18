import { signal } from '@angular/core';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { ActivatedRoute, convertToParamMap } from '@angular/router';
import { of, throwError } from 'rxjs';
import { ApiService } from '../../../../core/services/api.service';
import { EnvVariable, ProjectDetail, ProjectServicesResponse } from '../../../../core/models/api.models';
import { ConfirmService } from '../../../../shared/ui/confirm/confirm.service';
import { ToastService } from '../../../../shared/ui/toast/toast.service';
import { ProjectWorkspaceContext } from '../../project-workspace-context.service';
import { ProjectValuesPanelComponent } from './project-values-panel.component';

describe('ProjectValuesPanelComponent', () => {
  let fixture: ComponentFixture<ProjectValuesPanelComponent>;
  let component: ProjectValuesPanelComponent;
  let api: jasmine.SpyObj<ApiService>;
  let confirm: jasmine.SpyObj<ConfirmService>;
  let context: {
    projectId: ReturnType<typeof signal<string | null>>;
    project: ReturnType<typeof signal<ProjectDetail | null>>;
    services: ReturnType<typeof signal<ProjectServicesResponse | null>>;
    publishing: ReturnType<typeof signal<boolean>>;
    publish: jasmine.Spy;
  };

  const server = {
    id: 'target-server', providerName: 'coolify', credentialId: 'cred-1', providerProjectId: 'app-1',
    role: 'server', displayName: 'Your API', linkedConnectionKeys: [], canManage: false
  };
  const value = (key: string, overrides: Partial<EnvVariable> = {}): EnvVariable =>
    ({ key, value: `${key}-value`, isSecret: false, targetId: 'target-server', targetRole: 'server', managed: true, ...overrides });
  const services = (...parts: unknown[]) =>
    ({ applicationServices: parts, dataServices: [], hasManagedServer: false }) as unknown as ProjectServicesResponse;

  const root = () => fixture.nativeElement as HTMLElement;
  const text = () => (root().textContent ?? '').replace(/\s+/g, ' ');
  const button = (label: string, scope: Element = root()) =>
    Array.from(scope.querySelectorAll('button')).find((b) => b.textContent?.trim() === label);
  const press = async (label: string) => {
    button(label)!.click();
    await fixture.whenStable();
    fixture.detectChanges();
  };

  async function open(): Promise<void> {
    fixture = TestBed.createComponent(ProjectValuesPanelComponent);
    component = fixture.componentInstance;
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();
  }

  beforeEach(async () => {
    api = jasmine.createSpyObj('ApiService', [
      'getEnvironment', 'getEnvSchema', 'getMissingConfiguration', 'listProjectEnvVars', 'setComposeEnvironment',
      'deleteEnvironmentVariable', 'generateEnvValue', 'exportEnvironment'
    ]);
    api.getEnvironment.and.returnValue(of({ variables: [value('SHOP_NAME'), value('API_KEY', { isSecret: true })], unreadable: [] }) as never);
    api.getEnvSchema.and.returnValue(of({ vars: [], inconclusive: false, searchedIn: [] }) as never);
    api.getMissingConfiguration.and.returnValue(of({ missing: [], readable: true }) as never);
    api.listProjectEnvVars.and.returnValue(of({ envVars: [{ id: 'e1', key: 'DATABASE_URL', value: 'postgres://x' }] }) as never);
    api.setComposeEnvironment.and.returnValue(of({ applied: [] }) as never);
    api.deleteEnvironmentVariable.and.returnValue(of({}) as never);
    confirm = jasmine.createSpyObj('ConfirmService', ['ask']);
    confirm.ask.and.resolveTo(true);
    context = {
      projectId: signal<string | null>('p1'),
      project: signal<ProjectDetail | null>({ id: 'p1', name: 'go', githubRepoFullName: 'acme/go', defaultBranch: 'main', targets: [] } as ProjectDetail),
      services: signal<ProjectServicesResponse | null>(services(server)),
      publishing: signal(false),
      publish: jasmine.createSpy('publish')
    };

    await TestBed.configureTestingModule({
      imports: [ProjectValuesPanelComponent],
      providers: [
        { provide: ApiService, useValue: api },
        { provide: ConfirmService, useValue: confirm },
        { provide: ToastService, useValue: jasmine.createSpyObj('ToastService', ['success', 'error']) },
        { provide: ProjectWorkspaceContext, useValue: context },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: convertToParamMap({ id: 'p1' }), fragment: null } } }
      ]
    }).compileComponents();
  });

  /**
   * A Go test app needed ADMIN_EMAIL and ADMIN_PASSWORD. DeployAt knew both names -- its code reads them and
   * the app named one when it stopped -- yet Settings asked the user to type each name before its value
   * (2026-12-15). The settings the app needs and lacks are listed by name; the user types only values.
   */
  describe('settings the app needs', () => {
    beforeEach(() => {
      api.getEnvSchema.and.returnValue(of({
        vars: [
          { name: 'ADMIN_PASSWORD', isSecret: true, hasDefault: false, category: 'secret', sources: ['source'] },
          { name: 'ADMIN_EMAIL', isSecret: false, hasDefault: false, category: 'other', sources: ['source'] },
          // Already on the server, so it is not asked for.
          { name: 'DATABASE_URL', isSecret: true, hasDefault: false, category: 'database', sources: ['source'] },
          { name: 'LOG_LEVEL', isSecret: false, hasDefault: true, defaultValue: 'info', category: 'other', sources: ['source'] }
        ],
        inconclusive: false,
        searchedIn: []
      }) as never);
      api.getMissingConfiguration.and.returnValue(of({
        missing: [{ name: 'ADMIN_EMAIL', kind: 'env', evidence: 'missing required environment variable: ADMIN_EMAIL', suggestedValue: '' }],
        readable: true
      }) as never);
    });

    it('lists by name what the app needs and lacks', async () => {
      await open();

      const block = root().querySelector('#needed-settings')!;
      expect(block).withContext('the needed-settings block').toBeTruthy();
      expect(Array.from(block.querySelectorAll('.needed-settings__name')).map((n) => n.textContent?.trim()))
        .toEqual(['ADMIN_EMAIL', 'ADMIN_PASSWORD']);
      const inputs = Array.from(block.querySelectorAll('input'));
      expect(inputs.length).toBe(2);
      expect(inputs[1].type).toBe('password');
    });

    // The Next.js test app is one website that renders on a server and owns its data. It stopped for
    // SESSION_SECRET and Settings listed nothing: only a server was asked (2026-12-15).
    it("lists them on a website that owns the app's data when there is no server", async () => {
      context.services.set(services({ ...server, id: 'target-site', role: 'website', ownsData: true }));
      await open();

      expect(api.getMissingConfiguration).toHaveBeenCalledWith('p1', 'target-site');
      expect(root().querySelector('#needed-settings')).toBeTruthy();
    });

    it('asks for nothing when what the app has could not be read', async () => {
      api.listProjectEnvVars.and.returnValue(throwError(() => ({ status: 500 })));
      await open();

      expect(root().querySelector('#needed-settings')).toBeNull();
    });

    it('saves the typed values onto the server and publishes', async () => {
      await open();
      component.neededValues['ADMIN_EMAIL'] = 'admin@test.local';
      component.neededValues['ADMIN_PASSWORD'] = 'test-value';
      fixture.detectChanges();
      await press('Save and publish');

      const [projectId, variables, targetId] = api.setComposeEnvironment.calls.mostRecent().args;
      expect(projectId).toBe('p1');
      expect(targetId).toBe('target-server');
      expect(variables.map((v) => [v.key, v.isSecret])).toEqual([['ADMIN_EMAIL', false], ['ADMIN_PASSWORD', true]]);
      expect(context.publish).toHaveBeenCalled();
    });

    // Pressing it with nothing typed did nothing at all, without a word.
    it('cannot be pressed before something is typed', async () => {
      await open();

      expect(button('Save and publish')!.disabled).toBeTrue();
    });
  });

  // "No settings yet" over a failed read tells someone their secrets are gone.
  it('says the settings could not be loaded, and loads them on the next try', async () => {
    api.getEnvironment.and.returnValue(throwError(() => ({ status: 500 })));
    await open();
    expect(text()).toContain("We could not load this app's settings");
    expect(text()).not.toContain('This app has no settings');

    api.getEnvironment.and.returnValue(of({ variables: [], unreadable: [] }) as never);
    await press('Try again');
    expect(text()).toContain('This app has no settings');
  });

  it('never says an app has no settings when one part of it could not be read', async () => {
    api.getEnvironment.and.returnValue(
      of({ variables: [], unreadable: [{ targetId: 't', targetRole: 'server', reason: 'Coolify did not answer.' }] }) as never
    );
    await open();

    expect(text()).toContain('We could not read the settings of your server');
    expect(text()).toContain('Coolify did not answer.');
    expect(text()).not.toContain('This app has no settings');
  });

  it('after a save, says the app does not have it yet and offers to publish', async () => {
    await open();
    component.drafts[component.rowId(component.variables()[0])] = 'Rose and Fern';
    fixture.detectChanges();
    await press('Save');

    expect(text()).toContain('your app does not have it yet');
    await press('Publish now');
    expect(context.publish).toHaveBeenCalled();
    expect(text()).not.toContain('your app does not have it yet');
  });

  // Every save reads the list again, and each row's field was filled from that answer.
  it('keeps what is typed in another row when one is saved', async () => {
    await open();
    const [name, key] = component.variables();
    component.drafts[component.rowId(name)] = 'Rose and Fern';
    component.drafts[component.rowId(key)] = 'half-typed';
    component.save(name);
    fixture.detectChanges();

    expect(component.drafts[component.rowId(key)]).toBe('half-typed');
  });

  it('asks before deleting a setting, and deletes nothing on no', async () => {
    confirm.ask.and.resolveTo(false);
    await open();
    await press('Delete');

    expect(confirm.ask.calls.mostRecent().args[0].title).toBe('Delete SHOP_NAME?');
    expect(api.deleteEnvironmentVariable).not.toHaveBeenCalled();
  });

  it('hides the value by itself when the name sounds private', async () => {
    await open();
    component.nameTyped('STRIPE_SECRET_KEY');
    expect(component.newSecret).toBeTrue();
  });

  describe('looking for missing settings', () => {
    // It found nothing and said nothing, which looks like a button that does not work.
    it('says so when the app names none', async () => {
      await open();
      await press('Look for missing settings');

      expect(text()).toContain('has not said that a setting is missing');
    });

    it('never reads as good news when it could not look', async () => {
      await open();
      api.getMissingConfiguration.and.returnValue(of({ missing: [], readable: false, message: 'The app is not running.' }) as never);
      await press('Look for missing settings');

      expect(text()).toContain('We could not look, so a setting may still be missing: The app is not running.');
      expect(text()).not.toContain('has not said that a setting is missing');
    });

    it('puts a missing name in the form', async () => {
      await open();
      api.getMissingConfiguration.and.returnValue(of({
        missing: [{ name: 'Jwt', kind: 'section', evidence: 'Jwt configuration missing', suggestedValue: 'abc' }],
        readable: true
      }) as never);
      await press('Look for missing settings');
      await press('Add it');

      expect(component.newKey).toBe('Jwt__');
      expect(component.newValue).toBe('abc');
    });
  });
});
