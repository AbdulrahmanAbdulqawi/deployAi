import { ComponentFixture, TestBed } from '@angular/core/testing';
import { ActivatedRoute, Router } from '@angular/router';
import { convertToParamMap } from '@angular/router';
import { of, throwError } from 'rxjs';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import {
  DeploymentPlan,
  DeploymentPlanDetection,
  DeploymentPlanKind,
  DeploymentPlanSource,
  ProviderName,
  SpecOverrideField
} from '../core/models/api.models';
import { ApiService } from '../core/services/api.service';
import { ProjectsStore } from '../core/stores/projects.store';
import { ProjectWizardComponent } from './project-wizard.component';

/**
 * The env step must tell two empty answers apart: "this app declares no configuration" and "I
 * could not read the repository". Collapsing them is what let an app deploy with nothing set and
 * crash-loop on missing `Jwt` settings — the screen said "your app should run as-is" about a
 * repository it had failed to open.
 *
 * `e9b5708` fixed that. Nothing covered it, so these exist to keep the two branches distinct:
 * the distinction is invisible in a green build and costs a crash-loop when it regresses.
 */
describe('ProjectWizardComponent env scan coverage', () => {
  let fixture: ComponentFixture<ProjectWizardComponent>;
  let component: ProjectWizardComponent;
  let api: {
    listRepos: jasmine.Spy;
    getCredentials: jasmine.Spy;
    getEnvSchema: jasmine.Spy;
  };

  const text = (): string => (fixture.nativeElement as HTMLElement).textContent ?? '';

  beforeEach(async () => {
    api = {
      listRepos: jasmine.createSpy('listRepos').and.returnValue(of({ repos: [] })),
      getCredentials: jasmine.createSpy('getCredentials').and.returnValue(of({ credentials: [] })),
      getEnvSchema: jasmine.createSpy('getEnvSchema').and.returnValue(
        of({ vars: [], inconclusive: false, searchedIn: [] })
      )
    };

    await TestBed.configureTestingModule({
      imports: [ProjectWizardComponent],
      providers: [
        { provide: ApiService, useValue: api },
        { provide: Router, useValue: jasmine.createSpyObj('Router', ['navigate']) },
        {
          provide: ActivatedRoute,
          useValue: { snapshot: { queryParamMap: convertToParamMap({}) } }
        },
        {
          provide: ProjectsStore,
          useValue: { load: jasmine.createSpy('load') }
        }
      ]
    }).compileComponents();

    fixture = TestBed.createComponent(ProjectWizardComponent);
    component = fixture.componentInstance;
    fixture.detectChanges();

    // The env block lives inside step 3's case and behind showEnvStep; both are needed before
    // any of it renders.
    component.step.set(3);
    component.showEnvStep.set(true);
  });

  it('says it could not read the repository when the scan was inconclusive', () => {
    component.envSchema.set([]);
    component.envScanInconclusive.set(true);
    component.envScanSearchedIn.set(['src/Api', 'src/Api/appsettings.json']);
    fixture.detectChanges();

    expect(text()).toContain("couldn't read this app's configuration");
    expect(text()).toContain('src/Api');
    // The reassurance belongs to the other branch and must not appear here.
    expect(text()).not.toContain('should run as-is');
  });

  it('reassures only when the repository was actually read and declared nothing', () => {
    component.envSchema.set([]);
    component.envScanInconclusive.set(false);
    fixture.detectChanges();

    expect(text()).toContain('should run as-is');
    expect(text()).not.toContain("couldn't read this app's configuration");
  });

  /**
   * Reached through the private loader on purpose: the public path to it runs the whole plan
   * acceptance, and what is under test is the failure branch of the scan itself, not the route
   * taken to reach it.
   */
  it('treats a failed scan as inconclusive rather than as a clean empty result', () => {
    api.getEnvSchema.and.returnValue(throwError(() => new Error('502')));
    component.selectedRepo.set({ fullName: 'acme/shop', defaultBranch: 'main', private: false });
    component.selectedBranch.set('main');

    (component as unknown as { loadEnvSchema(): void }).loadEnvSchema();
    fixture.detectChanges();

    expect(component.envScanInconclusive()).toBeTrue();
    expect(component.envSchema().length).toBe(0);
    expect(text()).not.toContain('should run as-is');
  });

  it('carries a successful scan through without claiming a blind spot', () => {
    api.getEnvSchema.and.returnValue(
      of({
        vars: [
          {
            name: 'Jwt__SigningKey',
            isSecret: true,
            hasDefault: false,
            category: 'generic',
            sources: ['src/Api/appsettings.json']
          }
        ],
        inconclusive: false,
        searchedIn: ['src/Api']
      })
    );
    component.selectedRepo.set({ fullName: 'acme/shop', defaultBranch: 'main', private: false });
    component.selectedBranch.set('main');

    (component as unknown as { loadEnvSchema(): void }).loadEnvSchema();
    fixture.detectChanges();

    expect(component.envScanInconclusive()).toBeFalse();
    expect(component.requiredEnvVars().map(v => v.name)).toEqual(['Jwt__SigningKey']);
  });
});

/**
 * Detection used to settle a tie silently: two folders that could each be the app, and the plan
 * took whichever sorted first, so the wrong app deployed with nothing on screen saying there had
 * been a choice. The plan card now asks, blocks the deploy until it is answered, sends the answer
 * in the project it creates, and stores it as a spec override so the next detection keeps it.
 *
 * Driven through real HTTP (HttpTestingController) because what is under test is wiring: the
 * from-plan body and the override PUT, in that order, against the endpoints the API serves.
 */
describe('ProjectWizardComponent detection questions', () => {
  let fixture: ComponentFixture<ProjectWizardComponent>;
  let component: ProjectWizardComponent;
  let http: HttpTestingController;
  let router: { navigate: jasmine.Spy };

  const host = (): HTMLElement => fixture.nativeElement as HTMLElement;
  const text = (): string => (host().textContent ?? '').replace(/\s+/g, ' ');

  const serverPart = {
    role: 'server',
    providerName: ProviderName.Coolify,
    rootDirectory: 'api',
    framework: 'dotnet',
    unitPath: 'api',
    evidence: { framework: ['api/Api.csproj'], buildContext: ['api/Api.csproj'] }
  };

  const detectionPlan = (detection: Partial<DeploymentPlanDetection> = {}): DeploymentPlan => ({
    parts: [serverPart],
    confidence: 'low',
    plainSummary: '',
    planKind: DeploymentPlanKind.CoolifySingle,
    detection: {
      source: DeploymentPlanSource.Detection,
      commitSha: 'abc123',
      inconclusive: false,
      reasons: [],
      ambiguities: [
        {
          field: SpecOverrideField.Deploy,
          unitPath: '',
          candidates: ['api', 'services/api'],
          reason: 'two servers look equally likely'
        }
      ],
      unsupported: [],
      fallbackReason: null,
      ...detection
    }
  });

  const deployButton = (): HTMLButtonElement | undefined =>
    Array.from(host().querySelectorAll('button')).find(button => (button.textContent ?? '').includes('Yes, deploy it'));

  const radio = (label: string): HTMLInputElement | null => {
    const match = Array.from(host().querySelectorAll('label')).find(item => (item.textContent ?? '').includes(label));
    return (match?.querySelector('input[type="radio"]') as HTMLInputElement | null) ?? null;
  };

  const loadPlan = (plan: DeploymentPlan) => {
    component.loadDeploymentPlan();
    http.expectOne(request => request.url.endsWith('/deployment-plan')).flush(plan);
    // Readiness is not what these tests are about; an empty answer leaves the plan acceptable.
    http.match(request => request.url.endsWith('/deployment-readiness')).forEach(request => request.flush(null));
    fixture.detectChanges();
  };

  beforeEach(async () => {
    router = { navigate: jasmine.createSpy('navigate').and.returnValue(Promise.resolve(true)) };
    await TestBed.configureTestingModule({
      imports: [ProjectWizardComponent],
      providers: [
        provideHttpClient(),
        provideHttpClientTesting(),
        { provide: Router, useValue: router },
        { provide: ActivatedRoute, useValue: { snapshot: { queryParamMap: convertToParamMap({}) } } },
        { provide: ProjectsStore, useValue: { load: jasmine.createSpy('load'), refresh: jasmine.createSpy('refresh') } }
      ]
    }).compileComponents();

    http = TestBed.inject(HttpTestingController);
    fixture = TestBed.createComponent(ProjectWizardComponent);
    component = fixture.componentInstance;
    fixture.detectChanges();

    component.credentials.set([{ id: 'cred-coolify', providerName: ProviderName.Coolify, label: 'Default', isValid: true }]);
    component.selectedCoolifyCredentialId = 'cred-coolify';
    component.selectedCoolifyProjectId.set('existing-api');
    component.selectedCoolifyServerProjectId.set('existing-api');
    component.selectedRepo.set({ fullName: 'tester/shop', defaultBranch: 'main', private: false });
    component.selectedBranch.set('main');
    component.projectName = 'shop';
    component.step.set(3);
  });

  it('asks the ambiguity and keeps deploy disabled until it is answered', () => {
    loadPlan(detectionPlan());

    expect(text()).toContain('two servers look equally likely');
    expect(radio('services/api')).withContext('a choice for each candidate folder').not.toBeNull();
    expect(deployButton()).withContext('the plan card').toBeDefined();
    expect(deployButton()!.disabled).toBeTrue();

    radio('services/api')!.click();
    fixture.detectChanges();

    expect(deployButton()!.disabled).toBeFalse();
  });

  it('sends the answered folder in from-plan and stores it as one spec override after creation', () => {
    loadPlan(detectionPlan());
    radio('services/api')!.click();
    fixture.detectChanges();

    deployButton()!.click();

    const create = http.expectOne(request => request.url === '/api/projects/from-plan');
    const sent = (create.request.body as { parts: Record<string, unknown>[] }).parts;
    expect(sent.length).toBe(1);
    expect(sent[0]['rootDirectory']).toBe('services/api');
    expect(sent[0]['detectionUnitPath']).toBe('services/api');
    // Nothing is stored before the project exists: there is no project to store it against.
    expect(http.match(request => request.url.includes('/spec-overrides')).length).toBe(0);
    create.flush({ id: 'project-1' });

    const put = http.expectOne(request => request.url === '/api/projects/project-1/spec-overrides');
    expect(put.request.method).toBe('PUT');
    expect(put.request.body).toEqual({
      unitPath: 'services/api',
      field: SpecOverrideField.Deploy,
      value: 'true',
      ref: 'abc123'
    });
    put.flush({});

    http.expectOne(request => request.url === '/api/projects/project-1/deployments').flush({ deploymentId: 'dep-1' });
    expect(router.navigate).toHaveBeenCalledWith(['/projects', 'project-1', 'deploy', 'dep-1']);
  });

  it('shows a failed override save as a notice, and still deploys the project it created', () => {
    loadPlan(detectionPlan());
    radio('services/api')!.click();
    fixture.detectChanges();
    deployButton()!.click();

    http.expectOne(request => request.url === '/api/projects/from-plan').flush({ id: 'project-1' });
    http.expectOne(request => request.url === '/api/projects/project-1/spec-overrides').flush(
      { error: { code: 'unit_not_found', message: "There is no app at 'services/api'." } },
      { status: 400, statusText: 'Bad Request' }
    );
    http.expectOne(request => request.url === '/api/projects/project-1/deployments').flush({ deploymentId: 'dep-1' });
    fixture.detectChanges();

    expect(component.error()).toBeNull();
    expect(text()).toContain("There is no app at 'services/api'.");
  });

  it('says which folders it could not read when detection was inconclusive', () => {
    loadPlan(detectionPlan({ inconclusive: true, ambiguities: [], reasons: ['could not read apps/web'] }));

    expect(text()).toContain('We could not read all of your repository; check these folders');
    expect(text()).toContain('could not read apps/web');
  });

  it('shows why each part was chosen on a confident detection plan', () => {
    loadPlan({ ...detectionPlan({ ambiguities: [] }), confidence: 'high' });

    expect(text()).toContain('because api/Api.csproj');
  });

  it('leaves a legacy plan exactly as before: no evidence, no questions, no override saved', () => {
    const legacy: DeploymentPlan = {
      parts: [{ role: 'server', providerName: ProviderName.Coolify, rootDirectory: 'api', framework: 'dotnet' }],
      confidence: 'high',
      plainSummary: '',
      planKind: DeploymentPlanKind.CoolifySingle,
      detection: {
        source: DeploymentPlanSource.Legacy,
        commitSha: null,
        inconclusive: false,
        reasons: [],
        ambiguities: [],
        unsupported: [],
        fallbackReason: 'detection failed'
      }
    };
    loadPlan(legacy);

    expect(text()).not.toContain('because');
    expect(host().querySelector('input[type="radio"]')).toBeNull();
    expect(deployButton()!.disabled).toBeFalse();

    deployButton()!.click();
    http.expectOne(request => request.url === '/api/projects/from-plan').flush({ id: 'project-1' });
    http.expectOne(request => request.url === '/api/projects/project-1/deployments').flush({ deploymentId: 'dep-1' });
    expect(http.match(request => request.url.includes('/spec-overrides')).length).toBe(0);
    expect(router.navigate).toHaveBeenCalledWith(['/projects', 'project-1', 'deploy', 'dep-1']);
  });
});
