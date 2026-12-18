import { Component, EventEmitter, Input, Output } from '@angular/core';
import { StatusBadgeComponent } from '../status-badge/status-badge.component';
import { DeploymentStatus, ProjectSummary } from '../../core/models/api.models';
import { ButtonComponent } from '../ui/button/button.component';
import { AppLogoComponent } from '../app-logo/app-logo.component';
import { PublishState, lastPublishLabel, publishLabel, publishState, publishStory } from '../../core/utils/publish-state';
import { isAppLogoId } from '../../core/constants/app-logos';

/** One app on the dashboard, drawn as a small shop: its name, its sign, and the one thing to do next. */
@Component({
  selector: 'app-project-card',
  standalone: true,
  imports: [StatusBadgeComponent, ButtonComponent, AppLogoComponent],
  templateUrl: './project-card.component.html',
  styleUrl: './project-card.component.scss'
})
export class ProjectCardComponent {
  @Input({ required: true }) project!: ProjectSummary;
  @Input() publishing = false;
  @Output() publish = new EventEmitter<string>();
  @Output() open = new EventEmitter<string>();
  /** Asked to see the latest publish: how it is going, or why it stopped. */
  @Output() openDeployment = new EventEmitter<string>();

  get state(): PublishState {
    return this.publishing ? PublishState.Working : publishState(this.project.latestDeployment?.status);
  }

  get hasLogo(): boolean {
    return isAppLogoId(this.project.logoKey);
  }

  get initial(): string {
    return this.project.name.trim().charAt(0).toUpperCase();
  }

  get story(): string {
    return this.publishing
      ? publishStory(DeploymentStatus.InProgress, undefined)
      : publishStory(this.project.latestDeployment?.status, this.project.latestDeployment?.completedAt);
  }

  /** The button that leads to the latest publish; null when there is nothing there worth a visit. */
  get deploymentLabel(): string | null {
    // Right after Publish is pressed the store holds a stand-in with no real deployment behind it.
    const id = this.project.latestDeployment?.id;
    if (!id || id === 'pending' || this.publishing) {
      return null;
    }
    return lastPublishLabel(this.state, this.project.latestDeployment?.canRequestClaudeFix);
  }

  /** Null while a publish is running: pressing it again would only queue the same work. */
  get publishLabel(): string | null {
    return this.publishing ? 'Publishing' : publishLabel(this.state);
  }
}
