import { TestBed } from '@angular/core/testing';
import { Subject, of, throwError } from 'rxjs';
import { ApiService } from '../../core/services/api.service';
import { ProjectsStore } from '../../core/stores/projects.store';
import { ToastService } from '../../shared/ui/toast/toast.service';
import { LoadState, ProjectWorkspaceContext } from './project-workspace-context.service';

describe('ProjectWorkspaceContext', () => {
  let context: ProjectWorkspaceContext;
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
      'getProjectDeploymentReadiness'
    ]);
    api.getProject.and.returnValue(of(project('proj-1')) as any);
    api.getProjectServices.and.returnValue(of({ applicationServices: [], dataServices: [], hasManagedServer: false }) as any);
    api.listDeployments.and.returnValue(of({ deployments: [] }) as any);
    api.getProjectDeploymentReadiness.and.returnValue(of(null) as any);

    TestBed.configureTestingModule({
      providers: [
        ProjectWorkspaceContext,
        { provide: ApiService, useValue: api },
        {
          provide: ProjectsStore,
          useValue: { deployingProjectId: () => null, triggerDeploy: jasmine.createSpy('triggerDeploy') }
        },
        { provide: ToastService, useValue: { error: jasmine.createSpy('error'), success: jasmine.createSpy('success') } }
      ]
    });

    context = TestBed.inject(ProjectWorkspaceContext);
  });

  it('loads the project once for a given id', () => {
    context.load('proj-1');
    expect(api.getProject).toHaveBeenCalledTimes(1);
    expect(context.project()?.id).toBe('proj-1');

    context.load('proj-1');
    expect(api.getProject).toHaveBeenCalledTimes(1);
  });

  it('reloads when the project id changes', () => {
    context.load('proj-1');
    api.getProject.and.returnValue(of(project('proj-2')) as any);

    context.load('proj-2');
    expect(api.getProject).toHaveBeenCalledTimes(2);
    expect(context.project()?.id).toBe('proj-2');
  });

  // Applyat live run, 2026-12-10: Publish on a project not yet ready only toasted "Generate split-origin
  // deployment files before publishing" and never reached Publish, which adds those files after one
  // approval (plan item 4.21) and repairs a project stored in the wrong shape first (4.19).
  it('hands an unready project to Publish rather than refusing it here', () => {
    context.load('proj-1');
    context.deploymentReadiness.set({
      isReady: false, usesSplitOrigin: true, warnings: [],
      missingFiles: [{ path: 'web/scripts/write-api-env.mjs', reason: 'Required.', severity: 'blocking' }]
    } as never);

    context.publish();

    expect(TestBed.inject(ProjectsStore).triggerDeploy).toHaveBeenCalledWith('proj-1');
  });

  it('reload() re-fetches the current project', () => {
    context.load('proj-1');
    expect(api.getProject).toHaveBeenCalledTimes(1);

    context.reload();
    expect(api.getProject).toHaveBeenCalledTimes(2);
  });

  describe('addresses', () => {
    const target = (status: string, deployUrl?: string, more = {}) => ({ providerName: 'coolify', role: 'website', status, deployUrl, ...more });
    const load = (...deployments: object[]) => {
      api.listDeployments.and.returnValue(of({ deployments }) as any);
      context.load('proj-1');
      return context.liveUrls().map((u) => u.url);
    };

    // A failed publish took "Visit site" off the page and told people the app had never been online.
    it('keeps the address of the version still online when the newest publish failed', () => {
      expect(
        load(
          { id: 'd2', status: 'failed', targets: [target('failed')] },
          { id: 'd1', status: 'success', targets: [target('success', 'https://shop.example')] }
        )
      ).toEqual(['https://shop.example']);
      expect(context.published()).toBeTrue();
    });

    it('does not show the address of an app that never went online', () => {
      expect(load({ id: 'd1', status: 'failed', targets: [target('failed', 'https://shop.example')] })).toEqual([]);
      expect(context.published()).toBeFalse();
    });

    it('leaves out an address that belonged to a removed app', () => {
      expect(
        load({ id: 'd1', status: 'success', targets: [target('success', 'https://old.example', { removed: true })] })
      ).toEqual([]);
    });
  });

  it('ignores an answer that arrives after the user has opened another app', () => {
    const slow = new Subject<any>();
    api.getProject.and.returnValue(slow);
    context.load('proj-1');
    api.getProject.and.returnValue(of(project('proj-2')) as any);
    context.load('proj-2');

    slow.next(project('proj-1'));

    expect(context.project()?.id).toBe('proj-2');
  });

  it('tells files that could not be read from files that are all there, and can ask again', () => {
    api.getProjectDeploymentReadiness.and.returnValue(throwError(() => new Error('down')));
    context.load('proj-1');
    expect(context.readinessState()).toBe(LoadState.Failed);

    api.getProjectDeploymentReadiness.and.returnValue(
      of({ isReady: true, usesSplitOrigin: true, missingFiles: [], warnings: [] }) as any
    );
    context.loadDeploymentReadiness();
    expect(context.readinessState()).toBe(LoadState.Ready);
  });
});
