import { ComponentFixture, TestBed } from '@angular/core/testing';
import { ActivatedRoute, Router, convertToParamMap } from '@angular/router';
import { of } from 'rxjs';
import { ApiService } from '../core/services/api.service';
import { ProviderName } from '../core/models/api.models';
import { ProjectsStore } from '../core/stores/projects.store';
import { ProjectWizardComponent } from './project-wizard.component';

/**
 * Plan item 4.23: a new app gets its own Coolify project. The wizard used to land a new app in a
 * project named after the repository when one existed, in the only project when there was one, and
 * otherwise asked the user to pick from a list holding every live app's project -- and the hosting
 * step opened on a list of every live Coolify app, the one choice that overwrites something running.
 * The default now is a new project named after the app, made unique against what Coolify already has,
 * and created when the app is; an existing project or app is behind "Change".
 */
describe('ProjectWizardComponent new Coolify project per app', () => {
  let fixture: ComponentFixture<ProjectWizardComponent>;
  let component: ProjectWizardComponent;
  let api: {
    listRepos: jasmine.Spy;
    getUploadAvailability: jasmine.Spy;
    getCredentials: jasmine.Spy;
    listCoolifyInfrastructure: jasmine.Spy;
    listCoolifyProjectEnvironments: jasmine.Spy;
    listProviderProjects: jasmine.Spy;
  };

  const infrastructure = (projectNames: string[]) => ({
    projects: projectNames.map((name, index) => ({ id: `proj-${index}`, name })),
    servers: [{ id: 'srv', name: 'localhost' }],
    githubApps: []
  });

  const createOptions = () =>
    (component as unknown as {
      buildCoolifyCreateOptions(isPrivate: boolean, role: 'website' | 'server'): {
        coolifyProjectUuid?: string;
        coolifyProjectName?: string;
      };
    }).buildCoolifyCreateOptions(false, 'website');

  beforeEach(async () => {
    api = {
      listRepos: jasmine.createSpy('listRepos').and.returnValue(of({ repos: [] })),
      getUploadAvailability: jasmine.createSpy('getUploadAvailability').and.returnValue(of({ available: false, maxArchiveBytes: 0 })),
      getCredentials: jasmine.createSpy('getCredentials').and.returnValue(of({ credentials: [] })),
      listCoolifyInfrastructure: jasmine.createSpy('listCoolifyInfrastructure'),
      listCoolifyProjectEnvironments: jasmine.createSpy('listCoolifyProjectEnvironments')
        .and.returnValue(of({ environments: [] })),
      listProviderProjects: jasmine.createSpy('listProviderProjects')
        .and.returnValue(of({ projects: [{ id: 'app-live', name: 'live-shop' }] }))
    };

    await TestBed.configureTestingModule({
      imports: [ProjectWizardComponent],
      providers: [
        { provide: ApiService, useValue: api },
        { provide: Router, useValue: jasmine.createSpyObj('Router', ['navigate']) },
        { provide: ActivatedRoute, useValue: { snapshot: { queryParamMap: convertToParamMap({}) } } },
        { provide: ProjectsStore, useValue: { load: jasmine.createSpy('load') } }
      ]
    }).compileComponents();

    fixture = TestBed.createComponent(ProjectWizardComponent);
    component = fixture.componentInstance;
    fixture.detectChanges();
    component.selectRepo({ fullName: 'tester/applyat', private: false, defaultBranch: 'main' } as never);
    component.selectedCoolifyCredentialId = 'cred';
  });

  it('defaults to a new Coolify project named after the app', () => {
    api.listCoolifyInfrastructure.and.returnValue(of(infrastructure(['live-shop', 'tickethub'])));

    component.loadCoolifyInfrastructure();

    expect(component.isNewCoolifyProject()).toBeTrue();
    expect(component.coolifyProjectToCreate).toBe('applyat');
    expect(createOptions().coolifyProjectName).toBe('applyat');
    expect(createOptions().coolifyProjectUuid).toBeUndefined();
  });

  // The provider reuses a project by name (so a full-stack plan's two apps share one), so a name that
  // is already taken would put the new app into whatever lives there.
  it('makes the name unique when a project of that name exists', () => {
    api.listCoolifyInfrastructure.and.returnValue(of(infrastructure(['live-shop', 'Applyat', 'applyat-2'])));

    component.loadCoolifyInfrastructure();

    expect(component.coolifyProjectToCreate).toBe('applyat-3');
    expect(createOptions().coolifyProjectName).toBe('applyat-3');
  });

  // One existing project used to be taken without asking: that is the live app's project.
  it('does not move a new app into the only existing project', () => {
    api.listCoolifyInfrastructure.and.returnValue(of(infrastructure(['live-shop'])));

    component.loadCoolifyInfrastructure();

    expect(component.isNewCoolifyProject()).toBeTrue();
    expect(createOptions().coolifyProjectUuid).toBeUndefined();
  });

  it('keeps a project the user picked when the list is read again', () => {
    api.listCoolifyInfrastructure.and.returnValue(of(infrastructure(['live-shop', 'tickethub'])));
    component.selectedCoolifyProjectUuid = 'proj-1';

    component.loadCoolifyInfrastructure();

    expect(createOptions().coolifyProjectUuid).toBe('proj-1');
  });

  it('opens the hosting step on creating a new app, not on the list of live apps', () => {
    expect(component.coolifyHostingMode()).toBe('create');
    expect(component.coolifyWebsiteHostingMode()).toBe('create');
    expect(component.coolifyServerHostingMode()).toBe('create');
  });

  it('keeps existing apps and projects behind "Change" on the hosting step', () => {
    api.listCoolifyInfrastructure.and.returnValue(of(infrastructure(['live-shop-project'])));
    component.credentials.set([{ id: 'cred', providerName: ProviderName.Coolify, label: 'Default' } as never]);
    component.loadingCredentials.set(false);
    component.setDeploymentMode('coolify');
    component.enterHostingStep();
    fixture.detectChanges();

    const text = () => fixture.nativeElement.textContent as string;
    expect(text()).toContain('New Coolify project: applyat');
    expect(text()).not.toContain('Use existing');
    expect(text()).not.toContain('live-shop');

    const change = [...fixture.nativeElement.querySelectorAll('button')]
      .find((button: HTMLButtonElement) => button.textContent?.trim() === 'Change') as HTMLButtonElement;
    change.click();
    fixture.detectChanges();

    expect(text()).toContain('Use existing');
  });
});
