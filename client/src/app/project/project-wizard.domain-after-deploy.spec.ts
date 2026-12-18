import { ComponentFixture, TestBed } from '@angular/core/testing';
import { ActivatedRoute, Router, convertToParamMap } from '@angular/router';
import { of } from 'rxjs';
import { DeploymentPlanKind, ProviderName } from '../core/models/api.models';
import { ApiService } from '../core/services/api.service';
import { ProjectsStore } from '../core/stores/projects.store';
import { ProjectWizardComponent } from './project-wizard.component';

/**
 * Plan item 4.25: the domain comes after the first deploy. The wizard asked for one on a compose plan,
 * but a compose app's domain cannot route until a deploy has parsed its compose file, so asking up
 * front only delayed the first deploy; the app publishes on its free address and the domain is added
 * from the project's Domains page. A domain an older client or a kept wizard state still sends is used.
 */
describe('ProjectWizardComponent domain after the first deploy', () => {
  let fixture: ComponentFixture<ProjectWizardComponent>;
  let component: ProjectWizardComponent;

  const composeParts = [
    { role: 'website', providerName: ProviderName.Coolify, rootDirectory: 'web', framework: 'angular' },
    { role: 'server', providerName: ProviderName.Coolify, rootDirectory: 'api', framework: 'dotnet' }
  ];

  beforeEach(async () => {
    await TestBed.configureTestingModule({
      imports: [ProjectWizardComponent],
      providers: [
        {
          provide: ApiService,
          useValue: {
            listRepos: jasmine.createSpy('listRepos').and.returnValue(of({ repos: [] })),
            getUploadAvailability: jasmine.createSpy('getUploadAvailability').and.returnValue(of({ available: false, maxArchiveBytes: 0 })),
            getCredentials: jasmine.createSpy('getCredentials').and.returnValue(of({ credentials: [] }))
          }
        },
        { provide: Router, useValue: jasmine.createSpyObj('Router', ['navigate']) },
        { provide: ActivatedRoute, useValue: { snapshot: { queryParamMap: convertToParamMap({}) } } },
        { provide: ProjectsStore, useValue: { load: jasmine.createSpy('load') } }
      ]
    }).compileComponents();

    fixture = TestBed.createComponent(ProjectWizardComponent);
    component = fixture.componentInstance;
    fixture.detectChanges();
    component.selectRepo({ fullName: 'acme/breeze', private: false, defaultBranch: 'main' } as never);
    component.deploymentPlan.set({
      parts: composeParts,
      confidence: 'high',
      plainSummary: 'One compose app.',
      planKind: DeploymentPlanKind.CoolifyCompose
    } as never);
    component.activePlanParts.set(composeParts as never);
    component.step.set(3);
  });

  it('does not ask for a domain on a compose plan', () => {
    fixture.detectChanges();

    expect(fixture.nativeElement.textContent).toContain('One compose app.');
    expect(fixture.nativeElement.querySelector('input[placeholder="breeze.example.com"]')).toBeNull();
    expect(fixture.nativeElement.textContent).not.toContain('Domain for this app');
  });

  it('says the app publishes on a free address and the domain is added afterwards', () => {
    fixture.detectChanges();

    expect(fixture.nativeElement.textContent).toContain('free address');
  });

  it('still sends a domain that was already set, rather than dropping it', () => {
    component.customDomain = 'breeze.example.com';

    const options = (component as unknown as {
      buildCoolifyCreateOptions(isPrivate: boolean, role: 'website' | 'server'): { customDomain?: string };
    }).buildCoolifyCreateOptions(false, 'website');

    expect(options.customDomain).toBe('breeze.example.com');
  });
});
