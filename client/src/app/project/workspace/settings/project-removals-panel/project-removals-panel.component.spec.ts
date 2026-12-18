import { ComponentFixture, TestBed, fakeAsync, flush } from '@angular/core/testing';
import { HttpErrorResponse } from '@angular/common/http';
import { ActivatedRoute } from '@angular/router';
import { of, throwError } from 'rxjs';
import { ApiService } from '../../../../core/services/api.service';
import { RemovalKind, RemovalProposal, RemovalStatus } from '../../../../core/models/api.models';
import { ConfirmService } from '../../../../shared/ui/confirm/confirm.service';
import { ProjectRemovalsPanelComponent } from './project-removals-panel.component';

describe('ProjectRemovalsPanelComponent', () => {
  let fixture: ComponentFixture<ProjectRemovalsPanelComponent>;
  let api: jasmine.SpyObj<ApiService>;
  let confirm: jasmine.SpyObj<ConfirmService>;

  const oldApi: RemovalProposal = {
    id: 'r-app',
    kind: RemovalKind.Application,
    status: RemovalStatus.Proposed,
    deployTargetId: 't-1',
    subject: 'old-api',
    reason: 'The latest plan no longer has this service.',
    proposedAt: '2026-12-01T10:00:00Z',
    lastProposedAt: '2026-12-09T10:00:00Z'
  };
  const staleKey: RemovalProposal = {
    id: 'r-key',
    kind: RemovalKind.EnvKey,
    status: RemovalStatus.Proposed,
    deployTargetId: 't-1',
    subject: 'REDIS_URL',
    reason: 'Nothing binds this setting any more.',
    proposedAt: '2026-12-01T10:00:00Z',
    lastProposedAt: '2026-12-09T10:00:00Z'
  };

  function create(removals: RemovalProposal[]): void {
    api.listRemovals.and.returnValue(of({ removals }) as any);
    fixture = TestBed.createComponent(ProjectRemovalsPanelComponent);
    fixture.detectChanges();
  }

  function section(name: string): HTMLElement | null {
    return fixture.nativeElement.querySelector(`[data-section="${name}"]`) as HTMLElement | null;
  }

  function row(id: string, within: HTMLElement | null = fixture.nativeElement): HTMLElement | null {
    return (within?.querySelector(`[data-removal-id="${id}"]`) as HTMLElement | null) ?? null;
  }

  function button(scope: HTMLElement | null, text: string): HTMLButtonElement | undefined {
    return Array.from(scope?.querySelectorAll('button') ?? []).find(b => b.textContent?.trim().includes(text)) as
      | HTMLButtonElement
      | undefined;
  }

  beforeEach(async () => {
    api = jasmine.createSpyObj('ApiService', ['listRemovals', 'approveRemoval', 'dismissRemoval']);
    confirm = jasmine.createSpyObj('ConfirmService', ['ask']);
    confirm.ask.and.returnValue(Promise.resolve(true));

    await TestBed.configureTestingModule({
      imports: [ProjectRemovalsPanelComponent],
      providers: [
        { provide: ApiService, useValue: api },
        { provide: ConfirmService, useValue: confirm },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: { get: () => 'proj-1' } } } }
      ]
    }).compileComponents();
  });

  it('renders each proposed removal under "Waiting for you" with Approve and Dismiss', () => {
    create([oldApi]);

    expect(api.listRemovals).toHaveBeenCalledWith('proj-1');
    const waiting = section('waiting');
    expect(waiting).withContext('waiting section').not.toBeNull();
    expect(waiting!.textContent).toContain('Waiting for you');
    const r = row('r-app', waiting);
    expect(r).withContext('proposed row').not.toBeNull();
    expect(r!.textContent).toContain('old-api');
    expect(r!.textContent).toContain('The latest plan no longer has this service.');
    expect(r!.textContent).toContain('Part');
    expect(button(r, 'Delete it')).withContext('Delete it').toBeDefined();
    expect(button(r, 'Keep it')).withContext('Keep it').toBeDefined();
  });

  it('labels an env-key removal a Setting, showing the key name', () => {
    create([staleKey]);

    const r = row('r-key');
    expect(r).not.toBeNull();
    expect(r!.textContent).toContain('Setting');
    expect(r!.textContent).not.toContain('Part');
    expect(r!.textContent).toContain('REDIS_URL');
  });

  it('labels a volume removal', fakeAsync(() => {
    const oldVolume: RemovalProposal = {
      ...staleKey,
      id: 'r-vol',
      kind: RemovalKind.Volume,
      subject: 'uploads',
      reason: 'You removed this volume.'
    };
    create([oldVolume]);

    const r = row('r-vol');
    expect(r).not.toBeNull();
    expect(r!.textContent).toContain('Kept files');
    expect(r!.textContent).not.toContain('Setting');
    expect(r!.textContent).toContain('uploads');

    api.approveRemoval.and.returnValue(of({ ...oldVolume, status: RemovalStatus.Approved }) as any);
    button(r, 'Delete it')!.click();
    flush();
    const message = confirm.ask.calls.mostRecent().args[0].message;
    expect(message).toContain('the folder uploads');
    expect(message).toContain('every file in it');
  }));

  it('approves only after a confirmation that says it cannot be undone and happens on the next deploy', fakeAsync(() => {
    create([oldApi]);
    api.approveRemoval.and.returnValue(
      of({ ...oldApi, status: RemovalStatus.Approved, decidedAt: '2026-12-10T10:00:00Z' }) as any
    );

    button(row('r-app'), 'Delete it')!.click();
    expect(confirm.ask).toHaveBeenCalled();
    const message = confirm.ask.calls.mostRecent().args[0].message;
    expect(message).toMatch(/nobody can get it back/i);
    expect(message).toMatch(/next time you publish/i);
    flush();
    fixture.detectChanges();

    expect(api.approveRemoval).toHaveBeenCalledWith('proj-1', 'r-app');
    expect(row('r-app', section('waiting'))).toBeNull();
    const approved = section('approved');
    expect(approved).withContext('approved section').not.toBeNull();
    expect(approved!.textContent).toContain('Deleted the next time you publish');
    expect(row('r-app', approved)).not.toBeNull();
  }));

  it('does not approve when the confirmation is declined', fakeAsync(() => {
    create([oldApi]);
    confirm.ask.and.returnValue(Promise.resolve(false));

    button(row('r-app'), 'Delete it')!.click();
    flush();
    fixture.detectChanges();

    expect(api.approveRemoval).not.toHaveBeenCalled();
    expect(row('r-app', section('waiting'))).not.toBeNull();
  }));

  it('dismisses without asking for confirmation', () => {
    create([oldApi]);
    api.dismissRemoval.and.returnValue(
      of({ ...oldApi, status: RemovalStatus.Dismissed, decidedAt: '2026-12-10T10:00:00Z' }) as any
    );

    button(row('r-app'), 'Keep it')!.click();
    fixture.detectChanges();

    expect(confirm.ask).not.toHaveBeenCalled();
    expect(api.dismissRemoval).toHaveBeenCalledWith('proj-1', 'r-app');
    expect(row('r-app', section('waiting'))).toBeNull();
    expect(row('r-app', section('recent'))).not.toBeNull();
  });

  it('renders the server message on a 409 and reloads the list', () => {
    create([oldApi]);
    api.dismissRemoval.and.returnValue(
      throwError(
        () =>
          new HttpErrorResponse({
            status: 409,
            error: { error: 'removal_not_decidable', message: 'This removal was withdrawn: the plan wants it again.' }
          })
      )
    );
    api.listRemovals.and.returnValue(
      of({ removals: [{ ...oldApi, status: RemovalStatus.Withdrawn }] }) as any
    );

    button(row('r-app'), 'Keep it')!.click();
    fixture.detectChanges();

    expect(api.listRemovals).toHaveBeenCalledTimes(2);
    expect(fixture.nativeElement.textContent).toContain('This removal was withdrawn: the plan wants it again.');
    expect(row('r-app', section('waiting'))).toBeNull();
  });

  it('keeps decided removals in a collapsed Recent list with their outcome, and offers Approve on a dismissed one', () => {
    create([
      { ...oldApi, status: RemovalStatus.Dismissed, decidedAt: '2026-12-08T10:00:00Z' },
      {
        ...staleKey,
        status: RemovalStatus.Failed,
        appliedAt: '2026-12-09T10:00:00Z',
        outcome: 'Coolify refused the delete: 403.'
      }
    ]);

    const recent = section('recent');
    expect(recent).withContext('recent section').not.toBeNull();
    const details = recent!.querySelector('details') as HTMLDetailsElement | null;
    expect(details).withContext('collapsed details').not.toBeNull();
    expect(details!.open).toBeFalse();
    expect(recent!.textContent).toContain('Coolify refused the delete: 403.');
    expect(button(row('r-app', recent), 'Delete it after all')).withContext('Approve on dismissed').toBeDefined();
    expect(button(row('r-key', recent), 'Delete it')).toBeUndefined();
    expect(section('waiting')).toBeNull();
  });

  it('renders nothing when there is nothing to remove', () => {
    create([]);

    expect((fixture.nativeElement.textContent as string).trim()).toBe('');
    expect(fixture.nativeElement.querySelector('section')).toBeNull();
  });

  it('shows a retry line, not a blank panel, when the list cannot be loaded', () => {
    api.listRemovals.and.returnValue(throwError(() => new HttpErrorResponse({ status: 500 })));
    fixture = TestBed.createComponent(ProjectRemovalsPanelComponent);
    fixture.detectChanges();

    const text = fixture.nativeElement.textContent as string;
    expect(text).toContain('We could not load what is waiting for you here');
    const retry = button(fixture.nativeElement, 'Try again');
    expect(retry).withContext('retry').toBeDefined();

    api.listRemovals.and.returnValue(of({ removals: [oldApi] }) as any);
    retry!.click();
    fixture.detectChanges();
    expect(row('r-app', section('waiting'))).not.toBeNull();
  });
});
