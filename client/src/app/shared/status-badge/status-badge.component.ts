import { Component, Input } from '@angular/core';
import { IconComponent, IconName, IconStatusClass } from '../ui/icon/icon.component';
import { DeploymentStatus } from '../../core/models/api.models';
import { publishWord } from '../../core/utils/publish-state';

export type StatusBadgeKind = 'deployment' | 'service';

@Component({
  selector: 'app-status-badge',
  standalone: true,
  imports: [IconComponent],
  templateUrl: './status-badge.component.html',
  styleUrl: './status-badge.component.scss'
})
export class StatusBadgeComponent {
  @Input({ required: true }) status = 'pending';
  @Input() live = false;
  @Input() kind: StatusBadgeKind = 'deployment';
  @Input() labelOverride?: string;
  /** Shows the plain-text label next to the dot instead of the dot alone. */
  @Input() dotWithLabel = false;

  get label(): string {
    if (this.labelOverride) {
      return this.labelOverride;
    }
    if (this.kind === 'service') {
      switch (this.status) {
        case 'running':
          return 'Running';
        case 'deploying':
          return 'Starting';
        case 'failed':
          return 'Failed';
        case 'not_deployed':
          return 'Stopped';
        default:
          return 'Could not check';
      }
    }

    switch (this.status) {
      case DeploymentStatus.Success:
        return 'Live';
      case 'idle':
        return 'New';
      default:
        return publishWord(this.status) ?? 'Draft';
    }
  }

  get statusClass(): string {
    if (this.status === 'unknown') {
      return 'unknown';
    }
    if (this.kind === 'service') {
      switch (this.status) {
        case 'running':
          return 'live';
        case 'deploying':
          return 'working';
        case 'failed':
          return 'failed';
        case 'not_deployed':
          return 'idle';
        default:
          return 'unknown';
      }
    }

    switch (this.status) {
      case 'success':
        return 'live';
      case 'in_progress':
      case 'pending':
        return 'working';
      case 'failed':
        return 'failed';
      case 'cancelled':
      case DeploymentStatus.Skipped:
        return 'idle';
      case 'partial':
      // Something for the user to do (D-C), never the failure colour.
      case DeploymentStatus.WaitingForYou:
      case DeploymentStatus.NeedsSettings:
        return 'attention';
      default:
        return 'idle';
    }
  }

  get iconName(): IconName {
    switch (this.statusClass) {
      case 'live':
        return 'check';
      case 'working':
        return 'loader';
      case 'failed':
        return 'x';
      case 'attention':
        return 'alert';
      default:
        return 'info';
    }
  }

  get iconStatusClass(): IconStatusClass {
    switch (this.statusClass) {
      case 'live':
        return 'success';
      case 'working':
        return 'accent';
      case 'failed':
        return 'danger';
      case 'attention':
        return 'warning';
      default:
        return 'muted';
    }
  }

  get isLive(): boolean {
    if (this.live) {
      return true;
    }
    return this.kind === 'service'
      ? this.status === 'deploying'
      : this.status === 'in_progress';
  }

  get showDot(): boolean {
    return !this.labelOverride;
  }
}
