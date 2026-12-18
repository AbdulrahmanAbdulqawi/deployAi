import { ComponentFixture, TestBed } from '@angular/core/testing';
import { ActivatedRoute, convertToParamMap, Router } from '@angular/router';
import { of, throwError } from 'rxjs';
import { ApiService } from '../../../core/services/api.service';
import { ProjectsStore } from '../../../core/stores/projects.store';
import { ProjectServicesPanelComponent } from './project-services-panel.component';

/**
 * A Go test app needed ADMIN_EMAIL and ADMIN_PASSWORD. DeployAt knew both names -- its code reads them and
 * the app named one when it stopped -- yet Settings asked the user to type each name before its value
 * (2026-12-15). The settings the app needs and lacks are listed by name; the user types only values.
 */
describe('ProjectServicesPanelComponent settings the app needs', () => {
  let fixture: ComponentFixture<ProjectServicesPanelComponent>;
  let api: jasmine.SpyObj<ApiService>;
  let store: { triggerDeploy: jasmine.Spy };

  const server = {
    id: 'target-server', providerName: 'coolify', credentialId: 'cred-1', providerProjectId: 'app-1',
    role: 'server', displayName: 'Your API', linkedConnectionKeys: [], canManage: false
  };

  beforeEach(async () => {
    api = jasmine.createSpyObj('ApiService', [
      'getProject', 'getProjectServices', 'getEnvironment', 'getEnvSchema', 'getMissingConfiguration',
      'listProjectEnvVars', 'setComposeEnvironment'
    ]);
    api.getProject.and.returnValue(of({ id: 'p1', name: 'go', githubRepoFullName: 'acme/go', defaultBranch: 'main', targets: [] }) as never);
    api.getProjectServices.and.returnValue(of({ applicationServices: [server], dataServices: [], hasManagedServer: false }) as never);
    api.getEnvironment.and.returnValue(of({ variables: [], unreadable: [] }) as never);
    api.getEnvSchema.and.returnValue(of({
      vars: [
        { name: 'ADMIN_PASSWORD', isSecret: true, hasDefault: false, category: 'secret', sources: ['source'] },
        { name: 'ADMIN_EMAIL', isSecret: false, hasDefault: false, category: 'other', sources: ['source'] },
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
    // DATABASE_URL is already on the server; it is not asked for.
    api.listProjectEnvVars.and.returnValue(of({ envVars: [{ id: 'e1', key: 'DATABASE_URL', value: 'postgres://x' }] }) as never);
    api.setComposeEnvironment.and.returnValue(of({ applied: ['ADMIN_EMAIL', 'ADMIN_PASSWORD'] }) as never);
    store = { triggerDeploy: jasmine.createSpy('triggerDeploy').and.resolveTo(undefined) };

    await TestBed.configureTestingModule({
      imports: [ProjectServicesPanelComponent],
      providers: [
        { provide: ApiService, useValue: api },
        { provide: ProjectsStore, useValue: store },
        { provide: Router, useValue: jasmine.createSpyObj('Router', { navigate: Promise.resolve(true) }) },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: convertToParamMap({ id: 'p1' }) } } }
      ]
    }).compileComponents();

    fixture = TestBed.createComponent(ProjectServicesPanelComponent);
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();
  });

  // The Next.js test app is one website that renders on a server and owns its data. It stopped for
  // SESSION_SECRET and Settings listed nothing: only a server was asked (2026-12-15).
  it('lists them on a website that owns the app\'s data when there is no server', async () => {
    const site = { ...server, id: 'target-site', role: 'website', displayName: 'Website', ownsData: true };
    api.getProjectServices.and.returnValue(of({ applicationServices: [site], dataServices: [], hasManagedServer: false }) as never);
    api.getMissingConfiguration.calls.reset();

    const siteFixture = TestBed.createComponent(ProjectServicesPanelComponent);
    siteFixture.detectChanges();
    await siteFixture.whenStable();
    siteFixture.detectChanges();

    expect(api.getMissingConfiguration).toHaveBeenCalledWith('p1', 'target-site');
    expect((siteFixture.nativeElement as HTMLElement).querySelector('.needed-settings')).toBeTruthy();
  });

  it('lists the settings the app needs and lacks by name, without asking for a name', () => {
    const element: HTMLElement = fixture.nativeElement;
    const block = element.querySelector('.needed-settings');
    expect(block).withContext('the needed-settings block').toBeTruthy();
    const names = Array.from(block!.querySelectorAll('.needed-settings__name')).map(n => n.textContent?.trim());
    expect(names).toEqual(['ADMIN_EMAIL', 'ADMIN_PASSWORD']);
    const inputs = Array.from(block!.querySelectorAll('input'));
    expect(inputs.length).toBe(2);
    expect(inputs[1].type).toBe('password');
  });

  it('saves the typed values onto the server and publishes', async () => {
    const component = fixture.componentInstance;
    component.neededValues['ADMIN_EMAIL'] = 'admin@test.local';
    component.neededValues['ADMIN_PASSWORD'] = 'test-value';

    await component.saveNeededAndPublish();

    const [projectId, variables, targetId] = api.setComposeEnvironment.calls.mostRecent().args;
    expect(projectId).toBe('p1');
    expect(targetId).toBe('target-server');
    expect(variables.map(v => [v.key, v.isSecret])).toEqual([['ADMIN_EMAIL', false], ['ADMIN_PASSWORD', true]]);
    expect(store.triggerDeploy).toHaveBeenCalledWith('p1');
  });

  // "No settings yet" over a failed read tells someone their secrets are gone.
  it('says the settings and parts could not be loaded, and loads them on the next try', () => {
    api.getEnvironment.and.returnValue(throwError(() => ({ status: 500 })));
    api.getProjectServices.and.returnValue(throwError(() => ({ status: 500 })));
    fixture = TestBed.createComponent(ProjectServicesPanelComponent);
    fixture.detectChanges();
    const text = () => (fixture.nativeElement as HTMLElement).textContent!.replace(/\s+/g, ' ');

    expect(text()).toContain("We could not load this app's settings");
    expect(text()).toContain("We could not load this app's parts and databases");
    expect(text()).not.toContain('No settings yet');
    expect((fixture.nativeElement as HTMLElement).querySelector('.u-skeleton')).toBeNull();

    api.getEnvironment.and.returnValue(of({ variables: [], unreadable: [] }) as never);
    fixture.componentInstance.loadManagedEnv();
    fixture.detectChanges();
    expect(text()).toContain('No settings yet');
  });
});
