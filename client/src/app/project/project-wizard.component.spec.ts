import { ComponentFixture, TestBed } from '@angular/core/testing';
import { ActivatedRoute, Router } from '@angular/router';
import { convertToParamMap } from '@angular/router';
import { of, throwError } from 'rxjs';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import {
  DatastoreEngine,
  DeploymentPlan,
  DeploymentPlanDeclaredDatastore,
  DeploymentPlanDetection,
  DeploymentPlanKind,
  DeploymentPlanSource,
  ProviderName,
  PublishStatus,
  SpecOverrideField
} from '../core/models/api.models';
import { ApiService } from '../core/services/api.service';
import { ProjectsStore } from '../core/stores/projects.store';
import { ProjectWizardComponent } from './project-wizard.component';
import { DetectionQuestionComponent } from './detection-question/detection-question.component';
import { By } from '@angular/platform-browser';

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
    listRepos: jasmine.Spy; getUploadAvailability: jasmine.Spy;
    getCredentials: jasmine.Spy;
    getEnvSchema: jasmine.Spy;
  };

  const text = (): string => (fixture.nativeElement as HTMLElement).textContent ?? '';

  beforeEach(async () => {
    api = {
      listRepos: jasmine.createSpy('listRepos').and.returnValue(of({ repos: [] })),
      getUploadAvailability: jasmine.createSpy('getUploadAvailability').and.returnValue(of({ available: false, maxArchiveBytes: 0 })),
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

    expect(text()).toContain("couldn't check which settings this app needs");
    expect(text()).toContain('src/Api');
    // The reassurance belongs to the other branch and must not appear here.
    expect(text()).not.toContain('nothing to fill in');
  });

  it('reassures only when the repository was actually read and declared nothing', () => {
    component.envSchema.set([]);
    component.envScanInconclusive.set(false);
    fixture.detectChanges();

    expect(text()).toContain('We found no settings in your code');
    expect(text()).not.toContain("couldn't check which settings this app needs");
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
    expect(text()).not.toContain('nothing to fill in');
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

  // Found deploying Applyat on DeployAt's servers (2026-12-11): the plan said it would create the
  // Postgres, and the settings step still refused to deploy until ConnectionStrings__Applyat was
  // typed in — a connection string for a database that did not exist yet, which no user can know.
  // The deploy writes that key itself from the database it creates.
  it('does not ask for a database setting the plan creates the database for', () => {
    component.databaseRequirements.set({ requiresPostgres: true, requiresRedis: false, connectionStringKeys: [] });
    component.envSchema.set([
      { name: 'Jwt__SigningKey', isSecret: true, hasDefault: false, category: 'generic', sources: ['appsettings'] },
      { name: 'ConnectionStrings__Applyat', isSecret: false, hasDefault: false, category: 'database', sources: ['appsettings'] }
    ]);
    fixture.detectChanges();

    expect(component.missingRequiredEnv()).toEqual(['Jwt__SigningKey']);
    expect(component.requiredEnvVars().map(v => v.name)).toEqual(['Jwt__SigningKey']);
    expect(text()).toContain('ConnectionStrings__Applyat');
    expect(text()).toContain('from the database DeployAt creates');
  });

  it('still asks for a database setting when no database is being created', () => {
    component.databaseRequirements.set(null);
    component.envSchema.set([
      { name: 'ConnectionStrings__Applyat', isSecret: false, hasDefault: false, category: 'database', sources: ['appsettings'] }
    ]);
    fixture.detectChanges();

    expect(component.missingRequiredEnv()).toEqual(['ConnectionStrings__Applyat']);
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
      ...detection
    }
  });

  const deployButton = (): HTMLButtonElement | undefined =>
    Array.from(host().querySelectorAll('button')).find(button => (button.textContent ?? '').includes('Yes, publish it'));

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
        { provide: ProjectsStore, useValue: { load: jasmine.createSpy('load'), refresh: jasmine.createSpy('refresh'), publishWithApproval: jasmine.createSpy('publishWithApproval').and.resolveTo({ status: PublishStatus.Started, deploymentId: 'dep-1', filesToAdd: [], filesToFix: [] }) } }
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

  // Plan item 4.22: the branch is the repository's default unless the user says otherwise, so
  // choosing a repository leads straight to the plan rather than to a list with one sensible answer.
  it('goes from the repository straight to the plan, on the default branch', () => {
    component.step.set(1);
    component.selectedBranch.set(null);
    component.selectedRepo.set({ fullName: 'tester/shop', defaultBranch: 'trunk', private: false });

    component.nextFromRepo();
    http.expectOne(request => request.url.endsWith('/branches'))
      .flush({ branches: [{ name: 'trunk' }, { name: 'feature' }] });

    expect(component.step()).toBe(3);
    expect(component.selectedBranch()).toBe('trunk');
    expect(http.match(request => request.url.endsWith('/deployment-plan')).length).toBe(1);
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

  it('sends the answered folder in from-plan and stores it as one spec override after creation', async () => {
    loadPlan(detectionPlan());
    radio('services/api')!.click();
    fixture.detectChanges();

    deployButton()!.click();

    http.expectOne(request => request.url.endsWith('/env-schema')).flush({ vars: [], inconclusive: false, searchedIn: [] });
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

    await fixture.whenStable();
    expect(router.navigate).toHaveBeenCalledWith(['/projects', 'project-1', 'deploy', 'dep-1']);
  });

  it('shows a failed override save as a notice, and still deploys the project it created', async () => {
    loadPlan(detectionPlan());
    radio('services/api')!.click();
    fixture.detectChanges();
    deployButton()!.click();

    http.expectOne(request => request.url.endsWith('/env-schema')).flush({ vars: [], inconclusive: false, searchedIn: [] });
    http.expectOne(request => request.url === '/api/projects/from-plan').flush({ id: 'project-1' });
    http.expectOne(request => request.url === '/api/projects/project-1/spec-overrides').flush(
      { error: { code: 'unit_not_found', message: "There is no app at 'services/api'." } },
      { status: 400, statusText: 'Bad Request' }
    );
    await fixture.whenStable();
    fixture.detectChanges();

    expect(component.error()).toBeNull();
    expect(text()).toContain("There is no app at 'services/api'.");
  });

  it('says which folders it could not read when detection was inconclusive', () => {
    loadPlan(detectionPlan({ inconclusive: true, ambiguities: [], reasons: ['could not read apps/web'] }));

    expect(text()).toContain('We could not read all of your project.');
    expect(text()).toContain('could not read apps/web');
  });

  it('shows why each part was chosen on a confident detection plan', () => {
    loadPlan({ ...detectionPlan({ ambiguities: [] }), confidence: 'high' });

    expect(text()).toContain('because api/Api.csproj');
  });

  /**
   * Plan item 1.43: a repository detection could not read used to get the classifier's plan, read a
   * different way from what the deploy then did. Now there is no plan, the reasons are shown the way
   * an inconclusive read's are, and nothing can be deployed from it.
   */
  it('shows why an unread repository has no plan, and does not let it be deployed', () => {
    const unread: DeploymentPlan = {
      parts: [],
      confidence: 'low',
      plainSummary: 'DeployAt could not read this repository.',
      planKind: DeploymentPlanKind.Default,
      detection: {
        source: DeploymentPlanSource.Unread,
        commitSha: null,
        inconclusive: true,
        reasons: ['Detection could not read tester/shop at main.'],
        ambiguities: [],
        unsupported: []
      }
    };
    loadPlan(unread);

    expect(text()).toContain('DeployAt could not read your project');
    expect(text()).toContain('Detection could not read tester/shop at main.');
    expect(deployButton()).toBeUndefined();

    // The manual screen cannot deploy it either: its folders were never read.
    component.setDeploymentMode('website');
    component.websiteFolderSelected = true;
    fixture.detectChanges();
    expect(component.canContinueFromPartsStep()).toBeFalse();
    const labels = Array.from(host().querySelectorAll('button')).map(button => (button.textContent ?? '').trim());
    expect(labels).not.toContain('Continue');
    expect(labels).withContext('a read that failed can be tried again').toContain('Try again');
  });

  /**
   * A website detection reads beside a server it cannot (PHP): the plan is the website, and one
   * question — deploy the website alone, or point at the server's folder. Answering "alone" deploys
   * the website and stores deploy=false on the server's folder, so the next detection does not ask.
   */
  it("asks about a server it cannot read, and stores 'Publish the website alone' as deploy=false", async () => {
    const websitePart = {
      role: 'website',
      providerName: ProviderName.Coolify,
      rootDirectory: 'web',
      framework: 'vite',
      unitPath: 'web',
      evidence: { framework: ['web/package.json'] }
    };
    loadPlan({
      ...detectionPlan({
        ambiguities: [
          {
            field: SpecOverrideField.Deploy,
            unitPath: 'api',
            candidates: ['false'],
            reason: "found a PHP app at api; DeployAt cannot detect PHP yet. Deploy the website alone, or pick the server's folder if it is somewhere else."
          }
        ],
        unsupported: [{ unitPath: 'api', role: 'server' }],
        reasons: ['found a PHP app at api; DeployAt cannot detect PHP yet']
      }),
      parts: [websitePart]
    });

    expect(text()).toContain('DeployAt cannot detect PHP yet');
    expect(deployButton()).withContext('the plan card').toBeDefined();
    expect(deployButton()!.disabled).toBeTrue();

    radio('Publish the website alone')!.click();
    fixture.detectChanges();
    expect(deployButton()!.disabled).toBeFalse();

    // A website-only plan publishes through the wizard's website path, which wants a website host and
    // a destination of its own; neither is what this test is about.
    component.credentials.update(list => [
      ...list,
      { id: 'cred-vercel', providerName: ProviderName.Vercel, label: 'Default', isValid: true }
    ]);
    component.selectedVercelProjectId.set('existing-site');
    component.selectedCoolifyWebsiteProjectId.set('existing-site');

    deployButton()!.click();
    const create = http.expectOne(request => request.url === '/api/projects/from-plan');
    const sent = (create.request.body as { parts: Record<string, unknown>[] }).parts;
    expect(sent.map(part => part['role'])).toEqual(['website']);
    create.flush({ id: 'project-1' });

    const put = http.expectOne(request => request.url === '/api/projects/project-1/spec-overrides');
    expect(put.request.body).toEqual({ unitPath: 'api', field: SpecOverrideField.Deploy, value: 'false', ref: 'abc123' });
    put.flush({});
    await fixture.whenStable();
    expect(router.navigate).toHaveBeenCalledWith(['/projects', 'project-1', 'deploy', 'dep-1']);
  });

  describe("'Somewhere else…' on the question about a server it cannot read", () => {
    const phpQuestion = {
      field: SpecOverrideField.Deploy,
      unitPath: 'api',
      candidates: ['false'],
      reason: "found a PHP app at api; DeployAt cannot detect PHP yet. Deploy the website alone, or pick the server's folder if it is somewhere else."
    };

    const loadPhpPlan = () =>
      loadPlan({
        ...detectionPlan({
          ambiguities: [phpQuestion],
          unsupported: [{ unitPath: 'api', role: 'server' }],
          reasons: ['found a PHP app at api; DeployAt cannot detect PHP yet']
        }),
        parts: [
          {
            role: 'website',
            providerName: ProviderName.Coolify,
            rootDirectory: 'web',
            framework: 'vite',
            unitPath: 'web',
            evidence: { framework: ['web/package.json'] }
          }
        ]
      });

    const pickFolder = (path: string) => {
      const question = fixture.debugElement.query(By.directive(DetectionQuestionComponent))
        .componentInstance as DetectionQuestionComponent;
      question.onFolderPicked(path);
      fixture.detectChanges();
    };

    const scanAt = (path: string) =>
      http.expectOne(request =>
        request.url === '/api/github/repos/tester/shop/server-build-profile' &&
        request.params.get('path') === path &&
        request.params.get('ref') === 'abc123');

    /**
     * Review of plan item 1.43: the folder used to be taken on trust — a bare server part with no
     * framework or commands went to from-plan, and deploy=true was stored on a folder detection had
     * found nothing in, which DetectionOverrides then raised as a question on every detection.
     */
    it('keeps the question open and says why when detection finds no server in the folder', () => {
      loadPhpPlan();
      pickFolder('legacy');

      scanAt('legacy').flush({
        rootDirectory: null,
        detection: { source: DeploymentPlanSource.Unread, unitPath: null, reason: 'No server unit at legacy.' },
        unitPath: null,
        evidence: null
      });
      fixture.detectChanges();

      expect(text()).toContain("DeployAt can't run legacy either: No server unit at legacy.");
      expect(deployButton()!.disabled).withContext('the question is still unanswered').toBeTrue();
      expect(component.activePlanParts().map(part => part.role)).toEqual(['website']);
    });

    it('adds the server detection read there, and stores deploy=true on the unit it found', async () => {
      loadPhpPlan();
      pickFolder('backend/src');

      scanAt('backend/src').flush({
        rootDirectory: 'backend',
        serviceDirectory: 'backend',
        framework: 'fastapi',
        startCommand: 'uvicorn main:app',
        installCommand: 'pip install -r requirements.txt',
        detection: { source: DeploymentPlanSource.Detection, unitPath: 'backend', reason: null },
        unitPath: 'backend',
        evidence: { framework: ['backend/requirements.txt'] }
      });
      fixture.detectChanges();

      expect(deployButton()!.disabled).toBeFalse();
      const server = component.activePlanParts().find(part => part.role === 'server');
      expect(server).withContext('the server detection read in the picked folder').toBeDefined();
      expect(server!.framework).toBe('fastapi');
      expect(server!.startCommand).toBe('uvicorn main:app');
      expect(server!.unitPath).toBe('backend');
      expect(server!.providerName).toBe(ProviderName.Coolify);

      // Website and server on Coolify: the full-stack path, which wants a destination for each half.
      component.selectedCoolifyWebsiteProjectId.set('existing-site');
      deployButton()!.click();
      // The added server's database needs are read like any planned server's, at the unit detection found.
      http.expectOne(request => request.url.endsWith('/database-requirements') && request.params.get('path') === 'backend')
        .flush({ requiresPostgres: false, requiresRedis: false, connectionStringKeys: [], isInconclusive: false });
      http.expectOne(request => request.url.endsWith('/env-schema')).flush({ vars: [], inconclusive: false, searchedIn: [] });
      const create = http.expectOne(request => request.url === '/api/projects/from-plan');
      const sent = (create.request.body as { parts: Record<string, unknown>[] }).parts;
      expect(sent.map(part => part['role'])).toEqual(['website', 'server']);
      expect(sent[1]['detectionUnitPath']).toBe('backend');
      create.flush({ id: 'project-1' });

      const put = http.expectOne(request => request.url === '/api/projects/project-1/spec-overrides');
      expect(put.request.body).toEqual({ unitPath: 'backend', field: SpecOverrideField.Deploy, value: 'true', ref: 'abc123' });
      put.flush({});
      await fixture.whenStable();
    });
  });

  /**
   * Review of plan item 1.43: database-requirements answers all-false with isInconclusive when it read
   * no server. Shown as nothing, that read as "needs no database" — the answer the endpoint keeps apart.
   */
  it('says it could not check the database when the scan read no server', () => {
    component.databaseRequirements.set({
      requiresPostgres: false,
      requiresRedis: false,
      connectionStringKeys: [],
      isInconclusive: true,
      detection: { source: DeploymentPlanSource.Unread, unitPath: null, reason: 'No server unit at api.' }
    });

    expect(component.detectedDatabaseSummary())
      .toBe("We couldn't check whether this app needs a database: No server unit at api.");
  });
});

/**
 * Plan item 3.39: MySQL, MariaDB and MongoDB the user chose in the wizard travel with the
 * create-from-plan request, and only when there is something to send — the same rule as
 * `confirmedProcesses`, so a project with none is created exactly as it was before.
 */
describe('ProjectWizardComponent requested datastores', () => {
  let fixture: ComponentFixture<ProjectWizardComponent>;
  let component: ProjectWizardComponent;
  let api: {
    listRepos: jasmine.Spy; getUploadAvailability: jasmine.Spy;
    getCredentials: jasmine.Spy;
    getEnvSchema: jasmine.Spy;
    createProjectFromPlan: jasmine.Spy;
    triggerDeployment: jasmine.Spy;
  };

  const mysql: DeploymentPlanDeclaredDatastore = {
    name: 'db',
    engine: DatastoreEngine.MySql,
    version: '8.0',
    sourcePath: 'docker-compose.yml'
  };

  const plan = (declaredDatastores: DeploymentPlanDeclaredDatastore[] | undefined, serverProvider: ProviderName) => {
    const server = { role: 'server', providerName: serverProvider, rootDirectory: 'backend', framework: 'node' };
    component.deploymentPlan.set({
      parts: [server],
      confidence: 'high',
      plainSummary: '',
      planKind: serverProvider === ProviderName.Coolify ? DeploymentPlanKind.CoolifySingle : DeploymentPlanKind.Default,
      detection: { source: DeploymentPlanSource.Detection, inconclusive: false, reasons: [], ambiguities: [], unsupported: [] },
      ...(declaredDatastores === undefined ? {} : { declaredDatastores })
    } as never);
    component.activePlanParts.set([server] as never);
    if (serverProvider === ProviderName.Coolify) {
      component.selectedCoolifyCredentialId = 'cred-coolify';
      component.selectedCoolifyServerProjectId.set('server-app');
    } else {
      component.selectedRailwayCredentialId = 'cred-railway';
      component.selectedRailwayProjectId.set('railway-project');
    }
    fixture.detectChanges();
  };

  const sentPayload = (): Record<string, unknown> => {
    expect(api.createProjectFromPlan).toHaveBeenCalledTimes(1);
    return api.createProjectFromPlan.calls.mostRecent().args[0] as Record<string, unknown>;
  };

  beforeEach(async () => {
    api = {
      listRepos: jasmine.createSpy('listRepos').and.returnValue(of({ repos: [] })),
      getUploadAvailability: jasmine.createSpy('getUploadAvailability').and.returnValue(of({ available: false, maxArchiveBytes: 0 })),
      getCredentials: jasmine.createSpy('getCredentials').and.returnValue(of({ credentials: [] })),
      getEnvSchema: jasmine.createSpy('getEnvSchema').and.returnValue(of({ vars: [], inconclusive: false, searchedIn: [] })),
      createProjectFromPlan: jasmine.createSpy('createProjectFromPlan').and.returnValue(of({ id: 'project-1' })),
      triggerDeployment: jasmine.createSpy('triggerDeployment').and.returnValue(of({ deploymentId: 'dep-1' }))
    };

    await TestBed.configureTestingModule({
      imports: [ProjectWizardComponent],
      providers: [
        { provide: ApiService, useValue: api },
        { provide: Router, useValue: jasmine.createSpyObj('Router', { navigate: Promise.resolve(true) }) },
        { provide: ActivatedRoute, useValue: { snapshot: { queryParamMap: convertToParamMap({}) } } },
        { provide: ProjectsStore, useValue: { load: jasmine.createSpy('load'), refresh: jasmine.createSpy('refresh'), publishWithApproval: jasmine.createSpy('publishWithApproval').and.resolveTo(null) } }
      ]
    }).compileComponents();

    fixture = TestBed.createComponent(ProjectWizardComponent);
    component = fixture.componentInstance;
    fixture.detectChanges();

    component.credentials.set([
      { id: 'cred-coolify', providerName: ProviderName.Coolify, label: 'Default', isValid: true },
      { id: 'cred-railway', providerName: ProviderName.Railway, label: 'Default', isValid: true }
    ]);
    component.selectedRepo.set({ fullName: 'tester/shop', private: false } as never);
    component.selectedBranch.set('main');
    component.step.set(3);
  });

  it('sends no requestedDatastores when the plan declares none and none were added', () => {
    plan(undefined, ProviderName.Coolify);

    component.deployFromPlan();

    expect('requestedDatastores' in sentPayload()).toBeFalse();
  });

  it('sends a declared MySQL, ticked by default, for a server on Coolify', () => {
    plan([mysql], ProviderName.Coolify);

    expect(fixture.nativeElement.querySelector('app-wizard-datastores')).not.toBeNull();
    component.deployFromPlan();

    expect(sentPayload()['requestedDatastores']).toEqual([
      { engine: DatastoreEngine.MySql, name: 'db', version: '8.0', declaredIn: 'docker-compose.yml' }
    ]);
  });

  it('sends no requestedDatastores when the server is not on Coolify', () => {
    plan([mysql], ProviderName.Railway);

    component.deployFromPlan();

    expect('requestedDatastores' in sentPayload()).toBeFalse();
  });
});

/**
 * A compose plan is one Coolify application hosting both halves. Applyat's first run (2026-12-10):
 * the hosting step still demanded "a Coolify app for your API", the only answer was the same compose
 * app, and the project came out with two targets deploying one application — the website target's
 * image step then replaced the compose file's web image.
 */
describe('ProjectWizardComponent compose plan hosting', () => {
  let fixture: ComponentFixture<ProjectWizardComponent>;
  let component: ProjectWizardComponent;
  let api: {
    listRepos: jasmine.Spy; getUploadAvailability: jasmine.Spy;
    getCredentials: jasmine.Spy;
    getEnvSchema: jasmine.Spy;
    createProjectFromPlan: jasmine.Spy;
    triggerDeployment: jasmine.Spy;
  };

  const website = { role: 'website', providerName: ProviderName.Coolify, rootDirectory: 'web', framework: 'angular' };
  const server = { role: 'server', providerName: ProviderName.Coolify, rootDirectory: '', serviceDirectory: 'src/Api', framework: 'dotnet' };

  beforeEach(async () => {
    api = {
      listRepos: jasmine.createSpy('listRepos').and.returnValue(of({ repos: [] })),
      getUploadAvailability: jasmine.createSpy('getUploadAvailability').and.returnValue(of({ available: false, maxArchiveBytes: 0 })),
      getCredentials: jasmine.createSpy('getCredentials').and.returnValue(of({ credentials: [] })),
      getEnvSchema: jasmine.createSpy('getEnvSchema').and.returnValue(of({ vars: [], inconclusive: false, searchedIn: [] })),
      createProjectFromPlan: jasmine.createSpy('createProjectFromPlan').and.returnValue(of({ id: 'project-1' })),
      triggerDeployment: jasmine.createSpy('triggerDeployment').and.returnValue(of({ deploymentId: 'dep-1' }))
    };

    await TestBed.configureTestingModule({
      imports: [ProjectWizardComponent],
      providers: [
        { provide: ApiService, useValue: api },
        { provide: Router, useValue: jasmine.createSpyObj('Router', { navigate: Promise.resolve(true) }) },
        { provide: ActivatedRoute, useValue: { snapshot: { queryParamMap: convertToParamMap({}) } } },
        { provide: ProjectsStore, useValue: { load: jasmine.createSpy('load'), refresh: jasmine.createSpy('refresh'), publishWithApproval: jasmine.createSpy('publishWithApproval').and.resolveTo(null) } }
      ]
    }).compileComponents();

    fixture = TestBed.createComponent(ProjectWizardComponent);
    component = fixture.componentInstance;
    fixture.detectChanges();

    component.credentials.set([{ id: 'cred-coolify', providerName: ProviderName.Coolify, label: 'Default', isValid: true }]);
    component.selectedRepo.set({ fullName: 'tester/applyat', private: false } as never);
    component.selectedBranch.set('main');
    component.deploymentPlan.set({
      parts: [website, server],
      confidence: 'high',
      plainSummary: '',
      planKind: DeploymentPlanKind.CoolifyCompose,
      detection: { source: DeploymentPlanSource.Detection, inconclusive: false, reasons: [], ambiguities: [], unsupported: [] }
    } as never);
    component.activePlanParts.set([website, server] as never);
    component.deploymentMode = 'coolify-fullstack';
    component.selectedCoolifyCredentialId = 'cred-coolify';
    component.selectedCoolifyWebsiteProjectId.set('compose-app');
  });

  it('lets the hosting step continue with the one compose app and no API app', () => {
    expect(component.canContinueFromHostingStep()).toBeTrue();
  });

  it('does not offer an API app picker', () => {
    component.step.set(4);
    fixture.detectChanges();

    expect(fixture.nativeElement.textContent).not.toContain('Your API on Coolify');
  });

  it('creates one target even when an API app was picked earlier', () => {
    component.selectedCoolifyServerProjectId.set('compose-app');

    component.deployFromPlan();

    const parts = api.createProjectFromPlan.calls.mostRecent().args[0]['parts'] as { role: string }[];
    expect(parts.map(part => part.role)).toEqual(['website']);
  });

  // Plan item 4.21: the first deploy goes through Publish, so files DeployAt writes are one approval
  // rather than a "not ready" error that sends the user to Fix setup and a pull request.
  it('publishes the new project through the one-approval publish', async () => {
    const store = TestBed.inject(ProjectsStore) as unknown as { publishWithApproval: jasmine.Spy };
    store.publishWithApproval.and.resolveTo({
      status: PublishStatus.Started, deploymentId: 'dep-9', filesToAdd: ['docker-compose.coolify.yml'], filesToFix: []
    });

    component.deployFromPlan();
    await fixture.whenStable();

    expect(store.publishWithApproval).toHaveBeenCalledOnceWith('project-1');
    expect(api.triggerDeployment).not.toHaveBeenCalled();
    expect(TestBed.inject(Router).navigate).toHaveBeenCalledWith(['/projects', 'project-1', 'deploy', 'dep-9']);
  });
});

/**
 * A plan with one part on Coolify (a server alone, a site alone). The FastAPI test app (2026-12-15): the
 * wizard created its Coolify app, kept the id where a one-app deploy keeps it, then looked for it only where a
 * two-app deploy keeps each half, found nothing, and stopped at "Hosting setup is incomplete." with the
 * Coolify app already made.
 */
describe('ProjectWizardComponent single-part Coolify plan', () => {
  let fixture: ComponentFixture<ProjectWizardComponent>;
  let component: ProjectWizardComponent;
  let api: {
    listRepos: jasmine.Spy; getUploadAvailability: jasmine.Spy; getCredentials: jasmine.Spy; getEnvSchema: jasmine.Spy; createProjectFromPlan: jasmine.Spy;
    setComposeEnvironment: jasmine.Spy; detectDatabaseRequirements: jasmine.Spy; scanDeploymentReadiness: jasmine.Spy;
  };

  beforeEach(async () => {
    api = {
      listRepos: jasmine.createSpy('listRepos').and.returnValue(of({ repos: [] })),
      getUploadAvailability: jasmine.createSpy('getUploadAvailability').and.returnValue(of({ available: false, maxArchiveBytes: 0 })),
      getCredentials: jasmine.createSpy('getCredentials').and.returnValue(of({ credentials: [] })),
      getEnvSchema: jasmine.createSpy('getEnvSchema').and.returnValue(of({ vars: [], inconclusive: false, searchedIn: [] })),
      createProjectFromPlan: jasmine.createSpy('createProjectFromPlan').and.returnValue(of({ id: 'project-1' })),
      setComposeEnvironment: jasmine.createSpy('setComposeEnvironment').and.returnValue(of({ applied: [] })),
      detectDatabaseRequirements: jasmine.createSpy('detectDatabaseRequirements').and.returnValue(of(null)),
      scanDeploymentReadiness: jasmine.createSpy('scanDeploymentReadiness').and.returnValue(of(null))
    };

    await TestBed.configureTestingModule({
      imports: [ProjectWizardComponent],
      providers: [
        { provide: ApiService, useValue: api },
        { provide: Router, useValue: jasmine.createSpyObj('Router', { navigate: Promise.resolve(true) }) },
        { provide: ActivatedRoute, useValue: { snapshot: { queryParamMap: convertToParamMap({}) } } },
        { provide: ProjectsStore, useValue: { load: jasmine.createSpy('load'), refresh: jasmine.createSpy('refresh'), publishWithApproval: jasmine.createSpy('publishWithApproval').and.resolveTo(null) } }
      ]
    }).compileComponents();

    fixture = TestBed.createComponent(ProjectWizardComponent);
    component = fixture.componentInstance;
    fixture.detectChanges();

    component.credentials.set([{ id: 'cred-coolify', providerName: ProviderName.Coolify, label: 'Default', isValid: true }]);
    component.selectedRepo.set({ fullName: 'tester/fastapi', private: false } as never);
    component.selectedBranch.set('main');
    component.deploymentMode = 'coolify';
    component.publishCoolify = true;
    component.selectedCoolifyCredentialId = 'cred-coolify';
    // Where creation keeps the app it made for a one-app deploy.
    component.selectedCoolifyProjectId.set('py-app');
  });

  for (const role of ['server', 'website'] as const) {
    it(`creates the project on the Coolify app made for a lone ${role}`, () => {
      const part = { role, providerName: ProviderName.Coolify, rootDirectory: '', framework: role === 'server' ? 'fastapi' : 'angular' };
      component.activePlanParts.set([part] as never);

      component.deployFromPlan();

      expect(component.error()).toBeNull();
      const parts = api.createProjectFromPlan.calls.mostRecent().args[0]['parts'] as { role: string; providerProjectId: string }[];
      expect(parts.map(p => [p.role, p.providerProjectId])).toEqual([[role, 'py-app']]);
    });
  }

  // A Go server that would not start without ADMIN_EMAIL and ADMIN_PASSWORD was deployed without being
  // asked for either: the settings step existed only for compose apps. It is asked now for any app with
  // a server, and a required setting left empty never stops the deploy -- it can be added afterwards.
  describe('settings the app needs', () => {
    const adminSettings = {
      vars: [
        { name: 'ADMIN_PASSWORD', isSecret: true, hasDefault: false, category: 'secret', sources: ['source'] },
        { name: 'ADMIN_EMAIL', isSecret: false, hasDefault: false, category: 'other', sources: ['source'] },
        { name: 'LOG_LEVEL', isSecret: false, hasDefault: true, defaultValue: 'info', category: 'other', sources: ['source'] }
      ],
      inconclusive: false,
      searchedIn: []
    };

    beforeEach(() => {
      const server = { role: 'server', providerName: ProviderName.Coolify, rootDirectory: '', framework: 'go' };
      component.deploymentPlan.set({ parts: [server], planKind: 'default' } as never);
      component.activePlanParts.set([server] as never);
      api.createProjectFromPlan.and.returnValue(of({
        id: 'project-1',
        targets: [{ id: 'target-server', providerName: 'coolify', credentialId: 'cred-coolify', providerProjectId: 'py-app', config: '{"role":"server"}' }]
      }));
    });

    it('asks for them before a lone server deploys', () => {
      api.getEnvSchema.and.returnValue(of(adminSettings));

      component.acceptDeploymentPlan();

      expect(component.showEnvStep()).toBeTrue();
      expect(component.requiredEnvVars().map(v => v.name)).toEqual(['ADMIN_PASSWORD', 'ADMIN_EMAIL']);
      expect(component.optionalEnvVars().map(v => v.name)).toEqual(['LOG_LEVEL']);
      expect(api.createProjectFromPlan).not.toHaveBeenCalled();
    });

    it('deploys with a required setting left empty, so it can be added afterwards', () => {
      api.getEnvSchema.and.returnValue(of(adminSettings));
      component.acceptDeploymentPlan();

      component.confirmEnvAndDeploy();

      expect(component.error()).toBeNull();
      expect(api.createProjectFromPlan).toHaveBeenCalled();
    });

    it('writes what was typed to the server', () => {
      api.getEnvSchema.and.returnValue(of(adminSettings));
      component.acceptDeploymentPlan();
      component.envValues['ADMIN_EMAIL'] = 'admin@example.com';

      component.confirmEnvAndDeploy();

      const setEnvironment = api.setComposeEnvironment;
      expect(setEnvironment).toHaveBeenCalled();
      const [projectId, variables, targetId] = setEnvironment.calls.mostRecent().args;
      expect(projectId).toBe('project-1');
      expect(targetId).toBe('target-server');
      expect((variables as { key: string }[]).map(v => v.key)).toContain('ADMIN_EMAIL');
    });

    it('goes straight to the deploy when the app declares no settings', () => {
      component.acceptDeploymentPlan();

      expect(component.showEnvStep()).toBeFalse();
      expect(api.createProjectFromPlan).toHaveBeenCalled();
    });

    // The Next.js test app's scan could not read its code (2026-12-15), and the wizard took "could not
    // look" for "needs nothing" and deployed without asking. It stops on the step, which says so.
    it('stops on the step when its scan could not look, rather than deploying', () => {
      api.getEnvSchema.and.returnValue(of({ vars: [], inconclusive: true, searchedIn: [] }));

      component.acceptDeploymentPlan();

      expect(component.showEnvStep()).toBeTrue();
      expect(api.createProjectFromPlan).not.toHaveBeenCalled();
    });
  });

  // The Next.js test app (2026-12-15) runs its own API routes and needs SESSION_SECRET, and it is one
  // website with no server: the settings step asked only apps with a server part, so it was never asked.
  describe('a website that renders on a server', () => {
    const sessionSecret = {
      vars: [{ name: 'SESSION_SECRET', isSecret: true, hasDefault: false, category: 'secret', sources: ['source'] }],
      inconclusive: false,
      searchedIn: []
    };

    function planWith(framework: string): void {
      const website = { role: 'website', providerName: ProviderName.Coolify, rootDirectory: '', framework };
      component.deploymentPlan.set({ parts: [website], planKind: 'coolify-single' } as never);
      component.activePlanParts.set([website] as never);
      api.createProjectFromPlan.and.returnValue(of({
        id: 'project-1',
        targets: [{ id: 'target-site', providerName: 'coolify', credentialId: 'cred-coolify', providerProjectId: 'py-app', config: `{"role":"website","framework":"${framework}"}` }]
      }));
      api.getEnvSchema.and.returnValue(of(sessionSecret));
    }

    it('is asked for the settings its code reads, and they go on the website', () => {
      planWith('next');

      component.acceptDeploymentPlan();
      expect(component.showEnvStep()).toBeTrue();
      component.envValues['SESSION_SECRET'] = 'generated';
      component.confirmEnvAndDeploy();

      expect(component.error()).toBeNull();
      expect(api.createProjectFromPlan).toHaveBeenCalled();
      const [, , targetId] = api.setComposeEnvironment.calls.mostRecent().args;
      expect(targetId).toBe('target-site');
    });

    it('is not asked when it only builds files', () => {
      planWith('vite');

      component.acceptDeploymentPlan();

      expect(component.showEnvStep()).toBeFalse();
      expect(api.getEnvSchema).not.toHaveBeenCalled();
    });
  });
});

/**
 * Creating a Coolify app with no project chosen among several used to go ahead with whatever the
 * select displayed — its first entry, which on Applyat's run (2026-12-10) was a live app's project.
 */
describe('ProjectWizardComponent Coolify project choice', () => {
  let component: ProjectWizardComponent;

  beforeEach(async () => {
    await TestBed.configureTestingModule({
      imports: [ProjectWizardComponent],
      providers: [
        {
          provide: ApiService,
          useValue: {
            listRepos: jasmine.createSpy('listRepos').and.returnValue(of({ repos: [] })),
            getUploadAvailability: jasmine.createSpy('getUploadAvailability').and.returnValue(of({ available: false, maxArchiveBytes: 0 })),
            getCredentials: jasmine.createSpy('getCredentials').and.returnValue(of({ credentials: [] }))
          }
        },
        { provide: Router, useValue: jasmine.createSpyObj('Router', { navigate: Promise.resolve(true) }) },
        { provide: ActivatedRoute, useValue: { snapshot: { queryParamMap: convertToParamMap({}) } } },
        { provide: ProjectsStore, useValue: { load: jasmine.createSpy('load'), refresh: jasmine.createSpy('refresh'), publishWithApproval: jasmine.createSpy('publishWithApproval').and.resolveTo(null) } }
      ]
    }).compileComponents();

    const fixture = TestBed.createComponent(ProjectWizardComponent);
    component = fixture.componentInstance;
    component.selectedRepo.set({ fullName: 'tester/applyat', private: false } as never);
    component.coolifyInfrastructure.set({
      projects: [{ id: 'live', name: 'live-app' }, { id: 'test', name: 'test' }],
      servers: [],
      githubApps: []
    } as never);
  });

  it('refuses to create an app until a project is chosen', () => {
    component.selectedCoolifyProjectUuid = '';

    expect(component.coolifyCreateBlockedReason()).toBe('Choose the Coolify project this app goes into.');
  });

  it('creates once a project is chosen', () => {
    component.selectedCoolifyProjectUuid = 'test';

    expect(component.coolifyCreateBlockedReason()).toBeNull();
  });
});

/**
 * 2026-12-15: with DeployAt's servers and the user's own Coolify both connected, the wizard silently
 * took the first connection; a test meant for DeployAt's servers went to the user's Coolify and failed.
 */
describe('ProjectWizardComponent where it runs', () => {
  let component: ProjectWizardComponent;
  let api: { [name: string]: jasmine.Spy };

  beforeEach(async () => {
    api = {
      listRepos: jasmine.createSpy('listRepos').and.returnValue(of({ repos: [] })),
      getUploadAvailability: jasmine.createSpy('getUploadAvailability').and.returnValue(of({ available: false, maxArchiveBytes: 0 })),
      getCredentials: jasmine.createSpy('getCredentials').and.returnValue(of({ credentials: [] })),
      getEnvSchema: jasmine.createSpy('getEnvSchema').and.returnValue(of({ vars: [], inconclusive: false, searchedIn: [] })),
      listCoolifyInfrastructure: jasmine.createSpy('listCoolifyInfrastructure').and.returnValue(
        of({ projects: [], servers: [{ id: 'srv', name: 'hetzner' }], githubApps: [], destinations: [] })),
      listCoolifyProjects: jasmine.createSpy('listCoolifyProjects').and.returnValue(of({ projects: [] })),
      listCoolifyProjectEnvironments: jasmine.createSpy('listCoolifyProjectEnvironments').and.returnValue(of({ environments: [] }))
    };

    await TestBed.configureTestingModule({
      imports: [ProjectWizardComponent],
      providers: [
        { provide: ApiService, useValue: api },
        { provide: Router, useValue: jasmine.createSpyObj('Router', { navigate: Promise.resolve(true) }) },
        { provide: ActivatedRoute, useValue: { snapshot: { queryParamMap: convertToParamMap({}) } } },
        { provide: ProjectsStore, useValue: { load: jasmine.createSpy('load'), refresh: jasmine.createSpy('refresh'), publishWithApproval: jasmine.createSpy('publishWithApproval').and.resolveTo(null) } }
      ]
    }).compileComponents();

    const fixture = TestBed.createComponent(ProjectWizardComponent);
    component = fixture.componentInstance;
    fixture.detectChanges();
    component.credentials.set([
      { id: 'own', providerName: ProviderName.Coolify, label: 'Homelab', isValid: true },
      { id: 'platform', providerName: ProviderName.Coolify, label: 'deployat:platform', isValid: true, isPlatform: true }
    ] as never);
    component.selectedRepo.set({ fullName: 'tester/notes', private: true } as never);
    component.selectedCoolifyCredentialId = 'own';
    component.selectedCoolifyServerUuid = 'own-server';
    component.selectedCoolifyGithubAppId = 'own-app';
  });

  it("names DeployAt's servers and the user's own Coolify apart", () => {
    expect(component.planConnections()).toEqual([
      { id: 'own', name: 'Homelab (your Coolify)' },
      { id: 'platform', name: "DeployAt's servers" }
    ]);
  });

  it('carries an uploaded project through the wizard as its repository', () => {
    component.selectUpload({
      id: 'u1', name: 'my-shop', repositoryFullName: '_uploads/u1', defaultBranch: 'main', commitSha: 'c',
      changed: true, fileCount: 3, secretFiles: [], skippedCount: 0, replacedChanges: []
    });

    expect(component.selectedRepo()).toEqual({ fullName: '_uploads/u1', defaultBranch: 'main', private: false });
    expect(component.projectName).toBe('my-shop');
    expect(component.requiresCoolifyGithubApp()).toBeFalse();
  });

  it("moves the plan onto DeployAt's servers and rereads that connection's servers and apps", () => {
    component.onPlanConnectionChange('platform');

    expect(component.selectedCoolifyCredentialId).toBe('platform');
    expect(component.usesPlatform()).toBeTrue();
    expect(api['listCoolifyInfrastructure']).toHaveBeenCalledWith('platform', 'tester/notes');
    expect(component.selectedCoolifyServerUuid).toBe('srv');
    expect(component.selectedCoolifyGithubAppId).not.toBe('own-app');
  });
});
