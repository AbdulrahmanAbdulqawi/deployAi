import { TestBed } from '@angular/core/testing';
import { ActivatedRoute, convertToParamMap } from '@angular/router';
import { provideRouter } from '@angular/router';
import { signal } from '@angular/core';
import { of } from 'rxjs';
import { ApiService } from '../../../core/services/api.service';
import { ProjectDetail } from '../../../core/models/api.models';
import { ToastService } from '../../../shared/ui/toast/toast.service';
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
