import { ComponentFixture, TestBed, discardPeriodicTasks, fakeAsync, tick } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { Observable, Subject, of, throwError } from 'rxjs';
import { ApiService } from '../core/services/api.service';
import { FleetCheckState, FleetHealthResponse, FleetProjectHealth, ProjectHealthStatus } from '../core/models/api.models';
import { FleetHealthComponent, SweepState } from './fleet-health.component';

const NOW = Date.now();
const ago = (minutes: number) => new Date(NOW - minutes * 60_000).toISOString();

const check = (checkId: string, status: FleetCheckState['status'], more: Partial<FleetCheckState> = {}): FleetCheckState => ({
  checkId,
  label: checkId,
  target: 'server',
  status,
  message: 'The exact message.',
  statusChangedAt: ago(90),
  lastObservedAt: ago(10),
  consecutiveFailures: 0,
  consecutiveInconclusive: 0,
  ...more
});

const app = (name: string, checks: FleetCheckState[], lastCheckedAt: string | null = ago(10)): FleetProjectHealth => {
  const count = (status: string) => checks.filter((c) => c.status === status).length;
  return {
    projectId: name.toLowerCase(),
    name,
    status: ProjectHealthStatus.Healthy,
    lastCheckedAt,
    passed: count('passed'),
    failed: count('failed'),
    warning: count('warning'),
    inconclusive: count('inconclusive'),
    skipped: 0,
    checks
  };
};

const fine = (name: string, at?: string) => app(name, [check('website.reachable', 'passed', { target: 'website' })], at);

describe('FleetHealthComponent', () => {
  let fixture: ComponentFixture<FleetHealthComponent>;
  let answer: () => Observable<FleetHealthResponse>;
  let sweep: () => Observable<unknown>;
  const runFleetSweep = jasmine.createSpy('runFleetSweep').and.callFake(() => sweep());

  const page = () => fixture.nativeElement as HTMLElement;
  const text = () => page().textContent!.replace(/\s+/g, ' ');
  const row = (name: string) => Array.from(page().querySelectorAll<HTMLElement>('.fleet__app')).find((r) => r.textContent!.includes(name))!;
  const press = (label: string) => {
    Array.from(page().querySelectorAll('button')).find((b) => b.textContent!.includes(label))!.click();
    fixture.detectChanges();
  };

  const has = (projects: FleetProjectHealth[], lastSweepAt: string | null = ago(10)) => (answer = () => of({ lastSweepAt, projects }));
  const open = () => {
    TestBed.configureTestingModule({
      imports: [FleetHealthComponent],
      providers: [provideRouter([]), { provide: ApiService, useValue: { getFleetHealth: () => answer(), runFleetSweep } }]
    });
    fixture = TestBed.createComponent(FleetHealthComponent);
    fixture.detectChanges();
  };

  beforeEach(() => {
    runFleetSweep.calls.reset();
    sweep = () => of({});
  });

  it('puts the apps that need somebody first and says what is wrong in plain words', () => {
    has([
      fine('Alpha'),
      app('Beta', [check('connection.cors', 'failed', { label: 'CORS allows website origin', target: 'connection' })]),
      app('Gamma', [check('domain.certificate:shop.example', 'warning')])
    ]);
    open();

    expect(Array.from(page().querySelectorAll('.fleet__name')).map((n) => n.textContent!.trim())).toEqual(['Beta', 'Gamma', 'Alpha']);
    expect(text()).toContain('1 of your 3 apps needs fixing.');
    expect(row('Beta').textContent).toContain('Your server turns your website away');
    expect(text()).not.toContain('CORS');
  });

  it('leads from a problem to the page that says what to do', () => {
    has([app('Beta', [check('server.reachable', 'failed')])]);
    open();

    const link = row('Beta').querySelector<HTMLAnchorElement>('.fleet__link')!;
    expect(link.getAttribute('href')).toBe('/projects/beta/troubleshoot');
    expect(link.textContent).toContain('See what to do about Beta');
  });

  it('lists three problems and counts the rest', () => {
    has([app('Beta', ['a', 'b', 'c', 'd', 'e'].map((id) => check(id, 'failed')))]);
    open();

    expect(row('Beta').querySelectorAll('.fleet__problems li').length).toBe(4);
    expect(row('Beta').textContent).toContain('And 2 more');
  });

  // "Could not look" and "is broken" are the two answers this page must never mix up.
  it('keeps an app it could not check apart from a broken one, in words and in colour', () => {
    has([
      app('Beta', [check('server.reachable', 'failed')]),
      app('Delta', [check('server.reachable', 'inconclusive', { message: 'Coolify did not answer.', lastConclusiveStatus: 'passed', lastConclusiveAt: ago(120) })])
    ]);
    open();

    expect(text()).toContain('1 of your 2 apps needs fixing. We could not check one other.');
    expect(row('Delta').textContent).toContain('Coolify did not answer. The last time we could look, 2 hours ago, it was fine.');
    const unseen = getComputedStyle(row('Delta').querySelector('.ui-chip')!);
    const broken = getComputedStyle(row('Beta').querySelector('.ui-chip')!);
    expect(unseen.borderLeftStyle).toBe('dashed');
    expect(unseen.color).not.toBe(broken.color);
    expect(unseen.backgroundColor).not.toBe(broken.backgroundColor);
  });

  it('does not call it all good when part of it could not be looked at', () => {
    has([app('Alpha', [check('website.reachable', 'passed'), check('runtime.exceptions', 'inconclusive')])]);
    open();

    expect(text()).toContain('What we could check is fine. We could not check everything.');
    expect(text()).not.toContain('All good');
  });

  it('does not report an app that was never published as one it failed to check', () => {
    has([app('Alpha', [check('deployment.never_succeeded', 'inconclusive', { target: 'project' })])]);
    open();

    expect(row('Alpha').textContent).toContain('Not online yet');
    expect(text()).not.toContain('ould not check');
  });

  it('says so when the hourly look is late', () => {
    has([fine('Alpha')], ago(60 * 6));
    open();

    expect(text()).toContain('We last looked 6 hours ago. It is normally every hour');
  });

  it('says it could not load, not that there are no apps, and tries again', () => {
    answer = () => throwError(() => new Error('down'));
    open();
    expect(text()).toContain('We could not load how your apps are doing.');
    expect(text()).not.toContain('Nothing to look after yet');

    has([fine('Alpha')]);
    press('Try again');
    expect(text()).toContain('We found nothing wrong.');
  });

  describe('Check everything now', () => {
    it('shows how far it is, and the new answers, without a reload', fakeAsync(() => {
      has([fine('Alpha'), fine('Beta')]);
      open();
      press('Check everything now');
      expect(text()).toContain('Checking your apps.');

      has([fine('Alpha', ago(0)), fine('Beta')]);
      tick(4_000);
      fixture.detectChanges();
      expect(text()).toContain('1 of 2 done');

      has([fine('Alpha', ago(0)), app('Beta', [check('server.reachable', 'failed')], ago(0))], ago(0));
      tick(4_000);
      fixture.detectChanges();
      expect(fixture.componentInstance.sweep()).toBe(SweepState.Idle);
      expect(text()).toContain('1 of your 2 apps needs fixing.');
      discardPeriodicTasks();
    }));

    it('outlives an answer that does not arrive', fakeAsync(() => {
      has([fine('Alpha')]);
      open();
      press('Check everything now');

      answer = () => throwError(() => new Error('blip'));
      tick(4_000);
      has([fine('Alpha', ago(0))], ago(0));
      tick(4_000);
      expect(fixture.componentInstance.sweep()).toBe(SweepState.Idle);
      discardPeriodicTasks();
    }));

    it('stops watching after three minutes and says it goes on', fakeAsync(() => {
      has([fine('Alpha')]);
      open();
      press('Check everything now');
      answer = () => new Subject<FleetHealthResponse>();
      tick(180_000);
      fixture.detectChanges();

      expect(text()).toContain('This takes longer than usual.');
      has([fine('Alpha')]);
      press('Look again');
      expect(text()).not.toContain('This takes longer than usual.');
    }));

    it('says when the check did not start, and keeps what it knew', () => {
      has([fine('Alpha')]);
      sweep = () => throwError(() => new Error('down'));
      open();
      press('Check everything now');

      expect(text()).toContain('The check did not start.');
      expect(row('Alpha')).toBeTruthy();
    });

    it('is not offered to somebody without apps', () => {
      has([]);
      open();

      expect(text()).toContain('Nothing to look after yet');
      expect(text()).not.toContain('Check everything now');
    });
  });
});
