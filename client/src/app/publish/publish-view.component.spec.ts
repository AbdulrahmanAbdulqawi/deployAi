import { ComponentFixture, TestBed } from '@angular/core/testing';
import { ActivatedRoute, Router } from '@angular/router';
import { signal } from '@angular/core';
import { of } from 'rxjs';
import { ApiService } from '../core/services/api.service';
import { ToastService } from '../shared/ui/toast/toast.service';
import { DeploymentStore } from '../core/stores/deployment.store';
import { PublishViewComponent } from './publish-view.component';

describe('PublishViewComponent details visibility', () => {
  let fixture: ComponentFixture<PublishViewComponent>;
  let component: PublishViewComponent;

  const deployment = {
    id: 'dep-1',
    projectId: 'proj-1',
    branch: 'main',
    status: 'success',
    triggeredBy: 'user',
    targets: []
  };

  const project = {
    id: 'proj-1',
    name: 'Demo App',
    defaultBranch: 'main',
    githubRepoFullName: 'acme/demo',
    targets: []
  };

  let deploymentSignal: ReturnType<typeof signal<typeof deployment>>;

  beforeEach(async () => {
    deploymentSignal = signal(deployment);
    const store = {
      deployment: deploymentSignal,
      activity: signal([]),
      loading: signal(false),
      connectingLogs: signal(false),
      error: signal<string | null>(null),
      restoring: signal(false),
      canRestore: () => false,
      isComplete: () => true,
      overallStatus: () => 'success',
      deployProgress: () => null,
      load: jasmine.createSpy('load').and.resolveTo(undefined),
      unload: jasmine.createSpy('unload').and.resolveTo(undefined),
      restore: jasmine.createSpy('restore')
    };

    const api = jasmine.createSpyObj('ApiService', ['getProject', 'getEnvironmentSyncStatus']);
    api.getProject.and.returnValue(of(project));
    api.getEnvironmentSyncStatus.and.returnValue(of({ synced: false }));

    await TestBed.configureTestingModule({
      imports: [PublishViewComponent],
      providers: [
        { provide: DeploymentStore, useValue: store },
        { provide: ApiService, useValue: api },
        { provide: ToastService, useValue: { success: jasmine.createSpy('success'), error: jasmine.createSpy('error'), show: jasmine.createSpy('show') } },
        {
          provide: ActivatedRoute,
          useValue: { snapshot: { paramMap: { get: () => 'dep-1' } } }
        },
        { provide: Router, useValue: jasmine.createSpyObj('Router', ['navigate']) }
      ]
    }).compileComponents();

    fixture = TestBed.createComponent(PublishViewComponent);
    component = fixture.componentInstance;
    fixture.detectChanges();
  });

  it('hides build-log details by default for a successful deploy', () => {
    expect(component.showDetails()).toBeFalse();
  });

  it('toggleDetails() flips it back open and closed', () => {
    component.toggleDetails();
    expect(component.showDetails()).toBeTrue();

    component.toggleDetails();
    expect(component.showDetails()).toBeFalse();
  });

  // Plan item 4.30: a push that deployed nothing (D-B) read "Deployment incomplete", and one waiting on
  // the user's merge (D-C) would have too, both of which say something went wrong.
  it('heads a deployment that deployed nothing, or waits on the user, in words that are not a failure', () => {
    deploymentSignal.set({ ...deployment, status: 'skipped' });
    expect(component.phaseHeading()).toBe('Nothing to deploy');

    deploymentSignal.set({ ...deployment, status: 'waiting_for_you' });
    expect(component.phaseHeading()).toBe('Waiting for you');
  });
});

describe('PublishViewComponent deploy blocked by preflight (owner decision D-I)', () => {
  let fixture: ComponentFixture<PublishViewComponent>;
  let triggerDeployment: jasmine.Spy;
  let router: jasmine.SpyObj<Router>;

  const blockedSummary = 'DeployAt stopped this update before building it, because it is certain to fail.';
  const blockedLine = 'Stopped before building: two migrations share the id 20240101120000 (api/Migrations/a.cs, api/Migrations/b.cs).';

  function setUp(reason: string | null) {
    const deployment = {
      id: 'dep-1',
      projectId: 'proj-1',
      branch: 'main',
      status: 'failed',
      triggeredBy: 'user',
      targets: [
        {
          id: 'tgt-1',
          deployTargetId: 'dt-1',
          providerName: 'coolify',
          role: 'server',
          status: 'failed',
          failureAnalysis: {
            category: 'unknown',
            reason,
            summary: blockedSummary,
            errorExcerpt: blockedLine,
            referencedFiles: [],
            canRequestClaudeFix: false
          }
        }
      ]
    };

    const store = {
      deployment: signal(deployment),
      activity: signal([]),
      loading: signal(false),
      connectingLogs: signal(false),
      error: signal<string | null>(null),
      restoring: signal(false),
      canRestore: () => false,
      isComplete: () => true,
      overallStatus: () => 'failed',
      deployProgress: () => null,
      load: jasmine.createSpy('load').and.resolveTo(undefined),
      unload: jasmine.createSpy('unload').and.resolveTo(undefined),
      restore: jasmine.createSpy('restore')
    };

    const api = jasmine.createSpyObj('ApiService', ['getProject', 'getEnvironmentSyncStatus', 'triggerDeployment']);
    triggerDeployment = api.triggerDeployment;
    api.getProject.and.returnValue(of({ id: 'proj-1', name: 'Demo App', defaultBranch: 'main', githubRepoFullName: 'acme/demo', targets: [] }));
    api.getEnvironmentSyncStatus.and.returnValue(of({ synced: false }));
    api.triggerDeployment.and.returnValue(of({ deploymentId: 'dep-2', status: 'pending', targets: [] }));
    router = jasmine.createSpyObj('Router', ['navigate']);

    TestBed.configureTestingModule({
      imports: [PublishViewComponent],
      providers: [
        { provide: DeploymentStore, useValue: store },
        { provide: ApiService, useValue: api },
        { provide: ToastService, useValue: { success: jasmine.createSpy('success'), error: jasmine.createSpy('error'), show: jasmine.createSpy('show') } },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'dep-1' } } } },
        { provide: Router, useValue: router }
      ]
    });
    fixture = TestBed.createComponent(PublishViewComponent);
    fixture.detectChanges();
  }

  function deployAnywayButton(): HTMLButtonElement | undefined {
    return Array.from(fixture.nativeElement.querySelectorAll('button') as NodeListOf<HTMLButtonElement>)
      .find(button => (button.textContent ?? '').includes('Deploy anyway'));
  }

  it('shows why the deploy was stopped, and re-triggers it with the override when asked', () => {
    setUp('preflight_blocked');

    const text = fixture.nativeElement.textContent as string;
    expect(text).toContain(blockedSummary);
    expect(text).toContain(blockedLine);

    const button = deployAnywayButton();
    expect(button).withContext('a Deploy anyway button').toBeDefined();
    button!.click();

    expect(triggerDeployment).toHaveBeenCalledOnceWith('proj-1', 'main', true);
    expect(router.navigate).toHaveBeenCalledWith(['/projects', 'proj-1', 'deploy', 'dep-2']);
  });

  it('offers no Deploy anyway for a failure DeployAt did not stop', () => {
    setUp('code_build');

    expect(deployAnywayButton()).toBeUndefined();
  });
});
