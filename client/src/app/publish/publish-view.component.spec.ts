import { ComponentFixture, TestBed } from '@angular/core/testing';
import { computed, signal } from '@angular/core';
import { ActivatedRoute, ParamMap, Router, convertToParamMap, provideRouter } from '@angular/router';
import { BehaviorSubject, of, throwError } from 'rxjs';
import { DeploymentDetail, DeploymentStatus, ReleaseFailureReason } from '../core/models/api.models';
import { ApiService } from '../core/services/api.service';
import { DeploymentStore } from '../core/stores/deployment.store';
import { ProjectsStore } from '../core/stores/projects.store';
import { ActivityLine } from '../shared/live-log-panel/live-log-panel.component';
import { ToastService } from '../shared/ui/toast/toast.service';
import { PublishViewComponent } from './publish-view.component';

type Target = DeploymentDetail['targets'][number];

/** An API answer with only the fields the page reads. */
const answer = <T>(value: object) => of(value as T);

describe('PublishViewComponent', () => {
  let fixture: ComponentFixture<PublishViewComponent>;
  let api: jasmine.SpyObj<ApiService>;
  let toast: jasmine.SpyObj<ToastService>;
  let projects: { deployingProjectId: ReturnType<typeof signal<string | null>>; triggerDeploy: jasmine.Spy };
  let params: BehaviorSubject<ParamMap>;
  let navigate: jasmine.Spy;

  const deployment = signal<DeploymentDetail | null>(null);
  const activity = signal<ActivityLine[]>([]);
  const error = signal<string | null>(null);
  const finished = computed(() => {
    const status = deployment()?.status;
    return !!status && status !== DeploymentStatus.Pending && status !== DeploymentStatus.InProgress;
  });
  const store = {
    deployment,
    activity,
    error,
    loading: signal(false),
    connectingLogs: signal(false),
    restoring: signal(false),
    isComplete: finished,
    canRestore: () => ['failed', 'partial'].includes(deployment()?.status ?? ''),
    load: jasmine.createSpy('load').and.resolveTo(undefined),
    unload: jasmine.createSpy('unload').and.resolveTo(undefined),
    restore: jasmine.createSpy('restore')
  };

  const target = (role: string, status: string, more: Partial<Target> = {}): Target => ({
    id: `t-${role}`,
    deployTargetId: `app-${role}`,
    providerName: 'coolify',
    role,
    status,
    ...more
  });
  const failedBy = (reason: ReleaseFailureReason | null, more: object = {}): Partial<Target> => ({
    failureAnalysis: { category: 'unknown', reason, summary: 'The server said this.', referencedFiles: [], canRequestClaudeFix: false, ...more }
  });
  const publish = (status: string, targets: Target[]): DeploymentDetail => ({
    id: 'dep-2', projectId: 'p1', branch: 'main', status, targets, completedAt: new Date().toISOString(), durationSeconds: 125
  });
  const history = <T>(older: object[], hasMore = false) =>
    answer<T>({ deployments: [{ id: 'dep-2', branch: 'main', status: 'failed', targets: [] }, ...older], page: 1, hasMore });
  const worked = { id: 'dep-1', branch: 'main', status: 'success', completedAt: new Date(Date.now() - 3 * 86_400_000).toISOString(), targets: [] };

  function show(current: DeploymentDetail | null): void {
    deployment.set(current);
    fixture = TestBed.createComponent(PublishViewComponent);
    fixture.detectChanges();
    fixture.detectChanges();
  }

  const text = () => (fixture.nativeElement as HTMLElement).textContent!.replace(/\s+/g, ' ');
  const button = (label: string) =>
    Array.from((fixture.nativeElement as HTMLElement).querySelectorAll('button')).find((b) => b.textContent!.includes(label));
  const sign = () => (fixture.nativeElement as HTMLElement).querySelector('app-shop-front .word')?.textContent;

  beforeEach(() => {
    deployment.set(null);
    activity.set([]);
    error.set(null);
    store.load.calls.reset();
    store.restore.calls.reset();
    params = new BehaviorSubject(convertToParamMap({ deploymentId: 'dep-2' }));
    api = jasmine.createSpyObj<ApiService>('ApiService', [
      'getProject', 'getEnvironmentSyncStatus', 'listDeployments', 'triggerDeployment', 'redeployDeployTarget', 'syncEnvironmentUrls'
    ]);
    api.getProject.and.returnValue(answer({ id: 'p1', name: 'Anna’s Flowers', defaultBranch: 'main', githubRepoFullName: 'anna/flowers', targets: [] }));
    api.getEnvironmentSyncStatus.and.returnValue(answer({ synced: false }));
    api.listDeployments.and.returnValue(history([worked]));
    api.triggerDeployment.and.returnValue(answer({ deploymentId: 'dep-3', status: 'pending', targets: [] }));
    api.redeployDeployTarget.and.returnValue(answer({ deploymentId: 'dep-3', status: 'pending', targets: [] }));
    toast = jasmine.createSpyObj<ToastService>('ToastService', ['success', 'error', 'show']);
    projects = { deployingProjectId: signal<string | null>(null), triggerDeploy: jasmine.createSpy('triggerDeploy').and.resolveTo() };

    TestBed.configureTestingModule({
      imports: [PublishViewComponent],
      providers: [
        provideRouter([]),
        { provide: DeploymentStore, useValue: store },
        { provide: ProjectsStore, useValue: projects },
        { provide: ApiService, useValue: api },
        { provide: ToastService, useValue: toast },
        { provide: ActivatedRoute, useValue: { paramMap: params, snapshot: { paramMap: params.value } } }
      ]
    });
    navigate = spyOn(TestBed.inject(Router), 'navigate').and.resolveTo(true);
  });

  // "Try again" goes to this same page with another id. The page read the id once, so it went on showing
  // the publish that had failed while the new one ran out of sight.
  it('moves on to the new publish when the address changes to it', () => {
    show(publish('failed', [target('server', 'failed')]));
    expect(store.load).toHaveBeenCalledOnceWith('dep-2');

    params.next(convertToParamMap({ deploymentId: 'dep-3' }));

    expect(store.load).toHaveBeenCalledWith('dep-3');
  });

  it('says an app is online and gives the website’s address, not the server’s', () => {
    show(publish('success', [
      target('server', 'success', { deployUrl: 'https://api.flowers.example' }),
      target('website', 'success', { deployUrl: 'https://flowers.example' })
    ]));

    expect(text()).toContain('Anna’s Flowers is online.');
    expect(sign()).toBe('OPEN');
    expect(fixture.nativeElement.querySelector('.front__address').getAttribute('href')).toBe('https://flowers.example');
    expect(text()).toContain('Took 2 minutes');
  });

  it('does not promise an address to an app that has none', () => {
    show(publish('success', [target('worker', 'success')]));

    expect(text()).toContain('It has no address to open.');
    expect(text()).not.toContain('address to share');
    expect(button('Copy address')).toBeUndefined();
  });

  // A website and a server on one Coolify were both "Your Coolify app", with each other's log lines.
  it('names two parts on one provider by what they do, each with its own steps', () => {
    activity.set([
      { targetId: 't-website', providerName: 'coolify', sequence: 1, line: 'built the pages' },
      { targetId: 't-server', providerName: 'coolify', sequence: 1, line: 'started the server' }
    ]);
    show(publish('success', [target('website', 'success'), target('server', 'success')]));

    const rows = Array.from((fixture.nativeElement as HTMLElement).querySelectorAll('.parts > li'));
    expect(rows.map((row) => row.querySelector('b')!.textContent)).toEqual(['Website', 'Server']);
    expect(rows[0].textContent).toContain('built the pages');
    expect(rows[0].textContent).not.toContain('started the server');
  });

  it('shows how far each part has come while it runs', () => {
    show({
      ...publish('in_progress', [
        target('website', 'in_progress', { stage: 'building' as never }),
        target('server', 'pending')
      ]),
      completedAt: undefined
    });

    expect(text()).toContain('Putting Anna’s Flowers online.');
    expect(sign()).toBe('SOON');
    const now = Array.from((fixture.nativeElement as HTMLElement).querySelectorAll('[aria-current="step"]'));
    expect(now.map((step) => step.textContent)).toEqual(['Building it']);
    expect(text()).toContain('Waiting its turn');
  });

  describe('when it did not work', () => {
    it('says the old version is still up when the new one never got built, and does not offer to go back to it', () => {
      show(publish('failed', [target('server', 'failed', failedBy(ReleaseFailureReason.CodeBuild))]));

      expect(text()).toContain('Your visitors still get the version from 3 days ago.');
      expect(sign()).toBe('OPEN');
      expect(button('Go back')).toBeUndefined();
    });

    it('does not claim the old version is up when the new one may have replaced it, and offers to go back', async () => {
      show(publish('failed', [target('server', 'failed', failedBy(ReleaseFailureReason.CrashLoop))]));

      expect(text()).toContain('The last one that worked is the version from 3 days ago. You can go back to it.');
      expect(text()).toContain('The new version crashed every time it started.');
      expect(sign()).toBe('?');

      store.restore.and.resolveTo({ worked: true, message: 'Going back.' });
      button('Go back')!.click();
      await fixture.whenStable();
      expect(toast.success).toHaveBeenCalledWith('Going back.');
      expect(navigate).toHaveBeenCalledWith(['/projects', 'p1']);
    });

    // An old failed publish offered to go back to the version before it, from an app that had moved on.
    it('offers no way back from an old publish, and says there has been a newer one', () => {
      const failed = publish('failed', [target('server', 'failed', failedBy(ReleaseFailureReason.CrashLoop))]);
      const list = (newer: string) =>
        of({ deployments: [{ id: 'newer', branch: 'main', status: newer, targets: [] }, { ...failed }, { id: 'old', branch: 'main', status: 'success', targets: [] }], page: 1, hasMore: false });
      api.listDeployments.and.returnValue(list('success') as never);
      show(failed);

      expect(text()).toContain('You have published again since then.');
      expect(button('Go back')).toBeUndefined();
    });

    it('still offers a way back when all that came after had nothing new to publish', () => {
      const failed = publish('failed', [target('server', 'failed', failedBy(ReleaseFailureReason.CrashLoop))]);
      api.listDeployments.and.returnValue(
        of({ deployments: [{ id: 'newer', branch: 'main', status: 'skipped', targets: [] }, { ...failed }, { id: 'old', branch: 'main', status: 'success', targets: [] }], page: 1, hasMore: false }) as never
      );
      show(failed);

      expect(button('Go back')).toBeDefined();
    });

    // "You can restore your last working version at any time" showed on an app that had never worked.
    it('offers no way back when nothing ever worked', () => {
      api.listDeployments.and.returnValue(history([]));
      show(publish('failed', [target('server', 'failed', failedBy(ReleaseFailureReason.CrashLoop))]));

      expect(text()).toContain('Your app is not online yet.');
      expect(sign()).toBe('CLOSED');
      expect(button('Go back')).toBeUndefined();
    });

    it('claims nothing about earlier versions when the history could not be read', () => {
      api.listDeployments.and.returnValue(throwError(() => new Error('offline')));
      show(publish('failed', [target('server', 'failed', failedBy(ReleaseFailureReason.CrashLoop))]));

      expect(text()).not.toContain('not online yet');
      expect(text()).not.toContain('last one that worked');
      expect(sign()).toBe('?');
    });

    it('tries the whole app again, with the questions Publish asks', () => {
      show(publish('failed', [target('website', 'failed'), target('server', 'failed')]));

      button('Try again')!.click();

      expect(projects.triggerDeploy).toHaveBeenCalledOnceWith('p1');
    });

    it('tries only the part that failed when the rest is online', () => {
      show(publish('partial', [target('website', 'success'), target('server', 'failed')]));
      expect(text()).toContain('The server did not work.');
      expect(text()).toContain('What went wrong with the server');

      button('Try again')!.click();

      expect(api.redeployDeployTarget).toHaveBeenCalledOnceWith('p1', 'app-server', 'main');
      expect(navigate).toHaveBeenCalledWith(['/projects', 'p1', 'deploy', 'dep-3']);
    });

    it('offers Claude’s fix only for a failure it can fix', () => {
      show(publish('failed', [target('server', 'failed', failedBy(ReleaseFailureReason.CodeBuild, { canRequestClaudeFix: true }))]));
      expect(button('Fix it with Claude')).toBeDefined();
      expect(button('Try again')!.className).withContext('the fix is the main button').toContain('secondary');

      fixture.destroy();
      show(publish('failed', [target('server', 'failed', failedBy(ReleaseFailureReason.ProviderError))]));
      expect(button('Fix it with Claude')).toBeUndefined();
      expect(text()).withContext('a reason we have no words for keeps the server’s').toContain('The server said this.');
    });
  });

  // Owner decision D-I: only a publish DeployAt itself stopped can be pushed through.
  describe('stopped before building', () => {
    const line = 'Stopped before building: two migrations share the id 20240101120000.';

    it('shows why in full, and publishes past it when asked', () => {
      show(publish('failed', [target('server', 'failed', failedBy(ReleaseFailureReason.PreflightBlocked, { errorExcerpt: line }))]));

      expect(text()).toContain('We stopped this publish.');
      expect(text()).toContain(line);
      button('Publish anyway')!.click();

      expect(api.triggerDeployment).toHaveBeenCalledOnceWith('p1', 'main', true);
      expect(navigate).toHaveBeenCalledWith(['/projects', 'p1', 'deploy', 'dep-3']);
    });

    it('offers no Publish anyway for a failure DeployAt did not stop', () => {
      show(publish('failed', [target('server', 'failed', failedBy(ReleaseFailureReason.CodeBuild))]));

      expect(button('Publish anyway')).toBeUndefined();
    });
  });

  // Plan item 4.30, and a Go app that would not start without two settings: none of these is a failure.
  describe('when it needs the person', () => {
    it('names the settings the app asked for and leads to where they are added', () => {
      activity.set([
        { providerName: 'coolify', sequence: 1, line: 'Crash loop: the app crashed and restarted 7 times.' },
        { providerName: 'coolify', sequence: 2, line: 'Needs settings: the app is missing ADMIN_EMAIL and ADMIN_PASSWORD.' }
      ]);
      show(publish('needs_settings', [target('server', 'needs_settings')]));

      expect(text()).toContain('The app is missing ADMIN_EMAIL and ADMIN_PASSWORD.');
      const link = (fixture.nativeElement as HTMLElement).querySelector('.link-button--main')!;
      expect(link.textContent).toContain('Add the setting');
      expect(link.getAttribute('href')).toBe('/projects/p1/settings#needed-settings');
      expect(sign()).withContext('it may have replaced the old version before it stopped').toBe('?');
      expect(text()).not.toContain('did not work');
    });

    it('leads an uploaded app to its own page for the change, not to GitHub', () => {
      api.getProject.and.returnValue(answer({ id: 'p1', name: 'Shop', defaultBranch: 'main', githubRepoFullName: '_uploads/u1', targets: [] }));
      show(publish('waiting_for_you', [target('worker', 'waiting_for_you', { actionUrl: 'https://deployat.test/projects/p1/overview' })]));

      const link = (fixture.nativeElement as HTMLElement).querySelector('.link-button--main')!;
      expect(link.getAttribute('href')).toBe('/projects/p1/overview');
      expect(text()).not.toContain('GitHub');
    });

    it('leads to the change waiting for approval', () => {
      show(publish('waiting_for_you', [target('worker', 'waiting_for_you', { actionUrl: 'https://github.com/anna/flowers/pull/42' })]));

      const link = (fixture.nativeElement as HTMLElement).querySelector('.link-button--main')!;
      expect(link.textContent).toContain('Approve it on GitHub');
      expect(link.getAttribute('href')).toBe('https://github.com/anna/flowers/pull/42');
      expect(text()).not.toContain('did not work');
    });
  });

  it('says why a part was left alone', () => {
    show(publish('skipped', [target('server', 'skipped', { skipReason: 'nothing under api/ changed' })]));

    expect(text()).toContain('There was nothing new to publish.');
    expect(text()).toContain('Nothing under api/ changed.');
    expect(button('Try again')).toBeUndefined();
  });

  it('offers to publish again after one that was stopped', () => {
    show(publish('cancelled', [target('server', 'cancelled')]));

    expect(text()).toContain('This publish was stopped.');
    button('Publish again')!.click();
    expect(projects.triggerDeploy).toHaveBeenCalledOnceWith('p1');
  });

  it('offers another try when the publish could not be opened', () => {
    error.set('We couldn’t find that update.');
    show(null);

    expect(text()).toContain('We could not open this publish');
    button('Try again')!.click();
    expect(store.load).toHaveBeenCalledTimes(2);
  });

  it('asks to reconnect a website and server that lost touch', () => {
    api.getEnvironmentSyncStatus.and.returnValue(answer({ synced: true, lastSyncedAt: new Date().toISOString(), driftDetected: true }));
    api.syncEnvironmentUrls.and.returnValue(answer({ skipped: false }));
    show(publish('success', [target('website', 'success'), target('server', 'success')]));

    expect(text()).toContain('Your website and server lost touch');
    button('Connect them again')!.click();
    expect(api.syncEnvironmentUrls).toHaveBeenCalledOnceWith('p1');
    expect(toast.success).toHaveBeenCalled();
  });
});
