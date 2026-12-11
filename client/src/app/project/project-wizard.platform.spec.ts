import { ComponentFixture, TestBed } from '@angular/core/testing';
import { ActivatedRoute, Router, convertToParamMap } from '@angular/router';
import { of } from 'rxjs';
import { ApiService } from '../core/services/api.service';
import { CredentialSummary, ProviderName } from '../core/models/api.models';
import { ProjectsStore } from '../core/stores/projects.store';
import { ProjectWizardComponent } from './project-wizard.component';

/**
 * Plan item 6.1: a user who has only signed in with GitHub deploys onto DeployAt's own servers. The
 * API lists that connection after any Coolify the user brought, so the user's own stays the default
 * and a GitHub-only user gets DeployAt's servers without being asked. On DeployAt's servers there is
 * no Coolify project or server to choose, so the wizard says where the app runs instead of offering a
 * Coolify choice the user cannot make.
 */
describe('ProjectWizardComponent on DeployAt servers', () => {
  let fixture: ComponentFixture<ProjectWizardComponent>;
  let component: ProjectWizardComponent;
  let api: {
    listRepos: jasmine.Spy;
    getCredentials: jasmine.Spy;
    listCoolifyInfrastructure: jasmine.Spy;
    listCoolifyProjectEnvironments: jasmine.Spy;
    listProviderProjects: jasmine.Spy;
  };

  const platform: CredentialSummary = {
    id: 'platform', providerName: ProviderName.Coolify, label: "DeployAt's servers", isValid: true, isPlatform: true
  };
  const own: CredentialSummary = {
    id: 'own', providerName: ProviderName.Coolify, label: 'Mine', isValid: true, instanceUrl: 'https://mine.example.com'
  };

  async function create(credentials: CredentialSummary[]): Promise<void> {
    api = {
      listRepos: jasmine.createSpy('listRepos').and.returnValue(of({ repos: [] })),
      getCredentials: jasmine.createSpy('getCredentials').and.returnValue(of({ credentials })),
      listCoolifyInfrastructure: jasmine.createSpy('listCoolifyInfrastructure').and.returnValue(of({
        projects: [], servers: [{ id: 'server-platform', name: "DeployAt's servers" }], githubApps: [],
        defaultServerId: 'server-platform'
      })),
      listCoolifyProjectEnvironments: jasmine.createSpy('listCoolifyProjectEnvironments')
        .and.returnValue(of({ environments: [] })),
      listProviderProjects: jasmine.createSpy('listProviderProjects').and.returnValue(of({ projects: [] }))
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
  }

  it('takes DeployAt servers for a user with no Coolify of their own', async () => {
    await create([platform]);

    expect(component.selectedCoolifyCredentialId).toBe('platform');
    expect(component.usesPlatform()).toBeTrue();
    expect(component.missingConnections()).toEqual([]);
  });

  it('keeps the user\'s own Coolify as the default when they have one', async () => {
    await create([own, platform]);

    expect(component.selectedCoolifyCredentialId).toBe('own');
    expect(component.usesPlatform()).toBeFalse();
  });

  it('says the app runs on DeployAt servers rather than naming a Coolify project', async () => {
    await create([platform]);
    component.selectRepo({ fullName: 'acme/shop', private: false, defaultBranch: 'main' } as never);

    component.loadCoolifyInfrastructure();

    expect(component.selectedCoolifyServerUuid).toBe('server-platform');
    expect(component.coolifyProjectSummary()).toBe("Runs on DeployAt's servers");
    expect(component.coolifyCreateBlockedReason()).toBeNull();
  });
});
