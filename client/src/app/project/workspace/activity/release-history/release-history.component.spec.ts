import { ComponentFixture, TestBed, fakeAsync, flush } from '@angular/core/testing';
import { of } from 'rxjs';
import { ApiService } from '../../../../core/services/api.service';
import {
  DeploymentPartRole,
  ReleaseRestoreKind,
  ReleaseSummary,
  ServiceReleases,
  ServiceReleaseStage
} from '../../../../core/models/api.models';
import { ConfirmService } from '../../../../shared/ui/confirm/confirm.service';
import { ToastService } from '../../../../shared/ui/toast/toast.service';
import { ReleaseHistoryComponent } from './release-history.component';

/**
 * Each service's recent releases with one-click return to any of them (plan 4.8). The confirmation
 * must say that migrations are not undone and that pushes are held, and must say honestly how the
 * return happens: instant, a rebuild, or that DeployAt could not check which.
 */
describe('ReleaseHistoryComponent', () => {
  let fixture: ComponentFixture<ReleaseHistoryComponent>;
  let api: jasmine.SpyObj<ApiService>;
  let confirm: jasmine.SpyObj<ConfirmService>;
  let toast: jasmine.SpyObj<ToastService>;

  const release = (id: string, sha: string, kind: ReleaseRestoreKind, isCurrent = false): ReleaseSummary => ({
    deploymentTargetId: id,
    deploymentId: `d-${id}`,
    commitSha: sha,
    commitMessage: `Commit ${id}`,
    createdAt: new Date(Date.now() - 3 * 3600_000).toISOString(),
    stage: isCurrent ? ServiceReleaseStage.Live : ServiceReleaseStage.Replaced,
    isCurrent,
    restoreKind: kind
  });

  const services: ServiceReleases[] = [
    {
      deployTargetId: 't-server',
      role: DeploymentPartRole.Server,
      releases: [
        release('r-live', 'aaaaaaa1111', ReleaseRestoreKind.Instant, true),
        release('r-instant', 'bbbbbbb2222', ReleaseRestoreKind.Instant),
        release('r-rebuild', 'ccccccc3333', ReleaseRestoreKind.Rebuild),
        release('r-unknown', 'ddddddd4444', ReleaseRestoreKind.Unknown),
        { ...release('r-gone', 'eeeeeee5555', ReleaseRestoreKind.Unavailable), restoreReason: 'Going back to an earlier version is available for Coolify apps.' }
      ]
    },
    {
      deployTargetId: 't-web',
      role: DeploymentPartRole.Website,
      releases: [release('w-live', 'fffffff6666', ReleaseRestoreKind.Instant, true)]
    }
  ];

  beforeEach(() => {
    api = jasmine.createSpyObj('ApiService', ['getReleases', 'rollbackRelease']);
    api.getReleases.and.returnValue(of({ services }) as any);
    api.rollbackRelease.and.returnValue(
      of({ deploymentId: 'd-new', restoreKind: ReleaseRestoreKind.Instant, status: 'in_progress' }) as any
    );
    confirm = jasmine.createSpyObj('ConfirmService', ['ask']);
    confirm.ask.and.resolveTo(true);
    toast = jasmine.createSpyObj('ToastService', ['success', 'error']);

    TestBed.configureTestingModule({
      imports: [ReleaseHistoryComponent],
      providers: [
        { provide: ApiService, useValue: api },
        { provide: ConfirmService, useValue: confirm },
        { provide: ToastService, useValue: toast }
      ]
    });
    fixture = TestBed.createComponent(ReleaseHistoryComponent);
    fixture.componentRef.setInput('projectId', 'p-1');
    fixture.detectChanges();
    fixture.componentInstance.showAll(services[0]);
    fixture.detectChanges();
  });

  const el = (): HTMLElement => fixture.nativeElement as HTMLElement;
  const row = (sha: string): HTMLElement =>
    Array.from(el().querySelectorAll<HTMLElement>('.releases__row')).find(r => r.textContent!.includes(sha.slice(0, 7)))!;
  const goBack = (sha: string): HTMLElement | null =>
    row(sha)?.querySelector<HTMLElement>('[data-test="go-back"] button') ?? null;

  it('loads the project releases and renders each service by role, never provider', () => {
    expect(api.getReleases).toHaveBeenCalledWith('p-1');
    const headings = Array.from(el().querySelectorAll('.releases__service-name')).map(h => h.textContent!.trim());
    expect(headings).toEqual(['Server', 'Website']);
    expect(el().querySelectorAll('.releases__row').length).toBe(6);
    expect(row('bbbbbbb2222').textContent).toContain('bbbbbbb');
    expect(row('bbbbbbb2222').textContent).not.toContain('bbbbbbb2222');
    expect(row('bbbbbbb2222').textContent).toContain('Commit r-instant');
    expect(row('bbbbbbb2222').textContent).toContain('3 hours ago');
  });

  it('marks the current release live and offers no way back to it or to an unavailable one', () => {
    expect(row('aaaaaaa1111').textContent).toContain('Live now');
    expect(row('bbbbbbb2222').textContent).not.toContain('Live now');
    expect(goBack('aaaaaaa1111')).toBeNull();
    expect(goBack('eeeeeee5555')).toBeNull();
    expect(row('eeeeeee5555').textContent).withContext('it had no button and no reason').toContain('available for Coolify apps');
    expect(goBack('bbbbbbb2222')).not.toBeNull();
    expect(goBack('ccccccc3333')).not.toBeNull();
    expect(goBack('ddddddd4444')).not.toBeNull();
  });

  it('shows three versions per service until asked, and ten at most', () => {
    const many: ServiceReleases = {
      deployTargetId: 't-server',
      role: DeploymentPartRole.Server,
      releases: Array.from({ length: 14 }, (_, i) =>
        release(`m${i}`, `${String(i).padStart(7, '0')}x`, ReleaseRestoreKind.Rebuild, i === 0))
    };
    api.getReleases.and.returnValue(of({ services: [many] }) as any);
    fixture.componentInstance.load();
    fixture.detectChanges();
    fixture.componentInstance.expanded.set(new Set());
    fixture.detectChanges();
    expect(el().querySelectorAll('.releases__row').length).toBe(3);
    Array.from(el().querySelectorAll('button')).find(b => b.textContent!.includes('Show 7 more'))!.click();
    fixture.detectChanges();
    expect(el().querySelectorAll('.releases__row').length).toBe(10);
  });

  const confirmedMessageFor = async (sha: string): Promise<string> => {
    goBack(sha)!.click();
    await fixture.whenStable();
    expect(confirm.ask).toHaveBeenCalled();
    return confirm.ask.calls.mostRecent().args[0].message;
  };

  it('warns that migrations are not undone and pushes are held, and says an instant return is instant', async () => {
    const message = await confirmedMessageFor('bbbbbbb2222');
    expect(message).toContain(
      'The server goes back to “Commit r-instant”, published 3 hours ago.\nThe other parts stay on the version they have now.'
    );
    expect(message).toContain('New changes are not published by themselves until you turn that back on.');
    expect(message).toContain('We still have this version, so it only takes a moment');
  });

  it('says a rebuild takes as long as a deploy', async () => {
    const message = await confirmedMessageFor('ccccccc3333');
    expect(message).toContain('Changes a newer version made to your database are not undone.');
    expect(message).toContain('This version has to be built again, so it takes as long as a publish');
    expect(message).not.toContain('only takes a moment');
  });

  it('says when DeployAt could not check whether the version was kept', async () => {
    const message = await confirmedMessageFor('ddddddd4444');
    expect(message).toContain('Changes a newer version made to your database are not undone.');
    expect(message).toContain('We could not check whether this version was kept');
    expect(message).not.toContain('only takes a moment');
    expect(message).not.toContain('has to be built again, so it takes');
  });

  it('rolls back the chosen release by its deployment target id, toasts and tells the parent which publish it started', fakeAsync(() => {
    let started = '';
    fixture.componentInstance.rolledBack.subscribe(id => (started = id));
    goBack('ccccccc3333')!.click();
    flush();
    fixture.detectChanges();
    expect(api.rollbackRelease).toHaveBeenCalledOnceWith('r-rebuild');
    expect(toast.success).toHaveBeenCalled();
    expect(started).toBe('d-new');
  }));

  // Plan item 4.39 (owner default): going back writes the release's settings snapshot back, so the warning
  // says newer setting changes are undone — and only when there is a snapshot to write.
  it('says newer setting changes are undone only when the version recorded its settings', async () => {
    const withSnapshot = { ...release('r-snap', '1234567aaaa', ReleaseRestoreKind.Rebuild), hasEnvSnapshot: true };
    const withoutSnapshot = release('r-nosnap', '7654321bbbb', ReleaseRestoreKind.Rebuild);
    api.getReleases.and.returnValue(of({
      services: [{ deployTargetId: 't-server', role: DeploymentPartRole.Server, releases: [withSnapshot, withoutSnapshot] }]
    }) as any);
    fixture.componentInstance.load();
    fixture.detectChanges();

    expect(await confirmedMessageFor('1234567aaaa')).toContain('Settings you changed since then go back too.');
    expect(await confirmedMessageFor('7654321bbbb')).not.toContain('Settings you changed since then go back too.');
  });

  it('says an app with one version has nothing earlier to go back to', () => {
    const web = Array.from(el().querySelectorAll('.releases__service'))[1];
    expect(web.textContent).toContain('There is no earlier version yet.');
  });

  it('does nothing when the confirmation is declined', fakeAsync(() => {
    confirm.ask.and.resolveTo(false);
    goBack('bbbbbbb2222')!.click();
    flush();
    expect(confirm.ask).toHaveBeenCalled();
    expect(api.rollbackRelease).not.toHaveBeenCalled();
  }));
});
