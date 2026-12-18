import { ComponentFixture, TestBed } from '@angular/core/testing';
import { ActivatedRoute, Router, convertToParamMap } from '@angular/router';
import { of } from 'rxjs';
import { DeploymentPlanKind, ProviderName } from '../core/models/api.models';
import { ApiService } from '../core/services/api.service';
import { ProjectsStore } from '../core/stores/projects.store';
import { ProjectWizardComponent } from './project-wizard.component';

/**
 * A project the wizard creates is born bound to the detected unit it was planned from (plan item
 * 1.33). Left unbound, its first deploy guessed a binding from the stored folders, and the guess's
 * fallback rules could pick a different unit from the one the Coolify app was just created from —
 * then outrank the exact match forever after. The wizard holds the answer: Coolify's creation
 * response names the unit it built from, and the plan part names the one it planned.
 */
describe('ProjectWizardComponent detection binding', () => {
  let fixture: ComponentFixture<ProjectWizardComponent>;
  let component: ProjectWizardComponent;
  let api: {
    listRepos: jasmine.Spy;
    getUploadAvailability: jasmine.Spy;
    getCredentials: jasmine.Spy;
    getEnvSchema: jasmine.Spy;
    createCoolifyProject: jasmine.Spy;
    createProjectFromPlan: jasmine.Spy;
    triggerDeployment: jasmine.Spy;
  };

  type Detection = { unitPath?: string | null; builder?: string | null; reason?: string | null } | undefined;

  const coolifyCreates = (byRole: Record<'website' | 'server', Detection>) =>
    api.createCoolifyProject.and.callFake(
      (_cred: string, name: string, _repo: string, _branch: string, options: { role?: 'website' | 'server' }) => {
        const role = options?.role ?? 'server';
        const detection = byRole[role];
        return of({
          project: { id: `${role}-app`, name },
          ...(detection === undefined ? {} : { detection })
        });
      }
    );

  const sentParts = (): Record<string, Record<string, unknown>> => {
    expect(api.createProjectFromPlan).toHaveBeenCalledTimes(1);
    const payload = api.createProjectFromPlan.calls.mostRecent().args[0] as { parts: Record<string, unknown>[] };
    return Object.fromEntries(payload.parts.map(part => [part['role'] as string, part]));
  };

  const planFullStack = (unitPaths: { website?: string; server?: string } = {}) => {
    const website = {
      role: 'website',
      providerName: ProviderName.Coolify,
      rootDirectory: 'web',
      framework: 'vite',
      ...(unitPaths.website === undefined ? {} : { unitPath: unitPaths.website })
    };
    const server = {
      role: 'server',
      providerName: ProviderName.Coolify,
      rootDirectory: 'backend',
      serviceDirectory: 'backend/src/Api',
      framework: 'dotnet',
      ...(unitPaths.server === undefined ? {} : { unitPath: unitPaths.server })
    };
    component.deploymentPlan.set({
      parts: [website, server],
      confidence: 'high',
      plainSummary: '',
      planKind: DeploymentPlanKind.CoolifyFullStack
    } as never);
    component.activePlanParts.set([website, server] as never);
    component.deploymentMode = 'coolify-fullstack';
    component.newCoolifyWebsiteProjectName = 'shop-web';
    component.newCoolifyServerProjectName = 'shop-api';
  };

  beforeEach(async () => {
    api = {
      listRepos: jasmine.createSpy('listRepos').and.returnValue(of({ repos: [] })),
      getUploadAvailability: jasmine.createSpy('getUploadAvailability').and.returnValue(of({ available: false, maxArchiveBytes: 0 })),
      getCredentials: jasmine.createSpy('getCredentials').and.returnValue(of({ credentials: [] })),
      getEnvSchema: jasmine.createSpy('getEnvSchema').and.returnValue(of({ vars: [], inconclusive: false, searchedIn: [] })),
      createCoolifyProject: jasmine.createSpy('createCoolifyProject'),
      createProjectFromPlan: jasmine.createSpy('createProjectFromPlan').and.returnValue(of({ id: 'project-1' })),
      triggerDeployment: jasmine.createSpy('triggerDeployment').and.returnValue(of({ deploymentId: 'dep-1' }))
    };

    await TestBed.configureTestingModule({
      imports: [ProjectWizardComponent],
      providers: [
        { provide: ApiService, useValue: api },
        { provide: Router, useValue: jasmine.createSpyObj('Router', { navigate: Promise.resolve(true) }) },
        { provide: ActivatedRoute, useValue: { snapshot: { queryParamMap: convertToParamMap({}) } } },
        { provide: ProjectsStore, useValue: { load: jasmine.createSpy('load'), refresh: jasmine.createSpy('refresh'), publishWithApproval: jasmine.createSpy('publishWithApproval').and.resolveTo(null) } }
      ]
    }).compileComponents();

    fixture = TestBed.createComponent(ProjectWizardComponent);
    component = fixture.componentInstance;
    fixture.detectChanges();

    component.credentials.set([{ id: 'cred-coolify', providerName: ProviderName.Coolify, label: 'Default', isValid: true }]);
    component.selectedCoolifyCredentialId = 'cred-coolify';
    component.selectedRepo.set({ fullName: 'tester/shop', private: false } as never);
    component.selectedBranch.set('main');
  });

  it('sends the unit Coolify creation detected, for the role it was created for', () => {
    planFullStack({ website: 'web', server: 'backend' });
    coolifyCreates({
      website: { unitPath: 'apps/web', builder: 'Vite', reason: null },
      server: { unitPath: 'backend/src/Api', builder: 'Dotnet', reason: null }
    });

    component.deployFromPlan();

    const parts = sentParts();
    expect(parts['website']['detectionUnitPath']).toBe('apps/web');
    expect(parts['server']['detectionUnitPath']).toBe('backend/src/Api');
    expect(component.error()).toBeNull();
  });

  it('keeps a detected repository root, which is a binding and not an absence', () => {
    planFullStack({ server: 'backend' });
    coolifyCreates({
      website: undefined,
      server: { unitPath: '', builder: 'Dotnet', reason: null }
    });

    component.deployFromPlan();

    expect(sentParts()['server']['detectionUnitPath']).toBe('');
  });

  it("falls back to the plan part's unit when creation could not detect one", () => {
    planFullStack({ website: 'web', server: 'backend/src/Api' });
    coolifyCreates({
      website: undefined,
      server: { unitPath: null, builder: null, reason: 'DeployAt has no GitHub access to read the repository with' }
    });

    component.deployFromPlan();

    const parts = sentParts();
    expect(parts['website']['detectionUnitPath']).toBe('web');
    expect(parts['server']['detectionUnitPath']).toBe('backend/src/Api');
  });

  it('sends no unit when neither creation nor the plan named one', () => {
    planFullStack();
    coolifyCreates({ website: undefined, server: { unitPath: null, reason: 'detection failed' } });

    component.deployFromPlan();

    const parts = sentParts();
    expect('detectionUnitPath' in parts['website']).toBeFalse();
    expect('detectionUnitPath' in parts['server']).toBeFalse();
  });

  it('uses the plan part for an application picked rather than created', () => {
    planFullStack({ server: 'backend/src/Api' });
    component.selectedCoolifyWebsiteProjectId.set('existing-web');
    component.selectedCoolifyServerProjectId.set('existing-api');

    component.deployFromPlan();

    expect(api.createCoolifyProject).not.toHaveBeenCalled();
    const parts = sentParts();
    expect(parts['server']['detectionUnitPath']).toBe('backend/src/Api');
    expect('detectionUnitPath' in parts['website']).toBeFalse();
  });
});
