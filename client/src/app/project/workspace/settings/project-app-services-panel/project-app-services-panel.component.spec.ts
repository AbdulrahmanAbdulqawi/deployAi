import { ComponentFixture, TestBed, fakeAsync, flush } from '@angular/core/testing';
import { ActivatedRoute } from '@angular/router';
import { signal } from '@angular/core';
import { Subject, of, throwError } from 'rxjs';
import { ApiService } from '../../../../core/services/api.service';
import {
  AppService,
  AppServiceOrigin,
  CronRunsResult,
  CronRunsState,
  ServiceKind
} from '../../../../core/models/api.models';
import { ConfirmService } from '../../../../shared/ui/confirm/confirm.service';
import { ProjectWorkspaceContext } from '../../project-workspace-context.service';
import { ProjectAppServicesPanelComponent } from './project-app-services-panel.component';

describe('ProjectAppServicesPanelComponent', () => {
  let fixture: ComponentFixture<ProjectAppServicesPanelComponent>;
  let api: jasmine.SpyObj<ApiService>;
  let confirm: jasmine.SpyObj<ConfirmService>;

  const api_: AppService = {
    id: 'svc-api',
    name: 'api',
    kind: ServiceKind.Web,
    kindSetBy: 'detected',
    origin: AppServiceOrigin.Target,
    confirmed: true,
    instanceTargetId: 't-api'
  };
  const site: AppService = {
    id: 'svc-site',
    name: 'site',
    kind: ServiceKind.Web,
    kindSetBy: 'detected',
    origin: AppServiceOrigin.Target,
    confirmed: true,
    instanceTargetId: 't-site'
  };
  const worker: AppService = {
    id: 'svc-worker',
    name: 'mailer',
    kind: ServiceKind.Worker,
    kindSetBy: 'detected',
    origin: AppServiceOrigin.Declared,
    processName: 'worker',
    startCommand: 'node worker.js',
    confirmed: false
  };
  const cron: AppService = {
    id: 'svc-cron',
    name: 'cleanup',
    kind: ServiceKind.Cron,
    kindSetBy: 'detected',
    origin: AppServiceOrigin.Declared,
    processName: 'cleanup',
    startCommand: 'node cleanup.js',
    cronSchedule: '0 3 * * *',
    confirmed: true
  };

  const project = {
    id: 'proj-1',
    targets: [
      { id: 't-api', providerName: 'coolify', credentialId: 'c', providerProjectId: 'p1', config: JSON.stringify({ role: 'server' }) },
      { id: 't-site', providerName: 'coolify', credentialId: 'c', providerProjectId: 'p2', config: JSON.stringify({ role: 'website' }) }
    ]
  };

  function create(services: AppService[]): void {
    api.listAppServices.and.returnValue(of({ services }) as any);
    fixture = TestBed.createComponent(ProjectAppServicesPanelComponent);
    fixture.detectChanges();
  }

  function row(id: string): HTMLElement {
    const el = fixture.nativeElement.querySelector(`[data-service-id="${id}"]`) as HTMLElement | null;
    expect(el).withContext(`row ${id}`).not.toBeNull();
    return el as HTMLElement;
  }

  function button(scope: HTMLElement, text: string): HTMLButtonElement | undefined {
    return Array.from(scope.querySelectorAll('button')).find(b => b.textContent?.trim().includes(text)) as
      | HTMLButtonElement
      | undefined;
  }

  beforeEach(async () => {
    api = jasmine.createSpyObj('ApiService', [
      'listAppServices',
      'confirmAppService',
      'unconfirmAppService',
      'setAppServiceKind',
      'getCronRuns'
    ]);
    confirm = jasmine.createSpyObj('ConfirmService', ['ask']);
    confirm.ask.and.returnValue(Promise.resolve(true));

    await TestBed.configureTestingModule({
      imports: [ProjectAppServicesPanelComponent],
      providers: [
        { provide: ApiService, useValue: api },
        { provide: ConfirmService, useValue: confirm },
        { provide: ProjectWorkspaceContext, useValue: { project: signal(project) } },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'proj-1' } } } }
      ]
    }).compileComponents();
  });

  it('lists every service with its kind, where it came from, and a cron schedule', () => {
    create([api_, site, worker, cron]);

    expect(api.listAppServices).toHaveBeenCalledWith('proj-1');
    const text = fixture.nativeElement.textContent as string;
    expect(text).toContain('api');
    expect(text).toContain('mailer');
    expect(row('svc-worker').textContent).toContain('Works in the background');
    expect(row('svc-worker').textContent).toContain('from your Procfile');
    expect(row('svc-worker').textContent).toContain('worker');
    expect(row('svc-worker').textContent).toContain('node worker.js');
    expect(row('svc-cron').textContent).toContain('Runs on a timer');
    expect(row('svc-cron').textContent).toContain('every day at 03:00');
    expect(row('svc-cron').textContent).toContain('0 3 * * *');
    expect(row('svc-api').textContent).toContain('Server');
  });

  it('offers to run an unconfirmed declared worker, and confirms it', () => {
    create([worker]);
    api.confirmAppService.and.returnValue(of({ ...worker, confirmed: true }) as any);

    const r = row('svc-worker');
    expect(r.textContent).toContain('It starts the next time you publish');
    const run = button(r, 'Run it');
    expect(run).withContext('Run this worker button').toBeDefined();
    run!.click();
    fixture.detectChanges();

    expect(api.confirmAppService).toHaveBeenCalledWith('proj-1', 'svc-worker');
    expect(button(row('svc-worker'), 'Stop it')).toBeDefined();
  });

  it('offers to schedule an unconfirmed declared cron job', () => {
    create([{ ...cron, confirmed: false }]);

    expect(button(row('svc-cron'), 'Run it on its timer')).toBeDefined();
  });

  it('stops a confirmed declared service only after a confirmation that says nothing is deleted', fakeAsync(() => {
    create([{ ...worker, confirmed: true }]);
    api.unconfirmAppService.and.returnValue(
      of({ service: { ...worker, confirmed: false }, message: 'Nothing was deleted.' }) as any
    );

    button(row('svc-worker'), 'Stop it')!.click();
    flush();
    fixture.detectChanges();

    expect(confirm.ask).toHaveBeenCalled();
    expect(confirm.ask.calls.mostRecent().args[0].message).toMatch(/nothing is deleted/i);
    expect(api.unconfirmAppService).toHaveBeenCalledWith('proj-1', 'svc-worker');
    expect(button(row('svc-worker'), 'Run it')).toBeDefined();
  }));

  it('does not stop a service when the confirmation is declined', fakeAsync(() => {
    create([{ ...worker, confirmed: true }]);
    confirm.ask.and.returnValue(Promise.resolve(false));

    button(row('svc-worker'), 'Stop it')!.click();
    flush();

    expect(api.unconfirmAppService).not.toHaveBeenCalled();
  }));

  it('gives a server a reachable-from-the-internet switch that sets it private', () => {
    create([api_]);
    api.setAppServiceKind.and.returnValue(of({ ...api_, kind: ServiceKind.Private, kindSetBy: 'user' }) as any);

    const r = row('svc-api');
    expect(r.textContent).toContain('Reachable from the internet');
    expect(r.textContent).toContain('PRIVATE_URL');
    const toggle = r.querySelector('input[type="checkbox"]') as HTMLInputElement;
    expect(toggle).not.toBeNull();
    expect(toggle.checked).toBeTrue();

    toggle.checked = false;
    toggle.dispatchEvent(new Event('change'));
    fixture.detectChanges();

    expect(api.setAppServiceKind).toHaveBeenCalledWith('proj-1', 'svc-api', ServiceKind.Private);
    expect(row('svc-api').textContent).toContain('Server without a public address');
  });

  // Owner decision D-F: when a role change to website clears the private kind the user chose, Settings
  // says so on that service, instead of the switch silently reading "public" again.
  it('shows why DeployAt changed a kind the user chose, on that service only', () => {
    const notice = 'api was private. You made it a website, and a website is always public, so DeployAt cleared that choice.';
    create([{ ...site, kindNotice: notice }, api_]);

    const shown = row('svc-site').querySelector('.service__notice');
    expect(shown).not.toBeNull();
    expect(shown?.textContent).toContain(notice);
    expect(row('svc-api').querySelector('.service__notice')).toBeNull();
  });

  it('shows no control on kinds that cannot change', () => {
    create([site, { ...worker, confirmed: true }]);

    expect(row('svc-site').querySelector('input[type="checkbox"]')).toBeNull();
    expect(row('svc-site').querySelectorAll('button').length).toBe(0);
    expect(row('svc-worker').querySelector('input[type="checkbox"]')).toBeNull();
  });

  describe('recent runs', () => {
    function openRuns(result: CronRunsResult): string {
      create([cron]);
      api.getCronRuns.and.returnValue(of(result) as any);
      button(row('svc-cron'), 'Recent runs')!.click();
      fixture.detectChanges();
      expect(api.getCronRuns).toHaveBeenCalledWith('proj-1', 'svc-cron');
      return row('svc-cron').textContent ?? '';
    }

    it('says a job that was never scheduled is not scheduled', () => {
      const text = openRuns({ state: CronRunsState.NotScheduled, reason: 'The app has not been created yet.', runs: [] });

      expect(text).toContain('Its timer is not set yet. Publish to set it.');
      expect(text).not.toContain('has not run');
    });

    it('says when the server could not be asked, with the reason, never as an empty list', () => {
      const text = openRuns({ state: CronRunsState.CouldNotRead, reason: 'the server timed out', runs: [] });

      expect(text).toContain('We could not reach your server to read the last runs');
      expect(text).toContain('the server timed out');
      expect(text).not.toContain('has not run');
      expect(text).not.toContain('timer is not set');
    });

    it('says a scheduled job with no runs has not run yet', () => {
      const text = openRuns({ state: CronRunsState.Found, runs: [] });

      expect(text).toContain('It has not run yet.');
    });

    it('renders each run with status, start time, duration and a collapsed message', () => {
      const text = openRuns({
        state: CronRunsState.Found,
        runs: [
          {
            startedAt: '2026-12-09T03:00:00Z',
            finishedAt: '2026-12-09T03:01:05Z',
            status: 'success',
            message: 'cleaned 12 rows'
          }
        ]
      });

      expect(text).toContain('Worked');
      expect(text).toContain('1m 5s');
      const details = row('svc-cron').querySelector('details') as HTMLDetailsElement;
      expect(details).not.toBeNull();
      expect(details.open).toBeFalse();
      expect(details.textContent).toContain('cleaned 12 rows');
    });

    it('says the runs could not be loaded when the request itself fails', () => {
      create([cron]);
      api.getCronRuns.and.returnValue(throwError(() => ({ error: { error: { message: 'boom' } } })));
      button(row('svc-cron'), 'Recent runs')!.click();
      fixture.detectChanges();

      const text = row('svc-cron').textContent ?? '';
      expect(text).toContain('We could not read the last runs');
      expect(text).not.toContain('has not run');
    });

    it('ignores an answer that arrives after the runs were closed and reopened', () => {
      create([cron]);
      const first = new Subject<CronRunsResult>();
      const second = new Subject<CronRunsResult>();
      api.getCronRuns.and.returnValues(first as any, second as any);
      const toggle = () => {
        button(row('svc-cron'), 'Recent runs')!.click();
        fixture.detectChanges();
      };

      toggle();
      toggle();
      toggle();
      second.next({ state: CronRunsState.Found, runs: [{ startedAt: '2026-12-09T03:00:00Z', finishedAt: null, status: 'newer', message: null }] });
      first.next({ state: CronRunsState.Found, runs: [{ startedAt: '2026-12-01T03:00:00Z', finishedAt: null, status: 'older', message: null }] });
      fixture.detectChanges();

      const text = row('svc-cron').textContent ?? '';
      expect(text).toContain('newer');
      expect(text).not.toContain('older');
    });
  });
});
