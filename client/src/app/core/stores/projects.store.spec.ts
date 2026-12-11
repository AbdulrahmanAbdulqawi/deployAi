import { TestBed } from '@angular/core/testing';
import { Router } from '@angular/router';
import { of } from 'rxjs';
import { ProjectsStore } from './projects.store';
import { ApiService } from '../services/api.service';
import { BranchCheck, BranchDivergenceKind, PublishResult, PublishStatus } from '../models/api.models';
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
  const nothingToSay: BranchCheck = { kind: BranchDivergenceKind.None, warning: null, aheadBy: 0, behindBy: 0 };
  const diverged: BranchCheck = {
    kind: BranchDivergenceKind.Diverged,
    warning: "The branch you're deploying, feature-x, is 5 commits ahead and 22 commits behind main, your repository's default branch.",
    aheadBy: 5,
    behindBy: 22
  };

  beforeEach(() => {
    sessionStorage.clear();
    api = jasmine.createSpyObj<ApiService>('ApiService', ['publish', 'getProjects', 'checkPublishBranch']);
    api.checkPublishBranch.and.returnValue(of(nothingToSay));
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

  // Plan item 5.2, standing rule "detect divergence before deploying": the user reads how far the branch is
  // from the default branch before anything is deployed, in the confirm step, and can still go ahead.
  describe('branch divergence', () => {
    it('shows the warning in the confirm before publishing, and publishes when the user goes ahead', async () => {
      api.checkPublishBranch.and.returnValue(of(diverged));
      api.publish.and.returnValue(of(started));
      confirm.ask.and.callFake(async () => {
        expect(api.publish).not.toHaveBeenCalled();
        return true;
      });

      await store.triggerDeploy('p1');

      expect(api.checkPublishBranch).toHaveBeenCalledOnceWith('p1');
      expect(confirm.ask).toHaveBeenCalledTimes(1);
      expect(confirm.ask.calls.mostRecent().args[0].message).toBe(diverged.warning!);
      expect(confirm.ask.calls.mostRecent().args[0].confirmLabel).toBe('Publish anyway');
      expect(api.publish).toHaveBeenCalledOnceWith('p1', false);
      expect(router.navigate).toHaveBeenCalledWith(['/projects', 'p1', 'deploy', 'd1']);
    });

    it('publishes nothing when the user stops at the warning', async () => {
      api.checkPublishBranch.and.returnValue(of(diverged));
      api.getProjects.and.returnValue(of({ projects: [] }));
      confirm.ask.and.resolveTo(false);

      await store.triggerDeploy('p1');

      expect(api.publish).not.toHaveBeenCalled();
      expect(router.navigate).not.toHaveBeenCalled();
    });

    it('shows "could not compare" as its own warning rather than saying nothing', async () => {
      const couldNot: BranchCheck = {
        kind: BranchDivergenceKind.CouldNotCompare,
        warning: 'DeployAt could not compare feature-x with main: GitHub could not be reached.',
        aheadBy: 0,
        behindBy: 0
      };
      api.checkPublishBranch.and.returnValue(of(couldNot));
      api.publish.and.returnValue(of(started));
      confirm.ask.and.resolveTo(true);

      await store.triggerDeploy('p1');

      expect(confirm.ask.calls.mostRecent().args[0].message).toBe(couldNot.warning!);
      expect(api.publish).toHaveBeenCalledOnceWith('p1', false);
    });

    it('asks nothing about the branch when there is nothing to say', async () => {
      api.publish.and.returnValue(of(started));

      await store.publishWithApproval('p1');

      expect(api.checkPublishBranch).toHaveBeenCalledOnceWith('p1');
      expect(confirm.ask).not.toHaveBeenCalled();
    });
  });
});
