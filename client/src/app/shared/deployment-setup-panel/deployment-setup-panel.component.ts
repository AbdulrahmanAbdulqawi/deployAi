import { Component, inject, input, output, signal } from '@angular/core';
import { ApiService } from '../../core/services/api.service';
import {
  DeploymentPlanPart,
  DeploymentReadinessResult,
  DeploymentSetupMergeResult,
  MissingDeploymentFile
} from '../../core/models/api.models';
import { IconComponent } from '../ui/icon/icon.component';
import { DeploymentRepoChangesFlowComponent } from '../deployment-repo-changes-flow/deployment-repo-changes-flow.component';

@Component({
  selector: 'app-deployment-setup-panel',
  standalone: true,
  imports: [IconComponent, DeploymentRepoChangesFlowComponent],
  templateUrl: './deployment-setup-panel.component.html',
  styleUrl: './deployment-setup-panel.component.scss'
})
export class DeploymentSetupPanelComponent {
  readonly owner = input.required<string>();
  readonly repo = input.required<string>();
  readonly gitRef = input.required<string>();
  readonly parts = input.required<DeploymentPlanPart[]>();
  readonly projectId = input<string | null>(null);

  readonly readiness = input<DeploymentReadinessResult | null>(null);
  readonly setupComplete = output<void>();

  readonly collapsed = signal(true);
  readonly mergeResult = signal<DeploymentSetupMergeResult | null>(null);
  readonly error = signal<string | null>(null);

  private readonly api = inject(ApiService);

  toggleCollapsed(): void {
    this.collapsed.update(value => !value);
  }

  /**
   * The panel named one shape for both. A compose app was told it was getting a "split-origin
   * deployment setup" — the one thing its whole shape is defined by not being, and the term the
   * rest of the product uses for the two-domain layout this app deliberately avoids.
   */
  title(): string {
    return this.readiness()?.usesSingleOriginCompose
      ? 'Single-origin deployment setup'
      : 'Split-origin deployment setup';
  }

  summary(): string {
    return this.readiness()?.usesSingleOriginCompose
      ? 'DeployAt prepares the compose file, each service\'s Dockerfile, and the proxy config that serves your site and its API from one address.'
      : 'DeployAt prepares the files and configuration needed for a reliable split-origin deployment.';
  }

  /**
   * One plain action for every shape. A compose deployment's files come from the deployment graph,
   * and a split-origin one's from Claude when the server has a key and the templates otherwise (D-L,
   * plan 4.26) — so "Generate setup with AI" promised a mechanism that often would not run.
   */
  generateLabel(): string {
    return 'Set these up for me';
  }

  hasMissingFiles(): boolean {
    return (this.readiness()?.missingFiles.length ?? 0) > 0;
  }

  blockingFiles(): MissingDeploymentFile[] {
    return (this.readiness()?.missingFiles ?? []).filter(file => file.severity === 'blocking');
  }

  recommendedFiles(): MissingDeploymentFile[] {
    return (this.readiness()?.missingFiles ?? []).filter(file => file.severity === 'recommended');
  }

  severityClass(severity: MissingDeploymentFile['severity']): string {
    return severity;
  }

  severityLabel(severity: MissingDeploymentFile['severity']): string {
    switch (severity) {
      case 'blocking':
        return 'Required';
      case 'recommended':
        return 'Recommended';
      case 'warning':
        return 'Warning';
      default:
        return severity;
    }
  }

  readonly runGenerate = () =>
    this.api.generateDeploymentSetup(
      this.owner(),
      this.repo(),
      this.gitRef(),
      this.parts(),
      this.projectId() ?? undefined,
      false
    );

  readonly runRegenerate = () =>
    this.api.generateDeploymentSetup(
      this.owner(),
      this.repo(),
      this.gitRef(),
      this.parts(),
      this.projectId() ?? undefined,
      true
    );

  onMergeComplete(result: DeploymentSetupMergeResult | void): void {
    if (result && typeof result === 'object' && 'merged' in result) {
      this.mergeResult.set(result);
      this.setupComplete.emit();
    }
  }

  onDeployStarted(): void {
    this.setupComplete.emit();
  }
}
