import { TestBed } from '@angular/core/testing';
import { ActivatedRoute, convertToParamMap } from '@angular/router';
import { provideRouter, Router } from '@angular/router';
import { signal } from '@angular/core';
import { of, throwError } from 'rxjs';
import { ApiService } from '../../../core/services/api.service';
import { DeploymentStatus, DeploymentSummary, ProjectDetail } from '../../../core/models/api.models';
import { ProjectWorkspaceContext } from '../project-workspace-context.service';
import { ProjectActivityComponent } from './project-activity.component';

/**
 * After a rollback the workspace project must be re-read: that is what makes the auto-deploy-held
 * banner appear (plan 4.8). A regression here would pass the release-history spec, which only
 * checks that its output emits.
 */
describe('ProjectActivityComponent rollback wiring', () => {
  let api: jasmine.SpyObj<ApiService>;
  let workspace: { projectId: ReturnType<typeof signal<string | null>>; project: ReturnType<typeof signal<ProjectDetail | null>> };

  const held = { id: 'p-1', autoDeployPausedByRollback: true } as unknown as ProjectDetail;

  beforeEach(() => {
    api = jasmine.createSpyObj('ApiService', ['listDeployments', 'getProject', 'getReleases', 'rollbackRelease']);
    api.listDeployments.and.returnValue(of({ deployments: [] }) as any);
    api.getProject.and.returnValue(of(held) as any);
    api.getReleases.and.returnValue(of({ services: [] }) as any);
    workspace = { projectId: signal<string | null>('p-1'), project: signal<ProjectDetail | null>(null) };

    TestBed.configureTestingModule({
      imports: [ProjectActivityComponent],
      providers: [
        provideRouter([]),
        { provide: ApiService, useValue: api },
        { provide: ProjectWorkspaceContext, useValue: workspace },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: convertToParamMap({ id: 'p-1' }) } } }
      ]
    });
  });

  it('refreshes the workspace project after a rollback and opens the publish it started', () => {
    const fixture = TestBed.createComponent(ProjectActivityComponent);
    fixture.detectChanges();
    const navigate = spyOn(TestBed.inject(Router), 'navigate').and.resolveTo(true);

    fixture.componentInstance.onRolledBack('d-new');

    expect(navigate).toHaveBeenCalledWith(['/projects', 'p-1', 'deploy', 'd-new']);
    expect(api.getProject).toHaveBeenCalledWith('p-1');
    expect(workspace.project()).toBe(held);
  });

  // A failed read showed the empty shop and "No deploys yet" to people with months of history.
  it('says the history could not be loaded, not that there is none', () => {
    api.listDeployments.and.returnValue(throwError(() => ({ status: 500 })));
    const fixture = TestBed.createComponent(ProjectActivityComponent);
    fixture.detectChanges();
    const text = () => (fixture.nativeElement as HTMLElement).textContent!;
    expect(text()).toContain('We could not load your past publishes');
    expect(text()).not.toContain('Not published yet');

    api.listDeployments.and.returnValue(of({ deployments: [] }) as any);
    fixture.componentInstance.loadDeployments();
    fixture.detectChanges();
    expect(text()).toContain('Not published yet');
  });

  it('does not write the project back when the user has moved to another app meanwhile', () => {
    const fixture = TestBed.createComponent(ProjectActivityComponent);
    fixture.detectChanges();
    spyOn(TestBed.inject(Router), 'navigate').and.resolveTo(true);
    workspace.projectId.set('p-2');

    fixture.componentInstance.onRolledBack('d-new');

    expect(workspace.project()).toBeNull();
  });
});

/**
 * Plan item 4.30 (owner decisions D-B, D-C). A push whose watch paths skip every service is recorded as
 * a skipped deployment; Activity labelled it "Pending" (the switch's fallthrough), counted it against the
 * success rate, and never said which service was left alone or why. A deployment whose worker waits on
 * its pull request fell through the same way.
 */
describe('ProjectActivityComponent history entries', () => {
  const skipped: DeploymentSummary = {
    id: 'd-skip',
    branch: 'main',
    status: DeploymentStatus.Skipped,
    triggeredBy: 'webhook',
    completedAt: '2026-12-10T10:00:00Z',
    targets: [
      { providerName: 'coolify', role: 'website', status: DeploymentStatus.Skipped, skipReason: 'nothing under web/ changed' },
      { providerName: 'coolify', role: 'server', status: DeploymentStatus.Skipped, skipReason: 'nothing under api/ changed' }
    ]
  };
  const succeeded: DeploymentSummary = {
    id: 'd-ok',
    branch: 'main',
    status: DeploymentStatus.Success,
    completedAt: '2026-12-10T09:00:00Z',
    targets: [
      { providerName: 'coolify', role: 'server', status: DeploymentStatus.Success },
      {
        providerName: 'coolify',
        role: 'worker',
        status: DeploymentStatus.WaitingForYou,
        actionUrl: 'https://github.com/acme/demo/pull/42'
      }
    ]
  };

  function render() {
    const api = jasmine.createSpyObj('ApiService', ['listDeployments', 'getProject', 'getReleases', 'rollbackRelease']);
    api.listDeployments.and.returnValue(of({ deployments: [skipped, succeeded] }) as any);
    api.getReleases.and.returnValue(of({ services: [] }) as any);
    TestBed.configureTestingModule({
      imports: [ProjectActivityComponent],
      providers: [
        provideRouter([]),
        { provide: ApiService, useValue: api },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: convertToParamMap({ id: 'p-1' }) } } }
      ]
    });
    const fixture = TestBed.createComponent(ProjectActivityComponent);
    fixture.detectChanges();
    return fixture;
  }

  function row(fixture: ReturnType<typeof render>, index: number): HTMLElement {
    return (fixture.nativeElement as HTMLElement).querySelectorAll<HTMLElement>('.history__row')[index];
  }

  it('shows a push that deployed nothing as a quiet "Nothing new" entry listing each service and why', () => {
    const fixture = render();
    const entry = row(fixture, 0);

    expect(entry.classList).toContain('history__row--quiet');
    expect(entry.textContent).toContain('Nothing new');
    expect(entry.textContent).not.toContain('Pending');
    expect(entry.textContent).not.toContain('Failed');
    expect(entry.textContent).toContain('Website');
    expect(entry.textContent).toContain('nothing under web/ changed');
    expect(entry.textContent).toContain('Server');
    expect(entry.textContent).toContain('nothing under api/ changed');
    expect(entry.querySelector('app-ui-button')).withContext('no Restore on a push that deployed nothing').toBeNull();
  });

  it('leaves a push that deployed nothing, and one still running, out of how many went live', () => {
    const fixture = render();
    const page = fixture.componentInstance;
    expect(page.record()).withContext('one publish is no record').toBeNull();

    const of2 = (status: DeploymentStatus) => ({ ...succeeded, id: status, status });
    page.deployments.set([skipped, of2(DeploymentStatus.InProgress), succeeded, of2(DeploymentStatus.Failed), of2(DeploymentStatus.Partial)]);
    expect(page.record()).toBe('1 of the last 3 went live.');
  });

  // The API sends 20 at a time; the list stopped there, as if the app had never been published before.
  it('shows older publishes when asked, each one once', () => {
    const fixture = render();
    const api = TestBed.inject(ApiService) as jasmine.SpyObj<ApiService>;
    const page = fixture.componentInstance;
    api.listDeployments.and.returnValue(of({ deployments: [skipped, succeeded], page: 1, hasMore: true }));
    page.loadDeployments();
    fixture.detectChanges();
    const older = () => Array.from((fixture.nativeElement as HTMLElement).querySelectorAll('button')).find(b => b.textContent!.includes('Show older'));

    page.searchQuery.set('tulips');
    fixture.detectChanges();
    expect((fixture.nativeElement as HTMLElement).textContent).toContain('Older ones may match');
    page.searchQuery.set('');

    api.listDeployments.and.returnValue(of({ deployments: [succeeded, { ...succeeded, id: 'd-old' }], page: 2, hasMore: false }));
    older()!.click();
    fixture.detectChanges();

    expect(api.listDeployments.calls.mostRecent().args).toEqual(['p-1', 2]);
    expect(page.deployments().map(d => d.id)).toEqual(['d-skip', 'd-ok', 'd-old']);
    expect(older()).toBeUndefined();
  });

  it('says a service waits for you on a deployment that otherwise succeeded', () => {
    const fixture = render();
    const entry = row(fixture, 1);

    expect(entry.textContent).toContain('Went live');
    expect(entry.textContent).toContain('Background work: waiting for you');
    expect(fixture.componentInstance.statusLabel(DeploymentStatus.WaitingForYou)).toBe('Waiting for you');
  });
});
