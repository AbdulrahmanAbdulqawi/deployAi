import { TestBed } from '@angular/core/testing';
import { ActivatedRoute, Router, convertToParamMap } from '@angular/router';
import { of } from 'rxjs';
import { ApiService } from '../core/services/api.service';
import { CredentialSummary, ProviderName } from '../core/models/api.models';
import { ProjectsStore } from '../core/stores/projects.store';
import { ProjectWizardComponent } from './project-wizard.component';

/**
 * DeployAt is Coolify-only for now (2026-12-17): "Site only", "API only" and "Site and API separately"
 * lead to Vercel and Railway hosting, so the wizard stops offering them. Someone who already connected
 * one of those, or whose plan was put there, still gets them, so an existing setup is never stranded.
 */
describe('ProjectWizardComponent with Vercel and Railway hidden', () => {
  const coolify: CredentialSummary = {
    id: 'own', providerName: ProviderName.Coolify, label: 'Mine', isValid: true, instanceUrl: 'https://mine.example.com'
  };
  const vercel: CredentialSummary = { id: 'v', providerName: ProviderName.Vercel, label: 'Personal', isValid: true };

  async function create(credentials: CredentialSummary[]): Promise<ProjectWizardComponent> {
    const api = {
      listRepos: jasmine.createSpy('listRepos').and.returnValue(of({ repos: [] })),
      getUploadAvailability: jasmine.createSpy('getUploadAvailability').and.returnValue(of({ available: false, maxArchiveBytes: 0 })),
      getCredentials: jasmine.createSpy('getCredentials').and.returnValue(of({ credentials })),
      listCoolifyInfrastructure: jasmine.createSpy('listCoolifyInfrastructure').and.returnValue(of({
        projects: [], servers: [], githubApps: []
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

    const fixture = TestBed.createComponent(ProjectWizardComponent);
    fixture.detectChanges();
    return fixture.componentInstance;
  }

  it('does not offer the Vercel and Railway shapes to a Coolify user', async () => {
    const wizard = await create([coolify]);
    wizard.setDeploymentMode('coolify-fullstack');

    expect(wizard.offerLegacyModes()).toBeFalse();
  });

  it('still offers them to someone who already connected Vercel', async () => {
    const wizard = await create([coolify, vercel]);

    expect(wizard.offerLegacyModes()).toBeTrue();
  });

  it('still offers them when that shape is the one selected, so it can be seen and changed', async () => {
    const wizard = await create([coolify]);
    wizard.setDeploymentMode('both');

    expect(wizard.offerLegacyModes()).toBeTrue();
  });
});
