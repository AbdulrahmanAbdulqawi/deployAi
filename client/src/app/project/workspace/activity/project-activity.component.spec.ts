import { TestBed } from '@angular/core/testing';
import { ActivatedRoute, convertToParamMap } from '@angular/router';
import { provideRouter } from '@angular/router';
import { signal } from '@angular/core';
import { of } from 'rxjs';
import { ApiService } from '../../../core/services/api.service';
import { DeploymentStatus, DeploymentSummary, ProjectDetail } from '../../../core/models/api.models';
import { ToastService } from '../../../shared/ui/toast/toast.service';
import { ConfirmService } from '../../../shared/ui/confirm/confirm.service';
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
        { provide: ToastService, useValue: jasmine.createSpyObj('ToastService', ['success', 'error']) },
        { provide: ProjectWorkspaceContext, useValue: workspace },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: convertToParamMap({ id: 'p-1' }) } } }
      ]
    });
  });

  it('reloads the deployments and refreshes the workspace project after a rollback', () => {
    const fixture = TestBed.createComponent(ProjectActivityComponent);
    fixture.detectChanges();
    api.listDeployments.calls.reset();

    fixture.componentInstance.onRolledBack();

    expect(api.listDeployments).toHaveBeenCalledWith('p-1');
    expect(api.getProject).toHaveBeenCalledWith('p-1');
    expect(workspace.project()).toBe(held);
  });

  it('does not write the project back when the user has moved to another app meanwhile', () => {
    const fixture = TestBed.createComponent(ProjectActivityComponent);
    fixture.detectChanges();
    workspace.projectId.set('p-2');

    fixture.componentInstance.onRolledBack();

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
        { provide: ToastService, useValue: jasmine.createSpyObj('ToastService', ['success', 'error']) },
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

  it('shows a push that deployed nothing as a quiet "Nothing to deploy" entry listing each service and why', () => {
    const fixture = render();
    const entry = row(fixture, 0);

    expect(entry.classList).toContain('history__row--quiet');
    expect(entry.textContent).toContain('Nothing to deploy');
    expect(entry.textContent).not.toContain('Pending');
    expect(entry.textContent).not.toContain('Failed');
    expect(entry.textContent).toContain('Your site');
    expect(entry.textContent).toContain('nothing under web/ changed');
    expect(entry.textContent).toContain('Your API');
    expect(entry.textContent).toContain('nothing under api/ changed');
    expect(entry.querySelector('app-ui-button')).withContext('no Restore on a push that deployed nothing').toBeNull();
  });

  it('leaves a push that deployed nothing out of the deploy count and the success rate', () => {
    const fixture = render();

    expect(fixture.componentInstance.successRate()).toBe(100);
    expect(fixture.componentInstance.deployCount()).toBe(1);
  });

  it('says a service waits for you on a deployment that otherwise succeeded', () => {
    const fixture = render();
    const entry = row(fixture, 1);

    expect(entry.textContent).toContain('Success');
    expect(entry.textContent).toContain('Waiting for you');
    expect(fixture.componentInstance.statusLabel(DeploymentStatus.WaitingForYou)).toBe('Waiting for you');
  });
});

/**
 * Plan item 4.39. On Coolify, Restore now goes back through the release rollback (4.7): it puts back the
 * settings the earlier version ran with and holds new pushes. It used to start with no warning at all, so
 * the button that undoes settings said less than "Go back to this version", which says the same thing.
 */
describe('ProjectActivityComponent restore', () => {
  const failedOn = (providerName: string): DeploymentSummary => ({
    id: `d-${providerName}`,
    branch: 'main',
    status: DeploymentStatus.Failed,
    targets: [{ providerName, role: 'server', status: DeploymentStatus.Failed }]
  });

  let api: jasmine.SpyObj<ApiService>;
  let confirm: jasmine.SpyObj<ConfirmService>;

  function render(deployment: DeploymentSummary) {
    api = jasmine.createSpyObj('ApiService', ['listDeployments', 'getProject', 'getReleases', 'rollbackRelease', 'restoreDeployment']);
    api.listDeployments.and.returnValue(of({ deployments: [deployment] }) as any);
    api.getReleases.and.returnValue(of({ services: [] }) as any);
    api.getProject.and.returnValue(of({ id: 'p-1' }) as any);
    api.restoreDeployment.and.returnValue(
      of({ deploymentId: deployment.id, status: 'partial', targets: [{ providerName: 'coolify', status: 'going_back' }] }) as any
    );
    confirm = jasmine.createSpyObj('ConfirmService', ['ask']);
    confirm.ask.and.resolveTo(true);
    TestBed.configureTestingModule({
      imports: [ProjectActivityComponent],
      providers: [
        provideRouter([]),
        { provide: ApiService, useValue: api },
        { provide: ConfirmService, useValue: confirm },
        { provide: ToastService, useValue: jasmine.createSpyObj('ToastService', ['success', 'error']) },
        { provide: ActivatedRoute, useValue: { snapshot: { paramMap: convertToParamMap({ id: 'p-1' }) } } }
      ]
    });
    const fixture = TestBed.createComponent(ProjectActivityComponent);
    fixture.detectChanges();
    return fixture;
  }

  it('on Coolify, warns that newer settings are undone, migrations are not, and pushes are held, before restoring', async () => {
    const deployment = failedOn('coolify');
    const fixture = render(deployment);

    await fixture.componentInstance.restoreDeployment(deployment, new Event('click'));

    expect(confirm.ask).toHaveBeenCalledTimes(1);
    const message = confirm.ask.calls.mostRecent().args[0].message;
    expect(message).toContain('Setting changes made since then are undone.');
    expect(message).toContain('Database migrations are not undone. New pushes will be held until you resume.');
    expect(api.restoreDeployment).toHaveBeenCalledOnceWith('d-coolify');
  });

  it('on Coolify, restores nothing when the warning is declined', async () => {
    const deployment = failedOn('coolify');
    const fixture = render(deployment);
    confirm.ask.and.resolveTo(false);

    await fixture.componentInstance.restoreDeployment(deployment, new Event('click'));

    expect(confirm.ask).toHaveBeenCalled();
    expect(api.restoreDeployment).not.toHaveBeenCalled();
  });

  it('on Railway, restores as before without asking', async () => {
    const deployment = failedOn('railway');
    const fixture = render(deployment);

    await fixture.componentInstance.restoreDeployment(deployment, new Event('click'));

    expect(confirm.ask).not.toHaveBeenCalled();
    expect(api.restoreDeployment).toHaveBeenCalledOnceWith('d-railway');
  });
});
