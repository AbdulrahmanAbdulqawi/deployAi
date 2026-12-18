import { TestBed } from '@angular/core/testing';
import { Component } from '@angular/core';
import { provideRouter } from '@angular/router';
import { RouterTestingHarness } from '@angular/router/testing';
import { of, throwError } from 'rxjs';
import { longDate } from '../../core/utils/publish-state';
import { ApiService } from '../../core/services/api.service';
import { ProjectsStore } from '../../core/stores/projects.store';
import { ToastService } from '../../shared/ui/toast/toast.service';
import { ProjectWorkspaceComponent } from './project-workspace.component';

@Component({ selector: 'app-stub-overview', standalone: true, template: '' })
class StubOverviewComponent {}

@Component({ selector: 'app-stub-activity', standalone: true, template: '' })
class StubActivityComponent {}

describe('ProjectWorkspaceComponent routing', () => {
  let api: jasmine.SpyObj<ApiService>;

  const project = (id: string) => ({
    id,
    name: `Project ${id}`,
    defaultBranch: 'main',
    githubRepoFullName: 'acme/demo',
    targets: []
  });

  beforeEach(() => {
    api = jasmine.createSpyObj('ApiService', [
      'getProject',
      'getProjectServices',
      'listDeployments',
      'getProjectDeploymentReadiness',
      'resumeAutoDeploy'
    ]);
    api.getProject.and.callFake((id: string) => of(project(id)) as any);
    api.getProjectServices.and.returnValue(of({ applicationServices: [], dataServices: [], hasManagedServer: false }) as any);
    api.listDeployments.and.returnValue(of({ deployments: [] }) as any);
    api.getProjectDeploymentReadiness.and.returnValue(of(null) as any);

    TestBed.configureTestingModule({
      providers: [
        provideRouter([
          {
            path: 'projects/:id',
            component: ProjectWorkspaceComponent,
            children: [
              { path: '', pathMatch: 'full', redirectTo: 'overview' },
              { path: 'overview', component: StubOverviewComponent },
              { path: 'activity', component: StubActivityComponent }
            ]
          }
        ]),
        { provide: ApiService, useValue: api },
        {
          provide: ProjectsStore,
          useValue: { deployingProjectId: () => null, triggerDeploy: jasmine.createSpy('triggerDeploy') }
        },
        { provide: ToastService, useValue: { error: jasmine.createSpy('error'), success: jasmine.createSpy('success') } }
      ]
    });
  });

  it('projects/:id redirects to the overview tab and loads the project once', async () => {
    const harness = await RouterTestingHarness.create();
    await harness.navigateByUrl('/projects/proj-1');

    expect(harness.routeNativeElement).toBeTruthy();
    expect(api.getProject).toHaveBeenCalledTimes(1);
    expect(api.getProject).toHaveBeenCalledWith('proj-1');
  });

  it('switching tabs under the same project does not reload it', async () => {
    const harness = await RouterTestingHarness.create();
    await harness.navigateByUrl('/projects/proj-1/overview');
    expect(api.getProject).toHaveBeenCalledTimes(1);

    await harness.navigateByUrl('/projects/proj-1/activity');
    expect(api.getProject).toHaveBeenCalledTimes(1);
  });

  it('navigating to a different project reloads it', async () => {
    const harness = await RouterTestingHarness.create();
    await harness.navigateByUrl('/projects/proj-1/overview');
    expect(api.getProject).toHaveBeenCalledTimes(1);

    await harness.navigateByUrl('/projects/proj-2/overview');
    expect(api.getProject).toHaveBeenCalledTimes(2);
    expect(api.getProject).toHaveBeenCalledWith('proj-2');
  });

  describe('header', () => {
    const open = async () => {
      const harness = await RouterTestingHarness.create();
      await harness.navigateByUrl('/projects/proj-1/overview');
      harness.detectChanges();
      const root = harness.fixture.nativeElement as HTMLElement;
      return { root, labels: () => Array.from(root.querySelectorAll('.workspace__actions button')).map((b) => b.textContent!.trim()) };
    };
    const publishes = (...statuses: string[]) =>
      api.listDeployments.and.returnValue(of({ deployments: statuses.map((status, i) => ({ id: 'd' + i, status, targets: [] })) }) as any);

    it('says a failed publish left the version before it alone, and leads with what happened', async () => {
      publishes('failed', 'success');
      const { root, labels } = await open();

      expect(root.textContent).toContain('did not work. The version before it was not replaced.');
      expect(labels()).toEqual(['See what happened', 'Try again']);
    });

    it('does not mention a version before it when there never was one', async () => {
      publishes('failed');

      expect((await open()).root.textContent).not.toContain('version before it');
    });

    it('offers to watch a publish that is running, not to start another', async () => {
      publishes('in_progress');

      expect((await open()).labels()).toEqual(['Watch it']);
    });

    it('does not call an app new when its history could not be read', async () => {
      api.listDeployments.and.returnValue(throwError(() => ({ status: 500 })));
      const { root } = await open();

      expect(root.textContent).toContain('We could not read when this app was last published.');
      expect(root.textContent).not.toContain('Not published yet');
      expect(root.querySelector('app-status-badge')).toBeNull();
    });

    // The page used to stay a grey skeleton for ever, with a toast that had already gone.
    it('says so when the app does not exist', async () => {
      api.getProject.and.returnValue(throwError(() => ({ status: 404 })));

      expect((await open()).root.textContent).toContain('We could not find this app');
    });

    it('offers another try when the app did not load', async () => {
      api.getProject.and.returnValue(throwError(() => ({ status: 500 })));
      const { root } = await open();
      expect(root.textContent).toContain('We could not load this app');

      root.querySelector<HTMLButtonElement>('.workspace__note button')!.click();

      expect(api.getProject).toHaveBeenCalledTimes(2);
    });
  });

  describe('auto-deploy held by a rollback (plan 4.8)', () => {
    let paused: boolean;

    beforeEach(() => {
      paused = true;
      api.getProject.and.callFake((id: string) =>
        of({
          ...project(id),
          autoDeployPausedByRollback: paused,
          autoDeployPausedAt: paused ? '2026-12-08T10:00:00Z' : null
        }) as any
      );
      api.resumeAutoDeploy.and.callFake(() => {
        paused = false;
        return of(undefined) as any;
      });
    });

    const banner = (harness: RouterTestingHarness): HTMLElement | null =>
      (harness.fixture.nativeElement as HTMLElement).querySelector('[data-test="auto-deploy-held"]');

    it('shows the banner with the date and a Resume button only while paused', async () => {
      const harness = await RouterTestingHarness.create();
      await harness.navigateByUrl('/projects/proj-1/overview');
      harness.detectChanges();

      const shown = banner(harness);
      expect(shown).not.toBeNull();
      expect(shown!.textContent).toContain(
        'New changes are not published by themselves, because you went back to an earlier version on'
      );
      expect(shown!.textContent).toContain(longDate('2026-12-08T10:00:00Z'));
      expect(shown!.textContent).toContain('Turn that back on');
    });

    it('does not show the banner when deploys are not held', async () => {
      paused = false;
      const harness = await RouterTestingHarness.create();
      await harness.navigateByUrl('/projects/proj-1/overview');
      harness.detectChanges();
      expect(banner(harness)).toBeNull();
    });

    it('Resume calls the API, refreshes the project and hides the banner', async () => {
      const harness = await RouterTestingHarness.create();
      await harness.navigateByUrl('/projects/proj-1/overview');
      harness.detectChanges();

      banner(harness)!.querySelector<HTMLElement>('[data-test="resume-auto-deploy"] button')!.click();
      await harness.fixture.whenStable();
      harness.detectChanges();

      expect(api.resumeAutoDeploy).toHaveBeenCalledOnceWith('proj-1');
      expect(api.getProject).toHaveBeenCalledTimes(2);
      expect(banner(harness)).toBeNull();
    });
  });
});
