import { ComponentFixture, TestBed } from '@angular/core/testing';
import { ActivatedRoute, Router, convertToParamMap } from '@angular/router';
import { of } from 'rxjs';
import {
  DeclaredProcessKind,
  DeploymentPlanDeclaredProcess,
  DeploymentPlanKind,
  DeploymentPlanSource,
  ProviderName
} from '../core/models/api.models';
import { ApiService } from '../core/services/api.service';
import { ProjectsStore } from '../core/stores/projects.store';
import { ProjectWizardComponent } from './project-wizard.component';

/**
 * Workers and cron jobs a repository declares are listed by the plan (plan item 3.26) and run only
 * once the user confirms them (3.28). A declaration is not consent: a Procfile line someone left
 * behind, or a nightly job meant for another environment, would otherwise start running against
 * production the moment the project is created. So every row starts unchecked, and only the rows
 * the user ticks reach the create-from-plan request.
 */
describe('ProjectWizardComponent declared processes', () => {
  let fixture: ComponentFixture<ProjectWizardComponent>;
  let component: ProjectWizardComponent;
  let api: {
    listRepos: jasmine.Spy;
    getUploadAvailability: jasmine.Spy;
    getCredentials: jasmine.Spy;
    getEnvSchema: jasmine.Spy;
    createProjectFromPlan: jasmine.Spy;
    triggerDeployment: jasmine.Spy;
  };

  const worker: DeploymentPlanDeclaredProcess = {
    unitPath: 'backend',
    name: 'queue',
    kind: DeclaredProcessKind.Worker,
    command: 'node worker.js',
    schedule: null,
    declaredIn: 'backend/Procfile',
    schedulable: true
  };
  const nightly: DeploymentPlanDeclaredProcess = {
    unitPath: 'backend',
    name: 'nightly-report',
    kind: DeclaredProcessKind.Cron,
    command: 'node report.js',
    schedule: '0 3 * * *',
    declaredIn: 'backend/crontab',
    schedulable: true
  };
  const unscheduled: DeploymentPlanDeclaredProcess = {
    unitPath: 'backend',
    name: 'cleanup',
    kind: DeclaredProcessKind.Cron,
    command: 'node cleanup.js',
    schedule: null,
    declaredIn: 'backend/package.json',
    schedulable: false
  };

  const plan = (
    declaredProcesses: DeploymentPlanDeclaredProcess[] | undefined,
    serverProvider: ProviderName = ProviderName.Coolify
  ) => {
    const server = {
      role: 'server',
      providerName: serverProvider,
      rootDirectory: 'backend',
      framework: 'node'
    };
    component.deploymentPlan.set({
      parts: [server],
      confidence: 'high',
      plainSummary: '',
      planKind: serverProvider === ProviderName.Coolify ? DeploymentPlanKind.CoolifySingle : DeploymentPlanKind.Default,
      detection: {
        source: DeploymentPlanSource.Detection,
        inconclusive: false,
        reasons: [],
        ambiguities: [],
        unsupported: [],
        ...(declaredProcesses === undefined ? {} : { declaredProcesses })
      }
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

  const section = (): HTMLElement | null =>
    fixture.nativeElement.querySelector('.wizard__processes');

  const rows = (): HTMLElement[] =>
    Array.from(fixture.nativeElement.querySelectorAll('.wizard__process')) as HTMLElement[];

  const checkboxFor = (name: string): HTMLInputElement => {
    const row = rows().find(r => r.textContent?.includes(name));
    expect(row).withContext(`a row for ${name}`).toBeTruthy();
    return row!.querySelector('input[type="checkbox"]') as HTMLInputElement;
  };

  const tick = (name: string) => {
    checkboxFor(name).click();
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
        { provide: ProjectsStore, useValue: { load: jasmine.createSpy('load'), refresh: jasmine.createSpy('refresh') } }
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

  it('shows no section, and sends no field, when the plan declares no processes', () => {
    plan(undefined);

    expect(section()).toBeNull();

    component.deployFromPlan();
    expect('confirmedProcesses' in sentPayload()).toBeFalse();
  });

  it('lists each declared process unchecked, with its file, command and schedule', () => {
    plan([worker, nightly]);

    expect(section()).not.toBeNull();
    const text = section()!.textContent ?? '';
    expect(text).toContain('Background workers and scheduled jobs found in your repository');
    expect(text).toContain('backend/Procfile');
    expect(text).toContain('node worker.js');
    expect(text).toContain('0 3 * * *');
    expect(text).toContain('You can confirm these later in Settings, Services');
    expect(rows().length).toBe(2);
    expect(checkboxFor('queue').checked).toBeFalse();
    expect(checkboxFor('nightly-report').checked).toBeFalse();

    component.deployFromPlan();
    expect('confirmedProcesses' in sentPayload()).toBeFalse();
  });

  it('sends exactly the processes the user ticked, with their kinds', () => {
    plan([worker, nightly, { ...worker, name: 'mailer', command: 'node mailer.js' }]);

    tick('queue');
    tick('nightly-report');
    component.deployFromPlan();

    expect(sentPayload()['confirmedProcesses']).toEqual([
      { unitPath: 'backend', name: 'queue', kind: DeclaredProcessKind.Worker },
      { unitPath: 'backend', name: 'nightly-report', kind: DeclaredProcessKind.Cron }
    ]);
  });

  it('sends nothing for a row ticked and then unticked', () => {
    plan([worker]);

    tick('queue');
    tick('queue');
    component.deployFromPlan();

    expect('confirmedProcesses' in sentPayload()).toBeFalse();
  });

  it('does not send a tick for a process the current plan no longer lists', () => {
    plan([worker, nightly]);
    tick('queue');
    tick('nightly-report');

    // The repository changed and the plan was read again: only the cron job is still declared.
    plan([nightly]);
    component.deployFromPlan();

    expect(sentPayload()['confirmedProcesses']).toEqual([
      { unitPath: 'backend', name: 'nightly-report', kind: DeclaredProcessKind.Cron }
    ]);
  });

  it('clears every tick when the plan is reloaded', () => {
    plan([worker]);
    tick('queue');

    spyOn(component, 'loadDeploymentPlan');
    component.enterPartsStep();
    plan([worker]);

    expect(checkboxFor('queue').checked).toBeFalse();
    component.deployFromPlan();
    expect('confirmedProcesses' in sentPayload()).toBeFalse();
  });

  it('disables a job declared without a schedule, and says where to add one', () => {
    plan([unscheduled, worker]);

    expect(checkboxFor('cleanup').disabled).toBeTrue();
    expect(checkboxFor('queue').disabled).toBeFalse();
    expect(section()!.textContent).toContain('Add a schedule in backend/package.json to run it as a cron job');
  });

  it('disables every row on a plan with no server on Coolify, and sends none', () => {
    plan([worker, nightly], ProviderName.Railway);

    expect(section()!.textContent).toContain('Workers and cron jobs run only on Coolify for now');
    expect(checkboxFor('queue').disabled).toBeTrue();
    expect(checkboxFor('nightly-report').disabled).toBeTrue();

    component.deployFromPlan();
    expect('confirmedProcesses' in sentPayload()).toBeFalse();
  });
});
