import { TestBed } from '@angular/core/testing';
import { of } from 'rxjs';
import { ApiService } from '../services/api.service';
import { DeploymentEventHandlers, SignalRService } from '../services/signalr.service';
import { DeploymentDetail, DeploymentStatus, ReleaseFailureReason } from '../models/api.models';
import { DeploymentStore } from './deployment.store';
import { ProjectsStore } from './projects.store';
import { ConfirmService } from '../../shared/ui/confirm/confirm.service';

describe('DeploymentStore', () => {
  const deploymentId = 'dep-1';
  const targetId = 'target-1';
  let handlers: DeploymentEventHandlers;
  let store: DeploymentStore;

  const detail: DeploymentDetail = {
    id: deploymentId,
    projectId: 'project-1',
    branch: 'main',
    status: 'in_progress',
    targets: [{ id: targetId, deployTargetId: 'app-1', providerName: 'coolify', role: 'server', status: 'in_progress' }]
  };

  beforeEach(async () => {
    const api = jasmine.createSpyObj<ApiService>('ApiService', ['getDeployment', 'getDeploymentLogs']);
    api.getDeployment.and.returnValue(of(detail));
    api.getDeploymentLogs.and.returnValue(of({ logs: [] }));

    const signalR = jasmine.createSpyObj<SignalRService>('SignalRService', ['connect', 'joinDeployment', 'leaveDeployment']);
    signalR.connect.and.callFake(async (h: DeploymentEventHandlers) => {
      handlers = h;
    });
    signalR.joinDeployment.and.resolveTo();
    signalR.leaveDeployment.and.resolveTo();

    TestBed.configureTestingModule({
      providers: [
        DeploymentStore,
        { provide: ApiService, useValue: api },
        { provide: SignalRService, useValue: signalR },
        { provide: ProjectsStore, useValue: jasmine.createSpyObj('ProjectsStore', ['updateProjectDeployment']) }
      ]
    });
    store = TestBed.inject(DeploymentStore);
    await store.load(deploymentId);
  });

  // Plan item 2.18: the live broadcast now carries why the release did not go live. The store copied
  // every other field and dropped it, so the dashboard learned "migration failed" only on reload.
  it('copies the release failure reason from a live failure analysis onto the target', () => {
    const analysis = {
      category: 'unknown',
      reason: ReleaseFailureReason.MigrationFailed,
      summary: 'The new version did not go live: its database migrations failed.',
      referencedFiles: [],
      canRequestClaudeFix: false
    };

    handlers.onFailureAnalysisReady?.(deploymentId, targetId, 'coolify', analysis);

    const target = store.deployment()!.targets.find(t => t.id === targetId)!;
    expect(target.failureAnalysis?.reason).toBe(ReleaseFailureReason.MigrationFailed);
    expect(target.failureAnalysis?.summary).toBe(analysis.summary);
  });

  it('leaves the reason null when the broadcast carries none', () => {
    const analysis = {
      category: 'unknown',
      summary: 'Something went wrong.',
      referencedFiles: [],
      canRequestClaudeFix: false
    };

    handlers.onFailureAnalysisReady?.(deploymentId, targetId, 'coolify', analysis);

    const target = store.deployment()!.targets.find(t => t.id === targetId)!;
    expect(target.failureAnalysis?.reason ?? null).toBeNull();
  });

  // Plan item 4.30: a push that deployed nothing (D-B) and a deployment waiting on the user (D-C) are both
  // finished. The page kept them "In progress" forever, with a spinner for a run that never starts.
  it('treats a deployment with nothing to deploy, or waiting on the user, as finished', () => {
    store.deployment.set({ ...detail, status: DeploymentStatus.Skipped });
    expect(store.isComplete()).toBeTrue();

    store.deployment.set({ ...detail, status: DeploymentStatus.WaitingForYou });
    expect(store.isComplete()).toBeTrue();
    expect(store.canRestore()).toBeFalse();
  });
});

/**
 * Plan item 4.39: the deployment page's "Restore version" goes back through the release rollback on
 * Coolify, which undoes newer settings and holds pushes, so it asks first with the same warning as
 * Activity. Railway and Vercel restore as before.
 */
describe('DeploymentStore restore', () => {
  let api: jasmine.SpyObj<ApiService>;
  let confirm: jasmine.SpyObj<ConfirmService>;
  let store: DeploymentStore;

  async function loadFailedOn(providerName: string): Promise<void> {
    const failed: DeploymentDetail = {
      id: 'dep-9',
      projectId: 'project-1',
      branch: 'main',
      status: DeploymentStatus.Failed,
      targets: [{ id: 't-9', deployTargetId: 'app-9', providerName, role: 'server', status: DeploymentStatus.Failed }]
    };
    api = jasmine.createSpyObj<ApiService>('ApiService', ['getDeployment', 'getDeploymentLogs', 'restoreDeployment']);
    api.getDeployment.and.returnValue(of(failed));
    api.getDeploymentLogs.and.returnValue(of({ logs: [] }));
    api.restoreDeployment.and.returnValue(of({ deploymentId: 'dep-9', status: 'partial', targets: [] }));
    confirm = jasmine.createSpyObj<ConfirmService>('ConfirmService', ['ask']);
    confirm.ask.and.resolveTo(true);
    const signalR = jasmine.createSpyObj<SignalRService>('SignalRService', ['connect', 'joinDeployment', 'leaveDeployment']);
    signalR.connect.and.resolveTo();
    signalR.joinDeployment.and.resolveTo();
    signalR.leaveDeployment.and.resolveTo();
    TestBed.configureTestingModule({
      providers: [
        DeploymentStore,
        { provide: ApiService, useValue: api },
        { provide: SignalRService, useValue: signalR },
        { provide: ConfirmService, useValue: confirm },
        { provide: ProjectsStore, useValue: jasmine.createSpyObj('ProjectsStore', ['updateProjectDeployment']) }
      ]
    });
    store = TestBed.inject(DeploymentStore);
    await store.load('dep-9');
  }

  it('on Coolify, asks with the go-back warning before restoring', async () => {
    await loadFailedOn('coolify');

    await store.restore();

    expect(confirm.ask).toHaveBeenCalledTimes(1);
    const message = confirm.ask.calls.mostRecent().args[0].message;
    expect(message).toContain('Setting changes made since then are undone.');
    expect(message).toContain('Database migrations are not undone. New pushes will be held until you resume.');
    expect(api.restoreDeployment).toHaveBeenCalledOnceWith('dep-9');
  });

  it('on Coolify, restores nothing when declined', async () => {
    await loadFailedOn('coolify');
    confirm.ask.and.resolveTo(false);

    await store.restore();

    expect(api.restoreDeployment).not.toHaveBeenCalled();
  });

  it('on Vercel, restores without asking', async () => {
    await loadFailedOn('vercel');

    await store.restore();

    expect(confirm.ask).not.toHaveBeenCalled();
    expect(api.restoreDeployment).toHaveBeenCalledOnceWith('dep-9');
  });
});
