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
    getUploadAvailability: jasmine.Spy;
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

  const installUrl = 'https://github.com/apps/deployat/installations/new';

  async function create(
    credentials: CredentialSummary[],
    githubApp: { githubAppInstalled?: boolean | null; githubAppInstallUrl?: string | null } = {}
  ): Promise<void> {
    api = {
      listRepos: jasmine.createSpy('listRepos').and.returnValue(of({ repos: [] })),
      getUploadAvailability: jasmine.createSpy('getUploadAvailability').and.returnValue(of({ available: false, maxArchiveBytes: 0 })),
      getCredentials: jasmine.createSpy('getCredentials').and.returnValue(of({ credentials })),
      listCoolifyInfrastructure: jasmine.createSpy('listCoolifyInfrastructure').and.returnValue(of({
        projects: [], servers: [{ id: 'server-platform', name: "DeployAt's servers" }], githubApps: [],
        defaultServerId: 'server-platform', ...githubApp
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

  /*
   * Plan item 6.7: on DeployAt's servers every app builds through DeployAt's one GitHub App, so a
   * private repository raises no "which GitHub App" question; whether that app is installed on the
   * repository is the only thing the user may have to act on.
   */
  it('asks no GitHub App question for a private repository on DeployAt servers', async () => {
    await create([platform], { githubAppInstalled: true, githubAppInstallUrl: installUrl });
    component.selectRepo({ fullName: 'acme/shop', private: true, defaultBranch: 'main' } as never);

    component.loadCoolifyInfrastructure();

    expect(component.requiresCoolifyGithubApp()).toBeFalse();
    expect(component.coolifyCreateBlockedReason()).toBeNull();
    expect(component.platformGithubAppInstall()).toBeNull();
  });

  it('tells the user to install DeployAt GitHub App on the repository, with a link, and blocks creating', async () => {
    await create([platform], { githubAppInstalled: false, githubAppInstallUrl: installUrl });
    component.selectRepo({ fullName: 'acme/shop', private: true, defaultBranch: 'main' } as never);

    component.loadCoolifyInfrastructure();
    fixture.detectChanges();

    expect(component.coolifyCreateBlockedReason()).toContain('acme/shop');
    expect(component.coolifyCreateBlockedReason()).toContain('Install');
    const link = fixture.nativeElement.querySelector(`a[href="${installUrl}"]`) as HTMLAnchorElement | null;
    expect(link).withContext('install link').not.toBeNull();
    expect(link!.textContent).toContain('Install');
  });

  it('checks again when the user says they installed it', async () => {
    await create([platform], { githubAppInstalled: false, githubAppInstallUrl: installUrl });
    component.selectRepo({ fullName: 'acme/shop', private: false, defaultBranch: 'main' } as never);
    component.loadCoolifyInfrastructure();
    fixture.detectChanges();
    const before = api.listCoolifyInfrastructure.calls.count();

    (fixture.nativeElement.querySelector('[data-test="platform-github-app-recheck"]') as HTMLButtonElement).click();

    expect(api.listCoolifyInfrastructure.calls.count()).toBe(before + 1);
  });

  it('says it could not confirm the app can read the repository, without blocking, when that could not be told', async () => {
    await create([platform], { githubAppInstalled: null, githubAppInstallUrl: installUrl });
    component.selectRepo({ fullName: 'acme/shop', private: true, defaultBranch: 'main' } as never);

    component.loadCoolifyInfrastructure();
    fixture.detectChanges();

    expect(component.coolifyCreateBlockedReason()).toBeNull();
    expect(component.platformGithubAppInstall()?.blocking).toBeFalse();
    expect(fixture.nativeElement.querySelector(`a[href="${installUrl}"]`)).not.toBeNull();
  });

  it('leaves the user\'s own Coolify GitHub App question as it was', async () => {
    await create([own], { githubAppInstalled: false, githubAppInstallUrl: installUrl });
    component.selectRepo({ fullName: 'acme/shop', private: true, defaultBranch: 'main' } as never);

    component.loadCoolifyInfrastructure();

    expect(component.platformGithubAppInstall()).toBeNull();
    expect(component.coolifyCreateBlockedReason()).toBe('Connect a GitHub App in Coolify to deploy private repositories.');
  });
});
