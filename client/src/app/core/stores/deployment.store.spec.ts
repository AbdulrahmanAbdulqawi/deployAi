import { TestBed, discardPeriodicTasks, fakeAsync, tick } from '@angular/core/testing';
import { of, throwError } from 'rxjs';
import { ApiService } from '../services/api.service';
import { DeploymentEventHandlers, SignalRService } from '../services/signalr.service';
import { DeploymentDetail, DeploymentStatus, ReleaseFailureReason, RestoreTargetStatus } from '../models/api.models';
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

describe('DeploymentStore while a publish runs', () => {
  const website = { id: 't-web', deployTargetId: 'app-web', providerName: 'coolify', role: 'website', status: 'in_progress' };
  const server = { id: 't-api', deployTargetId: 'app-api', providerName: 'coolify', role: 'server', status: 'in_progress' };
  const running: DeploymentDetail = { id: 'dep-1', projectId: 'p1', branch: 'main', status: 'in_progress', targets: [website, server] };
  let api: jasmine.SpyObj<ApiService>;
  let signalR: jasmine.SpyObj<SignalRService>;
  let handlers: DeploymentEventHandlers;
  let store: DeploymentStore;

  beforeEach(() => {
    api = jasmine.createSpyObj<ApiService>('ApiService', ['getDeployment', 'getDeploymentLogs']);
    api.getDeployment.and.returnValue(of(running));
    api.getDeploymentLogs.and.returnValue(of({ logs: [] }));
    signalR = jasmine.createSpyObj<SignalRService>('SignalRService', ['connect', 'joinDeployment', 'leaveDeployment']);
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
  });

  // Both parts say "coolify", so the first to go online used to mark the other online too.
  it('moves only the part an update is about', fakeAsync(() => {
    void store.load('dep-1');
    tick();

    handlers.onStatusChanged?.('dep-1', 'coolify', 'success', 't-web');

    expect(store.deployment()!.targets.map(t => t.status)).toEqual(['success', 'in_progress']);
    discardPeriodicTasks();
  }));

  it('still understands an API that does not say which part', fakeAsync(() => {
    void store.load('dep-1');
    tick();

    handlers.onStatusChanged?.('dep-1', 'coolify', 'success');

    expect(store.deployment()!.targets.every(t => t.status === 'success')).toBeTrue();
    discardPeriodicTasks();
  }));

  // A network that blocks the live connection left the page on "In progress" for good.
  it('reaches the end by asking when there are no live updates, then stops asking', fakeAsync(() => {
    signalR.connect.and.rejectWith(new Error('blocked'));
    void store.load('dep-1');
    tick();
    expect(store.isComplete()).toBeFalse();

    api.getDeployment.and.returnValue(of({ ...running, status: 'success' }));
    tick(5000);
    expect(store.isComplete()).toBeTrue();

    const asked = api.getDeployment.calls.count();
    tick(60_000);
    expect(api.getDeployment.calls.count()).toBe(asked);
  }));

  it('does not repeat a line that arrives live and again with the whole log', fakeAsync(() => {
    void store.load('dep-1');
    tick();
    const line = { targetId: 't-web', providerName: 'coolify', sequence: 4, line: 'Building' };
    handlers.onLogLine?.('dep-1', 'coolify', 4, 'Building', 't-web');
    api.getDeployment.and.returnValue(of({ ...running, status: 'success' }));
    api.getDeploymentLogs.and.returnValue(of({ logs: [{ ...line, loggedAt: '2026-12-18T10:00:00Z' }] }));

    handlers.onCompleted?.('dep-1', 'success');

    expect(store.activity().map(l => l.line)).toEqual(['Building']);
  }));

  it('treats a publish that was stopped as finished', fakeAsync(() => {
    api.getDeployment.and.returnValue(of({ ...running, status: DeploymentStatus.Cancelled }));
    void store.load('dep-1');
    tick();

    expect(store.isComplete()).toBeTrue();
  }));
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
    expect(message).toContain('Settings you changed since then go back too.');
    expect(message).toContain('Changes a newer version made to your database are not undone.\nNew changes are not published by themselves until you turn that back on.');
    expect(api.restoreDeployment).toHaveBeenCalledOnceWith('dep-9');
  });

  it('on Coolify, restores nothing when declined', async () => {
    await loadFailedOn('coolify');
    confirm.ask.and.resolveTo(false);

    await store.restore();

    expect(api.restoreDeployment).not.toHaveBeenCalled();
  });

  // It used to land in the page's own error, which took the whole publish off the screen.
  it('reports a refused restore without touching the page', async () => {
    await loadFailedOn('vercel');
    api.restoreDeployment.and.returnValue(throwError(() => ({ error: { error: { message: 'Nothing to go back to.' } } })));

    expect(await store.restore()).toEqual({ worked: false, message: 'Nothing to go back to.' });

    expect(store.error()).toBeNull();
    expect(store.deployment()!.status).toBe('failed');
  });

  it('does not call it done when no part could be put back', async () => {
    await loadFailedOn('vercel');
    api.restoreDeployment.and.returnValue(of({
      deploymentId: 'dep-9', status: 'failed',
      targets: [{ providerName: 'vercel', status: RestoreTargetStatus.Skipped, message: 'No previous version found.' }]
    }));

    expect(await store.restore()).toEqual({ worked: false, message: 'No previous version found.' });
  });

  it('on Vercel, restores without asking', async () => {
    await loadFailedOn('vercel');

    await store.restore();

    expect(confirm.ask).not.toHaveBeenCalled();
    expect(api.restoreDeployment).toHaveBeenCalledOnceWith('dep-9');
  });
});
