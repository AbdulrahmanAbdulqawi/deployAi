import { signal } from '@angular/core';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import { Subject, of, throwError } from 'rxjs';
import { VerificationCheckStatus, VerificationSuggestedAction } from '../../../../core/models/api.models';
import { ApiService } from '../../../../core/services/api.service';
import { ToastService } from '../../../../shared/ui/toast/toast.service';
import { LoadState, ProjectWorkspaceContext } from '../../project-workspace-context.service';
import { AppChecksComponent } from './app-checks.component';

describe('AppChecksComponent', () => {
  let fixture: ComponentFixture<AppChecksComponent>;
  let api: Record<string, jasmine.Spy>;
  let project: ReturnType<typeof signal<any>>;

  const hoursAgo = (hours: number) => new Date(Date.now() - hours * 3600e3).toISOString();

  const check = (checkId: string, status: VerificationCheckStatus, more = {}) => ({
    checkId,
    label: checkId,
    target: checkId.split('.')[0],
    status,
    message: 'The exact words.',
    statusChangedAt: hoursAgo(48),
    lastObservedAt: hoursAgo(1),
    consecutiveFailures: 0,
    consecutiveInconclusive: 0,
    ...more
  });

  const fleet = (checks: unknown[], lastCheckedAt = hoursAgo(1)) => ({
    projects: [
      { projectId: 'other', status: 'down', checks: [check('website.reachable', 'failed')] },
      { projectId: 'p1', status: 'degraded', lastCheckedAt, summary: 'New words.', passed: 1, failed: 0, warning: 0, inconclusive: 0, skipped: 0, checks }
    ]
  });

  function open(checks: unknown[], page: { published?: boolean; publishedAt?: string } = {}): void {
    api = {
      getFleetHealth: jasmine.createSpy().and.returnValue(of(fleet(checks))),
      verifyProjectNow: jasmine.createSpy().and.returnValue(of({})),
      syncEnvironmentUrls: jasmine.createSpy().and.returnValue(of({ skipped: false })),
      redeployDeployTarget: jasmine.createSpy().and.returnValue(of({ deploymentId: 'd9' })),
      generateVerificationFix: jasmine.createSpy().and.returnValue(new Subject())
    };
    project = signal<any>({
      id: 'p1',
      defaultBranch: 'main',
      githubRepoFullName: 'anna/flowers',
      health: { status: 'healthy', lastCheckedAt: hoursAgo(5), passedChecks: 1, totalChecks: 1, deploymentId: 'd1' },
      targets: [
        { id: 'w1', providerName: 'coolify', config: JSON.stringify({ role: 'website' }) },
        { id: 's1', providerName: 'coolify', config: JSON.stringify({ role: 'server' }) }
      ]
    });
    const context = {
      project,
      projectId: signal('p1'),
      deployments: signal([]),
      deploymentsState: signal(LoadState.Ready),
      latestDeployment: signal(page.publishedAt ? { completedAt: page.publishedAt } : null),
      published: signal(page.published ?? true),
      publishing: signal(false),
      publish: jasmine.createSpy('publish')
    };
    TestBed.configureTestingModule({
      imports: [AppChecksComponent],
      providers: [
        provideRouter([]),
        { provide: ApiService, useValue: api },
        { provide: ProjectWorkspaceContext, useValue: context },
        { provide: ToastService, useValue: jasmine.createSpyObj('ToastService', ['show', 'success', 'error']) }
      ]
    });
    fixture = TestBed.createComponent(AppChecksComponent);
    fixture.detectChanges();
    // The first pass starts the loading, the second shows what came back.
    fixture.detectChanges();
  }

  const root = () => fixture.nativeElement as HTMLElement;
  const text = (selector = 'app-ui-section') => (root().querySelector(selector)?.textContent ?? '').replace(/\s+/g, ' ').trim();
  const button = (label: string) =>
    Array.from(root().querySelectorAll('button')).find((b) => b.textContent!.trim() === label) as HTMLButtonElement | undefined;
  const press = (label: string) => {
    button(label)!.click();
    fixture.detectChanges();
  };

  // "See what is wrong" on Overview led to "Not checked yet on this visit".
  it('opens on what the hourly look found, without being asked', () => {
    open([check('website.reachable', 'passed'), check('runtime.exceptions:s1', 'failed')]);

    expect(api['verifyProjectNow']).not.toHaveBeenCalled();
    expect(text('[data-test="verdict"]')).toContain('One thing needs fixing.');
    expect(text('[data-test="problems"]')).toContain('Your server reports errors while it runs');
    expect(text('[data-test="problems"]')).toContain('We first saw this 2 days ago.');
    expect(text('[data-test="problems"]')).not.toContain('website opens');
  });

  it('puts what is broken before what is worth a look', () => {
    open([check('website.spa_shell', 'warning'), check('server.reachable', 'failed')]);

    const titles = Array.from(root().querySelectorAll('[data-test="problems"] h3')).map((h) => h.textContent!.trim());
    expect(titles[0]).toContain('Your server does not answer');
    expect(titles[1]).toContain('Your homepage may be empty');
  });

  it('never calls an app nobody could look at fine, or broken', () => {
    open([
      check('website.reachable', 'inconclusive', {
        message: 'Coolify did not answer.',
        lastConclusiveStatus: 'passed',
        lastConclusiveAt: hoursAgo(6)
      })
    ]);

    expect(text('[data-test="verdict"]')).toContain('We could not check your app this time.');
    expect(root().querySelector('[data-test="problems"]')).toBeNull();
    expect(text('[data-test="unchecked"]')).toContain('Coolify did not answer.');
    expect(text('[data-test="unchecked"]')).toContain('The last time we could look, 6 hours ago, it was fine.');
  });

  it('says it could not load the answers instead of that there are none', () => {
    open([]);
    api['getFleetHealth'].and.returnValue(throwError(() => new Error('down')));
    fixture.componentInstance.load();
    fixture.detectChanges();

    expect(text()).toContain('We could not load what we last found.');
    expect(root().querySelector('[data-test="verdict"]')).toBeNull();

    api['getFleetHealth'].and.returnValue(of(fleet([check('website.reachable', 'passed')])));
    press('Try again');
    expect(text('[data-test="verdict"]')).toContain('We found nothing wrong.');
  });

  it('checks everything again, shows the new answers and tells Overview', () => {
    open([check('server.reachable', 'failed')]);
    const looking = new Subject<object>();
    api['verifyProjectNow'].and.returnValue(looking);
    press('Check it now');
    expect(button('Checking')!.disabled).toBeTrue();

    api['getFleetHealth'].and.returnValue(of(fleet([check('server.reachable', 'passed')], hoursAgo(0))));
    looking.next({});
    fixture.detectChanges();

    expect(api['verifyProjectNow']).toHaveBeenCalledWith('p1');
    expect(text('[data-test="verdict"]')).toContain('We found nothing wrong.');
    expect(project().health.summary).toBe('New words.');
    expect(project().health.deploymentId).toBe('d1');
  });

  it('says so when a check does not run, and keeps the last answers', () => {
    open([check('server.reachable', 'failed')]);
    api['verifyProjectNow'].and.returnValue(throwError(() => new Error('down')));
    press('Check it now');

    expect(text()).toContain('The check did not run.');
    expect(text('[data-test="problems"]')).toContain('Your server does not answer');
    expect(button('Check it now')!.disabled).toBeFalse();
  });

  it('says the answers are older than the last publish', () => {
    open([check('server.reachable', 'failed')], { publishedAt: hoursAgo(0.2) });
    expect(text('[data-test="verdict"]')).toContain('You have published since then');

    TestBed.resetTestingModule();
    open([check('server.reachable', 'failed')], { publishedAt: hoursAgo(9) });
    expect(text('[data-test="verdict"]')).not.toContain('You have published since then');
  });

  it('does not list unanswered checks for an app that was never online', () => {
    open([check('deployment.never_succeeded', 'inconclusive')], { published: false });

    expect(text('[data-test="verdict"]')).toContain('not online yet');
    expect(text('[data-test="verdict"]')).not.toContain('We looked');
    expect(root().querySelector('[data-test="unchecked"]')).toBeNull();
    expect(button('Check it now')!.disabled).toBeTrue();
  });

  // Both checks say "reconnect". Telling the parts about each other cannot fix a refused sign-in.
  it('sends a refused sign-in to Connections and a turned-away website to Connect them again', () => {
    open([
      check('provider.connection:c1', 'failed', {
        label: 'Homelab connection to coolify',
        suggestedAction: VerificationSuggestedAction.Reconnect
      })
    ]);
    expect(root().querySelector('a[href="/settings/connections"]')?.textContent).toContain('Connect it again');
    expect(button('Connect them again')).toBeUndefined();

    TestBed.resetTestingModule();
    open([check('connection.cors', 'failed', { suggestedAction: VerificationSuggestedAction.Reconnect })]);
    press('Connect them again');
    expect(api['syncEnvironmentUrls']).toHaveBeenCalledWith('p1');
  });

  // It looked for the server on Railway only, so a Coolify app was told of a broken server with no button.
  it('publishes the part that is broken, on Coolify too', () => {
    open([check('server.reachable', 'failed', { suggestedAction: VerificationSuggestedAction.RedeployServer })]);
    const go = spyOn(TestBed.inject(Router), 'navigate').and.resolveTo(true);
    press('Publish the server again');

    expect(api['redeployDeployTarget']).toHaveBeenCalledWith('p1', 's1', 'main');
    expect(go).toHaveBeenCalledWith(['/projects', 'p1', 'deploy', 'd9']);
  });

  it('publishes the part the check names, whatever its advice is called', () => {
    open([
      check('provider.application_exists:w1', 'failed', {
        label: 'Website exists on coolify',
        suggestedAction: VerificationSuggestedAction.RedeployServer,
        deployTargetId: 'w1'
      })
    ]);

    expect(text('[data-test="problems"]')).toContain('Your website is not running');
    expect(button('Publish the website again')).toBeDefined();
  });

  it('sends a missing setting to Settings', () => {
    open([check('config.required:s1', 'failed', { message: 'It needs STRIPE_KEY.' })]);

    expect(root().querySelector('a[href="/projects/p1/settings#needed-settings"]')).not.toBeNull();
    expect(text('[data-test="problems"]')).toContain('It needs STRIPE_KEY.');
  });

  it('offers Claude only where code could be the cause, for the publish that was looked at', () => {
    open([
      check('connection.cors', 'failed', { suggestedAction: VerificationSuggestedAction.Reconnect }),
      check('server.reachable', 'failed', { suggestedAction: VerificationSuggestedAction.RedeployServer }),
      check('provider.connection:c1', 'failed')
    ]);

    expect(Array.from(root().querySelectorAll('button')).filter((b) => b.textContent!.includes('Fix it with Claude')).length).toBe(1);
    press('Fix it with Claude');
    expect(api['generateVerificationFix']).toHaveBeenCalledWith('d1', 'connection.cors');
  });
});
