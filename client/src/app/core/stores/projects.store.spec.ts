import { TestBed } from '@angular/core/testing';
import { Router } from '@angular/router';
import { of } from 'rxjs';
import { ProjectsStore } from './projects.store';
import { ApiService } from '../services/api.service';
import { PublishResult, PublishStatus } from '../models/api.models';
import { ConfirmService } from '../../shared/ui/confirm/confirm.service';
import { ToastService } from '../../shared/ui/toast/toast.service';

// Plan item 4.21: Publish asks one question when DeployAt has files to add, and that is the only step.
// Before it a first deploy was a readiness score, "Fix setup", a pull request to merge, then Publish again.
describe('ProjectsStore publish', () => {
  let api: jasmine.SpyObj<ApiService>;
  let confirm: jasmine.SpyObj<ConfirmService>;
  let toast: jasmine.SpyObj<ToastService>;
  let router: jasmine.SpyObj<Router>;
  let store: ProjectsStore;

  const started: PublishResult = {
    status: PublishStatus.Started, deploymentId: 'd1', filesToAdd: [], filesToFix: []
  };
  const needsApproval: PublishResult = {
    status: PublishStatus.NeedsApproval, deploymentId: null, filesToAdd: ['docker-compose.coolify.yml', 'web/Dockerfile'], filesToFix: []
  };

  beforeEach(() => {
    sessionStorage.clear();
    api = jasmine.createSpyObj<ApiService>('ApiService', ['publish', 'getProjects']);
    confirm = jasmine.createSpyObj<ConfirmService>('ConfirmService', ['ask']);
    toast = jasmine.createSpyObj<ToastService>('ToastService', ['error', 'success']);
    router = jasmine.createSpyObj<Router>('Router', ['navigate']);
    router.navigate.and.resolveTo(true);
    TestBed.configureTestingModule({
      providers: [
        { provide: ApiService, useValue: api },
        { provide: ConfirmService, useValue: confirm },
        { provide: ToastService, useValue: toast },
        { provide: Router, useValue: router }
      ]
    });
    store = TestBed.inject(ProjectsStore);
  });

  it('opens the deployment when Publish starts one, with no question', async () => {
    api.publish.and.returnValue(of(started));

    await store.triggerDeploy('p1');

    expect(api.publish).toHaveBeenCalledOnceWith('p1', false);
    expect(confirm.ask).not.toHaveBeenCalled();
    expect(router.navigate).toHaveBeenCalledWith(['/projects', 'p1', 'deploy', 'd1']);
  });

  it('names the files once and publishes with the approval', async () => {
    api.publish.and.returnValues(of(needsApproval), of(started));
    confirm.ask.and.resolveTo(true);

    await store.triggerDeploy('p1');

    expect(confirm.ask.calls.mostRecent().args[0].message).toContain('web/Dockerfile');
    expect(api.publish.calls.allArgs()).toEqual([['p1', false], ['p1', true]]);
    expect(router.navigate).toHaveBeenCalledWith(['/projects', 'p1', 'deploy', 'd1']);
  });

  it('publishes nothing when the user declines', async () => {
    api.publish.and.returnValue(of(needsApproval));
    api.getProjects.and.returnValue(of({ projects: [] }));
    confirm.ask.and.resolveTo(false);

    await store.triggerDeploy('p1');

    expect(api.publish).toHaveBeenCalledTimes(1);
    expect(router.navigate).not.toHaveBeenCalled();
    expect(store.deployingProjectId()).toBeNull();
  });

  it('says what only the user can fix when publishing is blocked', async () => {
    api.publish.and.returnValue(of<PublishResult>({
      status: PublishStatus.Blocked, deploymentId: null, filesToAdd: [],
      filesToFix: [{ path: 'src/Api/appsettings.Production.json', reason: 'Needs your database name.', severity: 'blocking' }],
      message: 'Add src/Api/appsettings.Production.json.'
    }));
    api.getProjects.and.returnValue(of({ projects: [] }));

    await store.triggerDeploy('p1');

    expect(toast.error).toHaveBeenCalledWith('Add src/Api/appsettings.Production.json.');
    expect(confirm.ask).not.toHaveBeenCalled();
  });
});
