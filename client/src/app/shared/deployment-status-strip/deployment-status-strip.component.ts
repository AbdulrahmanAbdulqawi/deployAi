import { Component, computed, input } from '@angular/core';
import { RouterLink } from '@angular/router';
import { DeploymentReadinessResult } from '../../core/models/api.models';
import { NoticeComponent } from '../ui/notice/notice.component';

export enum DeploymentStatusStripState {
  Blocking = 'blocking',
  Recommended = 'recommended',
  Hidden = 'hidden'
}

/** Says when files the app needs, or would do better with, are missing from its repository. */
@Component({
  selector: 'app-deployment-status-strip',
  standalone: true,
  imports: [RouterLink, NoticeComponent],
  templateUrl: './deployment-status-strip.component.html',
  styleUrl: './deployment-status-strip.component.scss'
})
export class DeploymentStatusStripComponent {
  readonly readiness = input<DeploymentReadinessResult | null>(null);
  readonly projectId = input.required<string>();
  readonly State = DeploymentStatusStripState;

  private readonly optionalCount = computed(
    () =>
      this.readiness()?.missingFiles.filter((file) => file.severity === 'recommended' || file.severity === 'warning')
        .length ?? 0
  );

  readonly state = computed(() => {
    const readiness = this.readiness();
    if (!readiness?.usesSplitOrigin) {
      return DeploymentStatusStripState.Hidden;
    }
    if (!readiness.isReady) {
      return DeploymentStatusStripState.Blocking;
    }
    return this.optionalCount() > 0 ? DeploymentStatusStripState.Recommended : DeploymentStatusStripState.Hidden;
  });

  readonly optionalTitle = computed(() =>
    this.optionalCount() === 1 ? 'One thing could be better' : `${this.optionalCount()} things could be better`
  );
}
