import { ComponentFixture, TestBed, discardPeriodicTasks, fakeAsync, tick } from '@angular/core/testing';
import { ActivatedRoute, Router, convertToParamMap } from '@angular/router';
import { Subject, of, throwError } from 'rxjs';
import { ApiService } from '../core/services/api.service';
import { CredentialSummary, DeploymentPlan, DeploymentPlanKind, ProviderName } from '../core/models/api.models';
import { ProjectsStore } from '../core/stores/projects.store';
import { ProjectWizardComponent } from './project-wizard.component';

/**
 * The path someone takes the first time they add an app, including the turns that used to lose them:
 * a list that failed to load, a provider that is not connected yet, an answer that changed nothing on
 * screen, and coming back from connecting to an empty first step.
 */
describe('ProjectWizardComponent, the first time through', () => {
  let fixture: ComponentFixture<ProjectWizardComponent>;
  let component: ProjectWizardComponent;
  let api: Record<string, jasmine.Spy>;
  let router: jasmine.SpyObj<Router>;

  const coolify: CredentialSummary = { id: 'own', providerName: ProviderName.Coolify, label: 'Homelab', isValid: true };
  const shop = { fullName: 'tester/shop', defaultBranch: 'main', private: false };
  const website = { role: 'website' as const, providerName: ProviderName.Coolify, rootDirectory: '', framework: 'vite' };
  const server = { role: 'server' as const, providerName: ProviderName.Coolify, rootDirectory: '', framework: 'node' };
  const surePlan = {
    parts: [website, server], confidence: 'high', plainSummary: 'Looks like a shop.', planKind: DeploymentPlanKind.CoolifyFullStack
  } as DeploymentPlan;

  const host = (): HTMLElement => fixture.nativeElement as HTMLElement;
  const text = (): string => (host().textContent ?? '').replace(/\s+/g, ' ');
  const button = (label: string): HTMLButtonElement | undefined =>
    Array.from(host().querySelectorAll('button')).find(item => (item.textContent ?? '').trim().startsWith(label));
  const press = (label: string): void => {
    expect(button(label)).withContext(`a button "${label}"`).toBeDefined();
    button(label)!.click();
    fixture.detectChanges();
  };

  async function open(options: { query?: Record<string, string>; credentials?: CredentialSummary[] } = {}): Promise<void> {
    api['getCredentials'].and.returnValue(of({ credentials: options.credentials ?? [coolify] }));
    await TestBed.configureTestingModule({
      imports: [ProjectWizardComponent],
      providers: [
        { provide: ApiService, useValue: api },
        { provide: Router, useValue: router },
        { provide: ActivatedRoute, useValue: { snapshot: { queryParamMap: convertToParamMap(options.query ?? {}) } } },
        { provide: ProjectsStore, useValue: { load: jasmine.createSpy('load') } }
      ]
    }).compileComponents();
    fixture = TestBed.createComponent(ProjectWizardComponent);
    component = fixture.componentInstance;
    fixture.detectChanges();
  }

  beforeEach(() => {
    sessionStorage.removeItem('deployai_wizard_draft');
    router = jasmine.createSpyObj<Router>('Router', { navigate: Promise.resolve(true) });
    const answers: Record<string, unknown> = {
      listRepos: { repos: [shop], hasMore: false },
      getUploadAvailability: { available: false, maxArchiveBytes: 0 },
      listBranches: { branches: [{ name: 'main' }, { name: 'next' }] },
      getDeploymentPlan: surePlan,
      scanDeploymentReadiness: null,
      listCoolifyInfrastructure: { projects: [], servers: [{ id: 'srv', name: 'hetzner' }], githubApps: [] },
      listCoolifyProjectEnvironments: { environments: [] },
      listProviderProjects: { projects: [] },
      getEnvSchema: { vars: [], inconclusive: false, searchedIn: [] },
      detectDatabaseRequirements: { requiresPostgres: false, requiresRedis: false, connectionStringKeys: [] },
      listRepoContents: { path: '', directories: [{ name: 'web', path: 'web' }, { name: 'api', path: 'api' }] },
      detectBuildProfile: { rootDirectory: 'web' },
      detectServerBuildProfile: { rootDirectory: 'api' },
      createProjectFromPlan: { id: 'p1' }
    };
    api = { getCredentials: jasmine.createSpy('getCredentials') };
    for (const [name, answer] of Object.entries(answers)) {
      api[name] = jasmine.createSpy(name).and.returnValue(of(answer));
    }
  });

  afterEach(() => sessionStorage.removeItem('deployai_wizard_draft'));

  const choose = (): void => {
    component.selectRepo(shop);
    fixture.detectChanges();
    press('Continue');
  };

  describe('the list of projects', () => {
    it('says GitHub did not answer, and asks again, rather than showing an empty account', async () => {
      api['listRepos'].and.returnValue(throwError(() => new Error('502')));
      await open();

      expect(text()).toContain("We couldn't load your projects from GitHub.");
      expect(text()).not.toContain('There are no projects in your GitHub account yet');

      api['listRepos'].and.returnValue(of({ repos: [shop], hasMore: false }));
      press('Try again');

      expect(text()).not.toContain("We couldn't load your projects");
      expect(button('shop')).toBeDefined();
    });

    it('tells an empty account apart from a search that matches nothing', async () => {
      api['listRepos'].and.returnValue(of({ repos: [], hasMore: false }));
      await open();
      expect(text()).toContain('There are no projects in your GitHub account yet');

      component.search = 'bakery';
      component.loadRepos();
      fixture.detectChanges();
      expect(text()).toContain('Nothing on GitHub matches “bakery”');
    });

    it('says the list is cut short when GitHub has more', async () => {
      api['listRepos'].and.returnValue(of({ repos: [shop], hasMore: true }));
      await open();

      expect(text()).toContain('Search to find another one.');
    });

    it('keeps the newest search when an older answer arrives last', async () => {
      await open();
      const slow = new Subject<unknown>();
      const quick = new Subject<unknown>();
      api['listRepos'].and.returnValues(slow, quick);
      component.search = 's';
      component.loadRepos();
      component.search = 'shop';
      component.loadRepos();

      quick.next({ repos: [shop], hasMore: false });
      slow.next({ repos: [{ ...shop, fullName: 'tester/something-else' }], hasMore: false });

      expect(component.repos().map(repo => repo.fullName)).toEqual(['tester/shop']);
    });

    it('asks GitHub once per pause in the typing, not once per letter', async () => {
      await open();
      api['listRepos'].calls.reset();

      fakeAsync(() => {
        for (const typed of ['s', 'sh', 'sho']) {
          component.search = typed;
          component.searchRepos();
          tick(50);
        }
        expect(api['listRepos']).not.toHaveBeenCalled();
        tick(400);
        expect(api['listRepos']).toHaveBeenCalledOnceWith(1, 30, 'sho');
        discardPeriodicTasks();
      })();
    });
  });

  describe('the plan', () => {
    it('names the branch it opens on, and offers the others', async () => {
      await open();
      choose();

      expect(text()).toContain('Branch: main');
      press('Change');
      expect(text()).toContain('Which branch should we publish?');
      expect(button('next')).toBeDefined();
    });

    it('can be asked for again when it could not be read, instead of handing over a form', async () => {
      api['getDeploymentPlan'].and.returnValue(throwError(() => ({ error: { error: { message: 'GitHub timed out.' } } })));
      await open();
      choose();

      expect(text()).toContain("We couldn't look at your project");
      expect(text()).toContain('GitHub timed out.');
      expect(component.showManualOverride()).toBeFalse();

      api['getDeploymentPlan'].and.returnValue(of(surePlan));
      press('Try again');
      expect(text()).toContain('Looks like a shop.');
      expect(text()).not.toContain('GitHub timed out.');
    });

    it('asks to connect a provider before anything is pressed', async () => {
      await open({ credentials: [] });
      choose();

      expect(component.missingConnections()).toEqual(['Coolify']);
      expect(button('Connect Coolify')).toBeDefined();
      expect(button('Yes, publish it')).toBeUndefined();
    });

    it('does not claim a provider is missing when the connections could not be loaded', async () => {
      await open();
      component.credentials.set([]);
      component.credentialsFailed.set(true);
      choose();

      expect(component.missingConnections()).toEqual([]);
    });

    it('moves on when the one question is answered', async () => {
      api['getDeploymentPlan'].and.returnValue(of({
        parts: [], confidence: 'low', plainSummary: '', planKind: DeploymentPlanKind.Default,
        clarifyingQuestion: {
          prompt: 'Is this just pages, or does it need a server?',
          options: [
            { id: 'pages', label: 'Just pages', description: '', resolvesToParts: [website] },
            { id: 'server', label: 'It needs a server', description: '', resolvesToParts: [server] }
          ]
        }
      }));
      await open();
      choose();
      expect(text()).toContain('Is this just pages, or does it need a server?');

      press('It needs a server');

      expect(text()).not.toContain('Is this just pages, or does it need a server?');
      expect(button('Yes, publish it')).withContext('a plan to accept').toBeDefined();
      expect(api['listCoolifyInfrastructure']).toHaveBeenCalled();
    });
  });

  it('starts the folders on what the scan found when the user chooses the parts', async () => {
    api['getDeploymentPlan'].and.returnValue(of({
      ...surePlan, parts: [{ ...website, rootDirectory: 'web' }, { ...server, rootDirectory: 'api' }]
    }));
    await open();
    choose();
    press('Choose the parts myself');
    press('A website and a server');

    expect(text()).toContain('Chosen: web');
    expect(text()).toContain('Chosen: api');
    expect(button('Continue')!.disabled).toBeFalse();
  });

  describe('going away to connect a provider', () => {
    it('comes back to the same project, on its plan', async () => {
      await open({ credentials: [] });
      choose();
      component.projectName = 'Corner shop';
      component.selectedBranch.set('next');
      press('Connect Coolify');
      expect(router.navigate).toHaveBeenCalled();

      TestBed.resetTestingModule();
      await open({ query: { step: '3' } });

      expect(component.selectedRepo()?.fullName).toBe('tester/shop');
      expect(component.projectName).toBe('Corner shop');
      expect(component.selectedBranch()).toBe('next');
      expect(text()).toContain('Looks like a shop.');
    });

    it('starts at the beginning when there is nothing to come back to', async () => {
      await open({ query: { step: '4' } });

      expect(component.step()).toBe(1);
      expect(text()).toContain('Your projects on GitHub');
    });

    it('does not bring an old choice into a new visit', async () => {
      await open({ credentials: [] });
      choose();
      press('Connect Coolify');

      TestBed.resetTestingModule();
      await open();

      expect(component.selectedRepo()).toBeNull();
    });
  });

  it('says what is missing when publishing cannot start, instead of doing nothing', async () => {
    await open({ credentials: [] });
    choose();

    component.deployFromPlan();
    fixture.detectChanges();

    expect(text()).toContain('Connect Coolify first.');
    expect(api['createProjectFromPlan']).not.toHaveBeenCalled();
  });

  it('leaves an old message behind when the user moves to another step', async () => {
    await open();
    component.error.set('Something about the plan.');
    fixture.detectChanges();
    expect(text()).toContain('Something about the plan.');

    component.goTo(2);
    fixture.detectChanges();
    expect(text()).not.toContain('Something about the plan.');
  });
});
