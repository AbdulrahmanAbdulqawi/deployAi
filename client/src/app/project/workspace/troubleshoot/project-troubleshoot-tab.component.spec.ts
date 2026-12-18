import { Component, input, signal } from '@angular/core';
import { ComponentFixture, TestBed } from '@angular/core/testing';
import { ActivatedRoute, convertToParamMap } from '@angular/router';
import { DeploymentReadinessResult } from '../../../core/models/api.models';
import { PublishState } from '../../../core/utils/publish-state';
import { DeploymentSetupPanelComponent } from '../../../shared/deployment-setup-panel/deployment-setup-panel.component';
import { LoadState, ProjectWorkspaceContext } from '../project-workspace-context.service';
import { AppChecksComponent } from './app-checks/app-checks.component';
import { LastPublishComponent } from './last-publish/last-publish.component';
import { ProjectTroubleshootTabComponent } from './project-troubleshoot-tab.component';

@Component({ selector: 'app-checks', standalone: true, template: 'CHECKS' })
class ChecksStubComponent {}

@Component({ selector: 'app-last-publish', standalone: true, template: 'PUBLISH {{ deploymentId() }}' })
class PublishStubComponent {
  readonly deploymentId = input<string | null>(null);
}

@Component({ selector: 'app-deployment-setup-panel', standalone: true, template: 'FILES' })
class SetupStubComponent {
  readonly owner = input('');
  readonly repo = input('');
  readonly gitRef = input('');
  readonly parts = input<unknown[]>([]);
  readonly projectId = input('');
  readonly readiness = input<unknown>(null);
}

/**
 * Applyat (2026-12-10): a compose app's deploy failed, "Fix setup" led here, and the page offered no
 * setup at all — the panel showed only for split-origin apps, and only with AI on, though setup needs
 * neither — while the copy talked about split origin, Vercel and Railway to an app on Coolify.
 */
describe('ProjectTroubleshootTabComponent', () => {
  let fixture: ComponentFixture<ProjectTroubleshootTabComponent>;
  let loadDeploymentReadiness: jasmine.Spy;

  const composeReadiness: DeploymentReadinessResult = {
    isReady: false,
    usesSplitOrigin: false,
    usesSingleOriginCompose: true,
    missingFiles: [{ path: 'docker-compose.coolify.yml', reason: 'missing', severity: 'blocking' }],
    warnings: []
  };

  function render(page: {
    readiness?: DeploymentReadinessResult | null;
    readinessState?: LoadState;
    publish?: PublishState;
    from?: string;
    targets?: unknown[];
  }): void {
    loadDeploymentReadiness = jasmine.createSpy('loadDeploymentReadiness');
    TestBed.configureTestingModule({
      imports: [ProjectTroubleshootTabComponent],
      providers: [
        {
          provide: ProjectWorkspaceContext,
          useValue: {
            project: signal({ id: 'p1', githubRepoFullName: 'tester/applyat', defaultBranch: 'main', targets: page.targets ?? [] }),
            deploymentsState: signal(LoadState.Ready),
            publishState: signal(page.publish ?? PublishState.Live),
            deploymentReadiness: signal(page.readiness ?? null),
            readinessState: signal(page.readinessState ?? LoadState.Ready),
            loadDeploymentReadiness
          }
        },
        {
          provide: ActivatedRoute,
          useValue: { snapshot: { queryParamMap: convertToParamMap(page.from ? { deploymentId: page.from } : {}) } }
        }
      ]
    }).overrideComponent(ProjectTroubleshootTabComponent, {
      remove: { imports: [AppChecksComponent, LastPublishComponent, DeploymentSetupPanelComponent] },
      add: { imports: [ChecksStubComponent, PublishStubComponent, SetupStubComponent] }
    });
    fixture = TestBed.createComponent(ProjectTroubleshootTabComponent);
    fixture.detectChanges();
  }

  const text = () => (fixture.nativeElement as HTMLElement).textContent!;

  /**
   * D-L (plan 4.26): who writes the deployment files is not a user decision — Claude when a key is
   * configured, templates otherwise. The switch here read off on every device that had never touched
   * it, so a configured key went unused because of a checkbox on a troubleshooting page.
   */
  it('offers setup for a compose app, with no switch for who writes the files', () => {
    render({ readiness: composeReadiness });

    expect(text()).toContain('FILES');
    expect((fixture.nativeElement as HTMLElement).querySelector('input[type="checkbox"]')).toBeNull();
  });

  it('offers setup for an app in two parts, and none for an app in one', () => {
    render({ readiness: { ...composeReadiness, usesSplitOrigin: true, usesSingleOriginCompose: false } });
    expect(text()).toContain('FILES');

    TestBed.resetTestingModule();
    render({ readiness: { ...composeReadiness, usesSingleOriginCompose: false } });
    expect(text()).not.toContain('FILES');
  });

  it('hands setup both halves of a compose app from its one target', () => {
    render({
      readiness: composeReadiness,
      targets: [
        {
          providerName: 'coolify',
          config: JSON.stringify({
            role: 'website', rootDirectory: 'web', framework: 'angular', composeFileLocation: '/docker-compose.coolify.yml',
            composeServerDirectory: 'src/Applyat.Api', composeServerRootDirectory: '', composeServerFramework: 'dotnet'
          })
        }
      ]
    });

    const parts = fixture.componentInstance.planParts();
    expect(parts.map((part) => [part.role, part.rootDirectory, part.serviceDirectory]))
      .toEqual([['website', 'web', undefined], ['server', '', 'src/Applyat.Api']]);
    // Both halves carry the compose file: it is how the server knows the shape (4.18), not the frameworks.
    expect(parts.map((part) => part.composeFileLocation))
      .toEqual(['/docker-compose.coolify.yml', '/docker-compose.coolify.yml']);
  });

  it('starts with the app when the last publish worked, and with the publish when it did not', () => {
    render({});
    expect(text().indexOf('CHECKS')).toBeLessThan(text().indexOf('PUBLISH'));

    TestBed.resetTestingModule();
    render({ publish: PublishState.Failed });
    expect(text().indexOf('PUBLISH')).toBeLessThan(text().indexOf('CHECKS'));
  });

  it('opens on the publish the user came from', () => {
    render({ from: 'd7' });

    expect(text()).toContain('PUBLISH d7');
    expect(text().indexOf('PUBLISH')).toBeLessThan(text().indexOf('CHECKS'));
  });

  // It showed nothing at all, which read as "no file is missing".
  it('says it could not read the project instead of leaving the files out', () => {
    render({ readinessState: LoadState.Failed });
    expect(text()).toContain('we do not know if a file is missing');

    const buttons = Array.from(fixture.nativeElement.querySelectorAll('button')) as HTMLButtonElement[];
    buttons.find((b) => b.textContent!.includes('Try again'))!.click();
    expect(loadDeploymentReadiness).toHaveBeenCalled();
  });
});
