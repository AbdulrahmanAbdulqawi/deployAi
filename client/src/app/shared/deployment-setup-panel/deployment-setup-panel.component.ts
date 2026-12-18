import { Component, computed, inject, input, output, signal } from '@angular/core';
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

  private readonly toggled = signal<boolean | null>(null);
  /** Open while something is missing: it opened shut, so the files the page was about were one more press away. */
  readonly collapsed = computed(() => this.toggled() ?? !this.hasMissingFiles());
  readonly mergeResult = signal<DeploymentSetupMergeResult | null>(null);
  readonly error = signal<string | null>(null);

  private readonly api = inject(ApiService);

  toggleCollapsed(): void {
    this.toggled.set(!this.collapsed());
  }

  /**
   * The panel named one shape for both. A compose app was told it was getting a "split-origin
   * deployment setup" — the one thing its whole shape is defined by not being, and the term the
   * rest of the product uses for the two-domain layout this app deliberately avoids.
   */
  title(): string {
    return 'Files your app needs to go live';
  }

  summary(): string {
    if (!this.hasMissingFiles()) {
      return 'They are all there.';
    }
    return this.readiness()?.usesSingleOriginCompose
      ? 'DeployAt can write them for you. They run your website and its server together, from one address.'
      : 'DeployAt can write them for you. They start your website and your server, and let them talk to each other.';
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

  severityLabel(severity: MissingDeploymentFile['severity']): string {
    switch (severity) {
      case 'blocking':
        return 'Missing';
      case 'recommended':
        return 'Nice to have';
      case 'warning':
        return 'Worth a look';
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
