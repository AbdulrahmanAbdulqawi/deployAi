import { ComponentFixture, TestBed } from '@angular/core/testing';
import { ActivatedRoute, Router, convertToParamMap } from '@angular/router';
import { of } from 'rxjs';
import { ApiService } from '../core/services/api.service';
import { ProviderName } from '../core/models/api.models';
import { ProjectsStore } from '../core/stores/projects.store';
import { ProjectWizardComponent } from './project-wizard.component';

/**
 * Plan item 4.24: the Coolify server and GitHub App are asked once per connection, and the answer the
 * API remembers (or the only GitHub App that can read the repository) is taken without asking again.
 *
 * Found 2026-12-10 against the test API: with two servers the hosting step's Server select rendered
 * blank -- it had no "choose" entry, so nothing read as unchosen -- and Create stayed enabled, so the
 * API's `coolify_server_ambiguous` refusal was the first the user heard of the question.
 */
describe('ProjectWizardComponent remembered Coolify choices', () => {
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

  const twoServers = [{ id: 'srv-local', name: 'localhost' }, { id: 'srv-hel1', name: 'hetzner-hel1' }];
  const twoApps = [{ id: 'gh-personal', name: 'Personal' }, { id: 'gh-work', name: 'Work org' }];

  beforeEach(async () => {
    api = {
      listRepos: jasmine.createSpy('listRepos').and.returnValue(of({ repos: [] })),
      getUploadAvailability: jasmine.createSpy('getUploadAvailability').and.returnValue(of({ available: false, maxArchiveBytes: 0 })),
      getCredentials: jasmine.createSpy('getCredentials').and.returnValue(of({ credentials: [] })),
      listCoolifyInfrastructure: jasmine.createSpy('listCoolifyInfrastructure'),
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
    component.selectRepo({ fullName: 'acme/shop', private: true, defaultBranch: 'main' } as never);
    component.selectedCoolifyCredentialId = 'cred';
  });

  it('asks the API about this repository, so it can say which GitHub App reads it', () => {
    api.listCoolifyInfrastructure.and.returnValue(of({ projects: [], servers: twoServers, githubApps: twoApps }));

    component.loadCoolifyInfrastructure();

    expect(api.listCoolifyInfrastructure).toHaveBeenCalledWith('cred', 'acme/shop');
  });

  it('takes the server and GitHub App the API remembered instead of asking again', () => {
    api.listCoolifyInfrastructure.and.returnValue(of({
      projects: [],
      servers: twoServers,
      githubApps: twoApps,
      defaultServerId: 'srv-hel1',
      defaultGithubAppId: 'gh-work'
    }));

    component.loadCoolifyInfrastructure();

    expect(component.selectedCoolifyServerUuid).toBe('srv-hel1');
    expect(component.selectedCoolifyGithubAppId).toBe('gh-work');
    expect(component.coolifyCreateBlockedReason()).toBeNull();
  });

  it('refuses to create until a server is chosen when there are several', () => {
    api.listCoolifyInfrastructure.and.returnValue(of({ projects: [], servers: twoServers, githubApps: twoApps, defaultGithubAppId: 'gh-work' }));

    component.loadCoolifyInfrastructure();

    expect(component.selectedCoolifyServerUuid).toBe('');
    expect(component.coolifyCreateBlockedReason()).toBe('Choose the server this app runs on.');
  });

  it('shows the unchosen server as unchosen on the hosting step, before Create', async () => {
    api.listCoolifyInfrastructure.and.returnValue(of({ projects: [], servers: twoServers, githubApps: twoApps, defaultGithubAppId: 'gh-work' }));
    component.credentials.set([{ id: 'cred', providerName: ProviderName.Coolify, label: 'Default' } as never]);
    component.loadingCredentials.set(false);
    component.setDeploymentMode('coolify');
    component.enterHostingStep();
    fixture.detectChanges();
    await fixture.whenStable();

    const select = fixture.nativeElement.querySelector('select[aria-label="Server"]') as HTMLSelectElement | null;
    expect(select).not.toBeNull();
    expect(select!.selectedOptions[0]?.textContent?.trim()).toBe('Choose a server…');
    expect(fixture.nativeElement.textContent).toContain('Choose the server this app runs on.');
  });
});
