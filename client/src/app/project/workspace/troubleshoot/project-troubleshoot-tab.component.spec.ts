import { ComponentFixture, TestBed } from '@angular/core/testing';
import { NO_ERRORS_SCHEMA } from '@angular/core';
import { ActivatedRoute, convertToParamMap, Router } from '@angular/router';
import { of } from 'rxjs';
import { ApiService } from '../../../core/services/api.service';
import { DeploymentReadinessResult } from '../../../core/models/api.models';
import { DeploymentSetupPanelComponent } from '../../../shared/deployment-setup-panel/deployment-setup-panel.component';
import { DeploymentVerificationPanelComponent } from '../../../shared/deployment-verification-panel/deployment-verification-panel.component';
import { ProviderStatusCardComponent } from '../../../shared/provider-status-card/provider-status-card.component';
import { ProjectTroubleshootTabComponent } from './project-troubleshoot-tab.component';

/**
 * Applyat (2026-12-10): a compose app's deploy failed, "Fix setup" led here, and the page offered no
 * setup at all — the panel showed only for split-origin apps, and only with AI on, though setup needs
 * neither — while the copy talked about split origin, Vercel and Railway to an app on Coolify.
 */
describe('ProjectTroubleshootTabComponent setup panel', () => {
  let fixture: ComponentFixture<ProjectTroubleshootTabComponent>;

  const composeReadiness: DeploymentReadinessResult = {
    isReady: false,
    usesSplitOrigin: false,
    usesSingleOriginCompose: true,
    missingFiles: [{ path: 'docker-compose.coolify.yml', reason: 'missing', severity: 'blocking' }],
    warnings: []
  };

  async function render(readiness: DeploymentReadinessResult, aiEnabled: boolean): Promise<void> {
    localStorage.setItem('deployai-ai-setup-enabled', aiEnabled ? 'true' : 'false');
    const api = {
      getAiSetupPreference: jasmine.createSpy('getAiSetupPreference').and.returnValue(of({ enabled: aiEnabled })),
      getProject: jasmine.createSpy('getProject').and.returnValue(of({
        id: 'p1', name: 'applyat', githubRepoFullName: 'tester/applyat', defaultBranch: 'main', targets: []
      })),
      listDeployments: jasmine.createSpy('listDeployments').and.returnValue(of({ deployments: [] })),
      getProjectDeploymentReadiness: jasmine.createSpy('getProjectDeploymentReadiness').and.returnValue(of(readiness))
    };

    await TestBed.configureTestingModule({
      imports: [ProjectTroubleshootTabComponent],
      providers: [
        { provide: ApiService, useValue: api },
        { provide: Router, useValue: jasmine.createSpyObj('Router', ['navigate']) },
        {
          provide: ActivatedRoute,
          useValue: { snapshot: { paramMap: convertToParamMap({ id: 'p1' }), queryParamMap: convertToParamMap({}) } }
        }
      ]
    })
      .overrideComponent(ProjectTroubleshootTabComponent, {
        remove: { imports: [DeploymentSetupPanelComponent, DeploymentVerificationPanelComponent, ProviderStatusCardComponent] },
        add: { schemas: [NO_ERRORS_SCHEMA] }
      })
      .compileComponents();

    fixture = TestBed.createComponent(ProjectTroubleshootTabComponent);
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();
  }

  it('offers setup for a compose app with AI off', async () => {
    await render(composeReadiness, false);

    expect(fixture.componentInstance.showSetupPanel()).toBeTrue();
    expect(fixture.nativeElement.querySelector('app-deployment-setup-panel')).not.toBeNull();
  });

  it('does not describe a compose app as split origin, Vercel or Railway', async () => {
    await render(composeReadiness, true);

    const text = (fixture.nativeElement.textContent as string).toLowerCase();
    expect(text).not.toContain('split-origin');
    expect(text).not.toContain('vercel and railway');
  });

  it('hands setup both halves of a compose app from its one target', async () => {
    await render(composeReadiness, false);
    fixture.componentInstance.project.set({
      id: 'p1', name: 'applyat', githubRepoFullName: 'tester/applyat', defaultBranch: 'main',
      targets: [{
        providerName: 'coolify',
        config: JSON.stringify({
          role: 'website', rootDirectory: 'web', framework: 'angular', composeFileLocation: '/docker-compose.coolify.yml',
          composeServerDirectory: 'src/Applyat.Api', composeServerRootDirectory: '', composeServerFramework: 'dotnet'
        })
      }]
    } as never);

    expect(fixture.componentInstance.planParts().map(part => [part.role, part.rootDirectory, part.serviceDirectory]))
      .toEqual([['website', 'web', undefined], ['server', '', 'src/Applyat.Api']]);
    // Both halves carry the compose file: it is how the server knows the shape (4.18), not the frameworks.
    expect(fixture.componentInstance.planParts().map(part => part.composeFileLocation))
      .toEqual(['/docker-compose.coolify.yml', '/docker-compose.coolify.yml']);
  });

  it('offers setup for a split-origin app with AI off, where the templates write it', async () => {
    await render({ ...composeReadiness, usesSplitOrigin: true, usesSingleOriginCompose: false }, false);

    expect(fixture.componentInstance.showSetupPanel()).toBeTrue();
  });
});
