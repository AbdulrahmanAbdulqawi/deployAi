import { NgTemplateOutlet } from '@angular/common';
import { Component, computed, inject } from '@angular/core';
import { ActivatedRoute } from '@angular/router';
import { DeploymentPlanPart } from '../../../core/models/api.models';
import { PublishState } from '../../../core/utils/publish-state';
import { hasSetupRequirements } from '../../../core/utils/setup-requirements';
import { parseTargetConfig } from '../../../core/utils/target-config';
import { DeploymentSetupPanelComponent } from '../../../shared/deployment-setup-panel/deployment-setup-panel.component';
import { ButtonComponent } from '../../../shared/ui/button/button.component';
import { SectionComponent } from '../../../shared/ui/section/section.component';
import { LoadState, ProjectWorkspaceContext } from '../project-workspace-context.service';
import { AppChecksComponent } from './app-checks/app-checks.component';
import { LastPublishComponent } from './last-publish/last-publish.component';

/** Where people go when something is wrong: is it working, what did the publish say, is a file missing. */
@Component({
  selector: 'app-project-troubleshoot-tab',
  standalone: true,
  imports: [
    NgTemplateOutlet,
    AppChecksComponent,
    ButtonComponent,
    DeploymentSetupPanelComponent,
    LastPublishComponent,
    SectionComponent
  ],
  templateUrl: './project-troubleshoot-tab.component.html',
  styleUrl: './project-troubleshoot-tab.component.scss'
})
export class ProjectTroubleshootTabComponent {
  readonly context = inject(ProjectWorkspaceContext);

  readonly LoadState = LoadState;

  /** Set by "Find the cause" on a publish that failed. */
  readonly deploymentId = inject(ActivatedRoute).snapshot.queryParamMap.get('deploymentId');

  /** A publish that did not work is why they are here; otherwise it is the app itself. */
  readonly publishFirst = computed(
    () =>
      !!this.deploymentId ||
      this.context.publishState() === PublishState.Failed ||
      this.context.publishState() === PublishState.NeedsYou
  );

  readonly owner = computed(() => this.context.project()?.githubRepoFullName.split('/')[0] ?? '');
  readonly repo = computed(() => this.context.project()?.githubRepoFullName.split('/')[1] ?? '');

  /**
   * Setup for either shape DeployAt writes files for. Who writes them is not offered here (D-L, plan
   * 4.26): Claude when the server has a key, templates otherwise. Gated on split origin and an AI
   * switch, a compose app's "Fix setup" (Applyat, 2026-12-10) landed on a page with nothing to fix it
   * with; the switch itself read off on every device that had never touched it.
   */
  readonly showSetupPanel = computed(() => hasSetupRequirements(this.context.deploymentReadiness()));

  readonly planParts = computed((): DeploymentPlanPart[] =>
    (this.context.project()?.targets ?? []).flatMap((target) => {
      const config = parseTargetConfig(target.config);
      const part: DeploymentPlanPart = {
        role: config.role ?? target.providerName,
        providerName: target.providerName,
        rootDirectory: config.rootDirectory,
        serviceDirectory: config.serviceDirectory,
        buildCommand: config.buildCommand,
        installCommand: config.installCommand,
        startCommand: config.startCommand,
        outputDirectory: config.outputDirectory,
        framework: config.framework,
        dockerfilePath: config.dockerfilePath,
        composeFileLocation: config.composeFileLocation || undefined
      };
      if (!config.composeFileLocation) {
        return [part];
      }
      // One compose target hosts the API too; setup needs both halves, as DeployTargetPlanParts
      // rebuilds them on the server from the same stored fields.
      return [
        part,
        {
          role: 'server',
          providerName: target.providerName,
          rootDirectory: config.composeServerRootDirectory ?? config.composeServerDirectory,
          serviceDirectory: config.composeServerDirectory,
          framework: config.composeServerFramework,
          composeFileLocation: config.composeFileLocation
        } as DeploymentPlanPart
      ];
    })
  );
}
