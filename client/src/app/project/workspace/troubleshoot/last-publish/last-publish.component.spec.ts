import { signal } from '@angular/core';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import { of, throwError } from 'rxjs';
import { ApiService } from '../../../../core/services/api.service';
import { LoadState, ProjectWorkspaceContext } from '../../project-workspace-context.service';
import { LastPublishComponent } from './last-publish.component';

describe('LastPublishComponent', () => {
  let fixture: ComponentFixture<LastPublishComponent>;
  let api: { getDeployment: jasmine.Spy; getDeploymentLogs: jasmine.Spy };
  let reload: jasmine.Spy;

  const part = (id: string, role: string, status: string, more = {}) => ({ id, deployTargetId: id, role, providerName: 'coolify', status, ...more });
  const run = (id: string, status: string) => ({
    id,
    projectId: 'p1',
    branch: 'main',
    status,
    completedAt: new Date(Date.now() - 3600e3).toISOString(),
    targets: [
      part('t-web', 'website', 'success'),
      part('t-api', 'server', status, { failureAnalysis: status === 'failed' ? { summary: 'It broke.', canRequestClaudeFix: false } : null })
    ]
  });
  const line = (targetId: string, text: string) => ({ targetId, providerName: 'coolify', sequence: 1, line: text, loggedAt: '' });

  function open(newest: { id: string; status: string } | null, from: string | null = null, deployments = LoadState.Ready): void {
    api = {
      getDeployment: jasmine.createSpy().and.callFake((id: string) => of(run(id, newest?.status ?? 'success'))),
      getDeploymentLogs: jasmine
        .createSpy()
        .and.returnValue(of({ logs: [line('t-web', 'built the pages'), line('t-api', 'the server fell over')] }))
    };
    reload = jasmine.createSpy('reload');
    TestBed.configureTestingModule({
      imports: [LastPublishComponent],
      providers: [
        provideRouter([]),
        { provide: ApiService, useValue: api },
        {
          provide: ProjectWorkspaceContext,
          useValue: { latestDeployment: signal(newest), deploymentsState: signal(deployments), reload }
        }
      ]
    });
    fixture = TestBed.createComponent(LastPublishComponent);
    fixture.componentRef.setInput('deploymentId', from);
    fixture.detectChanges();
    // The first pass starts the loading, the second shows what came back.
    fixture.detectChanges();
  }

  const root = () => fixture.nativeElement as HTMLElement;
  const text = () => root().textContent!.replace(/\s+/g, ' ');
  const button = (label: string) => Array.from(root().querySelectorAll('button')).find((b) => b.textContent!.trim() === label);

  // The page picked the newest publish that worked, so a failed one was explained with an older log.
  it('shows the newest publish, also when it failed', () => {
    open({ id: 'd2', status: 'failed' });

    expect(api.getDeployment).toHaveBeenCalledOnceWith('d2');
    expect(text()).toContain('did not work');
    expect(text()).toContain('It broke.');

    const go = spyOn(TestBed.inject(Router), 'navigate').and.resolveTo(true);
    button('See what happened')!.click();
    expect(go).toHaveBeenCalledWith(['/projects', 'p1', 'deploy', 'd2']);
  });

  it('keeps the steps of two parts on one Coolify apart', () => {
    open({ id: 'd2', status: 'success' });

    const [website, server] = Array.from(root().querySelectorAll('.publish__part')).map((p) => p.textContent!);
    expect(website).toContain('built the pages');
    expect(website).not.toContain('fell over');
    expect(server).toContain('the server fell over');
  });

  it('shows the publish the user came from and says it is not the newest', () => {
    open({ id: 'd3', status: 'success' }, 'd2');

    expect(api.getDeployment).toHaveBeenCalledOnceWith('d2');
    expect(text()).toContain('What that publish said');
    expect(text()).toContain('an earlier publish, not the newest one');
  });

  it('tells never published from could not load', () => {
    open(null);
    expect(text()).toContain('This app has not been published.');

    TestBed.resetTestingModule();
    open(null, null, LoadState.Failed);
    expect(text()).not.toContain('has not been published');
    expect(text()).toContain('We could not load this publish.');
    button('Try again')!.click();
    expect(reload).toHaveBeenCalled();
  });

  it('tells no steps from steps that could not be loaded', () => {
    open({ id: 'd2', status: 'success' });
    api.getDeploymentLogs.and.returnValue(throwError(() => new Error('down')));
    fixture.componentInstance.load();
    fixture.detectChanges();

    expect(text()).toContain('What the last publish said');
    expect(text()).toContain('We could not load the steps.');
    expect(text()).not.toContain('No steps were written down');
  });
});
